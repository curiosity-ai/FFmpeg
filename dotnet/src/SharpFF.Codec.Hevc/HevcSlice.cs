// Port of the CTU level decoding of libavcodec/hevc/hevcdec.c and cabac.c (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using SharpFF.Codec.H264;

namespace SharpFF.Codec.Hevc;

/// <summary>CABAC contexts carried over between CTB rows (WPP) and slice segments.</summary>
internal sealed class CabacSnapshot
{
    public readonly byte[] State = new byte[HevcTables.Contexts];
    public readonly byte[] StatCoeff = new byte[4];

    public void CopyFrom(CabacSnapshot s)
    {
        s.State.CopyTo(State, 0);
        s.StatCoeff.CopyTo(StatCoeff, 0);
    }
}

/// <summary>HEVCLocalContext: decodes the CTBs of one slice segment.</summary>
internal sealed partial class HevcSlice
{
    private const int LeftSlice = 1, LeftTile = 2, UpperSlice = 4, UpperTile = 8;

    // bound per slice
    public HevcPps Pps = null!;
    public HevcSps Sps = null!;
    public HevcSliceHeader Sh = null!;
    public PicArrays Pic = null!;
    public HevcFrame Cur = null!;
    public HevcFrame? CollocatedRef;
    public RefPicLists? Rpl;
    public HevcDsp Dsp = null!;
    private ulong[] _mv = [];
    private ushort[] _mvInfo = [];
    public CabacSnapshot Snapshot = new();

    // substream
    private CabacReader _cc;
    private readonly byte[] _ctx = new byte[256];
    private readonly byte[] _statCoeff = new byte[4];
    private byte[] _data = [];
    private int _dataPos, _dataEnd;
    private bool _opened, _firstQpGroup;
    private int _ccStart;
    private ulong _tail;
    private int _qpY, _qpYPred, _cuQpOffsetCb, _cuQpOffsetCr;

    // coding unit
    private int _predMode, _partMode, _maxTrafoDepth, _ctDepth;
    private bool _intraSplit, _transquantBypass;
    private int _cuQpDelta;
    private bool _cuQpDeltaCoded, _cuChromaQpOffsetCoded;
    private readonly int[] _puIntraMode = new int[4], _puIntraModeC = new int[4], _puChromaMode = new int[4];
    /// <summary>Prediction modes of the current transform unit, read by the intra predictor.</summary>
    public int IntraMode, IntraModeC;
    private int _chromaMode, _resScaleVal;
    private bool _crossPf, _mergeFlag;

    // availability
    private bool _ctbLeft, _ctbUp, _ctbUpRight, _ctbUpLeft;
    private int _endOfTilesX, _endOfTilesY, _boundaryFlags;
    public bool CandBottomLeft, CandLeft, CandUp, CandUpLeft, CandUpRight;
    private bool _candUpRightSap;

    private readonly short[] _coeffsY = new short[32 * 32], _coeffsC = new short[32 * 32];

    /// <summary>Rows of the current picture from this one on may still change after this slice.</summary>
    public int ReportLimit = int.MaxValue;
    /// <summary>The CTB after the last one that was decoded, in tile scan.</summary>
    public int NextTs;
    private int _dspDepth;

    /// <summary>The DSP object has scratch memory, so every slice decoder needs its own.</summary>
    public void SetDepth(int depth)
    {
        if (_dspDepth == depth) return;
        Dsp = HevcDsp.Create(depth)!;
        _dspDepth = depth;
    }

    public void Bind(HevcPps pps, HevcSliceHeader sh, PicArrays pic, HevcFrame cur, HevcFrame? collocated, RefPicLists? rpl)
    {
        (Pps, Sps, Sh, Pic, Cur, CollocatedRef, Rpl) = (pps, pps.Sps, sh, pic, cur, collocated, rpl);
        _mv = cur.Motion!.Mv;
        _mvInfo = cur.Motion.Info;
    }

    /// <summary>The CTB at <see cref="NextTs"/> could not be decoded.</summary>
    public void DropCurrentCtb() => Pic.SliceAddress[Pps.CtbAddrTsToRs[Math.Min(NextTs, Sps.CtbCount - 1)]] = -1;

    // ------------------------------------------------------------------ substreams (see HevcSubstreams)

    /// <summary>State at the start of a wavefront row or tile; the first one continues <paramref name="previous"/>.</summary>
    public void StartSubstream(byte[] rbsp, int pos, int dataEnd, ulong tail, HevcSlice? previous)
    {
        _firstQpGroup = previous is null || !Sh.Dependent;
        _qpYPred = previous is null || !Sh.Dependent ? Sh.SliceQp : previous._qpYPred;
        _qpY = Pps.CuQpDeltaEnabled && previous is not null ? previous._qpY : Sh.SliceQp;
        _cuQpOffsetCb = _cuQpOffsetCr = 0;
        (_data, _dataPos, _dataEnd, _tail, _opened) = (rbsp, pos, dataEnd, tail, false);
        if (previous is not null) _endOfTilesX = previous._endOfTilesX;
    }

    public int DecodeCtbAt(int ts)
    {
        int rs = Pps.CtbAddrTsToRs[ts];
        var (y, x) = Math.DivRem(rs, Sps.CtbWidth);
        return DecodeCtb(rs, ts, x << Sps.Log2CtbSize, y << Sps.Log2CtbSize);
    }

    /// <summary>Where the next substream starts according to the data.</summary>
    public int EndOfSubstream()
    {
        _cc.Terminate();
        return _cc.Position;
    }

