// Port of libavcodec/h263dec.c and of the H.263 parts of libavcodec/mpegvideo.c, mpegvideo_dec.c and mpegpicture.c (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>
/// The macroblock decoder shared by MPEG-4 part 2, the H.263 family and MSMPEG4 (H263DecContext). Codecs override the header and
/// macroblock parsers. Bit readers are passed by reference because they are ref structs; last_resync_gb is a bit position.
/// </summary>
internal abstract partial class MpvDecoder : Decoder
{
    // return codes of DecodeMb
    protected const int SliceOk = 0, SliceError = -1, SliceEnd = -2, SliceNoEnd = -3;
    /// <summary>DecodeHeader: the frame is not coded.</summary>
    protected const int FrameSkipped = 100;
    // mb_type flags (mpegutils.h)
    protected const int MbIntra = 1, Mb16x16 = 1 << 3, Mb16x8 = 1 << 4, Mb8x8 = 1 << 6, MbInterlaced = 1 << 7, MbDirect = 1 << 8, MbCbp = 1 << 10,
        MbQuant = 1 << 11, MbForward = 1 << 12, MbBackward = 1 << 13, MbBidir = MbForward | MbBackward, MbGmc = 1 << 16, MbSkip = 1 << 17, MbAcPred = 1 << 18;
    protected const int IntraMask = 7, InterMask = 0x78;
    protected const int DirForward = 1, DirBackward = 2, DirDirect = 4;
    protected const int Mv16x16 = 0, Mv8x8 = 1, MvField = 3;
    // workaround_bugs
    protected const int BugAutodetect = 1, BugXvidIlace = 4, BugUmp4 = 8, BugNoPadding = 16, BugAmv = 32, BugQpelChroma = 64, BugStdQpel = 128, BugQpelChroma2 = 256,
        BugDirectBlockSize = 512, BugEdge = 1024, BugHpelChroma = 2048, BugDcClip = 4096, BugMs = 8192, BugTruncated = 16384, BugIedge = 32768;
    // error status
    protected const int VpStart = 1, AcError = 2, DcError = 4, MvError = 8, MbError = AcError | DcError | MvError, AcEnd = 16, DcEnd = 32, MvEnd = 64, MbEnd = AcEnd | DcEnd | MvEnd;

    /// <summary>MPVPicture.</summary>
    protected sealed class Picture
    {
        public readonly Frame F = new();
        public int Refs;
        public bool Reference;
        public byte[] B0 = [], B1 = [], B2 = [];
        public int O0, O1, O2;
        /// <summary>motion_val: x in the low, y in the high 16 bits; index with MvOff.</summary>
        public int[][] MotionVal = [[], []];
        public sbyte[] RefIndex = [];     // ref_index[0], 4 per macroblock
        // ref_index[1] is never written, but C takes both from one LIFO pool without clearing them, so they alternate and the
        // stale values reach the error concealment
        public sbyte[] RefIndex1 = [];
        public int[] MbType = [];
        public byte[] QScale = [], MbSkip = [];
        /// <summary>Only with frame threads.</summary>
        public SharedProgress? Progress;

        public PictureType Type => F.PictureType;
        public (byte[] Buf, int Offset) Plane(int p) => p == 0 ? (B0, O0) : p == 1 ? (B1, O1) : (B2, O2);
    }

    protected const int MvOff = 4;
    private readonly Stack<Picture> _pool = new();
    protected Picture? CurPic, LastPic, NextPic;

    // stream
    protected readonly uint CodecTag;
    protected int Width, Height, WorkaroundBugs;
    private int _codedWidth, _codedHeight;
    protected bool ContextInitialized, ContextReinit;
    protected int MbWidth, MbHeight, MbStride, B8Stride, MbNum, HEdgePos, VEdgePos;
    protected int LineSize, UvLineSize;
    protected bool LowDelay = true, ProgressiveSequence = true, ProgressiveFrame = true, TopFieldFirst, AlternateScan;
    protected bool QuarterSample, H263Pred, H263Aic;
    protected virtual bool MSpel => false;
    protected long FrameNum;

    // picture
    protected PictureType PictType;
    protected bool Droppable, NoRounding, Obmc, LoopFilterOn, PartitionedFrame, DataPartitioning, DivxPacked, SkippedLastFrame;
    protected int QScale, ChromaQScale, YDcScale, CDcScale;
    protected byte[] YDcScaleTable, CDcScaleTable, ChromaQScaleTable;
    protected int PictureNumber;
    protected virtual int SliceHeight => 0;
    protected long Time, LastNonBTime;
    protected ushort PpTime, PbTime, PpFieldTime, PbFieldTime;
    protected readonly short[] DirectScaleMv = new short[128];
    protected long PaddingBugScore;
    protected bool PaddingBugWorkaround;

