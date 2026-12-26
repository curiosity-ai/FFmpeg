// Port of the frame level of the first pass in libvpx vp9/encoder/vp9_firstpass.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

internal sealed partial class Vp9Encoder
{
    private void InitFirstPass() => TwoPass.TotalStats = new Vp9FirstPassStats { Duration = 1.0 };

    /// <summary>vp9_first_pass: measures a picture; the result is in <see cref="Vp9TwoPassState.ThisFrameStats"/>.</summary>
    private void FirstPass(LookaheadEntry source)
    {
        var cm = Cm;
        var x = X;
        var tp = TwoPass;
        cm.FrameType = !RefreshAltRefFrame && (cm.CurrentVideoFrame == 0 || ForceKeyFrame) ? KeyFrame : InterFrame;
        Rc.FramesToKey = int.MaxValue;
        int q = 0;
        while (q < MaxQ && Cm.QIndexToQ(q) < 10.0) q++;
        SetQuantizer(q);
        x.Lossless = Oxcf.IsLossless;
        x.Grid = cm.MiGrid;
        x.GridPos = cm.MiOrigin;
        x.Grid[cm.MiOrigin] = x.Mi = cm.MiPool[cm.MiOrigin];
        x.InitPlaneQuantizers();
        x.SkipRecode = false;
        MvProb.Default.CopyTo(cm.Fc.Mv);
        x.InitializeRdConsts();
        cm.Log2TileRows = cm.Log2TileCols = 0;
        for (int i = 0; i < 3; i++) x.Planes[i].Use(x.Root.None.Coefs[i]);

        int golden = cm.RefFrameMap[GldFbIdx], last = cm.RefFrameMap[LstFbIdx], current = cm.NewPicture;
        var sums = new Vp9FirstPassSums { ImageDataStartRow = -1 };
        x.FirstPassEncode(ref sums, Source!, _unscaledLastSource, cm.NewFrame, last < 0 ? null : cm.Pictures[last].Frame, golden < 0 ? null : cm.Pictures[golden].Frame);
        var stats = Summarize(ref sums);
        stats.Duration = Math.Max(1.0, source.End - source.Start);
        tp.ThisFrameStats = stats;
        tp.TotalStats.Add(stats, 1);

        if (tp.SrUpdateLag > 3 || (cm.CurrentVideoFrame > 0 && stats.PcntInter > 0.20 && stats.IntraError / NotZero(stats.CodedError) > 2.0))
        {
            if (golden >= 0) cm.SetReference(GldFbIdx, last);
            tp.SrUpdateLag = 1;
        }
        else tp.SrUpdateLag++;
        cm.NewFrame.ExtendBorders();
        cm.SetReference(LstFbIdx, current);
        if (cm.CurrentVideoFrame == 0) cm.SetReference(GldFbIdx, current);
        cm.CurrentVideoFrame++;
        cm.CurrentFrameCodingIndex++;
    }

    /// <summary>DOUBLE_DIVIDE_CHECK.</summary>
    private static double NotZero(double v) => v < 0 ? v - 0.000001 : v + 0.000001;

    /// <summary>first_pass_stat_calc.</summary>
    private Vp9FirstPassStats Summarize(ref Vp9FirstPassSums s)
    {
        var cm = Cm;
        int n = cm.MbCount;
        double least = 200 * Math.Sqrt(n);
        if (s.ImageDataStartRow > cm.MbRows / 2 || s.ImageDataStartRow == -1) s.ImageDataStartRow = cm.MbRows / 2;
        if (s.ImageDataStartRow > 0) s.IntraSkipCount = Math.Max(0, s.IntraSkipCount - s.ImageDataStartRow * cm.MbCols * 2);
        var r = new Vp9FirstPassStats
        {
            Weight = s.IntraFactor / n * (s.BrightnessFactor / n), Frame = cm.CurrentVideoFrame, CodedError = ((s.CodedError >> 8) + least) / n,
            SrCodedError = ((s.SrCodedError >> 8) + least) / n, IntraError = ((s.IntraError >> 8) + least) / n, FrameNoiseEnergy = (double)s.FrameNoiseEnergy / n, Count = 1.0,
            PcntInter = (double)s.InterCount / n, PcntSecondRef = (double)s.SecondRefCount / n, PcntNeutral = s.NeutralCount / n, PcntIntraLow = s.IntraCountLow / n,
            PcntIntraHigh = s.IntraCountHigh / n, IntraSkipPct = (double)s.IntraSkipCount / n, IntraSmoothPct = (double)s.IntraSmoothCount / n, InactiveZoneRows = s.ImageDataStartRow,
        };
        if (s.MvCount <= 0) return r;
        int m = s.MvCount;
        r.NewMvCount = (double)s.NewMvCount / n;
        r.MvR = (double)s.SumMvR / m;
        r.MvRAbs = (double)s.SumMvRAbs / m;
        r.MvC = (double)s.SumMvC / m;
        r.MvCAbs = (double)s.SumMvCAbs / m;
        r.MvRv = (s.SumMvRs - (double)s.SumMvR * s.SumMvR / m) / m;
        r.MvCv = (s.SumMvCs - (double)s.SumMvC * s.SumMvC / m) / m;
        r.MvInOutCount = (double)s.SumInVectors / (m * 2);
        r.PcntMotion = (double)m / n;
        return r;
    }
}
