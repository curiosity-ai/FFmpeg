// Port of libavcodec/synth_filter.c, dcadct.c and the QMF part of dcadsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Dca;

/// <summary>
/// History of one channel's 32 or 64 band synthesis filter. Transform blocks are stored twice, half a buffer apart, so that the
/// window always covers a contiguous range (C wraps around instead).
/// </summary>
internal sealed class DcaSynth
{
    private readonly float[] _f1 = new float[2048], _f2 = new float[64];
    private readonly int[] _i1 = new int[2048], _i2 = new int[64];
    private int _offset;

    public void Clear()
    {
        Array.Clear(_f1);
        Array.Clear(_f2);
        Array.Clear(_i1);
        Array.Clear(_i2);
        _offset = 0;
    }

    /// <summary>synth_filter_float and synth_filter_float_64: one block of n = 32 or 64 samples.</summary>
    public void Filter(Mdct imdct, Span<float> output, Span<float> input, ReadOnlySpan<float> window, float scale)
    {
        int n = input.Length, h = n / 2, size = 16 * n;
        var buf = _f1.AsSpan(0, 2 * size);
        imdct.Transform(input, buf.Slice(_offset, n));
        buf.Slice(_offset, n).CopyTo(buf[(_offset + size)..]);
        var hist = buf.Slice(_offset, size);
        window = window[..size];
        output = output[..n];
        var h2 = _f2.AsSpan(0, n);
        var vs = Vector256.Create(scale);
        for (int i = 0; i < h; i += 8)
        {
            Vector256<float> a = Vector256.Create((ReadOnlySpan<float>)h2.Slice(i, 8)), b = Vector256.Create((ReadOnlySpan<float>)h2.Slice(i + h, 8)), c = default, d = default;
            for (int j = 0; j < size; j += 2 * n)
            {
                var w = window.Slice(j, 2 * n);
                var s = hist.Slice(j, n);
                a = Vector256.MultiplyAddEstimate(V(w, i), -Reverse(V(s, h - 8 - i)), a);
                b = Vector256.MultiplyAddEstimate(V(w, i + h), V(s, i), b);
                c = Vector256.MultiplyAddEstimate(V(w, i + n), V(s, h + i), c);
                d = Vector256.MultiplyAddEstimate(V(w, i + n + h), Reverse(V(s, n - 8 - i)), d);
            }
            (a * vs).CopyTo(output.Slice(i, 8));
            (b * vs).CopyTo(output.Slice(i + h, 8));
            c.CopyTo(h2.Slice(i, 8));
            d.CopyTo(h2.Slice(i + h, 8));
        }
        _offset = (_offset - n) & (size - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> V(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Reverse(Vector256<float> v) => Vector256.Shuffle(v, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));

    /// <summary>synth_filter_fixed and synth_filter_fixed_64.</summary>
    public void FilterFixed(Span<int> output, ReadOnlySpan<int> input, ReadOnlySpan<int> window)
    {
        int n = input.Length, h = n / 2, size = 16 * n, bits = n == 32 ? 21 : 20;
        var buf = _i1.AsSpan(0, 2 * size);
        if (n == 32) DcaDct.ImdctHalf32(buf.Slice(_offset, 32), input); else DcaDct.ImdctHalf64(buf.Slice(_offset, 64), input);
        buf.Slice(_offset, n).CopyTo(buf[(_offset + size)..]);
        var hist = buf.Slice(_offset, size);
        window = window[..size];
        output = output[..n];
        var h2 = _i2.AsSpan(0, n);
        if (Avx2.IsSupported)
        {
            var round = Vector256.Create(1L << (bits - 1));
            for (int i = 0; i < h; i += 4)
            {
                Vector256<long> a = Vector256.Create(1L << (bits - 1)) + (Avx2.ConvertToVector256Int64(Vector128.Create((ReadOnlySpan<int>)h2.Slice(i, 4))) << bits),
                    b = round + (Avx2.ConvertToVector256Int64(Vector128.Create((ReadOnlySpan<int>)h2.Slice(i + h, 4))) << bits), c = round, d = round;
                for (int j = 0; j < size; j += 2 * n)
                {
                    var w = window.Slice(j, 2 * n);
                    var s = hist.Slice(j, n);
                    a += Avx2.Multiply(L(w, i), L(s, i));
                    b += Avx2.Multiply(L(w, i + h), Rev(s, h - 4 - i));
                    c += Avx2.Multiply(L(w, i + n), L(s, h + i));
                    d += Avx2.Multiply(L(w, i + n + h), Rev(s, n - 4 - i));
                }
                Vector128<int> max = Vector128.Create((1 << 23) - 1), min = Vector128.Create(-(1 << 23));
                Vector128.Min(Vector128.Max(Narrow(a, bits), min), max).CopyTo(output.Slice(i, 4));
                Vector128.Min(Vector128.Max(Narrow(b, bits), min), max).CopyTo(output.Slice(i + h, 4));
                Narrow(c, bits).CopyTo(h2.Slice(i, 4));
                Narrow(d, bits).CopyTo(h2.Slice(i + h, 4));
            }
        }
        else
            for (int i = 0; i < h; i++)
            {
                long a = (long)h2[i] << bits, b = (long)h2[i + h] << bits, c = 0, d = 0;
                for (int j = 0; j < size; j += 2 * n)
                {
                    a += (long)window[i + j] * hist[i + j];
                    b += (long)window[i + j + h] * hist[h - 1 - i + j];
                    c += (long)window[i + j + n] * hist[h + i + j];
                    d += (long)window[i + j + n + h] * hist[n - 1 - i + j];
                }
                output[i] = DcaDsp.Clip23(DcaDsp.Norm(a, bits));
                output[i + h] = DcaDsp.Clip23(DcaDsp.Norm(b, bits));
                h2[i] = DcaDsp.Norm(c, bits);
                h2[i + h] = DcaDsp.Norm(d, bits);
            }
        _offset = (_offset - n) & (size - 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> L(ReadOnlySpan<int> s, int i) => Avx2.ConvertToVector256Int64(Vector128.Create(s.Slice(i, 4))).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Rev(ReadOnlySpan<int> s, int i) => Avx2.ConvertToVector256Int64(Vector128.Shuffle(Vector128.Create(s.Slice(i, 4)), Vector128.Create(3, 2, 1, 0))).AsInt32();
    /// <summary>The low 32 bits of each shifted lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Narrow(Vector256<long> v, int bits) => Avx2.PermuteVar8x32((v.AsUInt64() >>> bits).AsInt32(), Vector256.Create(0, 2, 4, 6, 0, 2, 4, 6)).GetLower();
}

/// <summary>dcadct.c: fixed-point half IMDCTs.</summary>
internal static class DcaDct
{
    private static ReadOnlySpan<int> CosA =>
    [
        8348215, 8027397, 7398092, 6484482, 5321677, 3954362, 2435084, 822227, 8027397, 5321677, 822227, -3954362, -7398092, -8348215, -6484482, -2435084,
        7398092, 822227, -6484482, -8027397, -2435084, 5321677, 8348215, 3954362, 6484482, -3954362, -8027397, 822227, 8348215, 2435084, -7398092, -5321677,
        5321677, -7398092, -2435084, 8348215, -822227, -8027397, 3954362, 6484482, 3954362, -8348215, 5321677, 2435084, -8027397, 6484482, 822227, -7398092,
        2435084, -6484482, 8348215, -7398092, 3954362, 822227, -5321677, 8027397, 822227, -2435084, 3954362, -5321677, 6484482, -7398092, 8027397, -8348215,
    ];

    /// <summary>The first column (1 in 8.23) is implicit in C.</summary>
    private static ReadOnlySpan<int> CosB =>
    [
        1 << 23, 8227423, 7750063, 6974873, 5931642, 4660461, 3210181, 1636536, 1 << 23, 6974873, 3210181, -1636536, -5931642, -8227423, -7750063, -4660461,
        1 << 23, 4660461, -3210181, -8227423, -5931642, 1636536, 7750063, 6974873, 1 << 23, 1636536, -7750063, -4660461, 5931642, 6974873, -3210181, -8227423,
        1 << 23, -1636536, -7750063, 4660461, 5931642, -6974873, -3210181, 8227423, 1 << 23, -4660461, -3210181, 8227423, -5931642, -1636536, 7750063, -6974873,
        1 << 23, -6974873, 3210181, 1636536, -5931642, 8227423, -7750063, 4660461, 1 << 23, -8227423, 7750063, -6974873, 5931642, -4660461, 3210181, -1636536,
    ];

    private static ReadOnlySpan<int> ModA =>
    [
        4199362, 4240198, 4323885, 4454708, 4639772, 4890013, 5221943, 5660703, -6245623, -7040975, -8158494, -9809974, -12450076, -17261920, -28585092, -85479984,
    ];
    private static ReadOnlySpan<int> ModB => [4214598, 4383036, 4755871, 5425934, 6611520, 8897610, 14448934, 42791536];
    private static ReadOnlySpan<int> ModC =>
    [
        1048892, 1051425, 1056522, 1064244, 1074689, 1087987, 1104313, 1123884, 1146975, 1173922, 1205139, 1241133, 1282529, 1330095, 1384791, 1447815,
        -1520688, -1605358, -1704360, -1821051, -1959964, -2127368, -2332183, -2587535, -2913561, -3342802, -3931480, -4785806, -6133390, -8566050, -14253820, -42727120,
    ];
    private static ReadOnlySpan<int> Mod64A =>
    [
        4195568, 4205700, 4226086, 4256977, 4298755, 4351949, 4417251, 4495537, 4587901, 4695690, 4820557, 4964534, 5130115, 5320382, 5539164, 5791261,
        -6082752, -6421430, -6817439, -7284203, -7839855, -8509474, -9328732, -10350140, -11654242, -13371208, -15725922, -19143224, -24533560, -34264200, -57015280, -170908480,
    ];
    private static ReadOnlySpan<int> Mod64B =>
        [4199362, 4240198, 4323885, 4454708, 4639772, 4890013, 5221943, 5660703, 6245623, 7040975, 8158494, 9809974, 12450076, 17261920, 28585092, 85479984];
    private static ReadOnlySpan<int> Mod64C =>
    [
        741511, 741958, 742853, 744199, 746001, 748262, 750992, 754197, 757888, 762077, 766777, 772003, 777772, 784105, 791021, 798546,
        806707, 815532, 825054, 835311, 846342, 858193, 870912, 884554, 899181, 914860, 931667, 949686, 969011, 989747, 1012012, 1035941,
        -1061684, -1089412, -1119320, -1151629, -1186595, -1224511, -1265719, -1310613, -1359657, -1413400, -1472490, -1537703,
        -1609974, -1690442, -1780506, -1881904, -1996824, -2128058, -2279225, -2455101, -2662128, -2909200, -3208956, -3579983,
        -4050785, -4667404, -5509372, -6726913, -8641940, -12091426, -20144284, -60420720,
    ];

    private static void SumA(ReadOnlySpan<int> i, Span<int> o)
    {
        i = i[..(2 * o.Length)];
        for (int k = 0; k < o.Length; k++) o[k] = i[2 * k] + i[2 * k + 1];
    }

    private static void SumB(ReadOnlySpan<int> i, Span<int> o)
    {
        i = i[..(2 * o.Length)];
        o[0] = i[0];
        for (int k = 1; k < o.Length; k++) o[k] = i[2 * k] + i[2 * k - 1];
    }

    private static void SumC(ReadOnlySpan<int> i, Span<int> o)
    {
        i = i[..(2 * o.Length)];
        for (int k = 0; k < o.Length; k++) o[k] = i[2 * k];
    }

    private static void SumD(ReadOnlySpan<int> i, Span<int> o)
    {
        i = i[..(2 * o.Length)];
        o[0] = i[1];
        for (int k = 1; k < o.Length; k++) o[k] = i[2 * k - 1] + i[2 * k + 1];
    }

    /// <summary>dct_a and dct_b.</summary>
    private static void Dct(ReadOnlySpan<int> cos, ReadOnlySpan<int> input, Span<int> output)
    {
        input = input[..8];
        for (int i = 0; i < 8; i++)
        {
            var c = cos.Slice(i * 8, 8);
            long res = 1 << 22;
            for (int j = 0; j < 8; j++) res += (long)c[j] * input[j];
            output[i] = (int)(res >> 23);
        }
    }

    /// <summary>mod_a, mod_c, mod64_a and mod64_c.</summary>
    private static void ModSumDiff(ReadOnlySpan<int> cos, ReadOnlySpan<int> input, Span<int> output)
    {
        int h = cos.Length / 2;
        for (int i = 0; i < h; i++) output[i] = DcaDsp.Mul(cos[i], input[i] + input[h + i], 23);
        for (int i = h, k = h - 1; i < 2 * h; i++, k--) output[i] = DcaDsp.Mul(cos[i], input[k] - input[h + k], 23);
    }

    /// <summary>mod_b and mod64_b.</summary>
    private static void ModScaled(ReadOnlySpan<int> cos, Span<int> input, Span<int> output)
    {
        int h = cos.Length;
        for (int i = 0; i < h; i++) input[h + i] = DcaDsp.Mul(cos[i], input[h + i], 23);
        for (int i = 0; i < h; i++) output[i] = input[i] + input[h + i];
        for (int i = h, k = h - 1; i < 2 * h; i++, k--) output[i] = input[k] - input[h + k];
    }

    private static void Clip(Span<int> v)
    {
        Vector256<int> max = Vector256.Create((1 << 23) - 1), min = Vector256.Create(-(1 << 23));
        for (int i = 0; i + 8 <= v.Length; i += 8) Vector256.Min(Vector256.Max(Vector256.Create((ReadOnlySpan<int>)v.Slice(i, 8)), min), max).CopyTo(v.Slice(i, 8));
    }

    private static int Prepare(ReadOnlySpan<int> input, Span<int> a)
    {
        int mag = 0;
        for (int i = 0; i < input.Length; i++) mag += (input[i] ^ input[i] >> 31) - (input[i] >> 31);
        int shift = mag > 0x400000 ? 2 : 0, round = shift > 0 ? 1 << (shift - 1) : 0;
        for (int i = 0; i < a.Length; i++) a[i] = (input[i] + round) >> shift;
        return shift;
    }

    private static void Finish(Span<int> b, Span<int> output, int shift)
    {
        int n = b.Length;
        for (int i = 0; i < n; i++) b[i] = DcaDsp.Clip23(b[i] << shift);
        for (int i = 0, k = n - 1; i < n / 2; i++, k--)
        {
            output[i] = DcaDsp.Clip23(b[i] - b[k]);
            output[n / 2 + i] = DcaDsp.Clip23(b[i] + b[k]);
        }
    }

    public static void ImdctHalf32(Span<int> output, ReadOnlySpan<int> input)
    {
        Span<int> a = stackalloc int[32], b = stackalloc int[32];
        int shift = Prepare(input, a);
        SumA(a, b[..16]);
        SumB(a, b[16..]);
        Clip(b);
        SumA(b, a[..8]);
        SumB(b, a.Slice(8, 8));
        SumC(b[16..], a.Slice(16, 8));
        SumD(b[16..], a[24..]);
        Clip(a);
        Dct(CosA, a, b);
        Dct(CosB, a[8..], b[8..]);
        Dct(CosB, a[16..], b[16..]);
        Dct(CosB, a[24..], b[24..]);
        Clip(b);
        ModSumDiff(ModA, b, a);
        ModScaled(ModB, b[16..], a[16..]);
        Clip(a);
        ModSumDiff(ModC, a, b);
        Finish(b, output, shift);
    }

    public static void ImdctHalf64(Span<int> output, ReadOnlySpan<int> input)
    {
        Span<int> a = stackalloc int[64], b = stackalloc int[64];
        int shift = Prepare(input, a);
        SumA(a, b[..32]);
        SumB(a, b[32..]);
        Clip(b);
        SumA(b, a[..16]);
        SumB(b, a.Slice(16, 16));
        SumC(b[32..], a.Slice(32, 16));
        SumD(b[32..], a[48..]);
        Clip(a);
        SumA(a, b[..8]);
        SumB(a, b.Slice(8, 8));
        for (int i = 16; i < 64; i += 16)
        {
            SumC(a[i..], b.Slice(i, 8));
            SumD(a[i..], b.Slice(i + 8, 8));
        }
        Clip(b);
        Dct(CosA, b, a);
        for (int i = 8; i < 64; i += 8) Dct(CosB, b[i..], a[i..]);
        Clip(a);
        ModSumDiff(ModA, a, b);
        for (int i = 16; i < 64; i += 16) ModScaled(ModB, a[i..], b[i..]);
        Clip(b);
        ModSumDiff(Mod64A, b, a);
        ModScaled(Mod64B, b[32..], a[32..]);
        Clip(a);
        ModSumDiff(Mod64C, a, b);
        Finish(b, output, shift);
    }
}
