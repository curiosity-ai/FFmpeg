// Port of LAME libmp3lame/takehiro.c (LGPL-2.0-or-later; Copyright (c) 1999-2005 Takehiro Tominaga, 2002-2005 Gabriel Bouvigne).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Lame;

/// <summary>Chooses Huffman tables, regions and the format of the scale factors, and counts the bits.</summary>
internal sealed class LameBitCounter
{
    /// <summary>More than any granule can have: does not fit.</summary>
    public const int TooLarge = 100000;
    /// <summary>Largest value that can be quantized.</summary>
    public const int MaxValue = 8206;

    private readonly LameConfig _cfg;
    /// <summary>Usual region counts for every even number of big values.</summary>
    private readonly byte[] _region0 = new byte[289], _region1 = new byte[289];

    public LameBitCounter(LameConfig cfg)
    {
        _cfg = cfg;
        ReadOnlySpan<int> bands = cfg.BandsLong;
        for (int i = 2; i <= 576; i += 2)
        {
            int band = 1;
            while (bands[band] < i) band++;
            int r0 = LameTables.Region0Of[band];
            while (bands[r0 + 1] > i && --r0 >= 0) { }
            // all in one region: any count beyond the big values will do
            if (r0 < 0) r0 = LameTables.Region0Of[band];
            int r1 = LameTables.Region1Of[band];
            while (bands[r1 + r0 + 2] > i && --r1 >= 0) { }
            if (r1 < 0) r1 = LameTables.Region1Of[band];
            _region0[i / 2] = (byte)r0;
            _region1[i / 2] = (byte)r1;
        }
    }

    // tables of three lengths per pair, 16 bits each
    private static readonly ulong[] s_lengths7 = Combine(LameTables.Length7, LameTables.Length8, LameTables.Length9);
    private static readonly ulong[] s_lengths10 = Combine(LameTables.Length10, LameTables.Length11, LameTables.Length12);
    private static readonly ulong[] s_lengths13 = Combine(LameTables.Length13, LameTables.Length14, LameTables.Length15);

    private static ulong[] Combine(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        var r = new ulong[a.Length];
        for (int i = 0; i < r.Length; i++) r[i] = (ulong)a[i] | (ulong)b[i] << 16 | (ulong)c[i] << 32;
        return r;
    }

    private static int Max(ReadOnlySpan<int> ix)
    {
        int max = 0;
        if (ix.Length >= 8)
        {
            var m = Vector256.Create(ix[^8..]);
            for (; ix.Length >= 8; ix = ix[8..]) m = Vector256.Max(m, Vector256.Create(ix));
            var h = Vector128.Max(m.GetLower(), m.GetUpper());
            return Math.Max(Math.Max(h[0], h[1]), Math.Max(h[2], h[3]));
        }
        foreach (int x in ix) max = Math.Max(max, x);
        return max;
    }

    /// <summary>The table that codes the pairs with the fewest bits, and adds those to <paramref name="bits"/>.</summary>
    private static int ChooseTable(ReadOnlySpan<int> ix, ref int bits)
    {
        int max = Max(ix);
        switch (max)
        {
            case 0:
                return 0;
            case 1:
                bits += (int)(SumSmall(ix, s_lengths1, 2) >> 16);
                return 1;
            case 2:
                return OfTwo(ix, s_lengths2, 3, 2, ref bits);
            case 3:
                return OfTwo(ix, s_lengths5, 4, 5, ref bits);
            case <= 5:
                return OfThree(ix, s_lengths7, 6, 7, ref bits);
            case <= 7:
                return OfThree(ix, s_lengths10, 8, 10, ref bits);
            case <= 15:
                return OfThree(ix, s_lengths13, 16, 13, ref bits);
            case > MaxValue:
                bits = TooLarge;
                return -1;
        }
        int t2 = 24, t1;
        while ((1 << LameTables.LinBits[t2 - 16]) - 1 < max - 15) t2++;
        for (t1 = t2 - 8; t1 < 24; t1++)
            if ((1 << LameTables.LinBits[t1 - 16]) - 1 >= max - 15) break;
        return Escaped(ix, t1, t2, ref bits);
    }

