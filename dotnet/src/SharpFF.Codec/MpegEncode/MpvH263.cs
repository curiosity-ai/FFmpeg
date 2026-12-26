// Port of libavcodec/ituh263enc.c, libavcodec/h263enc.h, libavcodec/flvenc.c and the encoder side of libavcodec/h263.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Mpeg4;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>Tables shared by the H.263 family.</summary>
internal static class H263Enc
{
    public const int EscapeLength = 7 + 1 + 6 + 8;

    /// <summary>ff_h263_get_mv_penalty: [f_code][mv + MaxDmv].</summary>
    public static readonly byte[][] MvPenalty = BuildPenalty();
    public static readonly EncRl Inter = new(Mpeg4Tables.InterVlc, Mpeg4Tables.InterRun, Mpeg4Tables.InterLevel, 58);
    public static readonly EncRl Aic = new(Mpeg4Tables.AicVlc, Mpeg4Tables.AicRun, Mpeg4Tables.AicLevel, 58);
    public static readonly byte[] InterLen = UniLength(Inter, false), InterLastLen = UniLength(Inter, true), AicLen = UniLength(Aic, false), AicLastLen = UniLength(Aic, true);

    private static byte[][] BuildPenalty()
    {
        var t = new byte[MpvContext.MaxFCode + 1][];
        t[0] = new byte[2 * MpvContext.MaxDmv + 1];
        for (int f = 1; f <= MpvContext.MaxFCode; f++)
        {
            t[f] = new byte[2 * MpvContext.MaxDmv + 1];
            t[f][MpvContext.MaxDmv] = 1;
            int bits = f - 1;
            for (int mv = 1; mv <= MpvContext.MaxDmv; mv++)
            {
                int code = (mv - 1 >> bits) + 1;
                int len = code < 33 ? Mpeg4Tables.MvTab[2 * code + 1] + 1 + bits : 12 + BitOperations.Log2((uint)code >> 5) + 2 + bits;
                t[f][MpvContext.MaxDmv + mv] = t[f][MpvContext.MaxDmv - mv] = (byte)len;
            }
        }
        return t;
    }

    /// <summary>init_uni_h263_rl_tab for one value of last.</summary>
    private static byte[] UniLength(EncRl rl, bool last)
    {
        var t = new byte[64 * 128];
        t.AsSpan().Fill(EscapeLength);
        for (int run = 0; run < 64; run++)
        {
            t[run * 128 + 64] = 0;
            for (int level = 1; level < 64; level++)
            {
                uint c = rl.Code(last ? 1 : 0, run, level);
                if (c != 0) t[run * 128 + 64 + level] = t[run * 128 + 64 - level] = (byte)c;
            }
        }
        return t;
    }

    /// <summary>ff_h263_encode_motion.</summary>
    public static void EncodeMotion(ref PutBits pb, int val, int fCode)
    {
        if (val == 0)
        {
            pb.Put(1, 1);
            return;
        }
        int size = fCode - 1, shift = 32 - 6 - size;
        val = val << shift >> shift;
        int sign = val >> 31;
        val = (val ^ sign) - sign - 1;
        int code = (val >> size) + 1;
        pb.Put(Mpeg4Tables.MvTab[2 * code + 1] + 1, Mpeg4Tables.MvTab[2 * code] << 1 | sign & 1);
        if (size > 0) pb.Put(size, val & (1 << size) - 1);
    }

    public static int AspectToInfo(Rational a)
    {
        if (a.Num == 0 || a.Den == 0) a = new(1, 1);
        for (int i = 1; i < 6; i++)
            if ((long)Mpeg4Tables.PixelAspect[2 * i] * a.Den == (long)Mpeg4Tables.PixelAspect[2 * i + 1] * a.Num) return i;
        return 15;
    }

    /// <summary>Index into ff_h263_format, 8 for custom sizes.</summary>
    public static int FormatOf(int w, int h)
    {
        for (int i = 0; i < 8; i++)
            if (Mpeg4Tables.H263Format[2 * i] == w && Mpeg4Tables.H263Format[2 * i + 1] == h) return i;
        return 8;
    }
}

