// Port of vp8_set_speed_features of libvpx vp8/encoder/onyx_if.c and of the constants of vp8/encoder/rdopt.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>What the encoder tries at each speed, and the weights of its decisions.</summary>
internal sealed partial class Vp8Encoder
{
    private const int Never = int.MaxValue;
    public readonly Vp8ModeCosts Costs = new();
    public int RdMult, RdDiv;

    /// <summary>THR_MODES: the order in which modes are tried.</summary>
    public const int ThrZero1 = 0, ThrDc = 1, ThrNearest1 = 2, ThrNear1 = 3, ThrZero2 = 4, ThrNearest2 = 5, ThrZero3 = 6, ThrNearest3 = 7, ThrNear2 = 8, ThrNear3 = 9, ThrV = 10, ThrH = 11, ThrTm = 12,
        ThrNew1 = 13, ThrNew2 = 14, ThrNew3 = 15, ThrSplit1 = 16, ThrSplit2 = 17, ThrSplit3 = 18, ThrB = 19;

    // Values alternate with the speed from which the next one is used; good quality has 1 to 6, realtime coding 7 and more.
    private static ReadOnlySpan<int> ThreshZnn => [0, 3, 1500, 4, 2000, 7, 1000, 9, 2000, Never];
    private static ReadOnlySpan<int> ThreshVh => [1000, 3, 1500, 4, 2000, 7, 1000, 8, 2000, 14, Never, Never];
    private static ReadOnlySpan<int> ThreshB => [2000, 1, 2500, 3, 5000, 4, 7500, 7, 2500, 8, 5000, 13, Never, Never];
    private static ReadOnlySpan<int> ThreshTm => [1000, 3, 1500, 4, 2000, 7, 0, 8, 1000, 9, 2000, 14, Never, Never];
    private static ReadOnlySpan<int> ThreshNew1Map => [1000, 3, 2000, 7, 2000, Never];
    private static ReadOnlySpan<int> ThreshNew2Map => [1000, 3, 2000, 4, 2500, 6, 4000, 7, 2000, 9, 2500, 12, 4000, Never];
    private static ReadOnlySpan<int> ThreshSplit1Map => [2500, 1, 1700, 3, 10000, 4, 25000, 5, Never, 7, 5000, 8, 10000, 9, 25000, 10, Never, Never];
    private static ReadOnlySpan<int> ThreshSplit2Map => [5000, 1, 4500, 3, 20000, 4, 50000, 5, Never, 7, 10000, 8, 20000, 9, 50000, 10, Never, Never];
    private static ReadOnlySpan<int> CheckZn2 => [0, 17, 2, 18, 4, 19, 8, Never];
    private static ReadOnlySpan<int> CheckVhb => [0, 6, 2, 7, 0, 10, 2, 12, 4, Never];
    private static ReadOnlySpan<int> CheckNear2 => [0, 6, 2, 7, 0, 10, 2, 17, 4, 18, 8, 19, 16, Never];
    private static ReadOnlySpan<int> CheckNew1 => [0, 17, 2, 18, 4, 19, 8, Never];
    private static ReadOnlySpan<int> CheckNew2 => [0, 6, 4, 7, 0, 10, 4, 17, 8, 18, 16, 19, 32, Never];
    private static ReadOnlySpan<int> CheckSplit1 => [0, 3, 2, 4, 7, 8, 2, 9, 7, Never];
    private static ReadOnlySpan<int> CheckSplit2 => [0, 2, 2, 3, 4, 4, 15, 8, 4, 9, 15, Never];

    /// <summary>speed_map.</summary>
    private static int SpeedMap(int speed, ReadOnlySpan<int> map)
    {
        int i = 0;
        while (speed >= map[i + 1]) i += 2;
        return map[i];
    }

