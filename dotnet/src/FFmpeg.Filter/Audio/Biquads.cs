// Port of libavfilter/af_biquads.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    private static void RegisterBiquads()
    {
        const string mix = " mix|m=1 channels|c=all normalize|n=0", tail = " transform|a=di precision|r=auto", block = " blocksize|b=0";
        void Biquad(string name, BiquadType type, string spec) => Add(name, spec, () => new BiquadFilter(type));
        string Spec(string f, string w, string extra = "") => $"frequency|f={f} width_type|t=q width|w={w}{extra}{mix}{tail}";
        Biquad("equalizer", BiquadType.Equalizer, Spec("0", "1", " gain|g=0") + block);
        Biquad("bass", BiquadType.Bass, Spec("100", "0.5", " gain|g=0 poles|p=2") + block);
        Biquad("lowshelf", BiquadType.LowShelf, Spec("100", "0.5", " gain|g=0 poles|p=2") + block);
        Biquad("treble", BiquadType.Treble, Spec("3000", "0.5", " gain|g=0 poles|p=2") + block);
        Biquad("highshelf", BiquadType.HighShelf, Spec("3000", "0.5", " gain|g=0 poles|p=2") + block);
        Biquad("tiltshelf", BiquadType.TiltShelf, Spec("3000", "0.5", " gain|g=0 poles|p=2") + block);
        Biquad("bandpass", BiquadType.BandPass, Spec("3000", "0.5", " csg=0") + block);
        Biquad("bandreject", BiquadType.BandReject, Spec("3000", "0.5") + block);
        Biquad("lowpass", BiquadType.LowPass, Spec("500", "0.707", " poles|p=2") + block);
        Biquad("highpass", BiquadType.HighPass, Spec("3000", "0.707", " poles|p=2") + block);
        Biquad("allpass", BiquadType.AllPass, $"frequency|f=3000 width_type|t=q width|w=0.707{mix} order|o=2{tail}");
        Biquad("biquad", BiquadType.Biquad, $"a0=1 a1=0 a2=0 b0=0 b1=0 b2=0{mix}{tail}{block}");
    }
}

internal enum BiquadType { Biquad, Equalizer, Bass, Treble, BandPass, BandReject, AllPass, HighPass, LowPass, LowShelf, HighShelf, TiltShelf }

public sealed class BiquadFilter : Filter
{
    private enum Width { None, Hertz, Octave, QFactor, Slope, KHertz }
    private enum Transform { DI, DII, TDI, TDII, Latt, Svf, Zdf }

    private readonly BiquadType _type;
    private Width _widthType;
    private Transform _transform;
    private int _poles = 2, _order = 2, _precision, _block;
    private bool _csg, _normalize, _bypass;
    private double _gain, _frequency, _width, _mix;
    private string _channels = "all";
    private readonly double[] _a = new double[3], _b = new double[3];
    private BiquadSection _section = null!;
    private bool[] _filtered = [];

    // block (zero-phase) mode
    private SampleQueue? _queue;
    private byte[][][] _blocks = [];
    private long _pts = FFConst.NoPts, _taken;
    private int _count;

    internal BiquadFilter(BiquadType type) => (_type, InputTypes, OutputTypes) = (type, [MediaType.Audio], [MediaType.Audio]);

    protected override bool InternalTimeline => true;
    protected override bool UsesFrameSync => _block > 0;

    protected internal override void Init()
    {
        if (_type == BiquadType.Biquad)
        {
            for (int i = 0; i < 3; i++) (_a[i], _b[i]) = (Options.Double("a" + i, int.MinValue, int.MaxValue), Options.Double("b" + i, int.MinValue, int.MaxValue));
        }
        else
        {
            _frequency = Options.Double("frequency", 0, 999999);
            _widthType = (Width)Options.Int("width_type", 1, 5, ("h", 1), ("q", 3), ("o", 2), ("s", 4), ("k", 5));
            _width = Options.Double("width", 0, 99999);
        }
        if (Options.Has("gain")) _gain = Options.Double("gain", -900, 900);
        if (Options.Has("poles")) _poles = Options.Int("poles", 1, 2);
        if (Options.Has("order")) _order = Options.Int("order", 1, 2);
        if (Options.Has("csg")) _csg = Options.Bool("csg");
        if (Options.Has("blocksize")) _block = Options.Int("blocksize", 0, 32768);
        _mix = Options.Double("mix", 0, 1);
        _channels = Options.Str("channels");
        _normalize = Options.Bool("normalize");
        _transform = (Transform)Options.Int("transform", 0, 6, ("di", 0), ("dii", 1), ("tdi", 2), ("tdii", 3), ("latt", 4), ("svf", 5), ("zdf", 6));
        _precision = Options.Int("precision", -1, 3, ("auto", -1), ("s16", 0), ("s32", 1), ("f32", 2), ("f64", 3));
    }

