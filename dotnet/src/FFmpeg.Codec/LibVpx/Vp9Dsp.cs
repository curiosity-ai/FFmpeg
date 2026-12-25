// Port of libvpx vpx_dsp/{sad,variance,subtract,avg}.c, vp9/common/vp9_{reconinter.h,reconintra.c} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.Vpx;

namespace FFmpeg.Codec.LibVpx;

/// <summary>
/// Everything that touches samples, for one bit depth. Offsets and strides count samples. Variances of 10 and 12 bit video are scaled to 8 bit.
/// </summary>
internal abstract class Vp9Dsp
{
    public static Vp9Dsp Create(int depth, bool high) => !high ? new Vp9Dsp<Px8>() : depth == 10 ? new Vp9Dsp<Px10>() : new Vp9Dsp<Px12>();

    /// <summary>High: more than 8 bits.</summary>
    protected Vp9Dsp(int depth, int size) => (Depth, SampleShift, High) = (depth, size - 1, depth > 8);

    public readonly int Depth, SampleShift;
    public readonly bool High;

    public abstract int Get(byte[] a, int i);
    /// <summary>The sum of absolute differences times <paramref name="times"/>, scaled to 8 bits per sample.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Sad(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, int times = 1) =>
        !High ? VpxDsp.Sad(a, ao, asx, b, bo, bs, w, h) * times : SadHigh(a, ao, asx, b, bo, bs, w, h, times);
    protected abstract int SadHigh(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, int times);
    /// <summary>The same for four blocks. Values from <paramref name="limit"/> on may be too small, but not below it.</summary>
    public abstract Vector128<int> Sad4(byte[] a, int ao, int asx, byte[] b, Vector128<int> at, int bs, int w, int h, int limit = int.MaxValue, int times = 1);
    /// <summary>The same for the eight neighbours of <paramref name="at"/> at a distance: above, below, left, right, and diagonally in the order of the rows.</summary>
    public abstract void SadAround(byte[] a, int ao, int asx, byte[] b, int at, int stride, int len, int times, int w, int h, int limit, ref Vector256<int> sads);
    /// <summary>The variance functions' sums: vpx_get*var and vpx_*variance.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Variance(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, out uint sse, out int sum)
    {
        if (!High) VpxDsp.Variance(a, ao, asx, b, bo, bs, w, h, out sse, out sum);
        else VarianceHigh(a, ao, asx, b, bo, bs, w, h, out sse, out sum);
    }

    protected abstract void VarianceHigh(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, out uint sse, out int sum);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Subtract(int h, int w, Span<short> diff, int stride, byte[] a, int ao, int asx, byte[] b, int bo, int bs)
    {
        if (!High) VpxDsp.Subtract(h, w, diff, stride, a, ao, asx, b, bo, bs);
        else SubtractHigh(h, w, diff, stride, a, ao, asx, b, bo, bs);
    }

    protected abstract void SubtractHigh(int h, int w, Span<short> diff, int stride, byte[] a, int ao, int asx, byte[] b, int bo, int bs);
    public abstract void Average(byte[] dst, byte[] pred, int w, int h, byte[] src, int s, int ss);
    protected abstract void Bilinear(byte[] src, int s, int ss, int step, byte[] dst, int w, int h, int f);
    /// <summary>inter_predictor and vpx_convolve*: <paramref name="mx"/> and <paramref name="my"/> are in sixteenths of a sample.</summary>
    public abstract void Inter(byte[] src, int s, int ss, byte[] dst, int d, int ds, int w, int h, int filter, int mx, int my, bool average);
    public abstract void Copy(byte[] src, int s, int ss, byte[] dst, int d, int ds, int w, int h);
    /// <summary>The inverse transform; <paramref name="tx"/> 4 is the lossless one. The coefficients stay as they are.</summary>
    public abstract void InverseAdd(int tx, int type, byte[] dst, int d, int ds, int[] coeff, int c, int eob);
    /// <summary>build_intra_predictors; the edges come from <paramref name="r"/>.</summary>
    public abstract void Intra(int mode, int tx, byte[] src, int r, int rs, byte[] dst, int d, int ds, in IntraEdges e);
    public abstract int Sum8x8(byte[] a, int i, int stride);
    public abstract int Sum4x4(byte[] a, int i, int stride);
    public abstract void MinMax8x8(byte[] a, int i, int asx, byte[] b, int j, int bs, out int min, out int max);

