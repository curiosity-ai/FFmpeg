// Port of the loop filters of libavcodec/h264dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>
/// Deblocking of one edge. xs is the byte step across the edge, ys the step along it, n the number of samples per bS value.
/// tc packs the four tc0 values as signed bytes, the first in the low byte.
/// </summary>
internal static class H264Deblock
{
    public static void Luma<P>(byte[] b, int o, int xs, int ys, int n, int alpha, int beta, uint tc) where P : struct, IPixel
    {
        int bd = P.Depth - 8;
        alpha <<= bd;
        beta <<= bd;
        for (int i = 0; i < 4; i++, tc >>= 8)
        {
            int tco = (sbyte)tc * (1 << bd);
            if (tco < 0)
            {
                o += n * ys;
                continue;
            }
            for (int k = 0; k < n; k++, o += ys)
            {
                int p0 = P.Get(b, o - xs), p1 = P.Get(b, o - 2 * xs), q0 = P.Get(b, o), q1 = P.Get(b, o + xs);
                if (Math.Abs(p0 - q0) >= alpha || Math.Abs(p1 - p0) >= beta || Math.Abs(q1 - q0) >= beta) continue;
                int p2 = P.Get(b, o - 3 * xs), q2 = P.Get(b, o + 2 * xs), t = tco;
                if (Math.Abs(p2 - p0) < beta)
                {
                    if (tco != 0) P.Set(b, o - 2 * xs, p1 + Math.Clamp(((p2 + ((p0 + q0 + 1) >> 1)) >> 1) - p1, -tco, tco));
                    t++;
                }
                if (Math.Abs(q2 - q0) < beta)
                {
                    if (tco != 0) P.Set(b, o + xs, q1 + Math.Clamp(((q2 + ((p0 + q0 + 1) >> 1)) >> 1) - q1, -tco, tco));
                    t++;
                }
                int delta = Math.Clamp(((q0 - p0) * 4 + (p1 - q1) + 4) >> 3, -t, t), max = (1 << P.Depth) - 1;
                P.Set(b, o - xs, Math.Clamp(p0 + delta, 0, max));
                P.Set(b, o, Math.Clamp(q0 - delta, 0, max));
            }
        }
    }

    public static void LumaIntra<P>(byte[] b, int o, int xs, int ys, int count, int alpha, int beta) where P : struct, IPixel
    {
        int bd = P.Depth - 8;
        alpha <<= bd;
        beta <<= bd;
        for (int k = 0; k < count; k++, o += ys)
        {
            int p0 = P.Get(b, o - xs), p1 = P.Get(b, o - 2 * xs), q0 = P.Get(b, o), q1 = P.Get(b, o + xs);
            if (Math.Abs(p0 - q0) >= alpha || Math.Abs(p1 - p0) >= beta || Math.Abs(q1 - q0) >= beta) continue;
            int p2 = P.Get(b, o - 3 * xs), q2 = P.Get(b, o + 2 * xs);
            bool strong = Math.Abs(p0 - q0) < (alpha >> 2) + 2;
            if (strong && Math.Abs(p2 - p0) < beta)
            {
                int p3 = P.Get(b, o - 4 * xs);
                P.Set(b, o - xs, (p2 + 2 * p1 + 2 * p0 + 2 * q0 + q1 + 4) >> 3);
                P.Set(b, o - 2 * xs, (p2 + p1 + p0 + q0 + 2) >> 2);
                P.Set(b, o - 3 * xs, (2 * p3 + 3 * p2 + p1 + p0 + q0 + 4) >> 3);
            }
            else P.Set(b, o - xs, (2 * p1 + p0 + q1 + 2) >> 2);
            if (strong && Math.Abs(q2 - q0) < beta)
            {
                int q3 = P.Get(b, o + 3 * xs);
                P.Set(b, o, (p1 + 2 * p0 + 2 * q0 + 2 * q1 + q2 + 4) >> 3);
                P.Set(b, o + xs, (p0 + q0 + q1 + q2 + 2) >> 2);
                P.Set(b, o + 2 * xs, (2 * q3 + 3 * q2 + q1 + q0 + p0 + 4) >> 3);
            }
            else P.Set(b, o, (2 * q1 + q0 + p1 + 2) >> 2);
        }
    }

    /// <summary>tc holds tc0 + 1 for every group, 0 meaning unfiltered.</summary>
    public static void Chroma<P>(byte[] b, int o, int xs, int ys, int n, int alpha, int beta, uint tc) where P : struct, IPixel
    {
        int bd = P.Depth - 8, max = (1 << P.Depth) - 1;
        alpha <<= bd;
        beta <<= bd;
        for (int i = 0; i < 4; i++, tc >>= 8)
        {
            int t = (((sbyte)tc - 1) << bd) + 1;
            if (t <= 0)
            {
                o += n * ys;
                continue;
            }
            for (int k = 0; k < n; k++, o += ys)
            {
                int p0 = P.Get(b, o - xs), p1 = P.Get(b, o - 2 * xs), q0 = P.Get(b, o), q1 = P.Get(b, o + xs);
                if (Math.Abs(p0 - q0) >= alpha || Math.Abs(p1 - p0) >= beta || Math.Abs(q1 - q0) >= beta) continue;
                int delta = Math.Clamp(((q0 - p0) * 4 + (p1 - q1) + 4) >> 3, -t, t);
                P.Set(b, o - xs, Math.Clamp(p0 + delta, 0, max));
                P.Set(b, o, Math.Clamp(q0 - delta, 0, max));
            }
        }
    }

    public static void ChromaIntra<P>(byte[] b, int o, int xs, int ys, int count, int alpha, int beta) where P : struct, IPixel
    {
        int bd = P.Depth - 8;
        alpha <<= bd;
        beta <<= bd;
        for (int k = 0; k < count; k++, o += ys)
        {
            int p0 = P.Get(b, o - xs), p1 = P.Get(b, o - 2 * xs), q0 = P.Get(b, o), q1 = P.Get(b, o + xs);
            if (Math.Abs(p0 - q0) >= alpha || Math.Abs(p1 - p0) >= beta || Math.Abs(q1 - q0) >= beta) continue;
            P.Set(b, o - xs, (2 * p1 + p0 + q1 + 2) >> 2);
            P.Set(b, o, (2 * q1 + q0 + p1 + 2) >> 2);
        }
    }
}