    /// <summary>What a following dependent slice segment continues with.</summary>
    public void CopyStateFrom(HevcSlice s)
    {
        (_qpY, _qpYPred, _endOfTilesX) = (s._qpY, s._qpYPred, s._endOfTilesX);
        if (Pps.EntropyCodingSync) Snapshot.CopyFrom(s.Snapshot);
    }

    public void FilterCtbAt(int rs)
    {
        int size = 1 << Sps.Log2CtbSize;
        var (y, x) = Math.DivRem(rs, Sps.CtbWidth);
        x <<= Sps.Log2CtbSize;
        y <<= Sps.Log2CtbSize;
        HlsFilters(x, y, size);
        if (x + size >= Sps.Width && y + size >= Sps.Height) HlsFilter(x, y, size);
    }

    /// <summary>decode_slice_data and hls_decode_entry. Returns an <see cref="Err"/> code or the next CTB address.</summary>
    public int Decode(byte[] rbsp, int dataEnd, ulong tail)
    {
        var (pps, sps, sh) = (Pps, Sps, Sh);
        _firstQpGroup = !sh.Dependent;
        if (!sh.Dependent) _qpYPred = sh.SliceQp;
        if (!pps.CuQpDeltaEnabled) _qpY = sh.SliceQp;
        _cuQpOffsetCb = _cuQpOffsetCr = 0;
        _data = rbsp;
        _dataPos = sh.DataOffset;
        _dataEnd = dataEnd;
        _tail = tail;
        _opened = false;

        int more = 1, x = 0, y = 0, size = 1 << sps.Log2CtbSize;
        int ts = pps.CtbAddrRsToTs[sh.SegmentAddr];
        while (more != 0 && ts < sps.CtbCount)
        {
            NextTs = ts;
            int rs = pps.CtbAddrTsToRs[ts];
            (y, x) = Math.DivRem(rs, sps.CtbWidth);
            x <<= sps.Log2CtbSize;
            y <<= sps.Log2CtbSize;
            more = DecodeCtb(rs, ts, x, y);
            if (more < 0)
            {
                Pic.SliceAddress[rs] = -1;
                return more;
            }
            NextTs = ts + 1;
            HlsFilters(x, y, size);
            ts++;
        }
        if (x + size >= sps.Width && y + size >= sps.Height) HlsFilter(x, y, size);
        return ts;
    }

    public void StartPicture(HevcPps pps)
    {
        if (pps.TilesEnabled) _endOfTilesX = pps.ColumnWidth[0] << pps.Sps.Log2CtbSize;
    }

    private int DecodeCtb(int rs, int ts, int x, int y)
    {
        DecodeNeighbour(x, y, rs, ts);
        _cc.ClampOverread(_dataEnd);
        if (!CabacInit(ts)) return Err.InvalidData;
        SaoParams(rs, x, y);
        Pic.BetaOffset[rs] = (sbyte)Sh.BetaOffset;
        Pic.TcOffset[rs] = (sbyte)Sh.TcOffset;
        Pic.FilterSliceEdges[rs] = Sh.LoopFilterAcrossSlices;
        int ret = CodingQuadtree(x, y, Sps.Log2CtbSize, 0);
        if (ret < 0) return ret;
        // ff_hevc_save_states
        if (Pps.EntropyCodingSync)
        {
            int w = Sps.CtbWidth, col = (ts + 1) % w;
            if (col == 2 || (w == 2 && col == 0))
            {
                _ctx.AsSpan(0, HevcTables.Contexts).CopyTo(Snapshot.State);
                if (Sps.PersistentRice) _statCoeff.CopyTo(Snapshot.StatCoeff, 0);
            }
        }
        return ret;
    }

    /// <summary>hls_decode_neighbour.</summary>
    private void DecodeNeighbour(int x, int y, int rs, int ts)
    {
        var (pps, sps) = (Pps, Sps);
        int size = 1 << sps.Log2CtbSize, w = sps.CtbWidth, inSlice = rs - Sh.SliceAddr;
        var slice = Pic.SliceAddress;
        var tile = pps.TileId;
        slice[rs] = Sh.SliceAddr;
        if (pps.EntropyCodingSync)
        {
            if (x == 0 && (y & (size - 1)) == 0) _firstQpGroup = true;
            _endOfTilesX = sps.Width;
        }
        else if (pps.TilesEnabled)
        {
            if (ts != 0 && tile[ts] != tile[ts - 1])
            {
                _endOfTilesX = x + (pps.ColumnWidth[pps.ColIdxX[x >> sps.Log2CtbSize]] << sps.Log2CtbSize);
                _firstQpGroup = true;
            }
        }
        else _endOfTilesX = sps.Width;
        _endOfTilesY = Math.Min(y + size, sps.Height);

        int flags = 0;
        if (pps.TilesEnabled)
        {
            if (x > 0 && tile[ts] != tile[pps.CtbAddrRsToTs[rs - 1]]) flags |= LeftTile;
            if (x > 0 && slice[rs] != slice[rs - 1]) flags |= LeftSlice;
            if (y > 0 && tile[ts] != tile[pps.CtbAddrRsToTs[rs - w]]) flags |= UpperTile;
            if (y > 0 && slice[rs] != slice[rs - w]) flags |= UpperSlice;
        }
        else
        {
            if (inSlice <= 0) flags |= LeftSlice;
            if (inSlice < w) flags |= UpperSlice;
        }
        _boundaryFlags = flags;
        _ctbLeft = x > 0 && inSlice > 0 && (flags & LeftTile) == 0;
        _ctbUp = y > 0 && inSlice >= w && (flags & UpperTile) == 0;
        _ctbUpRight = y > 0 && inSlice + 1 >= w && tile[ts] == tile[pps.CtbAddrRsToTs[rs + 1 - w]];
        _ctbUpLeft = x > 0 && y > 0 && inSlice - 1 >= w && tile[ts] == tile[pps.CtbAddrRsToTs[rs - 1 - w]];
    }

