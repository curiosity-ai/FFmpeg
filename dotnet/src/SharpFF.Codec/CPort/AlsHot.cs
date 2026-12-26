// Port of libavcodec/alsdec.c, bgmc.c, libavutil/softfloat_ieee754.h: their inner loops (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.CPort;

internal partial class Als
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SoftFloat_IEEE754 av_normalize_sf_ieee754(SoftFloat_IEEE754 sf)
    {
        int n = Math.Max(40 - BitOperations.LeadingZeroCount(sf.mant), 0);
        sf.exp += n;
        sf.mant = sf.mant >> n & 0x7fffff;
        return sf;
    }

    /// <summary>Codes are stored least significant bit first.</summary>
    private static int input_code(GetBitContext gb, int len)
    {
        uint v = get_bits(gb, len), r = 0;
        for (int i = 0; i < len; i++, v >>= 1) r = r << 1 | v & 1;
        return (int)r;
    }

    /// <summary>The bytes of the packet from which 8 can be read at every bit position below 8 * length - 64.</summary>
    private static ReadOnlySpan<byte> Data(GetBitContext gb) => gb.buffer.A.AsSpan(gb.buffer.O, Math.Max(gb.size_in_bits, 0) >> 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Peek(ReadOnlySpan<byte> data, int position) => BinaryPrimitives.ReadUInt64BigEndian(data.Slice(position >> 3, 8)) << (position & 7);

    /// <summary>decode_rice for n values.</summary>
    private void c2cs_als_residuals(GetBitContext gb, PS32 dst, uint n, uint k)
    {
        var o = dst.Ints32(0, (int)n);
        var data = Data(gb);
        int position = gb.index, safe = 8 * data.Length - 64, low = Math.Max((int)k - 1, 0);
        for (; o.Length >= 4; o = o[4..])
        {
            ulong bits = position <= safe ? Peek(data, position) : 0;
            int ones = BitOperations.LeadingZeroCount(~bits), length = ones + (k != 0 ? 2 : 1) + low;
            int value;
            if (position <= safe && length <= 57)
            {
                position += length;
                bits <<= ones + 1;
                if (k != 0)
                {
                    // the sign, then the low bits
                    int positive = (int)(bits >> 63);
                    value = ones << low | (int)((bits << 1) >> 1 >> 63 - low);
                    value ^= positive - 1;
                }
                else value = ones >> 1 ^ -(ones & 1);
            }
            else
            {
                gb.index = position;
                value = decode_rice(gb, k);
                position = gb.index;
            }
            BinaryPrimitives.WriteInt32LittleEndian(o, value);
        }
        gb.index = position;
    }

    /// <summary>The middle of the values of the arithmetic decoder.</summary>
    private const int Half = 1 << VALUE_BITS - 1;

    /// <summary>
    /// Read and decode a block of Gilbert-Moore coded symbols. C renormalises the interval bit by bit; here first all bits that
    /// low and high have in common leave at once, then all in which the interval straddles the middle.
    /// </summary>
    private void ff_bgmc_decode(GetBitContext gb, uint num, PS32 dst, int delta, uint sx, ref uint h, ref uint l, ref uint v, PU8 cf_lut, PS32 cf_lut_status)
    {
        var lutPtr = bgmc_lut_getp(cf_lut, cf_lut_status, delta);
        ReadOnlySpan<byte> lut = lutPtr.A.AsSpan(lutPtr.O + (int)sx * LUT_SIZE, LUT_SIZE);
        var tablePtr = cf_table[(int)sx];
        ReadOnlySpan<byte> table = tablePtr.A.AsSpan(tablePtr.O);
        var o = dst.Ints32(0, (int)num);
        var data = Data(gb);
        int position = gb.index, safe = 8 * data.Length - 64;
        uint high = h, low = l, value = v;
        for (; o.Length >= 4; o = o[4..])
        {
            uint range = high - low + 1, target = ((value - low + 1 << FREQ_BITS) - 1) / range;
            int symbol = lut[(int)(target >> FREQ_BITS - LUT_BITS)] << delta;
            uint upper, lower = Frequency(table, symbol);
            if (lower > target)
                do lower = Frequency(table, symbol += 1 << delta);
                while (lower > target);
            symbol = (symbol >> delta) - 1;
            upper = Frequency(table, symbol << delta);
            high = low + (range * upper - (1u << FREQ_BITS) >> FREQ_BITS);
            low += range * lower >> FREQ_BITS;
            BinaryPrimitives.WriteInt32LittleEndian(o, symbol);

            int same = BitOperations.LeadingZeroCount(low ^ high) - (32 - VALUE_BITS);
            uint a = low << same, b = ~(~high << same);
            // Below the top bit: ones of low above zeros of high
            int straddling = BitOperations.LeadingZeroCount(~(a & ~b) << 33 - VALUE_BITS), n = same + straddling;
            if (n == 0) continue;
            uint more;
            if (position <= safe)
            {
                more = (uint)(Peek(data, position) >> 64 - n);
                position += n;
            }
            else
            {
                gb.index = position;
                more = 0;
                for (int i = 0; i < n; i++) more = more << 1 | get_bits1(gb);
                position = gb.index;
            }
            low = a << straddling & Half - 1;
            high = ~(~b << straddling) & Half - 1 | Half;
            value = (value << n | more) - ((1u << straddling) - 1) * Half & TOP_VALUE;
        }
        gb.index = position;
        (h, l, v) = (high, low, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Frequency(ReadOnlySpan<byte> table, int i) => BinaryPrimitives.ReadUInt16LittleEndian(table.Slice(2 * i, 2));

    /// <summary>Linear prediction of p up to end; coef points behind the reversed coefficients.</summary>
    private static void c2cs_als_lpc(PS32 p, PS32 end, PS32 coef, int order)
    {
        int n = (end.O - p.O) / 4;
        if (n <= 0) return;
        Span<byte> s = p.Ints32(-order, order + n), c = coef.Ints32(-order, order);
        if (Avx2.IsSupported && order >= 8 && n >= 4)
        {
            int done = PredictFours(s, c, order);
            s = s[(4 * done)..];
            n -= done;
        }
        for (; n > 0; n--, s = s[4..])
        {
            long y = 1 << 19;
            for (int j = 0; j < order; j++) y += (long)c.I(j) * s.I(j);
            s.Set(order, s.I(order) - (int)(y >> 20));
        }
    }

    /// <summary>Four samples at a time: first what older samples add to all of them, then their effect on each other. Returns their number.</summary>
    private static int PredictFours(Span<byte> s, Span<byte> c, int order)
    {
        long c1 = c.I(order - 1), c2 = c.I(order - 2), c3 = c.I(order - 3);
        Vector256<int> c4 = Taps(c, order, 4), c5 = Taps(c, order, 5), c6 = Taps(c, order, 6), c7 = Taps(c, order, 7);
        // The last samples stay in registers: a load across two stores would have to wait for both
        Vector128<int> before = s.V128(order - 8), last = s.V128(order - 4);
        long x1 = s.I(order - 1), x2 = s.I(order - 2), x3 = s.I(order - 3);
        int count = s.Length / 4 - order & ~3;
        for (int i = 0; i < count; i += 4)
        {
            var w = s.Slice(4 * i, 4 * order + 16);
            var sum = Vector256.Create(1L << 19);
            for (int j = 0; j < order - 7; j++) sum += Avx2.Multiply(Vector256.Create(c.I(j)), Avx2.ConvertToVector256Int64(w.V128(j)).AsInt32());
            sum += Avx2.Multiply(c7, Avx2.ConvertToVector256Int64(Ssse3.AlignRight(last, before, 4)).AsInt32());
            sum += Avx2.Multiply(c6, Avx2.ConvertToVector256Int64(Ssse3.AlignRight(last, before, 8)).AsInt32());
            sum += Avx2.Multiply(c5, Avx2.ConvertToVector256Int64(Ssse3.AlignRight(last, before, 12)).AsInt32());
            sum += Avx2.Multiply(c4, Avx2.ConvertToVector256Int64(last).AsInt32());

            Vector128<long> sum01 = sum.GetLower(), sum23 = sum.GetUpper();
            int y0 = w.I(order) - (int)(sum01.ToScalar() + c1 * x1 + c2 * x2 + c3 * x3 >> 20);
            int y1 = w.I(order + 1) - (int)(sum01.GetElement(1) + c2 * x1 + c3 * x2 + c1 * y0 >> 20);
            int y2 = w.I(order + 2) - (int)(sum23.ToScalar() + c3 * x1 + c2 * y0 + c1 * y1 >> 20);
            int y3 = w.I(order + 3) - (int)(sum23.GetElement(1) + c3 * y0 + c2 * y1 + c1 * y2 >> 20);
            (x3, x2, x1) = (y1, y2, y3);
            before = last;
            last = Vector128.Create(y0, y1, y2, y3);
            last.AsByte().CopyTo(w[(4 * order)..]);
        }
        return count;
    }

    private static Vector256<int> Taps(Span<byte> c, int order, int lag) => Vector256.Create(c.I(order - lag));

    /// <summary>
    /// The last loop of read_diff_float_data: integer samples and differences of the mantissas to floats. The division by 2^23 in
    /// software floating point is a change of the exponent.
    /// </summary>
    private void c2cs_als_floats(PS32 samples, PS32 mantissas, int n, SoftFloat_IEEE754 factor, uint highest_byte, uint partA_flag, int shift)
    {
        var s = samples.Ints32(0, n);
        var m = mantissas.Ints32(0, n);
        bool scaled = av_cmp_sf_ieee754(factor, FLOAT_1) == 0;
        for (; s.Length >= 4 && m.Length >= 4; s = s[4..], m = m[4..])
        {
            int v = BinaryPrimitives.ReadInt32LittleEndian(s), difference = BinaryPrimitives.ReadInt32LittleEndian(m);
            if (v == 0)
            {
                if (partA_flag != 0) BinaryPrimitives.WriteInt32LittleEndian(s, difference);
                continue;
            }
            ulong size = (ulong)Math.Abs((long)v);
            int log = BitOperations.Log2(size), sign = v >>> 31, exponent = log - 23;
            uint mantissa = (uint)(size << 23 >> log);
            if (scaled)
            {
                var f = multiply(factor, new SoftFloat_IEEE754 { sign = sign, exp = exponent, mant = mantissa & 0x7fffff });
                (sign, exponent, mantissa) = (f.sign, f.exp, (uint)f.mant | 0x800000);
            }
            if (highest_byte != 0) mantissa += (uint)difference;
            int over = Math.Max(8 - BitOperations.LeadingZeroCount(mantissa), 0);
            exponent += over;
            mantissa >>= over;
            if (mantissa != 0) exponent += shift - 127;
            BinaryPrimitives.WriteInt32LittleEndian(s, sign << 31 | exponent + 127 << 23 | (int)(mantissa & 0x7fffff));
        }
    }
}
