// Port of libavcodec/mpeg_er.c for VC-1 and RealVideo 3/4 (LGPL-2.1-or-later).
using SharpFF.Codec.Mpeg4;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

/// <summary>
/// Runs the error concealment of <see cref="MpvDecoder"/> on the pictures of a <see cref="MpvCtx"/>. Only damaged frames cost something:
/// their tables are converted to the layout of that class and back.
/// </summary>
internal sealed class ErrorConcealer : MpvDecoder
{
    private readonly Picture _cur = new(), _last = new(), _next = new();

    public ErrorConcealer(MpvCtx s, CodecOptions options) : base(new CodecParameters { CodecId = (CodecId)s.CodecId, Width = s.Width, Height = s.Height }, options)
    {
        InitContext();
        WorkaroundBugs = 0;
    }

    public bool Occurred => ErrorOccurred;

    public void Start() => ConcealmentFrameStart();

    public void Add(int startX, int startY, int endX, int endY, int status, bool field)
    {
        FieldPicture = field;
        AddSlice(startX, startY, endX, endY, status);
    }

    /// <summary>ff_er_frame_end with set_erpic.</summary>
    public void End(MpvCtx s)
    {
        if (!Damaged) return;
        PictType = (PictureType)s.PictType;
        (QuarterSample, QScale, HEdgePos, VEdgePos) = (s.QuarterSample != 0, s.Qscale, s.HEdgePos, s.VEdgePos);
        (LineSize, UvLineSize) = (s.CurPic.Linesize[0], s.CurPic.Linesize[1]);
        CurPic = Import(_cur, s, s.CurPic)!;
        LastPic = Import(_last, s, s.LastPic);
        NextPic = Import(_next, s, s.NextPic);
        if (s.NextPic.PtrOrNull == s.CurPic.PtrOrNull) NextPic = CurPic;
        // the decoder's own array: VC-1 can predict from the values that the concealment leaves behind
        (DcVal, ValOff, DcRows) = (s.DcVal.A!, s.DcVal.O, s.AllocMbHeight);
        s.MbskipTable.Span(MbSkipTable.Length - 2).CopyTo(MbSkipTable);
        s.CurPic.Ptr.F.Frame.HasDecodeErrors = true;
        try { ConcealmentFrameEnd(); }
        finally
        {
            MbSkipTable.AsSpan(0, MbSkipTable.Length - 2).CopyTo(s.MbskipTable.Span(MbSkipTable.Length));
            MbIntraTable.AsSpan(0, MbSkipTable.Length - 2).CopyTo(s.MbintraTable.Span(MbSkipTable.Length));
            var mv = s.CurPic.Ptr.MotionVal[0];
            int[] from = _cur.MotionVal[0];
            for (int i = 0; i < from.Length; i++) (mv[2 * i], mv[2 * i + 1]) = ((short)X(from[i]), (short)Y(from[i]));
            for (int i = 0; i < _cur.MbType.Length - 2; i++) (s.CurPic.MbType[i], s.CurPic.QscaleTable[i]) = ((uint)_cur.MbType[i], (sbyte)_cur.QScale[i]);
            CurPic = LastPic = NextPic = null; // not from the pool
        }
    }

    private Picture? Import(Picture p, MpvCtx s, MpvWorkPic w)
    {
        if (w.PtrOrNull is not { } src) return null;
        int mbs = MbStride * MbHeight, mvs = B8Stride * MbHeight * 2 + MvOff;
        if (p.MbType.Length != mbs + 2)
        {
            p.MotionVal = [new int[mvs], new int[mvs]];
            (p.MbType, p.QScale, p.RefIndex) = (new int[mbs + 2], new byte[mbs + 2], new sbyte[4 * mbs]);
        }
        p.F.PictureType = (PictureType)src.F.PictType;
        p.Reference = src.Reference != 0;
        // the samples as whole pictures, also for the C code that works on fields
        (p.B0, p.B1, p.B2) = (src.F.Data[0].A!, src.F.Data[1].A!, src.F.Data[2].A!);
        (p.O0, p.O1, p.O2) = (src.F.Data[0].O, src.F.Data[1].O, src.F.Data[2].O);
        for (int d = 0; d < 2; d++)
        {
            short[] from = src.MotionVal[d];
            int[] to = p.MotionVal[d];
            for (int i = 0; i < to.Length; i++) to[i] = Pack(from[2 * i], from[2 * i + 1]);
        }
        for (int i = 0; i < mbs; i++) (p.MbType[i], p.QScale[i]) = ((int)w.MbType[i], (byte)w.QscaleTable[i]);
        return p;
    }

    protected override int DecodeHeader(ref BitReader gb) => throw new NotSupportedException();
    protected override int DecodeMb(ref BitReader gb) => throw new NotSupportedException();
    protected override int Resync(ref BitReader gb) => throw new NotSupportedException();
}
