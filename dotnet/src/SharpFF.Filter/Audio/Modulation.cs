// Port of libavfilter/af_extrastereo.c, af_crossfeed.c, af_dcshift.c, af_tremolo.c, af_vibrato.c, af_acontrast.c, af_chorus.c,
// af_flanger.c, af_aphaser.c, af_adelay.c and generate_wave_table.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>ff_generate_wave_table; type 0 is a sine, type 1 a triangle.</summary>
internal static class WaveTable
{
    public static void Fill(int type, Span<double> table, double min, double max, double phase)
    {
        uint size = (uint)table.Length, offset = (uint)(phase / Math.PI / 2 * size + 0.5);
        for (uint i = 0; i < size; i++)
        {
            uint point = unchecked(i + offset) % size;
            double d;
            if (type == 0) d = (Math.Sin((double)point / size * 2 * Math.PI) + 1) / 2;
            else
            {
                d = (double)point * 2 / size;
                d = d < 0.5 ? d + 0.5 : d < 1.5 ? 1.5 - d : d - 1.5;
            }
            table[(int)i] = d * (max - min) + min;
        }
    }

    public static int[] Int(int type, int size, double min, double max, double phase)
    {
        var t = new double[size];
        Fill(type, t, min, max, phase);
        return Array.ConvertAll(t, static d => (int)(d + (d < 0 ? -0.5 : 0.5)));
    }
}

public sealed class ExtraStereoFilter : AudioFilter
{
    private readonly Samples<float> _s = new();
    protected override bool GenericTimeline => true;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Flt);
        SetLayouts(ChannelLayout.Stereo);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        float mult = Options.F("m");
        bool clip = Options.B("c");
        var d = _s.Load(f).Span(0);
        for (; d.Length >= 2; d = d[2..])
        {
            float avg = (float)((d[0] + d[1]) / 2.0), l = avg + mult * (d[0] - avg), r = avg + mult * (d[1] - avg);
            (d[0], d[1]) = clip ? (CMath.Clip(l, -1, 1), CMath.Clip(r, -1, 1)) : (l, r);
        }
        Send(f, _s);
    }
}

public sealed class CrossfeedFilter : ActivateAudioFilter
{
    private double _a1, _a2, _b0, _b1, _b2, _w1, _w2;
    private int _block, _held;
    private double[] _mid = [], _side = [], _pass = [], _last = [];
    private long _pts;
    private readonly Samples<double> _s = new();