    public int Avg8x8(byte[] a, int i, int stride) => Sum8x8(a, i, stride) + 32 >> 6;
    public int Avg4x4(byte[] a, int i, int stride) => Sum4x4(a, i, stride) + 8 >> 4;

    private readonly byte[] _avg = new byte[64 * 64 * 2], _bil1 = new byte[64 * 65 * 2 + 64], _bil2 = new byte[64 * 64 * 2 + 64];
    protected readonly byte[] Flat = MakeFlat(128);

    private static byte[] MakeFlat(byte v)
    {
        var a = new byte[64 * 2];
        Array.Fill(a, v);
        return a;
    }

    public int SadAvg(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, byte[] second)
    {
        Average(_avg, second, w, h, b, bo, bs);
        return Sad(a, ao, asx, _avg, 0, w, w, h);
    }

    /// <summary>vpx_sad_skip_*: only every second row, times two.</summary>
    public int SadSkip(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h) => Sad(a, ao, 2 * asx, b, bo, 2 * bs, w, h / 2, 2);

    public uint Variance(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, out uint sse)
    {
        Variance(a, ao, asx, b, bo, bs, w, h, out sse, out int sum);
        uint mean = (uint)((long)sum * sum >> BitOperations.Log2((uint)(w * h)));
        // the rounding to 8 bits can make it negative
        return High && mean > sse ? 0 : sse - mean;
    }

    /// <summary>vpx_mse*.</summary>
    public uint Mse(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h)
    {
        Variance(a, ao, asx, b, bo, bs, w, h, out uint sse, out _);
        return sse;
    }

    /// <summary>vpx_sub_pixel_variance and, with a second prediction, vpx_sub_pixel_avg_variance; offsets are in eighths of a sample.</summary>
    public uint SubpelVariance(byte[] src, int s, int ss, int x, int y, byte[] r, int ro, int rs, int w, int h, out uint sse, byte[]? second = null)
    {
        if (!High && (x | y) != 0)
        {
            VpxDsp.SubpelVariance(src, s, ss, x, y, r, ro, rs, w, h, second, out sse, out int sum);
            return sse - (uint)((long)sum * sum >> BitOperations.Log2((uint)(w * h)));
        }
        if (x != 0)
        {
            Bilinear(src, s, ss, 1, _bil1, w, h + (y != 0 ? 1 : 0), x);
            (src, s, ss) = (_bil1, 0, w);
        }
        if (y != 0)
        {
            Bilinear(src, s, ss, ss, _bil2, w, h, y);
            (src, s, ss) = (_bil2, 0, w);
        }
        if (second != null)
        {
            Average(_avg, second, w, h, src, s, ss);
            (src, s, ss) = (_avg, 0, w);
        }
        return Variance(src, s, ss, r, ro, rs, w, h, out sse);
    }
}

/// <summary>Where the edges of an intra predicted block come from.</summary>
internal struct IntraEdges
{
    public bool Top, Left, Right;
    /// <summary>Rows and columns from the block to the end of the picture; what is behind it repeats the last sample.</summary>
    public int Rows, Cols;
}

internal sealed class Vp9Dsp<P>() : Vp9Dsp(P.Depth, P.Size) where P : struct, IPixel
{
    private readonly Vp9Mc _mc = new();
    private readonly Vp9Itxfm _itxfm = new();
    private readonly Vp9Intra _intra = new();
    private readonly int[] _coef = new int[1024];
    private readonly byte[] _left = new byte[32 * 2 + 64], _top = new byte[64 * 2 + 128];
    private const int TopStart = 32;

