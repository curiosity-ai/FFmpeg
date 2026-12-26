// Huffman decoding for the lossless video codecs: replaces the VLC and joint tables of libavcodec/huffyuvdec.c, utvideodec.c and magicyuv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>
/// Decoder for codes that are contiguous per length, longer codes having the smaller values. A 12 bit table resolves short codes,
/// a per-length range search the rest. The object is refilled in place, so per-frame tables do not allocate.
/// </summary>
internal sealed class HuffTable
{
    public const int Bits = 12;
    public const int Invalid = -1 << 8;

    /// <summary>symbol &lt;&lt; 8 | length by the next 12 bits; length 0 means the code is longer (or invalid).</summary>
    public readonly int[] Single = new int[1 << Bits];
    private readonly uint[] _start = new uint[33];      // left-aligned first code of each length
    private readonly int[] _offset = new int[33], _count = new int[33];
    private int[] _sorted = [];
    private int _maxLen;

    /// <summary>Assigns canonical codes like ff_huffyuv_generate_bits_table; throws when the lengths do not form a prefix code.</summary>
    public void Build(ReadOnlySpan<byte> len)
    {
        Span<uint> codes = stackalloc uint[33];
        Span<int> count = _count;
        count.Clear();
        foreach (byte l in len) count[l]++;
        GenerateCodes(count, codes);
        Fill(len, codes, default, false);
    }

    /// <summary>The first code of every length.</summary>
    public static void GenerateCodes(ReadOnlySpan<int> count, Span<uint> codes)
    {
        codes[32] = 0;
        for (int i = 32; i > 0; i--)
        {
            uint n = (uint)count[i] + codes[i];
            if ((n & 1) != 0) throw SharpFFException.InvalidData("Error generating huffman table");
            codes[i - 1] = n >> 1;
        }
    }

    /// <summary>
    /// ff_vlc_init_from_lengths for a tree whose longest codes are leftmost; symbols of equal length are ascending or descending from left to right.
    /// Unlike <see cref="Build(ReadOnlySpan{byte})"/> the tree may be incomplete.
    /// </summary>
    public void BuildTree(ReadOnlySpan<byte> len, bool descending)
    {
        Span<uint> first = stackalloc uint[33];
        Span<int> count = _count;
        count.Clear();
        foreach (byte l in len) count[l]++;
        ulong code = 0;
        for (int l = 32; l > 0; l--)
        {
            first[l] = (uint)(code >> (32 - l));
            if (count[l] == 0) continue;
            if ((code & ((1UL << (32 - l)) - 1)) != 0) throw SharpFFException.InvalidData("Invalid VLC");
            code += (ulong)count[l] << (32 - l);
            if (code > 1UL << 32) throw SharpFFException.InvalidData("Overdetermined VLC tree");
        }
        Complete = code == 1UL << 32;
        Fill(len, first, default, descending);
    }

    /// <summary>Set by <see cref="BuildTree"/>: false when some bit patterns are no valid code.</summary>
    public bool Complete { get; private set; }

    /// <summary>For the fixed tables of old streams: explicit codes, still contiguous per length.</summary>
    public void Build(ReadOnlySpan<byte> len, ReadOnlySpan<byte> code)
    {
        Span<uint> first = stackalloc uint[33];
        first.Fill(uint.MaxValue);
        Span<int> count = _count;
        count.Clear();
        for (int i = 0; i < len.Length; i++)
        {
            count[len[i]]++;
            first[len[i]] = Math.Min(first[len[i]], code[i]);
        }
        Fill(len, first, code, false);
    }

    private void Fill(ReadOnlySpan<byte> len, ReadOnlySpan<uint> first, ReadOnlySpan<byte> code, bool descending)
    {
        if (_sorted.Length < len.Length) _sorted = new int[len.Length];
        Span<int> next = stackalloc int[33];
        int total = 0;
        _maxLen = 0;
        for (int l = 1; l <= 32; l++)
        {
            next[l] = _offset[l] = total;
            total += _count[l];
            if (_count[l] == 0) continue;
            _maxLen = l;
            if (first[l] + (ulong)_count[l] > 1UL << l) throw SharpFFException.InvalidData("invalid huffman code");
            _start[l] = first[l] << (32 - l);
        }
        for (int k = 0; k < len.Length; k++)
        {
            int i = descending ? len.Length - 1 - k : k, l = len[i];
            if (l == 0) continue;
            if (code.IsEmpty) _sorted[next[l]++] = i;
            else _sorted[_offset[l] + code[i] - (int)first[l]] = i;
        }
        var single = Single.AsSpan();
        single.Fill(Invalid);
        for (int l = 1; l <= Bits; l++)
        {
            int span = 1 << (Bits - l), pos = _count[l] == 0 ? 0 : (int)(_start[l] >> (32 - Bits));
            for (int i = 0; i < _count[l]; i++, pos += span) single.Slice(pos, span).Fill(_sorted[_offset[l] + i] << 8 | l);
        }
    }

