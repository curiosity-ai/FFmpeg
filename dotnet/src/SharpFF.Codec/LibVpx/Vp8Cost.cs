// Port of libvpx vp8/encoder/{treewriter,encodemv,modecosts}.{c,h} and vp8/common/treecoder.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using static SharpFF.Codec.LibVpx.Vp8EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>Costs of symbols in units of 1/256 bit, and the coding of trees and motion vectors.</summary>
internal static class Vp8Cost
{
    /// <summary>MVPcount and the first index of each kind: is_short, sign, 7 of the tree for short vectors, 10 of the bits of long ones.</summary>
    public const int MvProbs = 19, MvSign = 1, MvShort = 2, MvBits = 9, MvLongWidth = 10;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Zero(int prob) => ProbCost[prob];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int One(int prob) => ProbCost[255 - prob];
    public static int Bit(int prob, int bit) => ProbCost[bit != 0 ? 255 - prob : prob];

    /// <summary>vp8_cost_branch.</summary>
    public static uint Branch(uint c0, uint c1, int p) => (uint)(((ulong)c0 * ProbCost[p] + (ulong)c1 * ProbCost[255 - p]) >> 8);

    /// <summary>vp8_cost_tokens and vp8_cost_tokens2.</summary>
    public static void Tokens(Span<int> costs, ReadOnlySpan<byte> probs, ReadOnlySpan<sbyte> tree, int i = 0, int c = 0)
    {
        int p = probs[i >> 1];
        for (int b = 0; b < 2; b++)
        {
            int cost = c + Bit(p, b), next = tree[i + b];
            if (next <= 0) costs[-next] = cost;
            else Tokens(costs, probs, tree, next, cost);
        }
    }

    /// <summary>vp8_write_token for a symbol whose value and length are at 2 * <paramref name="symbol"/>.</summary>
    public static void Write(ref BoolWriter w, ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> codes, ReadOnlySpan<byte> probs, int symbol) =>
        Vp9Cost.WriteTree(ref w, tree, probs, codes[2 * symbol], codes[2 * symbol + 1]);

    /// <summary>vp8_tree_probs_from_distribution.</summary>
    public static void TreeProbs(ReadOnlySpan<sbyte> tree, Span<byte> probs, Span<uint> branch, ReadOnlySpan<uint> events)
    {
        Vp9Cost.BranchCounts(tree, branch, events);
        for (int i = 0; i < tree.Length >> 1; i++)
        {
            uint c = branch[2 * i], total = c + branch[2 * i + 1];
            if (total == 0) probs[i] = 128;
            else
            {
                uint p = (uint)((ulong)c * 256 + (total >> 1)) / total;
                probs[i] = (byte)Math.Clamp(p, 1, 255);
            }
        }
    }

    // --- motion vectors ---

    private static void WriteComponent(ref BoolWriter w, int v, ReadOnlySpan<byte> p)
    {
        int x = Math.Abs(v);
        if (x < 8)
        {
            w.Write(0, p[0]);
            Vp9Cost.WriteTree(ref w, SmallMvTree, p[MvShort..], x, 3);
            if (x == 0) return;
        }
        else
        {
            w.Write(1, p[0]);
            for (int i = 0; i < 3; i++) w.Write(x >> i & 1, p[MvBits + i]);
            for (int i = MvLongWidth - 1; i > 3; i--) w.Write(x >> i & 1, p[MvBits + i]);
            if ((x & 0xFFF0) != 0) w.Write(x >> 3 & 1, p[MvBits + 3]);
        }
        w.Write(v < 0, p[MvSign]);
    }

    /// <summary>vp8_encode_motion_vector.</summary>
    public static void WriteMv(ref BoolWriter w, Mv mv, Mv reference, ReadOnlySpan<byte> probs)
    {
        WriteComponent(ref w, (short)(mv.Row - reference.Row) >> 1, probs);
        WriteComponent(ref w, (short)(mv.Col - reference.Col) >> 1, probs[MvProbs..]);
    }

    private static int ComponentCost(int x, ReadOnlySpan<byte> p)
    {
        int cost;
        if (x < 8)
        {
            cost = Zero(p[0]);
            for (int i = 0, n = 2; n >= 0; n--)
            {
                int b = x >> n & 1;
                cost += Bit(p[MvShort + (i >> 1)], b);
                i = SmallMvTree[i + b];
            }
            return cost;
        }
        cost = One(p[0]);
        for (int i = 0; i < 3; i++) cost += Bit(p[MvBits + i], x >> i & 1);
        for (int i = MvLongWidth - 1; i > 3; i--) cost += Bit(p[MvBits + i], x >> i & 1);
        if ((x & 0xFFF0) != 0) cost += Bit(p[MvBits + 3], x >> 3 & 1);
        return cost;
    }

    /// <summary>vp8_build_component_cost_table for one component; <paramref name="costs"/> has the vector 0 at <paramref name="origin"/>.</summary>
    public static void BuildMvCosts(int[] costs, int origin, ReadOnlySpan<byte> p)
    {
        costs[origin] = ComponentCost(0, p);
        int plus = Zero(p[MvSign]), minus = One(p[MvSign]);
        for (int i = 1; i <= Vp8Const.MvMax; i++)
        {
            int c = ComponentCost(i, p);
            costs[origin + i] = c + plus;
            costs[origin - i] = c + minus;
        }
    }

    // --- update of the vector probabilities ---

    private static byte CalcProb(uint c0, uint c1, byte old)
    {
        uint total = c0 + c1;
        if (total == 0) return old;
        uint x = c0 * 255 / total & ~1u;
        return x != 0 ? (byte)x : (byte)1;
    }

