// Port of vp8_encode_frame of libvpx vp8/encoder/encodeframe.c and of vp8/encoder/ethreading.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>Codes the macroblocks of a picture.</summary>
internal sealed partial class Vp8Encoder
{
    /// <summary>vp8_encode_frame.</summary>
    private void EncodeFrame()
    {
        var x = X;
        if (CompressorSpeed == 2)
        {
            if (_oxcf.CpuUsed < 0) Speed = -_oxcf.CpuUsed;
            else ChooseSpeed();
        }
        x.InitFrameQuantizer();
        InitRdConstants(Vp8QuantTables.DcQuant(BaseQIndex));
        x.SadPerBit16 = Vp8EncTables.SadPerBit16[BaseQIndex];
        x.SadPerBit4 = Vp8EncTables.SadPerBit4[BaseQIndex];
        var frame = Frames[NewIndex];
        if (_oxcf.Tuning == VpxTuning.Ssim)
        {
            InitContext();
            x.InitPicture(Source!, frame);
            x.BuildActivityMap();
        }
        InitContext();
        SetReferenceCosts(x.ReferenceCost);
        x.InitPicture(Source!, frame);
        x.ClearCounts();
        for (int i = 1; i < Coders.Length; i++) Coders[i].InitThread(x, Source!, frame);
        CodeRows();
        for (int i = 1; i < Coders.Length; i++) x.AddCounts(Coders[i]);

        var segments = x.SegmentCounts;
        if (SegmentationEnabled && UpdateSegmentationMap)
        {
            var p = SegmentTreeProbs;
            Array.Fill(p, (byte)255);
            int low = segments[0] + segments[1], high = segments[2] + segments[3];
            if (low + high != 0)
            {
                p[0] = SegmentProb(low, low + high);
                if (low > 0) p[1] = SegmentProb(segments[0], low);
                if (high > 0) p[2] = SegmentProb(segments[2], high);
            }
        }
        _projectedFrameSize = x.TotalRate >> 8;
        var usage = x.RefFrameUsage;
        if (FrameType == KeyFrame) ThisFramePercentIntra = 100;
        else if (usage[0] + usage[1] + usage[2] + usage[3] is int total and not 0) ThisFramePercentIntra = usage[IntraFrame] * 100 / total;
        if (FrameType != KeyFrame && (_oxcf.NumberOfLayers > 1 || (!RefreshAltRef && !RefreshGolden))) ConvertReferenceCounts();
    }

    private static byte SegmentProb(int part, int all) => (byte)Math.Max(part * 255 / all, 1);

    /// <summary>The rows go to the threads in turn. What a thread learns decides about its later rows, but not about those of others, so that their timing does not matter.</summary>
    private void CodeRows()
    {
        for (int row = 0; row < MbRows; row++) Coders[row % Coders.Length].CodeRow(row);
    }

    /// <summary>The part of init_encode_frame_mb_context that is not about a thread.</summary>
    private void InitContext()
    {
        if (FrameType == KeyFrame) Fc.SetDefaultModeProbs();
        SetupIntraBorders(Frames[NewIndex]);
        Array.Clear(AboveContext);
    }

    /// <summary>vp8_setup_intra_recon.</summary>
    private static void SetupIntraBorders(VpxFrame f)
    {
        f.Data.AsSpan(f.YOff - 1 - f.YStride, f.YWidth + 5).Fill(127);
        for (int y = 0, i = f.YOff - 1; y < f.YHeight; y++, i += f.YStride) f.Data[i] = 129;
        for (int p = 0; p < 2; p++)
        {
            int o = p == 0 ? f.UOff : f.VOff;
            f.Data.AsSpan(o - 1 - f.UvStride, f.YWidth / 2 + 5).Fill(127);
            for (int y = 0, i = o - 1; y < f.YHeight / 2; y++, i += f.UvStride) f.Data[i] = 129;
        }
    }

    private void SetReferenceCosts(int[] cost)
    {
        bool layers = _oxcf.NumberOfLayers > 1;
        var (last, golden) = RefFrameFlags switch
        {
            LastFlag => (255, 128),
            GoldFlag when layers => (1, 255),
            AltFlag when layers => (1, 1),
            _ => (ProbLastCoded, ProbGfCoded),
        };
        ReferenceCosts(cost, ProbIntraCoded, last, golden);
    }
}