    // ------------------------------------------------------------------ CABAC set-up

    private void InitStates()
    {
        int type = 2 - Sh.Type;
        if (Sh.CabacInit && Sh.Type != SliceType.I) type ^= 3;
        int qp = Math.Clamp(Sh.SliceQp, 0, 51);
        var init = HevcTables.InitValues.Slice(type * HevcTables.Contexts, HevcTables.Contexts);
        for (int i = 0; i < init.Length; i++)
        {
            int v = init[i], m = (v >> 4) * 5 - 45, n = ((v & 15) << 3) - 16;
            int pre = 2 * (((m * qp) >> 4) + n) - 127;
            pre ^= pre >> 31;
            if (pre > 124) pre = 124 + (pre & 1);
            _ctx[i] = (byte)pre;
        }
        _statCoeff.AsSpan().Clear();
    }

    private void LoadStates()
    {
        Snapshot.State.CopyTo(_ctx, 0);
        if (Sps.PersistentRice) Snapshot.StatCoeff.CopyTo(_statCoeff, 0);
    }

    private bool InitReader(int pos)
    {
        if (pos > _dataEnd) return false;
        if (pos + 3 > _dataEnd) HevcPacket.FillTail(_data, _dataEnd, _tail, (pos + 3) & ~1);
        if (!_cc.Init(_data, pos)) return false;
        _opened = true;
        _ccStart = pos;
        return true;
    }

    private bool ContinueSubstream() => InitReader(_opened ? _cc.CheckedPosition(_ccStart, _dataEnd) : _dataPos);

    /// <summary>ff_hevc_cabac_init.</summary>
    private bool CabacInit(int ts)
    {
        var pps = Pps;
        int w = Sps.CtbWidth;
        if (ts == pps.CtbAddrRsToTs[Sh.SegmentAddr])
        {
            if (!InitReader(_dataPos)) return false;
            if (!Sh.Dependent || (pps.TilesEnabled && pps.TileId[ts] != pps.TileId[ts - 1])) InitStates();
            if (!Sh.FirstSliceInPic && pps.EntropyCodingSync && ts % w == 0)
            {
                if (w == 1) InitStates();
                else if (Sh.Dependent) LoadStates();
            }
            return true;
        }
        if (pps.TilesEnabled && pps.TileId[ts] != pps.TileId[ts - 1])
        {
            if (!ContinueSubstream()) return false;
            InitStates();
        }
        if (pps.EntropyCodingSync && ts % w == 0)
        {
            if (_opened) _cc.Terminate();
            if (!ContinueSubstream()) return false;
            if (w == 1) InitStates();
            else LoadStates();
        }
        return true;
    }

    private int Get(int ctx) => _cc.Get(ref _ctx[ctx]);
    private bool Flag(int ctx) => _cc.Get(ref _ctx[ctx]) != 0;

    // ------------------------------------------------------------------ SAO syntax

    /// <summary>hls_sao_param.</summary>
    private void SaoParams(int rs, int x, int y)
    {
        var (sh, pic) = (Sh, Pic);
        int src = -1;
        if (sh.SaoLuma || sh.SaoChroma)
        {
            if (x > 0 && _ctbLeft && Flag(HevcTables.SaoMergeFlag)) src = rs - 1;
            if (y > 0 && src < 0 && _ctbUp && Flag(HevcTables.SaoMergeFlag)) src = rs - Sps.CtbWidth;
        }
        Span<int> abs = stackalloc int[4];
        for (int c = 0; c < (Sps.ChromaFormatIdc != 0 ? 3 : 1); c++)
        {
            int k = rs * 3 + c;
            if (!(c == 0 ? sh.SaoLuma : sh.SaoChroma))
            {
                pic.SaoTypes[k] = SaoType.NotApplied;
                continue;
            }
            var val = pic.SaoOffset.AsSpan(k * 5, 5);
            if (src >= 0)
            {
                int f = src * 3 + c;
                pic.SaoTypes[k] = pic.SaoTypes[f];
                pic.SaoEoClass[k] = pic.SaoEoClass[f];
                pic.SaoBand[k] = pic.SaoBand[f];
                pic.SaoOffset.AsSpan(f * 5, 5).CopyTo(val);
                continue;
            }
            int type;
            if (c == 2)
            {
                type = pic.SaoTypes[k - 1];
                pic.SaoEoClass[k] = pic.SaoEoClass[k - 1];
            }
            else type = !Flag(HevcTables.SaoTypeIdx) ? SaoType.NotApplied : _cc.Bypass() == 0 ? SaoType.Band : SaoType.Edge;
            pic.SaoTypes[k] = (byte)type;
            if (type == SaoType.NotApplied) continue;

            int max = (1 << (Math.Min(Sps.BitDepth, 10) - 5)) - 1;
            for (int i = 0; i < 4; i++)
            {
                int v = 0;
                while (v < max && _cc.Bypass() != 0) v++;
                abs[i] = v;
            }
            if (type == SaoType.Band)
            {
                for (int i = 0; i < 4; i++)
                    if (abs[i] != 0 && _cc.Bypass() != 0) abs[i] = -abs[i];
                pic.SaoBand[k] = (byte)_cc.BypassBits(5);
            }
            else
            {
                if (c != 2) pic.SaoEoClass[k] = (byte)_cc.BypassBits(2);
                abs[2] = -abs[2];
                abs[3] = -abs[3];
            }
            int scale = c == 0 ? Pps.Log2SaoOffsetScaleLuma : Pps.Log2SaoOffsetScaleChroma;
            val[0] = 0;
            for (int i = 0; i < 4; i++) val[i + 1] = (short)(abs[i] * (1 << scale));
        }
    }

