// Port of the filters and predictors of libavcodec/apedec.c and libavcodec/lossless_audiodsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>APEFilter: a sign-LMS filter of 16 to 1280 taps.</summary>
internal sealed class ApeFilter(int order, int fracBits)
{
    private const int HistorySize = 512;
    private readonly short[] _coeffs = new short[order], _history = new short[order * 2 + HistorySize];
    private int _offset;
    private uint _avg;

    public void Reset()
    {
        Array.Clear(_coeffs);
        Array.Clear(_history);
        (_offset, _avg) = (0, 0);
    }

    /// <summary>do_apply_filter; true when the two roundings differ (with detect).</summary>
    public bool Apply(Span<int> data, bool before3980, bool interim, bool detect)
    {
        int round = 1 << (fracBits - 1), frac = fracBits, n = order, offset = _offset;
        var h = _history.AsSpan();
        uint avg = _avg;
        bool diverged = false;
        foreach (ref int d in data)
        {
            int sum = ScalarProductAndMadd(_coeffs, h.Slice(offset + n, n), h.Slice(offset, n), Sign(d));
            if (detect) diverged |= sum > int.MaxValue - round;
            int res = (interim ? (int)((long)sum + round >> frac) : sum + round >> frac) + d;
            d = res;
            h[offset + n * 2] = (short)Math.Clamp(res, short.MinValue, short.MaxValue);
            var adapt = h.Slice(offset + n - 8, 9);
            if (before3980)
            {
                adapt[8] = (short)(res == 0 ? 0 : (res >> 28 & 8) - 4);
                adapt[4] >>= 1;
                adapt[0] >>= 1;
            }
            else
            {
                uint abs = (uint)(res < 0 ? -res : res);
                adapt[8] = (short)(abs == 0 ? 0 : Sign(res) * (8 << ((abs > avg * 3L ? 1 : 0) + (abs > avg + avg / 3 ? 1 : 0))));
                avg += (uint)((int)(abs - avg) / 16);
                adapt[7] >>= 1;
                adapt[6] >>= 1;
                adapt[0] >>= 1;
            }
            if (++offset == HistorySize)
            {
                h.Slice(HistorySize, n * 2).CopyTo(h);
                offset = 0;
            }
        }
        (_offset, _avg) = (offset, avg);
        return diverged;
    }

    /// <summary>APESIGN: 1 for negative, -1 for positive values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Sign(int x) => (x >> 31 & 1) - (int)((uint)-x >> 31 & ~((uint)x >> 31));

    /// <summary>scalarproduct_and_madd_int16: the product of v1 and v2, then v1 += mul * v3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScalarProductAndMadd(Span<short> v1, ReadOnlySpan<short> v2, ReadOnlySpan<short> v3, int mul)
    {
        if (Avx2.IsSupported)
        {
            var sum = Vector256<int>.Zero;
            var m = Vector256.Create((short)mul);
            while (v1.Length >= 16)
            {
                var a = Vector256.Create<short>(v1);
                sum += Avx2.MultiplyAddAdjacent(a, Vector256.Create(v2));
                (a + Avx2.Sign(Vector256.Create(v3), m)).CopyTo(v1);
                v1 = v1[16..];
                v2 = v2[16..];
                v3 = v3[16..];
            }
            return Vector256.Sum(sum);
        }
        else
        {
            var sum = Vector128<int>.Zero;
            var m = Vector128.Create((short)mul);
            while (v1.Length >= 8)
            {
                Vector128<short> a = Vector128.Create<short>(v1), b = Vector128.Create(v2);
                sum += Vector128.WidenLower(a) * Vector128.WidenLower(b) + Vector128.WidenUpper(a) * Vector128.WidenUpper(b);
                (a + Vector128.Create(v3) * m).CopyTo(v1);
                v1 = v1[8..];
                v2 = v2[8..];
                v3 = v3[8..];
            }
            return Vector128.Sum(sum);
        }
    }

    /// <summary>long_filter_high_3800.</summary>
    public static void LongHigh3800(Span<int> buffer, int order, int shift)
    {
        if (order >= buffer.Length) return;
        Span<int> coeffs = stackalloc int[order], delay = stackalloc int[512];
        coeffs.Clear();
        buffer[..order].CopyTo(delay);
        int offset = 0;
        for (int i = order; i < buffer.Length; i++)
        {
            var one = Vector256<int>.One;
            var sign = Vector256.Create(Sign(buffer[i]));
            var sum = Vector256<int>.Zero;
            Span<int> c = coeffs;
            ReadOnlySpan<int> d = delay.Slice(offset, order);
            while (c.Length >= 8)
            {
                Vector256<int> cv = Vector256.Create<int>(c), dv = Vector256.Create(d);
                sum += cv * dv;
                (cv + ((dv >> 31) | one) * sign).CopyTo(c);
                c = c[8..];
                d = d[8..];
            }
            buffer[i] -= Vector256.Sum(sum) >> shift;
            offset++;
            delay[offset + order - 1] = buffer[i];
            if (offset != 256) continue;
            delay[256..].CopyTo(delay);
            offset = 0;
        }
    }

