// Port of libavfilter/af_volume.c and af_afade.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterAudioMore()
    {
        Add("volume", "volume=1.0 precision=float eval=once replaygain=drop replaygain_preamp=0 replaygain_noclip=1", static () => new VolumeFilter());
        Add("afade", "type|t=in start_sample|ss=0 nb_samples|ns=44100 start_time|st duration|d curve|c=tri silence=0 unity=1", static () => new AFadeFilter());
        Add("amix", "inputs=2 duration=longest dropout_transition=2 weights normalize=1", static () => new AMixFilter());
        Add("pan", "args", static () => new PanFilter());
    }
}

public sealed class VolumeFilter : Filter
{
    private enum Precision { Fixed, Float, Double }
    private const int VN = 0, VChannels = 1, VConsumed = 2, VPts = 4, VRate = 5, VStartPts = 6, VStartT = 7, VT = 8, VTb = 9, VVolume = 10;

    private readonly double[] _v = new double[11];
    private Expr _expr = null!;
    private Precision _precision;
    private bool _perFrame, _ignoreGain;
    private double _volume;
    private int _fixed;

    protected override bool GenericTimeline => true;
    public VolumeFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        _precision = (Precision)Options.Int("precision", 0, 2, ("fixed", 0), ("float", 1), ("double", 2));
        _perFrame = Options.Int("eval", 0, 1, ("once", 0), ("frame", 1)) == 1;
        int gain = Options.Int("replaygain", 0, 3, ("drop", 0), ("ignore", 1), ("track", 2), ("album", 3));
        if (gain > 1) throw FFmpegException.NotSupported("volume: applying replaygain is not implemented");
        _ignoreGain = gain == 1;
        _expr = Expr.Parse(Options.Str("volume"), ["n", "nb_channels", "nb_consumed_samples", "nb_samples", "pts", "sample_rate", "startpts", "startt", "t", "tb", "volume"]);
    }

    protected internal override void QueryFormats() => SetSampleFormats(_precision switch
    {
        Precision.Fixed => [SampleFormat.U8, SampleFormat.U8P, SampleFormat.S16, SampleFormat.S16P, SampleFormat.S32, SampleFormat.S32P],
        Precision.Float => [SampleFormat.Flt, SampleFormat.FltP],
        _ => [SampleFormat.Dbl, SampleFormat.DblP],
    });

    protected internal override void ConfigureOutput(Link o)
    {
        Array.Fill(_v, double.NaN);
        (_v[VChannels], _v[VTb], _v[VRate]) = (In.Layout.Channels, In.TimeBase.ToDouble(), In.SampleRate);
        SetVolume();
    }

    private void SetVolume()
    {
        _volume = _expr.Eval(_v);
        if (double.IsNaN(_volume))
        {
            if (!_perFrame) throw FFmpegException.InvalidArgument("Invalid value NaN for volume");
            _volume = 0;
        }
        _v[VVolume] = _volume;
        if (_precision != Precision.Fixed) return;
        _fixed = FilterUtil.ToInt(_volume * 256 + 0.5);
        _volume = _fixed / 256.0;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (!_ignoreGain) f.SideData?.RemoveAll(static s => s.Type == 4 /* AV_FRAME_DATA_REPLAYGAIN */);
        double pts = f.Pts == FFConst.NoPts ? double.NaN : f.Pts, t = pts * In.TimeBase.ToDouble();
        if (double.IsNaN(_v[VStartPts])) (_v[VStartPts], _v[VStartT]) = (pts, t);
        (_v[VPts], _v[VT], _v[VN]) = (pts, t, In.FrameCount);
        if (_perFrame) SetVolume();
        if (_volume != 1.0 && _fixed != 256)
        {
            var d = AudioUtil.Target(this, f, out bool same);
            for (int p = 0; p < f.PlaneCount; p++)
            {
                Span<byte> dst = d.AudioData(p), src = f.AudioData(p);
                switch (f.SampleFormat.ToPacked())
                {
                    case SampleFormat.Flt: AudioMath.MulFloat(dst, src, (float)_volume); break;
                    case SampleFormat.Dbl: AudioMath.MulDouble(dst, src, _volume); break;
                    case SampleFormat.U8 when _fixed > 0: AudioMath.ScaleU8(dst, src, _fixed); break;
                    case SampleFormat.S16 when _fixed > 0: AudioMath.ScaleS16(dst, src, _fixed); break;
                    case SampleFormat.S32 when _fixed > 0: AudioMath.ScaleS32(dst, src, _fixed); break;
                    default: AudioUtil.Silence(dst, f.SampleFormat); break;
                }
            }
            if (!same) { Graph.Recycle(f); f = d; }
        }
        _v[VConsumed] += f.SampleCount;
        Send(0, f);
    }
}

