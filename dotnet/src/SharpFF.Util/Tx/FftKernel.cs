// Float FFT kernel with the semantics of libavutil/tx_template.c (LGPL-2.1-or-later).
// The C code uses in-place split-radix codelets written in assembly; this one is an out-of-place mixed-radix Stockham
// transform on split (re[], im[]) arrays, which needs no permutation pass and vectorises with plain loads and stores.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Util.Tx;

/// <summary>
/// Forward complex DFT (e^-2*pi*i*j*k/n, unnormalised) of any length on split arrays; the inverse is obtained by swapping re and im.
/// Fast for lengths 2^a * 3^b * 5^c * 7^d. Not thread safe (owns scratch buffers).
/// </summary>
internal sealed class FftKernel
{
    /// <summary>One Stockham stage: radix R, S interleaved transforms, M = remaining length / R. Twiddles: Wr[(k-1)*M + p].</summary>
    private sealed class Pass(int r, int s, int m)
    {
        public readonly int R = r, S = s, M = m;
        public readonly float[] Wr = new float[(r - 1) * m], Wi = new float[(r - 1) * m];
        /// <summary>DFT matrix for radices without a hard-coded butterfly.</summary>
        public float[] Dr = [], Di = [];
    }

    private interface ITw { static abstract bool On { get; } }
    private readonly struct Tw : ITw { public static bool On { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => true; } }
    private readonly struct NoTw : ITw { public static bool On { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => false; } }

    private readonly Pass[] _passes;
    private readonly float[] _tr, _ti;
    public int Length { get; }

    /// <summary>With a batch, value i of transform k is at i * batch + k; the transforms are then done side by side in vectors.</summary>
    public FftKernel(int n, int batch = 1)
    {
        if (n < 1 || n > 1 << 24) throw SharpFFException.InvalidArgument($"invalid FFT length {n}");
        Length = n * batch;
        _tr = new float[Length];
        _ti = new float[Length];
        var radices = Factor(n);
        _passes = new Pass[radices.Count];
        for (int i = 0, s = batch, left = n; i < radices.Count; i++)
        {
            int r = radices[i];
            left /= r;
            var ps = _passes[i] = new Pass(r, s, left);
            for (int k = 1; k < r; k++)
                for (int p = 0; p < left; p++)
                {
                    var (sin, cos) = Math.SinCos(-2 * Math.PI * ((long)p * k) / (r * (double)left));
                    ps.Wr[(k - 1) * left + p] = (float)cos;
                    ps.Wi[(k - 1) * left + p] = (float)sin;
                }
            if (r is not (2 or 3 or 4 or 5 or 8))
            {
                ps.Dr = new float[r];
                ps.Di = new float[r];
                for (int k = 0; k < r; k++)
                {
                    var (sin, cos) = Math.SinCos(-2 * Math.PI * k / r);
                    (ps.Dr[k], ps.Di[k]) = ((float)cos, (float)sin);
                }
            }
            s *= r;
        }
    }

    private static List<int> Factor(int n)
    {
        var l = new List<int>();
        int twos = System.Numerics.BitOperations.TrailingZeroCount(n), odd = n >> twos;
        if (twos >= 3 && n >= 64) { l.Add(8); twos -= 3; }
        else if (twos >= 2) { l.Add(4); twos -= 2; }
        while (twos > 0)
        {
            int k = twos % 3 == 0 ? 3 : twos >= 2 ? 2 : 1;
            l.Add(1 << k);
            twos -= k;
        }
        foreach (int f in (ReadOnlySpan<int>)[3, 5]) while (odd % f == 0) { l.Add(f); odd /= f; }
        for (int f = 7; odd > 1; f += 2)
        {
            if (f * (long)f > odd) f = odd;
            while (odd % f == 0) { l.Add(f); odd /= f; }
        }
        return l;
    }