    // ------------------------------------------------------------------ coding quadtree

    private int CodingQuadtree(int x0, int y0, int log2, int depth)
    {
        var (sps, pps) = (Sps, Pps);
        int size = 1 << log2, ctbMask = (1 << sps.Log2CtbSize) - 1;
        _ctDepth = depth;
        bool split;
        if (x0 + size <= sps.Width && y0 + size <= sps.Height && log2 > sps.Log2MinCbSize)
        {
            int left = 0, top = 0, cb = (y0 >> sps.Log2MinCbSize) * sps.MinCbWidth + (x0 >> sps.Log2MinCbSize);
            if (_ctbLeft || (x0 & ctbMask) != 0) left = Pic.CtDepth[cb - 1];
            if (_ctbUp || (y0 & ctbMask) != 0) top = Pic.CtDepth[cb - sps.MinCbWidth];
            split = Flag(HevcTables.SplitCodingUnitFlag + (left > depth ? 1 : 0) + (top > depth ? 1 : 0));
        }
        else split = log2 > sps.Log2MinCbSize;
        if (pps.CuQpDeltaEnabled && log2 >= sps.Log2CtbSize - pps.DiffCuQpDeltaDepth)
        {
            _cuQpDeltaCoded = false;
            _cuQpDelta = 0;
        }
        if (Sh.CuChromaQpOffsetEnabled && log2 >= sps.Log2CtbSize - pps.DiffCuChromaQpOffsetDepth) _cuChromaQpOffsetCoded = false;

        if (split)
        {
            int half = size >> 1, x1 = x0 + half, y1 = y0 + half;
            int more = CodingQuadtree(x0, y0, log2 - 1, depth + 1);
            if (more < 0) return more;
            if (more != 0 && x1 < sps.Width && (more = CodingQuadtree(x1, y0, log2 - 1, depth + 1)) < 0) return more;
            if (more != 0 && y1 < sps.Height && (more = CodingQuadtree(x0, y1, log2 - 1, depth + 1)) < 0) return more;
            if (more != 0 && x1 < sps.Width && y1 < sps.Height && (more = CodingQuadtree(x1, y1, log2 - 1, depth + 1)) < 0) return more;
            int qgMask = (1 << (sps.Log2CtbSize - pps.DiffCuQpDeltaDepth)) - 1;
            if (((x0 + size) & qgMask) == 0 && ((y0 + size) & qgMask) == 0) _qpYPred = _qpY;
            return more != 0 && (x1 + half < sps.Width || y1 + half < sps.Height) ? 1 : 0;
        }
        int ret = CodingUnit(x0, y0, log2);
        if (ret < 0) return ret;
        if ((((x0 + size) & ctbMask) == 0 || x0 + size >= sps.Width) && (((y0 + size) & ctbMask) == 0 || y0 + size >= sps.Height))
            return _cc.Terminate() ? 0 : 1;
        return 1;
    }

    private static void Fill(byte[] a, int pos, int stride, int n, byte v)
    {
        if (n == 1)
        {
            a[pos] = v;
            return;
        }
        for (int y = 0; y < n; y++, pos += stride) a.AsSpan(pos, n).Fill(v);
    }

    /// <summary>set_deblocking_bypass.</summary>
    private void SetDeblockingBypass(int x0, int y0, int log2)
    {
        var sps = Sps;
        int xe = Math.Min(x0 + (1 << log2), sps.Width) >> sps.Log2MinPuSize, ye = Math.Min(y0 + (1 << log2), sps.Height) >> sps.Log2MinPuSize;
        int xs = x0 >> sps.Log2MinPuSize;
        for (int j = y0 >> sps.Log2MinPuSize; j < ye; j++) Pic.IsPcm.AsSpan(j * sps.MinPuWidth + xs, Math.Max(xe - xs, 0)).Fill(2);
    }

