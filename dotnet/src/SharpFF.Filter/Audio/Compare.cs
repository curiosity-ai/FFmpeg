// Port of libavfilter/af_asdr.c, af_axcorrelate.c, af_amultiply.c and af_drmeter.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Numerics.Tensors;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>asdr, asisdr and apsnr: print how far the second input is from the first one.</summary>
public sealed class SdrFilter(int kind) : ActivateAudioFilter(2)
{
    private readonly Samples<float> _fu = new(), _fv = new();
    private readonly Samples<double> _du = new(), _dv = new();
    private double[] _u = [], _v = [], _uv = [];
    private long _count;
    private double _max;

    protected internal override bool MetadataOnly => true;
    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link link)
    {
        int n = Channels;
        (_u, _v, _uv) = (new double[n], new double[n], new double[n]);
        _max = link.SampleFormat == SampleFormat.FltP ? float.MaxValue : double.MaxValue;
    }

    private void Measure<T>(Samples<T> a, Samples<T> b) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        for (int c = 0; c < _u.Length; c++)
        {
            ReadOnlySpan<T> us = a.Span(c), vs = b.Span(c)[..us.Length];
            double su = 0, sv = 0, suv = 0;
            if (kind == 1)
                for (int i = 0; i < us.Length; i++)
                {
                    su += FMath<T>.D(us[i] * us[i]);
                    sv += FMath<T>.D(vs[i] * vs[i]);
                    suv += FMath<T>.D(us[i] * vs[i]);
                }
            else
                for (int i = 0; i < us.Length; i++)
                {
                    T d = us[i] - vs[i];
                    su += FMath<T>.D(us[i] * us[i]);
                    suv += FMath<T>.D(d * d);
                }
            _u[c] += su;
            _v[c] += sv;
            _uv[c] += suv;
        }
    }

    protected override bool Activate()
    {
        int n = Math.Min(QueuedSamples(0), QueuedSamples(1));
        if (n > 0)
        {
            Frame u = TakeSamples(0, n)!, v = TakeSamples(1, n)!;
            if (Enabled)
            {
                if (u.SampleFormat == SampleFormat.FltP) Measure(_fu.Load(u), _fv.Load(v));
                else Measure(_du.Load(u), _dv.Load(v));
            }
            Graph.Recycle(v);
            _count += n;
            Send(0, u);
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

    public override void Dispose()
    {
        for (int c = 0; c < _u.Length; c++)
        {
            if (kind == 0) Info($"SDR ch{c}: {CFormat.G(10.0 * Math.Log10(_u[c] / _uv[c]))} dB");
            else if (kind == 1)
            {
                double s = _uv[c] / _v[c], r = s * s * _v[c] / FMath<double>.Max(0.0, _u[c] + s * s * _v[c] - 2.0 * s * _uv[c]);
                Info($"SI-SDR ch{c}: {CFormat.G(10.0 * Math.Log10(r))} dB");
            }
            else Info($"PSNR ch{c}: {CFormat.G(_uv[c] > 0.0 ? 2.0 * Math.Log(_max) - Math.Log(_count / _uv[c]) : double.PositiveInfinity)} dB");
        }
        _u = [];
        base.Dispose();
    }
}

public sealed class MultiplyFilter() : ActivateAudioFilter(2)
{
    private readonly Samples<float> _fa = new(), _fb = new();
    private readonly Samples<double> _da = new(), _db = new();

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    protected override bool Activate()
    {
        int n = Math.Min(QueuedSamples(0), QueuedSamples(1));
        if (n > 0)
        {
            Frame a = TakeSamples(0, n)!, b = TakeSamples(1, n)!, o = NewAudio(Out, n);
            (o.Pts, o.Duration) = (a.Pts, a.Duration);
            if (a.SampleFormat.BytesPerSample == 4) Multiply(_fa.Load(a), _fb.Load(b)).Save(o);
            else Multiply(_da.Load(a), _db.Load(b)).Save(o);
            Graph.Recycle(a);
            Graph.Recycle(b);
            Send(0, o);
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

    private static Samples<T> Multiply<T>(Samples<T> a, Samples<T> b) where T : struct, IBinaryFloatingPointIeee754<T>
    {
        for (int c = 0; c < a.Planes; c++) TensorPrimitives.Multiply(a.Span(c), b.Span(c), a.Span(c));
        return a;
    }
}

public sealed class CrossCorrelateFilter() : ActivateAudioFilter(2)
{
    private abstract class State
    {
        public int Available => Math.Min(Count[0], Count[1]);
        public readonly int[] Count = new int[2];
        public abstract void Write(int input, Frame? f, int count);
        public abstract void Run(Frame o, int size, int algo);
    }

    private sealed class State<T>(int channels) : State where T : struct, IBinaryFloatingPointIeee754<T>
    {
        private readonly Samples<T> _s = new();
        private readonly T[][] _x = Enumerable.Range(0, 2 * channels).Select(static _ => Array.Empty<T>()).ToArray(), _sums = Enumerable.Range(0, channels).Select(static _ => new T[5]).ToArray();
        private bool _used;

        public override void Write(int input, Frame? f, int count)
        {
            if (f is not null) _s.Load(f);
            for (int c = 0; c < channels; c++)
            {
                ref var a = ref _x[2 * c + input];
                if (a.Length < Count[input] + count) Array.Resize(ref a, Math.Max(2 * a.Length, Count[input] + count));
                var d = a.AsSpan(Count[input], count);
                if (f is null) d.Clear();
                else _s.Span(c).CopyTo(d);
            }
            Count[input] += count;
        }

        private static T Sum(ReadOnlySpan<T> a)
        {
            T s = T.Zero;
            foreach (T v in a) s += v;
            return s;
        }

        private static T Sum(ReadOnlySpan<T> a, ReadOnlySpan<T> b)
        {
            T s = T.Zero;
            b = b[..a.Length];
            for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
            return s;
        }

        private static T Correlate(ReadOnlySpan<T> x, ReadOnlySpan<T> y, T sumx, T sumy, T size, T small)
        {
            T xm = sumx / size, ym = sumy / size, num = T.Zero, d0 = T.Zero, d1 = T.Zero;
            y = y[..x.Length];
            for (int i = 0; i < x.Length; i++)
            {
                T xd = x[i] - xm, yd = y[i] - ym;
                num += xd * yd;
                d0 += xd * xd;
                d1 += yd * yd;
            }
            num /= size;
            T den = T.Sqrt(d0 * d1 / size / size);
            return den <= small ? T.Zero : num / den;
        }

        private static T FFMax(T a) => a > T.Zero ? a : T.Zero;

        public override void Run(Frame o, int size, int algo)
        {
            int n = o.SampleCount;
            T sz = T.CreateTruncating(size), small = FMath<T>.C(typeof(T) == typeof(float) ? 1e-6f : 1e-9), one = T.One;
            _s.Alloc(channels, n);
            for (int c = 0; c < channels; c++)
            {
                ReadOnlySpan<T> x = _x[2 * c].AsSpan(0, n + size), y = _x[2 * c + 1].AsSpan(0, n + size), xi = x[size..], yi = y[size..];
                var d = _s.Span(c);
                var st = _sums[c];
                if (!_used)
                {
                    ReadOnlySpan<T> a = x[..size], b = y[..size];
                    (st[0], st[1], st[2], st[3], st[4]) = (Sum(a), Sum(b), Sum(a, b), Sum(a, a), Sum(b, b));
                }
                T mx = st[0], my = st[1], num = st[2], dx = st[3], dy = st[4];
                for (int i = 0; i < d.Length; i++)
                {
                    T vx = x[i], vy = y[i], wx = xi[i], wy = yi[i];
                    if (algo == 0) d[i] = Correlate(x.Slice(i, size), y.Slice(i, size), mx, my, sz, small);
                    else
                    {
                        T v, den;
                        if (algo == 1)
                        {
                            v = num / sz;
                            den = T.Sqrt(dx * dy / sz / sz);
                        }
                        else
                        {
                            T xm = mx / sz, ym = my / sz;
                            v = num - sz * xm * ym;
                            den = T.Sqrt(FMath<T>.Max(dx - sz * xm * xm, T.Zero)) * T.Sqrt(FMath<T>.Max(dy - sz * ym * ym, T.Zero));
                        }
                        d[i] = den <= small ? T.Zero : FMath<T>.Clip(v / den, -one, one);
                        num -= vx * vy;
                        num += wx * wy;
                        dx -= vx * vx;
                        dx += wx * wx;
                        dx = FFMax(dx);
                        dy -= vy * vy;
                        dy += wy * wy;
                        dy = FFMax(dy);
                    }
                    mx -= vx;
                    mx += wx;
                    my -= vy;
                    my += wy;
                }
                (st[0], st[1], st[2], st[3], st[4]) = (mx, my, num, dx, dy);
                for (int i = 0; i < 2; i++) _x[2 * c + i].AsSpan(n, Count[i] - n).CopyTo(_x[2 * c + i]);
            }
            _used = true;
            Count[0] -= n;
            Count[1] -= n;
            _s.Save(o);
        }
    }

    private State _state = null!;
    private int _size, _algo;
    private long _pts = FFConst.NoPts;
    private bool _eof;

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link link)
    {
        (_size, _algo) = (Options.I("size"), Options.I("algo"));
        _state = link.SampleFormat == SampleFormat.FltP ? new State<float>(Channels) : new State<double>(Channels);
    }

    protected override bool Activate()
    {
        for (int i = 0; i < 2 && !_eof; i++)
            if (TakeFrame(i) is { } f)
            {
                if (_pts == FFConst.NoPts) _pts = f.Pts;
                _state.Write(i, f, f.SampleCount);
                Graph.Recycle(f);
            }
        int n = _state.Available - _size;
        if (n > 0)
        {
            var o = NewAudio(Out, n);
            _state.Run(o, _size, _algo);
            o.Pts = _pts;
            _pts = unchecked(_pts + n);
            Send(0, o);
            return true;
        }
        for (int i = 0; i < 2 && !_eof; i++)
            if (Ended(i))
            {
                _eof = true;
                _state.Write(0, null, _size);
                _state.Write(1, null, _size);
            }
        if (_eof)
        {
            if (_state.Available > _size) return true;
            SendEof(0, _pts);
            return false;
        }
        for (int i = 0; i < 2; i++)
            if (_state.Count[i] <= _size)
            {
                Want(i);
                break;
            }
        return false;
    }
}

public sealed class DrMeterFilter : AudioFilter
{
    private const int Bins = 32768;

    private sealed class Channel
    {
        public long Samples, Blocks;
        public float Peak, Sum;
        public readonly uint[] Peaks = new uint[Bins + 1], Rms = new uint[Bins + 1];

        public void Finish()
        {
            float rms = MathF.Sqrt(2f * Sum / Samples);
            Rms[(int)Math.Clamp(CMath.LlRint(rms * Bins), 0, Bins)]++;
            Peaks[(int)Math.Clamp(CMath.LlRint(Peak * Bins), 0, Bins)]++;
            (Peak, Sum, Samples) = (0, 0, 0);
            Blocks++;
        }

        public void Add(ReadOnlySpan<float> s, int first, int step, long limit)
        {
            float peak = Peak, sum = Sum;
            for (int i = first; i < s.Length; i += step)
            {
                peak = FMath<float>.Max(MathF.Abs(s[i]), peak);
                sum += s[i] * s[i];
                if (++Samples < limit) continue;
                (Peak, Sum) = (peak, sum);
                Finish();
                peak = sum = 0;
            }
            (Peak, Sum) = (peak, sum);
        }
    }

    private readonly Samples<float> _s = new();
    private Channel[] _ch = [];
    private long _limit;

    protected internal override bool MetadataOnly => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP, SampleFormat.Flt);

    protected internal override void ConfigureOutput(Link link)
    {
        _ch = new Channel[link.Layout.Channels];
        for (int i = 0; i < _ch.Length; i++) _ch[i] = new();
        _limit = CMath.LlRint(Options.D("length") * link.SampleRate);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _s.Load(f);
        for (int c = 0; c < _ch.Length; c++)
            if (f.SampleFormat.IsPlanar) _ch[c].Add(_s.Span(c), 0, 1, _limit);
            else _ch[c].Add(_s.Span(0), c, _ch.Length, _limit);
        Send(0, f);
    }

    private void Print()
    {
        float dr = 0;
        for (int c = 0; c < _ch.Length; c++)
        {
            var p = _ch[c];
            int last = (int)CMath.LlRint(0.2f * p.Blocks), peak = Bins;
            if (p.Samples == 0)
            {
                Info("No data, dynamic range not measurable");
                return;
            }
            p.Finish();
            bool first = false;
            for (int i = Bins; i >= 0; i--)
            {
                if (p.Peaks[i] == 0) continue;
                if (first || p.Peaks[i] > 1)
                {
                    peak = i;
                    break;
                }
                first = true;
            }
            float second = peak / (float)Bins, sum = 0;
            long j = 0;
            for (int i = Bins; i >= 0 && j < last; i--)
            {
                if (p.Rms[i] == 0) continue;
                float v = i / (float)Bins;
                sum += v * v * p.Rms[i];
                j += p.Rms[i];
            }
            float r = 20f * MathF.Log10(second / MathF.Sqrt(sum / last));
            dr += r;
            Info($"Channel {c + 1}: DR: {CFormat.G(r)}");
        }
        Info($"Overall DR: {CFormat.G(dr / _ch.Length)}");
    }

    public override void Dispose()
    {
        if (_ch.Length > 0) Print();
        _ch = [];
        base.Dispose();
    }
}
