// Port of the VP8L part of libavcodec/webp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>VP8L bitstream decoder. Pixels are uints of the form 0xAARRGGBB.</summary>
internal sealed class WebpLossless
{
    private const int TableBits = 8, MaxLength = 15, CodesPerGroup = 5, MaxAlphabet = 256 + 24 + 2048;
    private static ReadOnlySpan<byte> CodeLengthOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    /// <summary>lz77_distance_offsets as (8 - x) | y &lt;&lt; 4.</summary>
    private static ReadOnlySpan<byte> ShortDistances => [24, 7, 23, 25, 40, 6, 39, 41, 22, 26, 38, 42, 56, 5, 55, 57, 21, 27, 54, 58, 37, 43, 72, 4, 71, 73, 20, 28, 53, 59, 70, 74, 36, 44, 88, 69, 75, 52, 60, 3, 87, 89, 19, 29, 86, 90, 35, 45, 68, 76, 85, 91, 51, 61, 104, 2, 103, 105, 18, 30, 102, 106, 34, 46, 84, 92, 67, 77, 101, 107, 50, 62, 120, 1, 119, 121, 83, 93, 17, 31, 100, 108, 66, 78, 118, 122, 33, 47, 117, 123, 49, 63, 99, 109, 82, 94, 0, 116, 124, 65, 79, 16, 32, 98, 110, 48, 115, 125, 81, 95, 64, 114, 126, 97, 111, 80, 113, 127, 96, 112];

    /// <summary>Least significant bit first; bits after the end read as zero.</summary>
    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;
        private ulong _cache;
        private int _count;
        private long _over;

        public readonly long Left => (long)(_data.Length - _pos) * 8 + _count - _over;

