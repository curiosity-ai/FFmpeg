// Port of the parts of libavcodec/mpegvideo.c, mpegvideo_dec.c, mpegpicture.c and mpeg_er.c that VC-1 and RealVideo 3/4 share (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec.CPort;

/// <summary>AVRational with writable members.</summary>
internal struct AvRational(int num, int den)
{
    public int Num = num, Den = den;
    public static implicit operator Rational(AvRational r) => new(r.Num, r.Den);
    public static implicit operator AvRational(Rational r) => new(r.Num, r.Den);
}

/// <summary>The members of AVCodecContext that ported code uses.</summary>
internal sealed class AvCtx
{
    public int SkipLoopFilter { get; init; }
    public int CodecId, Width, Height, CodedWidth, CodedHeight, Flags, MaxBFrames, HasBFrames;
    public byte[] Extradata = [];
    public int ExtradataSize => Extradata.Length;
    public AvRational Framerate = new(0, 1), SampleAspectRatio = new(0, 1);
}

internal static class MpvConst
{
    public const int AV_PICTURE_TYPE_NONE = 0, AV_PICTURE_TYPE_I = 1, AV_PICTURE_TYPE_P = 2, AV_PICTURE_TYPE_B = 3, AV_PICTURE_TYPE_S = 4, AV_PICTURE_TYPE_SI = 5, AV_PICTURE_TYPE_SP = 6, AV_PICTURE_TYPE_BI = 7;
    public const int AV_FRAME_FLAG_KEY = 2, AV_FRAME_FLAG_INTERLACED = 8, AVDISCARD_NONKEY = 32, AVDISCARD_ALL = 48;
    public const int PICT_TOP_FIELD = 1, PICT_BOTTOM_FIELD = 2, PICT_FRAME = 3;
}

/// <summary>The C view of a picture's samples.</summary>
internal sealed class MpvFrame
{
    public readonly Frame Frame = new();
    public readonly HPtr<byte>[] Data = new HPtr<byte>[4];
    public readonly int[] Linesize = new int[4];
    public int PictType, Flags;

    public void Attach()
    {
        var pl = Frame.Planes;
        for (int i = 0; i < 4; i++)
            (Data[i], Linesize[i]) = i < pl.Length ? (new HPtr<byte>(pl[i].Buffer!.Array, pl[i].Offset), pl[i].Stride) : (default, 0);
    }
}

/// <summary>MPVPicture.</summary>
internal sealed class MpvPicture
{
    public readonly MpvFrame F = new();
    public int Refs, FieldPicture, Reference;
    public bool Dummy;
    public sbyte[] QscaleTable = [];
    public short[][] MotionVal = [[], []];
    public uint[] MbType = [];
    public sbyte[][] RefIndex = [[], []];
}

/// <summary>MPVWorkPicture.</summary>
internal sealed class MpvWorkPic
{
    public readonly HPtr<byte>[] Data = new HPtr<byte>[4];
    public readonly int[] Linesize = new int[4];
    public MpvPicture? PtrOrNull;
    public MpvPicture Ptr => PtrOrNull!;
    public HPtr<sbyte> QscaleTable;
    /// <summary>Two components per vector.</summary>
    public readonly HPtr<short>[] MotionVal = new HPtr<short>[2];
    public HPtr<uint> MbType;
    public readonly HPtr<sbyte>[] RefIndex = new HPtr<sbyte>[2];
    public int Reference;
}

/// <summary>ERContext: records and hides damaged areas.</summary>
internal sealed class ErCtx(MpvCtx s)
{
    public const int ErMbError = 14, ErMbEnd = 112;
    private ErrorConcealer? _concealer;
    private int _width, _height;
    /// <summary>Of the decoder, for ec and err_detect. Without them there is no concealment.</summary>
    public CodecOptions? Options;

    public bool ErrorOccurred => _concealer is { Occurred: true };

    /// <summary>ff_mpeg_er_frame_start.</summary>
    public void FrameStart()
    {
        if (Options is null) return;
        if (_concealer is null || _width != s.Width || _height != s.Height) (_concealer, _width, _height) = (new ErrorConcealer(s, Options), s.Width, s.Height);
        _concealer.Start();
    }

    public void AddSlice(int startX, int startY, int endX, int endY, int status) => _concealer?.Add(startX, startY, endX, endY, status, s.CurPic.Ptr.FieldPicture != 0);