    /// <summary>vp8_set_speed_features.</summary>
    private void SetSpeedFeatures()
    {
        ref var sf = ref Sf;
        int mode = CompressorSpeed, speed = Speed;
        X.TestedSoFar = X.DotSuppressCount = 0;
        sf = new Vp8SpeedFeatures
        {
            Rd = true, ImprovedQuant = true, AutoFilter = true, RecodeLoop = 1, QuarterPixelSearch = true, HalfPixelSearch = true, IterativeSubPixel = true, OptimizeCoefficients = true,
            NoSkipBlock4x4Search = true, MaxStepSearchSteps = 8, ImprovedMvPred = true,
        };
        int step = mode switch { 0 => 0, 2 => speed + 7, _ => Math.Min(speed, 5) + 1 };
        var t = ThreshMult;
        Array.Clear(t);
        t[ThrZero2] = t[ThrZero3] = t[ThrNearest2] = t[ThrNearest3] = t[ThrNear2] = t[ThrNear3] = SpeedMap(step, ThreshZnn);
        t[ThrV] = t[ThrH] = SpeedMap(step, ThreshVh);
        t[ThrB] = SpeedMap(step, ThreshB);
        t[ThrTm] = SpeedMap(step, ThreshTm);
        t[ThrNew1] = SpeedMap(step, ThreshNew1Map);
        t[ThrNew2] = t[ThrNew3] = SpeedMap(step, ThreshNew2Map);
        t[ThrSplit1] = SpeedMap(step, ThreshSplit1Map);
        t[ThrSplit2] = t[ThrSplit3] = SpeedMap(step, ThreshSplit2Map);
        if (speed <= 6 && _oxcf.NumberOfLayers > 1 && (RefFrameFlags & LastFlag) != 0 && (RefFrameFlags & GoldFlag) != 0)
        {
            int shift = ClosestReferenceFrame == GoldenFrame ? 3 : 1;
            t[ThrZero2] >>= shift;
            t[ThrNearest2] >>= shift;
            t[ThrNear2] >>= shift;
        }
        var c = ModeCheckFreq;
        Array.Clear(c);
        c[ThrZero2] = c[ThrZero3] = c[ThrNearest2] = c[ThrNearest3] = SpeedMap(step, CheckZn2);
        c[ThrNear2] = c[ThrNear3] = SpeedMap(step, CheckNear2);
        c[ThrV] = c[ThrH] = c[ThrB] = SpeedMap(step, CheckVhb);
        c[ThrNew1] = SpeedMap(speed == 10 && mode == 2 ? 16 : step, CheckNew1);
        c[ThrNew2] = c[ThrNew3] = SpeedMap(step, CheckNew2);
        c[ThrSplit1] = SpeedMap(step, CheckSplit1);
        c[ThrSplit2] = c[ThrSplit3] = SpeedMap(step, CheckSplit2);
        if (mode == 1)
        {
            if (speed > 0)
            {
                sf.OptimizeCoefficients = sf.NoSkipBlock4x4Search = false;
                sf.UseFastQuantForPick = true;
                sf.FirstStep = 1;
            }
            if (speed > 2)
            {
                sf.ImprovedQuant = false;
                sf.RecodeLoop = 2;
            }
            if (speed > 3)
            {
                sf.RecodeLoop = 0;
                sf.Rd = false;
            }
            if (speed > 4) sf.AutoFilter = false;
        }
        else if (mode == 2) SetRealtimeFeatures(speed);
        if (Pass == 1) sf.ImprovedQuant = sf.OptimizeCoefficients = false;
        X.RegularQuantizer = sf.ImprovedQuant;
    }

    private void SetRealtimeFeatures(int speed)
    {
        ref var sf = ref Sf;
        sf.OptimizeCoefficients = false;
        sf.RecodeLoop = 0;
        if (speed > 0)
        {
            sf.ImprovedQuant = sf.NoSkipBlock4x4Search = false;
            sf.UseFastQuantForPick = true;
            sf.FirstStep = 1;
        }
        if (speed > 2) sf.AutoFilter = false;
        if (speed > 3)
        {
            sf.Rd = false;
            sf.AutoFilter = true;
        }
        if (speed > 4)
        {
            sf.AutoFilter = sf.IterativeSubPixel = false;
            sf.HexSearch = true;
        }
        if (speed > 6)
        {
            RaiseThresholds(speed);
            sf.ImprovedMvPred = false;
        }
        if (speed > 8) sf.QuarterPixelSearch = false;
        SimpleFilter = _version != 0 || speed >= 14;
        if (speed >= 15) sf.HalfPixelSearch = false;
        Array.Clear(X.ErrorBins);
    }

