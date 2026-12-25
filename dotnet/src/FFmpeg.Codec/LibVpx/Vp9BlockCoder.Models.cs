// Port of the learned partition decisions of libvpx vp9/encoder/vp9_encodeframe.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.Intrinsics;
using static FFmpeg.Codec.LibVpx.Vp9Const;
using static FFmpeg.Codec.LibVpx.Vp9EncTables;

namespace FFmpeg.Codec.LibVpx;

internal sealed partial class Vp9BlockCoder
{
    /// <summary>nn_predict for a network with one hidden layer of 8, 16 or 24 nodes. Every node sums its inputs in the order of C.</summary>
    private static void Predict(ReadOnlySpan<float> net, ReadOnlySpan<float> input, int nodes, Span<float> output)
    {
        Span<float> hidden = stackalloc float[24];
        int inputs = input.Length;
        for (int n = 0; n < nodes; n += 8)
        {
            var sum = Vector256<float>.Zero;
            for (int i = 0; i < inputs; i++) sum += Vector256.Create(net.Slice(i * nodes + n, 8)) * Vector256.Create(input[i]);
            sum += Vector256.Create(net.Slice(inputs * nodes + n, 8));
            Vector256.ConditionalSelect(Vector256.GreaterThan(sum, Vector256<float>.Zero), sum, Vector256<float>.Zero).CopyTo(hidden[n..]);
        }
        var weights = net[((inputs + 1) * nodes)..];
        var bias = weights[(nodes * output.Length)..];
        for (int o = 0; o < output.Length; o++)
        {
            float v = 0;
            for (int i = 0; i < nodes; i++) v += weights[o * nodes + i] * hidden[i];
            output[o] = v + bias[o];
        }
    }

    private static float Relation(ModeInfo? m, int bsize) => m == null ? 0 : m.SbType < bsize ? 2 : m.SbType == bsize ? 1 : 0;

    /// <summary>ml_pruning_partition: whether to stop after the undivided block.</summary>
    private bool PredictNoSplit(ModeContext ctx, int bsize)
    {
        int offset = bsize == Block64x64 ? 0 : bsize == Block32x32 ? 8 : 16;
        var mv = ctx.Mic.Mv[0];
        ReadOnlySpan<float> mean = Vp9PartitionModels.FeatureMean.Slice(offset, 8), sd = Vp9PartitionModels.FeatureStd.Slice(offset, 8), w = Vp9PartitionModels.LinearWeights.Slice(offset, 8);
        Span<float> f =
        [
            (ctx.Rate - mean[0]) / sd[0],
            (ctx.Dist - mean[1]) / sd[1],
            ((float)(Math.Abs((int)mv.Col) + Math.Abs((int)mv.Row)) / 2 - mean[2]) * sd[2],
            ((Relation(LeftMi, bsize) + Relation(AboveMi, bsize)) / 2 - mean[3]) * sd[3],
            (ctx.SumYEobs - mean[4]) / sd[4],
            (Cm.BaseQIndex - mean[5]) * sd[5],
            (Relation(Cm.PrevMiGrid[GridPos], bsize) - mean[6]) * sd[6],
        ];
        float linear = w[7];
        for (int i = 0; i < 7; i++) linear += w[i] * f[i];
        if (linear > 0.1f) return false;
        Span<float> score = stackalloc float[1];
        Predict(bsize == Block64x64 ? Vp9PartitionModels.Partition64 : bsize == Block32x32 ? Vp9PartitionModels.Partition32 : Vp9PartitionModels.Partition16, f, 8, score);
        return (linear < 0 && score[0] < 0.1f) || (score[0] < 0 && linear < 0.1f);
    }

