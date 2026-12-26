// Port of libavfilter/af_afreqshift.c (LGPL-2.1-or-later): afreqshift and aphaseshift.
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class FrequencyShiftFilter(bool phase) : TypedFilter
{
    private const int Max = 16;
    private readonly double[] _c = new double[Max * 2];
    private Array? _typed;
    private int _count;
    private long _samples;

    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);

    private static double Power(double x, long n)
    {
        double z = 1.0;
        for (; n != 0; n >>= 1, x *= x) if ((n & 1) != 0) z *= x;
        return z;
    }

    /// <summary>compute_acc_num and compute_acc_den.</summary>
    private static double Sum(double q, int order, int c, bool sine)
    {
        double sum = 0.0, v;
        long i = sine ? 0 : 1;
        int j = sine ? 1 : -1;
        do
        {
            v = Power(q, sine ? i * (i + 1) : i * i);
            v *= (sine ? Math.Sin((i * 2 + 1) * c * Math.PI / order) : Math.Cos(i * 2 * c * Math.PI / order)) * j;
            sum += v;
            j = -j;
            i++;
        } while (Math.Abs(v) > 1e-100);
        return sum;
    }

    private void Design()
    {
        int n = _count * 2, order = n * 2 + 1;
        double k = Math.Tan((1.0 - 2.0 * 20.0 / In.SampleRate * 2.0) * Math.PI / 4.0);
        k *= k;
        double kk = Math.Pow(1 - k * k, 0.25), e = 0.5 * (1.0 - kk) / (1.0 + kk), e2 = e * e, e4 = e2 * e2, q = e * (1.0 + e4 * (2.0 + e4 * (15.0 + 150.0 * e4)));
        for (int i = 0; i < n; i++)
        {
            double num = Sum(q, order, i + 1, true) * Math.Pow(q, 0.25), den = Sum(q, order, i + 1, false) + 0.5, ww = num / den, sq = ww * ww;
            double x = Math.Sqrt((1 - sq * k) * (1 - sq / k)) / (1 + sq);
            _c[i / 2 + (i & 1) * n / 2] = (1 - x) / (1 + x);
        }
    }

    private struct Section<T>
    {
        public T I1, I2, O1, O2;
    }

    private protected override void Process<T>(Samples<T> s, int count)
    {
        int n = Options.I("order");
        if (n != _count)
        {
            _count = n;
            Design();
            var t = new T[2 * n];
            for (int i = 0; i < t.Length; i++) t[i] = FMath<T>.C(_c[i]);
            _typed = t;
        }
        var state = State<Section<T>>(Max * 2);
        var c = (T[])_typed!;
        T level = FMath<T>.C(Options.D("level")), shift, cos = default, sin = default, ts = FMath<T>.C(1.0 / In.SampleRate);
        if (phase)
        {
            shift = FMath<T>.C(Options.D("shift") * Math.PI);
            cos = FMath<T>.C(Math.Cos(FMath<T>.D(shift)));
            sin = FMath<T>.C(Math.Sin(FMath<T>.D(shift)));
        }
        else shift = FMath<T>.C(Options.D("shift"));
        for (int ch = 0; ch < s.Planes; ch++)
        {
            Span<Section<T>> a = state[ch].AsSpan(0, n), b = state[ch].AsSpan(n, n);
            ReadOnlySpan<T> ca = c.AsSpan(0, n), cb = c.AsSpan(n);
            var d = s.Span(ch);
            for (int i = 0; i < d.Length; i++)
            {
                T re = Run(a, ca, d[i]), im;
                Run(b, cb, d[i]);
                im = b[^1].O2;
                if (!phase)
                {
                    T theta = FMath<T>.C(2.0 * Math.PI * FMath<T>.D(shift * T.CreateTruncating(_samples + i) * ts % T.One));
                    cos = T.Cos(theta);
                    sin = T.Sin(theta);
                }
                d[i] = (re * cos - im * sin) * level;
            }
        }
        _samples += count;
    }

    private static T Run<T>(Span<Section<T>> s, ReadOnlySpan<T> c, T x) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        for (int j = 0; j < s.Length && j < c.Length; j++)
        {
            ref var q = ref s[j];
            T y = c[j] * (x + q.O2) - q.I2;
            q.I2 = q.I1;
            q.I1 = x;
            q.O2 = q.O1;
            q.O1 = y;
            x = y;
        }
        return x;
    }
}