    protected internal override void QueryFormats()
    {
        switch (_precision)
        {
            case 0: SetSampleFormats(SampleFormat.S16P); break;
            case 1: SetSampleFormats(SampleFormat.S32P); break;
            case 2: SetSampleFormats(SampleFormat.FltP); break;
            case 3: SetSampleFormats(SampleFormat.DblP); break;
            default: SetSampleFormats(SampleFormat.S16P, SampleFormat.S32P, SampleFormat.FltP, SampleFormat.DblP); break;
        }
    }

    private static double Exp10(double x) => Math.Pow(2, 3.32192809488736234787 * x);
    private static int Sign(double x) => x > 0 ? 1 : -1;

    protected internal override void ConfigureOutput(Link o)
    {
        double gain = _gain * (_type == BiquadType.TiltShelf ? 2.0 : 1.0), A = Exp10(gain / 40), w0 = 2 * Math.PI * _frequency / In.SampleRate, k = Math.Tan(w0 / 2.0);
        _bypass = (w0 > Math.PI || w0 <= 0 || _width <= 0) && _type != BiquadType.Biquad;
        if (_bypass) return;
        double alpha = _widthType switch
        {
            Width.None => 0,
            Width.Hertz => Math.Sin(w0) / (2 * _frequency / _width),
            Width.KHertz => Math.Sin(w0) / (2 * _frequency / (_width * 1000)),
            Width.Octave => Math.Sin(w0) * Math.Sinh(Math.Log(2.0) / 2 * _width * w0 / Math.Sin(w0)),
            Width.QFactor => Math.Sin(w0) / (2 * _width),
            _ => Math.Sin(w0) / 2 * Math.Sqrt((A + 1 / A) * (1 / _width - 1) + 2),
        };
        double[] a = [_a[0], _a[1], _a[2]], b = [_b[0], _b[1], _b[2]];
        Design(a, b, gain, A, w0, k, alpha);

        a[1] /= a[0];
        a[2] /= a[0];
        b[0] /= a[0];
        b[1] /= a[0];
        b[2] /= a[0];
        a[0] /= a[0];
        if (_normalize && Math.Abs(b[0] + b[1] + b[2]) > 1e-6)
        {
            double factor = (a[0] + a[1] + a[2]) / (b[0] + b[1] + b[2]);
            for (int i = 0; i < 3; i++) b[i] *= factor;
        }
        if (_type == BiquadType.TiltShelf) for (int i = 0; i < 3; i++) b[i] /= A;

        if (_transform == Transform.Latt)
        {
            double k1 = a[2], k0 = a[1] / (1.0 + k1), v2 = b[2], v1 = b[1] - v2 * a[1], v0 = b[0] - v1 * k0 - v2 * k1;
            (a[1], a[2], b[0], b[1], b[2]) = (k0, k1, v0, v1, v2);
        }
        else if (_transform == Transform.Svf)
        {
            (double a0, double a1, double b0, double b1, double b2) = (-a[1], -a[2], b[1] - a[1] * b[0], b[2] - a[2] * b[0], b[0]);
            (a[1], a[2], b[0], b[1], b[2]) = (a0, a1, b0, b1, b2);
        }
        else if (_transform == Transform.Zdf) DesignZdf(a, b);

        int channels = o.Layout.Channels;
        _section = o.SampleFormat switch
        {
            SampleFormat.S16P => Create<float, BiquadS16>(a, b, channels),
            SampleFormat.S32P => Create<double, BiquadS32>(a, b, channels),
            SampleFormat.FltP => Create<float, BiquadFlt>(a, b, channels),
            _ => Create<double, BiquadDbl>(a, b, channels),
        };
        _filtered = new bool[channels];
        var sel = _channels != "all" && ChannelLayout.TryParse(_channels, out var l) ? l : In.Layout;
        for (int i = 0; i < channels; i++) _filtered[i] = sel.IndexOf(In.Layout.ChannelAt(i)) >= 0;
        if (_block > 0)
        {
            _queue = new(Graph, In);
            _blocks = new byte[channels][][];
            for (int i = 0; i < channels; i++)
            {
                _blocks[i] = new byte[3][];
                for (int j = 0; j < 3; j++) _blocks[i][j] = new byte[_block * 2 * o.SampleFormat.BytesPerSample];
            }
        }
    }

