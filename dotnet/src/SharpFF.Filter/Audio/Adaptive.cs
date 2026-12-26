// Port of libavfilter/af_arls.c, af_anlms.c, af_aap.c and their templates (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>An adaptive FIR filter that makes the first input like the second one.</summary>
public abstract class AdaptiveFilter() : ActivateAudioFilter(2)
{
    private protected sealed class Channel<T> where T : struct
    {
        public int Offset, Offset1, Offset2;
        public T[] Delay = [], Coeffs = [], Tmp = [], P = [], Gains = [], X = [], E = [], W = [], Mi = [];
        public T[][] M = [];
        public int[] Pivot = [];
    }

    private readonly Samples<float> _fi = new(), _fd = new();
    private readonly Samples<double> _di = new(), _dd = new();
    private Array? _state;
    protected int Order, Kernel;

    protected override bool InternalTimeline => true;

    /// <summary>One sample: returns the filter's output for the input.</summary>
    private protected abstract T Step<T>(Channel<T> c, T input, T desired) where T : struct, IBinaryFloatingPointIeee754<T>;
    private protected abstract void Setup<T>(Channel<T> c) where T : struct, IBinaryFloatingPointIeee754<T>;

    protected internal override void QueryFormats()
    {
        switch (Name == "anlms" ? 1 : Options.I("precision"))
        {
            case 0: SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP); break;
            case 1: SetSampleFormats(SampleFormat.FltP); break;
            default: SetSampleFormats(SampleFormat.DblP); break;
        }
    }

    protected internal override void ConfigureOutput(Link o)
    {
        OnOptionsChanged();
        Order = Options.I("order");
        Kernel = MathUtil.Align(Order, 16);
        _state = o.SampleFormat == SampleFormat.FltP ? Create<float>(o.Layout.Channels) : Create<double>(o.Layout.Channels);
    }

    private Channel<T>[] Create<T>(int channels) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        var r = new Channel<T>[channels];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = new() { Delay = new T[2 * Kernel], Coeffs = new T[2 * Kernel], Tmp = new T[Kernel] };
            Setup(r[i]);
        }
        return r;
    }

    /// <summary>fir_sample.</summary>
    private protected T Fir<T>(Channel<T> c, T sample) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        int offset = c.Offset;
        c.Delay[offset + Order] = sample;
        c.Delay[offset] = sample;
        c.Coeffs.AsSpan(Order - offset, Order).CopyTo(c.Tmp);
        T r = Dsp<T>.Dot(c.Delay.AsSpan(0, Kernel), c.Tmp.AsSpan(0, Kernel));
        c.Offset = offset == 0 ? Order - 1 : offset - 1;
        return r;
    }

    private void Process<T>(Samples<T> input, Samples<T> desired) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        int mode = Options.I("out_mode");
        for (int c = 0; c < input.Planes; c++)
        {
            var ch = ((Channel<T>[])_state!)[c];
            Span<T> s = input.Span(c), d = desired.Span(c);
            for (int n = 0; n < s.Length; n++)
            {
                T i = s[n], o = Step(ch, i, d[n]);
                if (Enabled) s[n] = mode switch { 0 => i, 1 => d[n], 2 => d[n] - o, 3 => i - o, _ => o };
            }
        }
    }

    private void Output<T>(Frame f, Frame desired, Samples<T> a, Samples<T> b) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        Process(a.Load(f), b.Load(desired));
        var o = NewAudio(Out, f.SampleCount);
        (o.Pts, o.Duration) = (f.Pts, f.Duration);
        a.Save(o);
        Graph.Recycle(f);
        Graph.Recycle(desired);
        Send(0, o);
    }

    protected override bool Activate()
    {
        int n = Math.Min(QueuedSamples(0), QueuedSamples(1));
        if (n > 0)
        {
            Frame f = TakeSamples(0, n)!, d = TakeSamples(1, n)!;
            if (f.SampleFormat == SampleFormat.FltP) Output(f, d, _fi, _fd);
            else Output(f, d, _di, _dd);
            return true;
        }
        for (int i = 0; i < 2; i++)
            if (Ended(i, out long pts))
            {
                SendEof(0, pts);
                return false;
            }
        for (int i = 0; i < 2; i++)
            if (QueuedSamples(i) == 0)
            {
                Want(i);
                break;
            }
        return false;
    }
}

