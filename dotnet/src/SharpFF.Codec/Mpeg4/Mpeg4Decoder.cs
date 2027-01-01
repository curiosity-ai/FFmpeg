// Port of libavcodec/mpeg4videodec.c and mpeg4video.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>MPEG-4 part 2 simple and advanced simple profile decoder.</summary>
internal sealed partial class Mpeg4Decoder : MpvDecoder
{
    private const int DcMarker = 0x6B001, MotionMarker = 0x1F001, MaxNvopSize = 19;
    private const long PaddingBugCertain = 256 * 256 * 256 * 64;

    private static readonly byte[] YTable = Mpeg4Tables.YDcScale.ToArray(), CTable = Mpeg4Tables.CDcScale.ToArray();
    private static readonly RlTable RvlcInter = new(Mpeg4Tables.InterRvlc, Mpeg4Tables.InterRvlcRun, Mpeg4Tables.InterRvlcLevel, 103);
    private static readonly RlTable RvlcIntra = new(Mpeg4Tables.IntraRvlc, Mpeg4Tables.IntraRvlcRun, Mpeg4Tables.IntraRvlcLevel, 103);
    private static readonly Vlc DcLum = H263Vlc.Pairs(9, Mpeg4Tables.DcTabLum[..20]), DcChrom = H263Vlc.Pairs(9, Mpeg4Tables.DcTabChrom[..20]);
    private static readonly Vlc MbTypeB = H263Vlc.Pairs(4, Mpeg4Tables.MbTypeBTab, [MbDirect | MbBidir, MbBidir | Mb16x16, MbBackward | Mb16x16, MbForward | Mb16x16]);

    private static ReadOnlySpan<byte> StartCodePrefix => [0, 0, 1];

    private readonly Mpeg4Header _h;
    private readonly bool _autoIdct;
    private int _matrixVersion;
    public override (string Name, string Value)[] ExportedOptions => [("quarter_sample", QuarterSample ? "true" : "false"), ("divx_packed", DivxPacked ? "true" : "false")];
    private byte[] _packed = [];
    private int _packedSize = -1;
    private bool _usingPacked, _gmc;