    public override int Get(byte[] a, int i) => P.Get(a, i * P.Size);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load16(byte[] a, int i) => Vector256.Create(new ReadOnlySpan<byte>(a, 2 * i, 32)).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load8(byte[] a, int i) => Simd.Load16(a, 2 * i).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4(byte[] a, int i) => Simd.Load8(a, 2 * i).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row(byte[] a, int i, int w) => w >= 16 ? Load16(a, i) : (w == 8 ? Load8(a, i) : Load4(a, i)).ToVector256();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow(byte[] a, int i, Vector256<short> v, int w)
    {
        if (w >= 16) v.AsByte().CopyTo(new Span<byte>(a, 2 * i, 32));
        else if (w == 8) Simd.Store16(a, 2 * i, v.GetLower().AsByte());
        else Simd.Store8(a, 2 * i, v.GetLower().AsByte());
    }

    protected override int SadHigh(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, int times)
    {
        Vector256<int> sum = default;
        for (int y = 0; y < h; y++, ao += asx, bo += bs)
            for (int x = 0; x < w; x += 16)
            {
                var d = Vector256.Abs(Row(a, ao + x, w) - Row(b, bo + x, w));
                sum += Vector256.WidenLower(d) + Vector256.WidenUpper(d);
            }
        return Vector256.Sum(sum) * times >> P.Depth - 8;
    }

    public override Vector128<int> Sad4(byte[] a, int ao, int asx, byte[] b, Vector128<int> at, int bs, int w, int h, int limit = int.MaxValue, int times = 1)
    {
        if (P.Size == 1)
            return times == 1 ? VpxDsp.Sad4(a, ao, asx, b, at, bs, w, h, limit) : VpxDsp.Sad4(a, ao, asx, b, at, bs, w, h, (limit >> 1) + (limit & 1)) << 1;
        return Vector128.Create(Sad(a, ao, asx, b, at[0], bs, w, h, times), Sad(a, ao, asx, b, at[1], bs, w, h, times), Sad(a, ao, asx, b, at[2], bs, w, h, times),
            Sad(a, ao, asx, b, at[3], bs, w, h, times));
    }

    public override void SadAround(byte[] a, int ao, int asx, byte[] b, int at, int stride, int len, int times, int w, int h, int limit, ref Vector256<int> sads)
    {
        if (P.Size == 1 && VpxDsp.SadNear(a, ao, asx, b, at, stride, len, times, w, h, ref sads)) return;
        int up = at - len * stride, down = at + len * stride, bs = stride * times;
        var near = Sad4(a, ao, asx, b, Vector128.Create(up, down, at - len, at + len), bs, w, h, limit, times);
        sads = Vector256.Create(near, Sad4(a, ao, asx, b, Vector128.Create(up - len, up + len, down - len, down + len), bs, w, h, limit, times));
    }

    protected override void VarianceHigh(byte[] a, int ao, int asx, byte[] b, int bo, int bs, int w, int h, out uint sse, out int sum)
    {
        long squares = 0;
        int total = 0;
        for (int y = 0; y < h; y++, ao += asx, bo += bs)
        {
            Vector256<int> s2 = default, s1 = default;
            for (int x = 0; x < w; x += 16)
            {
                var d = Row(a, ao + x, w) - Row(b, bo + x, w);
                Vector256<int> lo = Vector256.WidenLower(d), hi = Vector256.WidenUpper(d);
                s1 += lo + hi;
                s2 += lo * lo + hi * hi;
            }
            squares += (uint)Vector256.Sum(s2);
            total += Vector256.Sum(s1);
        }
        int bits = P.Depth - 8;
        sse = (uint)(squares + (1 << (2 * bits)) / 2 >> 2 * bits);
        sum = total + (1 << bits) / 2 >> bits;
    }

    protected override void SubtractHigh(int h, int w, Span<short> diff, int stride, byte[] a, int ao, int asx, byte[] b, int bo, int bs)
    {
        for (int y = 0, o = 0; y < h; y++, o += stride, ao += asx, bo += bs)
        {
            if (w >= 16) for (int x = 0; x < w; x += 16) (Load16(a, ao + x) - Load16(b, bo + x)).CopyTo(diff.Slice(o + x, 16));
            else if (w == 8) (Load8(a, ao) - Load8(b, bo)).CopyTo(diff.Slice(o, 8));
            else (Load4(a, ao) - Load4(b, bo)).GetLower().CopyTo(diff.Slice(o, 4));
        }
    }

