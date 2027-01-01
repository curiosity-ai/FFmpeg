// Port of libavcodec/vp9.c and libavcodec/bsf/vp9_superframe_split.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

/// <summary>
/// VP9 decoder, profiles 0 to 3. Pictures are allocated with whole 64x64 superblocks, so blocks that overhang the picture are
/// reconstructed in place.
/// </summary>
internal sealed partial class Vp9Decoder : Decoder
{
    public Vp9Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (options.FrameThreads && options.Threads > 1) StartJobs(options.Threads);
        else if (options.SliceThreads && options.Threads > 1) StartSlices(options.Threads);
    }

    private const int SyncCode = 0x498342;
    private const int TxSwitchable = 4, FilterSwitchable = 4;
    private const int PredSingleRef = 0, PredCompRef = 1, PredSwitchable = 2;
    private const int InvalidScale = 0xffff;
    private const int CoefProbSize = 4 * 2 * 2 * 6 * 6 * 3, WorkCoefProbSize = 4 * 2 * 2 * 6 * 6 * 11;

    /// <summary>Motion data of an 8x8 block. Vectors are packed: x in the low half, y in the high half.</summary>
    private struct MvRef
    {
        public int Mv0, Mv1;
        public sbyte Ref0, Ref1;
    }

    private sealed class Picture
    {
        public readonly Frame Frame = new();
        public byte[] SegMap = [];
        public MvRef[] Mv = [];
        public bool InUse;
        /// <summary>Finished lines, if frame threads are used.</summary>
        public readonly RowProgress Progress = new();
        private int _holds;

        public bool Held => Volatile.Read(ref _holds) != 0;
        /// <summary>A job needs the picture.</summary>
        public void AddHold() => Interlocked.Increment(ref _holds);
        public void ReleaseHold() => Interlocked.Decrement(ref _holds);
    }

    /// <summary>Features and derived values of one segment.</summary>
    private struct Segment
    {
        public bool QEnabled, LfEnabled, RefEnabled, SkipEnabled;
        public int QVal, LfVal, RefVal;
        public int YDc, YAc, UvDc, UvAc;
    }

    /// <summary>The frame header fields that persist between frames.</summary>
    private sealed class Header
    {
        public bool Keyframe, LastKeyframe, Invisible, ErrorRes, IntraOnly, UseLastFrameMvs, RefreshCtx, ParallelMode, HighPrecisionMvs, AllowCompInter, Lossless;
        public int ResetCtx, RefreshRefMask, FrameCtxId, FilterMode, FixCompRef, VarCompRef0, VarCompRef1, CompPredMode, TxfmMode;
        public int FilterLevel, Sharpness = -1, YacQi, YdcDelta, UvdcDelta, UvacDelta;
        public bool LfDeltaEnabled, SegEnabled, SegUpdateMap, SegTemporal, SegAbsolute;
        public int Log2TileCols, Log2TileRows;
        public int Profile, Bpp = 8, SsH = 1, SsV = 1, ColorSpace, ColorRange;
        public PixelFormat Format = PixelFormat.None;
        public readonly int[] RefIdx = new int[3];
        public readonly bool[] SignBias = new bool[3];
        public readonly int[] LfRef = new int[4], LfMode = new int[2];
        public readonly byte[] SegProb = new byte[7], SegPredProb = new byte[3];
        public readonly Segment[] Seg = new Segment[8];
        /// <summary>[segment 8][reference 4][mode 2].</summary>
        public readonly byte[] LfLevel = new byte[64];

        public void CopyFrom(Header s)
        {
            (Keyframe, LastKeyframe, Invisible, ErrorRes, IntraOnly, UseLastFrameMvs) = (s.Keyframe, s.LastKeyframe, s.Invisible, s.ErrorRes, s.IntraOnly, s.UseLastFrameMvs);
            (RefreshCtx, ParallelMode, HighPrecisionMvs, AllowCompInter, Lossless) = (s.RefreshCtx, s.ParallelMode, s.HighPrecisionMvs, s.AllowCompInter, s.Lossless);
            (ResetCtx, RefreshRefMask, FrameCtxId, FilterMode, FixCompRef) = (s.ResetCtx, s.RefreshRefMask, s.FrameCtxId, s.FilterMode, s.FixCompRef);
            (VarCompRef0, VarCompRef1, CompPredMode, TxfmMode) = (s.VarCompRef0, s.VarCompRef1, s.CompPredMode, s.TxfmMode);
            (FilterLevel, Sharpness, YacQi, YdcDelta, UvdcDelta, UvacDelta) = (s.FilterLevel, s.Sharpness, s.YacQi, s.YdcDelta, s.UvdcDelta, s.UvacDelta);
            (LfDeltaEnabled, SegEnabled, SegUpdateMap, SegTemporal, SegAbsolute) = (s.LfDeltaEnabled, s.SegEnabled, s.SegUpdateMap, s.SegTemporal, s.SegAbsolute);
            (Log2TileCols, Log2TileRows, Profile, Bpp, SsH, SsV, ColorSpace, ColorRange, Format) =
                (s.Log2TileCols, s.Log2TileRows, s.Profile, s.Bpp, s.SsH, s.SsV, s.ColorSpace, s.ColorRange, s.Format);
            s.RefIdx.CopyTo(RefIdx, 0);
            s.SignBias.CopyTo(SignBias, 0);
            s.LfRef.CopyTo(LfRef, 0);
            s.LfMode.CopyTo(LfMode, 0);
            s.SegProb.CopyTo(SegProb, 0);
            s.SegPredProb.CopyTo(SegPredProb, 0);
            s.Seg.CopyTo(Seg, 0);
            s.LfLevel.CopyTo(LfLevel, 0);
        }
    }

    private Header _h = new();
    private PtsCorrection _ptsCorrection = new();

    private readonly List<Picture> _pictures = [];
    private readonly Picture?[] _refs = new Picture?[8], _nextRefs = new Picture?[8];
    private Picture? _cur, _refSegMap, _refMvPair;

    private int _w, _h2, _cols, _rows, _sbCols, _sbRows, _size;
    private bool _intraFrame;   // key frame or intra only
    private int _lastSharpness = -1;

    /// <summary>The four saved contexts: other probabilities, then 3 coefficient probabilities per context.</summary>
    private readonly byte[][] _ctxProb = [new byte[Vp9Tables.ProbSize], new byte[Vp9Tables.ProbSize], new byte[Vp9Tables.ProbSize], new byte[Vp9Tables.ProbSize]];
    private readonly byte[][] _ctxCoef = [new byte[CoefProbSize], new byte[CoefProbSize], new byte[CoefProbSize], new byte[CoefProbSize]];
    private readonly byte[] _prob = new byte[Vp9Tables.ProbSize];
    private readonly byte[] _coefProb = new byte[WorkCoefProbSize];
    private readonly uint[] _counts = new uint[Vp9Tables.CountSize];

    // above contexts of the whole picture width
    private byte[] _aboveMode = [], _aboveYNnz = [], _aboveSegPred = [];
    /// <summary>
    /// What later blocks need to know about the block in each 8x8 column, a byte each (see CtxPartition and following), so that a block writes all of it at once.
    /// The modes of intra frames are in <see cref="_aboveMode"/>, because these have two per column.
    /// </summary>
    private ulong[] _aboveCtx = [];
    private readonly byte[][] _aboveUvNnz = [[], []];
    /// <summary>[column in 4 sample units][2].</summary>
    private int[] _aboveMv = [];
    // left contexts of a superblock
    private readonly byte[] _leftMode = new byte[16], _leftYNnz = new byte[16], _leftSegPred = new byte[8];
    private readonly ulong[] _leftCtx = new ulong[8];
    private readonly byte[][] _leftUvNnz = [new byte[16], new byte[16]];
    private readonly int[] _leftMv = new int[32];

    /// <summary>Unfiltered last sample row of the superblock row above, per plane.</summary>
    private readonly byte[][] _intraPred = [[], [], []];

    private readonly VpxRacBuffer _racBuffer = new();
    private readonly VpxRac[] _tileRac = new VpxRac[4 * 64];
    private readonly Vp9Mc _mc = new();
    private readonly Vp9Intra _intra = new();
    private readonly Vp9Itxfm _itxfm = new();
    private readonly Vp9LoopFilter _lf = new();
    private int _tileColStart;
    private bool _badReference;

    protected override void ResetState()
    {
        Array.Clear(_refs);
        Array.Clear(_nextRefs);
        Array.Clear(_checkedSize);
        _cur = _refSegMap = _refMvPair = null;
        _ptsCorrection = new();
        Sweep();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sliceThreads?.Dispose();
            ResetState();
        }
        base.Dispose(disposing);
    }

    // --- pictures ---

    /// <summary>Returns the pictures that are no longer referenced to the pool.</summary>
    private void Sweep()
    {
        foreach (var p in _pictures)
        {
            if (!p.InUse || p.Held || p == _cur || p == _refSegMap || p == _refMvPair || Array.IndexOf(_refs, p) >= 0) continue;
            p.Frame.Unref();
            p.InUse = false;
        }
    }

    private Picture NewPicture()
    {
        Picture? pic = null;
        foreach (var p in _pictures)
            if (!p.InUse) { pic = p; break; }
        if (pic is null) _pictures.Add(pic = new());
        int aw = (_w + 63) & ~63, ah = (_h2 + 63) & ~63;
        pic.Frame.AllocVideo(_h.Format, aw, ah, pool: Pictures);
        (pic.Frame.Width, pic.Frame.Height) = (_w, _h2);
        pic.InUse = true;
        pic.Progress.Reset();
        ImageUtil.SetProps(pic.Frame, Par);
        int n = 64 * _sbCols * _sbRows;
        // unset entries are read (as reference 0 with a zero vector), so they must be cleared
        if (pic.SegMap.Length != n)
        {
            pic.SegMap = new byte[n];
            pic.Mv = new MvRef[n];
        }
        else
        {
            pic.SegMap.AsSpan().Clear();
            pic.Mv.AsSpan().Clear();
        }
        return pic;
    }

    // --- packets ---

    protected override void Decode(Packet packet)
    {
        if (_jobs is null)
        {
            DecodePacket(packet);
            return;
        }
        // as many packets are in flight as there are jobs, so the next one in turn has ended
        _job = _jobs[_nextJob];
        _nextJob = (_nextJob + 1) % _jobs.Length;
        try { DecodePacket(packet); }
        finally
        {
            DropWork();
            if (_job.Works.Count > 0) SubmitJob(_job);
        }
    }

    private void DecodePacket(Packet packet)
    {
        var data = packet.PaddedData;
        int size = packet.Size;
        Span<int> sizes = stackalloc int[8];
        int frames = 0, idxSize = 0;
        if (size > 0 && (data[size - 1] & 0xe0) == 0xc0)
        {
            int marker = data[size - 1], length = 1 + (marker >> 3 & 3);
            frames = 1 + (marker & 7);
            idxSize = 2 + frames * length;
            if (size >= idxSize && data[size - idxSize] == marker)
            {
                var idx = data[(size + 1 - idxSize)..];
                long total = 0;
                for (int i = 0; i < frames; i++)
                {
                    int n = 0;
                    for (int j = 0; j < length; j++) n |= idx[i * length + j] << (8 * j);
                    total += n;
                    if (n <= 0 || total > size - idxSize) throw SharpFFException.InvalidArgument($"Invalid frame size in a superframe: {n}");
                    sizes[i] = n;
                }
            }
            else frames = 0;
        }
        if (frames == 0)
        {
            DecodeFrame(data, size, packet, packet.Pts);
            return;
        }
        // a broken frame does not stop the following ones
        SharpFFException? error = null;
        for (int i = 0, pos = 0; i < frames; pos += sizes[i++])
        {
            var sub = data[pos..];
            // frame marker 2, profile 2 (+1), show existing, (key, show)
            var br = new BitReader(sub, sizes[i]);
            br.Skip(2);
            if (br.Read(2) == 3) br.Skip(1);
            bool invisible = false;
            if (!br.ReadBit())
            {
                br.Skip(1);
                invisible = !br.ReadBit();
            }
            try
            {
                DecodeFrame(sub, sizes[i], packet, invisible ? FFConst.NoPts : packet.Pts);
            }
            catch (SharpFFException e)
            {
                error ??= e;
            }
        }
        if (error is not null) throw error;
    }

    private void Show(Picture pic, Packet packet, long pts)
    {
        var f = NewFrame();
        f.Ref(pic.Frame);
        SetTiming(f, packet);
        f.Pts = pts;
        if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(pts, packet.Dts);
        Output(f);
    }

    /// <summary>vp9_decode_frame.</summary>
    private void DecodeFrame(ReadOnlySpan<byte> data, int size, Packet packet, long pts)
    {
        bool retainSegMap = _refSegMap is not null && (!_h.SegEnabled || !_h.SegUpdateMap);
        CheckHeader(data, size);
        int headerSize = ReadHeader(data, size, out int show);
        if (show >= 0)
        {
            if (_refs[show] is not { } shown) throw SharpFFException.InvalidData($"Requested reference {show} not available");
            Show(shown, packet, pts);
            return;
        }

        _intraFrame = _h.Keyframe || _h.IntraOnly;
        var src = !_intraFrame && !_h.ErrorRes ? _cur : null;
        if (!retainSegMap || _intraFrame) _refSegMap = src;
        _refMvPair = src;
        _cur = null;
        Sweep();
        _cur = NewPicture();
        var f = _cur.Frame;
        f.IsKey = _h.Keyframe;
        f.Flags = _h.Lossless ? f.Flags | FrameFlags.Lossless : f.Flags & ~FrameFlags.Lossless;
        f.PictureType = _intraFrame ? PictureType.I : PictureType.P;
        if (_refMvPair is null || _refMvPair.Frame.Width != _w || _refMvPair.Frame.Height != _h2) _refSegMap = null;
        for (int i = 0; i < 8; i++) _nextRefs[i] = (_h.RefreshRefMask >> i & 1) != 0 ? _cur : _refs[i];

        ClearAbove();
        if (_h.RefreshCtx && _h.ParallelMode)
        {
            var dst = _ctxCoef[_h.FrameCtxId];
            int n = 144 * (Math.Min(_h.TxfmMode, 3) + 1);
            for (int i = 0; i < n; i++) _coefProb.AsSpan(i * 11, 3).CopyTo(dst.AsSpan(i * 3));
            _prob.CopyTo(_ctxProb[_h.FrameCtxId], 0);
        }

        _badReference = false;
        if (_jobs is not null)
        {
            DropWork(); // of a broken frame in the same packet
            StartWork();
        }
        if (_h.Bpp == 8) DecodeTiles<Px8>(data, headerSize, size);
        else if (_h.Bpp == 10) DecodeTiles<Px10>(data, headerSize, size);
        else DecodeTiles<Px12>(data, headerSize, size);
        if (_h.RefreshCtx && !_h.ParallelMode) AdaptProbs();
        if (_badReference) throw SharpFFException.InvalidData("Bitstream not supported, reference frame has invalid dimensions");

        if (_work is not null) QueueWork();
        _nextRefs.CopyTo(_refs, 0);
        if (!_h.Invisible) Show(_cur, packet, pts);
    }

    private void ClearAbove()
    {
        _aboveCtx.AsSpan().Fill((ulong)NearestMv << CtxMode);
        if (_intraFrame) _aboveMode.AsSpan().Fill(Vp9Intra.Dc);
        _aboveYNnz.AsSpan().Clear();
        _aboveUvNnz[0].AsSpan().Clear();
        _aboveUvNnz[1].AsSpan().Clear();
        _aboveSegPred.AsSpan().Clear();
    }

    /// <summary>The part of cbs_vp9_split_fragment that rejects frames that end like a superframe.</summary>
    private static void CheckSuperframeMarker(ReadOnlySpan<byte> data, int size)
    {
        if (size == 0) throw SharpFFException.InvalidData("empty packet");
        int marker = data[size - 1];
        if ((marker & 0xe0) != 0xc0) return;
        int length = 1 + (marker >> 3 & 3), frames = 1 + (marker & 7), idxSize = 2 + frames * length;
        bool ok = idxSize <= size && (data[size - idxSize] & 0xe0) == 0xc0;
        long left = size - idxSize;
        for (int i = 0; ok && i < frames; i++)
        {
            uint n = 0;
            for (int j = 0; j < length; j++) n |= (uint)data[size - idxSize + 1 + i * length + j] << (8 * j);
            left -= n;
            ok = left >= 0;
        }
        if (!ok) throw SharpFFException.InvalidData("invalid superframe index");
    }

    // --- tiles ---

    private static (int Start, int End) TileOffset(int idx, int log2, int n) =>
        (Math.Min((idx * n) >> log2, n) << 3, Math.Min(((idx + 1) * n) >> log2, n) << 3);

    /// <summary>decode_tiles.</summary>
    private void DecodeTiles<P>(ReadOnlySpan<byte> data, int pos, int end) where P : struct, IPixel
    {
        if (_work is null)
        {
            if (_intraFrame) SetupPlanes(null, null, null);
            else SetupPlanes(_refs[_h.RefIdx[0]], _refs[_h.RefIdx[1]], _refs[_h.RefIdx[2]]);
        }
        int tileCols = 1 << _h.Log2TileCols, tileRows = 1 << _h.Log2TileRows;
        int first = _racBuffer.Used;
        if (_sliceThreads is not null && ReadTileSizes(data, pos, end, tileRows, tileCols))
        {
            if (TryDecodeTiles()) return;
            // the same again from the start, one after the other
            _cur!.SegMap.AsSpan().Clear();
            _cur.Mv.AsSpan().Clear();
            _counts.AsSpan(_intraFrame ? Vp9Tables.CCoef : 0).Clear();
            ClearAbove();
        }
        _racBuffer.Rewind(first);
        _lfBase = 0;
        for (int tileRow = 0; tileRow < tileRows; tileRow++)
        {
            var (rowStart, rowEnd) = TileOffset(tileRow, _h.Log2TileRows, _sbRows);
            for (int i = 0; i < tileCols; i++) pos = StartTile(data, pos, end, i, i == tileCols - 1 && tileRow == tileRows - 1);
            for (int row = rowStart; row < rowEnd; row += 8)
            {
                if (_work is null) Array.Clear(_lfMask);
                for (int i = 0; i < tileCols; i++)
                {
                    var (colStart, colEnd) = TileOffset(i, _h.Log2TileCols, _sbCols);
                    DecodeTileRow<P>(ref _tileRac[i], row, colStart, colEnd);
                }
                if (_work is null) EndSbRow<P>(row);
                else _work.RowEnd[row >> 3] = _work.Count;
            }
        }
    }

    /// <summary>Reads the size of a tile; returns the position of the next one.</summary>
    private int StartTile(ReadOnlySpan<byte> data, int pos, int end, int index, bool last)
    {
        long n;
        if (last) n = end - pos;
        else
        {
            if (end - pos < 4) throw SharpFFException.InvalidData("tile size missing");
            n = BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
            pos += 4;
        }
        if (n > end - pos) throw SharpFFException.InvalidData("tile exceeds the packet");
        _tileRac[index] = _racBuffer.Add(data, pos, (int)n);
        if (_tileRac[index].GetBranchy(128)) throw SharpFFException.InvalidData("tile marker bit set");
        return pos + (int)n;
    }

    /// <summary>All tiles of the frame at once; false if one is damaged.</summary>
    private bool ReadTileSizes(ReadOnlySpan<byte> data, int pos, int end, int tileRows, int tileCols)
    {
        try
        {
            for (int i = 0; i < tileRows * tileCols; i++) pos = StartTile(data, pos, end, i, i == tileRows * tileCols - 1);
            return true;
        }
        catch (SharpFFException) { return false; }
    }

    /// <summary>A row of superblocks in one tile.</summary>
    private void DecodeTileRow<P>(ref VpxRac c, int row, int colStart, int colEnd) where P : struct, IPixel
    {
        _tileColStart = colStart;
        Array.Fill(_leftCtx, (ulong)NearestMv << CtxMode);
        if (_intraFrame) Array.Fill(_leftMode, (byte)Vp9Intra.Dc);
        Array.Clear(_leftYNnz);
        Array.Clear(_leftUvNnz[0]);
        Array.Clear(_leftUvNnz[1]);
        Array.Clear(_leftSegPred);
        for (int col = colStart; col < colEnd; col += 8)
        {
            if (c.IsEnd()) throw SharpFFException.InvalidData("tile data ended");
            DecodeSb<P>(ref c, row, col, 0);
        }
    }

    /// <summary>What follows the reconstruction of a row of superblocks.</summary>
    private void EndSbRow<P>(int row) where P : struct, IPixel
    {
        SaveIntraRow<P>(row, 0, _cols);
        if (_h.FilterLevel != 0)
            for (int col = 0; col < _cols; col += 8) FilterSb<P>(row, col);
    }

    /// <summary>Keeps the last sample row before the loop filter for the intra prediction of the next superblock row.</summary>
    private void SaveIntraRow<P>(int row, int colStart, int colEnd) where P : struct, IPixel
    {
        if (row + 8 >= _rows) return;
        for (int p = 0; p < 3; p++)
        {
            int ssH = p == 0 ? 0 : _h.SsH, ssV = p == 0 ? 0 : _h.SsV, from = 8 * colStart * P.Size >> ssH, to = 8 * colEnd * P.Size >> ssH;
            int o = _origin[p] + (((row + 8) * 8 >> ssV) - 1) * _stride[p];
            _buf[p].AsSpan(o + from, to - from).CopyTo(_intraPred[p].AsSpan(from));
        }
    }

    private void DecodeSb<P>(ref VpxRac c, int row, int col, int bl) where P : struct, IPixel
    {
        int ctx = (int)(_aboveCtx[col] >> (3 - bl) & 1) | (int)(_leftCtx[row & 7] >> (3 - bl) & 1) << 1;
        var p = _intraFrame ? Vp9Tables.DefaultKfPartitionProbs.Slice((bl * 4 + ctx) * 3, 3) : _prob.AsSpan(Vp9Tables.Partition + (bl * 4 + ctx) * 3, 3);
        int hbs = 4 >> bl, bp;
        if (bl == 3)
        {
            bp = c.Tree(Vp9Tables.PartitionTree, p);
            DecodeBlock<P>(ref c, row, col, bl, bp);
        }
        else if (col + hbs < _cols)
        {
            if (row + hbs < _rows)
            {
                bp = c.Tree(Vp9Tables.PartitionTree, p);
                if (bp == PartitionSplit)
                {
                    DecodeSb<P>(ref c, row, col, bl + 1);
                    DecodeSb<P>(ref c, row, col + hbs, bl + 1);
                    DecodeSb<P>(ref c, row + hbs, col, bl + 1);
                    DecodeSb<P>(ref c, row + hbs, col + hbs, bl + 1);
                }
                else
                {
                    DecodeBlock<P>(ref c, row, col, bl, bp);
                    if (bp == PartitionH) DecodeBlock<P>(ref c, row + hbs, col, bl, bp);
                    else if (bp == PartitionV) DecodeBlock<P>(ref c, row, col + hbs, bl, bp);
                }
            }
            else if (c.GetBranchy(p[1]))
            {
                bp = PartitionSplit;
                DecodeSb<P>(ref c, row, col, bl + 1);
                DecodeSb<P>(ref c, row, col + hbs, bl + 1);
            }
            else
            {
                bp = PartitionH;
                DecodeBlock<P>(ref c, row, col, bl, bp);
            }
        }
        else if (row + hbs < _rows)
        {
            if (c.GetBranchy(p[2]))
            {
                bp = PartitionSplit;
                DecodeSb<P>(ref c, row, col, bl + 1);
                DecodeSb<P>(ref c, row + hbs, col, bl + 1);
            }
            else
            {
                bp = PartitionV;
                DecodeBlock<P>(ref c, row, col, bl, bp);
            }
        }
        else
        {
            bp = PartitionSplit;
            DecodeSb<P>(ref c, row, col, bl + 1);
        }
        _counts[Vp9Tables.CPartition + (bl * 4 + ctx) * 4 + bp]++;
    }
}
