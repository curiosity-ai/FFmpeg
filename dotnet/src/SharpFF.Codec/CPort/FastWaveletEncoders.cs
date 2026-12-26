// Port of libavcodec/cfhdenc.c, cfhdencdsp.c, vc2enc.c, vc2enc_dwt.c, asvenc.c and pixblockdsp.c (LGPL-2.1-or-later).
// Vectorised replacements of the machine-translated functions (listed in `skip` or `patch` in tools/c2cs/modules_images.py).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.CPort;

/// <summary>PutBitContext as a value for hot loops (big endian).</summary>
internal ref struct FastPut(PutBitContext c)
{
    private readonly Span<byte> _d = c.buf_ptr.A.AsSpan(0, c.buf_end.O);
    private ulong _acc = c.bit_buf;
    private int _p = c.buf_ptr.O, _left = c.bit_left;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(int n, uint v)
    {
        if (n < _left) { _acc = _acc << n | v; _left -= n; }
        else Spill(n, v);
    }

    /// <summary>Up to 44 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutLong(int n, ulong v)
    {
        if (n < _left) { _acc = _acc << n | v; _left -= n; }
        else Spill(n, v);
    }

    private void Spill(int n, ulong v)
    {
        ulong b = _left == 64 ? 0 : _acc << _left;
        b |= v >> (n - _left);
        if (_d.Length - _p >= 8) { BinaryPrimitives.WriteUInt64BigEndian(_d[_p..], b); _p += 8; }
        _left += 64 - n;
        _acc = v;
    }

    public readonly void Store(PutBitContext c) => (c.bit_buf, c.bit_left, c.buf_ptr.O) = (_acc, _left, _p);
}