    protected override bool InternalTimeline => true;

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.Dbl);
        SetLayouts(ChannelLayout.Stereo);
    }

    protected internal override void ConfigureInput(Link l)
    {
        OnOptionsChanged();
        _block = Options.I("block_size");
        (_mid, _side, _pass, _last) = (new double[2 * _block], new double[2 * _block], new double[2 * _block], new double[2 * _block]);
    }

    protected override void OnOptionsChanged()
    {
        double a = CMath.Exp10(Options.D("strength") * -30 / 40), w0 = 2 * Math.PI * (1.0 - Options.D("range")) * 2100 / In.SampleRate, cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) / 2 * Math.Sqrt((a + 1 / a) * (1 / Options.D("slope") - 1) + 2), root = 2 * Math.Sqrt(a) * alpha;
        double a0 = a + 1 + (a - 1) * cos + root;
        _a1 = -2 * (a - 1 + (a + 1) * cos) / a0;
        _a2 = (a + 1 + (a - 1) * cos - root) / a0;
        _b0 = a * (a + 1 - (a - 1) * cos + root) / a0;
        _b1 = 2 * a * (a - 1 - (a + 1) * cos) / a0;
        _b2 = a * (a + 1 - (a - 1) * cos - root) / a0;
    }

    private void Shelf(Span<double> dst, ReadOnlySpan<double> src, ref double w1, ref double w2)
    {
        var (b0, b1, b2, a1, a2, x, y) = (_b0, _b1, _b2, -_a1, -_a2, w1, w2);
        dst = dst[..src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            double s = src[i], o = s * b0 + x;
            x = b1 * s + y + a1 * o;
            y = b2 * s + a2 * o;
            dst[i] = o;
        }
        (w1, w2) = (x, y);
    }

    protected override bool Activate()
    {
        var f = _block > 0 ? TakeSamples(0, _block) : TakeFrame(0);
        if (f is not null)
        {
            if (_block > 0) Block(f, false);
            else Simple(f);
            return true;
        }
        if (!Ended(0)) return false;
        if (_block > 0)
        {
            f = NewAudio(In, _block);
            f.AudioData(0).Clear();
            Block(f, true);
        }
        return ForwardStatus();
    }

    private void Simple(Frame f)
    {
        double levelIn = Options.D("level_in"), levelOut = Options.D("level_out"), w1 = _w1, w2 = _w2;
        var (b0, b1, b2, a1, a2) = (_b0, _b1, _b2, -_a1, -_a2);
        var d = _s.Load(f).Span(0);
        for (; d.Length >= 2; d = d[2..])
        {
            double mid = (d[0] + d[1]) * levelIn * .5, side = (d[0] - d[1]) * levelIn * .5, o = side * b0 + w1;
            w1 = b1 * side + w2 + a1 * o;
            w2 = b2 * side + a2 * o;
            if (Enabled) (d[0], d[1]) = ((mid + o) * levelOut, (mid - o) * levelOut);
        }
        (_w1, _w2) = (w1, w2);
        Send(f, _s);
    }

    /// <summary>Zero phase filtering: forward over two blocks, then backward.</summary>
    private void Block(Frame f, bool eof)
    {
        int n = f.SampleCount, b = _block;
        double levelIn = Options.D("level_in"), levelOut = Options.D("level_out");
        var s = _s.Load(f).Span(0);
        ReadOnlySpan<double> mid = _mid, side = _pass;
        if (eof) side = side[b..];
        else
        {
            Span<double> m = _mid.AsSpan(b), sd = _side.AsSpan(b);
            for (int i = 0; i < n; i++)
            {
                m[i] = (s[2 * i] + s[2 * i + 1]) * levelIn * .5;
                sd[i] = (s[2 * i] - s[2 * i + 1]) * levelIn * .5;
            }
            m[n..].Clear();
            sd[n..].Clear();
            var (w1, w2) = (_w1, _w2);
            Shelf(_pass, _side.AsSpan(0, b), ref w1, ref w2);
            (_w1, _w2) = (w1, w2);
            Shelf(_pass.AsSpan(b), _side.AsSpan(b), ref w1, ref w2);
            _pass.AsSpan().Reverse();
            w1 = w2 = 0;
            Shelf(_pass, _pass, ref w1, ref w2);
            _pass.AsSpan().Reverse();
        }
        if (_pts != FFConst.NoPts)
        {
            var o = NewAudio(Out, _held);
            o.CopyProps(f);
            var d = _last.AsSpan(0, 2 * _held);
            // disabled: C passes the samples of the block that has just arrived
            for (int i = 0; i < _held; i++)
            {
                if (Enabled) (d[2 * i], d[2 * i + 1]) = ((mid[i] + side[i]) * levelOut, (mid[i] - side[i]) * levelOut);
                else if (2 * i < s.Length) (d[2 * i], d[2 * i + 1]) = (s[2 * i], s[2 * i + 1]);
            }
            Bytes.Write(d, o.AudioData(0));
            o.Pts = _pts;
            (_pts, _held) = (f.Pts, n);
            Send(0, o);
        }
        else (_pts, _held) = (f.Pts, n);
        if (!eof)
        {
            _mid.AsSpan(b).CopyTo(_mid);
            _side.AsSpan(b).CopyTo(_side);
        }
        Graph.Recycle(f);
    }
}

