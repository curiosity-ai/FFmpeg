// Port of libavfilter/wavelet97.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>The undecimated 9/7 wavelet.</summary>
internal sealed class Undecimated97(int maxLength, int maxStep)
{
    private const double R = 1.41421356237309504880;
    private static readonly double[] Lf = [0.6029490182363579 * R, 0.2668641184428723 * R, -0.07822326652898785 * R, -0.01686411844287495 * R, 0.02674875741080976 * R];
    private static readonly double[] Hf = [1.115087052456994 / R, -0.5912717631142470 / R, -0.05754352622849957 / R, 0.09127176311424948 / R, 0];
    private static readonly double[] Li = [1.115087052456994 / R, 0.5912717631142470 / R, -0.05754352622849957 / R, -0.09127176311424948 / R, 0];
    private static readonly double[] Hi = [0.6029490182363579 * R, -0.2668641184428723 * R, -0.07822326652898785 * R, 0.01686411844287495 * R, 0.02674875741080976 * R];

    private readonly float[] _a = new float[maxLength + 8 * maxStep + 8], _b = new float[maxLength + 8 * maxStep + 8];

    private static int Mirror(int x, int w)
    {
        if (w == 0) return 0;
        while ((uint)x > (uint)w)
        {
            x = -x;
            if (x < 0) x += 2 * w;
        }
        return x;
    }

    /// <summary>The position i steps away, mirrored within the samples that have the same remainder modulo step.</summary>
    private static int At(int x, int i, int step, int n)
    {
        int r = x % step;
        return r + step * Mirror(x / step + i, (n - r + step - 1) / step - 1);
    }

    /// <summary>One filtered line (as double) from the line itself and its neighbours at distances 1 to 4.</summary>
    private static Vector256<double> Sum(ReadOnlySpan<float> s, ReadOnlySpan<int> at, int x, double[] c)
    {
        var sum = L(s, at[4] + x) * Vector256.Create(c[0]);
        for (int i = 1; i <= 4; i++) sum += Vector256.Create(c[i]) * Vector256.WidenLower((Vector128.Create(s.Slice(at[4 - i] + x, 4)) + Vector128.Create(s.Slice(at[4 + i] + x, 4))).ToVector256());
        return sum;
        static Vector256<double> L(ReadOnlySpan<float> s, int i) => Vector256.WidenLower(Vector128.Create(s.Slice(i, 4)).ToVector256());
    }

    private static double Sum1(ReadOnlySpan<float> s, ReadOnlySpan<int> at, int x, double[] c)
    {
        double sum = s[at[4] + x] * c[0];
        for (int i = 1; i <= 4; i++) sum += c[i] * (s[at[4 - i] + x] + s[at[4 + i] + x]);
        return sum;
    }

    private static Vector128<float> F(Vector256<double> v) => Vector256.Narrow(v, v).GetLower();

    private static void SplitLine(Span<float> l, Span<float> h, ReadOnlySpan<float> s, ReadOnlySpan<int> at)
    {
        int x = 0;
        for (; x <= l.Length - 4; x += 4)
        {
            F(Sum(s, at, x, Lf)).CopyTo(l[x..]);
            F(Sum(s, at, x, Hf)).CopyTo(h[x..]);
        }
        for (; x < l.Length; x++) (l[x], h[x]) = ((float)Sum1(s, at, x, Lf), (float)Sum1(s, at, x, Hf));
    }

    private static void JoinLine(Span<float> d, ReadOnlySpan<float> l, ReadOnlySpan<float> h, ReadOnlySpan<int> at)
    {
        int x = 0;
        for (; x <= d.Length - 4; x += 4) F((Sum(l, at, x, Li) + Sum(h, at, x, Hi)) * Vector256.Create(0.5)).CopyTo(d[x..]);
        for (; x < d.Length; x++) d[x] = (float)((Sum1(l, at, x, Li) + Sum1(h, at, x, Hi)) * 0.5);
    }

    private static void Extend(ReadOnlySpan<float> s, Span<float> d, int step)
    {
        int n = s.Length, pad = 4 * step;
        s.CopyTo(d[pad..]);
        for (int r = 0; r < step; r++)
            for (int i = 1, count = (n - r + step - 1) / step; i <= 4; i++)
            {
                d[pad + r - i * step] = s[At(r, -i, step, n)];
                int last = r + (count - 1) * step;
                d[pad + last + i * step] = s[At(last, i, step, n)];
            }
    }

    private static void Offsets(Span<int> at, int y, int step, int n, int stride)
    {
        for (int i = -4; i <= 4; i++) at[4 + i] = At(y, i, step, n) * stride;
    }

    public void Decompose(float[][] dst, float[] src, float[] t0, float[] t1, int stride, int step, int w, int h)
    {
        Span<int> at = stackalloc int[9];
        for (int i = 0; i < 9; i++) at[i] = i * step;
        for (int y = 0; y < h; y++)
        {
            Extend(src.AsSpan(y * stride, w), _a, step);
            SplitLine(t0.AsSpan(y * stride, w), t1.AsSpan(y * stride, w), _a, at);
        }
        for (int y = 0; y < h; y++)
        {
            Offsets(at, y, step, h, stride);
            SplitLine(dst[0].AsSpan(y * stride, w), dst[1].AsSpan(y * stride, w), t0, at);
            SplitLine(dst[2].AsSpan(y * stride, w), dst[3].AsSpan(y * stride, w), t1, at);
        }
    }

    public void Compose(float[] dst, float[][] src, float[] t0, float[] t1, int stride, int step, int w, int h)
    {
        Span<int> at = stackalloc int[9];
        for (int y = 0; y < h; y++)
        {
            Offsets(at, y, step, h, stride);
            JoinLine(t0.AsSpan(y * stride, w), src[0], src[1], at);
            JoinLine(t1.AsSpan(y * stride, w), src[2], src[3], at);
        }
        for (int i = 0; i < 9; i++) at[i] = i * step;
        for (int y = 0; y < h; y++)
        {
            Extend(t0.AsSpan(y * stride, w), _a, step);
            Extend(t1.AsSpan(y * stride, w), _b, step);
            JoinLine(dst.AsSpan(y * stride, w), _a, _b, at);
        }
    }
}