internal partial class CfhdEnc
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> L(ReadOnlySpan<byte> s) => Vector256.WidenLower(Vector256.Create(Vector128.Create(s[..16]).AsInt16(), default));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void S(Span<byte> d, Vector256<int> v) => Vector256.NarrowWithSaturation(v, v).GetLower().AsByte().CopyTo(d);

    private static ReadOnlySpan<byte> At(PS16 p, long i) => p.A.AsSpan(p.O + (int)i * 2);
    private static short Clip(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    private static void First(PS16 i, long si, PS16 low, PS16 high)
    {
        int a = i[0], b = i[(int)si], c = i[(int)(2 * si)], d = i[(int)(3 * si)], e = i[(int)(4 * si)], f = i[(int)(5 * si)];
        low[0] = Clip(a + b);
        high[0] = Clip((5 * a - 11 * b + 4 * c + 4 * d - e - f + 4) >> 3);
    }

    /// <summary>i is at the last pair of samples.</summary>
    private static void Last(PS16 i, long si, PS16 low, PS16 high)
    {
        int a = i[0], b = i[(int)si], c = i[(int)-si], d = i[(int)(-2 * si)], e = i[(int)(-3 * si)], f = i[(int)(-4 * si)];
        low[0] = Clip(a + b);
        high[0] = Clip((11 * a - 5 * b - 4 * c - 4 * d + e + f + 4) >> 3);
    }

    private static void Middle(PS16 i, long si, PS16 low, PS16 high)
    {
        int a = i[0], b = i[(int)si];
        low[0] = Clip(a + b);
        high[0] = Clip(((-i[(int)(-2 * si)] - i[(int)-si] + i[(int)(2 * si)] + i[(int)(3 * si)] + 4) >> 3) + a - b);
    }

    public void horiz_filter(PS16 input, PS16 low, PS16 high, long in_stride, long low_stride, long high_stride, int width, int height)
    {
        for (int y = 0; y < height; y++, input += (int)in_stride, low += (int)low_stride, high += (int)high_stride)
        {
            First(input, 1, low, high);
            int i = 2;
            // pairs of samples as 32-bit elements: the sum and the difference of a pair
            for (; i + 18 <= width - 2; i += 16)
            {
                var c = Vector256.Create(At(input, i)[..32]).AsInt32(); var p = Vector256.Create(At(input, i - 2)[..32]).AsInt32(); var n = Vector256.Create(At(input, i + 2)[..32]).AsInt32();
                var a = c << 16 >> 16; var b = c >> 16;
                var h = ((((n << 16) >> 16) + (n >> 16) - ((p << 16) >> 16) - (p >> 16) + Vector256.Create(4)) >> 3) + a - b;
                S(low.A.AsSpan(low.O + i), a + b);
                S(high.A.AsSpan(high.O + i), h);
            }
            for (; i < width - 2; i += 2) Middle(input + i, 1, low + (i >> 1), high + (i >> 1));
            Last(input + (width - 2), 1, low + (width - 2 >> 1), high + (width - 2 >> 1));
        }
    }

    public void vert_filter(PS16 input, PS16 low, PS16 high, long in_stride, long low_stride, long high_stride, int width, int height)
    {
        for (int y = 0; y < height; y += 2)
        {
            var src = input + (int)(y * in_stride); var lo = low + (int)((y >> 1) * low_stride); var hi = high + (int)((y >> 1) * high_stride);
            int x = 0;
            if (y == 0) for (; x < width; x++) First(src + x, in_stride, lo + x, hi + x);
            else if (y == height - 2) for (; x < width; x++) Last(src + x, in_stride, lo + x, hi + x);
            else
            {
                int n = width * 2;
                ReadOnlySpan<byte> a = At(src, 0)[..n], b = At(src, in_stride)[..n], c = At(src, -2 * in_stride)[..n], d = At(src, -in_stride)[..n], e = At(src, 2 * in_stride)[..n], f = At(src, 3 * in_stride)[..n];
                Span<byte> l = lo.A.AsSpan(lo.O, n), h = hi.A.AsSpan(hi.O, n);
                for (; x + 8 <= width; x += 8)
                {
                    int o = x * 2;
                    var va = L(a[o..]); var vb = L(b[o..]);
                    S(l[o..], va + vb);
                    S(h[o..], ((L(e[o..]) + L(f[o..]) - L(c[o..]) - L(d[o..]) + Vector256.Create(4)) >> 3) + va - vb);
                }
                for (; x < width; x++) Middle(src + x, in_stride, lo + x, hi + x);
            }
        }
    }

    public void quantize_band(PS16 input, int width, int a_width, int height, uint quantization)
    {
        int factor = (short)((1u << 15) / quantization);
        var vf = Vector256.Create(factor); var lo = Vector256.Create(-1024); var hi = Vector256.Create(1023);
        for (int y = 0; y < height; y++, input += a_width)
        {
            var row = input.A.AsSpan(input.O, width * 2);
            for (; row.Length >= 16; row = row[16..])
            {
                var v = L(row); var sign = v >> 31;
                var p = v * vf + (((Vector256.Create(16384) ^ sign) - sign) & ~Vector256.Equals(v, Vector256<int>.Zero)) - (Vector256.Equals(v, Vector256<int>.Zero) & Vector256.Create(16384));
                S(row, Vector256.Min(Vector256.Max((p + (p >> 31 & Vector256.Create(32767))) >> 15, lo), hi));
            }
            for (; row.Length >= 2; row = row[2..])
            {
                int v = BinaryPrimitives.ReadInt16LittleEndian(row);
                BinaryPrimitives.WriteInt16LittleEndian(row, (short)Math.Clamp((v * factor + (v > 0 ? 16384 : -16384)) / 32768, -1024, 1023));
            }
        }
    }

    private readonly ulong[] _codes = new ulong[2049];
    private bool _haveCodes;

    /// <summary>Size (upper half) and bits of the code for every quantised value + 1024; 0 for those that count as zero.</summary>
    private void MakeCodes(PU16 lut, SPtr<Codebook> cb)
    {
        _haveCodes = true;
        for (int v = -1024; v <= 1024; v++)
        {
            int mag = Math.Abs(v), index = mag > 1023 ? 0 : (v > 0 ? 1 : -1) * lut[mag];
            if (index < 0) index += 512;
            _codes[v + 1024] = index == 0 ? 0 : (ulong)cb[index].size << 32 | cb[index].bits;
        }
    }

    /// <summary>The coefficients of one band, already quantised. Returns the number of zeros at the end that are not written yet.</summary>
    public int put_band(CFHDEncContext s, PutBitContext pb, PS16 data, int width, int stride, int a_width, int height)
    {
        if (!_haveCodes) MakeCodes(s.lut, s.cb);
        Span<ulong> runs = stackalloc ulong[321]; // size, bits, and the length of the run
        for (int i = 0; i < runs.Length; i++) { var r = s.rb[i]; runs[i] = (ulong)r.run << 40 | (ulong)r.size << 32 | r.bits; }
        ReadOnlySpan<ulong> codes = _codes;
        var w = new FastPut(pb);
        int count = 0;
        for (int y = 0; y < height; y++, data += a_width, count += stride - width)
        {
            ReadOnlySpan<byte> row = data.A.AsSpan(data.O, width * 2);
            while (row.Length >= 2)
            {
                if (row.Length >= 32)
                {
                    uint zero = Vector256.Equals(Vector256.Create(row[..32]).AsInt16(), Vector256<short>.Zero).ExtractMostSignificantBits();
                    int skip = BitOperations.TrailingZeroCount(~zero);
                    if (skip >= 16) { count += 16; row = row[32..]; continue; }
                    count += skip;
                    row = row[(skip * 2)..];
                }
                ulong c = codes[BinaryPrimitives.ReadInt16LittleEndian(row) + 1024];
                row = row[2..];
                if (c == 0) { count++; continue; }
                while (count > 0)
                {
                    ulong r = runs[Math.Min(320, count)];
                    w.Put((byte)(r >> 32), (uint)r);
                    count -= (int)(r >> 40);
                }
                count = 0;
                w.Put((int)(c >> 32), (uint)c);
            }
        }
        w.Store(pb);
        return count;
    }
}