    /// <summary>hls_coding_unit.</summary>
    private int CodingUnit(int x0, int y0, int log2)
    {
        var (sps, pps, sh, pic) = (Sps, Pps, Sh, Pic);
        int size = 1 << log2, length = size >> sps.Log2MinCbSize, stride = sps.MinCbWidth;
        int cb = (y0 >> sps.Log2MinCbSize) * stride + (x0 >> sps.Log2MinCbSize);
        int qgMask = (1 << (sps.Log2CtbSize - pps.DiffCuQpDeltaDepth)) - 1, ctbMask = (1 << sps.Log2CtbSize) - 1;
        bool deblock = !sh.DisableDeblocking;

        _predMode = PredMode.Intra;
        _partMode = Part.P2Nx2N;
        _intraSplit = false;
        _puIntraMode.AsSpan().Fill(1);
        _transquantBypass = pps.TransquantBypassEnable && Flag(HevcTables.CuTransquantBypassFlag);
        if (_transquantBypass) SetDeblockingBypass(x0, y0, log2);

        bool skip = false;
        if (sh.Type != SliceType.I)
        {
            int inc = 0;
            if (_ctbLeft || (x0 & ctbMask) != 0) inc = pic.SkipFlag[cb - 1];
            if (_ctbUp || (y0 & ctbMask) != 0) inc += pic.SkipFlag[cb - stride];
            skip = Flag(HevcTables.SkipFlag + inc);
            _predMode = skip ? PredMode.Skip : PredMode.Inter;
        }
        Fill(pic.SkipFlag, cb, stride, length, skip ? (byte)1 : (byte)0);

        if (skip)
        {
            PredictionUnit(x0, y0, size, size, log2, 0);
            IntraDefault(x0, y0, log2);
            if (deblock) BoundaryStrengths(x0, y0, log2);
        }
        else
        {
            bool pcm = false;
            if (sh.Type != SliceType.I) _predMode = Get(HevcTables.PredModeFlag);
            if (_predMode != PredMode.Intra || log2 == sps.Log2MinCbSize)
            {
                _partMode = ReadPartMode(log2);
                _intraSplit = _partMode == Part.PNxN && _predMode == PredMode.Intra;
            }
            if (_predMode == PredMode.Intra)
            {
                if (_partMode == Part.P2Nx2N && sps.PcmEnabled && log2 >= sps.Log2MinPcmCbSize && log2 <= sps.Log2MaxPcmCbSize)
                    pcm = _cc.Terminate();
                if (pcm)
                {
                    IntraDefault(x0, y0, log2);
                    if (!PcmSamples(x0, y0, log2)) return Err.InvalidData;
                    if (sps.PcmLoopFilterDisabled) SetDeblockingBypass(x0, y0, log2);
                }
                else IntraPredictionUnit(x0, y0, log2);
            }
            else
            {
                IntraDefault(x0, y0, log2);
                int h = size / 2, q = size / 4, t = size * 3 / 4;
                switch (_partMode)
                {
                    case Part.P2Nx2N:
                        PredictionUnit(x0, y0, size, size, log2, 0);
                        break;
                    case Part.P2NxN:
                        PredictionUnit(x0, y0, size, h, log2, 0);
                        PredictionUnit(x0, y0 + h, size, h, log2, 1);
                        break;
                    case Part.PNx2N:
                        PredictionUnit(x0, y0, h, size, log2, 0);
                        PredictionUnit(x0 + h, y0, h, size, log2, 1);
                        break;
                    case Part.P2NxnU:
                        PredictionUnit(x0, y0, size, q, log2, 0);
                        PredictionUnit(x0, y0 + q, size, t, log2, 1);
                        break;
                    case Part.P2NxnD:
                        PredictionUnit(x0, y0, size, t, log2, 0);
                        PredictionUnit(x0, y0 + t, size, q, log2, 1);
                        break;
                    case Part.PnLx2N:
                        PredictionUnit(x0, y0, q, size, log2, 0);
                        PredictionUnit(x0 + q, y0, t, size, log2, 1);
                        break;
                    case Part.PnRx2N:
                        PredictionUnit(x0, y0, t, size, log2, 0);
                        PredictionUnit(x0 + t, y0, q, size, log2, 1);
                        break;
                    default:
                        PredictionUnit(x0, y0, h, h, log2, 0);
                        PredictionUnit(x0 + h, y0, h, h, log2, 1);
                        PredictionUnit(x0, y0 + h, h, h, log2, 2);
                        PredictionUnit(x0 + h, y0 + h, h, h, log2, 3);
                        break;
                }
            }
            if (!pcm)
            {
                bool cbf = true;
                if (_predMode != PredMode.Intra && !(_partMode == Part.P2Nx2N && _mergeFlag)) cbf = Flag(HevcTables.NoResidualDataFlag);
                if (cbf)
                {
                    _maxTrafoDepth = _predMode == PredMode.Intra ? sps.MaxTransformHierarchyDepthIntra + (_intraSplit ? 1 : 0) : sps.MaxTransformHierarchyDepthInter;
                    int ret = TransformTree(x0, y0, x0, y0, x0, y0, log2, log2, 0, 0, 0, 0);
                    if (ret < 0) return ret;
                }
                else if (deblock) BoundaryStrengths(x0, y0, log2);
            }
        }

        if (pps.CuQpDeltaEnabled && !_cuQpDeltaCoded) SetQpY(x0, y0);
        for (int y = 0, p = cb; y < length; y++, p += stride) pic.QpY.AsSpan(p, length).Fill((sbyte)_qpY);
        if (((x0 + size) & qgMask) == 0 && ((y0 + size) & qgMask) == 0) _qpYPred = _qpY;
        Fill(pic.CtDepth, cb, stride, length, (byte)_ctDepth);
        return 0;
    }

    private int ReadPartMode(int log2)
    {
        const int ctx = HevcTables.PartMode;
        if (Flag(ctx)) return Part.P2Nx2N;
        if (log2 == Sps.Log2MinCbSize)
        {
            if (_predMode == PredMode.Intra) return Part.PNxN;
            if (Flag(ctx + 1)) return Part.P2NxN;
            if (log2 == 3) return Part.PNx2N;
            return Flag(ctx + 2) ? Part.PNx2N : Part.PNxN;
        }
        if (!Sps.AmpEnabled) return Flag(ctx + 1) ? Part.P2NxN : Part.PNx2N;
        if (Flag(ctx + 1))
        {
            if (Flag(ctx + 3)) return Part.P2NxN;
            return _cc.Bypass() != 0 ? Part.P2NxnD : Part.P2NxnU;
        }
        if (Flag(ctx + 3)) return Part.PNx2N;
        return _cc.Bypass() != 0 ? Part.PnRx2N : Part.PnLx2N;
    }

