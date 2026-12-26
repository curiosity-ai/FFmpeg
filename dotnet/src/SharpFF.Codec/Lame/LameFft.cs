// Port of LAME libmp3lame/fft.c (LGPL-2.0-or-later; Copyright (c) 1988, 1993 Ron Mayer, 1999-2000 Takehiro Tominaga).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Lame;

/// <summary>
/// Windowed fast Hartley transform of 1024 or 256 samples. The operations are those of the C code in the same order, only that
/// independent butterflies are done side by side, so the results are the same to the last bit.
/// </summary>
internal sealed class LameFft
{
    private const int Lanes = 8;
    /// <summary>What <see cref="Transform"/> may write behind its N results.</summary>
    public const int Padding = Lanes;
    private const double Sqrt2 = 1.41421356237309504880;

    private readonly int _size;
    private readonly float[] _window, _product;
    /// <summary>Input index of element e of block b (16 elements each), at (b / 8 * 16 + e) * 8 + b % 8.</summary>
    private readonly ushort[] _order;
    private readonly float[] _work = new float[16 * Lanes];
    /// <summary>Per stage: cos, sin, cos of the double and sin of the double angle for i = 0, 1, ...</summary>
    private readonly float[][] _twiddles;

    public LameFft(int size)
    {
        _size = size;
        _window = new float[size];
        _product = new float[size];
        bool isLong = size == 1024;
        for (int i = 0; i < size; i++)
            _window[i] = isLong
                ? (float)(0.42 - 0.5 * Math.Cos(2 * Math.PI * (i + .5) / size) + 0.08 * Math.Cos(4 * Math.PI * (i + .5) / size)) // Blackman
                : (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * (Math.Min(i, size - 1 - i) + 0.5) / size))); // Hann

        // element n of the transform's input: bit reversed groups of 4, the upper half is the odd samples
        var order = new int[size];
        for (int n = 0; n < size; n++)
        {
            int group = n / 4 % (size / 8), i = 0;
            for (int bit = 0, bits = isLong ? 7 : 5; bit < bits; bit++) i |= (group >> bit & 1) << bits - bit;
            order[n] = i + (n & 3) switch { 0 => 0, 1 => size / 2, 2 => size / 4, _ => size / 4 * 3 } + (n >= size / 2 ? 1 : 0);
        }
        _order = new ushort[size];
        for (int b = 0; b < size / 16; b++)
            for (int e = 0; e < 16; e++) _order[(b / Lanes * 16 + e) * Lanes + b % Lanes] = (ushort)order[b * 16 + e];

        ReadOnlySpan<float> cosines =
        [
            9.238795325112867e-01f, 3.826834323650898e-01f, 9.951847266721969e-01f, 9.801714032956060e-02f,
            9.996988186962042e-01f, 2.454122852291229e-02f, 9.999811752826011e-01f, 6.135884649154475e-03f,
        ];
        _twiddles = new float[isLong ? 4 : 3][];
        for (int stage = 0, kx = 2; stage < _twiddles.Length; stage++, kx *= 4)
        {
            float t0 = cosines[stage * 2], t1 = cosines[stage * 2 + 1], c1 = t0, s1 = t1;
            var t = _twiddles[stage] = new float[4 * kx];
            for (int i = 1; i < kx; i++)
            {
                t[i] = c1;
                t[kx + i] = s1;
                t[2 * kx + i] = 1 - (2 * s1) * s1;
                t[3 * kx + i] = (2 * s1) * c1;
                float c2 = c1;
                c1 = c2 * t0 - s1 * t1;
                s1 = c2 * t1 + s1 * t0;
            }
        }
    }

    /// <summary>Transforms N samples; <paramref name="x"/> needs room for N + <see cref="Padding"/> values.</summary>
    public void Transform(ReadOnlySpan<float> samples, Span<float> x)
    {
        System.Numerics.Tensors.TensorPrimitives.Multiply(samples[.._size], _window, _product);
        FirstStages(x);
        for (int stage = 1, k1 = 16; stage < _twiddles.Length; stage++, k1 *= 4) Stage(x[..(_size + Padding)], _size, k1, _twiddles[stage]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> TimesSqrt2(Vector256<float> v)
    {
        // the C constant is a double: exact product, then one rounding to float
        var (lo, hi) = Vector256.Widen(v);
        var c = Vector256.Create(Sqrt2);
        return Vector256.Narrow(lo * c, hi * c);
    }

    /// <summary>The radix 4 step on the ordered input and the first Hartley stage, for 8 blocks of 16 elements at once.</summary>
    private void FirstStages(Span<float> x)
    {
        ReadOnlySpan<float> tw = _twiddles[0], product = _product;
        Vector256<float> c1 = Vector256.Create(tw[1]), s1 = Vector256.Create(tw[3]), c2 = Vector256.Create(tw[5]), s2 = Vector256.Create(tw[7]);
        for (int g = 0; g < _size / 128; g++)
        {
            Span<float> w = _work.AsSpan(0, 128);
            ReadOnlySpan<ushort> order = _order.AsSpan(g * 128, 128);
            for (int n = 0; n < order.Length; n++) w[n] = product[order[n]];

            Radix4(w, out var f00, out var f01, out var g00, out var g01);
            Radix4(w[32..], out var f10, out var f11, out var g10, out var g11);
            Radix4(w[64..], out var f20, out var f21, out var g20, out var g21);
            Radix4(w[96..], out var f30, out var f31, out var g30, out var g31);

            // i = 0
            Vector256<float> f1 = f00 - f10, f0 = f00 + f10, f3 = f20 - f30, f2 = f20 + f30;
            Store(f0 + f2, w, 0);
            Store(f1 + f3, w, 4);
            Store(f0 - f2, w, 8);
            Store(f1 - f3, w, 12);
            f1 = g00 - g10;
            f0 = g00 + g10;
            f3 = TimesSqrt2(g30);
            f2 = TimesSqrt2(g20);
            Store(f0 + f2, w, 2);
            Store(f1 + f3, w, 6);
            Store(f0 - f2, w, 10);
            Store(f1 - f3, w, 14);
            // i = 1
            Butterfly(ref f01, ref f11, ref f21, ref f31, ref g01, ref g11, ref g21, ref g31, c1, s1, c2, s2);
            Store(f01, w, 1);
            Store(f11, w, 5);
            Store(f21, w, 9);
            Store(f31, w, 13);
            Store(g01, w, 3);
            Store(g11, w, 7);
            Store(g21, w, 11);
            Store(g31, w, 15);

            Span<float> dst = x.Slice(g * 128, 128);
            Util.Tx.FloatTranspose.Block8x8<float>(w, Lanes, dst, 16);
            Util.Tx.FloatTranspose.Block8x8<float>(w[64..], Lanes, dst[8..], 16);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<float> v, Span<float> d, int row) => v.CopyTo(d.Slice(row * Lanes, Lanes));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, Lanes));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Radix4(ReadOnlySpan<float> w, out Vector256<float> x0, out Vector256<float> x1, out Vector256<float> x2, out Vector256<float> x3)
    {
        Vector256<float> a = Load(w, 0), b = Load(w, 8), c = Load(w, 16), d = Load(w, 24);
        Vector256<float> f1 = a - b, f0 = a + b, f3 = c - d, f2 = c + d;
        x0 = f0 + f2;
        x2 = f0 - f2;
        x1 = f1 + f3;
        x3 = f1 - f3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(ref Vector256<float> fi0, ref Vector256<float> fi1, ref Vector256<float> fi2, ref Vector256<float> fi3,
        ref Vector256<float> gi0, ref Vector256<float> gi1, ref Vector256<float> gi2, ref Vector256<float> gi3,
        Vector256<float> c1, Vector256<float> s1, Vector256<float> c2, Vector256<float> s2)
    {
        var b = s2 * fi1 - c2 * gi1;
        var a = c2 * fi1 + s2 * gi1;
        Vector256<float> f1 = fi0 - a, f0 = fi0 + a, g1 = gi0 - b, g0 = gi0 + b;
        b = s2 * fi3 - c2 * gi3;
        a = c2 * fi3 + s2 * gi3;
        Vector256<float> f3 = fi2 - a, f2 = fi2 + a, g3 = gi2 - b, g2 = gi2 + b;
        b = s1 * f2 - c1 * g3;
        a = c1 * f2 + s1 * g3;
        fi2 = f0 - a;
        fi0 = f0 + a;
        gi3 = g1 - b;
        gi1 = g1 + b;
        b = c1 * g2 - s1 * f3;
        a = s1 * g2 + c1 * f3;
        gi2 = g0 - a;
        gi0 = g0 + a;
        fi3 = f1 - b;
        fi1 = f1 + b;
    }

    /// <summary>One stage with blocks of 4 * k1 elements: element i of each quarter goes with element k1 - i.</summary>
    private static void Stage(Span<float> x, int size, int k1, ReadOnlySpan<float> twiddles)
    {
        int kx = k1 / 2;
        ReadOnlySpan<float> tc1 = twiddles[..kx], ts1 = twiddles.Slice(kx, kx), tc2 = twiddles.Slice(2 * kx, kx), ts2 = twiddles.Slice(3 * kx, kx);
        var reverse = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        // element 0 of a quarter is not part of the vector of i = 0 to 7: what was there is written back
        var first = Vector256.Create(-1, 0, 0, 0, 0, 0, 0, 0).AsSingle();
        var last = Vector256.Create(0, 0, 0, 0, 0, 0, 0, -1).AsSingle();
        for (int start = 0; start < size; start += 4 * k1)
        {
            Span<float> block = x.Slice(start, 4 * k1 + Lanes);
            Span<float> q0 = block[..(k1 + Lanes)], q1 = block.Slice(k1, k1 + Lanes), q2 = block.Slice(2 * k1, k1 + Lanes), q3 = block.Slice(3 * k1, k1 + Lanes);

            float f1 = q0[0] - q1[0], f0 = q0[0] + q1[0], f3 = q2[0] - q3[0], f2 = q2[0] + q3[0];
            q2[0] = f0 - f2;
            q0[0] = f0 + f2;
            q3[0] = f1 - f3;
            q1[0] = f1 + f3;
            f1 = q0[kx] - q1[kx];
            f0 = q0[kx] + q1[kx];
            f3 = (float)(Sqrt2 * q3[kx]);
            f2 = (float)(Sqrt2 * q2[kx]);
            q2[kx] = f0 - f2;
            q0[kx] = f0 + f2;
            q3[kx] = f1 - f3;
            q1[kx] = f1 + f3;

            for (int i = 0; i < kx; i += Lanes)
            {
                int m = k1 - i - 7;
                Vector256<float> fi0 = Load(q0, i), fi1 = Load(q1, i), fi2 = Load(q2, i), fi3 = Load(q3, i);
                Vector256<float> r0 = Load(q0, m), r1 = Load(q1, m), r2 = Load(q2, m), r3 = Load(q3, m);
                Vector256<float> o0 = fi0, o1 = fi1, o2 = fi2, o3 = fi3;
                Vector256<float> gi0 = Vector256.Shuffle(r0, reverse), gi1 = Vector256.Shuffle(r1, reverse);
                Vector256<float> gi2 = Vector256.Shuffle(r2, reverse), gi3 = Vector256.Shuffle(r3, reverse);
                Butterfly(ref fi0, ref fi1, ref fi2, ref fi3, ref gi0, ref gi1, ref gi2, ref gi3, Load(tc1, i), Load(ts1, i), Load(tc2, i), Load(ts2, i));
                gi0 = Vector256.Shuffle(gi0, reverse);
                gi1 = Vector256.Shuffle(gi1, reverse);
                gi2 = Vector256.Shuffle(gi2, reverse);
                gi3 = Vector256.Shuffle(gi3, reverse);
                if (i == 0)
                {
                    fi0 = Vector256.ConditionalSelect(first, o0, fi0);
                    fi1 = Vector256.ConditionalSelect(first, o1, fi1);
                    fi2 = Vector256.ConditionalSelect(first, o2, fi2);
                    fi3 = Vector256.ConditionalSelect(first, o3, fi3);
                    gi0 = Vector256.ConditionalSelect(last, r0, gi0);
                    gi1 = Vector256.ConditionalSelect(last, r1, gi1);
                    gi2 = Vector256.ConditionalSelect(last, r2, gi2);
                    gi3 = Vector256.ConditionalSelect(last, r3, gi3);
                }
                gi0.CopyTo(q0[m..]);
                gi1.CopyTo(q1[m..]);
                gi2.CopyTo(q2[m..]);
                gi3.CopyTo(q3[m..]);
                fi0.CopyTo(q0[i..]);
                fi1.CopyTo(q1[i..]);
                fi2.CopyTo(q2[i..]);
                fi3.CopyTo(q3[i..]);
            }
        }
    }
}