internal partial class Vc2Enc
{
    // ---- coefficients ----

    /// <summary>Length (upper half) and bits of small values, without the sign.</summary>
    private static readonly ulong[] s_golomb = MakeGolomb();

    private static ulong[] MakeGolomb()
    {
        var t = new ulong[1024];
        for (uint i = 0; i < t.Length; i++) t[i] = Golomb(i);
        return t;
    }

    /// <summary>The interleaved exp-Golomb code: for every bit of value + 1 below the first a 0 and the bit, then a 1.</summary>
    private static ulong Golomb(uint value)
    {
        uint v = value + 1;
        int n = BitOperations.Log2(v);
        ulong bits = 0;
        for (int i = n - 1; i >= 0; i--) bits = bits << 2 | v >> i & 1;
        return (ulong)(2 * n + 1) << 32 | bits << 1 | 1;
    }

    private readonly SliceBounds _bounds = new();

    /// <summary>The returned object is valid until the next call.</summary>
    public SliceBounds get_slice_bounds(VC2EncContext s, SubBand b, int sx, int sy)
    {
        var r = _bounds;
        (r.left, r.right) = ((int)(b.width * (long)sx / s.num_x), (int)(b.width * (long)(sx + 1) / s.num_x));
        (r.top, r.bottom) = ((int)(b.height * (long)sy / s.num_y), (int)(b.height * (long)(sy + 1) / s.num_y));
        return r;
    }

    /// <summary>
    /// The quantiser (|c| * mul + add) >> shift with floating point numbers: mul has 34 bits, so for |c| below this limit all numbers before the
    /// final rounding are exact. Coefficients of any real picture are.
    /// </summary>
    private const int ExactLimit = 1 << 18;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> Quantize(Vector128<int> magnitude, Vector256<double> mul, Vector256<double> add) =>
        Vector256.Floor(Vector256.ConvertToDouble(Widen(magnitude)) * mul + add);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<long> Widen(Vector128<int> v) => Vector256.WidenLower(Vector256.Create(v, v));

