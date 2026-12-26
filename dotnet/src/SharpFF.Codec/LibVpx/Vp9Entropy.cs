// Port of libvpx vp9/common/vp9_{entropy,entropymode,entropymv}.c and vpx_dsp/prob.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
namespace SharpFF.Codec.LibVpx;

/// <summary>Offsets of the vector probabilities (nmv_context) and of their counts (nmv_context_counts) in flat arrays.</summary>
internal static class MvProb
{
    public const int Classes = 11, OffsetBits = 10;
    /// <summary>Probabilities: joints first, then two components.</summary>
    public const int Joints = 0, Comp = 3, CompSize = 33, Size = Comp + 2 * CompSize;
    public const int Sign = 0, Class = 1, Class0 = 11, Bits = 12, Class0Fp = 22, Fp = 28, Class0Hp = 31, Hp = 32;
    /// <summary>Counts.</summary>
    public const int CComp = 4, CCompSize = 51, CSize = CComp + 2 * CCompSize;
    public const int CSign = 0, CClass = 2, CClass0 = 13, CBits = 15, CClass0Fp = 35, CFp = 43, CClass0Hp = 47, CHp = 49;

    public static ReadOnlySpan<byte> Default =>
    [
        32, 64, 96,
        128, 224, 144, 192, 168, 192, 176, 192, 198, 198, 245, 216, 136, 140, 148, 160, 176, 192, 224, 234, 234, 240, 128, 128, 64, 96, 112, 64, 64, 96, 64, 160, 128,
        128, 216, 128, 176, 160, 176, 176, 192, 198, 198, 208, 208, 136, 140, 148, 160, 176, 192, 224, 234, 234, 240, 128, 128, 64, 96, 112, 64, 64, 96, 64, 160, 128,
    ];

    /// <summary>use_mv_hp: short vectors have eighth sample precision.</summary>
    public static bool UseHp(Mv r) => Math.Abs((int)r.Row) < 64 && Math.Abs((int)r.Col) < 64;

    /// <summary>vp9_get_mv_joint: 1 when only the column differs, 2 when only the row does, 3 for both.</summary>
    public static int Joint(int row, int col) => (row != 0 ? 2 : 0) + (col != 0 ? 1 : 0);

    /// <summary>vp9_get_mv_class.</summary>
    public static int Class_(int z, out int offset)
    {
        int c = z >= 2 * 4096 ? 10 : Vp9EncTables.LogInBase2[z >> 3];
        offset = z - (c != 0 ? 2 << (c + 2) : 0);
        return c;
    }

    /// <summary>vp9_inc_mv.</summary>
    public static void Count(Span<uint> counts, int row, int col)
    {
        counts[Joint(row, col)]++;
        if (row != 0) Component(counts.Slice(CComp, CCompSize), row);
        if (col != 0) Component(counts.Slice(CComp + CCompSize, CCompSize), col);
    }

    private static void Component(Span<uint> k, int v)
    {
        k[CSign + (v < 0 ? 1 : 0)]++;
        int c = Class_(Math.Abs(v) - 1, out int o), d = o >> 3, f = o >> 1 & 3, e = o & 1;
        k[CClass + c]++;
        if (c == 0)
        {
            k[CClass0 + d]++;
            k[CClass0Fp + d * 4 + f]++;
            k[CClass0Hp + e]++;
        }
        else
        {
            for (int i = 0; i < c; i++) k[CBits + 2 * i + (d >> i & 1)]++;
            k[CFp + f]++;
            k[CHp + e]++;
        }
    }
}

/// <summary>FRAME_CONTEXT: the probabilities a frame is coded with.</summary>
internal sealed class Vp9FrameContext
{
    public const int CoefTx = 2 * 2 * 6 * 6 * 3;

    public readonly byte[] YMode = new byte[4 * 9], UvMode = new byte[10 * 9], Partition = new byte[16 * 3];
    /// <summary>[tx size][plane type][inter][band][context][3].</summary>
    public readonly byte[] Coef = new byte[4 * CoefTx];
    public readonly byte[] SwitchableInterp = new byte[4 * 2], InterMode = new byte[7 * 3], IntraInter = new byte[4], CompInter = new byte[5],
        SingleRef = new byte[5 * 2], CompRef = new byte[5], Tx8 = new byte[2], Tx16 = new byte[2 * 2], Tx32 = new byte[2 * 3], Skip = new byte[3];
    public readonly byte[] Mv = new byte[MvProb.Size];

