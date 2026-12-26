// Port of the filter generation in libswscale/utils.c (initFilter).
using System.Buffers;
using SharpFF.Util;

namespace SharpFF.SwScale;

/// <summary>A scaling filter: <c>Size</c> coefficients and one source position per output sample.</summary>
internal sealed class SwsFilter(short[] coeffs, int[] pos, int size)
{
    public readonly short[] Coeffs = coeffs;
    public readonly int[] Pos = pos;
    public readonly int Size = size;
}

internal static class FilterInit
{
    private const int MaxFilterSize = 256;
    private const double MaxReduceCutoff = 0.002;

    private static double SplineCoeff(double a, double b, double c, double d, double dist)
    {
        while (dist > 1.0)
        {
            (a, b, c, d) = (0.0, b + 2.0 * c + 3.0 * d, c + 3.0 * d, -b - 3.0 * c - 6.0 * d);
            dist -= 1.0;
        }
        return ((d * dist + c) * dist + b) * dist + a;
    }

    public static int LocalPos(int sub, int pos)
    {
        if (pos == -1 || pos <= -513) pos = (128 << sub) - 128;
        return (pos + 128) >> sub;
    }

    public static int CenterOffset(int sub, int pos) => (LocalPos(sub, pos) - 128) * (1 << sub);

    private static SharpFFException Fail() => SharpFFException.InvalidArgument("sws: initFilter failed");

    private static void Validate(SwsFlags scaler, double p0, double p1)
    {
        const double Def = ScalerOptions.DefaultParam;
        switch (scaler)
        {
            case SwsFlags.Bicubic:
                double b = p0 != Def ? p0 : 0.0, c = p1 != Def ? p1 : 0.6, lim = Math.ScaleB(1, 63) / (1 << 24);
                if (!(double.IsFinite(b) && double.IsFinite(c) && Math.Abs(b) < lim && Math.Abs(c) < lim)) throw Fail();
                break;
            case SwsFlags.Lanczos:
                double p = p0 != Def ? p0 : 3.0;
                if (!(p > 0.0 && p <= 25.0)) throw Fail();
                break;
            case SwsFlags.Gauss:
                if (!double.IsFinite(p0)) throw Fail();
                break;
            case SwsFlags.Experimental:
                double a = p0 != Def ? p0 : 1.0;
                if (!(a > 0.0 && double.IsFinite(a))) throw Fail();
                break;
        }
    }

