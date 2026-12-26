// Port of openh264 codec/encoder/core/src/{mv_pred,md}.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems).
// See licences/openh264.txt.
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.OpenH264;

/// <summary>Fills an <see cref="MbCache"/> from the neighbours and predicts motion vectors and costs from it.</summary>
internal static class Prediction
{
    // Positions around the macroblock in the 6 wide cache.
    private const int TopLeft = 0, Top = 1, TopRight = 5, Left = 6;

    /// <summary>Coefficient counts and Intra4x4 modes of the left and upper macroblock.</summary>
    public static void LoadIntra(MbCache cache, Mb mb, Mb[] mbs, int mbWidth)
    {
        var counts = cache.Counts.AsSpan(0, 48);
        var modes = cache.Modes.AsSpan(0, 48);
        int available = 0;
        if ((mb.Neighbours & Neighbour.Left) != 0)
        {
            var left = mbs[mb.Index - 1];
            ReadOnlySpan<sbyte> c = left.Counts;
            counts[8] = c[3];
            counts[16] = c[7];
            counts[24] = c[11];
            counts[32] = c[15];
            counts[13] = c[17];
            counts[21] = c[21];
            counts[37] = c[19];
            counts[45] = c[23];
            available |= 1;
            if (left.Type == MbType.Intra4x4)
            {
                modes[8] = left.Modes[4];
                modes[16] = left.Modes[5];
                modes[24] = left.Modes[6];
                modes[32] = left.Modes[3];
            }
            else
            {
                modes[8] = modes[16] = modes[24] = modes[32] = Intra.Dc;
            }
        }
        else
        {
            counts[8] = counts[16] = counts[24] = counts[32] = counts[13] = counts[21] = counts[37] = counts[45] = -1;
            modes[8] = modes[16] = modes[24] = modes[32] = -1;
        }
        if ((mb.Neighbours & Neighbour.Top) != 0)
        {
            var top = mbs[mb.Index - mbWidth];
            ReadOnlySpan<sbyte> c = top.Counts;
            c.Slice(12, 4).CopyTo(counts[1..]);
            c.Slice(20, 2).CopyTo(counts[6..]);
            c.Slice(22, 2).CopyTo(counts[30..]);
            available |= 2;
            if (top.Type == MbType.Intra4x4) ((ReadOnlySpan<sbyte>)top.Modes)[..4].CopyTo(modes[1..]);
            else modes.Slice(1, 4).Fill(Intra.Dc);
        }
        else
        {
            counts.Slice(1, 4).Fill(-1);
            counts.Slice(6, 2).Fill(-1);
            counts.Slice(30, 2).Fill(-1);
            modes.Slice(1, 4).Fill(-1);
        }
        if ((mb.Neighbours & Neighbour.TopLeft) != 0) available |= 4;
        if ((mb.Neighbours & Neighbour.TopRight) != 0) available |= 8;
        cache.NeighbourIntra = available;
    }

    /// <summary>The counts of the coded macroblock itself, which the entropy coder looks at together with the neighbours.</summary>
    public static void StoreCounts(MbCache cache, Mb mb)
    {
        ReadOnlySpan<sbyte> from = mb.Counts;
        var to = cache.Counts.AsSpan(0, 48);
        from.Slice(0, 4).CopyTo(to[9..]);
        from.Slice(4, 4).CopyTo(to[17..]);
        from.Slice(8, 4).CopyTo(to[25..]);
        from.Slice(12, 4).CopyTo(to[33..]);
        from.Slice(16, 2).CopyTo(to[14..]);
        from.Slice(20, 2).CopyTo(to[22..]);
        from.Slice(18, 2).CopyTo(to[38..]);
        from.Slice(22, 2).CopyTo(to[46..]);
    }

    /// <summary>Motion vectors and costs of the neighbours.</summary>
    /// <param name="skipSad">Cost of the skipped macroblocks of this picture.</param>
    /// <param name="background">Background flags of this picture.</param>
    public static void LoadInter(MbCache cache, Mb mb, Mb[] mbs, int mbWidth, int[] skipSad, byte[] background)
    {
        var mvs = cache.Mvs.AsSpan(0, 30);
        var refs = cache.Refs.AsSpan(0, 30);

        int i = mb.Index - 1;
        sbyte state = Load(cache, 3, (mb.Neighbours & Neighbour.Left) != 0, mbs, i, skipSad, background);
        refs[6] = refs[12] = refs[18] = refs[24] = state;
        if (state == 0)
        {
            ReadOnlySpan<Mv> m = mbs[i].Mvs;
            mvs[6] = m[3];
            mvs[12] = m[7];
            mvs[18] = m[11];
            mvs[24] = m[15];
        }
        else
        {
            mvs[6] = mvs[12] = mvs[18] = mvs[24] = default;
        }

        i = mb.Index - mbWidth;
        state = Load(cache, 1, (mb.Neighbours & Neighbour.Top) != 0, mbs, i, skipSad, background);
        refs[1] = refs[2] = refs[3] = refs[4] = state;
        if (state == 0) ((ReadOnlySpan<Mv>)mbs[i].Mvs).Slice(12, 4).CopyTo(mvs[1..]);
        else mvs.Slice(1, 4).Clear();

        i = mb.Index - mbWidth - 1;
        refs[TopLeft] = state = Load(cache, 0, (mb.Neighbours & Neighbour.TopLeft) != 0, mbs, i, skipSad, background);
        mvs[TopLeft] = state == 0 ? mbs[i].Mvs[15] : default;

        i = mb.Index - mbWidth + 1;
        refs[TopRight] = state = Load(cache, 2, (mb.Neighbours & Neighbour.TopRight) != 0, mbs, i, skipSad, background);
        mvs[TopRight] = state == 0 ? mbs[i].Mvs[12] : default;

        mvs[9] = mvs[11] = mvs[17] = mvs[21] = mvs[23] = default;
        refs[9] = refs[11] = refs[17] = refs[21] = refs[23] = MbCache.NotAvailable;
    }

