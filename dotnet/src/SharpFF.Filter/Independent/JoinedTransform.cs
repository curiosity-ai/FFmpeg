// The fast shifted transforms of fspp. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: Y. Arai, T. Agui, M. Nakajima, "A fast DCT-SQ scheme for images", Trans. IEICE E-71 (1988), in the form that is known from jfdctfst.c and
// jidctfst.c of the library of the Independent JPEG Group (notice in dotnet/licences/ijg.txt); the principle is that of ShiftedTransform.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Filter.Independent;

/// <summary>
/// The two or four grids of blocks that begin in the same rows. A block transform is one of the columns and one of the rows; that of the columns
/// does not depend on where the blocks begin, so it is made once, and back once from the sum of the grids. The scaled transforms need no
/// multiplications for their scale: forward and back give 64 times the samples, only the thresholds have the scale of their coefficient. Needs AVX2.
/// </summary>
internal sealed class JoinedTransform(int stride)
{
    private const int N = 8, Middle = 128;
    /// <summary>What is missing in the sums over all rows of grids, which are 64 times the samples less this.</summary>
    public const int Bias = 64 * Middle;

    private readonly short[] _spectrum = new short[N * stride], _kept = new short[N * stride];

    /// <summary>Half of the scale of each coefficient in 1/32768, for two blocks side by side.</summary>
    private static readonly short[] s_scales = Scales();

    private static short[] Scales()
    {
        var t = new short[128];
        for (int i = 0; i < t.Length; i++) t[i] = (short)Math.Round(16384 * Scale(i >> 4) * Scale(i & 7));
        return t;
        static double Scale(int k) => k == 0 ? 1 : Math.Sqrt(2) * Math.Cos(k * Math.PI / 16);
    }