internal abstract partial class MpvEnc
{
    private static readonly byte[] s_umvFCode = [.. Enumerable.Repeat((byte)1, 2 * MpvContext.MaxMv + 1)];

    /// <summary>ff_h263_encode_init.</summary>
    private void InitH263()
    {
        var s = Main;
        s.MvPenalty = H263Enc.MvPenalty;
        if (Id == CodecId.Mpeg4) return;
        (IntraAcLength, IntraAcLastLength) = (InterAcLength, InterAcLastLength) = (H263Enc.InterLen, H263Enc.InterLastLen);
        if (H263Aic)
        {
            (IntraAcLength, IntraAcLastLength) = (H263Enc.AicLen, H263Enc.AicLastLen);
            s.YDcScaleTable = s.CDcScaleTable = Mpeg4Tables.AicDcScale.ToArray();
        }
        AcEscLength = H263Enc.EscapeLength;
        if (ModifiedQuant) s.ChromaQScaleTable = Mpeg4Tables.H263ChromaQscale.ToArray();
        GobIndex = s.Height <= 400 ? 1 : s.Height <= 800 ? 2 : 4;
        if (UmvPlus) FCodeTab = s_umvFCode;
        MaxQCoeff = Id == CodecId.H263p && ModifiedQuant ? 2047 : Id == CodecId.Flv1 ? 1023 : 127;
        MinQCoeff = -MaxQCoeff;
    }

    /// <summary>ff_clean_h263_qscales.</summary>
    protected void CleanH263QScales()
    {
        var s = Main;
        var q = s.Cur.QScale;
        for (int i = 1; i < s.MbNum; i++)
            if (q[MbXy(i)] - q[MbXy(i - 1)] > 2) q[MbXy(i)] = (sbyte)(q[MbXy(i - 1)] + 2);
        for (int i = s.MbNum - 2; i >= 0; i--)
            if (q[MbXy(i)] - q[MbXy(i + 1)] > 2) q[MbXy(i)] = (sbyte)(q[MbXy(i + 1)] + 2);
        if (Id == CodecId.H263p) return;
        for (int i = 1; i < s.MbNum; i++)
            if (q[MbXy(i)] != q[MbXy(i - 1)] && (s.MbType[MbXy(i)] & Cand.Inter4V) != 0) s.MbType[MbXy(i)] |= Cand.Inter;
    }

}

internal sealed partial class MpvContext
{
    private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    /// <summary>ff_h263_pred_motion.</summary>
    public void PredMotion(int block, int dir, out int px, out int py)
    {
        var t = dir == 0 ? Cur.MotionVal : Cur.MotionVal1;
        int o = BlockIndex[block], wrap = B8Stride, off = block == 0 ? 2 : block == 3 ? -1 : 1;
        Vec a = t[o - 1], b, c;
        if (FirstSliceLine && block < 3)
        {
            if (block == 0 && MbX == ResyncMbX)
            {
                px = py = 0;
                return;
            }
            if (block < 2)
            {
                if (MbX + 1 == ResyncMbX && H263Pred != 0)
                {
                    c = t[o + off - wrap];
                    if (block == 0 && MbX == 0) (px, py) = (c.X, c.Y);
                    else (px, py) = (Median(a.X, 0, c.X), Median(a.Y, 0, c.Y));
                }
                else (px, py) = (a.X, a.Y);
                return;
            }
            if (MbX == ResyncMbX) a = default;
        }
        b = t[o - wrap];
        c = t[o + off - wrap];
        px = Median(a.X, b.X, c.X);
        py = Median(a.Y, b.Y, c.Y);
    }