    /// <summary>ff_er_frame_end.</summary>
    public void FrameEnd()
    {
        if (s.CurPic.PtrOrNull is { FieldPicture: 0 }) _concealer?.End(s);
    }
}

internal sealed class ScratchCtx
{
    /// <summary>Room for 71 lines on both sides of four times two blocks, like ff_mpv_framesize_alloc.</summary>
    public HPtr<byte> EdgeEmuBuffer;
}

/// <summary>MpegEncContext without the parts of the H.263 family, which are in <see cref="Mpeg4.MpvDecoder"/>.</summary>
internal sealed class MpvCtx
{
    public readonly AvCtx Avctx;
    public readonly ErCtx Er;
    public readonly ScratchCtx Sc = new();
    public int Width, Height, CodecId;
    public bool ContextInitialized;
    /// <summary>VC-1 can switch between progressive and interlaced frames: allocate for both.</summary>
    public bool EvenMbHeight;
    public int MbWidth, MbHeight, MbStride, B8Stride, MbNum, HEdgePos, VEdgePos, Linesize, Uvlinesize;
    public int StartMbY, EndMbY;
    public readonly MpvWorkPic LastPic = new(), NextPic = new(), CurPic = new();
    public HPtr<byte> CodedBlock, MbskipTable, MbintraTable;
    /// <summary>ac_val holds 16 values per block.</summary>
    public HPtr<short> DcVal, AcVal;
    public int[] MbIndex2xy = [];
    public int YDcScale, AcPred, PictType, Qscale, ResyncMbX, ResyncMbY;
    /// <summary>mv[dir][block][xy].</summary>
    public readonly int[] Mv = new int[16];
    public int MbX, MbY, MbIntra, MbSkipped;
    public readonly int[] BlockIndex = new int[6], BlockWrap = new int[6];
    public readonly HPtr<byte>[] Dest = new HPtr<byte>[3];
    public int QuarterSample, LowDelay, FirstSliceLine, Mspel, ProgressiveSequence = 1, ProgressiveFrame = 1, PictureStructure = MpvConst.PICT_FRAME;
    public int ChromaXShift = 1, ChromaYShift = 1;

    private readonly Stack<MpvPicture> _pool = new();
    private readonly PixelFormat _format;
    /// <summary>Sets the properties of new output frames.</summary>
    private readonly Action<Frame> _setProps;

    /// <summary>The pool of the decoder; not needed for parsing.</summary>
    public PicturePool? Pictures { get; init; }

    public MpvCtx(AvCtx avctx, Action<Frame> setProps, PixelFormat format = PixelFormat.Yuv420p) => (Avctx, _setProps, _format, Er) = (avctx, setProps, format, new(this));

    /// <summary>ff_mpv_common_init for decoders.</summary>
    public void Init()
    {
        ReleasePictures();
        _pool.Clear();
        if (Width <= 0 || Height <= 0 || (long)(Width + 128) * (Height + 128) >= int.MaxValue / 8) throw FFmpegException.InvalidData($"invalid picture size {Width}x{Height}");
        MbHeight = (Height + 15) / 16;
        int mbh = AllocMbHeight;
        MbWidth = (Width + 15) / 16;
        MbStride = MbWidth + 1;
        B8Stride = MbWidth * 2 + 1;
        (HEdgePos, VEdgePos, MbNum) = (MbWidth * 16, MbHeight * 16, MbWidth * MbHeight);
        BlockWrap.AsSpan(0, 4).Fill(B8Stride);
        BlockWrap[4] = BlockWrap[5] = MbStride;
        int ySize = B8Stride * (2 * mbh + 1), all = ySize + 2 * MbStride * (mbh + 1), off = B8Stride + 1;
        MbIndex2xy = new int[MbNum + 1];
        for (int i = 0; i < MbNum; i++) MbIndex2xy[i] = i % MbWidth + i / MbWidth * MbStride;
        MbIndex2xy[MbNum] = (MbHeight - 1) * MbStride + MbWidth;
        CodedBlock = new(new byte[ySize + off], off);
        AcVal = new(new short[(all + off) * 16], off * 16);
        var dc = new short[all + off];
        Array.Fill(dc, (short)1024);
        DcVal = new(dc, off);
        MbskipTable = new byte[mbh * MbStride + 2];
        MbintraTable = new byte[mbh * MbStride + 2];
        (Linesize, Uvlinesize) = (0, 0);
        ContextInitialized = true;
    }

    public int AllocMbHeight => EvenMbHeight ? Lib.Align(MbHeight, 2) : MbHeight;