    public static int CoefIndex(int tx, int plane, int inter, int band, int ctx) => ((((tx * 2 + plane) * 2 + inter) * 6 + band) * 6 + ctx) * 3;

    public byte[] TxProbs(int maxTx) => maxTx == 1 ? Tx8 : maxTx == 2 ? Tx16 : Tx32;

    public void CopyFrom(Vp9FrameContext o)
    {
        o.YMode.CopyTo(YMode, 0);
        o.UvMode.CopyTo(UvMode, 0);
        o.Partition.CopyTo(Partition, 0);
        o.Coef.CopyTo(Coef, 0);
        o.SwitchableInterp.CopyTo(SwitchableInterp, 0);
        o.InterMode.CopyTo(InterMode, 0);
        o.IntraInter.CopyTo(IntraInter, 0);
        o.CompInter.CopyTo(CompInter, 0);
        o.SingleRef.CopyTo(SingleRef, 0);
        o.CompRef.CopyTo(CompRef, 0);
        o.Tx8.CopyTo(Tx8, 0);
        o.Tx16.CopyTo(Tx16, 0);
        o.Tx32.CopyTo(Tx32, 0);
        o.Skip.CopyTo(Skip, 0);
        o.Mv.CopyTo(Mv, 0);
    }

    /// <summary>vp9_default_coef_probs, init_mode_probs, vp9_init_mv_probs.</summary>
    public void SetDefaults()
    {
        Vp9EncTables.DefaultCoefProbs4x4.CopyTo(Coef);
        Vp9EncTables.DefaultCoefProbs8x8.CopyTo(Coef.AsSpan(CoefTx));
        Vp9EncTables.DefaultCoefProbs16x16.CopyTo(Coef.AsSpan(2 * CoefTx));
        Vp9EncTables.DefaultCoefProbs32x32.CopyTo(Coef.AsSpan(3 * CoefTx));
        Vp9EncTables.DefaultIfUvProbs.CopyTo(UvMode);
        Vp9EncTables.DefaultIfYProbs.CopyTo(YMode);
        Vp9EncTables.DefaultSwitchableInterpProb.CopyTo(SwitchableInterp);
        Vp9EncTables.DefaultPartitionProbs.CopyTo(Partition);
        Vp9EncTables.DefaultInterModeProbs.CopyTo(InterMode);
        Vp9EncTables.DefaultSingleRefP.CopyTo(SingleRef);
        ReadOnlySpan<byte> intraInter = [9, 102, 187, 225], compInter = [239, 183, 119, 96, 41], compRef = [50, 126, 123, 221, 226];
        ReadOnlySpan<byte> tx8 = [100, 66], tx16 = [20, 152, 15, 101], tx32 = [3, 136, 37, 5, 52, 13], skip = [192, 128, 64];
        intraInter.CopyTo(IntraInter);
        compInter.CopyTo(CompInter);
        compRef.CopyTo(CompRef);
        tx8.CopyTo(Tx8);
        tx16.CopyTo(Tx16);
        tx32.CopyTo(Tx32);
        skip.CopyTo(Skip);
        MvProb.Default.CopyTo(Mv);
    }
}

/// <summary>FRAME_COUNTS, plus the counters of the encoder's token pass.</summary>
internal sealed class Vp9FrameCounts
{
    public const int CoefTx = 2 * 2 * 6 * 6;

    public readonly uint[] YMode = new uint[4 * 10], UvMode = new uint[10 * 10], Partition = new uint[16 * 4];
    /// <summary>[tx size][plane type][inter][band][context][4], and the number of end-of-block decisions without the last dimension.</summary>
    public readonly uint[] Coef = new uint[4 * CoefTx * 4], EobBranch = new uint[4 * CoefTx];
    public readonly uint[] SwitchableInterp = new uint[4 * 3], InterMode = new uint[7 * 4], IntraInter = new uint[4 * 2], CompInter = new uint[5 * 2],
        SingleRef = new uint[5 * 2 * 2], CompRef = new uint[5 * 2], Tx8 = new uint[2 * 2], Tx16 = new uint[2 * 3], Tx32 = new uint[2 * 4], Skip = new uint[3 * 2];
    public readonly uint[] Mv = new uint[MvProb.CSize];
    /// <summary>Transform blocks of each size, whatever the largest size of their block.</summary>
    public readonly uint[] TxTotals = new uint[4];

    public uint[] TxCounts(int maxTx) => maxTx == 1 ? Tx8 : maxTx == 2 ? Tx16 : Tx32;