    /// <summary>ff_h263_update_mb with ff_h263_update_motion_val.</summary>
    private void H263UpdateMb()
    {
        int xy = Xy();
        Cur.MbSkip[xy] = MbSkipped ? (byte)1 : (byte)0;
        if (MvType == Mv8x8)
        {
            Cur.MbType[xy] = MbForwardMv | Mb8x8;
            return;
        }
        Cur.MbType[xy] = MbIntra ? MbIntra4x4 : MbForwardMv | Mb16x16;
        Vec v = default;
        if (MbIntra) { }
        else if (MvType == Mv16x16) v = new(Mv[0], Mv[1]);
        else
        {
            int x = Mv[0] + Mv[2], y = Mv[1] + Mv[3];
            v = new((x >> 1) | (x & 1), y);
            for (int i = 0; i < 2; i++)
            {
                PFieldMvTable[2 * i][MvO + xy] = new(Mv[2 * i], Mv[2 * i + 1]);
                Cur.FieldRef[2 * xy + i] = (byte)FieldSelect[i];
            }
        }
        var t = Cur.MotionVal.AsSpan(BlockIndex[0]);
        t[0] = t[1] = t[B8Stride] = t[B8Stride + 1] = v;
    }

    /// <summary>ff_h263_loop_filter; macroblock types never have the skip flag here.</summary>
    private void H263LoopFilter()
    {
        int line = Line, uv = UvLine, xy = Xy(), stride = MbStride, dy = Dest0, q = QScale;
        bool lastRow = MbY + 1 == MbHeight;
        byte[] p = DestB;
        void V(int pos, int ls, int qp) => Mpeg4Dsp.LoopFilter(p, pos, ls, 1, qp);
        void H(int pos, int ls, int qp) => Mpeg4Dsp.LoopFilter(p, pos, 1, ls, qp);
        V(dy + 8 * line, line, q);
        V(dy + 8 * line + 8, line, q);
        if (MbY != 0)
        {
            int qt = Cur.QScale[xy - stride], cq = ChromaQScaleTable[q];
            V(dy, line, q);
            V(dy + 8, line, q);
            V(Dest1, uv, cq);
            V(Dest2, uv, cq);
            H(dy - 8 * line + 8, line, qt);
            if (MbX != 0)
            {
                cq = ChromaQScaleTable[qt];
                H(dy - 8 * line, line, qt);
                H(Dest1 - 8 * uv, uv, cq);
                H(Dest2 - 8 * uv, uv, cq);
            }
        }
        H(dy + 8, line, q);
        if (lastRow) H(dy + 8 * line + 8, line, q);
        if (MbX == 0) return;
        H(dy, line, q);
        if (!lastRow) return;
        int lq = ChromaQScaleTable[q];
        H(dy + 8 * line, line, q);
        H(Dest1, uv, lq);
        H(Dest2, uv, lq);
    }

    /// <summary>ff_h263_mpeg4_reset_dc.</summary>
    public void ResetDc()
    {
        int l = BlockIndex[2], u = BlockIndex[4], v = BlockIndex[5];
        DcVal.AsSpan(l - 2 * B8Stride - 1, 2 * B8Stride + 2 & ~1).Fill(1024);
        DcVal.AsSpan(u - MbStride - 1, MbStride + 1).Fill(1024);
        DcVal.AsSpan(v - MbStride - 1, MbStride + 1).Fill(1024);
    }

    /// <summary>get_p_cbp.</summary>
    public int InterCbp(int motionX, int motionY)
    {
        int cbp = 0;
        if ((M.MpvFlags & MpvFlag.CbpRd) == 0)
        {
            for (int i = 0; i < 6; i++)
                if (BlockLastIndex[i] >= 0) cbp |= 32 >> i;
            return cbp;
        }
        int bestY = int.MaxValue, bestC = int.MaxValue, cbpc = -1, cbpy = -1, offset = (MvType == Mv16x16 ? 0 : 16) + (DQuant != 0 ? 8 : 0), lambda = (int)(Lambda2 >> 1);
        for (int i = 0; i < 4; i++)
        {
            int score = Mpeg4Tables.InterMcbpcBits[i + offset] * lambda + ((i & 1) != 0 ? CodedScore[5] : 0) + ((i & 2) != 0 ? CodedScore[4] : 0);
            if (score < bestC) (bestC, cbpc) = (score, i);
        }
        for (int i = 0; i < 16; i++)
        {
            int score = Mpeg4Tables.CbpyTab[2 * (i ^ 15) + 1] * lambda;
            for (int j = 0; j < 4; j++)
                if ((i >> j & 1) != 0) score += CodedScore[3 - j];
            if (score < bestY) (bestY, cbpy) = (score, i);
        }
        cbp = cbpc + 4 * cbpy;
        if ((motionX | motionY | DQuant) == 0 && MvType == Mv16x16 && bestY + bestC + 2 * lambda >= 0) cbp = 0;
        for (int i = 0; i < 6; i++)
            if (BlockLastIndex[i] >= 0 && (cbp >> (5 - i) & 1) == 0)
            {
                BlockLastIndex[i] = -1;
                Block(i).Clear();
            }
        return cbp;
    }
}

