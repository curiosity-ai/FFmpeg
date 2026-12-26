// Port of libavfilter/aeval.c and the crossfade part of af_afade.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

internal static class ChannelExpressions
{
    private static readonly string[] s_names = ["ch", "n", "nb_in_channels", "nb_out_channels", "t", "s"];

    /// <summary>parse_channel_expressions: the last one is repeated when there are fewer than <paramref name="channels"/> (-1: any number).</summary>
    public static Expr[] Parse(string exprs, int channels, Func<double, double>? val)
    {
        if (exprs.Length == 0) throw SharpFFException.InvalidArgument("Channels expressions list is empty");
        var items = exprs.Split('|', StringSplitOptions.RemoveEmptyEntries);
        int n = Math.Max(channels, items.Length);
        if (items.Length == 0 || channels > 0 && n != channels) throw SharpFFException.InvalidArgument($"Mismatch between the specified number of channel expressions '{n}' and the number of expected output channels '{channels}'");
        var r = new Expr[n];
        for (int i = 0; i < n; i++) r[i] = Expr.Parse(items[Math.Min(i, items.Length - 1)], s_names, val is null ? null : [("val", val)]);
        return r;
    }

    public static ChannelLayout Layout(string s) => ChannelLayout.TryParse(s, out var l) ? l : throw SharpFFException.InvalidArgument($"Invalid channel layout '{s}'");
}

public sealed class EvalFilter : AudioFilter
{
    private readonly Samples<double> _in = new(), _out = new();
    private readonly double[] _v = new double[6];
    private double[] _values = [];
    private Expr[]? _exprs;
    private bool _same;
    private ulong _n;

    protected override bool GenericTimeline => true;

    private double Val(double ch) => _values[Math.Min(unchecked((uint)CMath.ToInt(ch)), (uint)_values.Length - 1)];