    // tables
    protected short[] DcVal = [], AcVal = [];     // index with ValOff; AcVal holds 16 values per block
    protected int ValOff;
    protected byte[] MbIntraTable = [], CbpTable = [], PredDirTable = [], CodedBlock = [];
    protected int[] PFieldMvTable = [];           // two packed vectors per macroblock
    private int[] _index2Xy = [];
    protected readonly byte[] Permutation = new byte[64];
    protected IdctKind Idct;
    protected bool Wmv2Transform;
    protected readonly byte[] IntraScan = new byte[64], IntraRasterEnd = new byte[64], InterScan = new byte[64], InterRasterEnd = new byte[64], IntraHScan = new byte[64], IntraVScan = new byte[64];

    // macroblock
    protected int MbX, MbY, ResyncMbX, ResyncMbY;
    protected bool FirstSliceLine, MbIntraFlag, MbSkipped, InterlacedDct, AcPred, AicDir, McSel;
    protected int MvDir, MvType, MbNumLeft;
    /// <summary>mv[dir][block][xy].</summary>
    protected readonly int[] Mv = new int[16];
    protected readonly bool[] FieldSelect = new bool[4];
    protected readonly int[] BlockIndex = new int[6];
    protected readonly int[] BlockLastIndex = [-1, -1, -1, -1, -1, -1];
    protected readonly short[] Block = new short[6 * 64];
    protected int Dest0, Dest1, Dest2;
    protected int LastResyncPosition;

    protected Packet CurrentPacket = null!;
    protected long FramePts, FrameDuration;
    private PtsCorrection _ptsCorrection = new();
    protected readonly bool BitExact, ExportVectors, ExportQuantisers;

    protected static readonly byte[] ConstDcScale = Mpeg4Tables.ConstDcScale[..32].ToArray(), IdentityQScale = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    protected override bool HandlesSkipFrame => true;
    private readonly int _skipIdct, _skipTop, _skipBottom;