    /// <summary>In-place transform of n values.</summary>
    public void Transform(Span<float> re, Span<float> im)
    {
        re = re[..Length];
        im = im[..Length];
        Span<float> tr = _tr, ti = _ti;
        bool inTmp = false;
        foreach (var p in _passes)
        {
            if (inTmp) Run(p, tr, ti, re, im); else Run(p, re, im, tr, ti);
            inTmp = !inTmp;
        }
        if (inTmp) { tr.CopyTo(re); ti.CopyTo(im); }
    }

    /// <summary>True when <see cref="TransformTo"/> wants its input in the destination arrays (even number of passes).</summary>
    public bool InputInOutput => (_passes.Length & 1) == 0;
    /// <summary>Scratch arrays; the preferred input location when <see cref="InputInOutput"/> is false.</summary>
    public (float[] Re, float[] Im) Scratch => (_tr, _ti);

    /// <summary>
    /// Copy-free variant: the input must already be in (re, im) if <see cref="InputInOutput"/>, else in <see cref="Scratch"/>
    /// (in the same re/im roles as passed here: tr pairs with re). The result is always in (re, im).
    /// </summary>
    public void TransformTo(Span<float> re, Span<float> im, Span<float> tr, Span<float> ti)
    {
        bool inTmp = !InputInOutput;
        foreach (var p in _passes)
        {
            if (inTmp) Run(p, tr, ti, re, im); else Run(p, re, im, tr, ti);
            inTmp = !inTmp;
        }
    }

    private static void Run(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
    {
        if (p.S == 1 && Avx.IsSupported && p.M >= 8)
        {
            if (p.R == 8) { First8(p, xr, xi, yr, yi); return; }
            if (p.R == 4) { First4(p, xr, xi, yr, yi); return; }
        }
        if (p.M == 1) RunW<NoTw>(p, xr, xi, yr, yi); else RunW<Tw>(p, xr, xi, yr, yi);
    }

    private static void RunW<TT>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi) where TT : struct, ITw
    {
        if (p.S >= 16 && Vector512.IsHardwareAccelerated) RunR<TT, F16>(p, xr, xi, yr, yi);
        else if (p.S >= 8 && Vector256.IsHardwareAccelerated) RunR<TT, F8>(p, xr, xi, yr, yi);
        else if (p.S >= 4) RunR<TT, F4>(p, xr, xi, yr, yi);
        else RunR<TT, F1>(p, xr, xi, yr, yi);
    }

