// Port of libvpx vp9/encoder/vp9_{aq_variance,aq_complexity,aq_360,segmentation}.c (BSD-3-Clause; Copyright (c) 2013 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>The adaptive quantization modes other than cyclic refresh: they give each segment a quantizer when the frame type allows it.</summary>
internal sealed partial class Vp9Encoder
{
    private static ReadOnlySpan<double> VarianceRateRatio => [2.5, 2.0, 1.5, 1.0, 0.75, 1.0, 1.0, 1.0];
    private static ReadOnlySpan<double> Rate360Ratio => [1.0, 0.75, 0.6, 0.5, 0.4, 0.3, 0.25, 0.0];
    private static ReadOnlySpan<double> ComplexityQFactor => [1.75, 1.25, 1.05, 1.00, 0.90, 2.00, 1.50, 1.15, 1.00, 0.85, 2.50, 1.75, 1.25, 1.00, 0.80];
    private static ReadOnlySpan<double> ComplexityTransitions => [0.15, 0.30, 0.55, 2.00, 100.0, 0.20, 0.40, 0.65, 2.00, 100.0, 0.25, 0.50, 0.75, 2.00, 100.0];
    private static ReadOnlySpan<double> ComplexityVarThresholds => [-4.0, -3.0, -2.0, 100.0, 100.0, -3.5, -2.5, -1.5, 100.0, 100.0, -3.0, -2.0, -1.0, 100.0, 100.0];

    private bool KeepsNoSegments => Cm.IntraOnlyFrame || Cm.ErrorResilient || RefreshAltRefFrame || ForceUpdateSegmentation || (RefreshGoldenFrame && !Rc.IsSrcFrameAltRef);

    /// <summary>The quantizer difference of a segment; a lossy frame does not get a lossless one.</summary>
    private int SegmentDelta(double ratio)
    {
        int delta = QDeltaByRate(Cm.FrameType, Cm.BaseQIndex, ratio);
        return Cm.BaseQIndex != 0 && Cm.BaseQIndex + delta == 0 ? 1 - Cm.BaseQIndex : delta;
    }

    private void SetSegmentRatios(ReadOnlySpan<double> ratios)
    {
        Cm.Seg.Enable();
        Cm.Seg.ClearAll();
        Cm.Seg.AbsDelta = false;
        for (int i = 0; i < ratios.Length; i++)
        {
            int delta = SegmentDelta(ratios[i]);
            if (ratios[i] == 1.0) continue;
            Cm.Seg.Set(i, SegAltQ, delta);
            Cm.Seg.EnableFeature(i, SegAltQ);
        }
    }

    /// <summary>vp9_vaq_frame_setup.</summary>
    private void SetupVarianceAq()
    {
        if (KeepsNoSegments) SetSegmentRatios(VarianceRateRatio);
    }

    /// <summary>vp9_360aq_segment_id: equirectangular video has the least detail at the poles.</summary>
    public static int Segment360(int miRow, int miRows) =>
        miRow < miRows / 8 || miRow > miRows - miRows / 8 ? 2 : miRow < miRows / 4 || miRow > miRows - miRows / 4 ? 1 : 0;

    /// <summary>vp9_360aq_frame_setup.</summary>
    private void Setup360Aq()
    {
        if (Cm.IntraOnlyFrame || ForceUpdateSegmentation || Cm.ErrorResilient) SetSegmentRatios(Rate360Ratio);
    }

    private int ComplexityStrength()
    {
        int q = Cm.AcQuant(Cm.BaseQIndex, 0) / 4;
        return q > 25 ? 2 : q > 10 ? 1 : 0;
    }

    /// <summary>vp9_setup_in_frame_q_adj.</summary>
    private void SetupComplexityAq()
    {
        if (!KeepsNoSegments) return;
        int strength = ComplexityStrength();
        Array.Fill(SegmentationMap, (byte)3);
        Cm.Seg.ClearAll();
        if (Rc.Sb64TargetRate < 256)
        {
            Cm.Seg.Disable();
            return;
        }
        Cm.Seg.Enable();
        Cm.Seg.AbsDelta = false;
        for (int i = 0; i < 5; i++)
        {
            if (i == 3) continue;
            int delta = SegmentDelta(ComplexityQFactor[strength * 5 + i]);
            if (Cm.BaseQIndex + delta <= 0) continue;
            Cm.Seg.EnableFeature(i, SegAltQ);
            Cm.Seg.Set(i, SegAltQ, delta);
        }
    }

    /// <summary>vp9_caq_select_segment: cheap flat blocks get a finer quantizer.</summary>
    public void SelectComplexitySegment(int bsize, int miRow, int miCol, int projectedRate)
    {
        int w = Math.Min(Cm.MiCols - miCol, Num8x8BlocksWideLookup[bsize]), h = Math.Min(Cm.MiRows - miRow, Num8x8BlocksHighLookup[bsize]);
        int targetRate = Rc.Sb64TargetRate * w * h * 256 / 64, strength = ComplexityStrength() * 5;
        double threshold = Oxcf.Pass == 2 ? Math.Max(TwoPass.MbAvEnergy, 8.0) : 10.0;
        X.SetupSource(Source!, miRow, miCol);
        double logVariance = X.LogBlockVariance(bsize);
        int segment = 4;
        for (int i = 0; i < 5; i++)
            if (projectedRate < targetRate * ComplexityTransitions[strength + i] && logVariance < threshold + ComplexityVarThresholds[strength + i])
            {
                segment = i;
                break;
            }
        for (int y = 0; y < h; y++) SegmentationMap.AsSpan((miRow + y) * Cm.MiCols + miCol, w).Fill((byte)segment);
    }
}
