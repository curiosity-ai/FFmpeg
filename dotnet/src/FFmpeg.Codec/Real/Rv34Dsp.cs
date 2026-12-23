// Port of libavcodec/rv34dsp.c, rv30dsp.c and rv40dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.H264;
using static FFmpeg.Codec.CPort.Lib;

namespace FFmpeg.Codec.Real;

/// <summary>RV34DSPContext.</summary>
internal sealed class Rv34Dsp
{
    private readonly byte[] _tmp = new byte[16 * 24];

    // ---------------------------------------------------------------- transforms

    /// <summary>One pass over the rows of a 4x4 block; the result is transposed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d, int m13, int m7, int m17, int round, int shift)
    {
        var r = Vector128.Create(round);
        var z0 = (a + c) * m13 + r;
        var z1 = (a - c) * m13 + r;
        var z2 = b * m7 - d * m17;
        var z3 = b * m17 + d * m7;
        Vector128<int> t0 = z0 + z3 >> shift, t1 = z1 + z2 >> shift, t2 = z1 - z2 >> shift, t3 = z0 - z3 >> shift;
        Vector128<int> p = Vector128.Shuffle(t0, Vector128.Create(0, 0, 1, 1)), q = Vector128.Shuffle(t1, Vector128.Create(0, 0, 1, 1));
        var odd = Vector128.Create(0, -1, 0, -1);
        Vector128<int> u0 = Vector128.ConditionalSelect(odd, q, p);
        Vector128<int> u1 = Vector128.ConditionalSelect(odd, Vector128.Shuffle(t1, Vector128.Create(2, 2, 3, 3)), Vector128.Shuffle(t0, Vector128.Create(2, 2, 3, 3)));
        Vector128<int> v0 = Vector128.ConditionalSelect(odd, Vector128.Shuffle(t3, Vector128.Create(0, 0, 1, 1)), Vector128.Shuffle(t2, Vector128.Create(0, 0, 1, 1)));
        Vector128<int> v1 = Vector128.ConditionalSelect(odd, Vector128.Shuffle(t3, Vector128.Create(2, 2, 3, 3)), Vector128.Shuffle(t2, Vector128.Create(2, 2, 3, 3)));
        a = Vector128.Create(u0.GetLower(), v0.GetLower());
        b = Vector128.Create(u0.GetUpper(), v0.GetUpper());
        c = Vector128.Create(u1.GetLower(), v1.GetLower());
        d = Vector128.Create(u1.GetUpper(), v1.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load(ReadOnlySpan<short> s, out Vector128<int> a, out Vector128<int> b, out Vector128<int> c, out Vector128<int> d)
    {
        var v = Vector256.Create(s);
        (a, b) = Vector128.Widen(v.GetLower());
        (c, d) = Vector128.Widen(v.GetUpper());
    }

    public void Rv34IdctAdd(HPtr<byte> dst, int stride, HPtr<short> block)
    {
        var s = block.Span(16);
        Load(s, out var a, out var b, out var c, out var d);
        s.Clear();
        Pass(ref a, ref b, ref c, ref d, 13, 7, 17, 0, 0);
        Pass(ref a, ref b, ref c, ref d, 13, 7, 17, 0x200, 10);
        byte[] p = dst.A!;
        int o = dst.O;
        Add4(p, o, a);
        Add4(p, o + stride, b);
        Add4(p, o + 2 * stride, c);
        Add4(p, o + 3 * stride, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4(byte[] p, int o, Vector128<int> v)
    {
        var x = Simd.Widen8(Simd.Load4(p, o)) + Vector128.Narrow(v, v);
        Simd.Store4(p, o, Simd.PackUs(x, x));
    }

    public void Rv34IdctDcAdd(HPtr<byte> dst, int stride, int dc)
    {
        var v = Vector128.Create((short)(13 * 13 * dc + 0x200 >> 10));
        byte[] p = dst.A!;
        for (int i = 0, o = dst.O; i < 4; i++, o += stride)
        {
            var x = Simd.Widen8(Simd.Load4(p, o)) + v;
            Simd.Store4(p, o, Simd.PackUs(x, x));
        }
    }

    public void Rv34InvTransform(Ptr<short> block)
    {
        var s = block.Span(16);
        Load(s, out var a, out var b, out var c, out var d);
        Pass(ref a, ref b, ref c, ref d, 13, 7, 17, 0, 0);
        Pass(ref a, ref b, ref c, ref d, 39, 21, 51, 0, 11);
        Vector256.Create(Vector128.Narrow(a, b), Vector128.Narrow(c, d)).CopyTo(s);
    }

    public void Rv34InvTransformDc(Ptr<short> block) => block.Span(16).Fill((short)(13 * 13 * 3 * block[0] >> 11));

    // ---------------------------------------------------------------- luma interpolation

    /// <summary>put_pixels_tab and avg_pixels_tab; size 0 is 16x16, 1 is 8x8; dxy is x + 4 * y in quarters or thirds of a sample.</summary>
    public void Luma(bool rv30, bool avg, int size, int dxy, HPtr<byte> dst, HPtr<byte> src, int stride)
    {
        byte[] d = dst.A!, s = src.A!;
        int o = dst.O, i = src.O, n = 16 >> size;
        if (rv30)
        {
            if (dxy == 0) Copy(d, o, s, i, stride, n, avg);
            else if (dxy < 3 || dxy is 4 or 8)
            {
                bool first = dxy is 1 or 4;
                Third1D(d, o, s, i, stride, dxy < 4 ? 1 : stride, first ? 12 : 6, first ? 6 : 12, n, avg);
            }
            else if (dxy == 10) ThirdDiag(d, o, s, i, stride, n, avg);
            else Third2D(d, o, s, i, stride, (dxy & 3) == 1, dxy >> 2 == 1, n, avg);
            return;
        }
        switch (dxy)
        {
            case 0: Copy(d, o, s, i, stride, n, avg); return;
            case 2 or 8:
                if (avg) H264Qpel.Luma<Px8, H264Qpel.AvgOp>(d, o, stride, s, i, stride, n, n, dxy & 3, dxy >> 2);
                else H264Qpel.Luma<Px8, H264Qpel.Put>(d, o, stride, s, i, stride, n, n, dxy & 3, dxy >> 2);
                return;
            case 15:
                if (n == 16)
                    if (avg) HpelTab.AvgPixelsTab(0, 3, dst, src, stride, 16); else HpelTab.PutPixelsTab(0, 3, dst, src, stride, 16);
                else if (avg) HpelTab.AvgPixelsTab(1, 3, dst, src, stride, 8);
                else HpelTab.PutPixelsTab(1, 3, dst, src, stride, 8);
                return;
        }
        int x = dxy & 3, y = dxy >> 2;
        if (y == 0) Quarter(d, o, stride, s, i, stride, 1, x, n, n, avg);
        else if (x == 0) Quarter(d, o, stride, s, i, stride, stride, y, n, n, avg);
        else
        {
            Quarter(_tmp, 0, 16, s, i - 2 * stride, stride, 1, x, n, n + 5, false);
            Quarter(d, o, stride, _tmp, 32, 16, 16, y, n, n, avg);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte[] d, int o, Vector128<byte> v, bool avg, int n)
    {
        if (n == 16) Simd.Store16(d, o, avg ? Simd.Average(Simd.Load16(d, o), v) : v);
        else Simd.Store8(d, o, avg ? Simd.Average(Simd.Load8(d, o), v) : v);
    }

    private static void Copy(byte[] d, int o, byte[] s, int i, int stride, int n, bool avg)
    {
        for (int y = 0; y < n; y++, o += stride, i += stride) Store(d, o, n == 16 ? Simd.Load16(s, i) : Simd.Load8(s, i), avg, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<short> W(byte[] s, int i) => Simd.Widen16(Simd.Load16(s, i));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> N(byte[] s, int i) => Simd.Widen8(Simd.Load8(s, i));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<byte> Pack(Vector256<short> v) => Simd.PackUs(v.GetLower(), v.GetUpper());

    /// <summary>rv40_qpel_h/v_lowpass: filter 1, -5, c1, c2, -5, 1 in the direction of step for quarter position q.</summary>
    private static void Quarter(byte[] d, int o, int ds, byte[] s, int i, int ss, int step, int q, int w, int h, bool avg)
    {
        short c1 = (short)(q == 1 ? 52 : 20), c2 = (short)(q == 3 ? 52 : 20), rnd = (short)(q == 2 ? 16 : 32);
        int shift = q == 2 ? 5 : 6;
        if (w == 16)
        {
            Vector256<short> f1 = Vector256.Create(c1), f2 = Vector256.Create(c2), r = Vector256.Create(rnd), five = Vector256.Create((short)5);
            for (int y = 0; y < h; y++, o += ds, i += ss)
                Store(d, o, Pack(W(s, i - 2 * step) + W(s, i + 3 * step) - (W(s, i - step) + W(s, i + 2 * step)) * five + W(s, i) * f1 + W(s, i + step) * f2 + r >> shift), avg, 16);
        }
        else
        {
            Vector128<short> f1 = Vector128.Create(c1), f2 = Vector128.Create(c2), r = Vector128.Create(rnd), five = Vector128.Create((short)5);
            for (int y = 0; y < h; y++, o += ds, i += ss)
            {
                var v = N(s, i - 2 * step) + N(s, i + 3 * step) - (N(s, i - step) + N(s, i + 2 * step)) * five + N(s, i) * f1 + N(s, i + step) * f2 + r >> shift;
                Store(d, o, Simd.PackUs(v, v), avg, 8);
            }
        }
    }

    private static void Third1D(byte[] d, int o, byte[] s, int i, int stride, int step, int c1, int c2, int n, bool avg)
    {
        Vector256<short> f1 = Vector256.Create((short)c1), f2 = Vector256.Create((short)c2), r = Vector256.Create((short)8);
        if (n == 16)
            for (int y = 0; y < 16; y++, o += stride, i += stride)
                Store(d, o, Pack(W(s, i) * f1 + W(s, i + step) * f2 + r - W(s, i - step) - W(s, i + 2 * step) >> 4), avg, 16);
        else
            for (int y = 0; y < 8; y++, o += stride, i += stride)
            {
                var v = N(s, i) * f1.GetLower() + N(s, i + step) * f2.GetLower() + r.GetLower() - N(s, i - step) - N(s, i + 2 * step) >> 4;
                Store(d, o, Simd.PackUs(v, v), avg, 8);
            }
    }

    /// <summary>rv30_tpel_hv, hhv and hvv: the kernel is the product of two third sample filters.</summary>
    private static void Third2D(byte[] d, int o, byte[] s, int i, int stride, bool xFirst, bool yFirst, int n, bool avg)
    {
        Vector128<short> c0 = Vector128.Create((short)(xFirst ? 12 : 6)), c1 = Vector128.Create((short)(xFirst ? 6 : 12));
        int v0 = yFirst ? 12 : 6, v1 = yFirst ? 6 : 12;
        var r = Vector256.Create(128);
        for (int x = 0; x < n; x += 8)
        {
            int p = i + x, q = o + x;
            Vector256<int> a = Row(s, p - stride, c0, c1), b = Row(s, p, c0, c1), c = Row(s, p + stride, c0, c1);
            for (int y = 0; y < n; y++, q += stride)
            {
                var e = Row(s, p + (y + 2) * stride, c0, c1);
                var v = b * v0 + c * v1 - a - e + r >> 8;
                var t = Vector128.Narrow(v.GetLower(), v.GetUpper());
                Store(d, q, Simd.PackUs(t, t), avg, 8);
                (a, b, c) = (b, c, e);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Row(byte[] s, int i, Vector128<short> c0, Vector128<short> c1)
        {
            var v = N(s, i) * c0 + N(s, i + 1) * c1 - N(s, i - 1) - N(s, i + 2);
            var (l, h) = Vector128.Widen(v);
            return Vector256.Create(l, h);
        }
    }

    /// <summary>rv30_tpel_hhvv: the kernel is the product of 6, 9, 1 with itself.</summary>
    private static void ThirdDiag(byte[] d, int o, byte[] s, int i, int stride, int n, bool avg)
    {
        for (int x = 0; x < n; x += 8)
        {
            int p = i + x, q = o + x;
            Vector128<ushort> a = Row(s, p), b = Row(s, p + stride);
            for (int y = 0; y < n; y++, q += stride)
            {
                var c = Row(s, p + (y + 2) * stride);
                var v = (a * 6 + b * 9 + c + Vector128.Create((ushort)128) >>> 8).AsInt16();
                Store(d, q, Simd.PackUs(v, v), avg, 8);
                (a, b) = (b, c);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<ushort> Row(byte[] s, int i) => (N(s, i) * 6 + N(s, i + 1) * 9 + N(s, i + 2)).AsUInt16();
    }

    // ---------------------------------------------------------------- chroma

    private static ReadOnlySpan<byte> Bias => [0, 16, 32, 16, 32, 28, 32, 28, 0, 32, 16, 32, 32, 28, 32, 28];

    public static void Chroma(bool rv30, bool avg, int size, HPtr<byte> dst, HPtr<byte> src, int stride, int h, int x, int y) =>
        H264Chroma.Mc(dst, src, stride, h, x, y, 8 >> size, rv30 ? 32 : Bias[(y >> 1) * 4 + (x >> 1)], avg);

    public void Rv40WeightPixelsTab(int scaled, int size, HPtr<byte> dst, HPtr<byte> src1, HPtr<byte> src2, int w1, int w2, int stride)
    {
        int n = 16 >> size, o = dst.O, a = src1.O, b = src2.O;
        byte[] d = dst.A!, s1 = src1.A!, s2 = src2.A!;
        if (scaled != 0)
        {
            Vector128<short> f1 = Vector128.Create((short)w1), f2 = Vector128.Create((short)w2), r = Vector128.Create((short)16);
            for (int y = 0; y < n; y++, o += stride, a += stride, b += stride)
                for (int x = 0; x < n; x += 8)
                {
                    var v = N(s1, a + x) * f2 + N(s2, b + x) * f1 + r >>> 5;
                    Simd.Store8(d, o + x, Simd.PackUs(v, v));
                }
            return;
        }
        Vector256<uint> g1 = Vector256.Create((uint)w1), g2 = Vector256.Create((uint)w2), rnd = Vector256.Create(16u);
        for (int y = 0; y < n; y++, o += stride, a += stride, b += stride)
            for (int x = 0; x < n; x += 8)
            {
                var v = (Wide(s1, a + x) * g2 >>> 9) + (Wide(s2, b + x) * g1 >>> 9) + rnd >>> 5;
                var t = Vector128.Narrow(v.GetLower(), v.GetUpper());
                Simd.Store8(d, o + x, Vector128.Narrow(t, t));
            }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<uint> Wide(byte[] s, int i)
        {
            var (l, h) = Vector128.Widen(N(s, i).AsUInt16());
            return Vector256.Create(l, h);
        }
    }

    // ---------------------------------------------------------------- RV40 loop filter; dir 0 filters horizontal edges, 1 vertical ones

    private static ReadOnlySpan<byte> DitherL => [0x40, 0x50, 0x20, 0x60, 0x30, 0x50, 0x40, 0x30, 0x50, 0x40, 0x50, 0x30, 0x60, 0x20, 0x50, 0x40];
    private static ReadOnlySpan<byte> DitherR => [0x40, 0x30, 0x60, 0x20, 0x50, 0x30, 0x30, 0x40, 0x40, 0x40, 0x50, 0x30, 0x20, 0x60, 0x30, 0x40];

    /// <summary>rv40_adaptive_loop_filter.</summary>
    public static void Adaptive(HPtr<byte> src, int stride, int dmode, int limQ1, int limP1, int alpha, int beta, int beta2, bool chroma, bool edge, int dir)
    {
        byte[] s = src.A!;
        int o = src.O, step = dir == 0 ? stride : 1, next = dir == 0 ? 1 : stride;
        int p1p0 = 0, q1q0 = 0;
        for (int i = 0, p = o; i < 4; i++, p += next)
        {
            p1p0 += s[p - 2 * step] - s[p - step];
            q1q0 += s[p + step] - s[p];
        }
        bool fp1 = Math.Abs(p1p0) < beta << 2, fq1 = Math.Abs(q1q0) < beta << 2, strong = false;
        int lims = (fp1 ? 1 : 0) + (fq1 ? 1 : 0) + (limQ1 + limP1 >> 1) + 1;
        if (!fp1 && !fq1) return;
        if (edge && fp1 && fq1)
        {
            int p1p2 = 0, q1q2 = 0;
            for (int i = 0, p = o; i < 4; i++, p += next)
            {
                p1p2 += s[p - 2 * step] - s[p - 3 * step];
                q1q2 += s[p + step] - s[p + 2 * step];
            }
            strong = Math.Abs(p1p2) < beta2 && Math.Abs(q1q2) < beta2;
        }
        if (strong) Strong(s, o, step, next, alpha, lims, dmode, chroma);
        else if (fp1 && fq1) Weak(s, o, step, next, true, true, alpha, beta, lims, limQ1, limP1);
        else Weak(s, o, step, next, fp1, fq1, alpha, beta, lims >> 1, limQ1 >> 1, limP1 >> 1);
    }

    private static void Weak(byte[] s, int o, int step, int next, bool fp1, bool fq1, int alpha, int beta, int limP0Q0, int limQ1, int limP1)
    {
        for (int i = 0; i < 4; i++, o += next)
        {
            int p2 = s[o - 3 * step], p1 = s[o - 2 * step], p0 = s[o - step], q0 = s[o], q1 = s[o + step], q2 = s[o + 2 * step], t = q0 - p0;
            if (t == 0 || alpha * Math.Abs(t) >> 7 > (fp1 && fq1 ? 2 : 3)) continue;
            t *= 4;
            if (fp1 && fq1) t += p1 - q1;
            int diff = Math.Clamp(t + 4 >> 3, -limP0Q0, limP0Q0);
            s[o - step] = ClipUInt8(p0 + diff);
            s[o] = ClipUInt8(q0 - diff);
            if (fp1 && Math.Abs(p1 - p2) <= beta) s[o - 2 * step] = ClipUInt8(p1 - Math.Clamp(p1 - p0 + p1 - p2 - diff >> 1, -limP1, limP1));
            if (fq1 && Math.Abs(q1 - q2) <= beta) s[o + step] = ClipUInt8(q1 - Math.Clamp(q1 - q0 + q1 - q2 + diff >> 1, -limQ1, limQ1));
        }
    }

    private static void Strong(byte[] s, int o, int step, int next, int alpha, int lims, int dmode, bool chroma)
    {
        for (int i = 0; i < 4; i++, o += next)
        {
            int p3 = s[o - 4 * step], p2 = s[o - 3 * step], p1 = s[o - 2 * step], p0 = s[o - step], q0 = s[o], q1 = s[o + step], q2 = s[o + 2 * step], q3 = s[o + 3 * step], t = q0 - p0;
            if (t == 0) continue;
            int flag = alpha * Math.Abs(t) >> 7;
            if (flag > 1) continue;
            int dl = DitherL[dmode + i], dr = DitherR[dmode + i];
            int np0 = 25 * p2 + 26 * p1 + 26 * p0 + 26 * q0 + 25 * q1 + dl >> 7, nq0 = 25 * p1 + 26 * p0 + 26 * q0 + 26 * q1 + 25 * q2 + dr >> 7;
            if (flag != 0) (np0, nq0) = (Math.Clamp(np0, p0 - lims, p0 + lims), Math.Clamp(nq0, q0 - lims, q0 + lims));
            int np1 = 25 * p3 + 26 * p2 + 26 * p1 + 26 * np0 + 25 * q0 + dl >> 7, nq1 = 25 * p0 + 26 * nq0 + 26 * q1 + 26 * q2 + 25 * q3 + dr >> 7;
            if (flag != 0) (np1, nq1) = (Math.Clamp(np1, p1 - lims, p1 + lims), Math.Clamp(nq1, q1 - lims, q1 + lims));
            (s[o - 2 * step], s[o - step], s[o], s[o + step]) = ((byte)np1, (byte)np0, (byte)nq0, (byte)nq1);
            if (chroma) continue;
            s[o - 3 * step] = (byte)(25 * (byte)np0 + 26 * (byte)np1 + 51 * p2 + 26 * p3 + 64 >> 7);
            s[o + 2 * step] = (byte)(25 * (byte)nq0 + 26 * (byte)nq1 + 51 * q2 + 26 * q3 + 64 >> 7);
        }
    }
}

internal static partial class RvPred
{
    /// <summary>pred16x16_plane_compat of h264pred_template.c for SVQ3 and RV40.</summary>
    internal static void Pred16x16PlaneCompat8C(HPtr<byte> dst, int stride, int svq3, int rv40)
    {
        byte[] s = dst.A!;
        int o = dst.O, src0 = o + 7 - stride, src1 = o + 8 * stride - 1, src2 = src1 - 2 * stride;
        int h = s[src0 + 1] - s[src0 - 1], v = s[src1] - s[src2];
        for (int k = 2; k <= 8; k++)
        {
            src1 += stride;
            src2 -= stride;
            h += k * (s[src0 + k] - s[src0 - k]);
            v += k * (s[src1] - s[src2]);
        }
        if (svq3 != 0) (h, v) = (5 * (v / 4) / 16, 5 * (h / 4) / 16);
        else if (rv40 != 0) (h, v) = (h + (h >> 2) >> 4, v + (v >> 2) >> 4);
        else (h, v) = (5 * h + 32 >> 6, 5 * v + 32 >> 6);
        int a = 16 * (s[src1] + s[src2 + 16] + 1) - 7 * (v + h);
        for (int j = 0; j < 16; j++, a += v, o += stride)
            for (int i = 0; i < 16; i++) s[o + i] = ClipUInt8(a + i * h >> 5);
    }

    /// <summary>pred4x4 of ff_h264_pred_init for RV40; the modes from 12 on are DIAG_DOWN_LEFT, HOR_UP and VERT_LEFT without the samples below left.</summary>
    public static void Pred4x4(int mode, HPtr<byte> dst, HPtr<byte> topRight, int stride)
    {
        switch (mode)
        {
            case H264Pred.DownLeft: Pred4x4DownLeftRv40C(dst, topRight, stride); break;
            case H264Pred.VertLeft: Pred4x4VerticalLeftRv40C(dst, topRight, stride); break;
            case H264Pred.HorUp: Pred4x4HorizontalUpRv40C(dst, topRight, stride); break;
            case 12: Pred4x4DownLeftRv40NodownC(dst, topRight, stride); break;
            case 13: Pred4x4HorizontalUpRv40NodownC(dst, topRight, stride); break;
            case 14: Pred4x4VerticalLeftRv40NodownC(dst, topRight, stride); break;
            default: H264Pred.Pred4x4<Px8>(dst.A!, dst.O, stride, mode, -1); break;
        }
    }
    public static void Pred16x16(int mode, HPtr<byte> dst, int stride)
    {
        if (mode == H264Pred.Plane8) Pred16x16PlaneRv40C(dst, stride);
        else H264Pred.Pred16x16<Px8>(dst.A!, dst.O, stride, mode);
    }
    public static void Pred8x8(int mode, HPtr<byte> dst, int stride)
    {
        switch (mode)
        {
            case H264Pred.Dc8: Pred8x8DcRv40C(dst, stride); break;
            case H264Pred.LeftDc8: Pred8x8LeftDcRv40C(dst, stride); break;
            case H264Pred.TopDc8: Pred8x8TopDcRv40C(dst, stride); break;
            default: H264Pred.PredChroma<Px8>(dst.A!, dst.O, stride, 8, mode); break;
        }
    }
}