    private BiquadSection Create<F, S>(double[] a, double[] b, int channels) where F : struct, IBinaryFloatingPointIeee754<F> where S : struct, IBiquadSample<F> => _transform switch
    {
        Transform.DI => new BiquadSection<F, S, DirectForm1<F>>(a, b, _mix, channels),
        Transform.DII => new BiquadSection<F, S, DirectForm2<F>>(a, b, _mix, channels),
        Transform.TDI => new BiquadSection<F, S, TransposedForm1<F>>(a, b, _mix, channels),
        Transform.TDII => new BiquadSection<F, S, TransposedForm2<F>>(a, b, _mix, channels),
        Transform.Latt => new BiquadSection<F, S, Lattice<F>>(a, b, _mix, channels),
        Transform.Svf => new BiquadSection<F, S, StateVariable<F>>(a, b, _mix, channels),
        _ => new BiquadSection<F, S, ZeroDelay<F>>(a, b, _mix, channels),
    };

    private void Design(double[] a, double[] b, double gain, double A, double w0, double K, double alpha)
    {
        double beta = 2 * Math.Sqrt(A), cos = Math.Cos(w0), sin = Math.Sin(w0);
        void Set(double a0, double a1, double a2, double b0, double b1, double b2) => (a[0], a[1], a[2], b[0], b[1], b[2]) = (a0, a1, a2, b0, b1, b2);
        void OnePole(double ro, bool low)
        {
            double g = Exp10(gain / 20), n = (g + 1) / (g - 1), alpha1 = g == 1.0 ? 0.0 : n - Sign(n) * Math.Sqrt(n * n - 1);
            double beta0 = ((1 + g) + (1 - g) * alpha1) * 0.5, beta1 = ((1 - g) + (1 + g) * alpha1) * 0.5;
            if (low) Set(1 + ro * alpha1, -ro - alpha1, 0, beta0 + ro * beta1, -beta1 - ro * beta0, 0);
            else Set(1 + ro * alpha1, ro + alpha1, 0, beta0 + ro * beta1, beta1 + ro * beta0, 0);
        }
        const double pi4 = 0.78539816339744830962;
        switch (_type)
        {
            case BiquadType.Biquad: break;
            case BiquadType.Equalizer: Set(1 + alpha / A, -2 * cos, 1 - alpha / A, 1 + alpha * A, -2 * cos, 1 - alpha * A); break;
            case BiquadType.Bass or BiquadType.TiltShelf or BiquadType.LowShelf:
                if (_type == BiquadType.Bass) beta = Math.Sqrt((A * A + 1) - (A - 1) * (A - 1));
                if (_poles == 1) OnePole(-Math.Sin(w0 / 2.0 - pi4) / Math.Sin(w0 / 2.0 + pi4), true);
                else
                    Set((A + 1) + (A - 1) * cos + beta * alpha, -2 * ((A - 1) + (A + 1) * cos), (A + 1) + (A - 1) * cos - beta * alpha,
                        A * ((A + 1) - (A - 1) * cos + beta * alpha), 2 * A * ((A - 1) - (A + 1) * cos), A * ((A + 1) - (A - 1) * cos - beta * alpha));
                break;
            case BiquadType.Treble or BiquadType.HighShelf:
                if (_type == BiquadType.Treble) beta = Math.Sqrt((A * A + 1) - (A - 1) * (A - 1));
                if (_poles == 1) OnePole(Math.Sin(w0 / 2.0 - pi4) / Math.Sin(w0 / 2.0 + pi4), false);
                else
                    Set((A + 1) - (A - 1) * cos + beta * alpha, 2 * ((A - 1) - (A + 1) * cos), (A + 1) - (A - 1) * cos - beta * alpha,
                        A * ((A + 1) + (A - 1) * cos + beta * alpha), -2 * A * ((A - 1) + (A + 1) * cos), A * ((A + 1) + (A - 1) * cos - beta * alpha));
                break;
            case BiquadType.BandPass:
                if (_csg) Set(1 + alpha, -2 * cos, 1 - alpha, sin / 2, 0, -sin / 2);
                else Set(1 + alpha, -2 * cos, 1 - alpha, alpha, 0, -alpha);
                break;
            case BiquadType.BandReject: Set(1 + alpha, -2 * cos, 1 - alpha, 1, -2 * cos, 1); break;
            case BiquadType.LowPass:
                if (_poles == 1) Set(1, -Math.Exp(-w0), 0, 1 + -Math.Exp(-w0), 0, 0);
                else Set(1 + alpha, -2 * cos, 1 - alpha, (1 - cos) / 2, 1 - cos, (1 - cos) / 2);
                break;
            case BiquadType.HighPass:
                if (_poles == 1) Set(1, -Math.Exp(-w0), 0, (1 - -Math.Exp(-w0)) / 2, -((1 - -Math.Exp(-w0)) / 2), 0);
                else Set(1 + alpha, -2 * cos, 1 - alpha, (1 + cos) / 2, -(1 + cos), (1 + cos) / 2);
                break;
            default:
                if (_order == 1) Set(1, -(1 - K) / (1 + K), 0, -(1 - K) / (1 + K), 1, 0);
                else Set(1 + alpha, -2 * cos, 1 - alpha, 1 - alpha, -2 * cos, 1 + alpha);
                break;
        }
    }

