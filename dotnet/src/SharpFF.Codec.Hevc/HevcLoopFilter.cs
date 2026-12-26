// Port of the deblocking and SAO filters of libavcodec/hevc/dsp_template.c and h26x/h2656_*_template.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

internal abstract partial class HevcDsp
{
    /// <summary>Filters 8 lines across the vertical edge at <paramref name="off"/>; bit j of noP/noQ protects a side of segment j.</summary>
    public abstract void LumaVertical(byte[] buf, int off, int stride, int beta, int tc0, int tc1, int noP, int noQ);
    public abstract void LumaHorizontal(byte[] buf, int off, int stride, int beta, int tc0, int tc1, int noP, int noQ);
    public abstract void ChromaVertical(byte[] buf, int off, int stride, int tc0, int tc1, int noP, int noQ);
    public abstract void ChromaHorizontal(byte[] buf, int off, int stride, int tc0, int tc1, int noP, int noQ);
    public abstract void SaoBand(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> val, int band, int w, int h);
    public abstract void SaoEdge(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> val, int eo, int w, int h);
    public abstract void SaoEdgeRestore(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> val, int eo,
        int w, int h, in SaoEdges e);
}

internal sealed partial class HevcDsp<T>
{
    public override void LumaVertical(byte[] buf, int off, int stride, int beta, int tc0, int tc1, int noP, int noQ)
    {
        if (Ssse3.IsSupported && T.Depth <= 10) LumaSimd<VerticalEdge>(buf, off, stride, beta, tc0, tc1, noP, noQ);
        else LumaScalar(buf, off, T.Size, stride, beta, tc0, tc1, noP, noQ);
    }

    public override void LumaHorizontal(byte[] buf, int off, int stride, int beta, int tc0, int tc1, int noP, int noQ)
    {
        if (Ssse3.IsSupported && T.Depth <= 10) LumaSimd<HorizontalEdge>(buf, off, stride, beta, tc0, tc1, noP, noQ);
        else LumaScalar(buf, off, stride, T.Size, beta, tc0, tc1, noP, noQ);
    }

    public override void ChromaVertical(byte[] buf, int off, int stride, int tc0, int tc1, int noP, int noQ)
    {
        if (Ssse3.IsSupported) ChromaVerticalSimd(buf, off, stride, tc0, tc1, noP, noQ);
        else ChromaScalar(buf, off, T.Size, stride, tc0, tc1, noP, noQ);
    }

    public override void ChromaHorizontal(byte[] buf, int off, int stride, int tc0, int tc1, int noP, int noQ)
    {
        if (Ssse3.IsSupported) ChromaHorizontalSimd(buf, off, stride, tc0, tc1, noP, noQ);
        else ChromaScalar(buf, off, stride, T.Size, tc0, tc1, noP, noQ);
    }

