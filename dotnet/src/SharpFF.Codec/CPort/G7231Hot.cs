// Port of libavcodec/g723_1enc.c, g723_1.c, celp_math.c: their inner loops (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

/// <summary>Access to the 16-bit integers behind a C pointer.</summary>
internal static class Shorts
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Span<byte> Shorts16(this PS16 p, int n) => p.A.AsSpan(p.O, 2 * n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int S(this ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadInt16LittleEndian(s.Slice(2 * i, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetS(this Span<byte> s, int i, int v) => BinaryPrimitives.WriteInt16LittleEndian(s.Slice(2 * i, 2), (short)v);
    /// <summary>16 values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Load(ReadOnlySpan<byte> s, int i) => Vector256.Create(s.Slice(2 * i, 32)).AsInt16();
    /// <summary>8 values as integers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> LoadInts(ReadOnlySpan<byte> s, int i)
    {
        var v = Vector128.Create(s.Slice(2 * i, 16)).AsInt16();
        return Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));
    }

    private static ReadOnlySpan<short> LastLanes => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1];

    /// <summary>The last 16 of n values with 0 for those that a loop over whole vectors has seen.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rest(ReadOnlySpan<byte> s, int n) => Load(s, n - 16) & Vector256.Create(LastLanes.Slice(n & 15, 16));

    /// <summary>
    /// The sum of the products, and whether that of their absolute values is certainly below limit, so that no part of the sum in any
    /// order leaves the range of -limit to limit. Without that the sum may be wrong.
    /// </summary>
    public static bool TryDot(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int n, uint limit, out int sum)
    {
        var products = Vector256<int>.Zero;
        var sizes = Vector256<uint>.Zero;
        for (int i = 0; i <= n - 16; i += 16) Add(Load(a, i), Load(b, i), ref products, ref sizes);
        if ((n & 15) != 0)
        {
            if (n >= 16) Add(Rest(a, n), Rest(b, n), ref products, ref sizes);
            else
            {
                Vector256<short> x = default, y = default;
                for (int i = 0; i < n; i++)
                {
                    x = x.WithElement(i, BinaryPrimitives.ReadInt16LittleEndian(a.Slice(2 * i, 2)));
                    y = y.WithElement(i, BinaryPrimitives.ReadInt16LittleEndian(b.Slice(2 * i, 2)));
                }
                Add(x, y, ref products, ref sizes);
            }
        }
        sum = Vector256.Sum(products);
        // -32768 counts as 32767 and the sizes lose their lowest bits: 2^24 is more than enough for that
        return Vector256.Sum(sizes) < limit - (1 << 24) >> 6;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Vector256<short> x, Vector256<short> y, ref Vector256<int> products, ref Vector256<uint> sizes)
    {
        products += Simd.MulAddPairs(x, y);
        sizes += Simd.MulAddPairs(Size(x), Size(y)).AsUInt32() >>> 6;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Size(Vector256<short> v) => Vector256.Min(Vector256.Abs(v).AsUInt16(), Vector256.Create((ushort)32767)).AsInt16();
}

internal partial class CelpBase
{
    public long ff_dot_product(PS16 a, PS16 b, int length)
    {
        if (length <= 0) return 0;
        ReadOnlySpan<byte> x = a.Shorts16(length), y = b.Shorts16(length);
        if (length >= 16 && Shorts.TryDot(x, y, length, int.MaxValue, out int sum)) return sum;
        long s = 0;
        for (; x.Length >= 2 && y.Length >= 2; x = x[2..], y = y[2..]) s += BinaryPrimitives.ReadInt16LittleEndian(x) * BinaryPrimitives.ReadInt16LittleEndian(y);
        return s;
    }
}

/// <summary>
/// The C code saturates every step of its sums. Here vectors add in another order after a check that no partial sum can reach the
/// limits; the few sums that might take the loop of the C code.
/// </summary>
internal partial class G7231
{
    private const int Length = 60; // SUBFRAME_LEN

    /// <summary>The impulse response behind zeros, to convolve without looking at its start, and in front of some more.</summary>
    private readonly byte[] _padded = new byte[2 * (64 + 80)];
    private readonly PS16 _impulse = PS16.New(Length), _filtered = PS16.New(Length), _autocorr = PS16.New(Length);
    private readonly int[] _crosscorr = new int[Length], _sums = new int[64], _corr = new int[32], _pulses = new int[8], _signs = new int[8];
    /// <summary>The even lags of the correlation of the impulse response, in both directions.</summary>
    private readonly int[] _lags = new int[32 + 40];

    private static int Add(int a, int b) => (int)Math.Clamp((long)a + b, int.MinValue, int.MaxValue);
    private static int AddTwice(int a, int b) => Add(a, Add(b, b));
    private static int SubTwice(int a, int b) => (int)Math.Clamp((long)a - Add(b, b), int.MinValue, int.MaxValue);
    private static short Round(long v) => (short)(Math.Clamp(v + (1 << 15), int.MinValue, int.MaxValue) >> 16);

    public int ff_g723_1_dot_product(PS16 a, PS16 b, int length)
    {
        if (length <= 0) return 0;
        Span<byte> x = a.Shorts16(length), y = b.Shorts16(length);
        if (Shorts.TryDot(x, y, length, 1u << 30, out int sum)) return 2 * sum;
        sum = 0;
        for (int i = 0; i < length; i++) sum = AddTwice(sum, x.S(i) * y.S(i));
        return sum;
    }

    private static int dot_product_sat(PS16 a, PS16 b, int length)
    {
        if (length <= 0) return 0;
        Span<byte> x = a.Shorts16(length), y = b.Shorts16(length);
        // Below 2^30 there is no product that C would clip
        if (Shorts.TryDot(x, y, length, 1u << 30, out int sum)) return sum;
        sum = 0;
        for (int i = 0; i < length; i++) sum = Add(sum, Math.Min(x.S(i) * y.S(i), int.MaxValue >> 1));
        return sum;
    }

    private void Pad(Span<byte> h) => h[..(2 * Length)].CopyTo(_padded.AsSpan(2 * 64));

    /// <summary>The sums of x[j] * h[i - j] for all i, if none of their parts can reach limit in size.</summary>
    private bool TryConvolve(Span<byte> x, Span<byte> h, int limit)
    {
        int peak = 0, total = 0;
        for (int i = 0; i < Length; i++)
        {
            peak = Math.Max(peak, Math.Abs(x.S(i)));
            total += Math.Abs(h.S(i));
        }
        if ((long)peak * total >= limit) return false;
        Pad(h);
        ReadOnlySpan<byte> padded = _padded;
        for (int start = 0; start < 64; start += 16)
        {
            Vector256<int> sum0 = default, sum1 = default;
            for (int j = 0; j < Math.Min(start + 16, Length); j++)
            {
                var factor = Vector256.Create(x.S(j));
                sum0 += Shorts.LoadInts(padded, 64 + start - j) * factor;
                sum1 += Shorts.LoadInts(padded, 72 + start - j) * factor;
            }
            sum0.CopyTo(_sums, start);
            sum1.CopyTo(_sums, start + 8);
        }
        return true;
    }

    /// <summary>acb_search: the excitation through the filter.</summary>
    private void c2cs_filter(PS16 dst, PS16 residual, PS16 impulse_resp)
    {
        Span<byte> d = dst.Shorts16(Length), r = residual.Shorts16(Length), h = impulse_resp.Shorts16(Length);
        if (TryConvolve(r, h, 1 << 30))
        {
            for (int j = 0; j < Length; j++) d.SetS(j, Round(2L * _sums[j]));
            return;
        }
        for (int j = 0; j < Length; j++)
        {
            int sum = 0;
            for (int k = 0; k <= j; k++) sum = AddTwice(sum, r.S(k) * h.S(j - k));
            d.SetS(j, Round(sum));
        }
    }

    /// <summary>acb_search: the same for an excitation that starts one sample earlier, from the result for the later one.</summary>
    private static void c2cs_filter_next(PS16 dst, PS16 later, int residual, PS16 impulse_resp)
    {
        Span<byte> d = dst.Shorts16(Length), l = later.Shorts16(Length), h = impulse_resp.Shorts16(Length);
        d.SetS(0, residual + 2 >> 2);
        int k = 1;
        for (; k <= Length - 16; k += 16)
        {
            var factor = Vector256.Create(residual);
            var lower = (Shorts.LoadInts(l, k - 1) << 15) + factor * Shorts.LoadInts(h, k);
            var upper = (Shorts.LoadInts(l, k + 7) << 15) + factor * Shorts.LoadInts(h, k + 8);
            // Rounds by 15 bits without an overflow
            lower = (lower >> 15) + (lower >> 14 & Vector256<int>.One);
            upper = (upper >> 15) + (upper >> 14 & Vector256<int>.One);
            Vector256.NarrowWithSaturation(lower, upper).AsByte().CopyTo(d.Slice(2 * k, 32));
        }
        for (; k < Length; k++) d.SetS(k, Round(2L * (l.S(k - 1) * (1 << 15) + residual * h.S(k))));
    }

    /// <summary>acb_search: the best of count gain vectors for one lag, if it is better than max. Returns its number or -1.</summary>
    private static int c2cs_search_gains(PS32 ccr, PS16 table, int count, ref int max)
    {
        Span<byte> c = stackalloc byte[2 * 32];
        c.Clear();
        for (int i = 0; i < 20; i++) c.SetS(i, ccr[i]); // They have 16 bits
        var gains = table.Shorts16(20 * count);
        int best = -1;
        for (int j = 0; j < count; j++)
        {
            var g = gains.Slice(40 * j, 40);
            if (!Shorts.TryDot(c, g, 20, 1u << 31, out int sum))
            {
                sum = 0;
                for (int i = 0; i < 20; i++) sum = Add(sum, c.S(i) * g.S(i));
            }
            if (sum > max) (max, best) = (sum, j);
        }
        return best;
    }

    /// <summary>Subtract the adaptive codebook contribution to obtain the residual.</summary>
    private void sub_acb_contrib(PS16 residual, PS16 impulse_resp, PS16 buf)
    {
        Span<byte> r = residual.Shorts16(Length), h = impulse_resp.Shorts16(Length), b = buf.Shorts16(Length);
        if (TryConvolve(r, h, 1 << 29))
        {
            for (int i = 0; i < Length; i++) b.SetS(i, Round(2L * (b.S(i) * (1 << 15) - 2 * _sums[i])));
            return;
        }
        for (int i = 0; i < Length; i++)
        {
            int sum = b.S(i) * (1 << 15);
            for (int j = 0; j <= i; j++) sum = SubTwice(sum, r.S(j) * h.S(i - j));
            b.SetS(i, Round(2L * sum));
        }
    }

    /// <summary>Find the best fixed codebook parameters: pulses on every second position, for both grids and 4 gains.</summary>
    private void get_fcb_param(FCBParam optim, PS16 impulse_resp, PS16 buf, int pulse_cnt, int pitch_lag)
    {
        PS16 impulse = _impulse, temp_corr = _filtered, autocorr = _autocorr;
        Span<int> crosscorr = _crosscorr;
        memcpy(impulse.U8(), impulse_resp.U8(), 2 * Length);
        int dirac_train = 0;
        if (pitch_lag < Length - 2)
        {
            dirac_train = 1;
            ff_g723_1_gen_dirac_train(impulse, pitch_lag);
        }
        Span<byte> r = impulse.Shorts16(Length), t = temp_corr.Shorts16(Length);
        for (int i = 0; i < Length; i++) t.SetS(i, r.S(i) >> 1);

        // Impulse response autocorrelation
        long energy = ff_g723_1_dot_product(temp_corr, temp_corr, Length);
        int scale = ff_g723_1_normalize_bits((int)energy, 31);
        autocorr.V = Round(energy << scale);
        for (int i = 1; i < Length; i++) autocorr[i] = Round((long)ff_g723_1_dot_product(temp_corr + i, temp_corr, Length - i) * (1 << scale));

        // Crosscorrelation of impulse response with residual signal
        scale -= 4;
        for (int i = 0; i < Length; i++)
        {
            long v = ff_g723_1_dot_product(buf + i, impulse, Length - i);
            crosscorr[i] = scale < 0 ? (int)(v >> -scale) : (int)Math.Clamp(v * (1 << scale), int.MinValue, int.MaxValue);
        }

        Pad(r);
        for (int i = -29; i < 40; i++) _lags[32 + i] = Math.Abs(i) < 30 ? autocorr[2 * Math.Abs(i)] : 0;
        for (int grid = 0; grid < 2; grid++)
        {
            int first = 0, peak = 0;
            for (int j = 0; j < 30; j++)
            {
                _corr[j] = crosscorr[2 * j + grid];
                int size = abs_sat(_corr[j]);
                if (size >= peak) (peak, first) = (size, j);
            }

            // Quantize the gain (max crosscorrelation / autocorr[0])
            long min = 1 << 30;
            int index = ff_g723_1_fixed_cb_gain.Length - 2;
            for (int j = index; j >= 2; j--)
            {
                long distance = Math.Abs(Math.Clamp((long)ff_g723_1_fixed_cb_gain[j] * autocorr.V << 1, int.MinValue, int.MaxValue) - peak);
                if (distance < min) (min, index) = (distance, j);
            }
            index--;
            // Select additional gain values
            for (int j = 1; j < 5; j++)
            {
                int amp_index = index + j - 2, amp = ff_g723_1_fixed_cb_gain[amp_index];
                PlacePulses(first, amp, pulse_cnt);
                int err = CompareWithTarget(buf, grid, pulse_cnt);
                if (err <= optim.max_err) continue;
                (optim.max_err, optim.grid_index, optim.amp_index, optim.dirac_train) = (err, grid, amp_index, dirac_train);
                for (int k = 0; k < pulse_cnt; k++) (optim.pulse_sign[k], optim.pulse_pos[k]) = (_signs[k], 2 * _pulses[k] + grid);
            }
        }
    }

    /// <summary>Puts one pulse after the other where the correlation, less the parts of the pulses before, is largest.</summary>
    private void PlacePulses(int first, int amp, int count)
    {
        ReadOnlySpan<int> corr = _corr, lags = _lags;
        Vector256<int> c0 = Vector256.Create(corr), c1 = Vector256.Create(corr[8..]), c2 = Vector256.Create(corr[16..]), c3 = Vector256.Create(corr[24..]);
        // All ones where a pulse is, or no position
        Vector256<int> used0 = default, used1 = default, used2 = default, used3 = Vector256.Create(0, 0, 0, 0, 0, 0, -1, -1);
        var numbers = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        int position = first, sign = corr[first] < 0 ? -amp : amp;
        (_pulses[0], _signs[0]) = (position, sign);
        for (int k = 1; k < count; k++)
        {
            var at = Vector256.Create(position);
            used0 |= Vector256.Equals(numbers, at);
            used1 |= Vector256.Equals(numbers + Vector256.Create(8), at);
            used2 |= Vector256.Equals(numbers + Vector256.Create(16), at);
            used3 |= Vector256.Equals(numbers + Vector256.Create(24), at);
            var lag = lags.Slice(32 - position, 32);
            var factor = Vector256.Create(2 * sign);
            c0 = Subtract(c0, Vector256.Create(lag) * factor);
            c1 = Subtract(c1, Vector256.Create(lag[8..]) * factor);
            c2 = Subtract(c2, Vector256.Create(lag[16..]) * factor);
            c3 = Subtract(c3, Vector256.Create(lag[24..]) * factor);
            Vector256<int> size0 = Size(c0) | used0, size1 = Size(c1) | used1, size2 = Size(c2) | used2, size3 = Size(c3) | used3;
            var largest = Vector256.Max(Vector256.Max(size0, size1), Vector256.Max(size2, size3));
            var pair = Vector128.Max(largest.GetLower(), largest.GetUpper());
            pair = Vector128.Max(pair, Vector128.Shuffle(pair, Vector128.Create(2, 3, 0, 1)));
            var max = Vector256.Create(Math.Max(pair.ToScalar(), pair.GetElement(1)));
            uint found = Vector256.Equals(size0, max).ExtractMostSignificantBits() | Vector256.Equals(size1, max).ExtractMostSignificantBits() << 8
                | Vector256.Equals(size2, max).ExtractMostSignificantBits() << 16 | Vector256.Equals(size3, max).ExtractMostSignificantBits() << 24;
            position = System.Numerics.BitOperations.TrailingZeroCount(found);
            int value = (position >> 3) switch { 0 => c0[position & 7], 1 => c1[position & 7], 2 => c2[position & 7], _ => c3[position & 7] };
            sign = value < 0 ? -amp : amp;
            (_pulses[k], _signs[k]) = (position, sign);
        }
    }

    /// <summary>abs_sat</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Size(Vector256<int> a) => Vector256.Min(Vector256.Abs(a).AsUInt32(), Vector256.Create((uint)int.MaxValue)).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Subtract(Vector256<int> a, Vector256<int> b)
    {
        var d = a - b;
        return Vector256.ConditionalSelect(((a ^ b) & (a ^ d)) >> 31, a >> 31 ^ Vector256.Create(int.MaxValue), d);
    }

    /// <summary>The pulses through the filter, then their weighted error, to maximize.</summary>
    private int CompareWithTarget(PS16 buf, int grid, int count)
    {
        // From the first pulse to the last, for the same intermediate saturation
        Span<int> order = _pulses.AsSpan(0, count), signs = _signs.AsSpan(0, count);
        Span<int> sorted = stackalloc int[8];
        for (int k = 0; k < count; k++) sorted[k] = order[k] << 16 | signs[k] & 0xFFFF;
        sorted[..count].Sort();
        ReadOnlySpan<byte> padded = _padded;
        Span<byte> filtered = _filtered.Shorts16(Length), last = stackalloc byte[32];
        for (int start = 0; start < 64; start += 16)
        {
            Vector256<int> sum0 = default, sum1 = default;
            for (int k = 0; k < count; k++)
            {
                int position = 2 * (sorted[k] >> 16) + grid;
                if (position >= start + 16) break;
                var factor = Vector256.Create(-2 * (short)sorted[k]);
                sum0 = Subtract(sum0, Shorts.LoadInts(padded, 64 + start - position) * factor);
                sum1 = Subtract(sum1, Shorts.LoadInts(padded, 72 + start - position) * factor);
            }
            var narrow = Vector256.NarrowWithSaturation(sum0 >> 14, sum1 >> 14).AsByte();
            if (start < 48) narrow.CopyTo(filtered.Slice(2 * start, 32));
            else
            {
                narrow.CopyTo(last);
                last[..(2 * (Length - 48))].CopyTo(filtered[(2 * 48)..]);
            }
        }

        var b = buf.Shorts16(Length);
        if (Shorts.TryDot(b, filtered, Length, 1u << 29, out int match) && Shorts.TryDot(filtered, filtered, Length, 1u << 29, out int energy)) return 2 * match - energy;
        int err = 0;
        for (int k = 0; k < Length; k++)
        {
            int v = filtered.S(k);
            err = AddTwice(err, b.S(k) * v);
            err = (int)Math.Clamp((long)err - Math.Min(v * v, int.MaxValue >> 1), int.MinValue, int.MaxValue);
        }
        return err;
    }
}