    /// <summary>convert_dir2zdf.</summary>
    private void DesignZdf(double[] a, double[] m)
    {
        double rate = In.SampleRate, w0 = 2.0 * Math.PI * _frequency / rate, A = Exp10(_gain / 40.0);
        double q = _widthType switch
        {
            Width.Hertz => _frequency / _width,
            Width.KHertz => _frequency / (_width * 1000.0),
            Width.Octave => 1.0 / (2.0 * Math.Sinh(Math.Log(2.0) / 2.0 * _width * w0 / Math.Sin(w0))),
            Width.Slope => 1.0 / Math.Sqrt((A + 1.0 / A) * (1.0 / _width - 1.0) + 2.0),
            _ => _width,
        };
        if (_type == BiquadType.Biquad)
        {
            _a.CopyTo(a, 0);
            _b.CopyTo(m, 0);
            return;
        }
        double g = Math.Tan(Math.PI * _frequency / rate), k = 1.0 / q;
        if (_type == BiquadType.Equalizer) k = 1.0 / (q * A);
        else if (_type is BiquadType.Bass or BiquadType.LowShelf) g /= Math.Sqrt(A);
        else if (_type == BiquadType.TiltShelf)
        {
            A = Exp10(_gain / 20.0);
            g /= Math.Sqrt(A);
        }
        else if (_type is BiquadType.Treble or BiquadType.HighShelf) g *= Math.Sqrt(A);
        a[0] = 1.0 / (1.0 + g * (g + k));
        a[1] = g * a[0];
        a[2] = g * a[1];
        (m[0], m[1], m[2]) = _type switch
        {
            BiquadType.Equalizer => (1.0, k * (A * A - 1.0), 0.0),
            BiquadType.Bass or BiquadType.LowShelf => (1.0, k * (A - 1.0), A * A - 1.0),
            BiquadType.TiltShelf => (1.0 / A, k * (A - 1.0) / A, (A * A - 1.0) / A),
            BiquadType.Treble or BiquadType.HighShelf => (A * A, k * (1.0 - A) * A, 1.0 - A * A),
            BiquadType.BandPass => (0.0, _csg ? 1.0 : k, 0.0),
            BiquadType.BandReject => (1.0, -k, 0.0),
            BiquadType.LowPass => (0.0, 0.0, 1.0),
            BiquadType.HighPass => (1.0, -k, -1.0),
            _ => (1.0, -2.0 * k, 0.0),
        };
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_queue is not null)
        {
            _queue.Add(f);
            while (_queue.Take(_block, false) is { } b) FilterBlock(b, false);
            return;
        }
        if (_bypass)
        {
            Send(0, f);
            return;
        }
        var d = AudioUtil.Target(this, f, out bool same);
        for (int c = 0; c < f.PlaneCount; c++)
        {
            if (_filtered[c]) _section.Run(c, 0, f.AudioData(c), d.AudioData(c), !Enabled);
            else if (!same) f.AudioData(c).CopyTo(d.AudioData(c));
        }
        if (!same) Graph.Recycle(f);
        Send(0, d);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_queue is not null)
        {
            while (_queue.Take(_block, true) is { } b) FilterBlock(b, false);
            FilterBlock(NewAudio(Out, _block), true);
        }
        base.OnEof(pad, pts);
    }

    /// <summary>Forward and backward filtering over the last and the current block; the output lags by one block.</summary>
    private void FilterBlock(Frame f, bool eof)
    {
        if (!eof) UpdateEnabled(In, f, _taken++);
        var d = NewAudio(Out, _block);
        d.CopyProps(f);
        int unit = Out.SampleFormat.BytesPerSample, half = _block * unit;
        bool drop = _pts == FFConst.NoPts, off = !Enabled;
        for (int c = 0; c < _blocks.Length; c++)
        {
            var src = f.AudioData(c);
            var dst = d.AudioData(c);
            if (!_filtered[c])
            {
                // C starts from a silent buffer and copies only the samples of this block
                int n = eof ? 0 : src.Length;
                src[..n].CopyTo(dst);
                dst[n..].Clear();
                continue;
            }
            Span<byte> b0 = _blocks[c][0], b1 = _blocks[c][1], b2 = _blocks[c][2];
            if (eof)
            {
                b1.Slice(half, _count * unit).CopyTo(dst);
                continue;
            }
            src.CopyTo(b0[half..]);
            b0[(half + src.Length)..].Clear();
            _section.Run(c, 0, b0[..half], b1, off);
            _section.CopyState(c);
            _section.Run(c, 1, b0[half..], b1[half..], off);
            Reversed(b1, b2, unit);
            _section.ClearState(c);
            _section.Run(c, 1, b2, b2, off);
            Reversed(b2, b1, unit);
            b1[..half].CopyTo(dst);
            b0[half..].CopyTo(b0);
        }
        d.Pts = _pts;
        d.SampleCount = _count;
        (_pts, _count) = (f.Pts, f.SampleCount);
        Graph.Recycle(f);
        if (drop) Graph.Recycle(d);
        else Send(0, d);
    }

    private static void Reversed(ReadOnlySpan<byte> s, Span<byte> d, int unit)
    {
        for (int i = 0, j = s.Length - unit; j >= 0; i += unit, j -= unit) s.Slice(j, unit).CopyTo(d.Slice(i, unit));
    }
}