    /// <summary>Resolves the code at the top of w, which the 12 bit table could not.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Long(uint w)
    {
        for (int l = Bits + 1; l <= _maxLen; l++)
            if (_count[l] != 0 && w >= _start[l])
            {
                uint i = (w - _start[l]) >> (32 - l);
                return i < (uint)_count[l] ? _sorted[_offset[l] + (int)i] << 8 | l : Invalid;
            }
        return Invalid;
    }

    /// <summary>symbol &lt;&lt; 8 | length for the 32 bit window w; -1 with length 0 for invalid codes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Lookup(uint w)
    {
        int e = Single[(int)(w >> (32 - Bits))];
        return (byte)e != 0 ? e : Long(w);
    }

    /// <summary>get_vlc2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Read(ref BitReader br)
    {
        int e = Lookup(br.Peek(32));
        br.SkipUnchecked((byte)e);
        return e >> 8;
    }

    /// <summary>Fills a 12 bit table with a | b &lt;&lt; shift | total length &lt;&lt; 28 for every pair of codes that fits, else 0.</summary>
    public static void BuildPairs(int[] pairs, HuffTable a, HuffTable b, int shift)
    {
        ReadOnlySpan<int> sa = a.Single, sb = b.Single;
        for (int i = 0; i < pairs.Length; i++)
        {
            int e0 = sa[i], l0 = (byte)e0;
            int e1 = sb[i << l0 & (1 << Bits) - 1], l1 = (byte)e1;
            pairs[i] = l0 == 0 || l1 == 0 || l0 + l1 > Bits ? 0 : e0 >> 8 | e1 >> 8 << shift | l0 + l1 << 28;
        }
    }

    /// <summary>a | b &lt;&lt; 8 | c &lt;&lt; 16 | total length &lt;&lt; 28.</summary>
    public static void BuildTriples(int[] triples, HuffTable a, HuffTable b, HuffTable c)
    {
        for (int i = 0; i < triples.Length; i++)
        {
            int e0 = a.Single[i], l0 = (byte)e0;
            int e1 = b.Single[i << l0 & (1 << Bits) - 1], l1 = (byte)e1, l01 = l0 + l1;
            int e2 = c.Single[i << l01 & (1 << Bits) - 1], l2 = (byte)e2;
            triples[i] = l0 == 0 || l1 == 0 || l2 == 0 || l01 + l2 > Bits ? 0 : e0 >> 8 | e1 >> 8 << 8 | e2 >> 8 << 16 | l01 + l2 << 28;
        }
    }

    /// <summary>One to three symbols of 8 bits, their number &lt;&lt; 24 and the length of their codes &lt;&lt; 28; 0 for longer codes.</summary>
    public void BuildMultiple(int[] multiple)
    {
        ReadOnlySpan<int> single = Single;
        for (int i = 0; i < multiple.Length; i++)
        {
            int entry = 0, length = 0, count = 0;
            for (; count < 3; count++)
            {
                int e = single[i << length & (1 << Bits) - 1], more = (byte)e;
                if (more == 0 || length + more > Bits) break;
                entry |= e >> 8 << 8 * count;
                length += more;
            }
            multiple[i] = entry | count << 24 | length << 28;
        }
    }

    /// <summary>The same as <see cref="ReadRow(ref BitReader, int[], HuffTable, Span{byte})"/> with a table of <see cref="BuildMultiple"/>.</summary>
    public static void ReadRowMultiple(ref BitReader reader, int[] multiple, HuffTable t, Span<byte> dst)
    {
        var br = reader;
        ReadOnlySpan<int> table = multiple.AsSpan(0, 1 << Bits);
        int n = 0;
        if (br.BitsLeft / t._maxLen > dst.Length)
        {   // The data cannot end here
            while (n <= dst.Length - 16)
            {
                ulong bits = br.PeekCache();
                int used = 0;
                for (int i = 0; i < 4; i++)
                {
                    uint e = (uint)table[(int)(bits >> 64 - Bits)];
                    if (e == 0) break;
                    BinaryPrimitives.WriteUInt32LittleEndian(dst[n..], e);
                    n += (int)(e >> 24) & 15;
                    int length = (int)(e >> 28);
                    bits <<= length;
                    used += length;
                }
                br.SkipUnchecked(used);
                if (used == 0) dst[n++] = (byte)t.Read(ref br);
            }
            for (; n < dst.Length; n++) dst[n] = (byte)t.Read(ref br);
        }
        for (; n < dst.Length - 1; n += 2)
            (dst[n], dst[n + 1]) = br.BitsLeft > 0 ? ((byte)t.Read(ref br), (byte)t.Read(ref br)) : ((byte)0, (byte)0);
        if (n < dst.Length) dst[n] = br.BitsLeft > 0 ? (byte)t.Read(ref br) : (byte)0;
        reader = br;
    }