    /// <summary>Lengths in one or two tables for values up to 3: as numbers in both halves, and as bytes for vectors.</summary>
    private readonly struct SmallTable
    {
        public readonly uint[] Both;
        public readonly Vector256<byte> First, Second;

        public SmallTable(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            Both = new uint[16];
            Span<byte> t = stackalloc byte[64];
            t.Clear();
            for (int i = 0; i < a.Length; i++)
            {
                Both[i] = (uint)a[i] << 16 | b[i];
                t[i] = t[i + 16] = a[i];
                t[i + 32] = t[i + 48] = b[i];
            }
            (First, Second) = (Vector256.Create(t), Vector256.Create(t[32..]));
        }
    }

    private static readonly SmallTable s_lengths1 = new(LameTables.Length1, LameTables.Length1);
    private static readonly SmallTable s_lengths2 = new(LameTables.Length2, LameTables.Length3);
    private static readonly SmallTable s_lengths5 = new(LameTables.Length5, LameTables.Length6);

    private static uint SumSmall(ReadOnlySpan<int> ix, in SmallTable table, int width)
    {
        uint sum = 0;
        if (Avx2.IsSupported && ix.Length >= 16)
        {
            // packing keeps the pairs together; the order of the pairs does not matter
            Vector256<short> weights = Vector256.Create(width | 1 << 16).AsInt16();
            Vector256<int> rest = Vector256.Create(unchecked((int)0x80808000)), a = default, b = default;
            Vector256<byte> first = table.First, second = table.Second;
            for (; ix.Length >= 16; ix = ix[16..])
            {
                var pairs = Avx2.PackSignedSaturate(Vector256.Create(ix), Vector256.Create(ix.Slice(8, 8)));
                var index = (Avx2.MultiplyAddAdjacent(pairs, weights) | rest).AsByte();
                a += Avx2.Shuffle(first, index).AsInt32();
                b += Avx2.Shuffle(second, index).AsInt32();
            }
            sum = (uint)Vector256.Sum((a << 16) + b);
        }
        ReadOnlySpan<uint> lengths = table.Both;
        for (; ix.Length >= 2; ix = ix[2..]) sum += lengths[ix[0] * width + ix[1]];
        return sum;
    }

    private static int OfTwo(ReadOnlySpan<int> ix, in SmallTable table, int width, int first, ref int bits)
    {
        uint sum = SumSmall(ix, table, width);
        uint a = sum >> 16, b = sum & 0xffff;
        bits += (int)Math.Min(a, b);
        return a > b ? first + 1 : first;
    }

    private static int OfThree(ReadOnlySpan<int> ix, ReadOnlySpan<ulong> lengths, int width, int first, ref int bits)
    {
        ulong sum = 0;
        for (; ix.Length >= 2; ix = ix[2..]) sum += lengths[ix[0] * width + ix[1]];
        uint a = (ushort)sum, b = (ushort)(sum >> 16), c = (ushort)(sum >> 32);
        int table = first;
        if (a > b)
        {
            a = b;
            table = first + 1;
        }
        if (a > c)
        {
            a = c;
            table = first + 2;
        }
        bits += (int)a;
        return table;
    }

    private static int Escaped(ReadOnlySpan<int> ix, int t1, int t2, ref int bits)
    {
        uint linBits = (uint)LameTables.LinBits[t1 - 16] << 16 | LameTables.LinBits[t2 - 16], sum = 0;
        ReadOnlySpan<uint> lengths = LameTables.EscapeLengths;
        for (int i = 0; i + 1 < ix.Length; i += 2)
        {
            int x = ix[i], y = ix[i + 1];
            if (x >= 15)
            {
                x = 15;
                sum += linBits;
            }
            if (y >= 15)
            {
                y = 15;
                sum += linBits;
            }
            sum += lengths[x * 16 + y];
        }
        uint a = sum >> 16, b = sum & 0xffff;
        bits += (int)Math.Min(a, b);
        return a > b ? t2 : t1;
    }