    public void encode_subband(VC2EncContext s, PutBitContext pb, SubBand b, SliceBounds bounds, int quant)
    {
        int w = bounds.right - bounds.left, h = bounds.bottom - bounds.top;
        if (w <= 0 || h <= 0) return;
        ulong mul = (ulong)s.qmagic_lut[quant * 2] << 2, add = s.qmagic_lut[quant * 2 + 1];
        int shift = qscale_len_tab[quant];
        var put = new FastPut(pb);
        var table = s_golomb.AsSpan(0, 1024);
        var p = b.buf + (int)(bounds.top * b.stride + bounds.left);
        for (; h > 0; h--, p += (int)b.stride)
        {
            var row = p.A.AsSpan(p.O, w * 4);
            for (; row.Length >= 8; row = row[8..])
            {
                int c0 = BinaryPrimitives.ReadInt32LittleEndian(row), c1 = BinaryPrimitives.ReadInt32LittleEndian(row[4..]);
                uint a0 = (uint)((mul * (ulong)Math.Abs((long)c0) + add) >> shift), a1 = (uint)((mul * (ulong)Math.Abs((long)c1) + add) >> shift);
                if ((a0 | a1) < (uint)table.Length)
                {
                    // Both codes at once; a zero has no sign
                    ulong g0 = table[(int)a0], g1 = table[(int)a1];
                    int s0 = a0 != 0 ? 1 : 0, s1 = a1 != 0 ? 1 : 0, n1 = (int)(g1 >> 32) + s1;
                    ulong v0 = (uint)g0 << s0 | ((uint)c0 >> 31 & (uint)s0), v1 = (uint)g1 << s1 | ((uint)c1 >> 31 & (uint)s1);
                    put.PutLong((int)(g0 >> 32) + s0 + n1, v0 << n1 | v1);
                    continue;
                }
                PutOne(ref put, a0, (uint)c0 >> 31);
                PutOne(ref put, a1, (uint)c1 >> 31);
            }
            if (row.Length >= 4)
            {
                int c = BinaryPrimitives.ReadInt32LittleEndian(row);
                PutOne(ref put, (uint)((mul * (ulong)Math.Abs((long)c) + add) >> shift), (uint)c >> 31);
            }
        }
        put.Store(pb);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PutOne(ref FastPut put, uint a, uint sign)
    {
        if (a == 0) put.Put(1, 1);
        else if (a < (uint)s_golomb.Length) { ulong g = s_golomb[(int)a]; put.Put((int)(g >> 32) + 1, (uint)g << 1 | sign); }
        else PutLarge(ref put, a, sign);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PutLarge(ref FastPut put, uint a, uint sign)
    {
        uint v = a + 1;
        for (int i = BitOperations.Log2(v) - 1; i >= 0; i--) put.Put(2, v >> i & 1);
        put.Put(2, 2 | sign);
    }

    /// <summary>The number of bits that encode_subband writes.</summary>
    public int count_subband(VC2EncContext s, SubBand b, SliceBounds bounds, int quant)
    {
        int w = bounds.right - bounds.left, h = bounds.bottom - bounds.top, bits = 0;
        if (w <= 0 || h <= 0) return 0;
        ulong mul = (ulong)s.qmagic_lut[quant * 2] << 2, add = s.qmagic_lut[quant * 2 + 1];
        int shift = qscale_len_tab[quant];
        var p = b.buf + (int)(bounds.top * b.stride + bounds.left);
        if (w >= 4)
        {
            // Vectors for a multiple of 4 columns, then the rest
            int columns = w & ~3;
            if (CountVectors(p, (int)b.stride, columns, h, Math.ScaleB((double)mul, -shift), Math.ScaleB((double)add, -shift), out bits))
            {
                p += columns;
                w -= columns;
            }
        }
        if (w == 0) return bits;
        for (; h > 0; h--, p += (int)b.stride)
        {
            var row = p.A.AsSpan(p.O, w * 4);
            for (; row.Length >= 4; row = row[4..])
            {
                uint a = (uint)((mul * (ulong)Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(row)) + add) >> shift);
                bits += 2 * BitOperations.Log2(a + 1 | 1) + 1 + (a != 0 ? 1 : 0);
            }
        }
        return bits;
    }

    /// <summary>
    /// A code has 1 bit, 2 more for each bit of value + 1 below the first, and the sign if the value is not 0. The number of bits is in the
    /// exponent of a floating point number. Returns false if there are too large coefficients.
    /// </summary>
    private static bool CountVectors(PS32 p, int stride, int columns, int rows, double mul, double add, out int bits)
    {
        Vector256<double> vm = Vector256.Create(mul), va = Vector256.Create(add), one = Vector256.Create(1.0);
        var zero = Vector256.Create(1023L); // the exponent of 1
        Vector256<long> length = default, signs = default;
        Vector128<int> large = default;
        for (int y = 0; y < rows; y++)
        {
            ReadOnlySpan<byte> row = p.A.AsSpan(p.O + 4 * y * stride, 4 * columns);
            for (; row.Length >= 16; row = row[16..])
            {
                var c = Vector128.Abs(Vector128.Create(row[..16]).AsInt32());
                large |= c;
                var exponent = (Quantize(c, vm, va) + one).AsInt64() >>> 52;
                length += exponent;
                signs -= Vector256.GreaterThan(exponent, zero);
            }
        }
        int n = columns * rows;
        bits = n + 2 * ((int)Vector256.Sum(length) - 1023 * n) + (int)Vector256.Sum(signs);
        if (!Vector128.LessThanAll(large.AsUInt32(), Vector128.Create((uint)ExactLimit)))
        {
            bits = 0;
            return false;
        }
        return true;
    }

    // ---- wavelets ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> I(ReadOnlySpan<byte> s, int o) => Vector256.Create(s.Slice(o, 32)).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int R(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt32LittleEndian(s[o..]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void W(Span<byte> d, int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(d[o..], v);

    /// <summary>d -= (9 * (a + b) - c - e + 8) >> 4</summary>
    private static void Lift97(Span<byte> d, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> e)
    {
        int o = 0;
        for (; o + 32 <= d.Length; o += 32)
        {
            var t = I(a, o) + I(b, o);
            (I(d, o) - (((t << 3) + t - I(c, o) - I(e, o) + Vector256.Create(8)) >> 4)).AsByte().CopyTo(d[o..]);
        }
        for (; o < d.Length; o += 4) W(d, o, R(d, o) - ((9 * (R(a, o) + R(b, o)) - R(c, o) - R(e, o) + 8) >> 4));
    }

    /// <summary>d -= (ka * a + kb * b - c + 8) >> 4, at the borders</summary>
    private static void Lift97Border(Span<byte> d, ReadOnlySpan<byte> a, int ka, ReadOnlySpan<byte> b, int kb, ReadOnlySpan<byte> c)
    {
        int o = 0;
        for (; o + 32 <= d.Length; o += 32) (I(d, o) - ((I(a, o) * ka + I(b, o) * kb - I(c, o) + Vector256.Create(8)) >> 4)).AsByte().CopyTo(d[o..]);
        for (; o < d.Length; o += 4) W(d, o, R(d, o) - ((ka * R(a, o) + kb * R(b, o) - R(c, o) + 8) >> 4));
    }

    /// <summary>d -= (a + b + 1) >> 1</summary>
    private static void Lift53(Span<byte> d, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int o = 0;
        for (; o + 32 <= d.Length; o += 32) (I(d, o) - ((I(a, o) + I(b, o) + Vector256<int>.One) >> 1)).AsByte().CopyTo(d[o..]);
        for (; o < d.Length; o += 4) W(d, o, R(d, o) - ((R(a, o) + R(b, o) + 1) >> 1));
    }

    /// <summary>d += (a + b + 2) >> 2</summary>
    private static void Update(Span<byte> d, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int o = 0;
        for (; o + 32 <= d.Length; o += 32) (I(d, o) + ((I(a, o) + I(b, o) + Vector256.Create(2)) >> 2)).AsByte().CopyTo(d[o..]);
        for (; o < d.Length; o += 4) W(d, o, R(d, o) + ((R(a, o) + R(b, o) + 2) >> 2));
    }

    /// <summary>One row: doubled, split into even and odd samples (each w long), and transformed.</summary>
    private static void Row(ReadOnlySpan<byte> src, Span<byte> dst, int w, bool five)
    {
        int n = w * 4, o = 0;
        Span<byte> e = dst[..n], d = dst.Slice(n, n);
        for (; o + 32 <= n; o += 32)
        {
            var a = Vector256.Shuffle(I(src, 2 * o) << 1, Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7)); var b = Vector256.Shuffle(I(src, 2 * o + 32) << 1, Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7));
            Vector256.Create(a.GetLower(), b.GetLower()).AsByte().CopyTo(e[o..]);
            Vector256.Create(a.GetUpper(), b.GetUpper()).AsByte().CopyTo(d[o..]);
        }
        for (; o < n; o += 4) { W(e, o, R(src, 2 * o) * 2); W(d, o, R(src, 2 * o + 4) * 2); }
        int last = n - 4;
        if (five)
        {
            Lift53(d[..last], e, e[4..]);
            W(d, last, R(d, last) - ((2 * R(e, last) + 1) >> 1));
        }
        else
        {
            W(d, 0, R(d, 0) - ((8 * R(e, 0) + 9 * R(e, 4) - R(e, 8) + 8) >> 4));
            Lift97(d[4..(n - 8)], e[4..], e[8..], e[12..], e);
            W(d, last, R(d, last) - ((17 * R(e, last) - R(e, last - 4) + 8) >> 4));
            W(d, last - 4, R(d, last - 4) - ((8 * R(e, last) + 9 * R(e, last - 4) - R(e, last - 8) + 8) >> 4));
        }
        W(e, 0, R(e, 0) + ((2 * R(d, 0) + 2) >> 2));
        Update(e[4..], d, d[4..]);
    }

    private static void Transform(VC2TransformContext t, PS32 data, long stride, int width, int height, bool five)
    {
        int n = width * 8, step = (int)stride * 4, done = 0;
        var syn = t.buffer.A.AsSpan(t.buffer.O, n * 2 * height);
        var pic = data.A.AsSpan(data.O);
        for (int y = 0; y < height; y++)
        {
            for (int need = Math.Min(2 * height, 2 * y + 6); done < need; done++) Row(pic.Slice(done * step, n), syn.Slice(done * n, n), width, five);
            var e = syn.Slice(2 * y * n, n); var d = syn.Slice((2 * y + 1) * n, n);
            if (five) Lift53(d, e, y < height - 1 ? syn.Slice((2 * y + 2) * n, n) : e);
            else if (y == 0) Lift97Border(d, e, 8, syn.Slice(2 * n, n), 9, syn.Slice(4 * n, n));
            else if (y == height - 1) Lift97Border(d, e, 17, e, 0, syn.Slice((2 * y - 2) * n, n));
            else if (y == height - 2) Lift97Border(d, syn.Slice((2 * y + 2) * n, n), 8, e, 9, syn.Slice((2 * y - 2) * n, n));
            else Lift97(d, e, syn.Slice((2 * y + 2) * n, n), syn.Slice((2 * y - 2) * n, n), syn.Slice((2 * y + 4) * n, n));
            // the even rows: one behind, their original values were needed until now
            if (y > 0) Update(syn.Slice((2 * y - 2) * n, n), syn.Slice((y > 1 ? 2 * y - 3 : 1) * n, n), syn.Slice((2 * y - 1) * n, n));
        }
        Update(syn.Slice((2 * height - 2) * n, n), syn.Slice((2 * height - 3) * n, n), syn.Slice((2 * height - 1) * n, n));
        for (int y = 0; y < height; y++)
        {
            syn.Slice(2 * y * n, n).CopyTo(pic[(y * step)..]);
            syn.Slice((2 * y + 1) * n, n).CopyTo(pic[((height + y) * step)..]);
        }
    }

    // C reads behind bands smaller than 4x4, where the coefficients of the next larger band remain: both need the layout of the C code.

    public void vc2_subband_dwt_97(VC2TransformContext t, PS32 data, long stride, int width, int height)
    {
        if (width < 8 || height < 8) vc2_subband_dwt_97_small(t, data, stride, width, height);
        else Transform(t, data, stride, width, height, false);
    }

    public void vc2_subband_dwt_53(VC2TransformContext t, PS32 data, long stride, int width, int height)
    {
        if (width < 8 || height < 8) vc2_subband_dwt_53_small(t, data, stride, width, height);
        else Transform(t, data, stride, width, height, true);
    }
}

