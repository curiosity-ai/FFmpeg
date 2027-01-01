// Port of libavfilter/af_volume.c and af_afade.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterAudioMore()
    {
        Add("volume", static () => new VolumeFilter());
        Add("afade", static () => new AFadeFilter());
        Add("amix", static () => new AMixFilter());
        Add("pan", static () => new PanFilter());
    }
}

public sealed class VolumeFilter : Filter
{
    private enum Precision { Fixed, Float, Double }
    private const int VN = 0, VChannels = 1, VConsumed = 2, VPts = 4, VRate = 5, VStartPts = 6, VStartT = 7, VT = 8, VTb = 9, VVolume = 10;

    private const int ReplayGain = 5; // AV_FRAME_DATA_REPLAYGAIN
    private readonly double[] _v = new double[11];
    private Expr _expr = null!;
    private Precision _precision;
    private bool _perFrame, _ignoreGain, _track, _apply, _noClip;
    private double _volume, _preamp;
    private int _fixed;

    protected override bool GenericTimeline => true;
    public VolumeFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        _precision = (Precision)Options.I("precision");
        _perFrame = Options.I("eval") == 1;
        int gain = Options.I("replaygain");
        (_ignoreGain, _track, _apply) = (gain == 1, gain == 2, gain > 1);
        (_preamp, _noClip) = (Options.D("replaygain_preamp"), Options.B("replaygain_noclip"));
        SetExpression(Options.Str("volume"));
    }

    private void SetExpression(string s) => _expr = Expr.Parse(s, ["n", "nb_channels", "nb_consumed_samples", "nb_samples", "pts", "sample_rate", "startpts", "startt", "t", "tb", "volume"]);

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd != "volume") return false;
        SetExpression(arg);
        // as in C the error for NaN is ignored here, and the volume is NaN
        if (!_perFrame) SetVolume(false);
        return true;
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

    private void SetVolume(bool rejectNaN = true)
    {
        _volume = _expr.Eval(_v);
        if (double.IsNaN(_volume))
        {
            if (!_perFrame)
            {
                if (rejectNaN) throw SharpFFException.InvalidArgument("Invalid value NaN for volume");
                return;
            }
            _volume = 0;
        }
        _v[VVolume] = _volume;
        if (_precision != Precision.Fixed) return;
        _fixed = CMath.ToInt(_volume * 256 + 0.5);
        _volume = _fixed / 256.0;
    }

    /// <summary>The volume from the AVReplayGain in side data: track gain, track peak, album gain, album peak.</summary>
    private void ApplyGain(ReadOnlySpan<byte> d)
    {
        int at = _track && BinaryPrimitives.ReadInt32LittleEndian(d) != int.MinValue ? 0 : 8, gain = BinaryPrimitives.ReadInt32LittleEndian(d[at..]);
        uint peak = BinaryPrimitives.ReadUInt32LittleEndian(d[(at + 4)..]);
        if (gain == int.MinValue)
        {
            Log.Warn("Both ReplayGain gain values are unknown.");
            (gain, peak) = (100000, 100000);
        }
        else if (peak == 0) peak = 100000;
        float g = gain / 100000f, p = peak / 100000f;
        _volume = Math.Pow(2, 3.32192809488736234787 * ((g + _preamp) / 20));
        if (_noClip) _volume = Math.Min(_volume, 1.0 / p);
        _fixed = CMath.ToInt(_volume * 256 + 0.5);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (!_ignoreGain && f.SideData?.Find(static s => s.Type == ReplayGain) is { } sd)
        {
            if (_apply) ApplyGain(sd.Data);
            f.SideData.RemoveAll(static s => s.Type == ReplayGain);
        }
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
    private long _start, _count, _startTime, _duration;
    private double _silence, _unity;

    protected override bool GenericTimeline => true;
    public AFadeFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        (_start, _count, _startTime, _duration) = (Options.L("start_sample"), Options.L("nb_samples"), Options.L("start_time"), Options.L("duration"));
        if (long.MaxValue - _count < _start) throw SharpFFException.InvalidArgument("afade: invalid range");
        OnOptionsChanged();
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (!base.OnCommand(cmd, arg)) return false;
        switch (cmd)
        {
            case "start_sample" or "ss": _start = Options.L("start_sample"); break;
            case "nb_samples" or "ns": _count = Options.L("nb_samples"); break;
            case "start_time" or "st": _startTime = Options.L("start_time"); break;
            case "duration" or "d": _duration = Options.L("duration"); break;
        }
        ConfigureOutput(Out);
        return true;
    }

    protected override void OnOptionsChanged() => (_out, _curve, _silence, _unity) = (Options.I("type") == 1, Options.I("curve"), Options.D("silence"), Options.D("unity"));

    protected internal override void QueryFormats() => SetSampleFormats(SampleFormat.S16, SampleFormat.S16P, SampleFormat.S32, SampleFormat.S32P, SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP);

    protected internal override void ConfigureOutput(Link o)
    {
        // the times are used once: a later command may give samples
        if (_duration != 0) _count = MathUtil.Rescale(_duration, o.SampleRate, FFConst.TimeBase);
        if (_startTime != 0) _start = MathUtil.Rescale(_startTime, o.SampleRate, FFConst.TimeBase);
        (_duration, _startTime) = (0, 0);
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
            int i = _curve == 0 ? LinearGains(gains, start, _out ? -1 : 1) : 0;
            for (; i < n; i++) gains[i] = Gain(_curve, _out ? start - i : start + i, _count, _silence, _unity);
            Apply(d, f, gains, 0);
        }
        if (!same) { Graph.Recycle(f); f = d; }
        Send(0, f);
    }

    /// <summary>Gain() of the default curve, four at a time; returns the number done.</summary>
    private int LinearGains(Span<double> gains, long start, int dir)
    {
        if (Math.Abs((double)start) > 1L << 50) return 0;
        var (step, range, silence, span) = (Vector256.Create(0.0, dir, 2 * dir, 3 * dir), Vector256.Create((double)_count), Vector256.Create(_silence), Vector256.Create(_unity - _silence));
        int i = 0;
        for (; i <= gains.Length - 4; i += 4)
        {
            var g = Vector256.Clamp((Vector256.Create((double)(start + (long)dir * i)) + step) / range, Vector256<double>.Zero, Vector256<double>.One);
            (silence + span * g).CopyTo(gains.Slice(i));
        }
        return i;
    }

    /// <summary>Gains for mono or stereo float and 16-bit samples, eight samples at a time; returns the number of gains used.</summary>
    private static int ApplyVector<T>(Span<byte> d, ReadOnlySpan<byte> s, int group, ReadOnlySpan<double> gains) where T : struct, ISample
    {
        if (!Avx2.IsSupported || group > 2 || typeof(T) != typeof(SampleFlt) && typeof(T) != typeof(SampleS16)) return 0;
        int step = 8 / group, i = 0;
        for (; i <= gains.Length - step; i += step)
        {
            Vector256<double> a = Vector256.Create(gains.Slice(i, 4)), b;
            if (group == 1) b = Vector256.Create(gains.Slice(i + 4, 4));
            else (a, b) = (Avx2.Permute4x64(a, 0x50), Avx2.Permute4x64(a, 0xFA));
            if (typeof(T) == typeof(SampleFlt))
            {
                var v = Vector256.Create(s.Slice(0, 32)).AsSingle();
                Vector256.Narrow(Vector256.WidenLower(v) * a, Vector256.WidenUpper(v) * b).AsByte().CopyTo(d);
                s = s.Slice(32);
                d = d.Slice(32);
            }
            else
            {
                // gains are at most 1: the products stay in range and are truncated like in C
                var v = Avx2.ConvertToVector256Int32(Vector128.Create(s.Slice(0, 16)).AsInt16());
                var lo = Avx.ConvertToVector128Int32WithTruncation(Avx.ConvertToVector256Double(v.GetLower()) * a);
                var hi = Avx.ConvertToVector128Int32WithTruncation(Avx.ConvertToVector256Double(v.GetUpper()) * b);
                Sse2.PackSignedSaturate(lo, hi).AsByte().CopyTo(d);
                s = s.Slice(16);
                d = d.Slice(16);
            }
        }
        return i;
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
        int done = ApplyVector<T>(d, s, group, gains), k = done * group * T.Size;
        foreach (double g in gains[done..])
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
            case 22: // compiled C squares here
                g = (1.0 - Math.Cos(g * Math.PI)) / 2.0;
                g *= g;
                break;
            case -1: g = 1.0; break;
        }
        return silence + (unity - silence) * g;
    }
}