    /// <summary>hls_pcm_sample.</summary>
    private bool PcmSamples(int x0, int y0, int log2)
    {
        var sps = Sps;
        int size = 1 << log2, cw = size >> sps.HShift, ch = size >> sps.VShift;
        int length = size * size * sps.PcmBitDepth + (sps.ChromaFormatIdc != 0 ? 2 * cw * ch * sps.PcmBitDepthChroma : 0);
        int pos = _cc.CheckedPosition(_ccStart, _dataEnd), end = pos + ((length + 7) >> 3);
        if (end > _dataEnd) return false;
        if (!InitReader(end)) return false;
        if (!Sh.DisableDeblocking) BoundaryStrengths(x0, y0, log2);
        var gb = new H264Bits(_data, pos, length);
        Dsp.PutPcm(Cur.Buf[0], Cur.Off[0] + y0 * Cur.Stride[0] + (x0 << sps.PixelShift), Cur.Stride[0], size, size, ref gb, sps.PcmBitDepth);
        if (sps.ChromaFormatIdc == 0) return true;
        for (int c = 1; c < 3; c++)
            Dsp.PutPcm(Cur.Buf[c], Cur.Off[c] + (y0 >> sps.VShift) * Cur.Stride[c] + ((x0 >> sps.HShift) << sps.PixelShift),
                Cur.Stride[c], cw, ch, ref gb, sps.PcmBitDepthChroma);
        return true;
    }

    // ------------------------------------------------------------------ intra modes

    /// <summary>luma_intra_pred_mode.</summary>
    private int LumaIntraPredMode(int x0, int y0, int puSize, bool prevFlag, int code)
    {
        var sps = Sps;
        int stride = sps.MinPuWidth, pu = (y0 >> sps.Log2MinPuSize) * stride + (x0 >> sps.Log2MinPuSize);
        int n = Math.Max(puSize >> sps.Log2MinPuSize, 1), ctbMask = (1 << sps.Log2CtbSize) - 1;
        var ipm = Pic.Ipm;
        // the mode above a CTB boundary is not used
        int up = (y0 & ctbMask) != 0 ? ipm[pu - stride] : 1;
        int left = _ctbLeft || (x0 & ctbMask) != 0 ? ipm[pu - 1] : 1;
        int c0, c1, c2;
        if (left == up)
        {
            if (left < 2) (c0, c1, c2) = (0, 1, 26);
            else (c0, c1, c2) = (left, 2 + ((left - 2 - 1 + 32) & 31), 2 + ((left - 2 + 1) & 31));
        }
        else
        {
            (c0, c1) = (left, up);
            c2 = c0 != 0 && c1 != 0 ? 0 : c0 != 1 && c1 != 1 ? 1 : 26;
        }
        int mode;
        if (prevFlag) mode = code == 0 ? c0 : code == 1 ? c1 : c2;
        else
        {
            if (c0 > c1) (c0, c1) = (c1, c0);
            if (c0 > c2) (c0, c2) = (c2, c0);
            if (c1 > c2) (c1, c2) = (c2, c1);
            mode = code;
            if (mode >= c0) mode++;
            if (mode >= c1) mode++;
            if (mode >= c2) mode++;
        }
        Fill(ipm, pu, stride, n, (byte)mode);
        for (int j = 0; j < n; j++, pu += stride) _mvInfo.AsSpan(pu, n).Clear();
        return mode;
    }

    private int ReadChromaMode()
    {
        if (!Flag(HevcTables.IntraChromaPredMode)) return 4;
        return _cc.BypassBits(2);
    }

    /// <summary>Resolves intra_chroma_pred_mode against the luma mode.</summary>
    private static int ChromaMode(int chroma, int luma)
    {
        if (chroma == 4) return luma;
        int m = chroma switch { 0 => 0, 1 => 26, 2 => 10, _ => 1 };
        return m == luma ? 34 : m;
    }

    /// <summary>intra_prediction_unit.</summary>
    private void IntraPredictionUnit(int x0, int y0, int log2)
    {
        bool split = _partMode == Part.PNxN;
        int n = split ? 4 : 1, pb = (1 << log2) >> (split ? 1 : 0), prev = 0;
        for (int i = 0; i < n; i++) prev |= Get(HevcTables.PrevIntraLumaPredFlag) << i;
        for (int i = 0; i < n; i++)
        {
            bool flag = (prev >> i & 1) != 0;
            int code = 0;
            if (!flag) code = _cc.BypassBits(5);
            else
                while (code < 2 && _cc.Bypass() != 0) code++;
            _puIntraMode[i] = LumaIntraPredMode(x0 + pb * (i & 1), y0 + pb * (i >> 1), pb, flag, code);
        }
        int cf = Sps.ChromaFormatIdc;
        if (cf == 0) return;
        for (int i = 0; i < (cf == 3 ? n : 1); i++)
        {
            int mode = _puChromaMode[i] = ReadChromaMode();
            mode = ChromaMode(mode, _puIntraMode[i]);
            _puIntraModeC[i] = cf == 2 ? HevcTables.ModeIdx422[mode] : mode;
        }
    }

    /// <summary>intra_prediction_unit_default_value.</summary>
    private void IntraDefault(int x0, int y0, int log2)
    {
        var sps = Sps;
        int n = Math.Max((1 << log2) >> sps.Log2MinPuSize, 1), stride = sps.MinPuWidth;
        int pu = (y0 >> sps.Log2MinPuSize) * stride + (x0 >> sps.Log2MinPuSize);
        Fill(Pic.Ipm, pu, stride, n, 1);
        if (_predMode == PredMode.Intra)
            for (int j = 0; j < n; j++, pu += stride) _mvInfo.AsSpan(pu, n).Clear();
    }

    // ------------------------------------------------------------------ transform tree