    private static void RunR<TT, V>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
        where TT : struct, ITw where V : struct, IVec<V>
    {
        switch (p.R)
        {
            case 2: Radix2<TT, V>(p, xr, xi, yr, yi); break;
            case 3: Radix3<TT, V>(p, xr, xi, yr, yi); break;
            case 4: Radix4<TT, V>(p, xr, xi, yr, yi); break;
            case 5: Radix5<TT, V>(p, xr, xi, yr, yi); break;
            case 8: Radix8<TT, V>(p, xr, xi, yr, yi); break;
            default: RadixN<V>(p, xr, xi, yr, yi); break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put<TT, V>(V r, V i, V wr, V wi, Span<float> yr, Span<float> yi, int o) where TT : struct, ITw where V : struct, IVec<V>
    {
        if (TT.On)
        {
            V.NegMulAdd(i, wi, r * wr).Store(yr, o);
            V.MulAdd(i, wr, r * wi).Store(yi, o);
        }
        else
        {
            r.Store(yr, o);
            i.Store(yi, o);
        }
    }

    /// <summary>Next q position; the last block overlaps the previous one so that no scalar tail is needed. -1 at the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Next(int q, int w, int s)
    {
        q += w;
        return q >= s ? -1 : Math.Min(q, s - w);
    }

    private static void Radix2<TT, V>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
        where TT : struct, ITw where V : struct, IVec<V>
    {
        int s = p.S, m = p.M, st = s * m;
        for (int k = 0; k < m; k++)
        {
            V wr = V.Splat(p.Wr[k]), wi = V.Splat(p.Wi[k]);
            int x = s * k, y = 2 * s * k;
            for (int q = 0; q >= 0; q = Next(q, V.Count, s))
            {
                V ar = V.Load(xr, x + q), ai = V.Load(xi, x + q), br = V.Load(xr, x + st + q), bi = V.Load(xi, x + st + q);
                (ar + br).Store(yr, y + q);
                (ai + bi).Store(yi, y + q);
                Put<TT, V>(ar - br, ai - bi, wr, wi, yr, yi, y + s + q);
            }
        }
    }

    private static void Radix3<TT, V>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
        where TT : struct, ITw where V : struct, IVec<V>
    {
        int s = p.S, m = p.M, st = s * m;
        V half = V.Splat(0.5f), sq = V.Splat(0.86602540378443864676f);
        ReadOnlySpan<float> twr = p.Wr, twi = p.Wi;
        for (int k = 0; k < m; k++)
        {
            V w1r = V.Splat(twr[k]), w1i = V.Splat(twi[k]), w2r = V.Splat(twr[m + k]), w2i = V.Splat(twi[m + k]);
            int x = s * k, y = 3 * s * k;
            for (int q = 0; q >= 0; q = Next(q, V.Count, s))
            {
                V ar = V.Load(xr, x + q), ai = V.Load(xi, x + q);
                V br = V.Load(xr, x + st + q), bi = V.Load(xi, x + st + q);
                V cr = V.Load(xr, x + 2 * st + q), ci = V.Load(xi, x + 2 * st + q);
                V sr = br + cr, si = bi + ci, dr = (br - cr) * sq, di = (bi - ci) * sq;
                (ar + sr).Store(yr, y + q);
                (ai + si).Store(yi, y + q);
                V tr = V.NegMulAdd(sr, half, ar), ti = V.NegMulAdd(si, half, ai);
                Put<TT, V>(tr + di, ti - dr, w1r, w1i, yr, yi, y + s + q);
                Put<TT, V>(tr - di, ti + dr, w2r, w2i, yr, yi, y + 2 * s + q);
            }
        }
    }

    private static void Radix4<TT, V>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
        where TT : struct, ITw where V : struct, IVec<V>
    {
        int s = p.S, m = p.M, st = s * m;
        ReadOnlySpan<float> twr = p.Wr, twi = p.Wi;
        for (int k = 0; k < m; k++)
        {
            V w1r = V.Splat(twr[k]), w1i = V.Splat(twi[k]), w2r = V.Splat(twr[m + k]), w2i = V.Splat(twi[m + k]);
            V w3r = V.Splat(twr[2 * m + k]), w3i = V.Splat(twi[2 * m + k]);
            int x = s * k, y = 4 * s * k;
            for (int q = 0; q >= 0; q = Next(q, V.Count, s))
            {
                Butterfly4(V.Load(xr, x + q), V.Load(xi, x + q), V.Load(xr, x + st + q), V.Load(xi, x + st + q),
                    V.Load(xr, x + 2 * st + q), V.Load(xi, x + 2 * st + q), V.Load(xr, x + 3 * st + q), V.Load(xi, x + 3 * st + q),
                    out V r0, out V i0, out V r1, out V i1, out V r2, out V i2, out V r3, out V i3);
                r0.Store(yr, y + q);
                i0.Store(yi, y + q);
                Put<TT, V>(r1, i1, w1r, w1i, yr, yi, y + s + q);
                Put<TT, V>(r2, i2, w2r, w2i, yr, yi, y + 2 * s + q);
                Put<TT, V>(r3, i3, w3r, w3i, yr, yi, y + 3 * s + q);
            }
        }
    }

    private static void Radix5<TT, V>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
        where TT : struct, ITw where V : struct, IVec<V>
    {
        int s = p.S, m = p.M, st = s * m;
        V c1 = V.Splat(0.30901699437494742410f), c2 = V.Splat(-0.80901699437494742410f);
        V s1 = V.Splat(0.95105651629515357212f), s2 = V.Splat(0.58778525229247312917f);
        ReadOnlySpan<float> twr = p.Wr, twi = p.Wi;
        for (int k = 0; k < m; k++)
        {
            V w1r = V.Splat(twr[k]), w1i = V.Splat(twi[k]), w2r = V.Splat(twr[m + k]), w2i = V.Splat(twi[m + k]);
            V w3r = V.Splat(twr[2 * m + k]), w3i = V.Splat(twi[2 * m + k]), w4r = V.Splat(twr[3 * m + k]), w4i = V.Splat(twi[3 * m + k]);
            int x = s * k, y = 5 * s * k;
            for (int q = 0; q >= 0; q = Next(q, V.Count, s))
            {
                V ar = V.Load(xr, x + q), ai = V.Load(xi, x + q);
                V b1r = V.Load(xr, x + st + q), b1i = V.Load(xi, x + st + q), b2r = V.Load(xr, x + 2 * st + q), b2i = V.Load(xi, x + 2 * st + q);
                V b3r = V.Load(xr, x + 3 * st + q), b3i = V.Load(xi, x + 3 * st + q), b4r = V.Load(xr, x + 4 * st + q), b4i = V.Load(xi, x + 4 * st + q);
                V p1r = b1r + b4r, p1i = b1i + b4i, d1r = b1r - b4r, d1i = b1i - b4i;
                V p2r = b2r + b3r, p2i = b2i + b3i, d2r = b2r - b3r, d2i = b2i - b3i;
                (ar + p1r + p2r).Store(yr, y + q);
                (ai + p1i + p2i).Store(yi, y + q);
                V t1r = V.MulAdd(p2r, c2, V.MulAdd(p1r, c1, ar)), t1i = V.MulAdd(p2i, c2, V.MulAdd(p1i, c1, ai));
                V t2r = V.MulAdd(p2r, c1, V.MulAdd(p1r, c2, ar)), t2i = V.MulAdd(p2i, c1, V.MulAdd(p1i, c2, ai));
                V u1r = V.MulAdd(d2r, s2, d1r * s1), u1i = V.MulAdd(d2i, s2, d1i * s1);
                V u2r = V.NegMulAdd(d2r, s1, d1r * s2), u2i = V.NegMulAdd(d2i, s1, d1i * s2);
                Put<TT, V>(t1r + u1i, t1i - u1r, w1r, w1i, yr, yi, y + s + q);
                Put<TT, V>(t2r + u2i, t2i - u2r, w2r, w2i, yr, yi, y + 2 * s + q);
                Put<TT, V>(t2r - u2i, t2i + u2r, w3r, w3i, yr, yi, y + 3 * s + q);
                Put<TT, V>(t1r - u1i, t1i + u1r, w4r, w4i, yr, yi, y + 4 * s + q);
            }
        }
    }

    private static void Radix8<TT, V>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
        where TT : struct, ITw where V : struct, IVec<V>
    {
        int s = p.S, m = p.M, st = s * m;
        ReadOnlySpan<float> twr = p.Wr, twi = p.Wi;
        for (int k = 0; k < m; k++)
        {
            int x = s * k, y = 8 * s * k;
            for (int q = 0; q >= 0; q = Next(q, V.Count, s))
            {
                int xq = x + q, yq = y + q;
                Butterfly4(V.Load(xr, xq), V.Load(xi, xq), V.Load(xr, xq + 2 * st), V.Load(xi, xq + 2 * st),
                    V.Load(xr, xq + 4 * st), V.Load(xi, xq + 4 * st), V.Load(xr, xq + 6 * st), V.Load(xi, xq + 6 * st),
                    out V e0r, out V e0i, out V e1r, out V e1i, out V e2r, out V e2i, out V e3r, out V e3i);
                Butterfly4(V.Load(xr, xq + st), V.Load(xi, xq + st), V.Load(xr, xq + 3 * st), V.Load(xi, xq + 3 * st),
                    V.Load(xr, xq + 5 * st), V.Load(xi, xq + 5 * st), V.Load(xr, xq + 7 * st), V.Load(xi, xq + 7 * st),
                    out V o0r, out V o0i, out V o1r, out V o1i, out V o2r, out V o2i, out V o3r, out V o3i);
                (e0r + o0r).Store(yr, yq);
                (e0i + o0i).Store(yi, yq);
                Tws<TT, V>(e0r - o0r, e0i - o0i, twr, twi, 3 * m + k, yr, yi, yq + 4 * s);
                V h = V.Splat(0.70710678118654752440f);
                V t1r = (o1r + o1i) * h, t1i = (o1i - o1r) * h;
                Tws<TT, V>(e1r + t1r, e1i + t1i, twr, twi, k, yr, yi, yq + s);
                Tws<TT, V>(e1r - t1r, e1i - t1i, twr, twi, 4 * m + k, yr, yi, yq + 5 * s);
                Tws<TT, V>(e2r + o2i, e2i - o2r, twr, twi, m + k, yr, yi, yq + 2 * s);
                Tws<TT, V>(e2r - o2i, e2i + o2r, twr, twi, 5 * m + k, yr, yi, yq + 6 * s);
                V t3r = (o3i - o3r) * h, t3i = (o3r + o3i) * h;
                Tws<TT, V>(e3r + t3r, e3i - t3i, twr, twi, 2 * m + k, yr, yi, yq + 3 * s);
                Tws<TT, V>(e3r - t3r, e3i + t3i, twr, twi, 6 * m + k, yr, yi, yq + 7 * s);
            }
        }
    }

    /// <summary>Multiplies by the broadcast twiddle t and stores.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Tws<TT, V>(V r, V i, ReadOnlySpan<float> twr, ReadOnlySpan<float> twi, int t, Span<float> yr, Span<float> yi, int o)
        where TT : struct, ITw where V : struct, IVec<V>
    {
        if (TT.On) Put<TT, V>(r, i, V.Splat(twr[t]), V.Splat(twi[t]), yr, yi, o);
        else Put<TT, V>(r, i, default, default, yr, yi, o);
    }

    private static void RadixN<V>(Pass p, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi) where V : struct, IVec<V>
    {
        int s = p.S, m = p.M, r = p.R, st = s * m;
        for (int k = 0; k < m; k++)
            for (int j = 0; j < r; j++)
            {
                V wr = j == 0 ? V.Splat(1) : V.Splat(p.Wr[(j - 1) * m + k]), wi = j == 0 ? default : V.Splat(p.Wi[(j - 1) * m + k]);
                for (int q = 0; q >= 0; q = Next(q, V.Count, s))
                {
                    V sr = V.Load(xr, s * k + q), si = V.Load(xi, s * k + q);
                    for (int l = 1, e = j; l < r; l++)
                    {
                        V dr = V.Splat(p.Dr[e]), di = V.Splat(p.Di[e]), ar = V.Load(xr, s * k + l * st + q), ai = V.Load(xi, s * k + l * st + q);
                        sr = V.NegMulAdd(ai, di, V.MulAdd(ar, dr, sr));
                        si = V.MulAdd(ai, dr, V.MulAdd(ar, di, si));
                        if ((e += j) >= r) e -= r;
                    }
                    Put<Tw, V>(sr, si, wr, wi, yr, yi, s * (r * k + j) + q);
                }
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly4<V>(V ar, V ai, V br, V bi, V cr, V ci, V dr, V di,
        out V r0, out V i0, out V r1, out V i1, out V r2, out V i2, out V r3, out V i3) where V : struct, IVec<V>
    {
        V t0r = ar + cr, t0i = ai + ci, t1r = ar - cr, t1i = ai - ci;
        V t2r = br + dr, t2i = bi + di, t3r = br - dr, t3i = bi - di;
        r0 = t0r + t2r;
        i0 = t0i + t2i;
        r2 = t0r - t2r;
        i2 = t0i - t2i;
        r1 = t1r + t3i;
        i1 = t1i - t3r;
        r3 = t1r - t3i;
        i3 = t1i + t3r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CMul(ref F8 r, ref F8 i, F8 wr, F8 wi)
    {
        F8 t = F8.NegMulAdd(i, wi, r * wr);
        i = F8.MulAdd(i, wr, r * wi);
        r = t;
    }

    /// <summary>First stage (S = 1): vectorised over p, then transposed into place.</summary>
    private static void First8(Pass ps, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
    {
        int m = ps.M;
        ReadOnlySpan<float> wr = ps.Wr, wi = ps.Wi;
        for (int p = 0; p >= 0; p = Next(p, 8, m))
        {
            Butterfly4(F8.Load(xr, p), F8.Load(xi, p), F8.Load(xr, p + 2 * m), F8.Load(xi, p + 2 * m),
                F8.Load(xr, p + 4 * m), F8.Load(xi, p + 4 * m), F8.Load(xr, p + 6 * m), F8.Load(xi, p + 6 * m),
                out F8 e0r, out F8 e0i, out F8 e1r, out F8 e1i, out F8 e2r, out F8 e2i, out F8 e3r, out F8 e3i);
            Butterfly4(F8.Load(xr, p + m), F8.Load(xi, p + m), F8.Load(xr, p + 3 * m), F8.Load(xi, p + 3 * m),
                F8.Load(xr, p + 5 * m), F8.Load(xi, p + 5 * m), F8.Load(xr, p + 7 * m), F8.Load(xi, p + 7 * m),
                out F8 o0r, out F8 o0i, out F8 o1r, out F8 o1i, out F8 o2r, out F8 o2i, out F8 o3r, out F8 o3i);
            F8 h = F8.Splat(0.70710678118654752440f);
            F8 t1r = (o1r + o1i) * h, t1i = (o1i - o1r) * h, t3r = (o3i - o3r) * h, t3i = (o3r + o3i) * h;
            F8 r0 = e0r + o0r, i0 = e0i + o0i, r4 = e0r - o0r, i4 = e0i - o0i;
            F8 r1 = e1r + t1r, i1 = e1i + t1i, r5 = e1r - t1r, i5 = e1i - t1i;
            F8 r2 = e2r + o2i, i2 = e2i - o2r, r6 = e2r - o2i, i6 = e2i + o2r;
            F8 r3 = e3r + t3r, i3 = e3i - t3i, r7 = e3r - t3r, i7 = e3i + t3i;
            CMul(ref r1, ref i1, F8.Load(wr, p), F8.Load(wi, p));
            CMul(ref r2, ref i2, F8.Load(wr, p + m), F8.Load(wi, p + m));
            CMul(ref r3, ref i3, F8.Load(wr, p + 2 * m), F8.Load(wi, p + 2 * m));
            CMul(ref r4, ref i4, F8.Load(wr, p + 3 * m), F8.Load(wi, p + 3 * m));
            CMul(ref r5, ref i5, F8.Load(wr, p + 4 * m), F8.Load(wi, p + 4 * m));
            CMul(ref r6, ref i6, F8.Load(wr, p + 5 * m), F8.Load(wi, p + 5 * m));
            CMul(ref r7, ref i7, F8.Load(wr, p + 6 * m), F8.Load(wi, p + 6 * m));
            Transpose8(r0.V, r1.V, r2.V, r3.V, r4.V, r5.V, r6.V, r7.V, yr.Slice(8 * p, 64));
            Transpose8(i0.V, i1.V, i2.V, i3.V, i4.V, i5.V, i6.V, i7.V, yi.Slice(8 * p, 64));
        }
    }

    private static void First4(Pass ps, ReadOnlySpan<float> xr, ReadOnlySpan<float> xi, Span<float> yr, Span<float> yi)
    {
        int m = ps.M;
        ReadOnlySpan<float> wr = ps.Wr, wi = ps.Wi;
        for (int p = 0; p >= 0; p = Next(p, 8, m))
        {
            Butterfly4(F8.Load(xr, p), F8.Load(xi, p), F8.Load(xr, p + m), F8.Load(xi, p + m),
                F8.Load(xr, p + 2 * m), F8.Load(xi, p + 2 * m), F8.Load(xr, p + 3 * m), F8.Load(xi, p + 3 * m),
                out F8 r0, out F8 i0, out F8 r1, out F8 i1, out F8 r2, out F8 i2, out F8 r3, out F8 i3);
            CMul(ref r1, ref i1, F8.Load(wr, p), F8.Load(wi, p));
            CMul(ref r2, ref i2, F8.Load(wr, p + m), F8.Load(wi, p + m));
            CMul(ref r3, ref i3, F8.Load(wr, p + 2 * m), F8.Load(wi, p + 2 * m));
            Transpose4(r0.V, r1.V, r2.V, r3.V, yr.Slice(4 * p, 32));
            Transpose4(i0.V, i1.V, i2.V, i3.V, yi.Slice(4 * p, 32));
        }
    }

    /// <summary>d[8*i + j] = a_j[i]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose8(Vector256<float> a0, Vector256<float> a1, Vector256<float> a2, Vector256<float> a3,
        Vector256<float> a4, Vector256<float> a5, Vector256<float> a6, Vector256<float> a7, Span<float> d)
    {
        var t0 = Avx.UnpackLow(a0, a1);
        var t1 = Avx.UnpackHigh(a0, a1);
        var t2 = Avx.UnpackLow(a2, a3);
        var t3 = Avx.UnpackHigh(a2, a3);
        var t4 = Avx.UnpackLow(a4, a5);
        var t5 = Avx.UnpackHigh(a4, a5);
        var t6 = Avx.UnpackLow(a6, a7);
        var t7 = Avx.UnpackHigh(a6, a7);
        var u0 = Avx.UnpackLow(t0.AsDouble(), t2.AsDouble()).AsSingle();
        var u1 = Avx.UnpackHigh(t0.AsDouble(), t2.AsDouble()).AsSingle();
        var u2 = Avx.UnpackLow(t1.AsDouble(), t3.AsDouble()).AsSingle();
        var u3 = Avx.UnpackHigh(t1.AsDouble(), t3.AsDouble()).AsSingle();
        var u4 = Avx.UnpackLow(t4.AsDouble(), t6.AsDouble()).AsSingle();
        var u5 = Avx.UnpackHigh(t4.AsDouble(), t6.AsDouble()).AsSingle();
        var u6 = Avx.UnpackLow(t5.AsDouble(), t7.AsDouble()).AsSingle();
        var u7 = Avx.UnpackHigh(t5.AsDouble(), t7.AsDouble()).AsSingle();
        Avx.Permute2x128(u0, u4, 0x20).CopyTo(d);
        Avx.Permute2x128(u1, u5, 0x20).CopyTo(d[8..]);
        Avx.Permute2x128(u2, u6, 0x20).CopyTo(d[16..]);
        Avx.Permute2x128(u3, u7, 0x20).CopyTo(d[24..]);
        Avx.Permute2x128(u0, u4, 0x31).CopyTo(d[32..]);
        Avx.Permute2x128(u1, u5, 0x31).CopyTo(d[40..]);
        Avx.Permute2x128(u2, u6, 0x31).CopyTo(d[48..]);
        Avx.Permute2x128(u3, u7, 0x31).CopyTo(d[56..]);
    }

    /// <summary>d[4*i + j] = a_j[i]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose4(Vector256<float> a0, Vector256<float> a1, Vector256<float> a2, Vector256<float> a3, Span<float> d)
    {
        var t0 = Avx.UnpackLow(a0, a1).AsDouble();
        var t1 = Avx.UnpackHigh(a0, a1).AsDouble();
        var t2 = Avx.UnpackLow(a2, a3).AsDouble();
        var t3 = Avx.UnpackHigh(a2, a3).AsDouble();
        var u0 = Avx.UnpackLow(t0, t2).AsSingle();
        var u1 = Avx.UnpackHigh(t0, t2).AsSingle();
        var u2 = Avx.UnpackLow(t1, t3).AsSingle();
        var u3 = Avx.UnpackHigh(t1, t3).AsSingle();
        Avx.Permute2x128(u0, u1, 0x20).CopyTo(d);
        Avx.Permute2x128(u2, u3, 0x20).CopyTo(d[8..]);
        Avx.Permute2x128(u0, u1, 0x31).CopyTo(d[16..]);
        Avx.Permute2x128(u2, u3, 0x31).CopyTo(d[24..]);
    }
}