    /// <param name="s">Samples, from the first row of the blocks on.</param>
    /// <param name="sum">Gets 8 times the samples less <see cref="Middle"/> added.</param>
    /// <param name="thresholds">In the scale of 8 times an orthonormal transform, for each 8 columns.</param>
    public void Run(ReadOnlySpan<short> s, Span<short> sum, int stride, int width, int first, int step, int[] thresholds)
    {
        int n = stride & ~15, end = width - N;
        var middle = Vector256.Create((short)Middle);
        for (int x = 0; x < n; x += 16)
        {
            var c = s[x..];
            Vector256<short> r0 = Load(c, 0), r1 = Load(c, stride), r2 = Load(c, 2 * stride), r3 = Load(c, 3 * stride);
            Vector256<short> r4 = Load(c, 4 * stride), r5 = Load(c, 5 * stride), r6 = Load(c, 6 * stride), r7 = Load(c, 7 * stride);
            Forward(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            var d = _spectrum.AsSpan(x);
            r0.CopyTo(d);
            r1.CopyTo(d[stride..]);
            r2.CopyTo(d[(2 * stride)..]);
            r3.CopyTo(d[(3 * stride)..]);
            r4.CopyTo(d[(4 * stride)..]);
            r5.CopyTo(d[(5 * stride)..]);
            r6.CopyTo(d[(6 * stride)..]);
            r7.CopyTo(d[(7 * stride)..]);
        }
        Array.Clear(_kept);
        for (int gx = first; gx < N; gx += step)
            for (int x = gx == 0 ? N : 0; x + gx < end; x += 2 * N)
            {
                int left = thresholds[x / N], right = x + N + gx < end ? thresholds[x / N + 1] : left;
                Rows(_spectrum.AsSpan(x + gx), _kept.AsSpan(x + gx), stride, left, right, step == 2 ? 3 : 2);
            }
        var half = Vector256.Create((short)4);
        for (int x = 0; x < n; x += 16)
        {
            ReadOnlySpan<short> c = _kept.AsSpan(x);
            Vector256<short> r0 = ShiftedTransform.At(c, 0) + half, r1 = ShiftedTransform.At(c, stride), r2 = ShiftedTransform.At(c, 2 * stride), r3 = ShiftedTransform.At(c, 3 * stride);
            Vector256<short> r4 = ShiftedTransform.At(c, 4 * stride), r5 = ShiftedTransform.At(c, 5 * stride), r6 = ShiftedTransform.At(c, 6 * stride), r7 = ShiftedTransform.At(c, 7 * stride);
            Inverse(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
            ShiftedTransform.AddAll(sum[x..], stride, r0 >> 3, r1 >> 3, r2 >> 3, r3 >> 3, r4 >> 3, r5 >> 3, r6 >> 3, r7 >> 3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector256<short> Load(ReadOnlySpan<short> c, int i) => ShiftedTransform.At(c, i) - middle << 1;
    }

    /// <summary>Transforms the rows of two blocks, drops small coefficients and transforms back.</summary>
    private static void Rows(ReadOnlySpan<short> s, Span<short> d, int stride, int left, int right, int shift)
    {
        Vector256<short> r0 = ShiftedTransform.At(s, 0), r1 = ShiftedTransform.At(s, stride), r2 = ShiftedTransform.At(s, 2 * stride), r3 = ShiftedTransform.At(s, 3 * stride);
        Vector256<short> r4 = ShiftedTransform.At(s, 4 * stride), r5 = ShiftedTransform.At(s, 5 * stride), r6 = ShiftedTransform.At(s, 6 * stride), r7 = ShiftedTransform.At(s, 7 * stride);
        ShiftedTransform.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Forward(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);

        var t = Vector256.Create(Vector128.Create((short)Math.Min(4 * left, short.MaxValue)), Vector128.Create((short)Math.Min(4 * right, short.MaxValue)));
        ReadOnlySpan<short> scales = s_scales.AsSpan(0, 128);
        var count = Vector128.CreateScalar((short)shift);
        var half = Vector256.Create((short)(1 << shift - 1));
        var first = Vector256.Create(-1, 0, 0, 0, 0, 0, 0, 0, -1, 0, 0, 0, 0, 0, 0, 0);
        var dc = Avx2.ShiftRightArithmetic(r0 + half, count) & first;
        r0 = Keep(r0, scales[..16]) & ~first;
        r1 = Keep(r1, scales.Slice(16, 16));
        r2 = Keep(r2, scales.Slice(32, 16));
        r3 = Keep(r3, scales.Slice(48, 16));
        r4 = Keep(r4, scales.Slice(64, 16));
        r5 = Keep(r5, scales.Slice(80, 16));
        r6 = Keep(r6, scales.Slice(96, 16));
        r7 = Keep(r7, scales.Slice(112, 16));
        if ((r0 | r1 | r2 | r3 | r4 | r5 | r6 | r7) == Vector256<short>.Zero)
        {
            var row = d[..16];
            (Vector256.Create((ReadOnlySpan<short>)row) + Avx2.Shuffle(dc.AsByte(), Vector256.Create((short)0x0100).AsByte()).AsInt16()).CopyTo(row);
            return;
        }
        r0 |= dc;
        Inverse(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ShiftedTransform.Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ShiftedTransform.AddAll(d, stride, r0, r1, r2, r3, r4, r5, r6, r7);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector256<short> Keep(Vector256<short> c, ReadOnlySpan<short> scale) =>
            Avx2.ShiftRightArithmetic(c + half, count) & Vector256.GreaterThan(Vector256.Abs(c), Avx2.MultiplyHighRoundScale(t, Vector256.Create(scale)));
    }

    /// <summary>Multiplies by a number below 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Times(Vector256<short> v, double factor) => Avx2.MultiplyHighRoundScale(v, Vector256.Create((short)(factor * 32768 + 0.5)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Forward(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector256<short> s07 = r0 + r7, d07 = r0 - r7, s16 = r1 + r6, d16 = r1 - r6, s25 = r2 + r5, d25 = r2 - r5, s34 = r3 + r4, d34 = r3 - r4;
        Vector256<short> outer = s07 + s34, inner = s16 + s25, difference = s07 - s34;
        r0 = outer + inner;
        r4 = outer - inner;
        var turned = Times(s16 - s25 + difference, 0.707106781);
        r2 = difference + turned;
        r6 = difference - turned;

        Vector256<short> a = d34 + d25, b = d25 + d16, c = d16 + d07;
        var common = Times(a - c, 0.382683433);
        var low = Times(a, 0.541196100) + common;
        var high = c + Times(c, 0.306562965) + common;
        b = Times(b, 0.707106781);
        Vector256<short> p = d07 + b, m = d07 - b;
        r5 = m + low;
        r3 = m - low;
        r1 = p + high;
        r7 = p - high;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Inverse(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector256<short> s04 = r0 + r4, d04 = r0 - r4, s26 = r2 + r6, d26 = r2 - r6;
        d26 = d26 + Times(d26, 0.414213562) - s26;
        Vector256<short> e0 = s04 + s26, e3 = s04 - s26, e1 = d04 + d26, e2 = d04 - d26;

        Vector256<short> s53 = r5 + r3, d53 = r5 - r3, s17 = r1 + r7, d17 = r1 - r7;
        var o0 = s17 + s53;
        var turned = s17 - s53;
        turned += Times(turned, 0.414213562);
        var common = d53 + d17;
        common += Times(common, 0.847759065);
        var o1 = common - (d53 << 1) - Times(d53, 0.613125930) - o0;
        var o2 = turned - o1;
        var o3 = d17 + Times(d17, 0.082392200) - common + o2;
        r0 = e0 + o0;
        r7 = e0 - o0;
        r1 = e1 + o1;
        r6 = e1 - o1;
        r2 = e2 + o2;
        r5 = e2 - o2;
        r4 = e3 + o3;
        r3 = e3 - o3;
    }
}