public sealed class ArlsFilter : AdaptiveFilter
{
    private float _lambda;
    protected override void OnOptionsChanged() => _lambda = Options.F("lambda");

    private protected override void Setup<T>(Channel<T> c)
    {
        c.Offset = Order - 1;
        c.P = new T[(long)Order * Order];
        c.Gains = new T[Order];
        T delta = FMath<T>.C(Options.F("delta"));
        for (int i = 0; i < Order; i++) c.P[i * Order + i] = delta;
    }

    private protected override T Step<T>(Channel<T> c, T input, T desired)
    {
        int order = Order, offset = c.Offset;
        T lambda = FMath<T>.C(_lambda), g = lambda, output = Fir(c, input), e = desired - output;
        Span<T> u = c.Tmp.AsSpan(0, order), gains = c.Gains;
        ReadOnlySpan<T> delay = c.Delay.AsSpan(offset, order);
        // P is symmetric, so that the sums over its rows can be done for all rows at once
        u.Clear();
        for (int k = 0; k < delay.Length; k++) Dsp<T>.AddScaled(u, c.P.AsSpan(k * order, order), delay[k]);
        for (int i = 0; i < delay.Length; i++) g += u[i] * delay[i];
        g = T.One / g;
        for (int i = 0; i < gains.Length; i++)
        {
            gains[i] = u[i] * g;
            c.Coeffs[i] = c.Coeffs[order + i] = c.Coeffs[i] + gains[i] * e;
        }
        T half = FMath<T>.C(0.5);
        int w = Vector256<T>.Count;
        Vector256<T> vh = Vector256.Create(half), vl = Vector256.Create(lambda);
        for (int i = 0; i < gains.Length; i++)
        {
            var row = c.P.AsSpan(i * order, order);
            T gi = gains[i], ui = u[i];
            int k = 0;
            Vector256<T> vg = Vector256.Create(gi), vu = Vector256.Create(ui);
            for (; k <= row.Length - w; k += w)
            {
                var p = row.Slice(k, w);
                ((Vector256.Create<T>(p) - (vg * Vector256.Create<T>(u.Slice(k, w)) + Vector256.Create<T>(gains.Slice(k, w)) * vu) * vh) * vl).CopyTo(p);
            }
            for (; k < row.Length; k++) row[k] = (row[k] - (gi * u[k] + gains[k] * ui) * half) * lambda;
        }
        return output;
    }
}

public sealed class AnlmsFilter(bool fourth) : AdaptiveFilter
{
    private float _leakage, _mu, _eps;
    protected override void OnOptionsChanged() => (_leakage, _mu, _eps) = (Options.F("leakage"), Options.F("mu"), Options.F("eps"));
    private protected override void Setup<T>(Channel<T> c) { }

    private protected override T Step<T>(Channel<T> c, T input, T desired)
    {
        T leakage = FMath<T>.C(_leakage), mu = FMath<T>.C(_mu), a = T.One - leakage;
        int offset = c.Offset;
        T output = Fir(c, input), e = desired - output;
        T sum = Dsp<T>.Dot(c.Delay.AsSpan(0, Kernel), c.Delay.AsSpan(0, Kernel)), norm = FMath<T>.C(_eps) + sum, b = mu * e / norm;
        if (fourth) b *= e * e;
        c.Delay.AsSpan(offset, Order).CopyTo(c.Tmp);
        var k = c.Coeffs.AsSpan(0, Kernel);
        Dsp<T>.Scale(k, a);
        Dsp<T>.Mac(k, c.Tmp.AsSpan(0, Kernel), b);
        c.Coeffs.AsSpan(0, Order).CopyTo(c.Coeffs.AsSpan(Order));
        return output;
    }
}

public sealed class AapFilter : AdaptiveFilter
{
    private int _projection;
    private float _mu, _delta;
    protected override void OnOptionsChanged() => (_mu, _delta) = (Options.F("mu"), Options.F("delta"));