    /// <summary>Costs of one neighbour. Returns its reference index.</summary>
    private static sbyte Load(MbCache cache, int at, bool available, Mb[] mbs, int index, int[] skipSad, byte[] background)
    {
        cache.IsSkip[at] = false;
        cache.SkipSad[at] = 0;
        cache.Sad[at] = 0;
        if (!available) return MbCache.NotAvailable;
        var mb = mbs[index];
        if ((mb.Type & MbType.InterMask) == 0) return MbCache.NotInList;
        cache.Sad[at] = mb.Sad;
        if (mb.Type == MbType.Skip && background[index] == 0)
        {
            cache.IsSkip[at] = true;
            cache.SkipSad[at] = skipSad[index];
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    /// <summary>Median prediction for a partition.</summary>
    /// <param name="block">First 4x4 block in coding order.</param>
    /// <param name="width">Width in 4x4 blocks.</param>
    public static Mv Median(MbCache cache, int block, int width)
    {
        var refs = cache.Refs.AsSpan(0, 30);
        var mvs = cache.Mvs.AsSpan(0, 30);
        int at = Tables.Cache30[block];
        int left = at - 1, top = at - 6, corner = top + width;
        if (refs[corner] == MbCache.NotAvailable) corner = top - 1;
        int a = refs[left], b = refs[top], c = refs[corner];
        if (b == MbCache.NotAvailable && c == MbCache.NotAvailable && a != MbCache.NotAvailable) return mvs[left];
        switch ((a == 0 ? 1 : 0) | (b == 0 ? 2 : 0) | (c == 0 ? 4 : 0))
        {
            case 1: return mvs[left];
            case 2: return mvs[top];
            case 4: return mvs[corner];
        }
        var x = mvs[left];
        var y = mvs[top];
        var z = mvs[corner];
        return new Mv(Median(x.X, y.X, z.X), Median(x.Y, y.Y, z.Y));
    }

    public static Mv Of16x8(MbCache cache, int part)
    {
        int at = part == 0 ? Top : 18;
        return cache.Refs[at] == 0 ? cache.Mvs[at] : Median(cache, part * 8, 4);
    }

    public static Mv Of8x16(MbCache cache, int part)
    {
        int at = part == 0 ? Left : cache.Refs[TopRight] == MbCache.NotAvailable ? 2 : TopRight;
        return cache.Refs[at] == 0 ? cache.Mvs[at] : Median(cache, part * 4, 2);
    }

    public static Mv OfSkip(MbCache cache)
    {
        int left = cache.Refs[Left], top = cache.Refs[Top];
        if (left == MbCache.NotAvailable || top == MbCache.NotAvailable || (left == 0 && cache.Mvs[Left].Bits == 0) || (top == 0 && cache.Mvs[Top].Bits == 0))
        {
            return default;
        }
        return Median(cache, 0, 4);
    }

    /// <summary>Remembers the vector of an 8x8 block for the prediction of the next ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store8x8(MbCache cache, int part, Mv mv)
    {
        int at = Tables.Cache30[part * 4];
        var refs = cache.Refs.AsSpan(at, 8);
        var mvs = cache.Mvs.AsSpan(at, 8);
        refs[0] = refs[1] = refs[6] = refs[7] = 0;
        mvs[0] = mvs[1] = mvs[6] = mvs[7] = mv;
    }

    /// <summary>What the search can expect as cost, from the neighbours like a motion vector, less three percent.</summary>
    public static int Sad(MbCache cache)
    {
        int c = 2;
        int refC = cache.Refs[TopRight];
        if (refC == MbCache.NotAvailable)
        {
            refC = cache.Refs[TopLeft];
            c = 0;
        }
        int sad = Select(cache.Refs[Left], cache.Refs[Top], refC, cache.Refs[Left] == 0, cache.Refs[Top] == 0, refC == 0, cache.Sad[3], cache.Sad[1], cache.Sad[c]);
        int x = sad << 6;
        return (x - (x >> 3) + (x >> 5) + 32) >> 6;
    }

    /// <summary>The same for skipping, only from neighbours that were skipped.</summary>
    public static int SkipSad(MbCache cache)
    {
        int c = 2;
        int refC = cache.Refs[TopRight];
        if (refC == MbCache.NotAvailable)
        {
            refC = cache.Refs[TopLeft];
            c = 0;
        }
        return Select(cache.Refs[Left], cache.Refs[Top], refC, cache.Refs[Left] == 0 && cache.IsSkip[3], cache.Refs[Top] == 0 && cache.IsSkip[1],
            refC == 0 && cache.IsSkip[c], cache.SkipSad[3], cache.SkipSad[1], cache.SkipSad[c]);
    }

    private static int Select(int refA, int refB, int refC, bool a, bool b, bool c, int sadA, int sadB, int sadC)
    {
        if (refB == MbCache.NotAvailable && refC == MbCache.NotAvailable && refA != MbCache.NotAvailable) return sadA;
        return ((a ? 1 : 0) | (b ? 2 : 0) | (c ? 4 : 0)) switch
        {
            1 => sadA,
            2 => sadB,
            4 => sadC,
            _ => Median(sadA, sadB, sadC),
        };
    }
}