    /// <summary>Finds the regions of the quantized values <paramref name="ix"/> and counts their bits. <paramref name="noise"/> learns where the ones start.</summary>
    public int Count(LameGranule g, ReadOnlySpan<int> ix, ref LameSideInfo gi, LameNoiseCache? noise)
    {
        ix = ix[..576];
        int i = Math.Min(576, (gi.MaxNonzero + 2) >> 1 << 1);
        if (noise != null) noise.Count1Band = 0;
        while (i > 1 && (ix[i - 1] | ix[i - 2]) == 0) i -= 2;
        gi.Count1 = i;

        uint sum = 0;
        ReadOnlySpan<uint> quads = s_quadLengths;
        for (; i > 3; i -= 4)
        {
            ReadOnlySpan<int> q = ix.Slice(i - 4, 4);
            if ((uint)(q[0] | q[1] | q[2] | q[3]) > 1) break;
            sum += quads[((q[0] * 2 + q[1]) * 2 + q[2]) * 2 + q[3]];
        }
        int a1 = (int)(sum >> 16), a2 = (int)(sum & 0xffff), bits = Math.Min(a1, a2);
        gi.Count1TableSelect = a1 > a2 ? 1 : 0;
        gi.Count1Bits = bits;
        gi.BigValues = i;
        if (i == 0) return bits;

        if (g.IsShort)
        {
            a1 = 3 * _cfg.BandsShort[3];
            a2 = i;
        }
        else if (g.BlockType == LameBlockType.Normal)
        {
            gi.Region0Count = _region0[i / 2];
            gi.Region1Count = _region1[i / 2];
            a1 = _cfg.BandsLong[gi.Region0Count + 1];
            a2 = _cfg.BandsLong[gi.Region0Count + gi.Region1Count + 2];
            if (a2 < i) gi.TableSelect[2] = ChooseTable(ix[a2..i], ref bits);
        }
        else
        {
            gi.Region0Count = 7;
            gi.Region1Count = 13;
            a1 = _cfg.BandsLong[8];
            a2 = i;
        }
        a1 = Math.Min(a1, i);
        a2 = Math.Min(a2, i);
        if (a1 > 0) gi.TableSelect[0] = ChooseTable(ix[..a1], ref bits);
        if (a1 < a2) gi.TableSelect[1] = ChooseTable(ix[a1..a2], ref bits);

        if (noise != null && g.BlockType == LameBlockType.Normal)
        {
            int band = 0;
            while (_cfg.BandsLong[band] < i) band++;
            noise.Count1Band = band;
        }
        return bits;
    }

    /// <summary>Lengths in both tables of quadruples, in the upper and lower half.</summary>
    private static readonly uint[] s_quadLengths = InitQuadLengths();

    private static uint[] InitQuadLengths()
    {
        var r = new uint[16];
        for (int i = 0; i < 16; i++) r[i] = (uint)LameTables.Length32[i] << 16 | LameTables.Length33[i];
        return r;
    }

    [InlineArray(23)]
    private struct Regions { private int _first; }

    /// <summary>The best first two regions for each border between the second and third.</summary>
    private struct Divisions { public Regions Bits, Region0, Table0, Table1; }

    /// <summary>Looks for region borders, and a border of big values two lines up, that need fewer bits.</summary>
    public void DivideBest(LameGranule g)
    {
        // does not work for short blocks of MPEG-2
        if (g.IsShort && _cfg.Granules == 1) return;
        ref LameSideInfo gi = ref g.Side;
        ReadOnlySpan<int> ix = g.Quant.AsSpan(0, 576);
        LameSideInfo other = gi;
        Divisions d = default;
        if (g.BlockType == LameBlockType.Normal)
        {
            FindDivisions(gi.BigValues, ix, ref d);
            ThirdRegion(other, ref gi, ix, ref d);
        }

        int i = other.BigValues;
        if (i == 0 || (uint)(ix[i - 2] | ix[i - 1]) > 1) return;
        i = gi.Count1 + 2;
        if (i > 576) return;

        other = gi;
        other.Count1 = i;
        uint sum = 0;
        for (; i > other.BigValues; i -= 4) sum += s_quadLengths[((ix[i - 4] * 2 + ix[i - 3]) * 2 + ix[i - 2]) * 2 + ix[i - 1]];
        other.BigValues = i;
        int a1 = (int)(sum >> 16), a2 = (int)(sum & 0xffff);
        other.Count1TableSelect = a1 > a2 ? 1 : 0;
        other.Count1Bits = Math.Min(a1, a2);
        if (g.BlockType == LameBlockType.Normal)
        {
            ThirdRegion(other, ref gi, ix, ref d);
            return;
        }
        int bits = other.Count1Bits;
        a1 = Math.Min(_cfg.BandsLong[8], i);
        if (a1 > 0) other.TableSelect[0] = ChooseTable(ix[..a1], ref bits);
        if (i > a1) other.TableSelect[1] = ChooseTable(ix[a1..i], ref bits);
        other.Part23Length = bits;
        if (gi.Part23Length > bits) gi = other;
    }

