// Port of libavcodec/dct32_template.c and the fixed-point build of mpegaudiodsp_template.c (LGPL-2.1-or-later), eight time slots at a time.
// Transform8 is a mechanical translation of the C macros.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.MpegAudio;

/// <summary>ff_mpa_synth_filter_fixed. All sums are exact 64 bit integers, so their order does not matter; only the rounding carry is sequential.</summary>
internal static class MpaDspFixed
{
    private const int OutShift = 16 + 23 - 15;
    /// <summary>The factors of MpaDsp.s_winA and s_winB as integers.</summary>
    private static readonly int[] s_winA = new int[256], s_winB = new int[256];

    static MpaDspFixed()
    {
        var w = new int[513];
        for (int i = 0; i < 257; i++)
        {
            int v = MpaTables.EnWindow[i];
            w[i] = v;
            if ((i & 63) != 0) v = -v;
            if (i != 0) w[512 - i] = v;
        }
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 32; j++)
            {
                s_winA[i * 32 + j] = j < 16 ? w[64 * i + j] : -w[64 * i + 32 + j];
                s_winB[i * 32 + 31 - j] = j < 16 ? -w[64 * i + 32 + j] : j == 16 ? 0 : -w[64 * i + j];
            }
    }

    /// <summary>Synthesises n (8..36) time slots; buf holds MpaDsp.SynthSize values, newest slot first. Writes 32 * n samples of 16 bits.</summary>
    public static void Synth(Span<int> buf, ReadOnlySpan<int> sb, int n, Span<byte> dst, ref int ditherState)
    {
        Span<int> a = stackalloc int[256], b = stackalloc int[256], slot = stackalloc int[64];
        for (int t = 0; t < n; t += 8)
        {
            if (t > n - 8) t = n - 8;
            var x = sb.Slice(t * 32, 256);
            for (int k = 0; k < 32; k += 8) FloatTranspose.Block8x8(x[k..], 32, a[(k * 8)..], 8);
            Transform8(a, b);
            for (int k = 0; k < 32; k += 8)
            {
                FloatTranspose.Block8x8(b[(k * 8)..], 8, slot, 8);
                for (int i = 0; i < 8; i++) slot.Slice(i * 8, 8).CopyTo(buf.Slice((35 - t - i) * 32 + k, 8));
            }
        }
        long sum = ditherState;
        for (int t = 0; t < n; t++) Window(buf.Slice((35 - t) * 32, 512), dst.Slice(t * 64, 64), ref sum);
        ditherState = (int)sum;
        buf.Slice((36 - n) * 32, 480).CopyTo(buf[(36 * 32)..]);
    }

    /// <summary>ff_mpadsp_apply_window_fixed.</summary>
    private static void Window(ReadOnlySpan<int> buf, Span<byte> dst, ref long carry)
    {
        ReadOnlySpan<int> wa = s_winA.AsSpan(0, 256), wb = s_winB.AsSpan(0, 256);
        Span<long> a = stackalloc long[32], b = stackalloc long[32]; // b is mirrored: b[31 - j] belongs to output j
        for (int j = 0; j < 32; j += 8)
        {
            Vector256<long> a0 = default, a1 = default, b0 = default, b1 = default;
            for (int i = 0; i < 8; i++)
            {
                Vector256<int> w = L(wa, i * 32 + j), x = L(buf, i * 64 + 16 + j);
                a0 += MulEven(w, x);
                a1 += MulEven(Odd(w), Odd(x));
                w = L(wb, i * 32 + j);
                x = L(buf, i * 64 + 17 + j);
                b0 += MulEven(w, x);
                b1 += MulEven(Odd(w), Odd(x));
            }
            // outputs j + 0, 2, 4, 6 and j + 1, 3, 5, 7
            a0.CopyTo(a.Slice(j, 4));
            a1.CopyTo(a.Slice(j + 4, 4));
            b0.CopyTo(b.Slice(j, 4));
            b1.CopyTo(b.Slice(j + 4, 4));
        }
        long sum = carry;
        Round(0, a, b, dst, ref sum);
        for (int j = 1; j < 16; j++)
        {
            Round(j, a, b, dst, ref sum);
            Round(32 - j, a, b, dst, ref sum);
        }
        Round(16, a, b, dst, ref sum);
        carry = sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Round(int j, ReadOnlySpan<long> a, ReadOnlySpan<long> b, Span<byte> dst, ref long sum)
    {
        sum += a[Lane(j)] + b[Lane(31 - j)];
        int v = Math.Clamp((int)(sum >> OutShift), short.MinValue, short.MaxValue);
        sum &= (1 << OutShift) - 1;
        dst[2 * j + 1] = (byte)(v >> 8);
        dst[2 * j] = (byte)v;
    }

    /// <summary>Position of output j in the arrays of Window: even outputs of a group of eight first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Lane(int j) => (j & 24) | (j & 1) << 2 | (j >> 1 & 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> L(ReadOnlySpan<int> s, int i) => Vector256.Create(s.Slice(i, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Odd(Vector256<int> v) => (v.AsUInt64() >>> 32).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<long> MulEven(Vector256<int> a, Vector256<int> b) =>
        Avx2.IsSupported ? Avx2.Multiply(a, b) : (a.AsInt64() << 32 >> 32) * (b.AsInt64() << 32 >> 32);

    /// <summary>MULH.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MulHigh(Vector256<int> a, int c)
    {
        var f = Vector256.Create(c);
        var even = MulEven(a, f).AsUInt64() >>> 32;
        var odd = MulEven(Odd(a), f).AsUInt64() & Vector256.Create(0xffffffff00000000);
        return (even | odd).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> MulHigh(Vector256<int> a, Vector256<int> b)
    {
        var even = MulEven(a, b).AsUInt64() >>> 32;
        var odd = MulEven(Odd(a), Odd(b)).AsUInt64() & Vector256.Create(0xffffffff00000000);
        return (even | odd).AsInt32();
    }

    /// <summary>MULL with 23 fractional bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> MulShift23(Vector256<int> a, Vector256<int> b)
    {
        var even = MulEven(a, b).AsUInt64() >>> 23 & Vector256.Create(0xffffffffUL);
        var odd = MulEven(Odd(a), Odd(b)).AsUInt64() >>> 23 << 32;
        return (even | odd).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Load(ReadOnlySpan<int> s, int k) => Vector256.Create(s.Slice(k * 8, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector256<int> v, Span<int> d, int k) => v.CopyTo(d.Slice(k * 8, 8));

    /// <summary>ff_dct32_fixed: s[8 * k + lane] = input k, d[8 * k + lane] = output k.</summary>
    private static void Transform8(ReadOnlySpan<int> s, Span<int> d)
    {
        s = s[..256];
        d = d[..256];
        Vector256<int> t, v0, v1, v2, v3, v4, v5, v6, v7, v8, v9, v10, v11, v12, v13, v14, v15, v16, v17, v18, v19, v20, v21, v22, v23, v24, v25, v26, v27, v28, v29, v30, v31;
        v0 = Load(s, 0);
        v31 = Load(s, 31);
        t = v0 - v31;
        v0 += v31;
        v31 = MulHigh(t << 1, 1075036753);
        v15 = Load(s, 15);
        v16 = Load(s, 16);
        t = v15 - v16;
        v15 += v16;
        v16 = MulHigh(t << 5, 1367679739);
        t = v0 - v15;
        v0 += v15;
        v15 = MulHigh(t << 1, 1078937202);
        t = v16 - v31;
        v16 += v31;
        v31 = MulHigh(t << 1, -1078937202);
        v7 = Load(s, 7);
        v24 = Load(s, 24);
        t = v7 - v24;
        v7 += v24;
        v24 = MulHigh(t << 1, 1449139879);
        v8 = Load(s, 8);
        v23 = Load(s, 23);
        t = v8 - v23;
        v8 += v23;
        v23 = MulHigh(t << 1, 1598879467);
        t = v7 - v8;
        v7 += v8;
        v8 = MulHigh(t << 4, 1369329156);
        t = v23 - v24;
        v23 += v24;
        v24 = MulHigh(t << 4, -1369329156);
        t = v0 - v7;
        v0 += v7;
        v7 = MulHigh(t << 1, 1094777670);
        t = v8 - v15;
        v8 += v15;
        v15 = MulHigh(t << 1, -1094777670);
        t = v16 - v23;
        v16 += v23;
        v23 = MulHigh(t << 1, 1094777670);
        t = v24 - v31;
        v24 += v31;
        v31 = MulHigh(t << 1, -1094777670);
        v3 = Load(s, 3);
        v28 = Load(s, 28);
        t = v3 - v28;
        v3 += v28;
        v28 = MulHigh(t << 1, 1140405281);
        v12 = Load(s, 12);
        v19 = Load(s, 19);
        t = v12 - v19;
        v12 += v19;
        v19 = MulHigh(t << 2, 1593609622);
        t = v3 - v12;
        v3 += v12;
        v12 = MulHigh(t << 1, 1389039203);
        t = v19 - v28;
        v19 += v28;
        v28 = MulHigh(t << 1, -1389039203);
        v4 = Load(s, 4);
        v27 = Load(s, 27);
        t = v4 - v27;
        v4 += v27;
        v27 = MulHigh(t << 1, 1187781572);
        v11 = Load(s, 11);
        v20 = Load(s, 20);
        t = v11 - v20;
        v11 += v20;
        v20 = MulHigh(t << 2, 1255676567);
        t = v4 - v11;
        v4 += v11;
        v11 = MulHigh(t << 1, 1692549166);
        t = v20 - v27;
        v20 += v27;
        v27 = MulHigh(t << 1, -1692549166);
        t = v3 - v4;
        v3 += v4;
        v4 = MulHigh(t << 3, 1375954754);
        t = v11 - v12;
        v11 += v12;
        v12 = MulHigh(t << 3, -1375954754);
        t = v19 - v20;
        v19 += v20;
        v20 = MulHigh(t << 3, 1375954754);
        t = v27 - v28;
        v27 += v28;
        v28 = MulHigh(t << 3, -1375954754);
        t = v0 - v3;
        v0 += v3;
        v3 = MulHigh(t << 1, 1162209775);
        t = v4 - v7;
        v4 += v7;
        v7 = MulHigh(t << 1, -1162209775);
        t = v8 - v11;
        v8 += v11;
        v11 = MulHigh(t << 1, 1162209775);
        t = v12 - v15;
        v12 += v15;
        v15 = MulHigh(t << 1, -1162209775);
        t = v16 - v19;
        v16 += v19;
        v19 = MulHigh(t << 1, 1162209775);
        t = v20 - v23;
        v20 += v23;
        v23 = MulHigh(t << 1, -1162209775);
        t = v24 - v27;
        v24 += v27;
        v27 = MulHigh(t << 1, 1162209775);
        t = v28 - v31;
        v28 += v31;
        v31 = MulHigh(t << 1, -1162209775);
        v1 = Load(s, 1);
        v30 = Load(s, 30);
        t = v1 - v30;
        v1 += v30;
        v30 = MulHigh(t << 1, 1085490621);
        v14 = Load(s, 14);
        v17 = Load(s, 17);
        t = v14 - v17;
        v14 += v17;
        v17 = MulHigh(t << 3, 1829445839);
        t = v1 - v14;
        v1 += v14;
        v14 = MulHigh(t << 1, 1122057232);
        t = v17 - v30;
        v17 += v30;
        v30 = MulHigh(t << 1, -1122057232);
        v6 = Load(s, 6);
        v25 = Load(s, 25);
        t = v6 - v25;
        v6 += v25;
        v25 = MulHigh(t << 1, 1336817425);
        v9 = Load(s, 9);
        v22 = Load(s, 22);
        t = v9 - v22;
        v9 += v22;
        v22 = MulHigh(t << 1, 1802489638);
        t = v6 - v9;
        v6 += v9;
        v9 = MulHigh(t << 2, 1849463489);
        t = v22 - v25;
        v22 += v25;
        v25 = MulHigh(t << 2, -1849463489);
        t = v1 - v6;
        v1 += v6;
        v6 = MulHigh(t << 1, 1291378312);
        t = v9 - v14;
        v9 += v14;
        v14 = MulHigh(t << 1, -1291378312);
        t = v17 - v22;
        v17 += v22;
        v22 = MulHigh(t << 1, 1291378312);
        t = v25 - v30;
        v25 += v30;
        v30 = MulHigh(t << 1, -1291378312);
        v2 = Load(s, 2);
        v29 = Load(s, 29);
        t = v2 - v29;
        v2 += v29;
        v29 = MulHigh(t << 1, 1106914669);
        v13 = Load(s, 13);
        v18 = Load(s, 18);
        t = v13 - v18;
        v13 += v18;
        v18 = MulHigh(t << 3, 1104762768);
        t = v2 - v13;
        v2 += v13;
        v13 = MulHigh(t << 1, 1217503044);
        t = v18 - v29;
        v18 += v29;
        v29 = MulHigh(t << 1, -1217503044);
        v5 = Load(s, 5);
        v26 = Load(s, 26);
        t = v5 - v26;
        v5 += v26;
        v26 = MulHigh(t << 1, 1251843312);
        v10 = Load(s, 10);
        v21 = Load(s, 21);
        t = v10 - v21;
        v10 += v21;
        v21 = MulHigh(t << 1, 2088574387);
        t = v5 - v10;
        v5 += v10;
        v10 = MulHigh(t << 2, 1138893993);
        t = v21 - v26;
        v21 += v26;
        v26 = MulHigh(t << 2, -1138893993);
        t = v2 - v5;
        v2 += v5;
        v5 = MulHigh(t << 1, 1932684223);
        t = v10 - v13;
        v10 += v13;
        v13 = MulHigh(t << 1, -1932684223);
        t = v18 - v21;
        v18 += v21;
        v21 = MulHigh(t << 1, 1932684223);
        t = v26 - v29;
        v26 += v29;
        v29 = MulHigh(t << 1, -1932684223);
        t = v1 - v2;
        v1 += v2;
        v2 = MulHigh(t << 2, 1402911301);
        t = v5 - v6;
        v5 += v6;
        v6 = MulHigh(t << 2, -1402911301);
        t = v9 - v10;
        v9 += v10;
        v10 = MulHigh(t << 2, 1402911301);
        t = v13 - v14;
        v13 += v14;
        v14 = MulHigh(t << 2, -1402911301);
        t = v17 - v18;
        v17 += v18;
        v18 = MulHigh(t << 2, 1402911301);
        t = v21 - v22;
        v21 += v22;
        v22 = MulHigh(t << 2, -1402911301);
        t = v25 - v26;
        v25 += v26;
        v26 = MulHigh(t << 2, 1402911301);
        t = v29 - v30;
        v29 += v30;
        v30 = MulHigh(t << 2, -1402911301);
        t = v0 - v1;
        v0 += v1;
        v1 = MulHigh(t << 1, 1518500250);
        t = v2 - v3;
        v2 += v3;
        v3 = MulHigh(t << 1, -1518500250);
        v2 += v3;
        t = v4 - v5;
        v4 += v5;
        v5 = MulHigh(t << 1, 1518500250);
        t = v6 - v7;
        v6 += v7;
        v7 = MulHigh(t << 1, -1518500250);
        v6 += v7;
        v4 += v6;
        v6 += v5;
        v5 += v7;
        t = v8 - v9;
        v8 += v9;
        v9 = MulHigh(t << 1, 1518500250);
        t = v10 - v11;
        v10 += v11;
        v11 = MulHigh(t << 1, -1518500250);
        v10 += v11;
        t = v12 - v13;
        v12 += v13;
        v13 = MulHigh(t << 1, 1518500250);
        t = v14 - v15;
        v14 += v15;
        v15 = MulHigh(t << 1, -1518500250);
        v14 += v15;
        v12 += v14;
        v14 += v13;
        v13 += v15;
        t = v16 - v17;
        v16 += v17;
        v17 = MulHigh(t << 1, 1518500250);
        t = v18 - v19;
        v18 += v19;
        v19 = MulHigh(t << 1, -1518500250);
        v18 += v19;
        t = v20 - v21;
        v20 += v21;
        v21 = MulHigh(t << 1, 1518500250);
        t = v22 - v23;
        v22 += v23;
        v23 = MulHigh(t << 1, -1518500250);
        v22 += v23;
        v20 += v22;
        v22 += v21;
        v21 += v23;
        t = v24 - v25;
        v24 += v25;
        v25 = MulHigh(t << 1, 1518500250);
        t = v26 - v27;
        v26 += v27;
        v27 = MulHigh(t << 1, -1518500250);
        v26 += v27;
        t = v28 - v29;
        v28 += v29;
        v29 = MulHigh(t << 1, 1518500250);
        t = v30 - v31;
        v30 += v31;
        v31 = MulHigh(t << 1, -1518500250);
        v30 += v31;
        v28 += v30;
        v30 += v29;
        v29 += v31;
        v8 += v12;
        v12 += v10;
        v10 += v14;
        v14 += v9;
        v9 += v13;
        v13 += v11;
        v11 += v15;
        Store(v0, d, 0);
        Store(v1, d, 16);
        Store(v2, d, 8);
        Store(v3, d, 24);
        Store(v4, d, 4);
        Store(v5, d, 20);
        Store(v6, d, 12);
        Store(v7, d, 28);
        Store(v8, d, 2);
        Store(v9, d, 18);
        Store(v10, d, 10);
        Store(v11, d, 26);
        Store(v12, d, 6);
        Store(v13, d, 22);
        Store(v14, d, 14);
        Store(v15, d, 30);
        v24 += v28;
        v28 += v26;
        v26 += v30;
        v30 += v25;
        v25 += v29;
        v29 += v27;
        v27 += v31;
        Store(v16 + v24, d, 1);
        Store(v17 + v25, d, 17);
        Store(v18 + v26, d, 9);
        Store(v19 + v27, d, 25);
        Store(v20 + v28, d, 5);
        Store(v21 + v29, d, 21);
        Store(v22 + v30, d, 13);
        Store(v23 + v31, d, 29);
        Store(v24 + v20, d, 3);
        Store(v25 + v21, d, 19);
        Store(v26 + v22, d, 11);
        Store(v27 + v23, d, 27);
        Store(v28 + v18, d, 7);
        Store(v29 + v19, d, 23);
        Store(v30 + v17, d, 15);
        Store(v31, d, 31);
    }
}