    /// <summary>hevc_loop_filter_luma: x crosses the edge, y runs along it.</summary>
    private static void LumaScalar(byte[] a, int off, int xs, int ys, int beta, int tc0, int tc1, int noPs, int noQs)
    {
        beta <<= T.Depth - 8;
        for (int j = 0; j < 2; j++, off += 4 * ys)
        {
            int tc = (j == 0 ? tc0 : tc1) << (T.Depth - 8), o3 = off + 3 * ys;
            bool noP = (noPs >> j & 1) != 0, noQ = (noQs >> j & 1) != 0;
            int P(int o, int i) => T.Get(a, o - (i + 1) * xs);
            int Q(int o, int i) => T.Get(a, o + i * xs);
            int dp0 = Math.Abs(P(off, 2) - 2 * P(off, 1) + P(off, 0)), dq0 = Math.Abs(Q(off, 2) - 2 * Q(off, 1) + Q(off, 0));
            int dp3 = Math.Abs(P(o3, 2) - 2 * P(o3, 1) + P(o3, 0)), dq3 = Math.Abs(Q(o3, 2) - 2 * Q(o3, 1) + Q(o3, 0));
            int d0 = dp0 + dq0, d3 = dp3 + dq3;
            if (d0 + d3 >= beta) continue;
            int beta3 = beta >> 3, beta2 = beta >> 2, tc25 = (tc * 5 + 1) >> 1;
            bool strong = Math.Abs(P(off, 3) - P(off, 0)) + Math.Abs(Q(off, 3) - Q(off, 0)) < beta3 && Math.Abs(P(off, 0) - Q(off, 0)) < tc25 &&
                Math.Abs(P(o3, 3) - P(o3, 0)) + Math.Abs(Q(o3, 3) - Q(o3, 0)) < beta3 && Math.Abs(P(o3, 0) - Q(o3, 0)) < tc25 &&
                d0 << 1 < beta2 && d3 << 1 < beta2;
            int side = (beta + (beta >> 1)) >> 3;
            bool ndP = dp0 + dp3 < side, ndQ = dq0 + dq3 < side;
            for (int d = 0, o = off; d < 4; d++, o += ys)
            {
                int p3 = P(o, 3), p2 = P(o, 2), p1 = P(o, 1), p0 = P(o, 0), q0 = Q(o, 0), q1 = Q(o, 1), q2 = Q(o, 2), q3 = Q(o, 3);
                if (strong)
                {
                    int t = tc << 1;
                    if (!noP)
                    {
                        T.Set(a, o - xs, p0 + Math.Clamp(((p2 + 2 * p1 + 2 * p0 + 2 * q0 + q1 + 4) >> 3) - p0, -t, t));
                        T.Set(a, o - 2 * xs, p1 + Math.Clamp(((p2 + p1 + p0 + q0 + 2) >> 2) - p1, -t, t));
                        T.Set(a, o - 3 * xs, p2 + Math.Clamp(((2 * p3 + 3 * p2 + p1 + p0 + q0 + 4) >> 3) - p2, -t, t));
                    }
                    if (!noQ)
                    {
                        T.Set(a, o, q0 + Math.Clamp(((p1 + 2 * p0 + 2 * q0 + 2 * q1 + q2 + 4) >> 3) - q0, -t, t));
                        T.Set(a, o + xs, q1 + Math.Clamp(((p0 + q0 + q1 + q2 + 2) >> 2) - q1, -t, t));
                        T.Set(a, o + 2 * xs, q2 + Math.Clamp(((2 * q3 + 3 * q2 + q1 + q0 + p0 + 4) >> 3) - q2, -t, t));
                    }
                    continue;
                }
                int delta = (9 * (q0 - p0) - 3 * (q1 - p1) + 8) >> 4, half = tc >> 1;
                if (Math.Abs(delta) >= 10 * tc) continue;
                delta = Math.Clamp(delta, -tc, tc);
                if (!noP) T.Set(a, o - xs, Clip(p0 + delta));
                if (!noQ) T.Set(a, o, Clip(q0 - delta));
                if (!noP && ndP) T.Set(a, o - 2 * xs, Clip(p1 + Math.Clamp((((p2 + p0 + 1) >> 1) - p1 + delta) >> 1, -half, half)));
                if (!noQ && ndQ) T.Set(a, o + xs, Clip(q1 + Math.Clamp((((q2 + q0 + 1) >> 1) - q1 - delta) >> 1, -half, half)));
            }
        }
    }

    /// <summary>hevc_loop_filter_chroma.</summary>
    private static void ChromaScalar(byte[] a, int off, int xs, int ys, int tc0, int tc1, int noPs, int noQs)
    {
        for (int d = 0; d < 8; d++, off += ys)
        {
            int j = d >> 2, tc = (j == 0 ? tc0 : tc1) << (T.Depth - 8);
            if (tc <= 0) continue;
            int p1 = T.Get(a, off - 2 * xs), p0 = T.Get(a, off - xs), q0 = T.Get(a, off), q1 = T.Get(a, off + xs);
            int delta = Math.Clamp(((q0 - p0) * 4 + p1 - q1 + 4) >> 3, -tc, tc);
            if ((noPs >> j & 1) == 0) T.Set(a, off - xs, Clip(p0 + delta));
            if ((noQs >> j & 1) == 0) T.Set(a, off, Clip(q0 - delta));
        }
    }