    /// <summary>long_filter_ehigh_3830.</summary>
    public static void LongExtraHigh3830(Span<int> buffer)
    {
        Span<int> delay = stackalloc int[8], coeffs = stackalloc int[8];
        delay.Clear();
        coeffs.Clear();
        foreach (ref int v in buffer)
        {
            int sum = 0, sign = Sign(v);
            for (int j = 7; j >= 0; j--)
            {
                sum += delay[j] * coeffs[j];
                coeffs[j] += (delay[j] >> 31 | 1) * sign;
            }
            delay[..7].CopyTo(delay[1..]);
            delay[0] = v;
            v -= sum >> 9;
        }
    }
}

/// <summary>APEPredictor: the final prediction of versions before 3.95.</summary>
internal sealed class ApePredictor
{
    private const int HistorySize = 512, Size = 50;
    private const int YDelayA = 50, YDelayB = 42, XDelayA = 34, XDelayB = 26;

    private struct Channel
    {
        public int Last, FilterA, FilterB, A0, A1, A2, A3, B0, B1;
    }

    private readonly int[] _history = new int[HistorySize + Size + 1];
    private readonly Channel[] _ch = new Channel[2];
    private int _offset, _pos;

    /// <summary>init_predictor_decoder.</summary>
    public void Reset(bool before3930, bool fast)
    {
        Array.Clear(_history, 0, Size);
        (_offset, _pos) = (0, 0);
        _ch.AsSpan().Fill(!before3930 ? new() { A0 = 360, A1 = 317, A2 = -109, A3 = 98 } : fast ? new() { A0 = 375, B0 = 740 } : new() { A0 = 64, A1 = 115, A2 = 64, B0 = 740 });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Next()
    {
        _pos++;
        if (++_offset != HistorySize) return;
        _history.AsSpan(HistorySize, Size).CopyTo(_history);
        _offset = 0;
    }

    private static int Fast(ref Channel c, Span<int> buf, int decoded, int delayA, int pos)
    {
        buf[delayA] = c.Last;
        if (pos < 3) return c.Last = c.FilterA = decoded;
        int prediction = buf[delayA] * 2 - buf[delayA - 1];
        c.Last = decoded + (prediction * c.A0 >> 9);
        if ((decoded ^ prediction) > 0) c.A0++; else c.A0--;
        return c.FilterA += c.Last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Update3800(ref Channel c, Span<int> buf, int decoded, int delayA, int delayB, int start, int shift, int pos)
    {
        buf[delayA] = c.Last;
        buf[delayB] = c.FilterB;
        if (pos < start)
        {
            c.Last = c.FilterB = decoded;
            return c.FilterA += decoded;
        }
        int d2 = buf[delayA], d1 = (d2 - buf[delayA - 1]) * 2, d0 = d2 + (buf[delayA - 2] - buf[delayA - 1]) * 8;
        int d4 = buf[delayB], d3 = d4 * 2 - buf[delayB - 1];
        int predictionA = d0 * c.A0 + d1 * c.A1 + d2 * c.A2, sign = ApeFilter.Sign(decoded);
        c.A0 += ((d0 >> 30 & 2) - 1) * sign;
        c.A1 += ((d1 >> 28 & 8) - 4) * sign;
        c.A2 += ((d2 >> 28 & 8) - 4) * sign;
        int predictionB = d3 * c.B0 - d4 * c.B1;
        c.Last = decoded + (predictionA >> 11);
        sign = ApeFilter.Sign(c.Last);
        c.B0 += ((d3 >> 29 & 4) - 2) * sign;
        c.B1 -= ((d4 >> 30 & 2) - 1) * sign;
        c.FilterB = c.Last + (predictionB >> shift);
        return c.FilterA = c.FilterB + (c.FilterA * 31 >> 5);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Update3930(ref Channel c, Span<int> buf, int decoded, int delayA)
    {
        buf[delayA] = c.Last;
        int b1 = buf[delayA - 1], b2 = buf[delayA - 2];
        int d0 = c.Last, d1 = d0 - b1, d2 = b1 - b2, d3 = b2 - buf[delayA - 3];
        int prediction = d0 * c.A0 + d1 * c.A1 + d2 * c.A2 + d3 * c.A3;
        c.Last = decoded + (prediction >> 9);
        c.FilterA = c.Last + (c.FilterA * 31 >> 5);
        int sign = ApeFilter.Sign(decoded);
        c.A0 += ((d0 >>> 31) * 2 - 1) * sign;
        c.A1 += ((d1 >>> 31) * 2 - 1) * sign;
        c.A2 += ((d2 >>> 31) * 2 - 1) * sign;
        c.A3 += ((d3 >>> 31) * 2 - 1) * sign;
        return c.FilterA;
    }

    /// <summary>predictor_decode_stereo_3800 and predictor_decode_mono_3800 (without right) after the long filters.</summary>
    public void Decode3800(Span<int> left, Span<int> right, bool fast, int start, int shift)
    {
        for (int i = 0; i < left.Length; i++)
        {
            var buf = _history.AsSpan(_offset, Size + 1);
            if (right.IsEmpty)
                left[i] = fast ? Fast(ref _ch[0], buf, left[i], YDelayA, _pos) : Update3800(ref _ch[0], buf, left[i], YDelayA, YDelayB, start, shift, _pos);
            else
            {
                (int x, int y) = (left[i], right[i]);
                left[i] = fast ? Fast(ref _ch[0], buf, y, YDelayA, _pos) : Update3800(ref _ch[0], buf, y, YDelayA, YDelayB, start, shift, _pos);
                right[i] = fast ? Fast(ref _ch[1], buf, x, XDelayA, _pos) : Update3800(ref _ch[1], buf, x, XDelayA, XDelayB, start, shift, _pos);
            }
            Next();
        }
    }

    public void Decode3930(Span<int> left, Span<int> right)
    {
        for (int i = 0; i < left.Length; i++)
        {
            var buf = _history.AsSpan(_offset, Size + 1);
            if (right.IsEmpty) left[i] = Update3930(ref _ch[0], buf, left[i], YDelayA);
            else
            {
                (int x, int y) = (left[i], right[i]);
                left[i] = Update3930(ref _ch[0], buf, y, YDelayA);
                right[i] = Update3930(ref _ch[1], buf, x, XDelayA);
            }
            Next();
        }
    }
}

/// <summary>APEPredictor64: the final prediction since 3.95.</summary>
internal sealed class ApePredictor64
{
    private const int HistorySize = 512, Size = 50;
    private const int YDelayA = 50, YDelayB = 42, XDelayA = 34, XDelayB = 26, YAdaptA = 18, XAdaptA = 14, YAdaptB = 10, XAdaptB = 5;

    private struct Channel
    {
        public long Last, FilterA, FilterB, A0, A1, A2, A3, B0, B1, B2, B3, B4;
    }

    private readonly long[] _history = new long[HistorySize + Size + 1];
    private Channel _y, _x;
    private int _offset;

    public void Reset()
    {
        Array.Clear(_history, 0, Size);
        _offset = 0;
        _y = _x = new() { A0 = 360, A1 = 317, A2 = -109, A3 = 98 };
    }

    public void CopyFrom(ApePredictor64 s)
    {
        s._history.CopyTo(_history, 0);
        (_offset, _y, _x) = (s._offset, s._y, s._x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Next()
    {
        if (++_offset != HistorySize) return;
        _history.AsSpan(HistorySize, Size).CopyTo(_history);
        _offset = 0;
    }

    /// <summary>predictor_update_filter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Update(ref Channel c, ref Channel other, Span<long> buf, int decoded, int delayA, int delayB, int adaptA, int adaptB, bool interim, bool detect, ref bool diverged)
    {
        long a0 = c.Last, a1 = a0 - buf[delayA - 1];
        buf[delayA] = a0;
        buf[delayA - 1] = a1;
        long sa0 = ApeFilter.Sign((int)a0), sa1 = ApeFilter.Sign((int)a1);
        buf[adaptA] = sa0;
        buf[adaptA - 1] = sa1;
        long predictionA = a0 * c.A0 + a1 * c.A1 + buf[delayA - 2] * c.A2 + buf[delayA - 3] * c.A3;

        long b0 = other.FilterA - (c.FilterB * 31 >> 5), b1 = b0 - buf[delayB - 1];
        buf[delayB] = b0;
        buf[delayB - 1] = b1;
        long sb0 = ApeFilter.Sign((int)b0), sb1 = ApeFilter.Sign((int)b1);
        buf[adaptB] = sb0;
        buf[adaptB - 1] = sb1;
        c.FilterB = other.FilterA;
        long predictionB = b0 * c.B0 + b1 * c.B1 + buf[delayB - 2] * c.B2 + buf[delayB - 3] * c.B3 + buf[delayB - 4] * c.B4;

        long wide = decoded + (predictionA + (predictionB >> 1) >> 10);
        long narrow = decoded + ((int)((int)predictionA + ((long)(int)predictionB >> 1)) >> 10);
        long last = interim ? wide : narrow;
        if (detect) diverged |= interim ? wide != narrow : narrow != wide;
        c.Last = last;
        c.FilterA = last + (c.FilterA * 31 >> 5);

        long sign = ApeFilter.Sign(decoded);
        c.A0 += sa0 * sign;
        c.A1 += sa1 * sign;
        c.A2 += buf[adaptA - 2] * sign;
        c.A3 += buf[adaptA - 3] * sign;
        c.B0 += sb0 * sign;
        c.B1 += sb1 * sign;
        c.B2 += buf[adaptB - 2] * sign;
        c.B3 += buf[adaptB - 3] * sign;
        c.B4 += buf[adaptB - 4] * sign;
        return (int)c.FilterA;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void One(ref int left, ref int right, bool interim, bool detect, ref bool diverged)
    {
        var buf = _history.AsSpan(_offset, Size + 1);
        left = Update(ref _y, ref _x, buf, left, YDelayA, YDelayB, YAdaptA, YAdaptB, interim, detect, ref diverged);
        right = Update(ref _x, ref _y, buf, right, XDelayA, XDelayB, XAdaptA, XAdaptB, interim, detect, ref diverged);
    }

    /// <summary>predictor_stereo_3950; true when the two roundings differ (with detect).</summary>
    public bool Stereo(Span<int> left, Span<int> right, bool interim, bool detect)
    {
        bool diverged = false;
        right = right[..left.Length];
        if (!interim && !detect)
            for (int i = 0; i < left.Length; i++)
            {
                One(ref left[i], ref right[i], false, false, ref diverged);
                Next();
            }
        else
            for (int i = 0; i < left.Length; i++)
            {
                One(ref left[i], ref right[i], interim, detect, ref diverged);
                Next();
            }
        return diverged;
    }

    /// <summary>predictor_stereo_3950_pass: the index of the first sample out of the 24-bit range, or the count.</summary>
    public int Pass(Span<int> left, Span<int> right, bool interim, ref bool wide)
    {
        bool unused = false;
        for (int i = 0; i < left.Length; i++)
        {
            One(ref left[i], ref right[i], interim, false, ref unused);
            if (interim) wide |= _y.Last != (int)_y.Last || _x.Last != (int)_x.Last;
            int l = right[i] - left[i] / 2;
            if (OutOfRange(l, l + left[i])) return i;
            Next();
        }
        return left.Length;
    }

    /// <summary>ape_out_of_range.</summary>
    public static bool OutOfRange(int left, int right) => Math.Min(left < 0 ? left : -left, right < 0 ? right : -right) < -(1 << 23);

    /// <summary>predictor_mono_3950.</summary>
    public bool Mono(Span<int> data, bool interim, bool detect)
    {
        bool diverged = false;
        int current = (int)_y.Last;
        ref var c = ref _y;
        foreach (ref int v in data)
        {
            var buf = _history.AsSpan(_offset, Size + 1);
            int a = v;
            long a0 = current, a1 = a0 - buf[YDelayA - 1];
            buf[YDelayA] = a0;
            buf[YDelayA - 1] = a1;
            long prediction = a0 * c.A0 + a1 * c.A1 + buf[YDelayA - 2] * c.A2 + buf[YDelayA - 3] * c.A3;
            int wide = (int)(a + (prediction >> 10)), narrow = a + ((int)prediction >> 10);
            current = interim ? wide : narrow;
            if (detect) diverged |= wide != narrow;
            long s0 = ApeFilter.Sign((int)a0), s1 = ApeFilter.Sign((int)a1), sign = ApeFilter.Sign(a);
            buf[YAdaptA] = s0;
            buf[YAdaptA - 1] = s1;
            c.A0 += s0 * sign;
            c.A1 += s1 * sign;
            c.A2 += buf[YAdaptA - 2] * sign;
            c.A3 += buf[YAdaptA - 3] * sign;
            Next();
            c.FilterA = current + (c.FilterA * 31 >> 5);
            v = (int)c.FilterA;
        }
        c.Last = current;
        return diverged;
    }
}