    public override void Average(byte[] dst, byte[] pred, int w, int h, byte[] src, int s, int ss)
    {
        if (P.Size == 1)
        {
            VpxDsp.Average(dst, pred, w, h, src, s, ss);
            return;
        }
        for (int y = 0, d = 0; y < h; y++, d += w, s += ss)
            for (int x = 0; x < w; x += 16) StoreRow(dst, d + x, (Row(pred, d + x, w) + Row(src, s + x, w) + Vector256<short>.One) >> 1, w);
    }

    protected override void Bilinear(byte[] src, int s, int ss, int step, byte[] dst, int w, int h, int f)
    {
        if (P.Size == 1)
        {
            VpxDsp.Bilinear(src, s, ss, step, dst, 0, w, w, h, f);
            return;
        }
        var r = Vector256.Create((short)4);
        short a = (short)(8 - f), b = (short)f;
        for (int y = 0, d = 0; y < h; y++, s += ss, d += w)
            for (int x = 0; x < w; x += 16) StoreRow(dst, d + x, ((Row(src, s + x, w) * a + Row(src, s + x + step, w) * b + r).AsUInt16() >> 3).AsInt16(), w);
    }

    public override void Inter(byte[] src, int s, int ss, byte[] dst, int d, int ds, int w, int h, int filter, int mx, int my, bool average)
    {
        // the decoder's tables have the smooth filter first
        if (filter < 2) filter ^= 1;
        if (P.Size == 1 && w <= 8 && mx != 0 && my != 0 && Avx2.IsSupported)
        {
            if (average) _mc.PredictNarrow<Vp9Avg>(dst, d, ds, src, s, ss, w, h, filter, mx, my);
            else _mc.PredictNarrow<Vp9Put>(dst, d, ds, src, s, ss, w, h, filter, mx, my);
            return;
        }
        if (average) _mc.Predict<P, Vp9Avg>(dst, d * P.Size, ds * P.Size, src, s * P.Size, ss * P.Size, w, h, filter, mx, my);
        else _mc.Predict<P, Vp9Put>(dst, d * P.Size, ds * P.Size, src, s * P.Size, ss * P.Size, w, h, filter, mx, my);
    }

    public override void Copy(byte[] src, int s, int ss, byte[] dst, int d, int ds, int w, int h) =>
        _mc.Predict<P, Vp9Put>(dst, d * P.Size, ds * P.Size, src, s * P.Size, ss * P.Size, w, h, 0, 0, 0);

    public override void InverseAdd(int tx, int type, byte[] dst, int d, int ds, int[] coeff, int c, int eob)
    {
        if (eob == 1 && type == 0 && tx != 4)
        {
            // just the constant term
            _coef[0] = coeff[c];
            _itxfm.Add<P>(tx, 0, dst, d * P.Size, ds * P.Size, _coef, 0, 1, true);
            return;
        }
        // the function clears what it reads, and the coefficients are still needed
        int n = tx == 4 ? 16 : 16 << (2 * tx);
        if (tx is 2 or 3) n = Vp9Itxfm.Extent(tx, (type & 1) << 1 | type >> 1, eob) * (4 << tx);
        var from = coeff.AsSpan(c, n);
        if (n == 16) Vector512.Create((ReadOnlySpan<int>)from).CopyTo(_coef);
        else from.CopyTo(_coef);
        bool small = P.Size == 1;
        if (!small)
        {
            long sum = 0;
            foreach (int v in from) sum += Math.Abs(v);
            small = sum < Vp9Itxfm.SmallSum;
        }
        // the decoder numbers the types the other way round
        _itxfm.Add<P>(tx, (type & 1) << 1 | type >> 1, dst, d * P.Size, ds * P.Size, _coef, 0, eob, small);
    }

    /// <summary>The modes of the decoder's functions in the order of the bitstream.</summary>
    private static ReadOnlySpan<byte> Modes => [Vp9Intra.Dc, Vp9Intra.Vert, Vp9Intra.Hor, Vp9Intra.DiagDownLeft, Vp9Intra.DiagDownRight, Vp9Intra.VertRight,
        Vp9Intra.HorDown, Vp9Intra.HorUp, Vp9Intra.VertLeft, Vp9Intra.Tm];