    /// <summary>initFilter; returns null for RETCODE_USE_CASCADE.</summary>
    public static SwsFilter? Create(int xInc, int srcW, int dstW, int filterAlign, int one, SwsFlags scaler, SwsFlags flags,
        double p0, double p1, int srcPos, int dstPos)
    {
        const double Def = ScalerOptions.DefaultParam;
        Validate(scaler, p0, p1);
        long fone = 1L << (54 - Math.Min(srcW / dstW > 0 ? MathUtil.Log2((uint)(srcW / dstW)) : 0, 8));
        var filterPos = new int[dstW];
        int filterSize;
        long[] filter;
        if (Math.Abs(xInc - 0x10000) < 10 && srcPos == dstPos)
        {
            filterSize = 1;
            filter = new long[dstW];
            for (int i = 0; i < dstW; i++) { filter[i] = fone; filterPos[i] = i; }
        }
        else if (scaler == SwsFlags.Point)
        {
            filterSize = 1;
            filter = new long[dstW];
            long x = ((dstPos * (long)xInc) >> 8) - ((srcPos * 0x8000L) >> 7);
            for (int i = 0; i < dstW; i++)
            {
                filterPos[i] = (int)((x + (1 << 15)) >> 16);
                filter[i] = fone;
                x += xInc;
            }
        }
        else if ((xInc <= 1 << 16 && scaler == SwsFlags.Area) || scaler == SwsFlags.FastBilinear)
        {
            filterSize = 2;
            filter = new long[dstW * 2];
            long x = ((dstPos * (long)xInc) >> 8) - ((srcPos * 0x8000L) >> 7);
            for (int i = 0; i < dstW; i++)
            {
                int xx = (int)((x - (1 << 15) + (1 << 15)) >> 16);
                filterPos[i] = xx;
                for (int j = 0; j < 2; j++, xx++)
                    filter[i * 2 + j] = Math.Max(fone - Math.Abs((long)xx * (1 << 16) - x) * (fone >> 16), 0);
                x += xInc;
            }
        }
        else
        {
            int sizeFactor = scaler switch
            {
                SwsFlags.Area => 1, SwsFlags.Bicubic => 4, SwsFlags.Bilinear => 2, SwsFlags.Gauss => 8, SwsFlags.Sinc => 20,
                SwsFlags.Spline => 20, SwsFlags.Experimental => 8,
                SwsFlags.Lanczos => p0 != Def ? (int)Math.Ceiling(2 * p0) : 6,
                _ => throw Fail(),
            };
            if (sizeFactor > 50) throw Fail();
            filterSize = xInc <= 1 << 16 ? 1 + sizeFactor : (int)(1 + ((long)sizeFactor * srcW + dstW - 1) / dstW);
            filterSize = Math.Max(Math.Min(filterSize, srcW - 2), 1);
            if ((long)dstW * filterSize > 1 << 28) throw Fail();
            filter = new long[dstW * filterSize];
            long x = ((dstPos * (long)xInc) >> 7) - ((srcPos * 0x10000L) >> 7);
            long B = (long)((p0 != Def ? p0 : 0) * (1 << 24)), C = (long)((p1 != Def ? p1 : 0.6) * (1 << 24));
            for (int i = 0; i < dstW; i++)
            {
                int xx = (int)((x - (filterSize - 2) * (1L << 16)) / (1 << 17));
                filterPos[i] = xx;
                for (int j = 0; j < filterSize; j++, xx++)
                {
                    long d = Math.Abs((long)xx * (1 << 17) - x) << 13;
                    if (xInc > 1 << 16) d = d * dstW / srcW;
                    double fd = d * (1.0 / (1 << 30));
                    long coeff;
                    switch (scaler)
                    {
                        case SwsFlags.Bicubic:
                            if (d >= 1L << 31) coeff = 0;
                            else
                            {
                                long dd = (d * d) >> 30, ddd = (dd * d) >> 30;
                                if (Math.Abs(B) <= 1 << 24 && Math.Abs(C) <= 1 << 24)
                                {
                                    coeff = d < 1L << 30
                                        ? (12 * (1 << 24) - 9 * B - 6 * C) * ddd + (-18 * (1 << 24) + 12 * B + 6 * C) * dd + (6 * (1 << 24) - 2 * B) * (1 << 30)
                                        : (-B - 6 * C) * ddd + (6 * B + 30 * C) * dd + (-12 * B - 48 * C) * d + (8 * B + 24 * C) * (1 << 30);
                                }
                                else
                                {
                                    double v = d < 1L << 30
                                        ? (12.0 * (1 << 24) - 9.0 * B - 6.0 * C) * ddd + (-18.0 * (1 << 24) + 12.0 * B + 6.0 * C) * dd + (6.0 * (1 << 24) - 2.0 * B) * (1 << 30)
                                        : (-B - 6.0 * C) * ddd + (6.0 * B + 30.0 * C) * dd + (-12.0 * B - 48.0 * C) * d + (8.0 * B + 24.0 * C) * (1 << 30);
                                    if (!double.IsFinite(v) || Math.Abs(v) >= Math.ScaleB(1, 62)) throw Fail();
                                    coeff = (long)v;
                                }
                            }
                            coeff /= (1L << 54) / fone;
                            break;
                        case SwsFlags.Experimental:
                            double A = p0 != Def ? p0 : 1.0;
                            double cc = fd < 1.0 ? Math.Cos(fd * Math.PI) : -1.0;
                            cc = cc < 0.0 ? -Math.Pow(-cc, A) : Math.Pow(cc, A);
                            coeff = (long)((cc * 0.5 + 0.5) * fone);
                            break;
                        case SwsFlags.Area:
                            long d2 = d - (1 << 29);
                            if (d2 * xInc < -(1L << (29 + 16))) coeff = 1L << (30 + 16);
                            else if (d2 * xInc < 1L << (29 + 16)) coeff = -d2 * xInc + (1L << (29 + 16));
                            else coeff = 0;
                            coeff *= fone >> (30 + 16);
                            break;
                        case SwsFlags.Gauss:
                            double value = CMath.Exp2(-(p0 != Def ? p0 : 3.0) * fd * fd) * fone;
                            if (!double.IsFinite(value) || value >= Math.ScaleB(1, 62)) throw Fail();
                            coeff = (long)value;
                            break;
                        case SwsFlags.Sinc:
                            coeff = (long)((d != 0 ? Math.Sin(fd * Math.PI) / (fd * Math.PI) : 1.0) * fone);
                            break;
                        case SwsFlags.Lanczos:
                            double p = p0 != Def ? p0 : 3.0;
                            coeff = fd > p ? 0 : (long)((d != 0 ? Math.Sin(fd * Math.PI) * Math.Sin(fd * Math.PI / p) / (fd * fd * Math.PI * Math.PI / p) : 1.0) * fone);
                            break;
                        case SwsFlags.Bilinear:
                            coeff = Math.Max((1 << 30) - d, 0) * (fone >> 30);
                            break;
                        default: // Spline
                            const double P = -2.196152422706632;
                            coeff = (long)(SplineCoeff(1.0, 0.0, P, -P - 1.0, fd) * fone);
                            break;
                    }
                    filter[i * filterSize + j] = coeff;
                }
                x += 2L * xInc;
            }
        }

        int filter2Size = filterSize;
        var filter2 = filter;

        // step 1: find the needed size, dropping near-zero coefficients on the left
        int minFilterSize = 0;
        double cut = MaxReduceCutoff * fone;
        for (int i = dstW - 1; i >= 0; i--)
        {
            int min = filter2Size;
            var row = filter2.AsSpan(i * filter2Size, filter2Size);
            long cutOff = 0;
            for (int j = 0; j < filter2Size; j++)
            {
                cutOff += Math.Abs(row[0]);
                if (cutOff > cut) break;
                if (i < dstW - 1 && filterPos[i] >= filterPos[i + 1]) break;
                row[1..].CopyTo(row);
                row[^1] = 0;
                filterPos[i]++;
            }
            cutOff = 0;
            for (int j = filter2Size - 1; j > 0; j--)
            {
                cutOff += Math.Abs(row[j]);
                if (cutOff > cut) break;
                min--;
            }
            if (min > minFilterSize) minFilterSize = min;
        }

        if (minFilterSize == 1 && filterAlign == 2) filterAlign = 1;
        filterSize = (minFilterSize + (filterAlign - 1)) & ~(filterAlign - 1);
        if (filterSize >= MaxFilterSize * 16 / ((flags & SwsFlags.AccurateRnd) != 0 ? 24 : 16)) return null;

        filter = new long[dstW * filterSize];
        long maxCoeff = long.MaxValue / 2 / filterSize;
        for (int i = 0; i < dstW; i++)
        {
            for (int j = 0; j < filterSize; j++)
            {
                long coeff = j >= filter2Size ? 0 : filter2[i * filter2Size + j];
                if ((flags & SwsFlags.BitExact) != 0 && j >= minFilterSize) coeff = 0;
                if (coeff < -maxCoeff || coeff > maxCoeff) throw Fail();
                filter[i * filterSize + j] = coeff;
            }
        }

        // fix borders
        for (int i = 0; i < dstW; i++)
        {
            var row = filter.AsSpan(i * filterSize, filterSize);
            if (filterPos[i] < 0)
            {
                for (int j = 1; j < filterSize; j++)
                {
                    int left = Math.Max(j + filterPos[i], 0);
                    long v = row[j];
                    row[left] += v;
                    row[j] = 0;
                }
                filterPos[i] = 0;
            }
            if (filterPos[i] + filterSize > srcW)
            {
                int shift = filterPos[i] + Math.Min(filterSize - srcW, 0);
                long acc = 0;
                for (int j = filterSize - 1; j >= 0; j--)
                {
                    if (filterPos[i] + j >= srcW)
                    {
                        acc += row[j];
                        row[j] = 0;
                    }
                }
                for (int j = filterSize - 1; j >= 0; j--) row[j] = j < shift ? 0 : row[j - shift];
                filterPos[i] -= shift;
                row[srcW - 1 - filterPos[i]] += acc;
            }
        }

        int outSize = Math.Min(filterSize, MathUtil.Align(srcW, filterAlign));
        var outFilter = new short[dstW * outSize];
        for (int i = 0; i < dstW; i++)
        {
            var row = filter.AsSpan(i * filterSize, filterSize);
            long error = 0, sum = 0;
            foreach (long v in row) sum += v;
            sum = (sum + one / 2) / one;
            if (sum == 0) sum = 1;
            for (int j = 0; j < outSize; j++)
            {
                long v = row[j] + error;
                long intV = CMath.RoundedDiv(v, sum);
                if (intV is < short.MinValue or > short.MaxValue) throw Fail();
                outFilter[i * outSize + j] = (short)intV;
                error = v - intV * sum;
            }
        }
        return new SwsFilter(outFilter, filterPos, outSize);
    }
}

internal static class CMath
{
    /// <summary>ROUNDED_DIV of libavutil.</summary>
    public static long RoundedDiv(long a, long b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

    public static double Exp2(double x) => Math.Pow(2, x);
}
