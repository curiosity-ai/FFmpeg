// Port of the decorrelation part of libavcodec/wavpack.c (LGPL-2.1-or-later).
// C runs all terms for one sample before the next sample. The terms only depend on earlier terms and earlier samples, so here
// every term is one pass over the whole block, which keeps its weights in registers.
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.LosslessAudio;

internal struct WavPackTerm
{
    public int Delta, Value, WeightA, WeightB;
    public History A, B;

    [InlineArray(8)]
    public struct History { private int _e; }
}

internal static class WavPackDecorrelation
{
    /// <summary>History samples in front of the block.</summary>
    public const int Prefix = 8;

    private interface IWidth { static abstract int Apply(int residual, int weight, int sample); }

    /// <summary>16-bit output: the product wraps to 32 bits.</summary>
    private readonly struct Narrow : IWidth
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Apply(int r, int w, int s) => r + ((w * s + 512) >> 10);
    }

    private readonly struct Wide : IWidth
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Apply(int r, int w, int s) => (int)(r + ((w * (long)s + 512) >> 10));
    }

    /// <summary>Weight change of an unclipped term: +-delta by the signs of sample and residual, 0 when either is 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Step(int sample, int residual, int delta)
    {
        if (sample == 0 || residual == 0) return 0;
        int s = (sample ^ residual) >> 31;
        return (delta ^ s) - s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clipped(int weight, int sample, int residual, int delta)
    {
        if (sample == 0 || residual == 0) return weight;
        return (sample ^ residual) < 0 ? Math.Max(weight - delta, -1024) : Math.Min(weight + delta, 1024);
    }

    /// <summary>l and r start with Prefix scratch samples, followed by the residuals.</summary>
    public static void Stereo(in WavPackTerm t, Span<int> l, Span<int> r, bool wide)
    {
        if (wide) Stereo<Wide>(t, l, r);
        else Stereo<Narrow>(t, l, r);
    }

    public static void Mono(in WavPackTerm t, Span<int> s, bool wide)
    {
        if (wide) Mono<Wide>(t, s);
        else Mono<Narrow>(t, s);
    }

    private static void Stereo<T>(in WavPackTerm t, Span<int> l, Span<int> r) where T : struct, IWidth
    {
        int wa = t.WeightA, wb = t.WeightB, delta = t.Delta, v = t.Value;
        r = r[..l.Length];
        if (v > 8)
        {
            (l[7], l[6], r[7], r[6]) = (t.A[0], t.A[1], t.B[0], t.B[1]);
            for (int i = 8; i < l.Length; i++)
            {
                int a, b, x = l[i], y = r[i];
                if ((v & 1) != 0) (a, b) = (2 * l[i - 1] - l[i - 2], 2 * r[i - 1] - r[i - 2]);
                else (a, b) = ((3 * l[i - 1] - l[i - 2]) >> 1, (3 * r[i - 1] - r[i - 2]) >> 1);
                l[i] = T.Apply(x, wa, a);
                r[i] = T.Apply(y, wb, b);
                wa += Step(a, x, delta);
                wb += Step(b, y, delta);
            }
        }
        else if (v == 1)
        {
            int a = t.A[0], b = t.B[0];
            for (int i = 8; i < l.Length; i++)
            {
                int x = l[i], y = r[i], na = T.Apply(x, wa, a), nb = T.Apply(y, wb, b);
                (l[i], r[i]) = (na, nb);
                wa += Step(a, x, delta);
                wb += Step(b, y, delta);
                (a, b) = (na, nb);
            }
        }
        else if (v > 0)
        {
            for (int i = 0; i < v; i++) (l[8 - v + i], r[8 - v + i]) = (t.A[i], t.B[i]);
            Span<int> ld = l[8..], rd = r[8..];
            ReadOnlySpan<int> ls = l.Slice(8 - v, ld.Length), rs = r.Slice(8 - v, ld.Length);
            rd = rd[..ld.Length];
            for (int i = 0; i < ld.Length; i++)
            {
                int a = ls[i], b = rs[i], x = ld[i], y = rd[i];
                ld[i] = T.Apply(x, wa, a);
                rd[i] = T.Apply(y, wb, b);
                wa += Step(a, x, delta);
                wb += Step(b, y, delta);
            }
        }
        else if (v == -1)
        {
            int a = t.A[0];
            for (int i = 8; i < l.Length; i++)
            {
                int x = l[i], y = r[i], n = T.Apply(x, wa, a);
                wa = Clipped(wa, a, x, delta);
                l[i] = n;
                r[i] = a = T.Apply(y, wb, n);
                wb = Clipped(wb, n, y, delta);
            }
        }
        else
        {
            int a = t.A[0], b = t.B[0];
            for (int i = 8; i < l.Length; i++)
            {
                int x = l[i], y = r[i], n = T.Apply(y, wb, b);
                wb = Clipped(wb, b, y, delta);
                r[i] = n;
                int p = v == -3 ? a : n;
                a = n;
                l[i] = b = T.Apply(x, wa, p);
                wa = Clipped(wa, p, x, delta);
            }
        }
    }

    private static void Mono<T>(in WavPackTerm t, Span<int> s) where T : struct, IWidth
    {
        int w = t.WeightA, delta = t.Delta, v = t.Value;
        if (v > 8)
        {
            int a0 = t.A[0], a1 = t.A[1];
            for (int i = 8; i < s.Length; i++)
            {
                int a = (v & 1) != 0 ? 2 * a0 - a1 : (3 * a0 - a1) >> 1, x = s[i];
                a1 = a0;
                s[i] = a0 = T.Apply(x, w, a);
                w += Step(a, x, delta);
            }
            return;
        }
        if (v <= 0) v += 8; // invalid in mono; C's ring buffer index makes it a delay of 8 + v
        for (int i = 0; i < v; i++) s[8 - v + i] = t.A[i];
        var d = s[8..];
        var h = s.Slice(8 - v, d.Length);
        for (int i = 0; i < d.Length; i++)
        {
            int a = h[i], x = d[i];
            d[i] = T.Apply(x, w, a);
            w += Step(a, x, delta);
        }
    }
}