    protected MpvDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        CodecTag = UpperTag(par.CodecTag);
        (Width, Height) = (par.Width, par.Height);
        (_codedWidth, _codedHeight) = (Width, Height);
        YDcScaleTable = CDcScaleTable = ConstDcScale;
        ChromaQScaleTable = IdentityQScale;
        WorkaroundBugs = options.GetFlags("bug", BugAutodetect, s_bugs);
        PaddingBugWorkaround = (WorkaroundBugs & BugNoPadding) != 0;
        _errorConcealment = options.ErrorConcealment;
        BitExact = options.BitExact;
        (ExportVectors, ExportQuantisers) = (SideDataExport.WantsVectors(options), SideDataExport.WantsQuantisers(options));
        // the others learn it from the first frame, as in C, where it makes the stream analysis decode a frame
        if (par.CodecId is not (CodecId.H263 or CodecId.H263p or CodecId.Mpeg4)) Par.PixelFormat = PixelFormat.Yuv420p;
        // only the concealment looks at these two, like in C
        (_skipTop, _skipBottom) = (options.GetInt("skip_top", 0), options.GetInt("skip_bottom", 0));
        _skipIdct = options.Discard("skip_idct");
        InitIdct(par.CodecId == CodecId.Wmv2 ? IdctKind.Simple : DecoderIdct.Select(options)); // WMV2 has its own IDCT
    }

    private static readonly (string, int)[] s_bugs =
    [
        ("autodetect", BugAutodetect), ("xvid_ilace", BugXvidIlace), ("ump4", BugUmp4), ("no_padding", BugNoPadding), ("amv", BugAmv),
        ("qpel_chroma", BugQpelChroma), ("std_qpel", BugStdQpel), ("qpel_chroma2", BugQpelChroma2), ("direct_blocksize", BugDirectBlockSize),
        ("edge", BugEdge), ("hpel_chroma", BugHpelChroma), ("dc_clip", BugDcClip), ("ms", BugMs), ("trunc", BugTruncated), ("iedge", BugIedge), ("h264_dp_nnz", 1 << 16),
    ];

    private static uint UpperTag(uint t)
    {
        uint r = 0;
        for (int i = 0; i < 32; i += 8)
        {
            uint c = t >> i & 0xff;
            r |= (c is >= 'a' and <= 'z' ? c - 32 : c) << i;
        }
        return r;
    }

    protected static int Pack(int x, int y) => (ushort)x | y << 16;
    protected static int X(int mv) => (short)mv;
    protected static int Y(int mv) => mv >> 16;

    // ---------------------------------------------------------------- codec hooks

    /// <summary>decode_header: 0, FrameSkipped or a negative value for damaged headers.</summary>
    protected abstract int DecodeHeader(ref BitReader gb);
    protected abstract int DecodeMb(ref BitReader gb);
    /// <summary>ff_h263_resync: position of the marker or -1.</summary>
    protected abstract int Resync(ref BitReader gb);
    protected virtual int DecodePartitions(ref BitReader gb) => 0;
    /// <summary>Called after the header with an initialised context (ff_mpeg4_workaround_bugs).</summary>
    protected virtual void AfterHeader() { }
    protected virtual int DecodeSecondHeader(ref BitReader gb) => 0;
    protected virtual void FrameEnd(ReadOnlySpan<byte> data, int size, int bitPosition) { }
    protected virtual int DecodeExtHeader(ref BitReader gb, int size) => 0;
    protected virtual void StartSliceRow() { }
    /// <summary>The simple studio profile of MPEG-4, which shares only the handling of whole pictures.</summary>
    protected virtual bool Studio => false;
    protected virtual PixelFormat PictureFormat => PixelFormat.Yuv420p;
    protected virtual int DecodeStudio(ref BitReader gb) => 0;
    protected virtual void ReinitTables() { }
    protected bool IsMpeg4 => Par.CodecId == CodecId.Mpeg4;
    /// <summary>MSMPEG4 version 1 to 5 (WMV2), or 0.</summary>
    protected virtual int MsVersion => 0;

    // ---------------------------------------------------------------- pictures

    protected void Unref(ref Picture? p)
    {
        var x = p;
        p = null;
        if (x is null || --x.Refs > 0) return;
        x.F.Unref();
        ReleaseProgress(ref x.Progress);
        x.B0 = x.B1 = x.B2 = [];
        _pool.Push(x);
    }

    private void Assign(ref Picture? dst, Picture? src)
    {
        if (src is not null) src.Refs++;
        Unref(ref dst);
        dst = src;
    }

    private Picture AllocPicture(bool reference)
    {
        var p = _pool.TryPop(out var q) ? q : new Picture();
        var f = p.F;
        f.AllocVideo(PictureFormat, MbWidth * 16, MbHeight * 16, pool: Pictures);
        (f.Width, f.Height) = (Width, Height);
        var pl = f.Planes;
        (p.B0, p.B1, p.B2) = (pl[0].Buffer!.Array, pl[1].Buffer!.Array, pl[2].Buffer!.Array);
        (p.O0, p.O1, p.O2) = (pl[0].Offset, pl[1].Offset, pl[2].Offset);
        (LineSize, UvLineSize) = (pl[0].Stride, pl[1].Stride);
        SetProps(f);
        int mbs = MbStride * MbHeight, mvs = B8Stride * MbHeight * 2 + MvOff;
        if (p.MbType.Length != mbs + 2 || p.MotionVal[0].Length != mvs)
        {
            p.MotionVal = [new int[mvs], new int[mvs]];
            p.MbType = new int[mbs + 2];
            p.QScale = new byte[mbs + 2];
            p.MbSkip = new byte[mbs + 2];
            p.RefIndex = new sbyte[4 * mbs];
            p.RefIndex1 = new sbyte[4 * mbs];
        }
        else
        {
            p.MotionVal[0].AsSpan().Clear();
            p.MotionVal[1].AsSpan().Clear();
            p.MbSkip.AsSpan().Clear();
            (p.RefIndex, p.RefIndex1) = (p.RefIndex1, p.RefIndex);
        }
        p.Refs = 1;
        p.Reference = reference;
        if (_works is not null) p.Progress = NewProgress();
        return p;
    }

    private void SetProps(Frame f)
    {
        f.SampleAspectRatio = Par.SampleAspectRatio;
        (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) = (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        (f.Pts, f.Duration, f.PacketPosition, f.PacketSize) = (FramePts, FrameDuration, CurrentPacket.Position, CurrentPacket.Size);
        f.Flags |= PacketDiscardFlag;
        CopySideData(f, CurrentPacket);
    }

    private Picture AllocDummy()
    {
        var p = AllocPicture(true);
        p.F.PictureType = PictureType.None;
        p.F.Data(0).Fill(Par.CodecId is CodecId.Flv1 or CodecId.H263 ? (byte)16 : (byte)0x80);
        p.F.Data(1).Fill(0x80);
        p.F.Data(2).Fill(0x80);
        p.Progress?.Rows.Complete();
        return p;
    }

    /// <summary>ff_mpv_frame_start.</summary>
    protected void FrameStart()
    {
        MbSkipped = false;
        Unref(ref CurPic);
        var p = CurPic = AllocPicture(PictType != PictureType.B && !Droppable);
        if (TopFieldFirst) p.F.Flags |= FrameFlags.TopFieldFirst;
        if (!ProgressiveFrame && !ProgressiveSequence) p.F.Flags |= FrameFlags.Interlaced;
        p.F.PictureType = PictType;
        p.F.IsKey = PictType == PictureType.I;
        if (PictType != PictureType.B)
        {
            Assign(ref LastPic, NextPic);
            if (!Droppable) Assign(ref NextPic, p);
        }
        if (LastPic is null && PictType != PictureType.I) LastPic = AllocDummy();
        if (NextPic is null && PictType == PictureType.B) NextPic = AllocDummy();
    }

    // ---------------------------------------------------------------- context

    protected void InitContext()
    {
        Unref(ref LastPic);
        Unref(ref NextPic);
        Unref(ref CurPic);
        _pool.Clear();
        if (Width <= 0 || Height <= 0 || (long)(Width + 128) * (Height + 128) >= int.MaxValue / 8) throw SharpFFException.InvalidData($"invalid picture size {Width}x{Height}");
        (MbWidth, MbHeight) = ((Width + 15) / 16, (Height + 15) / 16);
        (MbStride, B8Stride) = (MbWidth + 1, MbWidth * 2 + 1);
        (HEdgePos, VEdgePos) = (MbWidth * 16, MbHeight * 16);
        MbNum = MbWidth * MbHeight;
        _index2Xy = new int[MbNum + 1];
        for (int i = 0; i < MbNum; i++) _index2Xy[i] = i % MbWidth + i / MbWidth * MbStride;
        _index2Xy[MbNum] = (MbHeight - 1) * MbStride + MbWidth;
        int ySize = B8Stride * (2 * MbHeight + 1), all = ySize + 2 * MbStride * (MbHeight + 1);
        ValOff = B8Stride + 1;
        DcVal = new short[all + ValOff];
        Array.Fill(DcVal, (short)1024);
        AcVal = new short[(all + ValOff) * 16];
        int mbs = MbStride * MbHeight;
        MbIntraTable = new byte[mbs + 2];
        CbpTable = new byte[mbs + 2];
        PredDirTable = new byte[mbs + 2];
        CodedBlock = MsVersion >= 3 ? new byte[ySize + ValOff] : [];
        PFieldMvTable = new int[2 * mbs + 2];
        InitConcealment();
        ReinitTables();
        ContextInitialized = true;
        ContextReinit = false;
    }

    /// <summary>ff_mpv_idct_init and the scan tables that depend on it.</summary>
    protected void InitIdct(IdctKind kind)
    {
        Idct = kind;
        for (int i = 0; i < 64; i++) Permutation[i] = DecoderIdct.Permute(kind, i);
        InitScan(InterScan, InterRasterEnd, Mpeg12Data.ZigZag);
        InitIntraScans();
    }

    protected void InitIntraScans()
    {
        InitScan(IntraScan, IntraRasterEnd, AlternateScan ? Mpeg4Tables.AltVerticalScan : Mpeg12Data.ZigZag);
        Permute(IntraHScan, AlternateScan ? Mpeg4Tables.AltVerticalScan : Mpeg4Tables.AltHorizontalScan);
        Permute(IntraVScan, Mpeg4Tables.AltVerticalScan);
    }

    protected void InitScan(byte[] scan, byte[] rasterEnd, ReadOnlySpan<byte> src)
    {
        Permute(scan, src);
        byte end = 0;
        for (int i = 0; i < 64; i++) rasterEnd[i] = end = Math.Max(end, scan[i]);
    }

    protected void Permute(byte[] dst, ReadOnlySpan<byte> src)
    {
        for (int i = 0; i < 64; i++) dst[i] = Permutation[src[i]];
    }

    protected void SetQScale(int q)
    {
        QScale = q = Math.Clamp(q, 1, 31);
        ChromaQScale = ChromaQScaleTable[q];
        YDcScale = YDcScaleTable[q];
        CDcScale = CDcScaleTable[ChromaQScale];
    }

    /// <summary>ff_mpeg4_init_direct_mv.</summary>
    protected void InitDirectMv()
    {
        for (int i = 0; i < 64; i++)
        {
            DirectScaleMv[i] = (short)((i - 32) * PbTime / PpTime);
            DirectScaleMv[64 + i] = (short)((i - 32) * (PbTime - PpTime) / PpTime);
        }
    }

    protected void InitBlockIndex()
    {
        int b8 = B8Stride, c = b8 * MbHeight * 2 + MbX - 1;
        BlockIndex[0] = b8 * (MbY * 2) - 2 + MbX * 2;
        BlockIndex[1] = BlockIndex[0] + 1;
        BlockIndex[2] = BlockIndex[0] + b8;
        BlockIndex[3] = BlockIndex[2] + 1;
        BlockIndex[4] = MbStride * (MbY + 1) + c;
        BlockIndex[5] = MbStride * (MbY + MbHeight + 2) + c;
        var p = CurPic!;
        Dest0 = p.O0 + (MbX - 1) * 16 + MbY * 16 * LineSize;
        Dest1 = p.O1 + (MbX - 1) * 8 + MbY * 8 * UvLineSize;
        Dest2 = p.O2 + (MbX - 1) * 8 + MbY * 8 * UvLineSize;
    }

    protected void UpdateBlockIndex()
    {
        int[] b = BlockIndex;
        b[0] += 2;
        b[1] += 2;
        b[2] += 2;
        b[3] += 2;
        b[4]++;
        b[5]++;
        Dest0 += 16;
        Dest1 += 8;
        Dest2 += 8;
    }

    /// <summary>ff_h263_clean_intra_table_entries.</summary>
    protected void CleanIntraTableEntries(int xy)
    {
        if (MbIntraTable[xy] == 0) return;
        MbIntraTable[xy] = 0;
        int b = BlockIndex[0] + ValOff, u = BlockIndex[4] + ValOff, v = BlockIndex[5] + ValOff, wrap = B8Stride;
        short[] dc = DcVal, ac = AcVal;
        dc[b] = dc[b + 1] = dc[b + wrap] = dc[b + wrap + 1] = dc[u] = dc[v] = 1024;
        ac.AsSpan((b + 1) * 16, 16).Clear();
        ac.AsSpan((b + wrap) * 16, 32).Clear();
        ac.AsSpan(u * 16, 16).Clear();
        ac.AsSpan(v * 16, 16).Clear();
        if (MsVersion >= 3)
        {
            byte[] cb = CodedBlock;
            cb[b] = cb[b + 1] = cb[b + wrap] = cb[b + wrap + 1] = 0;
        }
    }

    /// <summary>ff_h263_update_motion_val.</summary>
    protected void UpdateMotionVal()
    {
        if (MvType == Mv8x8) return;
        int xy = BlockIndex[0] + MvOff, wrap = B8Stride, v = 0;
        var p = CurPic!;
        if (!MbIntraFlag)
        {
            if (MvType == Mv16x16) v = Pack(Mv[0], Mv[1]);
            else
            {
                int x = Mv[0] + Mv[2], y = Mv[1] + Mv[3], mb = MbY * MbStride + MbX;
                v = Pack(x >> 1 | x & 1, y);
                PFieldMvTable[2 * mb] = Pack(Mv[0], Mv[1]);
                PFieldMvTable[2 * mb + 1] = Pack(Mv[2], Mv[3]);
                sbyte[] r = p.RefIndex;
                r[4 * mb] = r[4 * mb + 1] = FieldSelect[0] ? (sbyte)1 : (sbyte)0;
                r[4 * mb + 2] = r[4 * mb + 3] = FieldSelect[1] ? (sbyte)1 : (sbyte)0;
            }
        }
        int[] t = p.MotionVal[0];
        t[xy] = t[xy + 1] = v;
        t[xy + wrap] = t[xy + wrap + 1] = v;
    }

    /// <summary>ff_mpeg4_pred_ac.</summary>
    protected void PredAc(Span<short> block, int n, bool top)
    {
        block = block[..64];
        int xy = BlockIndex[n] + ValOff, q = QScale;
        ReadOnlySpan<byte> perm = Permutation.AsSpan(0, 64);
        if (AcPred)
        {
            int mb = MbX + MbY * MbStride;
            if (!top)
            {
                var src = AcVal.AsSpan((xy - 1) * 16, 8);
                int o = MbX == 0 || n is 1 or 3 ? q : CurPic!.QScale[mb - 1];
                if (o == q) for (int i = 1; i < src.Length; i++) block[perm[i << 3]] += src[i];
                else for (int i = 1; i < src.Length; i++) block[perm[i << 3]] += (short)RoundedDiv(src[i] * o, q);
            }
            else
            {
                var src = AcVal.AsSpan((xy - (n < 4 ? B8Stride : MbStride)) * 16 + 8, 8);
                int o = MbY == 0 || n is 2 or 3 ? q : CurPic!.QScale[mb - MbStride];
                if (o == q) for (int i = 1; i < src.Length; i++) block[perm[i]] += src[i];
                else for (int i = 1; i < src.Length; i++) block[perm[i]] += (short)RoundedDiv(src[i] * o, q);
            }
        }
        var ac = AcVal.AsSpan(xy * 16, 16);
        for (int i = 1; i < 8; i++)
        {
            ac[i] = block[perm[i << 3]];
            ac[8 + i] = block[perm[i]];
        }
    }

    protected static int RoundedDiv(int a, int b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

    // ---------------------------------------------------------------- frames


    protected override void Decode(Packet packet)
    {
        CurrentPacket = packet;
        (FramePts, FrameDuration) = (packet.Pts, packet.Duration);
        if (packet.Size == 0) return;
        try { DecodeFrame(packet); }
        finally
        {
            if (_works is not null)
            {
                StopRecording();
                if (_undone is { } p) p.Progress!.Rows.Complete();
                _undone = null;
            }
        }
        FrameNum++;
    }

    private void DecodeFrame(Packet packet)
    {
        var gb = new BitReader(packet.PaddedData, packet.Size);
        var (bakWidth, bakHeight) = (Width, Height);
        int ret = DecodeHeader(ref gb);
        if (ret is < 0 or FrameSkipped) (Width, Height) = (bakWidth, bakHeight);
        if (ret == FrameSkipped) return;
        if (ret < 0) throw SharpFFException.InvalidData("header damaged");
        if (!ContextInitialized)
        {
            Par.PixelFormat = PictureFormat;
            InitContext();
            (_codedWidth, _codedHeight) = (0, 0); // the C code initialises twice in this case
        }
        Par.VideoDelay = LowDelay ? 0 : 1;
        if (IsMpeg4 && PictType != PictureType.B && MbNum / 2 > gb.BitsLeft) throw SharpFFException.InvalidData("frame too small");
        AfterHeader();
        if (Width != _codedWidth || Height != _codedHeight || ContextReinit)
        {
            (_codedWidth, _codedHeight) = (Par.Width, Par.Height) = (Width, Height);
            if (Par.SampleAspectRatio.Num < 0 || Par.SampleAspectRatio.Den <= 0) Par.SampleAspectRatio = new(0, 1);
            Par.PixelFormat = PictureFormat;
            InitContext();
        }
        if (LastPic is null && (PictType == PictureType.B || Droppable)) return;
        if (Skips(PictType)) return;

        FrameStart();
        int sliceRet = 0;
        if (Studio)
        {
            sliceRet = DecodeStudio(ref gb);
            goto end;
        }
        if (_works is not null)
        {
            StartRecording();
            _undone = CurPic;
        }
        ConcealmentFrameStart();
        if (MsVersion == 5)
        {
            ret = DecodeSecondHeader(ref gb);
            if (ret < 0) throw SharpFFException.InvalidData("header damaged");
        }
        if (ret == 0)
        {
            MbX = MbY = 0;
            InterlacedDct = false;
            sliceRet = DecodeSlice(ref gb);
            while (MbY < MbHeight)
            {
                if (MsVersion != 0)
                {
                    if (SliceHeight == 0 || MbX != 0 || sliceRet < 0 || MbY % SliceHeight != 0 || gb.BitsLeft < 0) break;
                }
                else
                {
                    int prev = MbY * MbWidth + MbX;
                    if (Resync(ref gb) < 0) break;
                    if (prev < MbY * MbWidth + MbX) ErrorOccurred = true;
                }
                if (MsVersion < 4 && H263Pred) CleanBuffers();
                if (DecodeSlice(ref gb) < 0) sliceRet = -1;
            }
            if (MsVersion is > 0 and < 4 && PictType == PictureType.I && DecodeExtHeader(ref gb, packet.Size) < 0) ErrorStatus[MbNum - 1] = MbError;
        }
        if (_recording is not null)
        {
            if (NeedsConcealment) StopRecording();
            else
            {
                SubmitRecording();
                _undone = null;
            }
        }
        ConcealmentFrameEnd();
    end:
        FrameEnd(packet.PaddedData, packet.Size, gb.Position);

        // decode_simple_internal keeps a picture that was returned together with an error, without a best effort timestamp
        bool failed = sliceRet < 0 && Explode;
        if (PictType == PictureType.B || LowDelay) Emit(CurPic!, false, !failed);
        else if (LastPic is not null) Emit(LastPic, false, !failed);
        if (failed) throw SharpFFException.InvalidData("damaged slice");
    }

    protected void Emit(Picture p, bool lastProps = false, bool timestamp = true)
    {
        var f = NewFrame();
        f.Ref(p.F);
        if (lastProps) (f.Pts, f.Duration) = (FramePts, FrameDuration);
        if (ExportVectors) SideDataExport.AddVectors(f, p.MbType, MbWidth, MbHeight, MbStride, p.MotionVal[0], p.MotionVal[1], B8Stride, 1, QuarterSample ? 2 : 1, MbForward, MbBackward, MvOff);
        if (ExportQuantisers) SideDataExport.AddQuantisers(f, SideDataExport.Mpeg2, 0, 0, 0, p.QScale, MbWidth, MbHeight, MbStride, 2);
        f.PktDts = CurrentPacket.Dts;
        if (!timestamp) f.Pts = f.BestEffortTimestamp = FFConst.NoPts;
        else if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, f.PktDts);
        if (CodecTag is 0x564F4547 or 0x584F4547) // GEOV, GEOX
        {
            var pl = f.Planes;
            for (int i = 0; i < 3; i++)
            {
                int h = i == 0 ? f.Height : MathUtil.CeilRShift(f.Height, 1);
                pl[i].Offset += (h - 1) * pl[i].Stride;
                pl[i].Stride = -pl[i].Stride;
            }
        }
        Output(f);
    }

    protected override void Drain()
    {
        if (LowDelay && !SkippedLastFrame || NextPic is null) return;
        var f = NewFrame();
        f.Ref(NextPic.F);
        if (SkippedLastFrame) (f.Pts, f.Duration) = (_lastPts, _lastDuration);
        f.PktDts = FFConst.NoPts;
        if ((f.Flags & FrameFlags.Discard) == 0) f.BestEffortTimestamp = _ptsCorrection.Guess(f.Pts, FFConst.NoPts);
        Output(f);
        Unref(ref NextPic);
    }

    private long _lastPts => FramePts;
    private long _lastDuration => FrameDuration;

    protected override void ResetState()
    {
        Unref(ref CurPic);
        Unref(ref LastPic);
        Unref(ref NextPic);
        MbX = MbY = 0;
        PpTime = 0;
        _ptsCorrection = new();
    }

    protected override void Dispose(bool disposing)
    {
        Unref(ref CurPic);
        Unref(ref LastPic);
        Unref(ref NextPic);
        base.Dispose(disposing);
    }

    /// <summary>ff_mpeg4_clean_buffers.</summary>
    protected void CleanBuffers()
    {
        int l = B8Stride, c = MbStride;
        int y = (2 * MbY - 1) * l + MbX * 2 - 1 + ValOff, u = 2 * MbHeight * l + MbY * c + MbX - 1 + ValOff, v = u + c * (MbHeight + 1);
        AcVal.AsSpan(y * 16, (l * 2 + 1) * 16).Clear();
        AcVal.AsSpan(u * 16, (c + 1) * 16).Clear();
        AcVal.AsSpan(v * 16, (c + 1) * 16).Clear();
        LastMv[0] = LastMv[1] = LastMv[4] = LastMv[5] = 0;
    }

    /// <summary>last_mv[dir][i][xy].</summary>
    protected readonly int[] LastMv = new int[8];

    // ---------------------------------------------------------------- slices

    /// <summary>decode_slice; negative for damaged slices.</summary>
    private int DecodeSlice(ref BitReader gb)
    {
        int partMask = PartitionedFrame ? AcEnd | AcError : 0x7F;
        bool validPadding = false;
        LastResyncPosition = gb.Position;
        FirstSliceLine = true;
        (ResyncMbX, ResyncMbY) = (MbX, MbY);
        SetQScale(QScale);
        if (PartitionedFrame)
        {
            int q = QScale;
            if (DecodePartitions(ref gb) < 0) return -1;
            FirstSliceLine = true;
            (MbX, MbY) = (ResyncMbX, ResyncMbY);
            SetQScale(q);
        }

        for (; MbY < MbHeight; MbY++)
        {
            if (MsVersion != 0 && ResyncMbY + SliceHeight == MbY)
            {
                AddSlice(ResyncMbX, ResyncMbY, MbX - 1, MbY, MbEnd);
                return 0;
            }
            StartSliceRow();
            InitBlockIndex();
            for (; MbX < MbWidth; MbX++)
            {
                UpdateBlockIndex();
                if (ResyncMbX == MbX && ResyncMbY + 1 == MbY) FirstSliceLine = false;
                MvDir = DirForward;
                MvType = Mv16x16;
                int ret = DecodeMb(ref gb);

                if (H263Pred || H263Aic)
                {
                    int xy = MbY * MbStride + MbX;
                    if (!MbIntraFlag) CleanIntraTableEntries(xy);
                    else MbIntraTable[xy] = 1;
                }
                if (PictType != PictureType.B) UpdateMotionVal();

                if (ret < 0)
                {
                    if (ret == SliceEnd)
                    {
                        Reconstruct();
                        if (LoopFilterOn) LoopFilter();
                        AddSlice(ResyncMbX, ResyncMbY, MbX, MbY, MbEnd & partMask);
                        PaddingBugScore--;
                        if (++MbX >= MbWidth)
                        {
                            MbX = 0;
                            MbY++;
                        }
                        return 0;
                    }
                    if (ret == SliceNoEnd)
                    {
                        AddSlice(ResyncMbX, ResyncMbY, MbX + 1, MbY, MbEnd & partMask);
                        return -1;
                    }
                    if (Log.IsEnabled(LogLevel.Verbose)) Log.Verbose($"error at MB {MbX} {MbY}");
                    AddSlice(ResyncMbX, ResyncMbY, MbX, MbY, MbError & partMask);
                    if ((Detect & ErrorDetection.IgnoreErrors) != 0 && gb.BitsLeft > 0) continue;
                    return -1;
                }
                Reconstruct();
                if (LoopFilterOn) LoopFilter();
            }
            MbX = 0;
        }

        bool auto = (WorkaroundBugs & BugAutodetect) != 0;
        int left = gb.BitsLeft;
        if (IsMpeg4 && auto && !DataPartitioning)
        {
            // wrong stuffing codes used by NEC N-02B
            if (left >= 48 && gb.Peek(24) == 0x4010) PaddingBugScore += 32;
            // try to detect the padding bug
            if (left is >= 0 and < 137)
            {
                int count = gb.Position;
                if (left == 0) PaddingBugScore += 16;
                else if (left != 1)
                {
                    int v = (int)gb.Peek(8) | 0x7F >> (7 - (count & 7));
                    if (v == 0x7F && left <= 8)
                    {
                        validPadding = true;
                        PaddingBugScore--;
                    }
                    else if (v == 0x7F && ((count + 8) & 8) != 0 && left <= 16) PaddingBugScore += 4;
                    else PaddingBugScore++;
                }
            }
        }
        if (Par.CodecId == CodecId.H263 && auto)
        {
            if (left is >= 8 and < 300 && PictType == PictureType.I && gb.Peek(8) == 0 && !DataPartitioning) PaddingBugScore += 32;
            if (left >= 64 && CurrentPacket.Data is { Length: >= 8 } d && System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(d[^8..]) == 0xCDCDCDCDFC7F0000) PaddingBugScore += 32;
        }
        if (auto) PaddingBugWorkaround = PaddingBugScore > -2 && !DataPartitioning;

        // formats without unique end markers
        if (MsVersion != 0 || PaddingBugWorkaround || validPadding)
        {
            long maxExtra = 7;
            if (MsVersion != 0 && PictType == PictureType.I) maxExtra += 17;
            // buggy padding, but the frame should still end approximately at the end of the data
            if (PaddingBugWorkaround) maxExtra += (Detect & (ErrorDetection.Buffer | ErrorDetection.Aggressive)) != 0 ? 48 : 256 * 256 * 256 * 64;
            if (!validPadding && left > maxExtra) Log.Verbose($"discarding {left} junk bits at end");
            else if (left < 0) Log.Verbose($"overreading {-left} bits");
            else AddSlice(ResyncMbX, ResyncMbY, MbX - 1, MbY, MbEnd);
            return 0;
        }
        Log.Verbose($"slice end not reached but screenspace end ({left} left)");
        AddSlice(ResyncMbX, ResyncMbY, MbX, MbY, MbEnd & partMask);
        return -1;
    }
}
