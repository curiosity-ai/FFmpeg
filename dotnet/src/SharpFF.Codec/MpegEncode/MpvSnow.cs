// Port of the parts of libavcodec/snowenc.c that use the motion estimation and the rate control of the mpegvideo encoder (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using SharpFF.Codec.H264;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

internal sealed partial class MpvContext
{
    /// <summary>Set by the Snow encoder: sub-pel samples come from the filters of H.264.</summary>
    public bool Snow;
    private readonly Vec[] _snowLast = new Vec[3];

    /// <summary>The replacements of the hpel and qpel tables; mx and my are quarter samples.</summary>
    private static void SnowPut(int size, int mx, int my, byte[] d, int dof, byte[] s, int so, int stride, int h) =>
        H264Qpel.Luma<Px8, H264Qpel.Put>(d, dof, stride, s, so, stride, size == 0 ? 16 : 8, h, mx, my);

    /// <summary>The preparation of encode_q_branch before its reference loop. (w, h) is the size of the block grid in pixels.</summary>
    public void SnowBegin(int px, int py, int blockW, int w, int h, Vec left, Vec top, Vec topRight, Vec cur, Vec right, Vec bottom)
    {
        MeSkip = false;
        DiaSize = M.Opt.DiaSize;
        SetPenalties();
        FCode = 1;
        _mvPen = MvPenalty[1];
        int q = M.QuarterSample ? 1 : 0, shift = 1 + q, range = MaxMv >> (1 + q);
        _xmin = Math.Max(-px - 16 + 3, -range);
        _ymin = Math.Max(-py - 16 + 3, -range);
        _xmax = Math.Min(-px - blockW + w + 16 - 3, range);
        _ymax = Math.Min(-py - blockW + h + 16 - 3, range);
        int hx = _xmax << shift, hy = _ymax << shift, lx = _xmin << shift;
        var p = _p;
        p[2] = Math.Min(left.X, hx);
        p[3] = Math.Min(left.Y, hy);
        p[4] = Math.Min(top.X, hx);
        p[5] = Math.Min(top.Y, hy);
        p[6] = Math.Min(Math.Max(topRight.X, lx), hx);
        p[7] = Math.Min(topRight.Y, hy);
        p[8] = MidPred(p[2], p[4], p[6]);
        p[9] = MidPred(p[3], p[5], p[7]);
        (_predX, _predY) = py == 0 ? (p[2], p[3]) : (p[8], p[9]);
        (_snowLast[0], _snowLast[1], _snowLast[2]) = (cur, right, bottom);
    }

    /// <summary>The body of the reference loop of encode_q_branch.</summary>
    public int SnowSearch(EncPic src, EncPic r, int refIndex, int px, int py, int level, int blockW, out int mx, out int my)
    {
        InitRef(src, r, null, px, py, 0);
        int score = EpzsSearch(out mx, out my, _p, 0, 0, _snowLast, (1 << 16) >> (M.QuarterSample ? 2 : 1), level, blockW);
        SubSearch(ref mx, ref my, score, 0, 0, level, blockW);
        return GetMbScore(mx, my, 0, 0, level, blockW, false) + 2 * MathUtil.Log2((uint)(2 * refIndex) | 1) * _penalty;
    }
}

internal abstract partial class MpvEnc
{
    /// <summary>The parts of ff_mpv_encode_init that Snow does itself.</summary>
    protected void InitSnow()
    {
        var s = Main;
        (_gopSize, _maxBFrames) = (Opt.GopSize, 0);
        QuarterSample = Has(Flag.QPel);
        BitExact = Has(Flag.BitExact);
        LowDelay = false;
        int gcd = (int)MathUtil.Gcd(TimeBase.Den, TimeBase.Num);
        (TbNum, TbDen) = (TimeBase.Num / gcd, TimeBase.Den / gcd);
        InitMotionEstimation();
        s.Snow = s.UnrestrictedMv = true;
        s.MvPenalty = H263Enc.MvPenalty;
        (s.FCode, s.BCode, s.MvO, s.MbStride) = (0, 0, 0, 2);
        (_lMin, _lMax) = (Opt.MbLMin != 0 ? Opt.MbLMin : 2 * Qp2Lambda, Opt.MbLMax != 0 ? Opt.MbLMax : 31 * Qp2Lambda);
        s.MbNum = (s.Width * s.Height + 255) / 256;
        if (Has(Flag.Pass2) || !Has(Flag.QScale)) InitRateControl();
        if (Has(Flag.Pass1)) _stats = new();
    }

    /// <summary>Entry of the statistics of the first pass for a picture.</summary>
    protected PictureType SnowPass2Type(int number) => number < _rcEntries.Length ? (PictureType)_rcEntries[number].NewPictType
        : throw SharpFFException.InvalidData("Pass-2 statistics contain fewer frames than the input.");

    protected int SnowQuality(bool dryRun) => (int)RateEstimateQScale(dryRun);

    protected void SnowSetComplexity(PictureType type, long sum) => (_mbVarSum, _mcMbVarSum) = type == PictureType.I ? (sum, 0L) : (0L, sum);

    /// <summary>The end of encode_frame.</summary>
    protected void SnowFinishFrame(int bits, int miscBits, int mvBits, bool pass1Rc)
    {
        var s = Main;
        _frameBits = bits;
        (s.MiscBits, s.MvBits, s.PTexBits) = (miscBits, mvBits, bits - miscBits - mvBits);
        _totalBits += bits;
        if (pass1Rc) RateEstimateQScale(false);
        if (Has(Flag.Pass1)) _stats!.Append(Pass1Stats(s));
        _lastPictType = s.PictType;
    }
}