internal static class AudioUtil
{
    /// <summary>The frame itself when it may be overwritten, otherwise a new one with the same properties.</summary>
    public static Frame Target(Filter filter, Frame f, out bool same)
    {
        same = true;
        foreach (ref var p in f.Planes) same &= p.Buffer!.IsWritable;
        if (same) return f;
        var d = filter.Graph.NewFrame();
        d.AllocAudio(f.SampleFormat, f.ChannelLayout, f.SampleCount, f.SampleRate);
        d.CopyProps(f);
        return d;
    }

    public static void Silence(Span<byte> d, SampleFormat fmt) => d.Fill(fmt.ToPacked() == SampleFormat.U8 ? (byte)0x80 : (byte)0);
}

public sealed class AFadeFilter : Filter
{
    internal static readonly (string, int)[] Curves =
    [
        ("nofade", -1), ("tri", 0), ("qsin", 1), ("esin", 2), ("hsin", 3), ("log", 4), ("ipar", 5), ("qua", 6), ("cub", 7), ("squ", 8), ("cbr", 9), ("par", 10), ("exp", 11),
        ("iqsin", 12), ("ihsin", 13), ("dese", 14), ("desi", 15), ("losi", 16), ("sinc", 17), ("isinc", 18), ("quat", 19), ("quatr", 20), ("qsin2", 21), ("hsin2", 22),
    ];

    private bool _out;
    private int _curve;
    private long _start, _count;
    private double _silence, _unity;