    public void Clear()
    {
        Array.Clear(YMode);
        Array.Clear(UvMode);
        Array.Clear(Partition);
        Array.Clear(Coef);
        Array.Clear(EobBranch);
        Array.Clear(SwitchableInterp);
        Array.Clear(InterMode);
        Array.Clear(IntraInter);
        Array.Clear(CompInter);
        Array.Clear(SingleRef);
        Array.Clear(CompRef);
        Array.Clear(Tx8);
        Array.Clear(Tx16);
        Array.Clear(Tx32);
        Array.Clear(Skip);
        Array.Clear(TxTotals);
        Array.Clear(Mv);
    }
}

internal static class Vp9Prob
{
    private static ReadOnlySpan<byte> UpdateFactor => [0, 6, 12, 19, 25, 32, 38, 44, 51, 57, 64, 70, 76, 83, 89, 96, 102, 108, 115, 121, 128];

    /// <summary>get_prob, clipped to 1..255.</summary>
    public static int Get(uint num, uint den) => Math.Clamp((int)(((ulong)num * 256 + (den >> 1)) / den), 1, 255);

    /// <summary>get_binary_prob.</summary>
    public static int Binary(uint n0, uint n1) => n0 + n1 == 0 ? 128 : Get(n0, n0 + n1);

    private static byte Weighted(int a, int b, int factor) => (byte)((a * (256 - factor) + b * factor + 128) >> 8);

    /// <summary>merge_probs.</summary>
    public static byte Merge(int pre, uint c0, uint c1, uint saturation, uint maxFactor)
    {
        uint count = Math.Min(c0 + c1, saturation);
        return Weighted(pre, Binary(c0, c1), (int)(maxFactor * count / saturation));
    }

    /// <summary>mode_mv_merge_probs.</summary>
    public static byte MergeMode(int pre, uint c0, uint c1)
    {
        uint den = c0 + c1;
        return den == 0 ? (byte)pre : Weighted(pre, Get(c0, den), UpdateFactor[(int)Math.Min(den, 20)]);
    }

    /// <summary>vpx_tree_merge_probs.</summary>
    public static uint MergeTree(ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> pre, ReadOnlySpan<uint> counts, Span<byte> probs, int i = 0)
    {
        int l = tree[i], r = tree[i + 1];
        uint left = l <= 0 ? counts[-l] : MergeTree(tree, pre, counts, probs, l);
        uint right = r <= 0 ? counts[-r] : MergeTree(tree, pre, counts, probs, r);
        probs[i >> 1] = MergeMode(pre[i >> 1], left, right);
        return left + right;
    }

    private static void MergeTrees(ReadOnlySpan<sbyte> tree, int symbols, byte[] pre, uint[] counts, byte[] probs)
    {
        for (int i = 0, n = counts.Length / symbols; i < n; i++)
            MergeTree(tree, pre.AsSpan(i * (symbols - 1), symbols - 1), counts.AsSpan(i * symbols, symbols), probs.AsSpan(i * (symbols - 1), symbols - 1));
    }

    private static void MergeBinary(byte[] pre, uint[] counts, byte[] probs)
    {
        for (int i = 0; i < probs.Length; i++) probs[i] = MergeMode(pre[i], counts[2 * i], counts[2 * i + 1]);
    }

    /// <summary>vp9_adapt_coef_probs.</summary>
    public static void AdaptCoefs(Vp9Common cm)
    {
        uint factor = !cm.IntraOnlyFrame && cm.LastFrameType == Vp9Const.KeyFrame ? 128u : 112u;
        var pre = cm.FrameContexts[cm.FrameContextIdx].Coef;
        var probs = cm.Fc.Coef;
        var (counts, eob) = (cm.Counts.Coef, cm.Counts.EobBranch);
        for (int i = 0, p = 0, c = 0; i < eob.Length; i++, p += 3, c += 4)
        {
            // the first band has only three contexts
            if (i % 36 is >= 3 and < 6) continue;
            uint n0 = counts[c], n1 = counts[c + 1], n2 = counts[c + 2], more = counts[c + 3];
            probs[p] = Merge(pre[p], more, eob[i] - more, 24, factor);
            probs[p + 1] = Merge(pre[p + 1], n0, n1 + n2, 24, factor);
            probs[p + 2] = Merge(pre[p + 2], n1, n2, 24, factor);
        }
    }