/// <summary>H.263, H.263+ and Sorenson H.263 (FLV); base of the RealVideo encoders.</summary>
internal class H263Encoder : MpvEnc
{
    private readonly bool _aiv;
    private readonly bool _flv;

    public H263Encoder(CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o)
    {
        _flv = Id == CodecId.Flv1;
        if (Id is CodecId.H263 or CodecId.H263p) Obmc = Reader.Bool("obmc");
        if (Id == CodecId.H263) MbInfo = Reader.Int("mb_info", 0, 0);
        if (Id != CodecId.H263p) return;
        CanSlice = true;
        UmvPlus = Reader.Bool("umv");
        _aiv = Reader.Bool("aiv");
        SliceStructured = Reader.Bool("structured_slices");
    }

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new H263Encoder(par, timeBase, options);

    protected override void Setup()
    {
        Format = OutFormat.H263;
        if (Id == CodecId.Rv10)
        {
            if (((Par.Width | Par.Height) & 15) != 0) throw Invalid("width and height must be a multiple of 16");
            if (Par.Width * Par.Height >= 1 << 20) throw SharpFFException.NotSupported("resolutions of 2^20 pixels and more for RealVideo 1");
        }
        if (Id == CodecId.Rv20)
        {
            ModifiedQuant = H263Aic = LoopFilter = true; // AIC is set again for each picture
            Main.UnrestrictedMv = false;
        }
        if (Id == CodecId.H263 && H263Enc.FormatOf(Par.Width, Par.Height) == 8)
            throw Invalid($"The specified picture size of {Par.Width}x{Par.Height} is not valid for the H.263 codec. Valid sizes are 128x96, 176x144, 352x288, 704x576, and 1408x1152. Try H.263+.");
        if (_flv)
        {
            Main.UnrestrictedMv = true;
            RtpMode = false;
        }
        if (Id != CodecId.H263p) return;
        AltInterVlc = _aiv;
        H263Aic = ModifiedQuant = Has(Flag.AcPred);
        Main.UnrestrictedMv = Obmc || LoopFilter || UmvPlus;
        FlipFlopRounding = true;
    }

    protected override void CleanQScales()
    {
        if (Id is CodecId.H263 or CodecId.H263p or CodecId.Flv1) CleanH263QScales();
    }

    protected override void EncodePictureHeader()
    {
        if (_flv) FlvHeader();
        else if (Id == CodecId.Rv10) Rv10Header();
        else if (Id == CodecId.Rv20) Rv20Header();
        else H263Header();
    }

    /// <summary>rv10_encode_picture_header (rv10enc.c).</summary>
    private void Rv10Header()
    {
        ref var pb = ref Main.Pb;
        pb.Put(1, 1);
        pb.Put(1, Main.PictType == PictureType.P ? 1 : 0);
        pb.Put(1, 0); // not a PB frame
        pb.Put(5, Main.QScale);
        pb.Put(12, 0); // position of the first macroblock
        pb.Put(12, Main.MbWidth * Main.MbHeight);
        pb.Put(3, 0);
    }

    private byte[]? _aicDc, _interDc;