    /// <summary>hls_transform_tree. The two chroma flags of a plane are bits 0 and 1 of cbfCb/cbfCr.</summary>
    private int TransformTree(int x0, int y0, int xBase, int yBase, int cbX, int cbY, int log2Cb, int log2, int depth, int blkIdx, int cbfCb, int cbfCr)
    {
        var sps = Sps;
        int cf = sps.ChromaFormatIdc;
        if (!_intraSplit) (IntraMode, IntraModeC, _chromaMode) = (_puIntraMode[0], _puIntraModeC[0], _puChromaMode[0]);
        else if (depth == 1)
        {
            int c = cf == 3 ? blkIdx : 0;
            (IntraMode, IntraModeC, _chromaMode) = (_puIntraMode[blkIdx], _puIntraModeC[c], _puChromaMode[c]);
        }

        bool split;
        if (log2 <= sps.Log2MaxTrafoSize && log2 > sps.Log2MinTbSize && depth < _maxTrafoDepth && !(_intraSplit && depth == 0))
            split = Flag(HevcTables.SplitTransformFlag + 5 - log2);
        else
            split = log2 > sps.Log2MaxTrafoSize || (_intraSplit && depth == 0) ||
                    (sps.MaxTransformHierarchyDepthInter == 0 && _predMode == PredMode.Inter && _partMode != Part.P2Nx2N && depth == 0);

        if (cf != 0 && (log2 > 2 || cf == 3))
        {
            bool second = cf == 2 && (!split || log2 == 3);
            if (depth == 0 || (cbfCb & 1) != 0)
            {
                cbfCb = (cbfCb & 2) | Get(HevcTables.CbfCbCr + depth);
                if (second) cbfCb = (cbfCb & 1) | Get(HevcTables.CbfCbCr + depth) << 1;
            }
            if (depth == 0 || (cbfCr & 1) != 0)
            {
                cbfCr = (cbfCr & 2) | Get(HevcTables.CbfCbCr + depth);
                if (second) cbfCr = (cbfCr & 1) | Get(HevcTables.CbfCbCr + depth) << 1;
            }
        }

        if (split)
        {
            int half = 1 << (log2 - 1), x1 = x0 + half, y1 = y0 + half, ret;
            if ((ret = TransformTree(x0, y0, x0, y0, cbX, cbY, log2Cb, log2 - 1, depth + 1, 0, cbfCb, cbfCr)) < 0) return ret;
            if ((ret = TransformTree(x1, y0, x0, y0, cbX, cbY, log2Cb, log2 - 1, depth + 1, 1, cbfCb, cbfCr)) < 0) return ret;
            if ((ret = TransformTree(x0, y1, x0, y0, cbX, cbY, log2Cb, log2 - 1, depth + 1, 2, cbfCb, cbfCr)) < 0) return ret;
            return TransformTree(x1, y1, x0, y0, cbX, cbY, log2Cb, log2 - 1, depth + 1, 3, cbfCb, cbfCr);
        }

        bool cbfLuma = true;
        int cbf422 = cf == 2 ? 3 : 1;
        if (_predMode == PredMode.Intra || depth != 0 || ((cbfCb | cbfCr) & cbf422) != 0) cbfLuma = Flag(HevcTables.CbfLuma + (depth == 0 ? 1 : 0));
        if (!TransformUnit(x0, y0, xBase, yBase, cbX, cbY, log2, blkIdx, cbfLuma, cbfCb & cbf422, cbfCr & cbf422)) return Err.InvalidData;
        if (cbfLuma)
        {
            int n = 1 << (log2 - sps.Log2MinTbSize);
            Fill(Pic.CbfLuma, (y0 >> sps.Log2MinTbSize) * sps.MinTbWidth + (x0 >> sps.Log2MinTbSize), sps.MinTbWidth, n, 1);
        }
        if (!Sh.DisableDeblocking)
        {
            BoundaryStrengths(x0, y0, log2);
            if (_transquantBypass) SetDeblockingBypass(x0, y0, log2);
        }
        return 0;
    }

    /// <summary>ff_hevc_set_neighbour_available.</summary>
    private void SetNeighbourAvailable(int x0, int y0, int w, int h)
    {
        int size = 1 << Sps.Log2CtbSize, xb = x0 & (size - 1), yb = y0 & (size - 1);
        CandUp = _ctbUp || yb != 0;
        CandLeft = _ctbLeft || xb != 0;
        CandUpLeft = (xb | yb) != 0 ? CandLeft && CandUp : _ctbUpLeft;
        _candUpRightSap = xb + w == size ? _ctbUpRight && yb == 0 : CandUp;
        CandUpRight = _candUpRightSap && x0 + w < _endOfTilesX;
        CandBottomLeft = y0 + h < _endOfTilesY && CandLeft;
    }

    private void IntraPred(int x0, int y0, int log2, int c, int w, int h)
    {
        SetNeighbourAvailable(x0, y0, w, h);
        Dsp.IntraPred(this, x0, y0, log2, c);
    }

    private bool ReadCuQpDelta(int cbX, int cbY)
    {
        int v = 0;
        while (v < 5 && Flag(HevcTables.CuQpDelta + (v > 0 ? 1 : 0))) v++;
        if (v >= 5)
        {
            int k = 0;
            while (k < 7 && _cc.Bypass() != 0) v += 1 << k++;
            if (k == 7) return false;
            while (k-- > 0) v += _cc.Bypass() << k;
        }
        if (v != 0 && _cc.Bypass() != 0) v = -v;
        _cuQpDelta = v;
        _cuQpDeltaCoded = true;
        int half = Sps.QpBdOffset / 2;
        if (v < -(26 + half) || v > 25 + half) return false;
        SetQpY(cbX, cbY);
        return true;
    }

    private void ReadCuChromaQpOffset()
    {
        _cuQpOffsetCb = _cuQpOffsetCr = 0;
        if (Flag(HevcTables.CuChromaQpOffsetFlag))
        {
            int i = 0;
            if (Pps.ChromaQpOffsetListLenMinus1 > 0)
            {
                int max = Math.Max(5, Pps.ChromaQpOffsetListLenMinus1);
                while (i < max && Flag(HevcTables.CuChromaQpOffsetIdx)) i++;
            }
            (_cuQpOffsetCb, _cuQpOffsetCr) = (Pps.CbQpOffsetList[i], Pps.CrQpOffsetList[i]);
        }
        _cuChromaQpOffsetCoded = true;
    }