    protected override bool GenericTimeline => true;
    public AFadeFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        _out = Options.Int("type", 0, 1, ("in", 0), ("out", 1)) == 1;
        _start = Options.Long("start_sample", 0);
        _count = Options.Long("nb_samples", 44100);
        _curve = Options.Int("curve", -1, 22, Curves);
        _silence = Options.Double("silence", 0, 1);
        _unity = Options.Double("unity", 0, 1);
        if (_start < 0 || _count < 1 || long.MaxValue - _count < _start || Options.Duration("start_time", 0) < 0 || Options.Duration("duration", 0) < 0) throw FFmpegException.InvalidArgument("afade: invalid range");
    }

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.S16, SampleFormat.S16P, SampleFormat.S32, SampleFormat.S32P, SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link o)
    {
        if (Options.Duration("duration", 0) is not 0 and var d) _count = MathUtil.Rescale(d, o.SampleRate, FFConst.TimeBase);
        if (Options.Duration("start_time", 0) is not 0 and var s) _start = MathUtil.Rescale(s, o.SampleRate, FFConst.TimeBase);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int n = f.SampleCount;
        long cur = Rescale(f.Pts, In.TimeBase, new(1, In.SampleRate));
        long end = unchecked(_start + _count);
        bool before = unchecked(cur + n) < _start, after = end < cur;
        if (_unity == 1.0 && (_out ? before : after)) { Send(0, f); return; }
        var d = AudioUtil.Target(this, f, out bool same);
        if (_out ? after : before)
        {
            if (_silence == 0) for (int p = 0; p < d.PlaneCount; p++) AudioUtil.Silence(d.AudioData(p), f.SampleFormat);
            else Apply(d, f, default, _silence);
        }
        else if (_out ? before : after) Apply(d, f, default, _unity);
        else
        {
            var gains = Graph.Scratch(n);
            long start = _out ? unchecked(end - cur) : cur - _start;
            for (int i = 0; i < n; i++) gains[i] = Gain(_curve, _out ? start - i : start + i, _count, _silence, _unity);
            Apply(d, f, gains, 0);
        }
        if (!same) { Graph.Recycle(f); f = d; }
        Send(0, f);
    }

    /// <summary>Multiplies with per-sample gains, or with <paramref name="gain"/> when there are none.</summary>
    internal static void Apply(Frame d, Frame s, ReadOnlySpan<double> gains, double gain)
    {
        int group = s.SampleFormat.IsPlanar ? 1 : s.ChannelLayout.Channels;
        for (int p = 0; p < s.PlaneCount; p++)
            switch (s.SampleFormat.ToPacked())
            {
                case SampleFormat.S16: Apply<SampleS16>(d.AudioData(p), s.AudioData(p), group, gains, gain); break;
                case SampleFormat.S32: Apply<SampleS32>(d.AudioData(p), s.AudioData(p), group, gains, gain); break;
                case SampleFormat.Flt: Apply<SampleFlt>(d.AudioData(p), s.AudioData(p), group, gains, gain); break;
                default: Apply<SampleDbl>(d.AudioData(p), s.AudioData(p), group, gains, gain); break;
            }
    }

    private static void Apply<T>(Span<byte> d, ReadOnlySpan<byte> s, int group, ReadOnlySpan<double> gains, double gain) where T : struct, ISample
    {
        d = d[..s.Length];
        if (gains.IsEmpty)
        {
            for (int i = 0; i + T.Size <= s.Length; i += T.Size) T.Store(d[i..], T.Load(s[i..]) * gain);
            return;
        }
        int k = 0;
        foreach (double g in gains)
            for (int c = 0; c < group; c++, k += T.Size) T.Store(d[k..], T.Load(s[k..]) * g);
    }

    /// <summary>fade_gain.</summary>
    internal static double Gain(int curve, long index, long range, double silence, double unity)
    {
        static double Cube(double a) => a * a * a;
        static double Clip(double a) => a > 1 ? 1 : a > 0 ? a : 0;
        double g = Clip(1.0 * index / range);
        switch (curve)
        {
            case 1: g = Math.Sin(g * Math.PI / 2.0); break;
            case 12: g = 0.6366197723675814 * Math.Asin(g); break;
            case 2: g = 1.0 - Math.Cos(Math.PI / 4.0 * (Cube(2.0 * g - 1) + 1)); break;
            case 3: g = (1.0 - Math.Cos(g * Math.PI)) / 2.0; break;
            case 13: g = 0.3183098861837907 * Math.Acos(1 - 2 * g); break;
            case 11: g = Math.Exp(-11.512925464970227 * (1 - g)); break;
            case 4: g = Clip(1 + 0.2 * Math.Log10(g)); break;
            case 10: g = 1 - Math.Sqrt(1 - g); break;
            case 5: g = 1 - (1 - g) * (1 - g); break;
            case 6: g *= g; break;
            case 7: g = Cube(g); break;
            case 8: g = Math.Sqrt(g); break;
            case 9: g = Math.Cbrt(g); break;
            case 14: g = g <= 0.5 ? Math.Cbrt(2 * g) / 2 : 1 - Math.Cbrt(2 * (1 - g)) / 2; break;
            case 15: g = g <= 0.5 ? Cube(2 * g) / 2 : 1 - Cube(2 * (1 - g)) / 2; break;
            case 16:
                const double a = 1.0 / (1.0 - 0.787) - 1;
                double A = 1.0 / (1.0 + Math.Exp(0 - (g - 0.5) * a * 2.0)), B = 1.0 / (1.0 + Math.Exp(a)), C = 1.0 / (1.0 + Math.Exp(0 - a));
                g = (A - B) / (C - B);
                break;
            case 17: g = g >= 1.0 ? 1.0 : Math.Sin(Math.PI * (1.0 - g)) / (Math.PI * (1.0 - g)); break;
            case 18: g = g <= 0.0 ? 0.0 : 1.0 - Math.Sin(Math.PI * g) / (Math.PI * g); break;
            case 19: g = g * g * g * g; break;
            case 20: g = Math.Pow(g, 0.25); break;
            case 21: g = Math.Sin(g * Math.PI / 2.0) * Math.Sin(g * Math.PI / 2.0); break;
            case 22: g = Math.Pow((1.0 - Math.Cos(g * Math.PI)) / 2.0, 2.0); break;
            case -1: g = 1.0; break;
        }
        return silence + (unity - silence) * g;
    }
}