    /// <summary>ff_rv20_encode_picture_header (rv20enc.c).</summary>
    private void Rv20Header()
    {
        var s = Main;
        s.Pb.Put(2, s.PictType == PictureType.I ? 1 : 2);
        s.Pb.Put(1, 0);
        s.Pb.Put(5, s.QScale);
        s.Pb.PutS(8, s.PictureNumber);
        s.MbX = s.MbY = 0;
        EncodeMba(s);
        s.Pb.Put(1, s.NoRounding ? 1 : 0);
        H263Aic = s.PictType == PictureType.I;
        _aicDc ??= Mpeg4Tables.AicDcScale.ToArray();
        _interDc ??= Mpeg4Tables.ConstDcScale[..32].ToArray();
        s.YDcScaleTable = s.CDcScaleTable = H263Aic ? _aicDc : _interDc;
    }

    private void H263Header()
    {
        var s = Main;
        int clock = 1, divisor = 60;
        bool plus = Id == CodecId.H263p;
        if (plus)
        {
            long best = int.MaxValue;
            for (int i = 0; i < 2; i++)
            {
                int div = (int)((TbNum * 1800000L + 500L * TbDen) / ((1000L + i) * TbDen));
                div = Math.Clamp(div, 1, 127);
                int error = Math.Abs((int)(TbNum * 1800000L - (1000L + i) * TbDen * div));
                if (error < best) (best, divisor, clock) = (error, div, i);
            }
        }
        bool pcf = clock != 1 || divisor != 60;
        int tr = (int)MathUtil.RescaleRnd(s.PictureNumber, 1800000L * TbNum, (1000 + clock) * divisor * (long)TbDen, Rounding.Zero);
        ref var pb = ref s.Pb;
        int p = s.PictType == PictureType.P ? 1 : 0;
        pb.Put(22, 0x20);
        pb.PutS(8, tr);
        pb.Put(5, 0b10000);
        int format = H263Enc.FormatOf(s.Width, s.Height);
        if (!plus)
        {
            pb.Put(3, format);
            pb.Put(1, p);
            pb.Put(2, 0);
            pb.Put(1, Obmc ? 1 : 0);
            pb.Put(1, 0);
            pb.Put(5, s.QScale);
            pb.Put(1, 0);
        }
        else
        {
            pb.Put(3, 7);
            pb.Put(3, 1);
            pb.Put(3, format == 8 ? 6 : format);
            pb.Put(1, pcf ? 1 : 0);
            pb.Put(1, UmvPlus ? 1 : 0);
            pb.Put(1, 0);
            pb.Put(1, Obmc ? 1 : 0);
            pb.Put(1, H263Aic ? 1 : 0);
            pb.Put(1, LoopFilter ? 1 : 0);
            pb.Put(1, SliceStructured ? 1 : 0);
            pb.Put(2, 0);
            pb.Put(1, AltInterVlc ? 1 : 0);
            pb.Put(1, ModifiedQuant ? 1 : 0);
            pb.Put(4, 8);
            pb.Put(3, p);
            pb.Put(2, 0);
            pb.Put(1, s.NoRounding ? 1 : 0);
            pb.Put(3, 1);
            pb.Put(1, 0);
            if (format == 8)
            {
                int info = H263Enc.AspectToInfo(Par.SampleAspectRatio);
                pb.Put(4, info);
                pb.Put(9, (s.Width >> 2) - 1);
                pb.Put(1, 1);
                pb.Put(9, s.Height >> 2);
                if (info == 15)
                {
                    pb.Put(8, Par.SampleAspectRatio.Num);
                    pb.Put(8, Par.SampleAspectRatio.Den);
                }
            }
            if (pcf)
            {
                pb.Put(1, clock);
                pb.Put(7, divisor);
                pb.PutS(2, tr >> 8);
            }
            if (UmvPlus) pb.Put(2, 1);
            if (SliceStructured) pb.Put(2, 0);
            pb.Put(5, s.QScale);
        }
        pb.Put(1, 0);
        if (!SliceStructured) return;
        pb.Put(1, 1);
        EncodeMba(s);
        pb.Put(1, 1);
    }