    /// <summary>One plane row of bytes: pairs from the joint table, zeros once the data is used up.</summary>
    public static void ReadRow(ref BitReader reader, int[] pairs, HuffTable t, Span<byte> dst)
    {
        var br = reader;
        ReadOnlySpan<int> tab = pairs.AsSpan(0, 1 << Bits);
        int count = dst.Length >> 1, safe = Math.Min(count, Math.Max(br.BitsLeft, 0) / 64), i = 0;
        for (; i < count && (i < safe || br.BitsLeft > 0); i++)
        {
            uint w = br.Peek(32);
            uint e = (uint)tab[(int)(w >> (32 - Bits))];
            var d = dst.Slice(2 * i, 2);
            if (e != 0)
            {
                br.SkipUnchecked((int)(e >> 28));
                d[0] = (byte)e;
                d[1] = (byte)(e >> 8);
            }
            else
            {
                d[0] = (byte)t.Read(ref br);
                d[1] = (byte)t.Read(ref br);
            }
        }
        dst[(2 * i)..(2 * count)].Clear();
        if ((dst.Length & 1) != 0) dst[^1] = br.BitsLeft > 0 ? (byte)t.Read(ref br) : (byte)0;
        reader = br;
    }

    /// <summary>One plane row of 9 to 14 bit samples; the pair table must use shift 14.</summary>
    public static void ReadRow(ref BitReader reader, int[] pairs, HuffTable t, Span<ushort> dst)
    {
        var br = reader;
        ReadOnlySpan<int> tab = pairs.AsSpan(0, 1 << Bits);
        int count = dst.Length >> 1, safe = Math.Min(count, Math.Max(br.BitsLeft, 0) / 64), i = 0;
        for (; i < count && (i < safe || br.BitsLeft > 0); i++)
        {
            uint w = br.Peek(32);
            uint e = (uint)tab[(int)(w >> (32 - Bits))];
            var d = dst.Slice(2 * i, 2);
            if (e != 0)
            {
                br.SkipUnchecked((int)(e >> 28));
                d[0] = (ushort)(e & 0x3FFF);
                d[1] = (ushort)(e >> 14 & 0x3FFF);
            }
            else
            {
                d[0] = (ushort)t.Read(ref br);
                d[1] = (ushort)t.Read(ref br);
            }
        }
        dst[(2 * i)..(2 * count)].Clear();
        if ((dst.Length & 1) != 0) dst[^1] = br.BitsLeft > 0 ? (ushort)t.Read(ref br) : (ushort)0;
        reader = br;
    }

    /// <summary>For decoders that reject rows with invalid codes; with a table of <see cref="BuildMultiple"/>.</summary>
    public static void ReadRowStrict(ref BitReader br, int[] multiple, HuffTable t, Span<byte> dst)
    {
        if (t.Complete)
        {
            ReadRowMultiple(ref br, multiple, t, dst);
            return;
        }
        for (int i = 0; i < dst.Length; i++)
        {
            int v = br.BitsLeft > 0 ? t.Read(ref br) : 0;
            if (v < 0 && i < dst.Length - 7) throw SharpFFException.InvalidData("invalid huffman code");
            dst[i] = (byte)v;
        }
    }

    public static void ReadRowStrict(ref BitReader br, int[] pairs, HuffTable t, Span<ushort> dst)
    {
        if (t.Complete)
        {
            ReadRow(ref br, pairs, t, dst);
            return;
        }
        for (int i = 0; i < dst.Length; i++)
        {
            int v = br.BitsLeft > 0 ? t.Read(ref br) : 0;
            if (v < 0 && i < dst.Length - 3) throw SharpFFException.InvalidData("invalid huffman code");
            dst[i] = (ushort)v;
        }
    }
}