    private static int ScanIdx(int mode) => (uint)(mode - 6) <= 8 ? 2 : (uint)(mode - 22) <= 8 ? 1 : 0;

    /// <summary>hls_transform_unit; false on invalid data.</summary>
    private bool TransformUnit(int x0, int y0, int xBase, int yBase, int cbX, int cbY, int log2, int blkIdx, bool cbfLuma, int cbfCb, int cbfCr)
    {
        var sps = Sps;
        int cf = sps.ChromaFormatIdc;
        bool intra = _predMode == PredMode.Intra;
        if (intra) IntraPred(x0, y0, log2, 0, 1 << log2, 1 << log2);

        bool chromaHere = cf != 0 && (log2 > 2 || cf == 3);
        bool chroma = chromaHere || (cf != 0 && blkIdx == 3);
        // 4x4 luma blocks share one chroma block
        int log2C = chromaHere ? log2 - sps.HShift : log2;
        if (chromaHere) (xBase, yBase) = (x0, y0);
        int w = 1 << (log2C + sps.HShift), h = 1 << (log2C + sps.VShift), count = cf == 2 ? 2 : 1;

        if (cbfLuma || (cbfCb | cbfCr) != 0)
        {
            if (Pps.CuQpDeltaEnabled && !_cuQpDeltaCoded && !ReadCuQpDelta(cbX, cbY)) return false;
            if (Sh.CuChromaQpOffsetEnabled && (cbfCb | cbfCr) != 0 && !_transquantBypass && !_cuChromaQpOffsetCoded) ReadCuChromaQpOffset();
            int scan = 0, scanC = 0;
            if (intra && log2 < 4)
            {
                scan = ScanIdx(IntraMode);
                scanC = ScanIdx(IntraModeC);
            }
            _crossPf = false;
            if (cbfLuma) ResidualCoding(x0, y0, log2, scan, 0);
            if (!chroma) return true;
            _crossPf = chromaHere && Pps.CrossComponentPrediction && cbfLuma && (_predMode == PredMode.Inter || _chromaMode == 4);
            for (int c = 1; c < 3; c++)
            {
                if (_crossPf) ReadCrossComponentPred(c - 1);
                int cbf = c == 1 ? cbfCb : cbfCr;
                for (int i = 0; i < count; i++)
                {
                    int y = yBase + (i << log2C);
                    if (intra) IntraPred(xBase, y, log2C, c, w, h);
                    if ((cbf >> i & 1) != 0) ResidualCoding(xBase, y, log2C, scanC, c);
                    else if (_crossPf)
                    {
                        CrossComponentOnly(xBase, yBase, log2C, c);
                        break; // the C loop ends here, too: its counter is reused
                    }
                }
            }
            _crossPf = false;
        }
        else if (chroma && intra)
            for (int i = 0; i < count; i++)
            {
                int y = yBase + (i << log2C);
                IntraPred(xBase, y, log2C, 1, w, h);
                Dsp.IntraPred(this, xBase, y, log2C, 2);
            }
        return true;
    }

    /// <summary>hls_cross_component_pred.</summary>
    private void ReadCrossComponentPred(int idx)
    {
        int i = 0;
        while (i < 4 && Flag(HevcTables.Log2ResScaleAbs + 4 * idx + i)) i++;
        _resScaleVal = 0;
        if (i != 0) _resScaleVal = (1 << (i - 1)) * (1 - 2 * Get(HevcTables.ResScaleSignFlag + idx));
    }

    private void CrossComponentOnly(int x0, int y0, int log2, int c)
    {
        int n = 1 << (2 * log2);
        for (int i = 0; i < n; i++) _coeffsC[i] = (short)((_resScaleVal * _coeffsY[i]) >> 3);
        Dsp.AddResidual(Cur.Buf[c], SampleOffset(x0, y0, c), Cur.Stride[c], _coeffsC, log2);
    }

    private int SampleOffset(int x, int y, int c) => c == 0
        ? Cur.Off[0] + y * Cur.Stride[0] + (x << Sps.PixelShift)
        : Cur.Off[c] + (y >> Sps.VShift) * Cur.Stride[c] + ((x >> Sps.HShift) << Sps.PixelShift);

    // ------------------------------------------------------------------ luma QP

    /// <summary>get_qPy_pred and ff_hevc_set_qPy.</summary>
    private void SetQpY(int xBase, int yBase)
    {
        var sps = Sps;
        int ctbMask = (1 << sps.Log2CtbSize) - 1, qgMask = (1 << (sps.Log2CtbSize - Pps.DiffCuQpDeltaDepth)) - 1;
        int xQg = xBase & ~qgMask, yQg = yBase & ~qgMask;
        int cb = (yQg >> sps.Log2MinCbSize) * sps.MinCbWidth + (xQg >> sps.Log2MinCbSize);
        int pred;
        if (_firstQpGroup || (xQg | yQg) == 0)
        {
            _firstQpGroup = !_cuQpDeltaCoded;
            pred = Sh.SliceQp;
        }
        else pred = _qpYPred;
        int a = (xQg & ctbMask) != 0 ? Pic.QpY[cb - 1] : pred;
        int b = (yQg & ctbMask) != 0 ? Pic.QpY[cb - sps.MinCbWidth] : pred;
        int qp = (a + b + 1) >> 1;
        if (_cuQpDelta != 0)
        {
            int off = sps.QpBdOffset;
            qp = (qp + _cuQpDelta + 52 + 2 * off) % (52 + off) - off;
        }
        _qpY = qp;
    }
}
