// Port of libvpx vp9/encoder/vp9_{cost,treewriter,subexp}.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>Costs of symbols in units of 1/512 bit, and the coding of trees and probability updates.</summary>
internal static class Vp9Cost
{
    public const int Shift = 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Zero(int prob) => ProbCost[prob];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int One(int prob) => ProbCost[256 - prob];
    public static int Bit(int prob, int bit) => ProbCost[bit != 0 ? 256 - prob : prob];

    /// <summary>cost_branch256.</summary>
    public static long Branch(uint c0, uint c1, int p) => (long)((ulong)c0 * ProbCost[p] + (ulong)c1 * ProbCost[256 - p]);

    /// <summary>vp9_cost_tokens.</summary>
    public static void Tokens(Span<int> costs, ReadOnlySpan<byte> probs, ReadOnlySpan<sbyte> tree, int i = 0, int c = 0)
    {
        int p = probs[i >> 1];
        for (int b = 0; b < 2; b++)
        {
            int cc = c + Bit(p, b), ii = tree[i + b];
            if (ii <= 0) costs[-ii] = cc;
            else Tokens(costs, probs, tree, ii, cc);
        }
    }

    /// <summary>vp9_cost_tokens_skip: the first decision of the tree is known.</summary>
    public static void TokensSkip(Span<int> costs, ReadOnlySpan<byte> probs, ReadOnlySpan<sbyte> tree)
    {
        costs[-tree[0]] = Zero(probs[0]);
        Tokens(costs, probs, tree, 2);
    }

    /// <summary>vp9_write_tree.</summary>
    public static void WriteTree(ref BoolWriter w, ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> probs, int bits, int len)
    {
        int i = 0;
        do
        {
            int bit = bits >> --len & 1;
            w.Write(bit, probs[i >> 1]);
            i = tree[i + bit];
        }
        while (len > 0);
    }

    /// <summary>vp9_tree_probs_from_distribution: how often each node went either way.</summary>
    public static uint BranchCounts(ReadOnlySpan<sbyte> tree, Span<uint> branch, ReadOnlySpan<uint> events, int i = 0)
    {
        uint left = tree[i] <= 0 ? events[-tree[i]] : BranchCounts(tree, branch, events, tree[i]);
        uint right = tree[i + 1] <= 0 ? events[-tree[i + 1]] : BranchCounts(tree, branch, events, tree[i + 1]);
        branch[i] = left;
        branch[i + 1] = right;
        return left + right;
    }

    // --- updates of probabilities in the compressed header ---

    private const int DiffUpdateProb = 252;
    private const int MinDelpBits = 5;

    private static int Recenter(int v, int m) => v > m << 1 ? v : v >= m ? (v - m) << 1 : ((m - v) << 1) - 1;

    /// <summary>remap_prob: the code of a new probability, small for one of 20 coarse steps and otherwise in order of distance.</summary>
    private static int Remap(int v, int m)
    {
        v--;
        m--;
        int i = (m << 1) <= 255 ? Recenter(v, m) - 1 : Recenter(254 - v, 254 - m) - 1;
        // every 13th entry of map_table, from the 7th on, is one of the codes below 20
        return i == 253 ? 19 : (i + 7) % 13 == 0 ? (i + 7) / 13 - 1 : i + 20 - (i + 7) / 13;
    }

    private static int DiffUpdateCost(int newP, int oldP) => UpdateBits[Remap(newP, oldP)] << Shift;

    /// <summary>vp9_write_prob_diff_update.</summary>
    public static void WriteDiffUpdate(ref BoolWriter w, int newP, int oldP)
    {
        int d = Remap(newP, oldP);
        w.WriteBit(d >= 16 ? 1 : 0);
        if (d < 16)
        {
            w.WriteLiteral(d, 4);
            return;
        }
        w.WriteBit(d >= 32 ? 1 : 0);
        if (d < 32)
        {
            w.WriteLiteral(d - 16, 4);
            return;
        }
        w.WriteBit(d >= 64 ? 1 : 0);
        if (d < 64)
        {
            w.WriteLiteral(d - 32, 5);
            return;
        }
        d -= 64;
        if (d < 65) w.WriteLiteral(d, 7);
        else
        {
            w.WriteLiteral(65 + ((d - 65) >> 1), 7);
            w.WriteLiteral(d - 65 & 1, 1);
        }
    }

