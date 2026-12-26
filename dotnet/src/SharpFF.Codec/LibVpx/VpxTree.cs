// Port of libvpx vp9/encoder/vp9_treewriter.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
namespace SharpFF.Codec.LibVpx;

/// <summary>Coding of symbols with a tree of binary decisions, for both encoders.</summary>
internal static class VpxTree
{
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
}