    /// <summary>At high speeds, vectors are only searched where the error is as large as that of a share of the macroblocks of the last picture.</summary>
    private void RaiseThresholds(int speed)
    {
        var bins = X.ErrorBins;
        int i = 0, first = (_oxcf.EncodeBreakout > 2000 ? (int)_oxcf.EncodeBreakout : 2000) >> 7;
        uint skipped = 0, sum = 0;
        for (; i < Math.Min(first, 1024); i++) skipped += (uint)bins[i];
        i = first;
        for (; i < 1024; i++)
        {
            sum += (uint)bins[i];
            if (10 * sum >= (uint)(speed - 6) * ((uint)Mbs - skipped)) break;
        }
        int threshold = Math.Max((i - 1) << 7, 2000), references = System.Numerics.BitOperations.PopCount((uint)RefFrameFlags & 7);
        var t = ThreshMult;
        if (references > 0) (t[ThrNew1], t[ThrNearest1], t[ThrNear1]) = (threshold, threshold >> 1, threshold >> 1);
        if (references > 1) (t[ThrNew2], t[ThrNearest2], t[ThrNear2]) = (threshold << 1, threshold, threshold);
        if (references > 2) (t[ThrNew3], t[ThrNearest3], t[ThrNear3]) = (threshold << 1, threshold, threshold);
    }

    private static ReadOnlySpan<byte> RdIiFactor => [4, 4, 3, 2, 1];

    /// <summary>vp8_initialize_rd_consts.</summary>
    private void InitRdConstants(int quantizer)
    {
        double capped = Math.Min(quantizer, 160);
        if (X.ZbinOverQuant > 0) capped = (int)(capped * (1.0 + 0.0015625 * X.ZbinOverQuant));
        RdMult = (int)(2.80 * (capped * capped));
        if (Pass == 2 && FrameType != KeyFrame)
        {
            int ratio = (int)Math.Min(_twoPass.NextIiRatio, 31);
            RdMult += RdMult * (ratio < RdIiFactor.Length ? RdIiFactor[ratio] : 0) >> 4;
        }
        X.ErrorPerBit = Math.Max(RdMult / 110, 1);
        SetSpeedFeatures();
        Array.Clear(X.ModeTestHits);
        int q = Math.Max((int)Math.Pow(quantizer, 1.25), 8);
        bool large = RdMult > 1000;
        RdDiv = large ? 1 : 100;
        if (large) RdMult /= 100;
        for (int i = 0; i < MaxModes; i++)
        {
            int t = ThreshMult[i];
            if (large) t = t < Never ? t * q / 100 : Never;
            else t = t < Never / q ? t * q : Never;
            RdBaselineThresh[i] = X.RdThresholds[i] = t;
        }
        Costs.InitTokens((RefreshAltRef ? _contextAltRef : RefreshGolden ? _contextGolden : _contextLast).Coef);
        Costs.Init(Fc);
    }

    private static ReadOnlySpan<short> AutoSpeedThresh => [1000, 200, 150, 130, 150, 125, 120, 115, 115, 115, 115, 115, 115, 115, 115, 115, 105];

    /// <summary>vp8_auto_select_speed.</summary>
    private void ChooseSpeed()
    {
        int time = (int)(1000000 / _framerate) * (16 - _oxcf.CpuUsed) / 16;
        if (_avgPickModeTime >= time || _avgEncodeTime - _avgPickModeTime >= time)
        {
            Speed = Math.Min(Speed + 4, 16);
            _avgPickModeTime = _avgEncodeTime = 0;
            return;
        }
        if (_avgPickModeTime == 0)
        {
            Speed = 4;
            return;
        }
        if (time * 100 < _avgEncodeTime * 95)
        {
            Speed = Math.Min(Speed + 2, 16);
            _avgPickModeTime = _avgEncodeTime = 0;
        }
        if (time * 100 > _avgEncodeTime * AutoSpeedThresh[Speed])
        {
            Speed = Math.Max(Speed - 1, 4);
            _avgPickModeTime = _avgEncodeTime = 0;
        }
    }
}