    private static bool Update(ref BoolWriter w, uint c0, uint c1, ref byte current, byte next, int update)
    {
        int gain = (int)Branch(c0, c1, current) - (int)Branch(c0, c1, next);
        bool yes = gain > 6 + (int)((uint)(One(update) - Zero(update) + 128) >> 8);
        w.Write(yes, update);
        if (!yes) return false;
        current = next;
        w.WriteLiteral(next >> 1, 7);
        return true;
    }

    /// <summary>write_component_probs; <paramref name="events"/> counts vectors, 0 being in the middle. Returns whether any probability changed.</summary>
    public static bool WriteMvProbs(ref BoolWriter w, Span<byte> current, ReadOnlySpan<byte> defaults, ReadOnlySpan<byte> update, ReadOnlySpan<uint> events)
    {
        // pairs of counts in the order of the probabilities
        Span<uint> counts = stackalloc uint[2 * MvProbs];
        Span<uint> small = stackalloc uint[8], tree = stackalloc uint[14];
        counts.Clear();
        small.Clear();
        counts[0] = small[0] = events[Vp8Const.MvMax];
        for (int j = 1; j <= Vp8Const.MvMax; j++)
        {
            uint c1 = events[Vp8Const.MvMax + j], c2 = events[Vp8Const.MvMax - j], c = c1 + c2;
            if (c == 0) continue;
            counts[2 * MvSign] += c1;
            counts[2 * MvSign + 1] += c2;
            if (j < 8)
            {
                counts[0] += c;
                small[j] += c;
            }
            else
            {
                counts[1] += c;
                for (int k = 0; k < MvLongWidth; k++) counts[2 * (MvBits + k) + (j >> k & 1)] += c;
            }
        }
        Vp9Cost.BranchCounts(SmallMvTree, tree, small);
        tree.CopyTo(counts[(2 * MvShort)..]);
        Span<byte> next = stackalloc byte[MvProbs];
        for (int i = 0; i < MvProbs; i++) next[i] = CalcProb(counts[2 * i], counts[2 * i + 1], defaults[i]);
        bool updated = false;
        for (int i = 0; i < MvProbs; i++) updated |= Update(ref w, counts[2 * i], counts[2 * i + 1], ref current[i], next[i], update[i]);
        return updated;
    }
}

/// <summary>
/// rd_costs of VP8_COMP: costs of vectors, modes and tokens, one after the other in one array. C does not check the size of vector differences, of which the
/// split modes can have large ones, and then reads what follows a table; here it finds the same.
/// </summary>
internal sealed class Vp8ModeCosts
{
    /// <summary>Costs of the vector components (2048 each) and those for the search in whole samples (512 each), with the position of the difference 0.</summary>
    public const int MvRow = 1024, MvCol = 2048 + 1024, SadRow = 4096 + 256, SadCol = 4096 + 512 + 256, MvSize = 4096;
    /// <summary>Then modes of macroblocks and of chroma, for key pictures and others; modes of 4x4 blocks; tokens by kind of block, band and context.</summary>
    public const int MbMode = 4096 + 1024, UvMode = MbMode + 2 * 10, BModes = UvMode + 2 * 10, InterBModes = BModes + 1000, Tokens = InterBModes + 14, Size = Tokens + Vp8Const.CoefContexts * Vp8Const.EntropyTokens;

    public readonly int[] All = new int[Size];

    public Vp8ModeCosts()
    {
        // cal_mvsadcosts
        All[SadRow] = All[SadCol] = 300;
        for (int i = 1; i <= 255; i++)
        {
            double z = 256 * (2 * (Math.Log(8 * i) / 0.693147180559945309417f + .6));
            All[SadRow + i] = All[SadRow - i] = All[SadCol + i] = All[SadCol - i] = (int)z;
        }
    }

    /// <summary>vp8_init_mode_costs.</summary>
    public void Init(Vp8FrameContext fc)
    {
        for (int i = 0; i < 100; i++) Vp8Cost.Tokens(All.AsSpan(BModes + 10 * i, 10), KfBModeProb.Slice(9 * i, 9), BModeTree);
        Vp8Cost.Tokens(All.AsSpan(InterBModes, 10), fc.BMode, BModeTree);
        // the leaves of this tree are the modes from Left4x4 on
        Vp8Cost.Tokens(All.AsSpan(InterBModes + Vp8Const.Left4x4, 4), fc.SubMvRef, SubMvRefTree);
        Vp8Cost.Tokens(All.AsSpan(MbMode + 10, 10), fc.YMode, YModeTree);
        Vp8Cost.Tokens(All.AsSpan(MbMode, 10), KfYModeProb, KfYModeTree);
        Vp8Cost.Tokens(All.AsSpan(UvMode + 10, 10), fc.UvMode, UvModeTree);
        Vp8Cost.Tokens(All.AsSpan(UvMode, 10), KfUvModeProb, UvModeTree);
    }

    /// <summary>fill_token_costs.</summary>
    public void InitTokens(ReadOnlySpan<byte> probs)
    {
        for (int i = 0; i < Vp8Const.CoefContexts; i++)
        {
            int kind = i / 24, band = i / 3 % 8, context = i % 3;
            // after a zero there is no end of block
            bool noEob = context == 0 && band > (kind == 0 ? 1 : 0);
            Vp8Cost.Tokens(All.AsSpan(Tokens + 12 * i, 12), probs.Slice(11 * i, 11), CoefTree, noEob ? 2 : 0);
        }
    }

    /// <summary>vp8_build_component_cost_table.</summary>
    public void BuildMv(int component, ReadOnlySpan<byte> probs) => Vp8Cost.BuildMvCosts(All, component == 0 ? MvRow : MvCol, probs);
}