public sealed class DcShiftFilter : AudioFilter
{
    private readonly Samples<int> _s = new();
    private double _threshold;
    protected override bool GenericTimeline => true;
    protected internal override void Init() => _threshold = int.MaxValue * (1.0 - (Math.Abs(Options.D("shift")) - Options.D("limitergain")));
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.S32P);

    protected override void OnFrame(int pad, Frame f)
    {
        double shift = Options.D("shift"), gain = Options.D("limitergain"), t = _threshold;
        _s.Load(f);
        for (int c = 0; c < _s.Planes; c++)
            foreach (ref int v in _s.Span(c))
            {
                double d = v;
                if (!(gain > 0)) d = shift * (int.MaxValue + 1.0) + d;
                else if (d > t && shift > 0) d = (d - t) * gain / (int.MaxValue - t) + t + shift;
                else if (d < -t && shift < 0) d = (d + t) * gain / (int.MaxValue - t) - t + shift;
                else d = shift * int.MaxValue + d;
                v = MathUtil.ClipInt32((long)d);
            }
        Send(f, _s);
    }
}

public sealed class TremoloFilter : AudioFilter
{
    private readonly Samples<double> _s = new();
    private double[] _table = [];
    private int _index;
    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Dbl);

    protected internal override void ConfigureInput(Link l)
    {
        double f = Options.D("f"), offset = 1.0 - Options.D("d") / 2.0;
        _table = new double[(int)Math.Round(Math.Min(l.SampleRate / f + 0.5, int.MaxValue), MidpointRounding.ToEven)];
        for (int i = 0; i < _table.Length; i++)
        {
            double env = Math.Sin(2 * Math.PI * ((f * i / l.SampleRate + 0.25) % 1.0));
            _table[i] = env * (1 - Math.Abs(offset)) + offset;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = _s.Load(f).Span(0);
        int ch = Channels;
        for (; d.Length >= ch; d = d[ch..])
        {
            double g = _table[_index];
            foreach (ref double v in d[..ch]) v *= g;
            if (++_index >= _table.Length) _index = 0;
        }
        Send(f, _s);
    }
}

public sealed class VibratoFilter : AudioFilter
{
    private readonly Samples<double> _s = new();
    private double[] _wave = [];
    private double[][] _buf = [];
    private int _index, _pos;
    protected override bool GenericTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    protected internal override void ConfigureInput(Link l)
    {
        int size = (int)Math.Round(l.SampleRate * 0.005 + 0.5, MidpointRounding.ToEven);
        _buf = new double[l.Layout.Channels][];
        for (int c = 0; c < _buf.Length; c++) _buf[c] = new double[size];
        _wave = new double[(int)Math.Round(Math.Min(l.SampleRate / Options.D("f") + 0.5, int.MaxValue), MidpointRounding.ToEven)];
        WaveTable.Fill(0, _wave, 0.0, size - 1, 3.0 * Math.PI / 2);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        double depth = Options.D("d");
        _s.Load(f);
        int size = _buf[0].Length, pos = 0, index = 0;
        for (int c = 0; c < _s.Planes; c++)
        {
            (pos, index) = (_pos, _index);
            var buf = _buf[c];
            foreach (ref double v in _s.Span(c))
            {
                double x = depth * _wave[index], whole = Math.Truncate(x), frac = x - whole;
                if (++index >= _wave.Length) index = 0;
                int a = pos + (int)whole;
                if (a >= size) a -= size;
                int b = a + 1;
                if (b >= size) b -= size;
                double o = buf[a] + frac * (buf[b] - buf[a]);
                buf[pos] = v;
                v = o;
                if (++pos >= size) pos = 0;
            }
        }
        (_pos, _index) = (pos, index);
        Send(f, _s);
    }
}

public sealed class ContrastFilter : AudioFilter
{
    private readonly Samples<float> _f = new();
    private readonly Samples<double> _d = new();
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    protected override void OnFrame(int pad, Frame f)
    {
        float contrast = Options.F("contrast") / 750;
        if (f.SampleFormat.BytesPerSample == 4)
        {
            _f.Load(f);
            for (int c = 0; c < _f.Planes; c++) Run(_f.Span(c), contrast);
            Send(f, _f);
            return;
        }
        _d.Load(f);
        for (int c = 0; c < _d.Planes; c++)
            foreach (ref double v in _d.Span(c))
            {
                double d = v * (Math.PI / 2);
                v = Math.Sin(d + contrast * Math.Sin(d * 4));
            }
        Send(f, _d);
    }