    // ---------------------------------------------------------------- pictures

    public void Unref(MpvWorkPic w)
    {
        var p = w.PtrOrNull;
        Array.Clear(w.Data);
        w.PtrOrNull = null;
        if (p is null || --p.Refs > 0) return;
        p.F.Frame.Unref();
        Array.Clear(p.F.Data);
        _pool.Push(p);
    }

    /// <summary>ff_mpv_replace_picture.</summary>
    public void Replace(MpvWorkPic dst, MpvPicture? p)
    {
        if (p is not null) p.Refs++;
        Unref(dst);
        if (p is not null) Set(dst, p);
    }

    private void Set(MpvWorkPic w, MpvPicture p)
    {
        for (int i = 0; i < 3; i++) (w.Data[i], w.Linesize[i]) = (p.F.Data[i], p.F.Linesize[i]);
        int o = 2 * MbStride + 1;
        w.PtrOrNull = p;
        w.QscaleTable = new(p.QscaleTable, o);
        w.MbType = new(p.MbType, o);
        for (int i = 0; i < 2; i++) (w.MotionVal[i], w.RefIndex[i]) = (new(p.MotionVal[i], 8), p.RefIndex[i]);
        w.Reference = p.Reference;
    }

    private void Alloc(MpvWorkPic w, bool reference)
    {
        var p = _pool.TryPop(out var q) ? q : new MpvPicture();
        int mbh = AllocMbHeight, table = (mbh + 2) * MbStride + 1, mvs = 2 * (B8Stride * mbh * 2 + 4) + 8;
        p.F.Frame.AllocVideo(_format, MbWidth * 16, mbh * 16, pool: Pictures);
        (p.F.Frame.Width, p.F.Frame.Height) = (Avctx.Width, Avctx.Height);
        _setProps(p.F.Frame);
        p.F.Attach();
        if (p.MbType.Length != table || p.MotionVal[0].Length != mvs)
        {
            p.MbType = new uint[table];
            p.QscaleTable = new sbyte[table];
            p.MotionVal = [new short[mvs], new short[mvs]];
            p.RefIndex = [new sbyte[4 * mbh * MbStride], new sbyte[4 * mbh * MbStride]];
        }
        else
        {
            Array.Clear(p.MotionVal[0]);
            Array.Clear(p.MotionVal[1]);
        }
        (p.Refs, p.Dummy, p.FieldPicture, p.Reference) = (1, false, 0, reference ? 3 : 0);
        Set(w, p);
        int ls = p.F.Linesize[0];
        if (Linesize != ls || Sc.EdgeEmuBuffer.IsNull) Sc.EdgeEmuBuffer = new byte[(ls + 64) * 4 * 70];
        (Linesize, Uvlinesize) = (ls, p.F.Linesize[1]);
    }

    private void AllocDummy(MpvWorkPic w, byte luma)
    {
        Alloc(w, true);
        w.Ptr.Dummy = true;
        w.Ptr.F.Frame.Data(0).Fill(luma);
        w.Ptr.F.Frame.Data(1).Fill(0x80);
        w.Ptr.F.Frame.Data(2).Fill(0x80);
    }

    /// <summary>ff_mpv_alloc_dummy_frames.</summary>
    public void AllocDummies()
    {
        if (LastPic.PtrOrNull is null && PictType != MpvConst.AV_PICTURE_TYPE_I) AllocDummy(LastPic, 0x80);
        if (NextPic.PtrOrNull is null && PictType == MpvConst.AV_PICTURE_TYPE_B) AllocDummy(NextPic, 0x80);
    }

    /// <summary>ff_mpv_frame_start.</summary>
    public void FrameStart()
    {
        MbSkipped = 0;
        Unref(CurPic);
        Alloc(CurPic, PictType != MpvConst.AV_PICTURE_TYPE_B);
        var f = CurPic.Ptr.F;
        if (ProgressiveFrame == 0 && ProgressiveSequence == 0) f.Frame.Flags |= FrameFlags.Interlaced;
        CurPic.Ptr.FieldPicture = PictureStructure != MpvConst.PICT_FRAME ? 1 : 0;
        f.PictType = PictType;
        f.Frame.PictureType = (PictureType)PictType;
        f.Frame.IsKey = PictType == MpvConst.AV_PICTURE_TYPE_I;
        if (PictType != MpvConst.AV_PICTURE_TYPE_B)
        {
            Replace(LastPic, NextPic.PtrOrNull);
            Replace(NextPic, CurPic.PtrOrNull);
        }
        AllocDummies();
        Er.FrameStart();
    }