    protected internal override void Init()
    {
        string layout = Options.Str("channel_layout");
        _same = layout == "same";
        if (!_same) _exprs = ChannelExpressions.Parse(Options.Str("exprs"), layout.Length == 0 ? -1 : ChannelExpressions.Layout(layout).Channels, Val);
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.DblP);
        In.In.Layouts = ValueSet<ChannelLayout>.All;
        if (!_same) Out.Out.Layouts = ValueSet<ChannelLayout>.Of(ChannelLayout.Unspecified(_exprs!.Length));
    }

    protected internal override void ConfigureOutput(Link link)
    {
        if (_same) _exprs = ChannelExpressions.Parse(Options.Str("exprs"), In.Layout.Channels, Val);
        _values = new double[In.Layout.Channels];
        (_v[2], _v[3], _v[4], _v[5]) = (In.Layout.Channels, link.Layout.Channels, double.NaN, In.SampleRate);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _in.Load(f);
        var o = NewAudio(Out, f.SampleCount);
        o.CopyProps(f);
        _out.Alloc(Out.Layout.Channels, f.SampleCount);
        double t0 = f.Pts == FFConst.NoPts ? double.NaN : f.Pts * In.TimeBase.ToDouble();
        int outs = Math.Min(_out.Planes, _exprs!.Length);
        _out.Clear();
        for (int i = 0; i < f.SampleCount; i++, _n++)
        {
            _v[1] = _n;
            _v[4] = t0 + i * 1.0 / In.SampleRate;
            for (int c = 0; c < _values.Length; c++) _values[c] = _in[c][i];
            for (int c = 0; c < outs; c++)
            {
                _v[0] = c;
                _out[c][i] = _exprs[c].Eval(_v);
            }
        }
        _out.Save(o);
        Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class EvalSource : SourceFilter
{
    private readonly Samples<double> _s = new();
    private readonly double[] _v = new double[6];
    private Expr[] _exprs = [];
    private ChannelLayout _layout;
    private int _rate, _block;
    private long _duration, _pts;
    private ulong _n;

    public EvalSource() => (InputTypes, OutputTypes) = ([], [MediaType.Audio]);

    protected internal override void Init()
    {
        string layout = Options.Str("channel_layout");
        if (layout.Length > 0)
        {
            _layout = ChannelExpressions.Layout(layout);
            _exprs = ChannelExpressions.Parse(Options.Str("exprs"), _layout.Channels, null);
        }
        else
        {
            _exprs = ChannelExpressions.Parse(Options.Str("exprs"), -1, null);
            _layout = ChannelLayout.Default(_exprs.Length);
        }
        string rate = Options.Str("sample_rate");
        double r = Expr.ParseNumber(rate, out int n);
        if (n != rate.Length || !(r >= 1) || r > int.MaxValue || r != (int)r) throw SharpFFException.InvalidArgument($"Invalid sample rate '{rate}'");
        (_rate, _block, _duration) = ((int)r, Options.I("nb_samples"), Options.L("duration"));
        if (_block == 0) throw SharpFFException.InvalidArgument("aevalsrc: nb_samples is 0");
    }

    protected internal override void QueryFormats()
    {
        SetSampleFormats(SampleFormat.DblP);
        SetLayouts(_layout);
        SetSampleRates(_rate);
    }

    protected internal override void ConfigureOutput(Link link)
    {
        (link.TimeBase, link.SampleRate) = (new(1, _rate), _rate);
        (_v[2], _v[3], _v[5]) = (double.NaN, link.Layout.Channels, _rate);
    }

    protected override void Produce()
    {
        long count = _block;
        if (_duration >= 0) count = MathUtil.Rescale((long)_n, FFConst.TimeBase, _rate) >= _duration ? 0 : Math.Min(count, MathUtil.Rescale(_duration, _rate, FFConst.TimeBase) - _pts);
        if (count <= 0)
        {
            SendEof(0, _pts);
            return;
        }
        var f = NewAudio(Out, (int)count);
        _s.Alloc(_exprs.Length, (int)count);
        for (int i = 0; i < count; i++, _n++)
        {
            _v[1] = _n;
            _v[4] = _v[1] * 1.0 / _rate;
            for (int c = 0; c < _exprs.Length; c++) _s[c][i] = _exprs[c].Eval(_v);
        }
        _s.Save(f);
        f.Pts = _pts;
        _pts += count;
        Send(0, f);
    }
}

public sealed class CrossFadeFilter : ActivateAudioFilter
{
    private int _index, _count, _curve0, _curve1, _inputs;
    private bool _overlap;
    private long _pts;
    private double[] _g0 = [], _g1 = [];

    protected internal override void Init()
    {
        _inputs = Options.I("inputs");
        if (_inputs > 4096) throw SharpFFException.InvalidArgument("acrossfade: too many inputs");
        (_overlap, _curve0, _curve1) = (Options.B("overlap"), Options.I("curve1"), Options.I("curve2"));
        InputTypes = new MediaType[_inputs];
        Array.Fill(InputTypes, MediaType.Audio);
    }

    protected internal override void QueryFormats() =>
        SetSampleFormats(SampleFormat.S16, SampleFormat.S16P, SampleFormat.S32, SampleFormat.S32P, SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link link)
    {
        link.TimeBase = In.TimeBase;
        _count = (int)Options.L("nb_samples");
        if (Options.L("duration") is not 0 and var d) _count = (int)MathUtil.Rescale(d, link.SampleRate, FFConst.TimeBase);
    }

    private void Pass(Frame f)
    {
        f.Pts = _pts;
        _pts += MathUtil.RescaleQ(f.SampleCount, new(1, Out.SampleRate), Out.TimeBase);
        Send(0, f);
    }

    private static void Gains(ref double[] g, int n, int curve, bool fadeOut)
    {
        if (g.Length < n) g = new double[n];
        for (int i = 0; i < n; i++) g[i] = AFadeFilter.Gain(curve, fadeOut ? n - 1 - i : i, n, 0, 1);
    }

    /// <summary>Fades one input, or mixes two when <paramref name="b"/> is given; the frames are consumed.</summary>
    private void Fade(Frame a, Frame? b, bool fadeOut)
    {
        int n = a.SampleCount;
        Gains(ref _g0, n, fadeOut ? _curve0 : _curve1, fadeOut);
        if (b is not null) Gains(ref _g1, n, _curve1, false);
        var o = NewAudio(Out, n);
        if (b is null) AFadeFilter.Apply(o, a, _g0.AsSpan(0, n), 0);
        else
            for (int p = 0; p < a.PlaneCount; p++)
                switch (a.SampleFormat.ToPacked())
                {
                    case SampleFormat.S16: Mix<SampleS16>(o, a, b, p); break;
                    case SampleFormat.S32: Mix<SampleS32>(o, a, b, p); break;
                    case SampleFormat.Flt: Mix<SampleFlt>(o, a, b, p); break;
                    default: Mix<SampleDbl>(o, a, b, p); break;
                }
        Graph.Recycle(a);
        if (b is not null) Graph.Recycle(b);
        Pass(o);
    }

    private void Mix<T>(Frame o, Frame a, Frame b, int plane) where T : struct, ISample
    {
        int group = a.SampleFormat.IsPlanar ? 1 : Channels, k = 0;
        ReadOnlySpan<byte> s0 = a.AudioData(plane), s1 = b.AudioData(plane);
        var d = o.AudioData(plane);
        for (int i = 0; i < a.SampleCount; i++)
        {
            double g0 = _g0[i], g1 = _g1[i];
            for (int c = 0; c < group; c++, k += T.Size) T.Store(d[k..], T.Load(s0[k..]) * g0 + T.Load(s1[k..]) * g1);
        }
    }

    private void Warn(int input, int n, string what)
    {
        if (Log.IsEnabled(LogLevel.Warning)) Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] Input {input} duration ({n} samples) is shorter than crossfade duration ({_count} samples), {what} will be shorter by {_count - n} samples.");
    }

    private void CrossFade(int i0, int i1)
    {
        int q0 = QueuedSamples(i0), q1 = QueuedSamples(i1);
        if (Inputs[i1]!.Eof && i1 < _inputs - 1) q1 /= 2; // the second half is for the next fade
        q1 = Math.Min(q1, _count);
        if (_overlap)
        {
            int n = Math.Min(q0, q1);
            if (n < _count)
            {
                Warn(q0 <= q1 ? i0 : i1, n, "crossfade");
                if (q0 > n) Pass(TakeSamples(i0, q0 - n)!);
                if (n == 0) return;
            }
            Fade(TakeSamples(i0, n)!, TakeSamples(i1, n), true);
            return;
        }
        if (q0 < _count) Warn(i0, q0, "fade-out");
        if (q0 > 0) Fade(TakeSamples(i0, q0)!, null, true);
        if (q1 < _count) Warn(i1, q1, "fade-in");
        if (q1 > 0) Fade(TakeSamples(i1, q1)!, null, false);
    }

    protected override bool Activate()
    {
        int i0 = _index, i1 = i0 + 1;
        if (i0 == _inputs - 1)
        {
            if (TakeFrame(i0) is { } f) Pass(f);
            else if (Ended(i0, out long pts)) SendEof(0, pts);
            else Want(i0);
            return false;
        }
        int q = QueuedSamples(i0);
        if (q > _count && q - _count >= Peek(i0).SampleCount)
        {
            Pass(TakeFrame(i0)!);
            return true;
        }
        if (!Inputs[i0]!.Eof)
        {
            Want(i0);
            return false;
        }
        if (q > _count)
        {
            Pass(TakeSamples(i0, q - _count)!);
            return true;
        }
        if (QueuedSamples(i1) < _count * (i1 < _inputs - 1 ? 2L : 1) && !Inputs[i1]!.Eof)
        {
            Want(i1);
            return false;
        }
        _index++;
        CrossFade(i0, i1);
        return true;
    }
}