    private static void Run(Span<float> s, float contrast)
    {
        Span<float> angles = stackalloc float[512], waves = stackalloc float[512];
        while (!s.IsEmpty)
        {
            Span<float> d = s[..Math.Min(s.Length, 512)], a = angles[..d.Length], w = waves[..d.Length];
            int i = 0;
            var scale = Vector256.Create(Math.PI / 2);
            for (; i <= d.Length - 8; i += 8)
            {
                var (l, h) = Vector256.Widen(Vector256.Create<float>(d.Slice(i, 8)));
                var v = Vector256.Narrow(l * scale, h * scale);
                v.CopyTo(a.Slice(i, 8));
                (v * 4).CopyTo(w.Slice(i, 8));
            }
            for (; i < d.Length; i++)
            {
                a[i] = (float)(d[i] * (Math.PI / 2));
                w[i] = a[i] * 4;
            }
            VectorMath.Sin(w);
            for (i = 0; i <= d.Length - 8; i += 8) (Vector256.Create<float>(a.Slice(i, 8)) + Vector256.Create(contrast) * Vector256.Create<float>(w.Slice(i, 8))).CopyTo(d.Slice(i, 8));
            for (; i < d.Length; i++) d[i] = a[i] + contrast * w[i];
            VectorMath.Sin(d);
            s = s[d.Length..];
        }
    }
}

public sealed class ChorusFilter : AudioFilter
{
    private float[][] _params = [];
    private int[][] _tables = [], _phase = [];
    private float[][] _buf = [];
    private int[] _counter = [];
    private int _max, _fade;
    private long _next = FFConst.NoPts;
    private readonly Samples<float> _s = new();

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.FltP);

    private float[] Items(string option) =>
        [.. Options.Str(option).Split('|', StringSplitOptions.RemoveEmptyEntries).Select(static s => (V: Expr.Strtod(s, out int n), N: n)).Where(static x => x.N > 0).Select(static x => (float)x.V)];

    protected internal override void Init()
    {
        foreach (string s in (string[])["delays", "decays", "speeds", "depths"]) if (Options.Str(s).Length == 0) throw SharpFFException.InvalidArgument("Both delays & decays & speeds & depths must be set.");
        _params = [Items("delays"), Items("decays"), Items("speeds"), Items("depths")];
        if (!_params.All(p => p.Length == _params[0].Length)) throw SharpFFException.InvalidArgument("Number of delays & decays & speeds & depths given must be same.");
        if (_params[0].Length < 1) throw SharpFFException.InvalidArgument("At least one delay & decay & speed & depth must be set.");
        if (!_params[2].All(static s => s > 0)) throw SharpFFException.InvalidArgument("Speeds must be positive.");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int n = _params[0].Length;
        _tables = new int[n][];
        for (int i = 0; i < n; i++)
        {
            float delay = _params[0][i], depth = _params[3][i];
            int samples = CMath.ToInt((delay + depth) * o.SampleRate / 1000.0), depthSamples = CMath.ToInt(depth * o.SampleRate / 1000.0);
            int length = (int)CMath.Clip(o.SampleRate / _params[2][i], 0, (double)int.MaxValue);
            if (length < 1) throw SharpFFException.InvalidArgument($"Speed {_params[2][i]} is above the sample rate of {o.SampleRate}.");
            if (depthSamples < 0 || delay < 0) throw SharpFFException.InvalidArgument("chorus: negative delay or depth");
            _tables[i] = WaveTable.Int(0, length, 0.0, depthSamples, 0);
            _max = Math.Max(_max, samples);
        }
        if (_max < 1) throw SharpFFException.InvalidArgument("chorus: no delay");
        float sum = 1;
        foreach (float d in _params[1]) sum += d;
        if (Options.F("in_gain") * sum > 1.0 / Options.F("out_gain")) Warn("output gain can cause saturation or clipping of output");
        int ch = o.Layout.Channels;
        (_counter, _phase, _buf) = (new int[ch], new int[ch][], new float[ch][]);
        for (int c = 0; c < ch; c++) (_phase[c], _buf[c]) = (new int[n], new float[_max]);
        _fade = _max;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        float inGain = Options.F("in_gain"), outGain = Options.F("out_gain");
        var decays = _params[1];
        _s.Load(f);
        for (int c = 0; c < _s.Planes; c++)
        {
            var (buf, phase, pos) = (_buf[c], _phase[c], _counter[c]);
            foreach (ref float v in _s.Span(c))
            {
                float o = v * inGain;
                for (int n = 0; n < phase.Length; n++)
                {
                    int p = phase[n], k = pos - _tables[n][p];
                    o += buf[k < 0 ? k + _max : k] * decays[n];
                    phase[n] = p + 1 >= _tables[n].Length ? 0 : p + 1;
                }
                buf[pos] = v;
                v = o * outGain;
                if (++pos >= _max) pos = 0;
            }
            _counter[c] = pos;
        }
        _next = unchecked(f.Pts + MathUtil.RescaleQ(f.SampleCount, new(1, In.SampleRate), In.TimeBase));
        Send(f, _s);
    }

    protected override void OnEof(int pad, long pts)
    {
        while (_fade > 0 && !Out.Closed)
        {
            int n = Math.Min(_fade, 2048);
            _fade -= n;
            var f = NewAudio(Out, n);
            for (int p = 0; p < f.PlaneCount; p++) f.AudioData(p).Clear();
            f.Pts = _next;
            OnFrame(0, f);
        }
        base.OnEof(pad, pts);
    }
}