        /// <summary>At least 56 valid bits afterwards.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Refill()
        {
            if (_data.Length - _pos >= 8)
            {
                _cache |= BinaryPrimitives.ReadUInt64LittleEndian(_data.Slice(_pos, 8)) << _count;
                _pos += (63 - _count) >> 3;
                _count |= 56;
            }
            else RefillEnd();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RefillEnd()
        {
            _cache &= _count == 0 ? 0 : ulong.MaxValue >> (64 - _count);
            while (_count < 56)
            {
                if (_pos < _data.Length) _cache |= (ulong)_data[_pos++] << _count;
                else _over += 8;
                _count += 8;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Take(int n)
        {
            int v = (int)(_cache & ((1UL << n) - 1));
            _cache >>= n;
            _count -= n;
            return v;
        }

        public int Read(int n)
        {
            Refill();
            return Take(n);
        }

        /// <summary>Entry: length | symbol &lt;&lt; 8; for long codes 0x80 | extra bits, subtable offset &lt;&lt; 8. Codes missing from incomplete sets give -1 like get_vlc2.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Symbol(ReadOnlySpan<int> tables, int table)
        {
            if (table < 0) return SimpleSymbol(table);
            int e = tables[table + (int)(_cache & ((1 << TableBits) - 1))];
            if ((e & 0x80) != 0)
            {
                Take(TableBits);
                e = tables[(e >> 8) + (int)(_cache & ((1UL << (e & 0x7F)) - 1))];
            }
            Take((byte)e);
            return e >> 8;
        }

        private int SimpleSymbol(int table) => (table & Two) == 0 ? table & 0xFFF : Take(1) == 0 ? table & 0xFFF : (table >> 12) & 0xFF;
    }

    // a code is the offset of its table or, when negative, one symbol (12 bits) or two (12 + 8 bits, flagged)
    private const int Simple = int.MinValue, Two = 1 << 28, Missing = -1 << 8;

    private sealed class Image
    {
        public uint[] Pixels = [];
        public int Width, BlockBits;
        public void Resize(int w, int h)
        {
            Width = w;
            if (Pixels.Length < w * h) Pixels = new uint[w * h];
        }
    }

    private readonly Image _argb = new(), _entropy = new(), _predictor = new(), _color = new(), _palette = new();
    private int[] _tables = new int[4096], _groups = [];
    private int _tableEnd;
    private readonly byte[] _lengths = new byte[MaxAlphabet];
    private readonly ushort[] _symbols = new ushort[MaxAlphabet];
    private readonly uint[] _cache = new uint[2048], _fullPalette = new uint[256];
    private int _width, _height, _reduced;

    /// <summary>Decodes the header; the caller allocates the output and calls <see cref="Decode"/> with the same data.</summary>
    public static (int Width, int Height) ReadHeader(ReadOnlySpan<byte> d)
    {
        if (d.Length < 5 || d[0] != 0x2F) throw SharpFFException.InvalidData("Invalid WebP Lossless signature");
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(d[1..]);
        if (v >> 29 != 0) throw SharpFFException.InvalidData("Invalid WebP Lossless version");
        return ((int)(v & 0x3FFF) + 1, (int)(v >> 14 & 0x3FFF) + 1);
    }

    /// <summary>vp8_lossless_decode_frame; d starts after the header. Returns width * height pixels.</summary>
    public ReadOnlySpan<uint> Decode(ReadOnlySpan<byte> d, int width, int height)
    {
        (_width, _height, _reduced) = (width, height, width);
        var b = new Bits(d);
        int used = 0, n = 0;
        Span<int> transforms = stackalloc int[4];
        while (b.Read(1) != 0)
        {
            int t = b.Take(2);
            if ((used & 1 << t) != 0) throw SharpFFException.InvalidData($"Transform {t} used more than once");
            used |= 1 << t;
            transforms[n++] = t;
            if (t == 0) Blocks(ref b, _predictor);
            else if (t == 1) Blocks(ref b, _color);
            else if (t == 3) ReadPalette(ref b);
        }
        DecodeImage(ref b, _argb, _width, _height, true);
        while (n > 0)
            switch (transforms[--n])
            {
                case 0: Predict(); break;
                case 1: TransformColor(); break;
                case 2:
                    foreach (ref uint p in Active)
                    {
                        uint g = p >> 8 & 0xFF;
                        p = p & 0xFF00FF00 | (p & 0x00FF00FF) + (g << 16 | g) & 0x00FF00FF;
                    }
                    break;
                default: Unpack(); break;
            }
        return _argb.Pixels.AsSpan(0, width * height);
    }

    private Span<uint> Active => _argb.Pixels.AsSpan(0, _reduced * _height);

    private void Blocks(ref Bits b, Image img)
    {
        int bits = b.Read(3) + 2;
        DecodeImage(ref b, img, (_reduced + (1 << bits) - 1) >> bits, (_height + (1 << bits) - 1) >> bits, false);
        img.BlockBits = bits;
    }

    private void ReadPalette(ref Bits b)
    {
        int size = b.Read(8) + 1, bits = size <= 2 ? 3 : size <= 4 ? 2 : size <= 16 ? 1 : 0;
        DecodeImage(ref b, _palette, size, 1, false);
        _palette.BlockBits = bits;
        if (bits > 0) _reduced = (_width + (1 << bits) - 1) >> bits;
        var p = _palette.Pixels;
        for (int i = 1; i < size; i++) p[i] = Add(p[i], p[i - 1]);
    }

    // ---------------------------------------------------------------- prefix codes

    private int ReadCode(ref Bits b, int alphabet)
    {
        if (b.Read(1) != 0) // read_huffman_code_simple
        {
            bool two = b.Take(1) != 0;
            int first = b.Take(1) != 0 ? b.Take(8) : b.Take(1);
            return Simple | first | (two ? Two | b.Take(8) << 12 : 0);
        }
        Span<byte> lengths = _lengths;
        var order = CodeLengthOrder;
        lengths[..19].Clear();
        int codes = 4 + b.Take(4);
        for (int i = 0; i < codes; i++) lengths[order[i]] = (byte)b.Read(3);
        int max = alphabet;
        if (b.Read(1) != 0)
        {
            max = 2 + b.Read(2 + 2 * b.Take(3));
            if (max > alphabet) throw SharpFFException.InvalidData($"max symbol {max} > alphabet size {alphabet}");
        }
        int mark = _tableEnd, table = BuildCode(lengths[..19]);
        int previous = 8, n = 0;
        while (n < alphabet && max-- > 0)
        {
            b.Refill();
            int v = b.Symbol(_tables, table);
            if (v < 0) throw SharpFFException.InvalidData("webp: invalid code length");
            if (v < 16)
            {
                lengths[n++] = (byte)v;
                if (v != 0) previous = v;
                continue;
            }
            int repeat = v == 16 ? 3 + b.Take(2) : v == 17 ? 3 + b.Take(3) : 11 + b.Take(7);
            if (n + repeat > alphabet) throw SharpFFException.InvalidData("webp: code length repeat beyond the alphabet");
            lengths.Slice(n, repeat).Fill((byte)(v == 16 ? previous : 0));
            n += repeat;
        }
        _tableEnd = mark; // the code length code is not needed any more
        return BuildCode(lengths[..n]);
    }

    /// <summary>huff_reader_build_canonical.</summary>
    private int BuildCode(ReadOnlySpan<byte> lengths)
    {
        Span<int> offset = stackalloc int[MaxLength + 2];
        offset.Clear();
        foreach (byte l in lengths) if (l != 0) offset[l + 1]++;
        for (int i = 2; i <= MaxLength + 1; i++) offset[i] += offset[i - 1];
        int count = offset[MaxLength + 1];
        if (count == 0) throw SharpFFException.InvalidData("webp: empty code");
        Span<ushort> symbols = _symbols;
        for (int i = 0; i < lengths.Length; i++) if (lengths[i] != 0) symbols[offset[lengths[i]]++] = (ushort)i;
        if (count == 1) return Simple | symbols[0];

        int longest = lengths[symbols[count - 1]], sub = Math.Max(longest - TableBits, 0), start = _tableEnd;
        Reserve(1 << TableBits);
        uint code = 0; // left aligned in 32 bits
        for (int i = 0; i < count; i++)
        {
            int len = lengths[symbols[i]];
            uint rev = Reverse(code);
            ulong next = (ulong)code + (1UL << (32 - len));
            if (next > 1UL << 32 || code == 0 && i > 0) throw SharpFFException.InvalidData("webp: oversubscribed code");
            if (len <= TableBits)
                for (int k = (int)rev; k < 1 << TableBits; k += 1 << len) _tables[start + k] = symbols[i] << 8 | len;
            else
            {
                int at = start + (int)(rev & ((1 << TableBits) - 1));
                if (_tables[at] == Missing)
                {
                    _tables[at] = _tableEnd << 8 | 0x80 | sub;
                    Reserve(1 << sub);
                }
                int t = _tables[at] >> 8;
                for (int k = (int)(rev >> TableBits); k < 1 << sub; k += 1 << (len - TableBits)) _tables[t + k] = symbols[i] << 8 | len - TableBits;
            }
            code = (uint)next;
        }
        return start;
    }

    private static uint Reverse(uint v)
    {
        v = (v >> 1 & 0x55555555) | (v & 0x55555555) << 1;
        v = (v >> 2 & 0x33333333) | (v & 0x33333333) << 2;
        v = (v >> 4 & 0x0F0F0F0F) | (v & 0x0F0F0F0F) << 4;
        return BinaryPrimitives.ReverseEndianness(v);
    }

    private void Reserve(int n)
    {
        int end = _tableEnd + n;
        if (end > 1 << 23) throw SharpFFException.InvalidData("webp: too many prefix codes"); // offsets have 23 bits
        if (end > _tables.Length) Array.Resize(ref _tables, Math.Max(end, _tables.Length * 2));
        _tables.AsSpan(_tableEnd, n).Fill(Missing);
        _tableEnd = end;
    }

    // ---------------------------------------------------------------- entropy coded image

    /// <summary>decode_entropy_coded_image.</summary>
    private void DecodeImage(ref Bits b, Image img, int w, int h, bool primary)
    {
        int cacheBits = 0;
        if (b.Read(1) != 0)
        {
            cacheBits = b.Take(4);
            if (cacheBits is < 1 or > 11) throw SharpFFException.InvalidData($"invalid color cache bits: {cacheBits}");
        }
        int groups = 1, blockBits = 31;
        if (primary && b.Read(1) != 0)
        {
            Blocks(ref b, _entropy);
            blockBits = _entropy.BlockBits;
            int n = _entropy.Width * ((h + (1 << blockBits) - 1) >> blockBits);
            foreach (ref uint p in _entropy.Pixels.AsSpan(0, n))
            {
                p = p >> 8 & 0xFFFF;
                groups = Math.Max(groups, (int)p + 1);
            }
        }
        _tableEnd = 0;
        if (_groups.Length < groups * CodesPerGroup) _groups = new int[groups * CodesPerGroup];
        for (int i = 0; i < groups * CodesPerGroup; i++)
        {
            if (b.Left < 0) throw SharpFFException.InvalidData("webp: truncated prefix codes");
            _groups[i] = ReadCode(ref b, (i % CodesPerGroup) switch { 0 => 256 + 24 + (cacheBits > 0 ? 1 << cacheBits : 0), 4 => 40, _ => 256 });
        }
        if (b.Left < 0) throw SharpFFException.InvalidData("webp: truncated prefix codes");
        if (primary) _argb.Resize(_width, h); else img.Resize(w, h);
        int width = primary ? _reduced : w;
        _cache.AsSpan(0, 1 << cacheBits).Clear();
        Pixels(ref b, img.Pixels.AsSpan(0, width * h), width, cacheBits, blockBits);
    }

    private void Pixels(ref Bits reader, Span<uint> dst, int width, int cacheBits, int blockBits)
    {
        var b = reader;
        ReadOnlySpan<int> tables = _tables;
        var cache = _cache.AsSpan(0, 1 << cacheBits);
        int pos = 0, x = 0, y = 0, blockMask = (int)((1L << blockBits) - 1), rowGroups = 0;
        Span<int> g = _groups.AsSpan(0, CodesPerGroup);
        while (pos < dst.Length)
        {
            if (b.Left < 0) throw SharpFFException.InvalidData("webp: truncated data");
            if (blockBits < 31 && (x & blockMask) == 0) g = _groups.AsSpan((int)_entropy.Pixels[rowGroups + (x >> blockBits)] * CodesPerGroup, CodesPerGroup);
            b.Refill();
            int v = b.Symbol(tables, g[0]);
            uint p;
            bool cached = false;
            if (v < 256)
            {
                p = (uint)((b.Symbol(tables, g[1]) & 0xFF) << 16 | (v & 0xFF) << 8);
                b.Refill();
                p |= (uint)b.Symbol(tables, g[2]) & 0xFF;
                p |= (uint)b.Symbol(tables, g[3]) << 24;
            }
            else if (v >= 256 + 24)
            {
                p = cache[v - (256 + 24)];
                cached = true; // not stored again: unset entries read as 0, whose own slot is another one
            }
            else
            {
                int length = Prefix(ref b, v - 256);
                b.Refill();
                int code = b.Symbol(tables, g[4]);
                if ((uint)code > 39) throw SharpFFException.InvalidData($"distance prefix code too large: {code}");
                b.Refill();
                int distance = Prefix(ref b, code);
                if (distance > 120) distance -= 120;
                else
                {
                    int o = ShortDistances[distance - 1];
                    distance = Math.Max(1, 8 - (o & 15) + (o >> 4) * width);
                }
                int from = pos - distance;
                if (from < 0) from = (from % width + width) % width; // C clamps the row, not the position
                if (from >= pos) throw SharpFFException.InvalidData("webp: invalid back reference");
                length = Math.Min(length, dst.Length - pos);
                if (pos - from >= length) dst.Slice(from, length).CopyTo(dst[pos..]);
                else for (int i = 0; i < length; i++) dst[pos + i] = dst[from + i];
                if (cacheBits != 0)
                    foreach (uint c in dst.Slice(pos, length)) cache[(int)(0x1E35A7BD * c >> (32 - cacheBits))] = c;
                pos += length;
                x += length;
                if (x >= width)
                {
                    y += x / width;
                    x %= width;
                    if (blockBits < 31) rowGroups = (y >> blockBits) * _entropy.Width;
                }
                if (blockBits < 31 && pos < dst.Length)
                    g = _groups.AsSpan((int)_entropy.Pixels[rowGroups + (x >> blockBits)] * CodesPerGroup, CodesPerGroup);
                continue;
            }
            dst[pos++] = p;
            if (cacheBits != 0 && !cached) cache[(int)(0x1E35A7BD * p >> (32 - cacheBits))] = p;
            if (++x == width)
            {
                x = 0;
                y++;
                if (blockBits < 31) rowGroups = (y >> blockBits) * _entropy.Width;
            }
        }
        reader = b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Prefix(ref Bits b, int code)
    {
        if (code < 4) return code + 1;
        int extra = (code - 2) >> 1;
        return ((2 + (code & 1)) << extra) + b.Take(extra) + 1;
    }

    // ---------------------------------------------------------------- transforms

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Add(uint a, uint b) => (a & 0xFF00FF00) + (b & 0xFF00FF00) & 0xFF00FF00 | (a & 0x00FF00FF) + (b & 0x00FF00FF) & 0x00FF00FF;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Average(uint a, uint b) => ((a ^ b) & 0xFEFEFEFE) / 2 + (a & b);

    private static uint Select(uint l, uint t, uint tl)
    {
        int diff = 0;
        for (int s = 0; s < 32; s += 8)
        {
            int c = (int)(tl >> s & 0xFF);
            diff += Math.Abs((int)(l >> s & 0xFF) - c) - Math.Abs((int)(t >> s & 0xFF) - c);
        }
        return diff <= 0 ? t : l;
    }

    private static uint AddSubtractFull(uint l, uint t, uint tl)
    {
        uint r = 0;
        for (int s = 0; s < 32; s += 8) r |= (uint)MathUtil.ClipUInt8((int)(l >> s & 0xFF) + (int)(t >> s & 0xFF) - (int)(tl >> s & 0xFF)) << s;
        return r;
    }

    private static uint AddSubtractHalf(uint l, uint t, uint tl)
    {
        uint avg = Average(l, t), r = 0;
        for (int s = 0; s < 32; s += 8)
        {
            int d = (int)(avg >> s & 0xFF);
            r |= (uint)MathUtil.ClipUInt8(d + (d - (int)(tl >> s & 0xFF)) / 2) << s;
        }
        return r;
    }

    private void Predict()
    {
        int w = _reduced, bits = _predictor.BlockBits;
        var all = Active;
        all[0] = Add(all[0], 0xFF000000);
        for (int x = 1; x < w; x++) all[x] = Add(all[x], all[x - 1]);
        for (int x = 1, end; x < w; x = end) // C also checks the unused modes of the first row
        {
            end = Math.Min((x >> bits) + 1 << bits, w);
            if ((_predictor.Pixels[x >> bits] >> 8 & 0xFF) > 13) throw SharpFFException.InvalidData("invalid predictor mode");
        }
        for (int y = 1; y < _height; y++)
        {
            var row = all.Slice(y * w, w);
            var top = all.Slice((y - 1) * w, w + 1); // the pixel right of the last one is the first of this row
            row[0] = Add(row[0], top[0]);
            for (int x = 1, end; x < w; x = end)
            {
                end = Math.Min((x >> bits) + 1 << bits, w);
                uint mode = _predictor.Pixels[(y >> bits) * _predictor.Width + (x >> bits)] >> 8 & 0xFF;
                PredictRun(mode, row, top, x, end);
            }
        }
    }

    private static void PredictRun(uint mode, Span<uint> row, ReadOnlySpan<uint> top, int x, int end)
    {
        uint l = row[x - 1];
        row = row[..end];
        top = top[..(end + 1)];
        switch (mode)
        {
            case 0: for (; x < row.Length; x++) row[x] = Add(row[x], 0xFF000000); break;
            case 1: for (; x < row.Length; x++) row[x] = l = Add(row[x], l); break;
            case 2: for (; x < row.Length; x++) row[x] = Add(row[x], top[x]); break;
            case 3: for (; x < row.Length; x++) row[x] = Add(row[x], top[x + 1]); break;
            case 4: for (; x < row.Length; x++) row[x] = Add(row[x], top[x - 1]); break;
            case 5: for (; x < row.Length; x++) row[x] = l = Add(row[x], Average(top[x], Average(l, top[x + 1]))); break;
            case 6: for (; x < row.Length; x++) row[x] = l = Add(row[x], Average(l, top[x - 1])); break;
            case 7: for (; x < row.Length; x++) row[x] = l = Add(row[x], Average(l, top[x])); break;
            case 8: for (; x < row.Length; x++) row[x] = Add(row[x], Average(top[x - 1], top[x])); break;
            case 9: for (; x < row.Length; x++) row[x] = Add(row[x], Average(top[x], top[x + 1])); break;
            case 10: for (; x < row.Length; x++) row[x] = l = Add(row[x], Average(Average(l, top[x - 1]), Average(top[x], top[x + 1]))); break;
            case 11: for (; x < row.Length; x++) row[x] = l = Add(row[x], Select(l, top[x], top[x - 1])); break;
            case 12: for (; x < row.Length; x++) row[x] = l = Add(row[x], AddSubtractFull(l, top[x], top[x - 1])); break;
            case 13: for (; x < row.Length; x++) row[x] = l = Add(row[x], AddSubtractHalf(l, top[x], top[x - 1])); break;
            default: throw SharpFFException.InvalidData($"invalid predictor mode: {mode}");
        }
    }

    private void TransformColor()
    {
        int w = _reduced, bits = _color.BlockBits;
        var all = Active;
        for (int y = 0; y < _height; y++)
        {
            var row = all.Slice(y * w, w);
            for (int x = 0, end; x < w; x = end)
            {
                end = Math.Min((x >> bits) + 1 << bits, w);
                uint c = _color.Pixels[(y >> bits) * _color.Width + (x >> bits)];
                int greenToRed = (sbyte)c, greenToBlue = (sbyte)(c >> 8), redToBlue = (sbyte)(c >> 16);
                foreach (ref uint p in row[x..end])
                {
                    int g = (sbyte)(p >> 8), r = (int)(p >> 16) + (greenToRed * g >> 5) & 0xFF;
                    int blue = (int)p + (greenToBlue * g >> 5) + (redToBlue * (sbyte)r >> 5) & 0xFF;
                    p = p & 0xFF00FF00 | (uint)(r << 16 | blue);
                }
            }
        }
    }

    /// <summary>apply_color_indexing_transform.</summary>
    private void Unpack()
    {
        int size = _palette.Width, shift = _palette.BlockBits, packed = _reduced;
        var pal = _fullPalette.AsSpan(0, 256);
        pal.Clear();
        _palette.Pixels.AsSpan(0, size).CopyTo(pal);
        var all = _argb.Pixels.AsSpan(0, _width * _height);
        if (shift == 0)
        {
            foreach (ref uint p in all) p = pal[(int)(p >> 8 & 0xFF)];
            return;
        }
        int bits = 8 >> shift, mask = (1 << bits) - 1, part = (1 << shift) - 1;
        for (int y = _height - 1; y >= 0; y--) // backwards: the packed rows are shorter
            for (int x = _width - 1; x >= 0; x--)
            {
                uint g = all[y * packed + (x >> shift)] >> 8;
                // the source of the pixels still to come is never behind the destination
                all[y * _width + x] = pal[(int)(g >> ((x & part) * bits)) & mask];
            }
        _reduced = _width;
    }
}