    private void FlvHeader()
    {
        var s = Main;
        ref var pb = ref s.Pb;
        pb.Put(17, 1);
        pb.Put(5, 1);
        pb.Put(8, (int)((long)s.PictureNumber * 30 * TbNum / TbDen & 0xFF));
        int format = (s.Width, s.Height) switch
        {
            (352, 288) => 2, (176, 144) => 3, (128, 96) => 4, (320, 240) => 5, (160, 120) => 6, ( <= 255, <= 255) => 0, _ => 1,
        };
        pb.Put(3, format);
        if (format < 2)
        {
            pb.Put(8 << format, s.Width);
            pb.Put(8 << format, s.Height);
        }
        pb.Put(2, s.PictType == PictureType.P ? 1 : 0);
        pb.Put(1, 1);
        pb.Put(5, s.QScale);
        pb.Put(1, 0);
    }

    protected static void EncodeMba(MpvContext s)
    {
        int i = 0;
        while (i < 6 && s.MbNum - 1 > Mpeg4Tables.MbaMax[i]) i++;
        s.Pb.Put(Mpeg4Tables.MbaLength[i], s.MbX + s.MbWidth * s.MbY);
    }

    public override bool IsGobStart(MpvContext s, bool start, int mbX, int mbY) =>
        start && (Id is not (CodecId.H263 or CodecId.H263p) || SliceStructured || s.MbX == 0 && s.MbY % GobIndex == 0);

    public override void WriteResyncHeader(MpvContext s, int mbY)
    {
        if (Id is not (CodecId.H263 or CodecId.H263p)) return;
        if (Id == CodecId.H263p && s.DcVal.Length != 0) s.ResetDc();
        if (MbInfo != 0 && s.Pb.Bytes - s.PrevMbInfo >= MbInfo) s.MbInfoSize += 12;
        s.Pb.Put(17, 1);
        int intra = s.PictType == PictureType.I ? 1 : 0;
        if (SliceStructured)
        {
            s.Pb.Put(1, 1);
            EncodeMba(s);
            if (s.MbNum > 1583) s.Pb.Put(1, 1);
            s.Pb.Put(5, s.QScale);
            s.Pb.Put(1, 1);
            s.Pb.Put(2, intra);
        }
        else
        {
            s.Pb.Put(5, mbY / GobIndex);
            s.Pb.Put(2, intra);
            s.Pb.Put(5, s.QScale);
        }
        s.PrevMbInfo = s.Pb.Count / 8;
    }

    // ---------------------------------------------------------------- macroblocks

    private static ReadOnlySpan<byte> DQuantCode => [1, 0, 9, 2, 3];
    private static ReadOnlySpan<byte> WrongRun => [
        1, 2, 3, 5, 4, 10, 9, 8, 11, 15, 17, 16, 23, 22, 21, 20, 19, 18, 25, 24, 27, 26, 11, 7, 6, 1, 2, 13, 2, 2, 2, 2,
        6, 12, 3, 9, 1, 3, 4, 3, 7, 4, 1, 1, 5, 5, 14, 6, 1, 7, 1, 8, 1, 1, 1, 1, 10, 1, 1, 5, 9, 17, 25, 24,
        29, 33, 32, 41, 2, 23, 28, 31, 3, 22, 30, 4, 27, 40, 8, 26, 6, 39, 7, 38, 16, 37, 15, 10, 11, 12, 13, 14, 1, 21, 20, 18,
        19, 2, 1, 34, 35, 36];

    /// <summary>Decides between the inter and the AIC table for an inter block (Annex S).</summary>
    private bool UseAicTable(MpvContext s, Span<short> block, int last)
    {
        int aicBits = 0, interBits = 0, wrong = -1, prev = -1;
        var scan = IntraScan.Perm;
        for (int i = 0; i <= last; i++)
        {
            int level = Math.Abs((int)block[scan[i]]);
            if (level == 0) continue;
            int run = i - prev - 1, l = i == last ? 1 : 0, code = H263Enc.Inter.Index(l, run, level), aic = H263Enc.Aic.Index(l, run, level);
            interBits += H263Enc.Inter.Bits(code) + 1;
            aicBits += H263Enc.Aic.Bits(aic) + 1;
            if (code == H263Enc.Inter.N) interBits += 14;
            if (aic == H263Enc.Aic.N)
            {
                aicBits += 14;
                wrong += run + 1;
            }
            else wrong += WrongRun[aic];
            prev = i;
        }
        return aicBits < interBits && wrong > 63;
    }