    /// <summary>vp9_prob_diff_update_savings_search.</summary>
    public static long SearchUpdate(uint c0, uint c1, int oldP, ref int best)
    {
        long oldBits = Branch(c0, c1, oldP), bestSavings = 0;
        int updateCost = One(DiffUpdateProb) - Zero(DiffUpdateProb), bestNew = oldP, step = best > oldP ? -1 : 1;
        if (oldBits > updateCost + (MinDelpBits << Shift))
            for (int p = best; p != oldP; p += step)
            {
                long savings = oldBits - Branch(c0, c1, p) - (DiffUpdateCost(p, oldP) + updateCost);
                if (savings > bestSavings) (bestSavings, bestNew) = (savings, p);
            }
        best = bestNew;
        return bestSavings;
    }

    /// <summary>The bits of all nodes of the coefficient tree that depend on the pivot probability.</summary>
    private static long ModelBits(ReadOnlySpan<uint> ct, int p)
    {
        long bits = Branch(ct[4], ct[5], p);
        var tail = Pareto8Full.Slice((p - 1) * 8, 8);
        for (int i = 0; i < 8; i++) bits += Branch(ct[6 + 2 * i], ct[7 + 2 * i], tail[i]);
        return bits;
    }

    /// <summary>vp9_prob_diff_update_savings_search_model.</summary>
    public static long SearchModelUpdate(ReadOnlySpan<uint> ct, int oldP, ref int best, int stepSize)
    {
        long oldBits = ModelBits(ct, oldP), bestSavings = 0;
        int updateCost = One(DiffUpdateProb) - Zero(DiffUpdateProb), bestNew = oldP, sign = best > oldP ? -1 : 1;
        if (oldBits > updateCost + (MinDelpBits << Shift))
            for (int p = best; (p - oldP) * sign < 0; p += stepSize * sign)
            {
                if (p < 1 || p > 255) continue;
                long savings = oldBits - ModelBits(ct, p) - (DiffUpdateCost(p, oldP) + updateCost);
                if (savings > bestSavings) (bestSavings, bestNew) = (savings, p);
            }
        best = bestNew;
        return bestSavings;
    }

    /// <summary>vp9_cond_prob_diff_update.</summary>
    public static void UpdateProb(ref BoolWriter w, ref byte prob, uint c0, uint c1)
    {
        int p = Vp9Prob.Binary(c0, c1);
        bool update = SearchUpdate(c0, c1, prob, ref p) > 0;
        w.Write(update, DiffUpdateProb);
        if (!update) return;
        WriteDiffUpdate(ref w, p, prob);
        prob = (byte)p;
    }

    /// <summary>prob_diff_update.</summary>
    public static void UpdateTree(ref BoolWriter w, ReadOnlySpan<sbyte> tree, Span<byte> probs, ReadOnlySpan<uint> counts)
    {
        Span<uint> branch = stackalloc uint[2 * counts.Length];
        BranchCounts(tree, branch, counts);
        for (int i = 0; i < probs.Length; i++) UpdateProb(ref w, ref probs[i], branch[2 * i], branch[2 * i + 1]);
    }

    /// <summary>All contexts of a symbol of <paramref name="symbols"/> values.</summary>
    public static void UpdateTrees(ref BoolWriter w, ReadOnlySpan<sbyte> tree, int symbols, byte[] probs, uint[] counts)
    {
        for (int i = 0, n = counts.Length / symbols; i < n; i++)
            UpdateTree(ref w, tree, probs.AsSpan(i * (symbols - 1), symbols - 1), counts.AsSpan(i * symbols, symbols));
    }

    public static void UpdateBinary(ref BoolWriter w, byte[] probs, uint[] counts)
    {
        for (int i = 0; i < probs.Length; i++) UpdateProb(ref w, ref probs[i], counts[2 * i], counts[2 * i + 1]);
    }
}