    /// <summary>vp9_adapt_mode_probs.</summary>
    public static void AdaptModes(Vp9Common cm)
    {
        var (fc, pre, k) = (cm.Fc, cm.FrameContexts[cm.FrameContextIdx], cm.Counts);
        MergeBinary(pre.IntraInter, k.IntraInter, fc.IntraInter);
        MergeBinary(pre.CompInter, k.CompInter, fc.CompInter);
        MergeBinary(pre.CompRef, k.CompRef, fc.CompRef);
        MergeBinary(pre.SingleRef, k.SingleRef, fc.SingleRef);
        MergeTrees(Vp9EncTables.InterModeTree, 4, pre.InterMode, k.InterMode, fc.InterMode);
        MergeTrees(Vp9EncTables.IntraModeTree, 10, pre.YMode, k.YMode, fc.YMode);
        MergeTrees(Vp9EncTables.IntraModeTree, 10, pre.UvMode, k.UvMode, fc.UvMode);
        MergeTrees(Vp9EncTables.PartitionTree, 4, pre.Partition, k.Partition, fc.Partition);
        if (cm.InterpFilter == Vp9Const.Switchable) MergeTrees(Vp9EncTables.SwitchableInterpTree, 3, pre.SwitchableInterp, k.SwitchableInterp, fc.SwitchableInterp);
        if (cm.TxMode == Vp9Const.TxModeSelect)
        {
            for (int i = 0; i < 2; i++)
            {
                uint a = k.Tx8[2 * i], b = k.Tx8[2 * i + 1];
                fc.Tx8[i] = MergeMode(pre.Tx8[i], a, b);
                (a, b, uint c) = (k.Tx16[3 * i], k.Tx16[3 * i + 1], k.Tx16[3 * i + 2]);
                fc.Tx16[2 * i] = MergeMode(pre.Tx16[2 * i], a, b + c);
                fc.Tx16[2 * i + 1] = MergeMode(pre.Tx16[2 * i + 1], b, c);
                (a, b, c, uint d) = (k.Tx32[4 * i], k.Tx32[4 * i + 1], k.Tx32[4 * i + 2], k.Tx32[4 * i + 3]);
                fc.Tx32[3 * i] = MergeMode(pre.Tx32[3 * i], a, b + c + d);
                fc.Tx32[3 * i + 1] = MergeMode(pre.Tx32[3 * i + 1], b, c + d);
                fc.Tx32[3 * i + 2] = MergeMode(pre.Tx32[3 * i + 2], c, d);
            }
        }
        MergeBinary(pre.Skip, k.Skip, fc.Skip);
    }

    /// <summary>vp9_adapt_mv_probs.</summary>
    public static void AdaptMvs(Vp9Common cm, bool allowHp)
    {
        var (fc, pre, counts) = (cm.Fc.Mv, cm.FrameContexts[cm.FrameContextIdx].Mv, cm.Counts.Mv);
        MergeTree(Vp9EncTables.MvJointTree, pre, counts, fc);
        for (int i = 0; i < 2; i++)
        {
            var p = pre.AsSpan(MvProb.Comp + i * MvProb.CompSize, MvProb.CompSize);
            var o = fc.AsSpan(MvProb.Comp + i * MvProb.CompSize, MvProb.CompSize);
            var c = counts.AsSpan(MvProb.CComp + i * MvProb.CCompSize, MvProb.CCompSize);
            o[MvProb.Sign] = MergeMode(p[MvProb.Sign], c[MvProb.CSign], c[MvProb.CSign + 1]);
            MergeTree(Vp9EncTables.MvClassTree, p[MvProb.Class..], c[MvProb.CClass..], o[MvProb.Class..]);
            o[MvProb.Class0] = MergeMode(p[MvProb.Class0], c[MvProb.CClass0], c[MvProb.CClass0 + 1]);
            for (int j = 0; j < MvProb.OffsetBits; j++)
                o[MvProb.Bits + j] = MergeMode(p[MvProb.Bits + j], c[MvProb.CBits + 2 * j], c[MvProb.CBits + 2 * j + 1]);
            for (int j = 0; j < 2; j++) MergeTree(Vp9EncTables.MvFpTree, p[(MvProb.Class0Fp + 3 * j)..], c[(MvProb.CClass0Fp + 4 * j)..], o[(MvProb.Class0Fp + 3 * j)..]);
            MergeTree(Vp9EncTables.MvFpTree, p[MvProb.Fp..], c[MvProb.CFp..], o[MvProb.Fp..]);
            if (!allowHp) continue;
            o[MvProb.Class0Hp] = MergeMode(p[MvProb.Class0Hp], c[MvProb.CClass0Hp], c[MvProb.CClass0Hp + 1]);
            o[MvProb.Hp] = MergeMode(p[MvProb.Hp], c[MvProb.CHp], c[MvProb.CHp + 1]);
        }
    }
}