public sealed class FlangerFilter : AudioFilter
{
    private double _min, _depth, _feedback, _delayGain, _inGain;
    private int _max, _pos, _lfoPos;
    private float[] _lfo = [];
    private int[] _offset = [];
    private double[] _last = [];
    private double[][] _buf = [];
    private readonly Samples<double> _s = new();

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.DblP);

    protected internal override void Init()
    {
        _feedback = Options.D("regen") / 100;
        _delayGain = Options.D("width") / 100;
        _min = Options.D("delay") / 1000;
        _depth = Options.D("depth") / 1000;
        _inGain = 1 / (1 + _delayGain);
        _delayGain /= 1 + _delayGain;
        _delayGain *= 1 - Math.Abs(_feedback);
    }

    protected internal override void ConfigureInput(Link l)
    {
        double speed = Options.D("speed"), phase = Options.D("phase") / 100;
        int ch = l.Layout.Channels;
        _max = (int)((_min + _depth) * l.SampleRate + 2.5);
        int length = (int)Math.Min(l.SampleRate / speed, int.MaxValue);
        if (length < 1) throw SharpFFException.InvalidArgument($"Speed {speed} is above the sample rate of {l.SampleRate}.");
        var t = new double[length];
        WaveTable.Fill(Options.I("shape"), t, Math.Round(_min * l.SampleRate, MidpointRounding.ToEven), _max - 2.0, 3 * (Math.PI / 2));
        _lfo = Array.ConvertAll(t, static d => (float)d);
        (_last, _offset, _buf) = (new double[ch], new int[ch], new double[ch][]);
        for (int c = 0; c < ch; c++) (_offset[c], _buf[c]) = ((int)((long)(c * (double)length * phase + .5) % length), new double[_max]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        bool quadratic = Options.I("interp") == 1;
        _s.Load(f);
        int max = _max, pos = 0, lfo = 0, length = _lfo.Length;
        int c = 0;
        if (!quadratic)
            for (; c + 1 < _s.Planes; c += 2) pos = RunPair(c);
        for (; c < _s.Planes; c++)
        {
            var buf = _buf[c];
            double last = _last[c];
            (pos, lfo) = (_pos, (_lfoPos + _offset[c]) % length);
            foreach (ref double v in _s.Span(c))
            {
                pos = pos == 0 ? max - 1 : pos - 1;
                double delay = _lfo[lfo];
                int d = (int)delay;
                double frac = delay - d;
                buf[pos] = v + last * _feedback;
                double d0 = At(buf, pos + d), d1 = At(buf, pos + d + 1);
                if (!quadratic) last = d0 + (d1 - d0) * frac;
                else
                {
                    double d2 = buf[(pos + d + 2) % max] - d0;
                    d1 -= d0;
                    double a = d2 * .5 - d1, b = d1 * 2 - d2 * .5;
                    last = d0 + (a * frac + b) * frac;
                }
                v = v * _inGain + last * _delayGain;
                if (++lfo >= length) lfo = 0;
            }
            _last[c] = last;
        }
        _pos = pos;
        _lfoPos = (int)((_lfoPos + (long)f.SampleCount) % length);
        Send(f, _s);
    }

    /// <summary>Two channels at a time with linear interpolation: each has a serial dependency through the delay line, which leaves room for the other.</summary>
    private int RunPair(int c)
    {
        int max = _max, pos = _pos, length = _lfo.Length, i0 = (_lfoPos + _offset[c]) % length, i1 = (_lfoPos + _offset[c + 1]) % length;
        double[] b0 = _buf[c], b1 = _buf[c + 1];
        ReadOnlySpan<float> lfo = _lfo;
        double last0 = _last[c], last1 = _last[c + 1], feedback = _feedback, inGain = _inGain, delayGain = _delayGain;
        Span<double> s0 = _s.Span(c), s1 = _s.Span(c + 1)[..s0.Length];
        for (int i = 0; i < s0.Length; i++)
        {
            pos = pos == 0 ? max - 1 : pos - 1;
            double v0 = s0[i], v1 = s1[i], f0 = lfo[i0], f1 = lfo[i1];
            int d0 = (int)f0, d1 = (int)f1;
            f0 -= d0;
            f1 -= d1;
            b0[pos] = v0 + last0 * feedback;
            b1[pos] = v1 + last1 * feedback;
            d0 += pos;
            d1 += pos;
            double x0 = At(b0, d0), x1 = At(b1, d1);
            last0 = x0 + (At(b0, d0 + 1) - x0) * f0;
            last1 = x1 + (At(b1, d1 + 1) - x1) * f1;
            s0[i] = v0 * inGain + last0 * delayGain;
            s1[i] = v1 * inGain + last1 * delayGain;
            if (++i0 >= length) i0 = 0;
            if (++i1 >= length) i1 = 0;
        }
        (_last[c], _last[c + 1]) = (last0, last1);
        return pos;
    }

    private static double At(double[] b, int i) => b[i >= b.Length ? i % b.Length : i];
}