    public override void SaoBand(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> val, int band, int w, int h)
    {
        Span<short> table = stackalloc short[32];
        table.Clear();
        for (int k = 0; k < 4; k++) table[(k + band) & 31] = val[k + 1];
        if (Avx2.IsSupported)
        {
            SaoBandSimd(dst, off, stride, src, srcOff, srcStride, table, w, h);
            return;
        }
        for (int y = 0; y < h; y++, off += stride, srcOff += srcStride)
            for (int x = 0; x < w; x++)
            {
                int v = T.Get(src, srcOff + x * T.Size);
                T.Set(dst, off + x * T.Size, Clip(v + table[(v >> (T.Depth - 5)) & 31]));
            }
    }

    /// <summary>sao_edge_filter.</summary>
    public override void SaoEdge(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> val, int eo, int w, int h)
    {
        int a = eo switch { 0 => -T.Size, 1 => -srcStride, 2 => -srcStride - T.Size, _ => -srcStride + T.Size };
        ReadOnlySpan<short> table = [val[1], val[2], val[0], val[3], val[4]];
        if (Avx2.IsSupported)
        {
            SaoEdgeSimd(dst, off, stride, src, srcOff, srcStride, table, a, w, h);
            return;
        }
        for (int y = 0; y < h; y++, off += stride, srcOff += srcStride)
            for (int x = 0; x < w; x++)
            {
                int o = srcOff + x * T.Size, v = T.Get(src, o);
                int d = Math.Sign(v - T.Get(src, o + a)) + Math.Sign(v - T.Get(src, o - a));
                T.Set(dst, off + x * T.Size, Clip(v + table[2 + d]));
            }
    }

    /// <summary>sao_edge_restore_0 and _1.</summary>
    public override void SaoEdgeRestore(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> val, int eo,
        int w, int h, in SaoEdges e)
    {
        const int horiz = 0, vert = 1, d135 = 2, d45 = 3;
        int offset = val[0], x0 = 0, y0 = 0, width = w, height = h;
        void Put(int x, int y, int add) => T.Set(dst, off + y * stride + x * T.Size, Clip(T.Get(src, srcOff + y * srcStride + x * T.Size) + add));
        if (eo != vert)
        {
            if (e.Left)
            {
                for (int y = 0; y < height; y++) Put(0, y, offset);
                x0 = 1;
            }
            if (e.Right)
            {
                for (int y = 0; y < height; y++) Put(width - 1, y, offset);
                width--;
            }
        }
        if (eo != horiz)
        {
            if (e.Top)
            {
                for (int x = x0; x < width; x++) Put(x, 0, offset);
                y0 = 1;
            }
            if (e.Bottom)
            {
                for (int x = x0; x < width; x++) Put(x, height - 1, offset);
                height--;
            }
        }
        if (!e.Restore) return;
        int ul = !e.D0 && eo == d135 && !e.Left && !e.Top ? 1 : 0, ur = !e.D1 && eo == d45 && !e.Top && !e.Right ? 1 : 0;
        int lr = !e.D2 && eo == d135 && !e.Right && !e.Bottom ? 1 : 0, ll = !e.D3 && eo == d45 && !e.Left && !e.Bottom ? 1 : 0;
        if (e.V0 && eo != vert)
            for (int y = y0 + ul; y < height - ll; y++) Put(0, y, 0);
        if (e.V1 && eo != vert)
            for (int y = y0 + ur; y < height - lr; y++) Put(width - 1, y, 0);
        if (e.H0 && eo != horiz)
            for (int x = x0 + ul; x < width - ur; x++) Put(x, 0, 0);
        if (e.H1 && eo != horiz)
            for (int x = x0 + ll; x < width - lr; x++) Put(x, height - 1, 0);
        if (e.D0 && eo == d135) Put(0, 0, 0);
        if (e.D1 && eo == d45) Put(width - 1, 0, 0);
        if (e.D2 && eo == d135) Put(width - 1, height - 1, 0);
        if (e.D3 && eo == d45) Put(0, height - 1, 0);
    }
}