    private void EncodeBlock(MpvContext s, ref PutBits output, int n)
    {
        var block = s.Block(n);
        int last = s.BlockLastIndex[n], i = 0;
        var rl = H263Enc.Inter;
        if (s.MbIntra && !H263Aic)
        {
            int level = block[0];
            if (level > 254) block[0] = 254;
            else if (level < 1) block[0] = 1;
            level = block[0];
            output.Put(8, level == 128 ? 255 : level);
            i = 1;
        }
        else if (s.MbIntra || AltInterVlc && UseAicTable(s, block, last)) rl = H263Enc.Aic;
        var scan = IntraScan.Perm;
        var packed = rl.Packed;
        int prev = i - 1;
        if (last < i) return;
        var pb = output;
        for (ulong left = IntraScan.NonZero(block) & ulong.MaxValue >> 63 - last & ulong.MaxValue << i; left != 0; left &= left - 1)
        {
            i = BitOperations.TrailingZeroCount(left);
            int slevel = block[scan[i & 63]], sign = slevel >> 31, level = (slevel ^ sign) - sign, run = i - prev - 1, l = i == last ? 1 : 0;
            uint c = (uint)level < 64 ? packed[(l << 12 | run << 6 | level) & 8191] : 0;
            prev = i;
            if (c != 0)
            {
                pb.Put((int)(c & 255), c >> 8 | (uint)(sign & 1));
                continue;
            }
            pb.Put(rl.EscBits, rl.EscCode);
            if (!_flv)
            {
                pb.Put(7, l << 6 | run);
                if (level < 128) pb.PutS(8, slevel);
                else
                {
                    pb.Put(8, 128);
                    pb.PutS(5, slevel);
                    pb.PutS(6, slevel >> 5);
                }
            }
            else if (level < 64) pb.Put(15, l << 13 | run << 7 | slevel & 0x7F);
            else pb.Put(19, 1 << 18 | l << 17 | run << 11 | slevel & 0x7FF);
        }
        output = pb;
    }

    /// <summary>h263p_encode_umotion.</summary>
    private static void EncodeUMotion(ref PutBits pb, int val)
    {
        if (val == 0)
        {
            pb.Put(1, 1);
            return;
        }
        uint code = val < 0 ? 2u : 0u, a = (uint)Math.Abs(val);
        int n = 2;
        while (a != 1)
        {
            code |= ((a & 1) << 1 | 1) << n;
            a >>= 1;
            n += 2;
        }
        pb.Put(n + 1, code);
    }

    private void EncodeMv(MpvContext s, int dx, int dy)
    {
        if (!UmvPlus)
        {
            H263Enc.EncodeMotion(ref s.Pb, dx, 1);
            H263Enc.EncodeMotion(ref s.Pb, dy, 1);
            return;
        }
        EncodeUMotion(ref s.Pb, dx);
        EncodeUMotion(ref s.Pb, dy);
        if (dx == 1 && dy == 1) s.Pb.Put(1, 1);
    }

    private static int PredDc(MpvContext s, int n)
    {
        int xy = s.BlockIndex[n], wrap = n < 4 ? s.B8Stride : s.MbStride, a = s.DcVal[xy - 1], c = s.DcVal[xy - wrap];
        return a != 1024 && c != 1024 ? a + c >> 1 : a != 1024 ? a : c;
    }