internal interface IBiquadSample<F> where F : struct
{
    static abstract int Size { get; }
    static abstract F Load(ReadOnlySpan<byte> s, int offset);
    /// <summary>Stores a result, limited to the range of the format.</summary>
    static abstract void Store(Span<byte> d, int offset, F v);
}

internal readonly struct BiquadS16 : IBiquadSample<float>
{
    public static int Size => 2;
    public static float Load(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt16LittleEndian(s.Slice(o, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Span<byte> d, int o, float v) => BinaryPrimitives.WriteInt16LittleEndian(d.Slice(o, 2), v < -32768f ? short.MinValue : v > 32767f ? short.MaxValue : (short)(int)v);
}

internal readonly struct BiquadS32 : IBiquadSample<double>
{
    public static int Size => 4;
    public static double Load(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Span<byte> d, int o, double v) => BinaryPrimitives.WriteInt32LittleEndian(d.Slice(o, 4), v > int.MaxValue ? int.MaxValue : v >= int.MinValue ? (int)v : int.MinValue);
}

internal readonly struct BiquadFlt : IBiquadSample<float>
{
    public static int Size => 4;
    public static float Load(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadSingleLittleEndian(s.Slice(o, 4));
    public static void Store(Span<byte> d, int o, float v) => BinaryPrimitives.WriteSingleLittleEndian(d.Slice(o, 4), v);
}

internal readonly struct BiquadDbl : IBiquadSample<double>
{
    public static int Size => 8;
    public static double Load(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadDoubleLittleEndian(s.Slice(o, 8));
    public static void Store(Span<byte> d, int o, double v) => BinaryPrimitives.WriteDoubleLittleEndian(d.Slice(o, 8), v);
}

/// <summary>One filter structure. The order of all operations is that of the C macros, without fused multiply-add.</summary>
internal interface IBiquadForm<F, TSelf> where F : struct where TSelf : struct
{
    static abstract TSelf Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> state);
    F Step(F x);
    /// <summary>The step for the last sample of an odd length.</summary>
    F Last(F x);
    void Save(Span<F> state);
}

internal abstract class BiquadSection
{
    /// <summary>Filters one channel with one of its two sets of state variables.</summary>
    public abstract void Run(int channel, int set, ReadOnlySpan<byte> src, Span<byte> dst, bool disabled);
    /// <summary>Copies set 0 to set 1.</summary>
    public abstract void CopyState(int channel);
    /// <summary>Clears set 1.</summary>
    public abstract void ClearState(int channel);
}

internal sealed class BiquadSection<F, S, T> : BiquadSection where F : struct, IBinaryFloatingPointIeee754<F> where S : struct, IBiquadSample<F> where T : struct, IBiquadForm<F, T>
{
    private readonly F[] _a = new F[3], _b = new F[3], _state;
    private readonly F _wet, _dry;

    public BiquadSection(double[] a, double[] b, double mix, int channels)
    {
        for (int i = 0; i < 3; i++) (_a[i], _b[i]) = (F.CreateTruncating(a[i]), F.CreateTruncating(b[i]));
        _wet = F.CreateTruncating(mix);
        _dry = F.CreateTruncating(1.0 - double.CreateTruncating(_wet));
        _state = new F[channels * 8];
    }

    public override void CopyState(int channel) => _state.AsSpan(channel * 8, 4).CopyTo(_state.AsSpan(channel * 8 + 4));
    public override void ClearState(int channel) => _state.AsSpan(channel * 8 + 4, 4).Clear();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public override void Run(int channel, int set, ReadOnlySpan<byte> src, Span<byte> dst, bool disabled)
    {
        var state = _state.AsSpan(channel * 8 + set * 4, 4);
        var form = T.Load(_a, _b, state);
        F wet = _wet, dry = _dry;
        int even = src.Length / (2 * S.Size) * 2 * S.Size, o = 0;
        dst = dst[..src.Length];
        for (; o < even; o += S.Size)
        {
            F x = S.Load(src, o), y = form.Step(x);
            y = y * wet + x * dry;
            S.Store(dst, o, disabled ? x : y);
        }
        if (o < src.Length)
        {
            F x = S.Load(src, o), y = form.Last(x);
            y = y * wet + x * dry;
            S.Store(dst, o, disabled ? x : y);
        }
        form.Save(state);
    }
}

internal struct DirectForm1<F> : IBiquadForm<F, DirectForm1<F>> where F : struct, IBinaryFloatingPointIeee754<F>
{
    private F _a1, _a2, _b0, _b1, _b2, _i1, _i2, _o1, _o2;

    public static DirectForm1<F> Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> s) =>
        new() { _a1 = -a[1], _a2 = -a[2], _b0 = b[0], _b1 = b[1], _b2 = b[2], _i1 = s[0], _i2 = s[1], _o1 = s[2], _o2 = s[3] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Step(F x)
    {
        F o = _i2 * _b2 + _i1 * _b1 + x * _b0 + _o2 * _a2 + _o1 * _a1;
        _i2 = _i1;
        _i1 = x;
        _o2 = _o1;
        _o1 = o;
        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Last(F x)
    {
        F o = x * _b0 + _i1 * _b1 + _i2 * _b2 + _o1 * _a1 + _o2 * _a2;
        _i2 = _i1;
        _i1 = x;
        _o2 = _o1;
        _o1 = o;
        return o;
    }

    public void Save(Span<F> s) => (s[0], s[1], s[2], s[3]) = (_i1, _i2, _o1, _o2);
}

internal struct DirectForm2<F> : IBiquadForm<F, DirectForm2<F>> where F : struct, IBinaryFloatingPointIeee754<F>
{
    private F _a1, _a2, _b0, _b1, _b2, _w1, _w2;

    public static DirectForm2<F> Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> s) =>
        new() { _a1 = -a[1], _a2 = -a[2], _b0 = b[0], _b1 = b[1], _b2 = b[2], _w1 = s[0], _w2 = s[1] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Step(F x)
    {
        F w0 = x + _a1 * _w1 + _a2 * _w2, o = _b0 * w0 + _b1 * _w1 + _b2 * _w2;
        _w2 = _w1;
        _w1 = w0;
        return o;
    }

    public F Last(F x) => Step(x);
    public void Save(Span<F> s) => (s[0], s[1]) = (_w1, _w2);
}

internal struct TransposedForm1<F> : IBiquadForm<F, TransposedForm1<F>> where F : struct, IBinaryFloatingPointIeee754<F>
{
    private F _a1, _a2, _b0, _b1, _b2, _s1, _s2, _s3, _s4;

    public static TransposedForm1<F> Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> s) =>
        new() { _a1 = -a[1], _a2 = -a[2], _b0 = b[0], _b1 = b[1], _b2 = b[2], _s1 = s[0], _s2 = s[1], _s3 = s[2], _s4 = s[3] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Step(F x)
    {
        F w = x + _s1, t1 = w * _a1 + _s2, t2 = w * _a2, t3 = w * _b1 + _s4, t4 = w * _b2, o = _b0 * w + _s3;
        (_s1, _s2, _s3, _s4) = (t1, t2, t3, t4);
        return o;
    }

    public F Last(F x) => Step(x);
    public void Save(Span<F> s) => (s[0], s[1], s[2], s[3]) = (_s1, _s2, _s3, _s4);
}

internal struct TransposedForm2<F> : IBiquadForm<F, TransposedForm2<F>> where F : struct, IBinaryFloatingPointIeee754<F>
{
    private F _a1, _a2, _b0, _b1, _b2, _w1, _w2;

    public static TransposedForm2<F> Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> s) =>
        new() { _a1 = -a[1], _a2 = -a[2], _b0 = b[0], _b1 = b[1], _b2 = b[2], _w1 = s[0], _w2 = s[1] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Step(F x)
    {
        F o = _b0 * x + _w1;
        _w1 = _b1 * x + _w2 + _a1 * o;
        _w2 = _b2 * x + _a2 * o;
        return o;
    }

    public F Last(F x) => Step(x);
    public void Save(Span<F> s) => (s[0], s[1]) = (_w1, _w2);
}

internal struct Lattice<F> : IBiquadForm<F, Lattice<F>> where F : struct, IBinaryFloatingPointIeee754<F>
{
    private F _k0, _k1, _v0, _v1, _v2, _s0, _s1;

    public static Lattice<F> Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> s) =>
        new() { _k0 = a[1], _k1 = a[2], _v0 = b[0], _v1 = b[1], _v2 = b[2], _s0 = s[0], _s1 = s[1] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Step(F x)
    {
        F t0 = x - _k1 * _s0, t1 = t0 * _k1 + _s0, o = F.Zero + t1 * _v2;
        t0 -= _k0 * _s1;
        t1 = t0 * _k0 + _s1;
        o += t1 * _v1;
        o += t0 * _v0;
        (_s0, _s1) = (t1, t0);
        return o;
    }

    public F Last(F x) => Step(x);
    public void Save(Span<F> s) => (s[0], s[1]) = (_s0, _s1);
}

internal struct StateVariable<F> : IBiquadForm<F, StateVariable<F>> where F : struct, IBinaryFloatingPointIeee754<F>
{
    private F _a1, _a2, _b0, _b1, _b2, _s0, _s1;

    public static StateVariable<F> Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> s) =>
        new() { _a1 = a[1], _a2 = a[2], _b0 = b[0], _b1 = b[1], _b2 = b[2], _s0 = s[0], _s1 = s[1] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Step(F x)
    {
        F o = _b2 * x + _s0, t0 = _b0 * x + _a1 * _s0 + _s1, t1 = _b1 * x + _a2 * _s0;
        (_s0, _s1) = (t0, t1);
        return o;
    }

    public F Last(F x) => Step(x);
    public void Save(Span<F> s) => (s[0], s[1]) = (_s0, _s1);
}

internal struct ZeroDelay<F> : IBiquadForm<F, ZeroDelay<F>> where F : struct, IBinaryFloatingPointIeee754<F>
{
    private F _m0, _m1, _m2, _a0, _a1, _a2, _b0, _b1;

    public static ZeroDelay<F> Load(ReadOnlySpan<F> a, ReadOnlySpan<F> b, ReadOnlySpan<F> s) =>
        new() { _m0 = b[0], _m1 = b[1], _m2 = b[2], _a0 = a[0], _a1 = a[1], _a2 = a[2], _b0 = s[0], _b1 = s[1] };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public F Step(F x)
    {
        F two = F.One + F.One, v3 = x - _b1, v1 = _a0 * _b0 + _a1 * v3, v2 = _b1 + _a1 * _b0 + _a2 * v3;
        _b0 = two * v1 - _b0;
        _b1 = two * v2 - _b1;
        return _m0 * x + _m1 * v1 + _m2 * v2;
    }

    public F Last(F x) => Step(x);
    public void Save(Span<F> s) => (s[0], s[1]) = (_b0, _b1);
}