public sealed class PhaserFilter : AudioFilter
{
    private double[] _delay = [];
    private int[] _mod = [];
    private int _length, _pos, _modPos;

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.Dbl, SampleFormat.DblP, SampleFormat.Flt, SampleFormat.FltP, SampleFormat.S32, SampleFormat.S32P, SampleFormat.S16, SampleFormat.S16P);

    protected internal override void ConfigureOutput(Link o)
    {
        double gain = Options.D("in_gain"), decay = Options.D("decay");
        if (gain > 1 - decay * decay) Warn("in_gain may cause clipping");
        if (gain / (1 - decay) > 1 / Options.D("out_gain")) Warn("out_gain may cause clipping");
        _length = (int)(Options.D("delay") * 0.001 * o.SampleRate + 0.5);
        if (_length <= 0) throw SharpFFException.InvalidArgument("delay is too small");
        _delay = new double[_length * o.Layout.Channels];
        _mod = WaveTable.Int(Options.I("type"), (int)Math.Min(o.SampleRate / Options.D("speed") + 0.5, int.MaxValue), 1.0, _length, Math.PI / 2.0);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        switch (f.SampleFormat.ToPacked())
        {
            case SampleFormat.S16: Run<SampleS16>(f, short.MinValue, short.MaxValue); break;
            case SampleFormat.S32: Run<SampleS32>(f, int.MinValue, int.MaxValue); break;
            case SampleFormat.Flt: Run<SampleFlt>(f, double.NegativeInfinity, double.PositiveInfinity); break;
            default: Run<SampleDbl>(f, double.NegativeInfinity, double.PositiveInfinity); break;
        }
        Send(0, f);
    }

    private void Run<T>(Frame f, double min, double max) where T : struct, ISample
    {
        double inGain = Options.D("in_gain"), outGain = Options.D("out_gain"), decay = Options.D("decay");
        bool integer = typeof(T) == typeof(SampleS16) || typeof(T) == typeof(SampleS32);
        int ch = Channels, step = f.SampleFormat.IsPlanar ? 1 : ch, pos = 0, mod = 0;
        for (int c = 0; c < ch; c++)
        {
            var d = f.AudioData(f.SampleFormat.IsPlanar ? c : 0);
            if (step > 1) d = d[(c * T.Size)..];
            var buf = _delay.AsSpan(c * _length, _length);
            (pos, mod) = (_pos, _modPos);
            for (int i = 0; i < f.SampleCount; i++, d = d[Math.Min(step * T.Size, d.Length)..])
            {
                int k = pos + _mod[mod];
                double v = T.Load(d) * inGain + buf[k >= _length ? k - _length : k] * decay;
                if (++mod >= _mod.Length) mod = 0;
                if (++pos >= _length) pos = 0;
                buf[pos] = v;
                v *= outGain;
                T.Store(d, integer ? CMath.Clip(v, min, max) : v);
            }
        }
        (_pos, _modPos) = (pos, mod);
    }
}