    private void FindDivisions(int bigValues, ReadOnlySpan<int> ix, ref Divisions d)
    {
        ReadOnlySpan<int> bands = _cfg.BandsLong;
        ((Span<int>)d.Bits).Fill(TooLarge);
        for (int r0 = 0; r0 < 16; r0++)
        {
            int a1 = bands[r0 + 1], bits0 = 0;
            if (a1 >= bigValues) break;
            int t0 = ChooseTable(ix[..a1], ref bits0);
            for (int r1 = 0; r1 < 8; r1++)
            {
                // the C table ends with band 22 and what follows is not smaller than any number of big values
                if (r0 + r1 + 2 > 22) break;
                int a2 = bands[r0 + r1 + 2];
                if (a2 >= bigValues) break;
                int bits = bits0, t1 = ChooseTable(ix[a1..a2], ref bits);
                if (d.Bits[r0 + r1] <= bits) continue;
                d.Bits[r0 + r1] = bits;
                d.Region0[r0 + r1] = r0;
                d.Table0[r0 + r1] = t0;
                d.Table1[r0 + r1] = t1;
            }
        }
    }

    private void ThirdRegion(in LameSideInfo source, ref LameSideInfo gi, ReadOnlySpan<int> ix, ref Divisions d)
    {
        int bigValues = source.BigValues;
        for (int r2 = 2; r2 < 23; r2++)
        {
            int a2 = _cfg.BandsLong[r2];
            if (a2 >= bigValues) break;
            int bits = d.Bits[r2 - 2] + source.Count1Bits;
            if (gi.Part23Length <= bits) break;
            int table = ChooseTable(ix[a2..bigValues], ref bits);
            if (gi.Part23Length <= bits) continue;
            gi = source;
            gi.Part23Length = bits;
            gi.Region0Count = d.Region0[r2 - 2];
            gi.Region1Count = r2 - 2 - d.Region0[r2 - 2];
            gi.TableSelect[0] = d.Table0[r2 - 2];
            gi.TableSelect[1] = d.Table1[r2 - 2];
            gi.TableSelect[2] = table;
        }
    }

    /// <summary>Marks a scale factor of a band without any value: anything goes.</summary>
    private const int Free = -2;
    /// <summary>Marks a scale factor taken over from the first granule.</summary>
    public const int Shared = -1;

    /// <summary>The shortest way to store the scale factors. Only for the final ones: they are not usable for the search afterwards.</summary>
    public void StoreBest(LameGranule g, LameGranule? first, Span<bool> scfsi)
    {
        ref LameSideInfo gi = ref g.Side;
        Span<int> sf = gi.Scalefac;
        bool recalculate = false;
        for (int b = 0, j = 0; b < g.SfbMax; j += g.Width[b++])
        {
            if (g.Quant.AsSpan(j, g.Width[b]).ContainsAnyExcept(0)) continue;
            sf[b] = Free;
            recalculate = true;
        }

        ReadOnlySpan<byte> preTab = LameTables.PreTab;
        if (!gi.ScalefacScale && !gi.Preflag)
        {
            int s = 0;
            foreach (int v in sf[..g.SfbMax])
                if (v > 0) s |= v;
            if ((s & 1) == 0 && s != 0)
            {
                foreach (ref int v in sf[..g.SfbMax])
                    if (v > 0) v >>= 1;
                gi.ScalefacScale = recalculate = true;
            }
        }
        if (!gi.Preflag && !g.IsShort && _cfg.Granules == 2)
        {
            int b = 11;
            while (b < 21 && (sf[b] >= preTab[b] || sf[b] == Free)) b++;
            if (b == 21)
            {
                for (b = 11; b < 21; b++)
                    if (sf[b] > 0) sf[b] -= preTab[b];
                gi.Preflag = recalculate = true;
            }
        }

        scfsi.Clear();
        if (first != null && !first.IsShort && !g.IsShort)
        {
            Share(ref gi, first.Side.Scalefac, scfsi);
            recalculate = false;
        }
        foreach (ref int v in sf[..g.SfbMax])
            if (v == Free) v = 0;
        if (recalculate) CountScalefactors(g, ref gi);
    }

