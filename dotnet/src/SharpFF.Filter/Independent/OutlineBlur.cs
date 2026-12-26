// smartblur: Gaussian blur or sharpening that can be limited to flat areas or to edges. Independent implementation (LGPL-2.1-or-later), not derived from
// the GPL file of FFmpeg.
// Sources: doc/filters.texi, "ffmpeg -h filter=smartblur", libswscale (LGPL) through GrayBlur, and measurements with impulses of every height
// (dotnet/licences/independent-filters.md).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

internal sealed class OutlineBlur : VideoFilter
{
    private const double KernelQuality = 3;

    private sealed class PlaneBlur(int w, int h, double radius, double strength, int threshold)
    {
        private readonly GrayBlur _blur = new(w, h, Kernel(radius, strength));

        /// <summary>(1 - strength) identity + strength Gaussian; negative strengths sharpen.</summary>
        private static double[] Kernel(double radius, double strength)
        {
            var k = GrayBlur.Gaussian(radius, KernelQuality);
            for (int i = 0; i < k.Length; i++) k[i] *= strength;
            k[k.Length / 2] += 1 - strength;
            return k;
        }

        public void Run(Frame s, Frame d, int p)
        {
            _blur.Run(s, p, d.Data(p), d.Planes[p].Stride);
            if (threshold == 0) return;
            for (int y = 0; y < h; y++)
            {
                if (threshold > 0) KeepEdges(s.Row(p, y, w), d.Row(p, y, w), threshold);
                else KeepFlat(s.Row(p, y, w), d.Row(p, y, w), -threshold);
            }
        }

        /// <summary>
        /// Takes the blurred sample where it differs from the original by at most t, the original where it differs by more than 2 t,
        /// and in between moves from one to the other in steps of 1.
        /// </summary>
        private static void KeepEdges(ReadOnlySpan<byte> original, Span<byte> blurred, int t)
        {
            var (vt, v2) = (Vector256.Create((byte)t), Vector256.Create((byte)(2 * t)));
            while (original.Length >= 32 && blurred.Length >= 32)
            {
                var (o, b) = (Vector256.Create(original), Vector256.Create((ReadOnlySpan<byte>)blurred));
                var d = Vector256.Max(o, b) - Vector256.Min(o, b);
                var step = Vector256.SubtractSaturate(d, vt);
                var r = Vector256.ConditionalSelect(Vector256.GreaterThan(o, b), b + step, b - step);
                Vector256.ConditionalSelect(Vector256.GreaterThan(d, v2), o, r).CopyTo(blurred);
                original = original[32..];
                blurred = blurred[32..];
            }
            for (int x = 0; x < blurred.Length && x < original.Length; x++)
            {
                int o = original[x], d = o - blurred[x], a = Math.Abs(d);
                if (a > 2 * t) blurred[x] = (byte)o;
                else if (a > t) blurred[x] = (byte)(o - Math.Sign(d) * t);
            }
        }

        /// <summary>The opposite: the original for small differences, the blurred sample for large ones.</summary>
        private static void KeepFlat(ReadOnlySpan<byte> original, Span<byte> blurred, int t)
        {
            var (vt, v2) = (Vector256.Create((byte)t), Vector256.Create((byte)(2 * t)));
            while (original.Length >= 32 && blurred.Length >= 32)
            {
                var (o, b) = (Vector256.Create(original), Vector256.Create((ReadOnlySpan<byte>)blurred));
                var d = Vector256.Max(o, b) - Vector256.Min(o, b);
                var step = Vector256.SubtractSaturate(d, vt);
                var r = Vector256.ConditionalSelect(Vector256.GreaterThan(o, b), o - step, o + step);
                Vector256.ConditionalSelect(Vector256.GreaterThan(d, v2), b, r).CopyTo(blurred);
                original = original[32..];
                blurred = blurred[32..];
            }
            for (int x = 0; x < blurred.Length && x < original.Length; x++)
            {
                int o = original[x], d = o - blurred[x], a = Math.Abs(d);
                if (a <= t) blurred[x] = (byte)o;
                else if (a <= 2 * t) blurred[x] = (byte)(blurred[x] + Math.Sign(d) * t);
            }
        }
    }

    private readonly PlaneBlur[] _planes = new PlaneBlur[4];

    protected internal override void ConfigureInput(Link l)
    {
        var (radius, strength, threshold) = (Options.F("luma_radius"), Options.F("luma_strength"), Options.I("luma_threshold"));
        _planes[0] = new(l.Width, l.Height, radius, strength, threshold);
        for (int p = 1; p < l.Desc.PlaneCount; p++)
        {
            string of = p == 3 ? "alpha_" : "chroma_";
            // values below the documented range stand for "not given"
            _planes[p] = new(PlaneW(l, p), PlaneH(l, p), Options.F(of + "radius") is >= 0.1f and var r ? r : radius,
                Options.F(of + "strength") is >= -1 and var s ? s : strength, Options.I(of + "threshold") is >= -30 and var t ? t : threshold);
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++) _planes[p].Run(f, o, p);
        Graph.Recycle(f);
        Send(0, o);
    }
}