public sealed class DelayFilter : ActivateAudioFilter
{
    /// <summary>A ring of the last samples of one channel; Fill counts them until it is full.</summary>
    private sealed class Channel
    {
        public int Delay, Fill, Index;
        public byte[] Data = [];
    }

    private Channel[] _ch = [];
    private long _padding, _offset, _next = FFConst.NoPts;
    private int _max, _size;
    private Frame? _input;

    protected override bool InternalTimeline => true;
    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.U8P, SampleFormat.S16P, SampleFormat.S32P, SampleFormat.FltP, SampleFormat.DblP);

    private static long Parse(string arg, int rate)
    {
        long r;
        if (arg[^1] == 'S')
        {
            if (!long.TryParse(arg.AsSpan(0, arg.Length - 1), NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out r)) throw SharpFFException.InvalidArgument("Invalid syntax for delay.");
        }
        else
        {
            double v = Expr.Strtod(arg, out int n);
            if (n == 0) throw SharpFFException.InvalidArgument("Invalid syntax for delay.");
            double s = v * rate / (arg[^1] == 's' ? 1.0 : 1000.0);
            if (!double.IsFinite(s) || s < -9.2233720368547758e18 || s >= 9.2233720368547758e18) throw SharpFFException.InvalidArgument("Delay is out of range.");
            r = (long)s;
        }
        return r >= 0 ? r : throw SharpFFException.InvalidArgument("Delay must be non negative number.");
    }

    protected internal override void ConfigureInput(Link l)
    {
        int n = l.Layout.Channels;
        _size = l.SampleFormat.BytesPerSample;
        var delays = new long[n];
        var items = Options.Str("delays").Split('|', StringSplitOptions.RemoveEmptyEntries);
        int k = Math.Min(items.Length, n);
        for (int i = 0; i < k; i++) delays[i] = Parse(items[i], l.SampleRate);
        if (Options.B("all") && k > 0) for (int i = k; i < n; i++) delays[i] = delays[k - 1];
        _padding = delays.Min();
        if (_padding > 0) _offset = MathUtil.RescaleQ(_padding, new(1, l.SampleRate), l.TimeBase);
        _ch = new Channel[n];
        for (int i = 0; i < n; i++)
        {
            long d = delays[i] - _padding;
            if (d > int.MaxValue / 16) throw SharpFFException.InvalidArgument("Requested delay is too big.");
            _ch[i] = new() { Delay = (int)d, Data = new byte[d * _size] };
            _max = Math.Max(_max, (int)d);
        }
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd != "delays") return false;
        bool all = arg.StartsWith("all:");
        var items = (all ? arg[4..] : arg).Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (all && items.Length == 0) return false;
        int max = 0;
        for (int i = 0; i < _ch.Length && (all || i < items.Length); i++)
        {
            long d = Parse(items[all ? 0 : i], In.SampleRate);
            if (d > int.MaxValue / 16) throw SharpFFException.InvalidArgument("Requested delay is too big.");
            Resize(_ch[i], (int)d);
            max = Math.Max(max, _ch[i].Delay);
        }
        _max = Math.Max(_max, max);
        return true;
    }

    private void Resize(Channel d, int delay)
    {
        if (delay == d.Delay) return;
        if (delay == 0)
        {
            (d.Data, d.Delay, d.Index, d.Fill) = ([], 0, 0, 0);
            return;
        }
        int s = _size;
        if (d.Data.Length < delay * s) Array.Resize(ref d.Data, delay * s);
        var b = d.Data.AsSpan();
        if (delay < d.Delay)
        {
            int newest = d.Fill < d.Delay ? d.Fill : d.Index;
            if (newest >= delay)
            {
                b.Slice((newest - delay) * s, delay * s).CopyTo(b);
                (d.Index, d.Fill) = (0, delay);
            }
            else if (d.Fill >= d.Delay)
            {
                b.Slice((d.Index + d.Delay - delay) * s, (delay - d.Index) * s).CopyTo(b[(d.Index * s)..]);
                d.Fill -= d.Delay - delay;
            }
        }
        else if (d.Fill >= d.Delay)
        {
            b.Slice(d.Index * s, (d.Delay - d.Index) * s).CopyTo(b[((d.Index + delay - d.Delay) * s)..]);
            d.Fill = delay;
            AudioUtil.Silence(b.Slice(d.Index * s, (delay - d.Delay) * s), In.SampleFormat);
        }
        d.Delay = delay;
    }

    private void Run(Channel d, ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (d.Fill < d.Delay)
        {
            int n = Math.Min(src.Length, (d.Delay - d.Fill) * _size);
            src[..n].CopyTo(d.Data.AsSpan(d.Fill * _size));
            AudioUtil.Silence(dst[..n], In.SampleFormat);
            d.Fill += n / _size;
            src = src[n..];
            dst = dst[n..];
        }
        while (src.Length > 0)
        {
            int n = Math.Min(src.Length, (d.Delay - d.Index) * _size);
            var b = d.Data.AsSpan(d.Index * _size, n);
            b.CopyTo(dst);
            src[..n].CopyTo(b);
            d.Index += n / _size;
            if (d.Index >= d.Delay) d.Index = 0;
            src = src[n..];
            dst = dst[n..];
        }
    }

    private Frame Silent(int n)
    {
        var f = NewAudio(Out, n);
        for (int p = 0; p < f.PlaneCount; p++) AudioUtil.Silence(f.AudioData(p), f.SampleFormat);
        f.Duration = MathUtil.RescaleQ(n, new(1, Out.SampleRate), Out.TimeBase);
        f.Pts = _next;
        _next = unchecked(_next + f.Duration);
        return f;
    }

    protected override bool Activate()
    {
        _input ??= TakeFrame(0);
        bool eof = Ended(0, out long pts);
        if (_next == FFConst.NoPts) _next = _input?.Pts ?? pts;
        if (_padding > 0)
        {
            if (_input is null && !eof) return false;
            int n = (int)Math.Min(_padding, 2048);
            _padding -= n;
            Send(0, Silent(n));
            return true;
        }
        if (_input is { } f)
        {
            _input = null;
            Process(f);
            return true;
        }
        if (!eof) return false;
        if (_max > 0)
        {
            int n = Math.Min(_max, 2048);
            _max -= n;
            Process(Silent(n));
            return true;
        }
        SendEof(0, _next);
        return false;
    }

    private void Process(Frame f)
    {
        if (!Enabled || Options.Str("delays").Length == 0)
        {
            Send(0, f);
            return;
        }
        _next = f.Pts;
        var o = NewAudio(Out, f.SampleCount);
        o.CopyProps(f);
        for (int c = 0; c < _ch.Length; c++)
            if (_ch[c].Delay == 0) f.AudioData(c).CopyTo(o.AudioData(c));
            else Run(_ch[c], f.AudioData(c), o.AudioData(c));
        o.Pts = unchecked(_next + _offset);
        o.Duration = MathUtil.RescaleQ(o.SampleCount, new(1, Out.SampleRate), Out.TimeBase);
        _next = unchecked(_next + o.Duration);
        Graph.Recycle(f);
        Send(0, o);
    }
}