    public Mpeg4Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        YDcScaleTable = YTable;
        CDcScaleTable = CTable;
        H263Pred = true;
        LowDelay = false;
        Par.ChromaLocation = 1;
        _h = new Mpeg4Header(Par, CodecTag) { ForceLowDelay = options.LowDelay, Width = Width, Height = Height };
        _autoIdct = !options.TryGetValue("idct", out string? idct) || idct is "auto" or "0";
        if (options.FrameThreads && options.Threads > 1 && !ExportVectors && !ExportQuantisers)
        {
            var o = new CodecOptions();
            if (options.BitExact) o["bitexact"] = "1";
            foreach (string name in (ReadOnlySpan<string>)["idct", "skip_idct"]) if (options.TryGetValue(name, out string? value)) o[name] = value;
            StartJobs(options.Threads, () => new Mpeg4Decoder(new() { CodecId = CodecId.Mpeg4 }, o));
        }
        if (par.ExtraData.Length == 0) return;
        var padded = new byte[par.ExtraData.Length + FFConst.InputPadding];
        par.ExtraData.CopyTo(padded, 0);
        var gb = new BitReader(padded, par.ExtraData.Length);
        ParseHeader(ref gb, true);
    }

    // ---------------------------------------------------------------- headers

    protected override int DecodeHeader(ref BitReader gb)
    {
        SkippedLastFrame = false;
        _usingPacked = false;
        if (_packedSize >= 0)
        {
            int size = _packedSize, input = gb.BitsLeft / 8;
            _packedSize = 0;
            if (DivxPacked)
            {
                var d = CurrentPacket.Data;
                int i = d.IndexOf(StartCodePrefix);
                if (i >= 0 && i < input - 3 && d[i + 3] == 0xB0) size = 0;
            }
            if (size != 0 && (DivxPacked || input <= MaxNvopSize))
            {
                gb = new BitReader(_packed.AsSpan(0, size + FFConst.InputPadding), size);
                _usingPacked = true;
            }
            else _packedSize = -1;
        }
        return ParseHeader(ref gb, false);
    }

    private int ParseHeader(ref BitReader gb, bool header)
    {
        var h = _h;
        (h.Width, h.Height, h.Ump4Bug, h.SkippedLastFrame) = (Width, Height, (WorkaroundBugs & BugUmp4) != 0, false);
        int ret = h.Parse(ref gb, header, false);
        (Width, Height) = (h.Width, h.Height);
        ContextReinit |= h.SizeChanged;
        h.SizeChanged = false;
        SkippedLastFrame = h.SkippedLastFrame;
        LowDelay = h.LowDelay;
        DivxPacked = h.DivxPacked;
        (ProgressiveSequence, ProgressiveFrame, QuarterSample) = (h.ProgressiveSequence, h.ProgressiveFrame, h.QuarterSample);
        DataPartitioning = h.DataPartitioning;
        if (h.Studio) return StudioHeader(ret);
        PermuteMatrices(false);
        if (ret != 0 || h.PictType == PictureType.None) return ret;
        (PictType, PictureNumber, QScale, NoRounding, TopFieldFirst) = (h.PictType, h.PictureNumber, h.QScale, h.NoRounding, h.TopFieldFirst);
        PartitionedFrame = DataPartitioning && PictType != PictureType.B;
        (PpTime, PbTime, PpFieldTime, PbFieldTime) = (h.PpTime, h.PbTime, h.PpFieldTime, h.PbFieldTime);
        McSel = false;
        _gmc = PictType == PictureType.S && h.VolSpriteUsage == Mpeg4Header.GmcSprite;
        if (PictType == PictureType.B) InitDirectMv();
        if (AlternateScan != h.AlternateScan)
        {
            AlternateScan = h.AlternateScan;
            InitIntraScans();
        }
        Mpeg2UnquantIntra = h.MpegQuant;
        UnquantInter = h.MpegQuant ? 2 : 0;
        SetEdges();
        return 0;
    }

    private void SetEdges()
    {
        if ((WorkaroundBugs & BugEdge) != 0) (HEdgePos, VEdgePos) = (Width, Height);
    }

    protected override void CopyFrameState(MpvDecoder s)
    {
        base.CopyFrameState(s);
        _h.CopySprite(((Mpeg4Decoder)s)._h);
    }

    private void PermuteMatrices(bool force)
    {
        if (!force && _matrixVersion == _h.MatrixVersion) return;
        _matrixVersion = _h.MatrixVersion;
        for (int i = 0; i < 64; i++) (IntraMatrix[Permutation[i]], InterMatrix[Permutation[i]]) = (_h.IntraMatrix[i], _h.InterMatrix[i]);
    }

    /// <summary>ff_mpeg4_workaround_bugs.</summary>
    protected override void AfterHeader()
    {
        var h = _h;
        if (h.XvidBuild == -1 && h.DivxVersion == -1 && h.LavcBuild == -1)
        {
            if (CodecTag is 0x44495658 or 0x58495658 or 0x34504D52 or 0x34504D5A or 0x50504953) h.XvidBuild = 0; // XVID XVIX RMP4 ZMP4 SIPP
            else if (CodecTag == 0x58564944 && h.VoType == 0 && !h.VolControlParameters) h.DivxVersion = 400; // DIVX
        }
        if (h.XvidBuild >= 0 && h.DivxVersion >= 0) h.DivxVersion = h.DivxBuild = -1;
        if ((WorkaroundBugs & BugAutodetect) != 0)
        {
            int bugs = 0;
            uint xvid = (uint)h.XvidBuild, lavc = (uint)h.LavcBuild;
            int divx = h.DivxVersion;
            if (CodecTag == 0x58495658) bugs |= BugXvidIlace;
            if (CodecTag == 0x34504D55) bugs |= BugUmp4;
            if (divx >= 500 && h.DivxBuild < 1814) bugs |= BugQpelChroma;
            if (divx > 502 && h.DivxBuild < 1814) bugs |= BugQpelChroma2;
            if (xvid <= 3) PaddingBugScore = PaddingBugCertain;
            if (xvid <= 1) bugs |= BugQpelChroma;
            if (xvid <= 12) bugs |= BugEdge;
            if (xvid <= 32) bugs |= BugDcClip;
            if (lavc < 4653) bugs |= BugStdQpel;
            if (lavc < 4655) bugs |= BugDirectBlockSize;
            if (lavc < 4670) bugs |= BugEdge;
            if (lavc <= 4712) bugs |= BugDcClip;
            if ((lavc & 0xFF) >= 100 && h.LavcBuild is > 3621476 and < 3752552 and (< 3752037 or > 3752191)) bugs |= BugIedge;
            if (divx >= 0) bugs |= BugDirectBlockSize;
            if (divx == 501 && h.DivxBuild == 20020416) PaddingBugScore = PaddingBugCertain;
            if ((uint)divx < 500) bugs |= BugEdge;
            if (divx >= 0) bugs |= BugHpelChroma;
            WorkaroundBugs |= bugs;
        }
        if (h.XvidBuild >= 0 && !h.Studio && _autoIdct && Idct == IdctKind.Simple)
        {
            InitIdct(IdctKind.Xvid);
            PermuteMatrices(true);
        }
    }

    /// <summary>ff_mpeg4_frame_end: keeps the B-frame that packed streams store behind a P-frame.</summary>
    protected override void FrameEnd(ReadOnlySpan<byte> data, int size, int bitPosition)
    {
        if (!DivxPacked) return;
        int pos = _usingPacked ? 0 : bitPosition >> 3;
        if (size - pos <= 7) return;
        for (int i = pos; i < size - 4; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1 || data[i + 3] != 0xB6) continue;
            if ((data[i + 4] & 0x40) != 0) return;
            _packedSize = size - pos;
            if (_packed.Length < _packedSize + FFConst.InputPadding) _packed = new byte[(_packedSize + FFConst.InputPadding) * 3 / 2];
            data.Slice(pos, _packedSize).CopyTo(_packed);
            _packed.AsSpan(_packedSize, FFConst.InputPadding).Clear();
            return;
        }
    }

    protected override void ResetState()
    {
        _packedSize = -1;
        base.ResetState();
    }

    private int PrefixLength() => PictType switch
    {
        PictureType.I => 16,
        PictureType.B => Math.Max(Math.Max(_h.FCode, _h.BCode), 2) + 15,
        _ => _h.FCode + 15,
    };

    private int MbNumBits => BitOperations.Log2((uint)(MbNum - 1) | 1) + 1;

    /// <summary>ff_mpeg4_decode_video_packet_header.</summary>
    private int PacketHeader(ref BitReader gb)
    {
        if (gb.Position > gb.SizeInBits - 20) return -1;
        int len = 0;
        while (len < 32 && !gb.ReadBit()) len++;
        if (len != PrefixLength()) return -1;
        var h = _h;
        bool extension = h.Shape != Mpeg4Header.RectShape && gb.ReadBit();
        int num = (int)gb.Read(MbNumBits);
        if (num >= MbNum || num == 0) return -1;
        (MbX, MbY) = (num % MbWidth, num / MbWidth);
        if (h.Shape != Mpeg4Header.BinOnlyShape)
        {
            int q = (int)gb.Read(h.QuantPrecision);
            if (q != 0) QScale = q;
        }
        if (h.Shape == Mpeg4Header.RectShape) extension = gb.ReadBit();
        if (extension)
        {
            while (gb.ReadBit()) { }
            gb.Skip(1 + h.TimeIncrementBits + 1 + 2);
            if (h.Shape != Mpeg4Header.BinOnlyShape)
            {
                gb.Skip(3);
                if (_gmc)
                {
                    StopRecording(); // changes what the whole frame uses
                    if (!h.SpriteTrajectoryPoints(ref gb)) return -1;
                }
                if (PictType != PictureType.I) gb.Skip(3);
                if (PictType == PictureType.B) gb.Skip(3);
            }
        }
        if (h.NewPred) h.ReadNewPred(ref gb);
        return 0;
    }

    protected override int Resync(ref BitReader gb)
    {
        gb.Skip(1);
        gb.AlignToByte();
        if (gb.Peek(16) == 0)
        {
            int pos = gb.Position;
            if (PacketHeader(ref gb) >= 0) return pos;
        }
        gb.Seek(LastResyncPosition);
        gb.AlignToByte();
        for (int left = gb.BitsLeft; left > 16 + 1 + 5 + 5; left -= 8)
        {
            if (gb.Peek(16) == 0)
            {
                var bak = gb;
                int pos = gb.Position;
                if (PacketHeader(ref gb) >= 0) return pos;
                gb = bak;
            }
            gb.Skip(8);
        }
        return -1;
    }

    /// <summary>mpeg4_is_resync: 0, or the macroblock number of the next packet (-1 if damaged).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int IsResync(ref BitReader gb)
    {
        // markers start with a zero bit followed by at least one one, or with stuffing below 0x100
        uint v = gb.Peek(16);
        int count = gb.Position;
        if (v > 0xFF && count + 8 < gb.SizeInBits && v != (0x7F00u << (count & 7) & 0x7F00)) return 0;
        return IsResyncSlow(ref gb);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int IsResyncSlow(ref BitReader gb)
    {
        int count = gb.Position, type = (int)PictType;
        uint v = gb.Peek(16);
        if (PaddingBugWorkaround && !_h.ResyncMarker) return 0;
        while (v <= 0xFF)
        {
            if (PictType == PictureType.B || v >> (8 - type) != 1 || PartitionedFrame) break;
            gb.Skip(8 + type);
            count += 8 + type;
            v = gb.Peek(16);
        }
        if (count + 8 >= gb.SizeInBits) return (v >> 8 | 0x7Fu >> (7 - (count & 7))) == 0x7F ? MbNum : 0;
        if (v != (0x7F00u << (count & 7) & 0x7F00)) return 0;
        var bak = gb;
        gb.Skip(1);
        gb.AlignToByte();
        int len = 0;
        while (len < 32 && !gb.ReadBit()) len++;
        int num = (int)gb.Read(MbNumBits);
        if (num == 0 || num > MbNum || gb.Position + 6 > gb.SizeInBits) num = -1;
        gb = bak;
        return len >= PrefixLength() ? num : 0;
    }

    // ---------------------------------------------------------------- global motion

    private static int RShift(int a, int b) => (a > 0 ? a + ((1 << b) >> 1) : a + ((1 << b) >> 1) - 1) >> b;

    /// <summary>get_amv: the average vector of a macroblock with global motion.</summary>
    private int GetAmv(int n)
    {
        var h = _h;
        int len = 1 << (h.FCode + 4), a = h.SpriteWarpingAccuracy, q = QuarterSample ? 1 : 0, sum;
        if ((WorkaroundBugs & BugAmv) != 0) len >>= q;
        if (h.RealSpriteWarpingPoints == 1)
            sum = h.DivxVersion == 500 && h.DivxBuild == 413 && a >= q ? h.SpriteOffset[n] / (1 << (a - q)) : RShift(h.SpriteOffset[n] * (1 << q), a);
        else
        {
            int dx = h.SpriteDelta[2 * n], dy = h.SpriteDelta[2 * n + 1], shift = h.SpriteShift[0];
            if (n != 0) dy -= 1 << (shift + a + 1);
            else dx -= 1 << (shift + a + 1);
            int mbV = h.SpriteOffset[n] + dx * MbX * 16 + dy * MbY * 16;
            sum = 0;
            for (int y = 0; y < 16; y++)
            {
                int v = mbV + dy * y;
                for (int x = 0; x < 16; x++, v += dx) sum += v >> shift;
            }
            sum = RShift(sum, a + 8 - q);
        }
        return sum < -len ? -len : sum >= len ? len - 1 : sum;
    }

    protected override void McselMotion(Picture r)
    {
        var h = _h;
        var cur = CurPic!;
        int a = h.SpriteWarpingAccuracy, nr = NoRounding ? 1 : 0, line = LineSize, uv = UvLineSize;
        int[] off = h.SpriteOffset, d = h.SpriteDelta;
        if (h.RealSpriteWarpingPoints != 1)
        {
            int ox = off[0] + d[0] * MbX * 16 + d[1] * MbY * 16, oy = off[1] + d[2] * MbX * 16 + d[3] * MbY * 16, round = (1 << (2 * a + 1)) - nr;
            var src = r.B0.AsSpan(r.O0);
            Mpeg4Dsp.Gmc(cur.B0.AsSpan(Dest0), line, src, line, 16, ox, oy, d[0], d[1], d[2], d[3], a + 1, round, HEdgePos, VEdgePos);
            Mpeg4Dsp.Gmc(cur.B0.AsSpan(Dest0 + 8), line, src, line, 16, ox + d[0] * 8, oy + d[2] * 8, d[0], d[1], d[2], d[3], a + 1, round, HEdgePos, VEdgePos);
            ox = off[2] + d[0] * MbX * 8 + d[1] * MbY * 8;
            oy = off[3] + d[2] * MbX * 8 + d[3] * MbY * 8;
            int w = (HEdgePos + 1) >> 1, ht = (VEdgePos + 1) >> 1;
            Mpeg4Dsp.Gmc(cur.B1.AsSpan(Dest1), uv, r.B1.AsSpan(r.O1), uv, 8, ox, oy, d[0], d[1], d[2], d[3], a + 1, round, w, ht);
            Mpeg4Dsp.Gmc(cur.B2.AsSpan(Dest2), uv, r.B2.AsSpan(r.O2), uv, 8, ox, oy, d[0], d[1], d[2], d[3], a + 1, round, w, ht);
            return;
        }
        int mx = off[0], my = off[1];
        int x = Math.Clamp(MbX * 16 + (mx >> (a + 1)), -16, Width), y = Math.Clamp(MbY * 16 + (my >> (a + 1)), -16, Height);
        mx = x == Width ? 0 : mx * (1 << (3 - a));
        my = y == Height ? 0 : my * (1 << (3 - a));
        bool emu = (uint)x >= (uint)Math.Max(HEdgePos - 17, 0) || (uint)y >= (uint)Math.Max(VEdgePos - 17, 0);
        var s = emu ? Emulate(0, r.B0, r.O0, line, 17, 17, x, y, HEdgePos, VEdgePos) : r.B0.AsSpan(r.O0 + y * line + x);
        int ss = emu ? 32 : line;
        if (((mx | my) & 7) != 0)
        {
            Mpeg4Dsp.Gmc1(cur.B0.AsSpan(Dest0), line, s, ss, 16, mx & 15, my & 15, 128 - nr);
            Mpeg4Dsp.Gmc1(cur.B0.AsSpan(Dest0 + 8), line, s[8..], ss, 16, mx & 15, my & 15, 128 - nr);
        }
        else Hpel16(NoRounding ? OpPutNoRnd : OpPut, cur.B0.AsSpan(Dest0), line, s, ss, 16, mx >> 3 & 1 | my >> 2 & 2);

        (mx, my) = (off[2], off[3]);
        int cw = Width >> 1, ch = Height >> 1, ew = HEdgePos >> 1, eh = VEdgePos >> 1;
        x = Math.Clamp(MbX * 8 + (mx >> (a + 1)), -8, cw);
        y = Math.Clamp(MbY * 8 + (my >> (a + 1)), -8, ch);
        mx = x == cw ? 0 : mx * (1 << (3 - a));
        my = y == ch ? 0 : my * (1 << (3 - a));
        emu = (uint)x >= (uint)Math.Max(ew - 9, 0) || (uint)y >= (uint)Math.Max(eh - 9, 0);
        ss = emu ? 32 : uv;
        s = emu ? Emulate(0, r.B1, r.O1, uv, 9, 9, x, y, ew, eh) : r.B1.AsSpan(r.O1 + y * uv + x);
        Mpeg4Dsp.Gmc1(cur.B1.AsSpan(Dest1), uv, s, ss, 8, mx & 15, my & 15, 128 - nr);
        s = emu ? Emulate(0, r.B2, r.O2, uv, 9, 9, x, y, ew, eh) : r.B2.AsSpan(r.O2 + y * uv + x);
        Mpeg4Dsp.Gmc1(cur.B2.AsSpan(Dest2), uv, s, ss, 8, mx & 15, my & 15, 128 - nr);
    }

    // ---------------------------------------------------------------- DC and AC prediction

    /// <summary>mpeg4_pred_dc.</summary>
    private int PredDc(int n, out bool top)
    {
        int i = BlockIndex[n] + ValOff, wrap = n < 4 ? B8Stride : MbStride;
        short[] dc = DcVal;
        int a = dc[i - 1], b = dc[i - 1 - wrap], c = dc[i - wrap];
        if (FirstSliceLine && n != 3)
        {
            if (n != 2) b = c = 1024;
            if (n != 1 && MbX == ResyncMbX) b = a = 1024;
        }
        if (MbX == ResyncMbX && MbY == ResyncMbY + 1 && n is not (1 or 2 or 3)) b = 1024;
        top = Math.Abs(a - b) < Math.Abs(b - c);
        return top ? c : a;
    }

    /// <summary>AVERROR_INVALIDDATA: C stores its low 16 bits when the DC is coded like the AC coefficients.</summary>
    private const int InvalidData = -1094995529;

    /// <summary>mpeg4_get_level_dc.</summary>
    private int LevelDc(int n, int pred, int level)
    {
        int scale = n < 4 ? YDcScale : CDcScale;
        level += (int)((uint)(pred + (scale >> 1)) / (uint)scale);
        int ret = level;
        level *= scale;
        if ((level & ~2047) != 0)
        {
            if ((Detect & (ErrorDetection.Bitstream | ErrorDetection.Aggressive)) != 0 && (level < 0 || level > 2048 + scale)) return InvalidData;
            if (level < 0) level = 0;
            else if ((WorkaroundBugs & BugDcClip) == 0) level = 2047;
        }
        DcVal[BlockIndex[n] + ValOff] = (short)level;
        return ret;
    }

    private int DecodeDc(ref BitReader gb, int n, out bool top)
    {
        int code = gb.ReadVlc(n < 4 ? DcLum : DcChrom), level = 0;
        if (code < 0)
        {
            top = false;
            return -1;
        }
        if (code != 0)
        {
            level = Mpeg4Header.ReadXBits(ref gb, code);
            if (code > 8) gb.Skip(1);
        }
        return LevelDc(n, PredDc(n, out top), level);
    }

    // ---------------------------------------------------------------- blocks

    /// <summary>mpeg4_decode_block; the reader does not advance when the coefficients are damaged.</summary>
    private int DecodeBlock(ref BitReader gb, int n, bool coded, bool intra, bool useDcVlc, bool rvlc)
    {
        var block = Block.AsSpan(n * 64, 64);
        int i = -1, pred = 0, qmul = 1, qadd = 0;
        bool top = false;
        ReadOnlySpan<byte> scan = IntraScan;
        RlTable rl;
        Vlc vlc;
        if (intra)
        {
            if (useDcVlc)
            {
                int level;
                if (PartitionedFrame)
                {
                    int scale = n < 4 ? YDcScale : CDcScale;
                    level = (DcVal[BlockIndex[n] + ValOff] + (scale >> 1)) / scale;
                    top = (PredDirTable[MbX + MbY * MbStride] << n & 32) != 0;
                }
                else
                {
                    level = DecodeDc(ref gb, n, out top);
                    if (level < 0) return -1;
                }
                block[0] = (short)level;
                i = 0;
            }
            else pred = PredDc(n, out top);
            if (!coded) goto notCoded;
            rl = rvlc ? RvlcIntra : RlTable.Mpeg4Intra;
            vlc = rl.Plain;
            if (AcPred) scan = top ? IntraHScan : IntraVScan;
        }
        else
        {
            if (!coded)
            {
                BlockLastIndex[n] = -1;
                return 0;
            }
            rl = rvlc ? RvlcInter : RlTable.H263Inter;
            if (UnquantInter != 0) vlc = rl.Plain;
            else
            {
                (qmul, qadd) = (QScale * 2, (QScale - 1) | 1);
                vlc = rl.Scaled(QScale);
            }
        }

        i = Coefficients(ref gb, block, scan, i, Detect, vlc, rl, rvlc, qmul, qadd);
        if (i < 0) return -1;
        notCoded:
        if (intra)
        {
            if (!useDcVlc)
            {
                block[0] = (short)LevelDc(n, pred, block[0]);
                if (i < 0) i = 0;
            }
            PredAc(block, n, top);
            if (AcPred) i = 63;
        }
        BlockLastIndex[n] = i;
        return 0;
    }

    /// <summary>Reads the coefficients after index i; returns the index of the last one, or -1 without advancing the reader if they are damaged.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Coefficients(ref BitReader gb, Span<short> block, ReadOnlySpan<byte> scan, int i, ErrorDetection detect, Vlc vlc, RlTable rl, bool rvlc, int qmul, int qadd)
    {
        block = block[..64];
        scan = scan[..64];
        var start = gb;
        // the reader's state is in locals, because calls with a reference to it would keep it in memory
        ReadOnlySpan<byte> buf = gb.Buffer;
        gb.GetState(out ulong cache, out int valid, out int next);
        ReadOnlySpan<int> table = vlc.Table;
        int shift = 64 - vlc.Bits;
        while (true)
        {
            if (valid < 32)
            {
                if ((uint)next + 8 <= (uint)buf.Length)
                {
                    cache |= BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(next, 8)) >> valid;
                    next += (63 - valid) >> 3;
                    valid |= 56;
                }
                else
                {
                    gb.SetState(cache, valid, next);
                    gb.Ensure(32);
                    gb.GetState(out cache, out valid, out next);
                }
            }
            int e = table[(int)(cache >> shift)], len = (sbyte)e;
            if (len < 0)
            {
                cache <<= 64 - shift;
                valid -= 64 - shift;
                do
                {
                    e = table[(e >> 8) + (int)(cache >> (64 + len))];
                    int bits = -len;
                    len = (sbyte)e;
                    if (len >= 0) break;
                    cache <<= bits;
                    valid -= bits;
                } while (true);
            }
            cache <<= len;
            int level = e >> 16, run = e >> 8 & 0xFF;
            if (level > 0)
            {
                int sign = (int)((long)cache >> 63);
                cache <<= 1;
                valid -= len + 1;
                level = (level ^ sign) - sign;
            }
            else
            {
                gb.SetState(cache, valid - len, next);
                if (!DecodeEscape(ref gb, detect, e >> 8, vlc, rl, rvlc, qmul, qadd, out int r, out int l))
                {
                    gb = start;
                    return -1;
                }
                (run, level) = (r, l);
                gb.GetState(out cache, out valid, out next);
            }
            i += run;
            if ((uint)i > 62)
            {
                // the run of the last coefficient is larger by 192
                i -= 192;
                if ((uint)i > 63)
                {
                    gb = start;
                    return -1;
                }
                block[scan[i]] = (short)level;
                gb.SetState(cache, valid, next);
                return i;
            }
            block[scan[i]] = (short)level;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool DecodeEscape(ref BitReader br, ErrorDetection detect, int sym, Vlc vlc, RlTable rl, bool rvlc, int qmul, int qadd, out int run, out int level)
    {
        run = level = 0;
        if (sym < 0) return false;
        if (rvlc)
        {
            if (!br.ReadBit()) return false;
            run = br.ReadBit() ? 193 : 1;
            run += (int)br.Read(6);
            if (!br.ReadBit()) return false;
            level = (int)br.Read(11) * qmul + qadd;
            if (br.Read(5) != 0x10) return false;
            if (br.ReadBit()) level = -level;
            return true;
        }
        bool second = br.ReadBit();
        if (second && br.ReadBit())
        {
            run = br.ReadBit() ? 193 : 1;
            run += (int)br.Read(6);
            bool ignore = (detect & ErrorDetection.IgnoreErrors) != 0;
            if (!br.ReadBit() && (!ignore || br.BitsLeft <= 0)) return false;
            level = br.ReadSigned(12);
            if (!br.ReadBit() && (!ignore || br.BitsLeft <= 0)) return false;
            level = level > 0 ? level * qmul + qadd : level * qmul - qadd;
            if (level is > 2560 or < -2560 && (detect & (ErrorDetection.Bitstream | ErrorDetection.Aggressive)) != 0) return false;
            level = Math.Clamp(level, -2048, 2047);
            return true;
        }
        // first (0) and second (10) escape: another code with a larger level or run
        sym = br.ReadVlc(vlc);
        run = sym & 0xFF;
        level = sym >> 8;
        if (level <= 0) return false;
        int last = run >= 192 ? 256 : 0;
        if (second) run += rl.MaxRun[last + level / qmul] + 1;
        else level += rl.MaxLevel[last + ((run - 1) & 63)] * qmul;
        if (br.ReadBit()) level = -level;
        return true;
    }

    // ---------------------------------------------------------------- partitions

    private static ReadOnlySpan<sbyte> QuantTab => [-1, -2, 1, 2];

    private void DecodeDquant(ref BitReader gb) => SetQScale(QScale + QuantTab[(int)gb.Read(2)]);

    /// <summary>Reads the vector of a block with prediction; false on error.</summary>
    private bool ReadVector(ref BitReader gb, int block, out int mx, out int my)
    {
        int pred = PredMotion(block, 0);
        my = 0;
        mx = DecodeMotion(ref gb, X(pred), _h.FCode);
        if (mx >= BadVector) return false;
        my = DecodeMotion(ref gb, Y(pred), _h.FCode);
        return my < BadVector;
    }

    private bool ReadPartitionDc(ref BitReader gb, int xy)
    {
        int dir = 0;
        for (int i = 0; i < 6; i++)
        {
            if (DecodeDc(ref gb, i, out bool top) < 0) return false;
            dir = dir << 1 | (top ? 1 : 0);
        }
        PredDirTable[xy] = (byte)dir;
        return true;
    }

    /// <summary>mpeg4_decode_partition_a: the number of macroblocks or a negative value.</summary>
    private int PartitionA(ref BitReader gb)
    {
        int num = 0;
        var cur = CurPic!;
        FirstSliceLine = true;
        for (; MbY < MbHeight; MbY++)
        {
            InitBlockIndex();
            for (; MbX < MbWidth; MbX++)
            {
                int xy = MbX + MbY * MbStride, cbpc;
                num++;
                UpdateBlockIndex();
                if (MbX == ResyncMbX && MbY == ResyncMbY + 1) FirstSliceLine = false;
                if (PictType == PictureType.I)
                {
                    do
                    {
                        if (gb.Peek(19) == DcMarker) return num - 1;
                        cbpc = gb.ReadVlc(H263Vlc.IntraMcbpc);
                        if (cbpc < 0) return -1;
                    } while (cbpc == 8);
                    CbpTable[xy] = (byte)(cbpc & 3);
                    cur.MbType[xy] = MbIntra;
                    MbIntraFlag = true;
                    if ((cbpc & 4) != 0) DecodeDquant(ref gb);
                    cur.QScale[xy] = (byte)QScale;
                    MbIntraTable[xy] = 1;
                    if (!ReadPartitionDc(ref gb, xy)) return -1;
                    continue;
                }
                bool skip = false;
                do
                {
                    uint bits = gb.Peek(17);
                    if (bits == MotionMarker) return num - 1;
                    gb.Skip(1);
                    skip = (bits & 0x10000) != 0;
                    if (skip)
                    {
                        cbpc = 0;
                        break;
                    }
                    cbpc = gb.ReadVlc(H263Vlc.InterMcbpc);
                    if (cbpc < 0) return -1;
                } while (cbpc == 20);
                if (skip)
                {
                    cur.MbType[xy] = MbSkip | Mb16x16 | MbForward | (_gmc ? MbGmc : 0);
                    SetMotionVal(0, _gmc ? Pack(GetAmv(0), GetAmv(1)) : 0);
                    CleanIntraTableEntries(xy);
                    continue;
                }
                CbpTable[xy] = (byte)(cbpc & (8 + 3));
                MbIntraFlag = (cbpc & 4) != 0;
                if (MbIntraFlag)
                {
                    cur.MbType[xy] = MbIntra;
                    MbIntraTable[xy] = 1;
                    SetMotionVal(0, 0);
                    continue;
                }
                CleanIntraTableEntries(xy);
                McSel = _gmc && (cbpc & 16) == 0 && gb.ReadBit();
                if ((cbpc & 16) == 0)
                {
                    int mx, my;
                    if (McSel)
                    {
                        (mx, my) = (GetAmv(0), GetAmv(1));
                        cur.MbType[xy] = Mb16x16 | MbGmc | MbForward;
                    }
                    else
                    {
                        if (!ReadVector(ref gb, 0, out mx, out my)) return -1;
                        cur.MbType[xy] = Mb16x16 | MbForward;
                    }
                    SetMotionVal(0, Pack(mx, my));
                    continue;
                }
                cur.MbType[xy] = Mb8x8 | MbForward;
                for (int i = 0; i < 4; i++)
                {
                    if (!ReadVector(ref gb, i, out int mx, out int my)) return -1;
                    cur.MotionVal[0][BlockIndex[i] + MvOff] = Pack(mx, my);
                }
            }
            MbX = 0;
        }
        return num;
    }

    /// <summary>mpeg4_decode_partition_b.</summary>
    private int PartitionB(ref BitReader gb, int count)
    {
        int num = 0;
        var cur = CurPic!;
        MbX = ResyncMbX;
        FirstSliceLine = true;
        for (MbY = ResyncMbY; num < count; MbY++)
        {
            InitBlockIndex();
            for (; num < count && MbX < MbWidth; MbX++)
            {
                int xy = MbX + MbY * MbStride, cbpy;
                num++;
                UpdateBlockIndex();
                if (MbX == ResyncMbX && MbY == ResyncMbY + 1) FirstSliceLine = false;
                if (PictType == PictureType.I)
                {
                    bool pred = gb.ReadBit();
                    cbpy = gb.ReadVlc(H263Vlc.Cbpy);
                    if (cbpy < 0) return -1;
                    CbpTable[xy] |= (byte)(cbpy << 2);
                    if (pred) cur.MbType[xy] |= MbAcPred;
                }
                else if ((cur.MbType[xy] & IntraMask) != 0)
                {
                    bool pred = gb.ReadBit();
                    cbpy = gb.ReadVlc(H263Vlc.Cbpy);
                    if (cbpy < 0) return -1;
                    if ((CbpTable[xy] & 8) != 0) DecodeDquant(ref gb);
                    cur.QScale[xy] = (byte)QScale;
                    if (!ReadPartitionDc(ref gb, xy)) return -1;
                    CbpTable[xy] = (byte)(CbpTable[xy] & 3 | cbpy << 2);
                    if (pred) cur.MbType[xy] |= MbAcPred;
                }
                else if ((cur.MbType[xy] & MbSkip) != 0)
                {
                    cur.QScale[xy] = (byte)QScale;
                    CbpTable[xy] = 0;
                }
                else
                {
                    cbpy = gb.ReadVlc(H263Vlc.Cbpy);
                    if (cbpy < 0) return -1;
                    if ((CbpTable[xy] & 8) != 0) DecodeDquant(ref gb);
                    cur.QScale[xy] = (byte)QScale;
                    CbpTable[xy] = (byte)(CbpTable[xy] & 3 | (cbpy ^ 0xf) << 2);
                }
            }
            if (num >= count) return 0;
            MbX = 0;
        }
        return 0;
    }

    protected override int DecodePartitions(ref BitReader gb)
    {
        bool intra = PictType == PictureType.I;
        int error = intra ? DcError | MvError : MvError, end = intra ? DcEnd | MvEnd : MvEnd;
        int num = PartitionA(ref gb);
        if (num <= 0 || ResyncMbX + ResyncMbY * MbWidth + num > MbNum)
        {
            AddSlice(ResyncMbX, ResyncMbY, MbX, MbY, error);
            return -1;
        }
        MbNumLeft = num;
        if (intra)
        {
            while (gb.Peek(9) == 1) gb.Skip(9);
            if (gb.Read(19) != DcMarker) return -1;
        }
        else
        {
            while (gb.Peek(10) == 1) gb.Skip(10);
            if (gb.Read(17) != MotionMarker) return -1;
        }
        AddSlice(ResyncMbX, ResyncMbY, MbX - 1, MbY, end);
        int ret = PartitionB(ref gb, num);
        if (PictType == PictureType.P) AddSlice(ResyncMbX, ResyncMbY, ret < 0 ? MbX : MbX - 1, MbY, ret < 0 ? DcError : DcEnd);
        return ret;
    }

    /// <summary>mpeg4_decode_partitioned_mb.</summary>
    private int DecodePartitionedMb(ref BitReader gb)
    {
        var cur = CurPic!;
        int xy = MbX + MbY * MbStride, type = cur.MbType[xy], cbp = CbpTable[xy];
        bool dcVlc = QScale < _h.IntraDcThreshold;
        if (cur.QScale[xy] != QScale) SetQScale(cur.QScale[xy]);
        if (PictType is PictureType.P or PictureType.S)
        {
            for (int i = 0; i < 4; i++)
            {
                int v = cur.MotionVal[0][BlockIndex[i] + MvOff];
                (Mv[2 * i], Mv[2 * i + 1]) = (X(v), Y(v));
            }
            MbIntraFlag = (type & IntraMask) != 0;
            if ((type & MbSkip) != 0)
            {
                BlockLastIndex.AsSpan().Fill(-1);
                (MvDir, MvType) = (DirForward, Mv16x16);
                McSel = _gmc;
                MbSkipped = !_gmc;
                cur.MbSkip[xy] = _gmc ? (byte)0 : (byte)1;
            }
            else if (MbIntraFlag) AcPred = (type & MbAcPred) != 0;
            else (MvDir, MvType) = (DirForward, (type & Mb8x8) != 0 ? Mv8x8 : Mv16x16);
        }
        else
        {
            MbIntraFlag = true;
            AcPred = (type & MbAcPred) != 0;
        }
        if ((type & MbSkip) == 0)
        {
            Block.AsSpan().Clear();
            for (int i = 0; i < 6; i++, cbp += cbp)
                if (DecodeBlock(ref gb, i, (cbp & 32) != 0, MbIntraFlag, dcVlc, _h.Rvlc) < 0) return SliceError;
        }
        if (--MbNumLeft <= 0) return IsResync(ref gb) != 0 ? SliceEnd : SliceNoEnd;
        return IsResync(ref gb) != 0 && CbpTable[xy + (MbX + 1 == MbWidth ? 2 : 1)] != 0 ? SliceEnd : SliceOk;
    }

    // ---------------------------------------------------------------- macroblocks

    protected override int DecodeMb(ref BitReader gb)
    {
        if (PartitionedFrame) return DecodePartitionedMb(ref gb);
        int xy = MbX + MbY * MbStride, cbpc, cbp;
        bool dquant;
        var cur = CurPic!;
        if (PictType is PictureType.P or PictureType.S)
        {
            do
            {
                if (gb.ReadBit())
                {
                    MbIntraFlag = false;
                    BlockLastIndex.AsSpan().Fill(-1);
                    (MvDir, MvType) = (DirForward, Mv16x16);
                    McSel = _gmc;
                    MbSkipped = !_gmc;
                    if (_gmc)
                    {
                        cur.MbType[xy] = MbSkip | MbGmc | Mb16x16 | MbForward;
                        (Mv[0], Mv[1]) = (GetAmv(0), GetAmv(1));
                        cur.MbSkip[xy] = 0;
                    }
                    else
                    {
                        cur.MbType[xy] = MbSkip | Mb16x16 | MbForward;
                        Mv[0] = Mv[1] = 0;
                        cur.MbSkip[xy] = 1;
                    }
                    return EndOfMb(ref gb, xy);
                }
                cbpc = gb.ReadVlc(H263Vlc.InterMcbpc);
                if (cbpc < 0) return SliceError;
            } while (cbpc == 20);
            dquant = (cbpc & 8) != 0;
            MbIntraFlag = (cbpc & 4) != 0;
            if (MbIntraFlag) return DecodeIntraMb(ref gb, xy, cbpc, dquant);
            Block.AsSpan().Clear();
            McSel = _gmc && (cbpc & 16) == 0 && gb.ReadBit();
            int cbpy = gb.ReadVlc(H263Vlc.Cbpy) ^ 0xF;
            if (cbpy < 0) return SliceError;
            cbp = cbpc & 3 | cbpy << 2;
            if (dquant) DecodeDquant(ref gb);
            if (!ProgressiveSequence && (cbp != 0 || (WorkaroundBugs & BugXvidIlace) != 0)) InterlacedDct = gb.ReadBit();
            MvDir = DirForward;
            if ((cbpc & 16) == 0)
            {
                MvType = Mv16x16;
                if (McSel)
                {
                    cur.MbType[xy] = MbGmc | Mb16x16 | MbForward;
                    (Mv[0], Mv[1]) = (GetAmv(0), GetAmv(1));
                }
                else if (!ProgressiveSequence && gb.ReadBit())
                {
                    cur.MbType[xy] = Mb16x8 | MbForward | MbInterlaced;
                    MvType = MvField;
                    FieldSelect[0] = gb.ReadBit();
                    FieldSelect[1] = gb.ReadBit();
                    int pred = PredMotion(0, 0);
                    for (int i = 0; i < 2; i++)
                    {
                        int mx = DecodeMotion(ref gb, X(pred), _h.FCode);
                        if (mx >= BadVector) return SliceError;
                        int my = DecodeMotion(ref gb, Y(pred) / 2, _h.FCode);
                        if (my >= BadVector) return SliceError;
                        (Mv[2 * i], Mv[2 * i + 1]) = (mx, my);
                    }
                }
                else
                {
                    cur.MbType[xy] = Mb16x16 | MbForward;
                    if (!ReadVector(ref gb, 0, out Mv[0], out Mv[1])) return SliceError;
                }
            }
            else
            {
                cur.MbType[xy] = Mb8x8 | MbForward;
                MvType = Mv8x8;
                for (int i = 0; i < 4; i++)
                {
                    if (!ReadVector(ref gb, i, out int mx, out int my)) return SliceError;
                    (Mv[2 * i], Mv[2 * i + 1]) = (mx, my);
                    cur.MotionVal[0][BlockIndex[i] + MvOff] = Pack(mx, my);
                }
            }
        }
        else if (PictType == PictureType.B)
        {
            MbIntraFlag = McSel = false;
            if (MbX == 0) LastMv.AsSpan().Clear();
            MbSkipped = NextPic!.MbSkip[xy] != 0;
            if (MbSkipped)
            {
                BlockLastIndex.AsSpan().Fill(-1);
                (MvDir, MvType) = (DirForward, Mv16x16);
                Mv[0] = Mv[1] = Mv[8] = Mv[9] = 0;
                cur.MbType[xy] = MbSkip | Mb16x16 | MbForward;
                return EndOfMb(ref gb, xy);
            }
            if (!ReadBMb(ref gb, xy, out cbp)) return SliceError;
        }
        else
        {
            do
            {
                cbpc = gb.ReadVlc(H263Vlc.IntraMcbpc);
                if (cbpc < 0) return SliceError;
            } while (cbpc == 8);
            MbIntraFlag = true;
            return DecodeIntraMb(ref gb, xy, cbpc, (cbpc & 4) != 0);
        }

        if (cbp == 0) BlockLastIndex.AsSpan().Fill(-1);
        else for (int i = 0; i < 6; i++, cbp += cbp)
            if (DecodeBlock(ref gb, i, (cbp & 32) != 0, false, false, false) < 0) return SliceError;
        return EndOfMb(ref gb, xy);
    }

    private int DecodeIntraMb(ref BitReader gb, int xy, int cbpc, bool dquant)
    {
        AcPred = gb.ReadBit();
        CurPic!.MbType[xy] = AcPred ? MbIntra | MbAcPred : MbIntra;
        int cbpy = gb.ReadVlc(H263Vlc.Cbpy);
        if (cbpy < 0) return SliceError;
        int cbp = cbpc & 3 | cbpy << 2;
        bool dcVlc = QScale < _h.IntraDcThreshold;
        if (dquant) DecodeDquant(ref gb);
        if (!ProgressiveSequence) InterlacedDct = gb.ReadBit();
        Block.AsSpan().Clear();
        for (int i = 0; i < 6; i++, cbp += cbp)
            if (DecodeBlock(ref gb, i, (cbp & 32) != 0, true, dcVlc, false) < 0) return SliceError;
        return EndOfMb(ref gb, xy);
    }

    private int EndOfMb(ref BitReader gb, int xy)
    {
        int next = IsResync(ref gb);
        if (next == 0) return SliceOk;
        if (MbX + MbY * MbWidth + 1 > next && (Detect & ErrorDetection.Aggressive) != 0) return SliceError;
        if (MbX + MbY * MbWidth + 1 >= next) return SliceEnd;
        return PictType == PictureType.B && NextPic!.MbSkip[xy + (MbX + 1 == MbWidth ? 2 : 1)] != 0 ? SliceOk : SliceEnd;
    }

    private bool ReadBMb(ref BitReader gb, int xy, out int cbp)
    {
        cbp = 0;
        int type;
        if (gb.ReadBit()) type = MbDirect | MbSkip | MbBidir;
        else
        {
            bool noCbp = gb.ReadBit();
            type = gb.ReadVlc(MbTypeB);
            if (type < 0) return false;
            if (!noCbp)
            {
                Block.AsSpan().Clear();
                cbp = (int)gb.Read(6);
            }
            bool direct = (type & MbDirect) != 0;
            if (!direct && cbp != 0 && gb.ReadBit()) SetQScale(QScale + gb.ReadBit1() * 4 - 2);
            if (!ProgressiveSequence)
            {
                if (cbp != 0) InterlacedDct = gb.ReadBit();
                if (!direct && gb.ReadBit())
                {
                    type = (type | Mb16x8 | MbInterlaced) & ~Mb16x16;
                    if ((type & MbForward) != 0)
                    {
                        FieldSelect[0] = gb.ReadBit();
                        FieldSelect[1] = gb.ReadBit();
                    }
                    if ((type & MbBackward) != 0)
                    {
                        FieldSelect[2] = gb.ReadBit();
                        FieldSelect[3] = gb.ReadBit();
                    }
                }
            }
            MvDir = 0;
            if (!direct)
            {
                bool field = (type & MbInterlaced) != 0;
                MvType = field ? MvField : Mv16x16;
                if ((type & MbForward) != 0)
                {
                    MvDir = DirForward;
                    ReadBVectors(ref gb, 0, field, _h.FCode);
                }
                if ((type & MbBackward) != 0)
                {
                    MvDir |= DirBackward;
                    ReadBVectors(ref gb, 1, field, _h.BCode);
                }
            }
        }
        if ((type & MbDirect) != 0)
        {
            int mx = 0, my = 0;
            if ((type & MbSkip) == 0)
            {
                mx = DecodeMotion(ref gb, 0, 1);
                my = DecodeMotion(ref gb, 0, 1);
            }
            MvDir = DirForward | DirBackward | DirDirect;
            type |= SetDirectMv(mx, my);
        }
        CurPic!.MbType[xy] = type;
        return true;
    }

    private void ReadBVectors(ref BitReader gb, int dir, bool field, int code)
    {
        int[] last = LastMv, mv = Mv;
        int l = dir * 4, m = dir * 8;
        if (!field)
        {
            int mx = DecodeMotion(ref gb, last[l], code), my = DecodeMotion(ref gb, last[l + 1], code);
            last[l] = last[l + 2] = mv[m] = mx;
            last[l + 1] = last[l + 3] = mv[m + 1] = my;
            return;
        }
        for (int i = 0; i < 4; i += 2)
        {
            int mx = DecodeMotion(ref gb, last[l + i], code), my = DecodeMotion(ref gb, last[l + i + 1] / 2, code);
            last[l + i] = mv[m + i] = mx;
            mv[m + i + 1] = my;
            last[l + i + 1] = my * 2;
        }
    }

    private void SetOneDirect(int mx, int my, int i)
    {
        int v = NextPic!.MotionVal[0][BlockIndex[i] + MvOff], x = X(v), y = Y(v), pp = PpTime, pb = PbTime;
        int[] mv = Mv;
        short[] t = DirectScaleMv;
        bool small = (uint)(x + 32) < 64;
        int f = (small ? t[x + 32] : x * pb / pp) + mx;
        mv[2 * i] = f;
        mv[8 + 2 * i] = mx != 0 ? f - x : small ? t[64 + x + 32] : x * (pb - pp) / pp;
        small = (uint)(y + 32) < 64;
        f = (small ? t[y + 32] : y * pb / pp) + my;
        mv[2 * i + 1] = f;
        mv[9 + 2 * i] = my != 0 ? f - y : small ? t[64 + y + 32] : y * (pb - pp) / pp;
    }

    /// <summary>ff_mpeg4_set_direct_mv.</summary>
    private int SetDirectMv(int mx, int my)
    {
        int mb = MbX + MbY * MbStride, type = NextPic!.MbType[mb];
        int[] mv = Mv;
        if ((type & Mb8x8) != 0)
        {
            MvType = Mv8x8;
            for (int i = 0; i < 4; i++) SetOneDirect(mx, my, i);
            return MbDirect | Mb8x8 | MbBidir;
        }
        if ((type & MbInterlaced) != 0)
        {
            MvType = MvField;
            for (int i = 0; i < 2; i++)
            {
                int sel = NextPic.RefIndex[4 * mb + 2 * i], d = TopFieldFirst ? i - sel : sel - i, pp = (ushort)(PpFieldTime + d), pb = (ushort)(PbFieldTime + d);
                FieldSelect[i] = sel != 0;
                FieldSelect[2 + i] = i != 0;
                int v = PFieldMvTable[2 * mb + i], x = X(v), y = Y(v);
                if (pp == 0) pp = 1; // cannot happen with valid field times
                mv[2 * i] = x * pb / pp + mx;
                mv[2 * i + 1] = y * pb / pp + my;
                mv[8 + 2 * i] = mx != 0 ? mv[2 * i] - x : x * (pb - pp) / pp;
                mv[9 + 2 * i] = my != 0 ? mv[2 * i + 1] - y : y * (pb - pp) / pp;
            }
            return MbDirect | Mb16x8 | MbBidir | MbInterlaced;
        }
        SetOneDirect(mx, my, 0);
        for (int i = 1; i < 4; i++) (mv[2 * i], mv[2 * i + 1], mv[8 + 2 * i], mv[9 + 2 * i]) = (mv[0], mv[1], mv[8], mv[9]);
        MvType = (WorkaroundBugs & BugDirectBlockSize) != 0 || !QuarterSample ? Mv16x16 : Mv8x8;
        return MbDirect | Mb16x16 | MbBidir;
    }
}