    /// <summary>h263_encode_mb.</summary>
    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY)
    {
        bool stats = Has(Flag.Pass1);
        Span<short> recDc = stackalloc short[6];
        int cbp, cbpc, cbpy;
        if (!s.MbIntra)
        {
            cbp = s.InterCbp(motionX, motionY);
            if ((cbp | motionX | motionY | s.DQuant | s.MvType) == 0)
            {
                s.Pb.Put(1, 1);
                if (stats)
                {
                    s.MiscBits++;
                    s.LastBits++;
                }
                return;
            }
            s.Pb.Put(1, 0);
            cbpc = cbp & 3;
            cbpy = cbp >> 2;
            if (!AltInterVlc || cbpc != 3) cbpy ^= 15;
            if (s.DQuant != 0) cbpc += 8;
            if (s.MvType != MpvContext.Mv16x16) cbpc += 16;
            s.Pb.Put(Mpeg4Tables.InterMcbpcBits[cbpc], Mpeg4Tables.InterMcbpcCode[cbpc]);
            s.Pb.Put(Mpeg4Tables.CbpyTab[2 * cbpy + 1], Mpeg4Tables.CbpyTab[2 * cbpy]);
            if (s.DQuant != 0) s.Pb.Put(2, (uint)DQuantCode[s.DQuant + 2] & 3);
            if (stats) s.MiscBits += s.BitsDiff();
            if (s.MvType == MpvContext.Mv16x16)
            {
                s.PredMotion(0, 0, out int px, out int py);
                EncodeMv(s, motionX - px, motionY - py);
            }
            else
                for (int i = 0; i < 4; i++)
                {
                    s.PredMotion(i, 0, out int px, out int py);
                    var v = s.Cur.MotionVal[s.BlockIndex[i]];
                    EncodeMv(s, v.X - px, v.Y - py);
                }
            if (stats) s.MvBits += s.BitsDiff();
        }
        else
        {
            cbp = H263Aic ? QuantizeDc(s, recDc) : 0;
            if (!H263Aic)
                for (int i = 0; i < 6; i++)
                    if (s.BlockLastIndex[i] >= 1) cbp |= 32 >> i;
            cbpc = cbp & 3;
            if (s.PictType == PictureType.I)
            {
                if (s.DQuant != 0) cbpc += 4;
                s.Pb.Put(Mpeg4Tables.IntraMcbpcBits[cbpc], Mpeg4Tables.IntraMcbpcCode[cbpc]);
            }
            else
            {
                if (s.DQuant != 0) cbpc += 8;
                s.Pb.Put(1, 0);
                s.Pb.Put(Mpeg4Tables.InterMcbpcBits[cbpc + 4], Mpeg4Tables.InterMcbpcCode[cbpc + 4]);
            }
            if (H263Aic) s.Pb.Put(1, 0);
            cbpy = cbp >> 2;
            s.Pb.Put(Mpeg4Tables.CbpyTab[2 * cbpy + 1], Mpeg4Tables.CbpyTab[2 * cbpy]);
            if (s.DQuant != 0) s.Pb.Put(2, (uint)DQuantCode[s.DQuant + 2] & 3);
            if (stats) s.MiscBits += s.BitsDiff();
        }
        var pb = s.Pb;
        for (int i = 0; i < 6; i++) EncodeBlock(s, ref pb, i);
        s.Pb = pb;
        if (H263Aic && s.MbIntra)
            for (int i = 0; i < 6; i++) s.Block(i)[0] = recDc[i];
        if (!stats) return;
        if (!s.MbIntra) s.PTexBits += s.BitsDiff();
        else
        {
            s.ITexBits += s.BitsDiff();
            s.ICount++;
        }
    }

    private int QuantizeDc(MpvContext s, Span<short> recDc)
    {
        int cbp = 0;
        for (int i = 0; i < 6; i++)
        {
            int scale = i < 4 ? s.YDcScale : s.CDcScale, pred = PredDc(s, i), level = (short)(s.Block(i)[0] - pred);
            level = (level >= 0 ? level + (scale >> 1) : level - (scale >> 1)) / scale;
            if (!ModifiedQuant) level = Math.Clamp(level, -127, 127);
            s.Block(i)[0] = (short)level;
            recDc[i] = (short)Math.Clamp((int)(short)(scale * level + pred) | 1, 0, 2047);
            s.DcVal[s.BlockIndex[i]] = recDc[i];
            if (s.BlockLastIndex[i] > 0 || s.BlockLastIndex[i] == 0 && level != 0) cbp |= 32 >> i;
        }
        return cbp;
    }
}