    /// <summary>ml_predict_breakout: whether the undivided block is good enough.</summary>
    private bool PredictBreakout(int bsize, in RdCost cost)
    {
        int q = Cm.BaseQIndex, qCtx = q >= 200 ? 0 : q >= 150 ? 1 : 2, big = Math.Min(Cm.Width, Cm.Height) >= 720 ? 1 : 0, log2 = NumPelsLog2Lookup[bsize];
        var w = Vp9PartitionModels.BreakoutWeights.Slice((((bsize / 3 - 1) * 2 + big) * 3 + qCtx) * 5, 5);
        uint var = LumaVariance(Planes[0].Src, bsize) >> log2;
        float rate = (float)RdMult / 128.0f / 512.0f / (1 << log2) * cost.Rate, dist = Math.Min(cost.Dist, int.MaxValue) >> log2;
        float score = w[4];
        score += w[0] * rate;
        score += w[1] * dist;
        score += w[2] * var;
        score += w[3] * (Cm.AcQuant(q, 0) >> (Cm.BitDepth - 8));
        return score >= Sf.MlSearchBreakoutThresh[qCtx];
    }

    /// <summary>ml_prune_rect_partition.</summary>
    private void PruneRectangles(int bsize, PartitionTree tree, ref bool horz, ref bool vert, long refRd)
    {
        if (refRd is <= 0 or > 1000000000) return;
        int level = bsize / 3 - 1, thresh = Sf.MlPruneRectThresh[level], bs = 8 << level;
        if (thresh < 0) return;
        Span<float> f = stackalloc float[8], score = stackalloc float[4];
        f[0] = MathF.Log((Cm.DcQuant(Cm.BaseQIndex, 0) >> (Cm.BitDepth - 8)) + 1.0f);
        f[1] = tree.Partitioning == PartitionNone ? 1 : 0;
        f[2] = MathF.Log((float)refRd / bs / bs + 1.0f);
        float norm = 1.0f / (refRd + 1.0f);
        long none = tree.None.RdCost;
        f[3] = MathF.Min(none is > 0 and < 1000000000 ? none * norm : 2.0f, 2.0f);
        for (int i = 0; i < 4; i++)
        {
            long rd = tree.Split[i].None.RdCost;
            f[4 + i] = rd is > 0 and < 1000000000 ? rd * norm : 1.0f;
        }
        if (bsize == Block16x16) Predict(Vp9PartitionModels.RectPart16, f, 16, score);
        else if (bsize == Block32x32) Predict(Vp9PartitionModels.RectPart32, f, 16, score);
        else Predict(Vp9PartitionModels.RectPart64, f, 24, score);
        int max = -1000, use = 0;
        for (int i = 0; i < 4; i++) max = Math.Max(max, (int)(100 * score[i]));
        for (int i = 0; i < 4; i++)
            if ((int)(100 * score[i]) >= max - thresh) use |= i;
        horz &= (use & 1) != 0;
        vert &= (use & 2) != 0;
    }

    private readonly byte[] _motionPred = new byte[64 * 64 * 2];