internal partial class AsvEnc
{
    /// <summary>The FDCT that C uses on x86; its results differ from the C versions.</summary>
    public static void fdct_sse2(PS16 block)
    {
        Span<short> b = stackalloc short[64];
        var s = block.A.AsSpan(block.O, 128);
        for (int i = 0; i < 64; i += 16) Vector256.Create(s.Slice(i * 2, 32)).AsInt16().CopyTo(b[i..]);
        SharpFF.Codec.Dsp.FdctSse2.Transform(b);
        for (int i = 0; i < 64; i += 16) Vector256.Create<short>(b.Slice(i, 16)).AsByte().CopyTo(s[(i * 2)..]);
    }

    public void get_pixels_8_c(PS16 block, PU8 pixels, long stride)
    {
        var d = block.A.AsSpan(block.O, 128);
        for (int y = 0; y < 8; y++, d = d[16..], pixels += (int)stride)
            Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(pixels.A.AsSpan(pixels.O, 8))).AsByte()).AsByte().CopyTo(d);
    }

    /// <summary>r = (block * matrix + 0x8000) >> 16. Returns a bit for each result that is not 0.</summary>
    private static ulong Quantise(PS16 block, PS32 matrix, Span<int> r)
    {
        ReadOnlySpan<byte> b = block.A.AsSpan(block.O, 128), m = matrix.A.AsSpan(matrix.O, 256);
        ulong mask = 0;
        for (int i = 0; i < 64; i += 8)
        {
            var c = Vector256.WidenLower(Vector256.Create(Vector128.Create(b.Slice(i * 2, 16)).AsInt16(), default));
            var v = (c * Vector256.Create(m.Slice(i * 4, 32)).AsInt32() + Vector256.Create(1 << 15)) >> 16;
            v.CopyTo(r[i..]);
            mask |= (ulong)(byte)~Vector256.Equals(v, Vector256<int>.Zero).ExtractMostSignificantBits() << i;
        }
        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pattern(ulong mask, int index)
    {
        uint m = (uint)(mask >> index);
        return (int)((m & 1) << 3 | (m >> 8 & 1) << 2 | m & 2 | m >> 9 & 1);
    }

    public void asv1_encode_block(ASVEncContext a, PS16 block)
    {
        Span<int> r = stackalloc int[64];
        var w = new FastPut(a.pb);
        w.Put(8, (uint)((block.V + 32) >> 6) & 255);
        block.V = 0;
        ulong mask = Quantise(block, a.q_intra_matrix, r);
        int skipped = 0; uint skip = 0;
        for (int i = 0; i < 10; i++)
        {
            int index = ff_asv_scantab[4 * i], ccp = Pattern(mask, index);
            if (ccp == 0) { skipped += 2; skip = skip << 2 | 2; continue; }
            int n = ff_asv_ccp_tab[ccp * 2 + 1];
            w.Put(skipped + n, skip << n | ff_asv_ccp_tab[ccp * 2]);
            (skipped, skip) = (0, 0);
            if ((ccp & 8) != 0) Level(ref w, r[index]);
            if ((ccp & 4) != 0) Level(ref w, r[index + 8]);
            if ((ccp & 2) != 0) Level(ref w, r[index + 1]);
            if ((ccp & 1) != 0) Level(ref w, r[index + 9]);
        }
        w.Put(5, 15);
        w.Store(a.pb);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Level(ref FastPut w, int level)
    {
        uint index = (uint)(short)level + 3;
        if (index <= 6) w.Put(ff_asv_level_tab[(int)index * 2 + 1], ff_asv_level_tab[(int)index * 2]);
        else w.Put(11, (uint)level & 255);
    }

    public void asv2_encode_block(ASVEncContext a, PS16 block)
    {
        Span<int> r = stackalloc int[64];
        int dc = (block.V + 32) >> 6;
        block.V = 0;
        ulong mask = Quantise(block, a.q_intra_matrix, r);
        int count = 15;
        while (count > 0 && Pattern(mask, ff_asv_scantab[4 * count]) == 0) count--;
        put_bits_le(a.pb, 12, (uint)(count | dc << 4));
        for (int i = 0; i <= count; i++)
        {
            int index = ff_asv_scantab[4 * i], ccp = Pattern(mask, index);
            var t = i != 0 ? ff_asv_ac_ccp_tab : ff_asv_dc_ccp_tab;
            put_bits_le(a.pb, t[ccp * 2 + 1], t[ccp * 2]);
            if (ccp == 0) continue;
            if ((ccp & 8) != 0) asv2_put_level(a, a.pb, (short)r[index]);
            if ((ccp & 4) != 0) asv2_put_level(a, a.pb, (short)r[index + 8]);
            if ((ccp & 2) != 0) asv2_put_level(a, a.pb, (short)r[index + 1]);
            if ((ccp & 1) != 0) asv2_put_level(a, a.pb, (short)r[index + 9]);
        }
    }
}