    /// <summary>Groups of scale factors that are the same in both granules are stored once.</summary>
    private static void Share(ref LameSideInfo gi, ReadOnlySpan<int> first, Span<bool> scfsi)
    {
        Span<int> sf = gi.Scalefac;
        for (int i = 0; i < 4; i++)
        {
            int start = LameTables.ScfsiBands[i], end = LameTables.ScfsiBands[i + 1], b = start;
            while (b < end && (first[b] == sf[b] || sf[b] < 0)) b++;
            if (b < end) continue;
            sf[start..end].Fill(Shared);
            scfsi[i] = true;
        }
        int max1 = 0, count1 = 0, max2 = 0, count2 = 0;
        for (int b = 0; b < 21; b++)
        {
            if (sf[b] == Shared) continue;
            if (b < 11)
            {
                count1++;
                max1 = Math.Max(max1, sf[b]);
            }
            else
            {
                count2++;
                max2 = Math.Max(max2, sf[b]);
            }
        }
        for (int i = 0; i < 16; i++)
        {
            int s1 = LameTables.SlenLow[i], s2 = LameTables.SlenHigh[i], bits = s1 * count1 + s2 * count2;
            if (max1 >= 1 << s1 || max2 >= 1 << s2 || gi.Part2Length <= bits) continue;
            gi.Part2Length = bits;
            gi.ScalefacCompress = i;
        }
    }

    /// <summary>Bits of the scale factors. False: one is too large.</summary>
    public bool CountScalefactors(LameGranule g, ref LameSideInfo gi) => _cfg.Granules == 2 ? CountMpeg1(g, ref gi) : CountMpeg2(g, ref gi);

    private static bool CountMpeg1(LameGranule g, ref LameSideInfo gi)
    {
        Span<int> sf = gi.Scalefac;
        int low = 11, high = 10;
        if (g.IsShort) low = high = 18;
        else if (!gi.Preflag)
        {
            ReadOnlySpan<byte> preTab = LameTables.PreTab;
            int b = 11;
            while (b < 21 && sf[b] >= preTab[b]) b++;
            if (b == 21)
            {
                gi.Preflag = true;
                for (b = 11; b < 21; b++) sf[b] -= preTab[b];
            }
        }
        int max1 = 0, max2 = 0;
        foreach (int v in sf[..g.SfbDivide]) max1 = Math.Max(max1, v);
        foreach (int v in sf[g.SfbDivide..g.SfbMax]) max2 = Math.Max(max2, v);
        gi.Part2Length = TooLarge;
        for (int k = 0; k < 16; k++)
        {
            int s1 = LameTables.SlenLow[k], s2 = LameTables.SlenHigh[k], bits = low * s1 + high * s2;
            if (max1 >= 1 << s1 || max2 >= 1 << s2 || gi.Part2Length <= bits) continue;
            gi.Part2Length = bits;
            gi.ScalefacCompress = k;
        }
        return gi.Part2Length != TooLarge;
    }

    private static bool CountMpeg2(LameGranule g, ref LameSideInfo gi)
    {
        ReadOnlySpan<int> sf = gi.Scalefac;
        ReadOnlySpan<byte> limits = gi.Preflag ? [7, 3, 0, 0] : [15, 15, 7, 7];
        int table = (gi.Preflag ? 8 : 0) + (g.IsShort ? 4 : 0);
        ReadOnlySpan<byte> partitions = LameTables.Partitions.Slice(table, 4);
        LameQuad slen = default;
        int bits = 0;
        for (int p = 0; p < 4; p++)
        {
            int max = 0;
            foreach (int v in sf[..partitions[p]]) max = Math.Max(max, v);
            sf = sf[partitions[p]..];
            if (max > limits[p]) return false;
            slen[p] = max == 0 ? 0 : System.Numerics.BitOperations.Log2((uint)max) + 1;
            bits += slen[p] * partitions[p];
        }
        gi.Slen = slen;
        gi.PartitionTable = table;
        gi.Part2Length = bits;
        gi.ScalefacCompress = gi.Preflag ? 500 + slen[0] * 3 + slen[1] : ((slen[0] * 5 + slen[1]) << 4) + (slen[2] << 2) + slen[3];
        return true;
    }
}