    /// <summary>ff_mpeg_flush.</summary>
    public void ReleasePictures()
    {
        Unref(CurPic);
        Unref(LastPic);
        Unref(NextPic);
        MbX = MbY = 0;
    }

    // ---------------------------------------------------------------- blocks

    public void InitBlockIndex()
    {
        int ls = CurPic.Linesize[0], uvls = CurPic.Linesize[1], c = B8Stride * MbHeight * 2 + MbX - 1, y = PictureStructure == MpvConst.PICT_FRAME ? MbY : MbY >> 1;
        BlockIndex[0] = B8Stride * (MbY * 2) - 2 + MbX * 2;
        BlockIndex[1] = BlockIndex[0] + 1;
        BlockIndex[2] = BlockIndex[0] + B8Stride;
        BlockIndex[3] = BlockIndex[2] + 1;
        BlockIndex[4] = MbStride * (MbY + 1) + c;
        BlockIndex[5] = MbStride * (MbY + MbHeight + 2) + c;
        Dest[0] = CurPic.Data[0] + ((MbX - 1) * 16 + y * ls * 16);
        Dest[1] = CurPic.Data[1] + ((MbX - 1) * 8 + y * uvls * 8);
        Dest[2] = CurPic.Data[2] + ((MbX - 1) * 8 + y * uvls * 8);
    }

    public void UpdateBlockIndex()
    {
        int[] b = BlockIndex;
        b[0] += 2;
        b[1] += 2;
        b[2] += 2;
        b[3] += 2;
        b[4]++;
        b[5]++;
        Dest[0] += 16;
        Dest[1] += 8;
        Dest[2] += 8;
    }
}

internal static partial class Lib
{
    /// <summary>ff_set_dimensions.</summary>
    public static int SetDimensions(AvCtx a, int w, int h)
    {
        if (w <= 0 || h <= 0 || (long)(w + 128) * (h + 128) >= int.MaxValue / 8) return ErrInval;
        (a.Width, a.Height, a.CodedWidth, a.CodedHeight) = (w, h, w, h);
        return 0;
    }
    /// <summary>ff_set_sar.</summary>
    public static int SetSar(AvCtx a, AvRational sar)
    {
        if (sar.Num < 0 || sar.Den < 0 || sar.Num == 0) sar = new(0, 1);
        a.SampleAspectRatio = sar;
        return 0;
    }
    public static int AvReduce(Ptr<int> num, Ptr<int> den, long n, long d, long max)
    {
        bool exact = Rational.Reduce(out var r, n, d, max);
        (num.V, den.V) = (r.Num, r.Den);
        return exact ? 1 : 0;
    }

    public static void MpvInitBlockIndex(MpvCtx s) => s.InitBlockIndex();
    public static void MpvUpdateBlockIndex(MpvCtx s, int bits, int lowres, int shift) => s.UpdateBlockIndex();
    public static void ErAddSlice(ErCtx e, int startX, int startY, int endX, int endY, int status) => e.AddSlice(startX, startY, endX, endY, status);

    /// <summary>emulated_edge_mc: src points to the block, whose position in the picture is x, y.</summary>
    public static void EmulatedEdgeMc(HPtr<byte> dst, HPtr<byte> src, int dstStride, int srcStride, int bw, int bh, int x, int y, int w, int h) =>
        Codec.Dsp.EmulatedEdge.Copy(dst.A!, dst.O, dstStride, src.A!, src.O - y * srcStride - x, srcStride, bw, bh, x, y, w, h, 1);

    // BlockDSPContext and IDCTDSPContext
    public static void ClearBlock(HPtr<short> b) => b.Span(64).Clear();
    public static void ClearBlocks(HPtr<short> b) => b.Span(384).Clear();
    public static void PutPixelsClamped(HPtr<short> b, HPtr<byte> d, int stride) => Codec.Dsp.IdctDsp.PutPixelsClamped(b.Span(64), d.Span(7 * stride + 8), stride);
    public static void PutSignedPixelsClamped(HPtr<short> b, HPtr<byte> d, int stride) => Codec.Dsp.IdctDsp.PutSignedPixelsClamped(b.Span(64), d.Span(7 * stride + 8), stride);
    public static void AddPixelsClamped(HPtr<short> b, HPtr<byte> d, int stride) => Codec.Dsp.IdctDsp.AddPixelsClamped(b.Span(64), d.Span(7 * stride + 8), stride);
}