    /// <summary>simple_motion_search and ml_predict_var_rd_partitioning: decides from the residual after a quick search.</summary>
    private void PredictPartitionFromMotion(PartitionTree tree, int bsize, int miRow, int miCol, ref bool none, ref bool split)
    {
        bool fast = Cpi.Oxcf.Speed > 0;
        int r = Cpi.Rc.IsSrcFrameAltRef ? AltrefFrame : LastFrame, bs = 4 * Num4x4BlocksWideLookup[bsize];
        Mv refMv = bsize == Block64x64 ? default : tree.Mv, full = new(refMv.Row >> 3, refMv.Col >> 3);
        var p = Planes[0];
        Span<int> costs = stackalloc int[5];
        SetupSource(Cpi.Source!, miRow, miCol);
        SetupPre(0, RefPicture(r), miRow, miCol);
        (Mi.RefFrame[0], Mi.RefFrame[1], Mi.SbType) = (r, NoRefFrame, bsize);
        var limits = Limits;
        SetMvSearchRange(ref Limits, refMv);
        FullPixelSearch(bsize, ref full, 1, SearchMethod.Nstep, SadPerBit16, CondCosts(costs), refMv, out var best, 0, false);
        Limits = limits;
        tree.Mv = Mi.Mv[0] = new Mv(best.Row * 8, best.Col * 8);
        p.Dst = new Buf2D(_motionPred, 0, 64);
        BuildInterPredictors(bsize, 0, 0);

        Span<float> f = stackalloc float[12], score = stackalloc float[1];
        f[0] = MathF.Log((Cm.DcQuant(Cm.BaseQIndex, 0) >> (Cm.BitDepth - 8)) + 1.0f);
        int above = AboveMi?.SbType ?? bsize, left = LeftMi?.SbType ?? bsize;
        (f[1], f[2], f[3]) = (AboveMi != null ? 1 : 0, BWidthLog2Lookup[above], BHeightLog2Lookup[above]);
        (f[4], f[5], f[6]) = (LeftMi != null ? 1 : 0, BWidthLog2Lookup[left], BHeightLog2Lookup[left]);
        VarianceFeatures(f[7..], bs, _motionPred, 0);
        float thresh;
        switch (bsize)
        {
            case Block64x64:
                Predict(Vp9PartitionModels.PartSplit64, f, 8, score);
                thresh = fast ? 2.8f : 3.0f;
                break;
            case Block32x32:
                Predict(Vp9PartitionModels.PartSplit32, f, 8, score);
                thresh = fast ? 3.5f : 3.0f;
                break;
            case Block16x16:
                Predict(Vp9PartitionModels.PartSplit16, f, 8, score);
                thresh = fast ? 3.8f : 4.0f;
                break;
            default:
                Predict(Vp9PartitionModels.PartSplit8, f, 8, score);
                thresh = !fast ? 2.0f : Cm.Width >= 720 && Cm.Height >= 720 ? 2.5f : 3.8f;
                break;
        }
        if (score[0] > thresh) none = false;
        if (score[0] < -thresh) split = false;
    }

    /// <summary>The variance of a residual, and the share of each quarter.</summary>
    private void VarianceFeatures(Span<float> f, int bs, byte[] pred, int off)
    {
        ref var s = ref Planes[0].Src;
        uint var = Dsp.Variance(s.Buf, s.Off, s.Stride, pred, off, 64, bs, bs, out _);
        float factor = var == 0 ? 1.0f : 1.0f / var;
        f[0] = MathF.Log(var + 1.0f);
        for (int i = 0; i < 4; i++)
        {
            int x = (i & 1) * bs / 2, y = (i >> 1) * bs / 2;
            uint sub = Dsp.Variance(s.Buf, s.Off + y * s.Stride + x, s.Stride, pred, off + y * 64 + x, 64, bs / 2, bs / 2, out _);
            f[1 + i] = var == 0 ? 1.0f : factor * sub;
        }
    }

    /// <summary>ml_predict_var_partitioning: the partition to use, or -1.</summary>
    private int PredictPartitionFromVariance(int bsize, int miRow, int miCol)
    {
        if (bsize is not (Block64x64 or Block32x32 or Block16x16)) return -1;
        int q = Cm.DcQuant(Cm.BaseQIndex, 0);
        float thresh = Cpi.Oxcf.Speed <= 5 ? 1.25f : 0.0f;
        Span<float> f = stackalloc float[6], score = stackalloc float[1];
        f[0] = MathF.Log(q * q / 256.0f + 1.0f);
        SetupSource(Cpi.Source!, miRow, miCol);
        VarianceFeatures(f[1..], 4 * Num4x4BlocksWideLookup[bsize], EstPred, 8 * (miRow & 7) * 64 + 8 * (miCol & 7));
        Predict(bsize == Block64x64 ? Vp9PartitionModels.VarPart64 : bsize == Block32x32 ? Vp9PartitionModels.VarPart32 : Vp9PartitionModels.VarPart16, f, 8, score);
        return score[0] > thresh ? PartitionSplit : score[0] < -thresh ? PartitionNone : -1;
    }
}