    public override void Intra(int mode, int tx, byte[] src, int r, int rs, byte[] dst, int d, int ds, in IntraEdges e)
    {
        if (P.Size == 1 && tx == Vp9Const.Tx4x4 && e.Rows >= 4 && e.Cols >= 4)
        {
            VpxDsp.Intra4x4(mode, src, r, rs, dst, d, ds, e);
            return;
        }
        int n = 4 << tx, size = P.Size, b = 128 << (P.Depth - 8);
        bool needLeft = mode is not (Vp9Const.VPred or Vp9Const.D45Pred or Vp9Const.D63Pred), needTop = mode is not (Vp9Const.HPred or Vp9Const.D207Pred);
        bool upwards = mode == Vp9Const.D207Pred, needRight = mode is Vp9Const.D45Pred or Vp9Const.D63Pred;
        var left = _left;
        var top = _top;
        int t = TopStart * size, m = Modes[mode];
        if (mode == Vp9Const.DcPred)
        {
            if (!e.Left) m = e.Top ? Vp9Intra.TopDc : Vp9Intra.Dc128;
            else if (!e.Top) m = Vp9Intra.LeftDc;
        }
        if (needLeft)
        {
            if (P.Size == 1 && e.Left && e.Rows >= n)
            {
                var l = left.AsSpan(0, n);
                if (upwards) for (int y = 0, i = r - 1; y < l.Length; y++, i += rs) l[y] = src[i];
                else for (int y = l.Length - 1, i = r - 1; y >= 0; y--, i += rs) l[y] = src[i];
            }
            else for (int y = 0; y < n; y++)
            {
                int v = e.Left ? P.Get(src, (r + Math.Min(y, e.Rows - 1) * rs - 1) * size) : b + 1;
                P.Set(left, (upwards ? y : n - 1 - y) * size, v);
            }
        }
        if (needTop)
        {
            if (e.Top)
            {
                int above = r - rs, count = needRight && n == 4 && e.Right ? 8 : n, have = Math.Min(count, e.Cols);
                src.AsSpan(above * size, have * size).CopyTo(top.AsSpan(t));
                int last = P.Get(top, t + (have - 1) * size), end = needRight ? 2 * n : n;
                if (P.Size == 1) top.AsSpan(t + have, end - have).Fill((byte)last);
                else for (int x = have; x < end; x++) P.Set(top, t + x * size, last);
                P.Set(top, t - size, e.Left ? P.Get(src, (above - 1) * size) : b + 1);
            }
            else for (int x = -1; x < 2 * n; x++) P.Set(top, t + x * size, b - 1);
        }
        _intra.Predict<P>(m, dst, d * size, ds * size, left, 0, top, t, n);
    }

    public override int Sum8x8(byte[] a, int i, int stride)
    {
        if (P.Size == 1) return VpxDsp.Sum8x8(a, i, stride);
        Vector128<short> s = default;
        for (int y = 0; y < 8; y++, i += stride) s += Load8(a, i);
        // eight samples of 12 bits fill 15 bits
        return Vector128.Sum(Vector128.WidenLower(s) + Vector128.WidenUpper(s));
    }

    public override int Sum4x4(byte[] a, int i, int stride)
    {
        int s = 0;
        for (int y = 0; y < 4; y++, i += stride)
            for (int x = 0; x < 4; x++) s += Get(a, i + x);
        return s;
    }

    public override void MinMax8x8(byte[] a, int i, int asx, byte[] b, int j, int bs, out int min, out int max)
    {
        if (P.Size == 1)
        {
            VpxDsp.MinMax8x8(a, i, asx, b, j, bs, out min, out max);
            return;
        }
        (min, max) = (65535, 0);
        for (int y = 0; y < 8; y++, i += asx, j += bs)
            for (int x = 0; x < 8; x++)
            {
                int d = Math.Abs(Get(a, i + x) - Get(b, j + x));
                min = Math.Min(min, d);
                max = Math.Max(max, d);
            }
    }
}