    private protected override void Setup<T>(Channel<T> c)
    {
        int n = _projection = Options.I("projection");
        c.X = new T[2 * (n + Order)];
        c.E = new T[2 * n];
        c.W = new T[n];
        c.Gains = new T[Order];
        c.P = new T[n * n];
        c.Mi = new T[n * n];
        c.Pivot = new int[n + 1];
        c.M = new T[n][];
        for (int i = 0; i < n; i++) c.M[i] = new T[n];
    }

    /// <summary>LU decomposition with pivoting. It swaps the rows for good: the next matrix is filled in by the original row order, as in C.</summary>
    private static void Decompose<T>(T[][] m, int[] p, T tolerance) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        int n = m.Length;
        for (int i = 0; i <= n; i++) p[i] = i;
        for (int i = 0; i < n; i++)
        {
            T max = T.Zero;
            int imax = i;
            for (int k = i; k < n; k++)
            {
                T v = T.Abs(m[k][i]);
                if (!(v > max)) continue;
                (max, imax) = (v, k);
            }
            if (max < tolerance) return;
            if (imax != i)
            {
                (p[i], p[imax]) = (p[imax], p[i]);
                (m[i], m[imax]) = (m[imax], m[i]);
                p[n]++;
            }
            var mi = m[i];
            for (int j = i + 1; j < n; j++)
            {
                var mj = m[j];
                T f = mj[i] /= mi[i];
                for (int k = i + 1; k < n; k++) mj[k] -= f * mi[k];
            }
        }
    }

    private static void Invert<T>(T[][] m, int[] p, T[] r) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        int n = m.Length;
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                T v = p[i] == j ? T.One : T.Zero;
                for (int k = 0; k < i; k++) v -= m[i][k] * r[k * n + j];
                r[i * n + j] = v;
            }
            for (int i = n - 1; i >= 0; i--)
            {
                T v = r[i * n + j];
                for (int k = i + 1; k < n; k++) v -= m[i][k] * r[k * n + j];
                r[i * n + j] = v / m[i][i];
            }
        }
    }

    private readonly Dictionary<object, object> _rows = [];

    private protected override T Step<T>(Channel<T> c, T input, T desired)
    {
        int n = _projection, order = Order, length = n + order, o1 = c.Offset1, o2 = c.Offset2;
        // the memory rows of the matrix, which keep their order
        if (!_rows.TryGetValue(c, out var saved)) _rows[c] = saved = c.M.Clone();
        var rows = (T[][])saved;
        c.X[o2 + length] = c.X[o2] = input;
        T output = Fir(c, input), delta = FMath<T>.C(_delta), mu = FMath<T>.C(_mu);
        c.E[o1] = c.E[o1 + n] = desired - output;
        ReadOnlySpan<T> x = c.X.AsSpan(o2, length);
        for (int i = 0; i < n; i++)
        {
            var a = x.Slice(i, order);
            for (int j = i; j < n; j++)
            {
                T sum = T.Zero;
                var b = x.Slice(j, order);
                for (int k = 0; k < a.Length && k < b.Length; k++) sum += a[k] * b[k];
                rows[i][j] = sum;
                if (i != j) rows[j][i] = sum;
            }
            rows[i][i] += delta;
        }
        Decompose(c.M, c.Pivot, FMath<T>.C(0.00001f));
        Invert(c.M, c.Pivot, c.Mi);
        for (int i = 0; i < n; i++)
        {
            T sum = T.Zero;
            for (int j = 0; j < n; j++) sum += c.Mi[i * n + j] * c.E[j + o1];
            c.W[i] = sum;
        }
        Span<T> d = c.Gains;
        d.Clear();
        for (int j = 0; j < n; j++) Dsp<T>.AddScaled(d, x.Slice(j, order), c.W[j]);
        Dsp<T>.AddScaled(c.Coeffs.AsSpan(0, order), d, mu);
        c.Coeffs.AsSpan(0, order).CopyTo(c.Coeffs.AsSpan(order));
        c.Offset1 = o1 == 0 ? n - 1 : o1 - 1;
        c.Offset2 = o2 == 0 ? length - 1 : o2 - 1;
        return output;
    }
}
