// Port of libavfilter/vf_xmedian.c, vf_mix.c, vf_framerate.c, vf_atadenoise.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Globalization;
using System.Numerics;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTemporalMix()
    {
        Add("xmedian", static () => new XMedianFilter());
        Add("tmedian", static () => new TMedianFilter());
        Add("mix", static () => new MixFilter());
        Add("tmix", static () => new TMixFilter());
        Add("framerate", static () => new FrameRateFilter());
        Add("atadenoise", static () => new AtaDenoiseFilter());
        RegisterTemporalEnd();
    }

    static partial void RegisterTemporalEnd();
}

/// <summary>Selects one value (or the mean of two neighbours) of the sorted samples of several frames.</summary>
internal sealed class FrameMedian(int inputs, int radius)
{
    private readonly Vector256<byte>[] _v = new Vector256<byte>[inputs];

    public int Index(float percentile)
    {
        int i = (int)(radius * 2.0f * percentile);
        return (inputs & 1) != 0 ? i : Math.Clamp(i, 1, inputs - 1);
    }

    public void Plane(Frame[] src, Frame dst, int p, int bytes, int h, int index, bool wide)
    {
        if (wide) Plane<ushort>(src, dst, p, bytes, h, index); else Plane<byte>(src, dst, p, bytes, h, index);
    }

    private void Plane<T>(Frame[] src, Frame dst, int p, int bytes, int h, int index) where T : unmanaged, INumber<T>
    {
        var v = _v.AsSpan();
        Span<byte> t = stackalloc byte[32];
        bool even = (v.Length & 1) == 0;
        // the lowest values are not needed when the wanted one is in the upper half
        bool low = index < v.Length / 2;
        for (int y = 0; y < h; y++)
        {
            var d = dst.Row(p, y, bytes);
            for (int x = 0; x < bytes; x += 32)
            {
                int n = Math.Min(32, bytes - x);
                for (int i = 0; i < v.Length; i++)
                {
                    var s = src[i].Row(p, y, bytes)[x..];
                    if (n == 32) v[i] = Vector256.Create(s);
                    else
                    {
                        s.CopyTo(t);
                        v[i] = Vector256.Create(t);
                    }
                }
                if (low)
                    for (int a = 0; a <= index; a++)
                    {
                        var m = v[a].As<byte, T>();
                        for (int i = a + 1; i < v.Length; i++)
                        {
                            var o = v[i].As<byte, T>();
                            v[i] = Vector256.Max(m, o).AsByte();
                            m = Vector256.Min(m, o);
                        }
                        v[a] = m.AsByte();
                    }
                else
                    for (int a = v.Length - 1; a >= index - (even ? 1 : 0); a--)
                    {
                        var m = v[a].As<byte, T>();
                        for (int i = a - 1; i >= 0; i--)
                        {
                            var o = v[i].As<byte, T>();
                            v[i] = Vector256.Min(m, o).AsByte();
                            m = Vector256.Max(m, o);
                        }
                        v[a] = m.AsByte();
                    }
                var r = v[index].As<byte, T>();
                if (even)
                {
                    var o = v[index - 1].As<byte, T>();
                    r = (r & o) + ((r ^ o) >> 1);
                }
                if (n == 32) r.AsByte().CopyTo(d.Slice(x, 32));
                else
                {
                    r.AsByte().CopyTo(t);
                    t[..n].CopyTo(d[x..]);
                }
            }
        }
    }
}

public sealed class XMedianFilter : SyncFilter
{
    private FrameMedian _median = null!;
    private Frame[] _frames = [];

    protected internal override void Init()
    {
        int n = Options.I("inputs");
        SetInputs(n);
        _median = new(n, n / 2);
        _frames = new Frame[n];
    }

    protected internal override void ConfigureOutput(Link o)
    {
        for (int i = 1; i < Inputs.Length; i++)
            if (Inputs[i]!.Width != In.Width || Inputs[i]!.Height != In.Height) throw Invalid($"Input {i} size ({Inputs[i]!.Width}x{Inputs[i]!.Height}) does not match input 0 size ({In.Width}x{In.Height}).");
        ConfigureAll(SyncExtend.Stop, SyncExtend.Infinity);
        Sync.Configure(Options);
        o.TimeBase = Sync.TimeBase;
    }

    protected override void OnEvent()
    {
        for (int i = 0; i < _frames.Length; i++) _frames[i] = Sync.Peek(i)!;
        var o = Enabled ? NewVideo(Out) : Clone(_frames[0]);
        o.Pts = SyncPts;
        if (Enabled)
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                int n = PlaneW(p) * In.Desc.Comp[0].Step, h = PlaneH(p);
                if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, _frames[_frames.Length / 2], p, n, h);
                else _median.Plane(_frames, o, p, n, h, _median.Index(Options.F("percentile")), Depth > 8);
            }
        Send(0, o);
    }
}

public sealed class TMedianFilter : VideoFilter
{
    private FrameMedian _median = null!;
    private Frame[] _frames = [];
    private int _count, _radius;

    protected internal override void Init()
    {
        _radius = Options.I("radius");
        _median = new(2 * _radius + 1, _radius);
        _frames = new Frame[2 * _radius + 1];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_count < _frames.Length)
        {
            _frames[_count++] = f;
            if (_count < _frames.Length) return;
        }
        else
        {
            Graph.Recycle(_frames[0]);
            _frames.AsSpan(1).CopyTo(_frames);
            _frames[^1] = f;
        }
        var o = Enabled ? NewVideo(Out) : Clone(_frames[0]);
        o.Pts = _frames[0].Pts;
        if (Enabled)
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                int n = PlaneW(p) * In.Desc.Comp[0].Step, h = PlaneH(p);
                if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, _frames[_radius], p, n, h);
                else _median.Plane(_frames, o, p, n, h, _median.Index(Options.F("percentile")), Depth > 8);
            }
        Send(0, o);
    }

    public override void Dispose()
    {
        for (int i = 0; i < _count; i++) _frames[i].Dispose();
    }
}

/// <summary>Weighted sums of frames, shared by mix and tmix.</summary>
internal sealed class FrameMixer
{
    private readonly float[] _weights;
    private float _factor;
    private int[][]? _sums;
    private float[][]? _floatSums;

    public bool Fast { get; private set; }

    public FrameMixer(FilterOptions o, int inputs)
    {
        _weights = new float[inputs];
        Parse(o);
    }

    /// <summary>
    /// parse_weights, also after a command: one that fails leaves the weights before the wrong one and a partial sum, and the running sums stay.
    /// The tokenizer of the C code cuts the option string after the first weight, so that a later change of 'scale' makes all weights equal.
    /// </summary>
    public void Parse(FilterOptions o)
    {
        string weights = o.Str("weights");
        int first = weights.AsSpan().IndexOfAnyExcept(' ', '|'), end = first < 0 ? -1 : weights.IndexOfAny([' ', '|'], first);
        if (end > 0) o.Set("", "weights", weights[..end]);
        int i = 0, last = 0;
        (Fast, _factor) = (true, 0);
        foreach (string w in weights.Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (i >= _weights.Length) break;
            _weights[i] = FilterUtil.ScanFloat(w) ?? throw SharpFFException.InvalidArgument($"Invalid syntax for weights '{w}'.");
            _factor += _weights[i];
            if (i > 0) Fast &= _weights[i] == _weights[0];
            last = i++;
        }
        for (; i < _weights.Length; i++)
        {
            _weights[i] = _weights[last];
            _factor += _weights[i];
        }
        float scale = o.F("scale");
        if (scale == 0) _factor = 1 / _factor;
        else
        {
            if (scale != 1.0f / _factor) Fast = false;
            _factor = scale;
        }
    }

    public void Plane(Frame[] src, Frame dst, int p, int bytes, int h, int depth)
    {
        for (int y = 0; y < h; y++)
        {
            var d = dst.Row(p, y, bytes);
            if (depth <= 8) Row<U8>(src, d, p, y, 255);
            else if (depth <= 16) Row<U16>(src, d, p, y, (1 << depth) - 1);
            else Row(src, d, p, y);
        }
    }

    private void Row<T>(Frame[] src, Span<byte> d, int p, int y, int max) where T : struct, IPix
    {
        int w = d.Length / T.Size, x = 0;
        var top = Vector256.Create(max);
        for (; x <= w - 8; x += 8)
        {
            var v = Vector256<float>.Zero;
            for (int i = 0; i < src.Length; i++) v += Vector256.ConvertToSingle(T.Load8(src[i].Row(p, y, d.Length), x)) * _weights[i];
            T.Store8(d, x, Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(Vector256.Round(v * _factor)), Vector256<int>.Zero), top));
        }
        for (; x < w; x++)
        {
            float v = 0;
            for (int i = 0; i < src.Length; i++) v += T.Get(src[i].Row(p, y, d.Length), x) * _weights[i];
            T.Put(d, x, Math.Clamp(Floats.Int(MathF.Round(v * _factor)), 0, max));
        }
    }

    private void Row(Frame[] src, Span<byte> d, int p, int y)
    {
        int x = 0;
        for (; x <= d.Length - 32; x += 32)
        {
            var v = Vector256<float>.Zero;
            for (int i = 0; i < src.Length; i++) v += Vector256.Create(src[i].Row(p, y, d.Length).Slice(x, 32)).AsSingle() * _weights[i];
            (v * _factor).AsByte().CopyTo(d.Slice(x, 32));
        }
        for (; x < d.Length; x += 4)
        {
            float v = 0;
            for (int i = 0; i < src.Length; i++) v += Pix.F32(src[i].Row(p, y, d.Length), x >> 2) * _weights[i];
            Pix.F32(d, x >> 2, v * _factor);
        }
    }

    /// <summary>The running sums that tmix uses when all weights are equal.</summary>
    public void Running(Frame[] src, Frame dst, int p, int bytes, int h, int depth, int unique)
    {
        int n = src.Length, idx = Math.Max(0, n - unique), scale = idx == n - 1 ? n : 1, w = depth <= 8 ? bytes : depth <= 16 ? bytes / 2 : bytes / 4;
        if (depth > 16)
        {
            _floatSums ??= new float[4][];
            _floatSums[p] ??= new float[w * h];
        }
        else
        {
            _sums ??= new int[4][];
            _sums[p] ??= new int[w * h];
        }
        for (int y = 0; y < h; y++)
        {
            Span<byte> a = src[idx].Row(p, y, bytes), b = src[n - 1].Row(p, y, bytes), d = dst.Row(p, y, bytes);
            if (depth <= 8) Run<U8>(a, b, d, _sums![p].AsSpan(y * w, w), n, scale);
            else if (depth <= 16) Run<U16>(a, b, d, _sums![p].AsSpan(y * w, w), n, scale);
            else
            {
                var sum = _floatSums![p].AsSpan(y * w, w);
                for (int x = 0; x < w; x++)
                {
                    float s = sum[x] + Pix.F32(b, x) * scale;
                    Pix.F32(d, x, (s + 0.0f) / n);
                    sum[x] = s - Pix.F32(a, x);
                }
            }
        }
    }

    private static void Run<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, Span<int> sum, int n, int scale) where T : struct, IPix
    {
        int x = 0, half = n >> 1;
        // the C code keeps the sums of 8-bit samples in 16 bits
        int mask = T.Size == 1 ? 0xffff : -1;
        if (n <= (T.Size == 1 ? 1024 : 128))
        {
            // quotients of integers below 2^24 are never rounded up to the next integer
            var div = Vector256.Create((float)n);
            for (; x <= sum.Length - 8; x += 8)
            {
                var s = Vector256.Create(sum.Slice(x, 8)) + T.Load8(b, x) * scale & Vector256.Create(mask);
                T.Store8(d, x, Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(s + Vector256.Create(half)) / div));
                (s - T.Load8(a, x) & Vector256.Create(mask)).CopyTo(sum.Slice(x, 8));
            }
        }
        for (; x < sum.Length; x++)
        {
            int s = sum[x] + T.Get(b, x) * scale & mask;
            T.Put(d, x, (s + half) / n);
            sum[x] = s - T.Get(a, x) & mask;
        }
    }

    public static int[] Formats()
    {
        var no = PixFmtFlags.Bitstream | PixFmtFlags.Palette | PixFmtFlags.BigEndian;
        return FormatLists.Where(d => (d.Flags & no) == 0);
    }
}

public sealed class MixFilter : SyncFilter
{
    private FrameMixer _mixer = null!;
    private Frame[] _frames = [];

    protected internal override void Init()
    {
        int n = Options.I("inputs");
        SetInputs(n);
        _frames = new Frame[n];
        _mixer = new(Options, n);
    }

    protected internal override void QueryFormats() => SetFormats(FrameMixer.Formats());

    protected internal override void ConfigureOutput(Link o)
    {
        int d = Options.I("duration");
        for (int i = 0; i < Inputs.Length; i++)
        {
            var l = Inputs[i]!;
            if (l.Width != In.Width || l.Height != In.Height) throw Invalid($"Input {i} size ({l.Width}x{l.Height}) does not match input 0 size ({In.Width}x{In.Height}).");
            (Sync[i].TimeBase, Sync[i].Sync, Sync[i].Before, Sync[i].After) = (l.TimeBase, 1, SyncExtend.Stop, d == 1 || d == 2 && i == 0 ? SyncExtend.Stop : SyncExtend.Infinity);
        }
        Sync.Configure(null);
        o.TimeBase = Sync.TimeBase;
    }

    protected override void OnEvent()
    {
        for (int i = 0; i < _frames.Length; i++) _frames[i] = Sync.Peek(i)!;
        var o = Enabled ? NewVideo(Out) : Clone(_frames[0]);
        o.Pts = SyncPts;
        if (Enabled)
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                int n = In.Desc.LineSize(p, In.Width), h = PlaneH(p);
                if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, _frames[0], p, n, h);
                else _mixer.Plane(_frames, o, p, n, h, Depth);
            }
        Send(0, o);
    }

    protected override void OnOptionsChanged() => _mixer.Parse(Options);
}

public sealed class TMixFilter : VideoFilter
{
    private FrameMixer _mixer = null!;
    private Frame[] _frames = [];
    private int _count, _unique;

    protected internal override void Init()
    {
        int n = Options.I("frames");
        _frames = new Frame[n];
        _mixer = new(Options, n);
    }

    protected internal override void QueryFormats() => SetFormats(FrameMixer.Formats());

    protected override void OnFrame(int pad, Frame f)
    {
        int n = _frames.Length;
        if (n == 1) { Send(0, f); return; }
        if (_count < n)
        {
            _frames[_count++] = f;
            _unique++;
            for (; _count < n; _count++) _frames[_count] = Clone(_frames[_count - 1]);
        }
        else
        {
            _unique = Math.Min(_unique + 1, n);
            Graph.Recycle(_frames[0]);
            _frames.AsSpan(1).CopyTo(_frames);
            _frames[^1] = f;
        }
        if (!Enabled) { Send(0, Clone(_frames[0])); return; }
        var o = NewVideo(Out);
        o.Pts = _frames[^1].Pts;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int b = In.Desc.LineSize(p, In.Width), h = PlaneH(p);
            if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, _frames[0], p, b, h);
            else if (_mixer.Fast) _mixer.Running(_frames, o, p, b, h, Depth, _unique);
            else _mixer.Plane(_frames, o, p, b, h, Depth);
        }
        Send(0, o);
    }

    public override void Dispose()
    {
        for (int i = 0; i < _count; i++) _frames[i].Dispose();
    }

    protected override void OnOptionsChanged() => _mixer.Parse(Options);
}

public sealed class FrameRateFilter : VideoFilter
{
    private Frame? _f0, _f1;
    private long _pts0, _pts1, _delta, _start = FFConst.NoPts, _n;
    private double _score, _prevMafd;
    private bool _flush;
    private Rational _rate;
    private int _factorMax;

    protected internal override void ConfigureOutput(Link o)
    {
        _factorMax = 1 << (Depth == 8 ? 7 : 15);
        _rate = ParseUtils.VideoRate(Options.Str("fps"));
        var tb = In.TimeBase;
        o.TimeBase = Rational.Reduce(MathUtil.Gcd((long)tb.Num * _rate.Num, (long)tb.Den * _rate.Den), (long)tb.Den * _rate.Num);
        o.FrameRate = _rate;
    }

    private double SceneScore()
    {
        ulong sad = 0;
        int w = In.Width, h = In.Height;
        for (int y = 0; y < h; y++) sad += Pix.Sad(_f0!.Row(0, y, Depth > 8 ? 2 * w : w), _f1!.Row(0, y, Depth > 8 ? 2 * w : w), Depth > 8);
        double mafd = sad * 100.0 / (w * h) / (1 << Depth), diff = Math.Abs(mafd - _prevMafd);
        _prevMafd = mafd;
        return Math.Clamp((float)Math.Min(mafd, diff), 0f, 100f);
    }

    private Frame? Blend(int f2)
    {
        double score = 0;
        if ((Options.I("flags") & 1) != 0) score = _score >= 0 ? _score : _score = SceneScore();
        if (score >= Options.D("scene")) return null;
        var o = NewVideo(Out);
        o.CopyProps(_f0!);
        int f1 = _factorMax - f2;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int n = PlaneW(p) * (Depth > 8 ? 2 : 1);
            for (int y = 0; y < PlaneH(p); y++)
            {
                Span<byte> a = _f0!.Row(p, y, n), b = _f1!.Row(p, y, n), d = o.Row(p, y, n);
                if (Depth > 8) RowOps.Run<ushort, WideOp>(new((uint)f1, (uint)f2), a, b, b, b, d);
                else RowOps.Run<byte, ByteOp>(new((ushort)f1, (ushort)f2), a, b, b, b, d);
            }
        }
        return o;
    }

    private readonly struct ByteOp(ushort f1, ushort f2) : IRowOp<byte>
    {
        public Vector256<byte> Do(Vector256<byte> a, Vector256<byte> b, Vector256<byte> c, Vector256<byte> d)
        {
            var (al, ah) = Vector256.Widen(a);
            var (bl, bh) = Vector256.Widen(b);
            var half = Vector256.Create((ushort)64);
            return Vector256.Narrow(al * f1 + bl * f2 + half >> 7, ah * f1 + bh * f2 + half >> 7);
        }
    }

    private readonly struct WideOp(uint f1, uint f2) : IRowOp<ushort>
    {
        public Vector256<ushort> Do(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> c, Vector256<ushort> d)
        {
            var (al, ah) = Vector256.Widen(a);
            var (bl, bh) = Vector256.Widen(b);
            var half = Vector256.Create(16384u);
            return Vector256.Narrow(al * f1 + bl * f2 + half >> 15, ah * f1 + bh * f2 + half >> 15);
        }
    }

    private bool Work()
    {
        if (_f1 is null || _f0 is null && !_flush) return false;
        long pts = _start + MathUtil.RescaleQ(_n, _rate.Invert(), Out.TimeBase);
        if (pts >= _pts1 && !_flush) return false;
        Frame o;
        if (_f0 is null)
        {
            o = _f1;
            _f1 = null;
        }
        else
        {
            if (pts >= _pts1 + _delta && _flush) return false;
            long k = MathUtil.Rescale(pts - _pts0, _factorMax, _delta), k8 = MathUtil.Rescale(pts - _pts0, 256, _delta);
            if (k >= _factorMax || k8 > Options.I("interp_end")) o = Clone(_f1);
            else if (k <= 0 || k8 < Options.I("interp_start")) o = Clone(_f0);
            else o = Blend((int)k) ?? Clone(k > _factorMax >> 1 ? _f1 : _f0);
        }
        o.Pts = pts;
        _n++;
        Send(0, o);
        return !AllOutputsDone;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        long pts = Rescale(f.Pts, In.TimeBase, Out.TimeBase);
        if (f.Pts == FFConst.NoPts || _f1 is not null && pts == _pts1) { Graph.Recycle(f); return; }
        if (_f0 is not null) Graph.Recycle(_f0);
        (_f0, _pts0, _f1, _pts1) = (_f1, _pts1, f, pts);
        _delta = _pts1 - _pts0;
        _score = -1;
        if (_delta < 0)
        {
            (_start, _n) = (_pts1, 0);
            if (_f0 is not null) Graph.Recycle(_f0);
            _f0 = null;
        }
        if (_start == FFConst.NoPts) _start = _pts1;
        while (Work()) { }
    }

    protected override void OnEof(int pad, long pts)
    {
        _flush = true;
        while (Work()) { }
        // the C filter does not convert this timestamp to the time base of the output
        SendEof(0, pts);
    }

    public override void Dispose()
    {
        _f0?.Dispose();
        _f1?.Dispose();
    }
}

public sealed class AtaDenoiseFilter : VideoFilter
{
    private int _size, _mid, _available;
    private Frame[] _q = [];
    private (byte[] Buffer, int Offset)[] _rows = [];
    private int _count;
    private readonly int[] _ta = new int[4], _tb = new int[4];
    private readonly bool[] _weighted = new bool[4];
    private readonly float[][] _weights = new float[4][];

    protected internal override void Init()
    {
        _size = Options.I("s") | 1;
        _mid = _size / 2;
        _q = new Frame[_size];
        _rows = new (byte[], int)[_size];
    }

    protected internal override void ConfigureInput(Link l)
    {
        int r = _mid;
        for (int p = 0; p < l.Desc.NbComponents; p++)
        {
            float s = Options.F(p + "s"), sigma = r * s;
            _weighted[p] = s < 32767;
            _ta[p] = ToInt32(Options.F(p + "a") * (1 << Depth) - 1);
            _tb[p] = ToInt32(Options.F(p + "b") * (1 << Depth) - 1);
            // the assembly code of the 8-bit unweighted version compares signed values, all other versions unsigned ones
            if (Depth > 8 || _weighted[p])
            {
                if (_ta[p] < 0) _ta[p] = int.MaxValue;
                if (_tb[p] < 0) _tb[p] = int.MaxValue;
            }
            var w = _weights[p] = new float[_size];
            w[r] = 1;
            for (int n = 1; n <= r; n++) w[r + n] = w[r - n] = MathF.Exp((float)(-0.5 * (n + 1) * (n + 1) / (sigma * sigma)));
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_count != _size)
        {
            if (_count < _mid) for (int i = 0; i < _mid; i++) _q[_count++] = Clone(f);
            _q[_count++] = f;
            _available++;
            return;
        }
        var s = _q[_mid];
        Frame o;
        if (!Enabled) o = Clone(s);
        else
        {
            o = NewLike(s);
            for (int p = 0; p < In.Desc.NbComponents; p++)
            {
                int n = PlaneW(p) * (Depth > 8 ? 2 : 1), h = PlaneH(p);
                if ((Options.I("p") >> p & 1) == 0) CopyPlane(o, p, s, p, n, h);
                else if (Depth > 8) Plane<U16>(s, o, p, n, h); else Plane<U8>(s, o, p, n, h);
            }
        }
        Graph.Recycle(_q[0]);
        _q.AsSpan(1).CopyTo(_q);
        _q[^1] = f;
        Send(0, o);
    }

    protected override void OnEof(int pad, long pts)
    {
        // C asks for one frame after the other as long as the filter is enabled
        while (Enabled && _available > 0)
        {
            if (_available < _count) OnFrame(pad, Clone(_q[_available]));
            _available--;
        }
        base.OnEof(pad, pts);
    }

    private void Plane<T>(Frame s, Frame o, int p, int bytes, int h) where T : struct, IPix
    {
        int w = bytes / T.Size;
        bool serial = Options.I("a") == 1;
        Span<byte> t = stackalloc byte[16], u = stackalloc byte[16];
        // sums and differences of all frames fit into 16 bits
        bool narrow = !_weighted[p] && _ta[p] >= 0 && _tb[p] >= 0 && _size << Depth <= 65536;
        for (int y = 0; y < h; y++)
        {
            Span<byte> a = s.Row(p, y, bytes), d = o.Row(p, y, bytes);
            int x = 0;
            if (narrow)
            {
                for (int i = 0; i < _size; i++)
                {
                    ref var plane = ref _q[i].Planes[p];
                    _rows[i] = (plane.Buffer!.Array, plane.Offset + y * plane.Stride);
                }
                for (; x <= w - 16; x += 16) Sixteen<T>(p, x, serial, d);
            }
            for (; x < w; x += 8)
            {
                var c = Load<T>(a, x, w, t);
                Vector256<int> r;
                if (_weighted[p]) r = serial ? WeightedSerial<T>(c, p, y, x, w, bytes, t) : Weighted<T>(c, p, y, x, w, bytes, t);
                else r = serial ? Serial<T>(c, p, y, x, w, bytes, t) : Parallel<T>(c, p, y, x, w, bytes, t);
                if (w - x >= 8) T.Store8(d, x, r);
                else
                {
                    T.Store8(u, 0, r);
                    u[..((w - x) * T.Size)].CopyTo(d[(x * T.Size)..]);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Load16<T>((byte[] Buffer, int Offset) r, int x) where T : struct, IPix =>
        T.Size == 1 ? Vector256.WidenLower(Vector128.Create(r.Buffer.AsSpan(r.Offset + x, 16)).ToVector256()) : Vector256.Create(r.Buffer.AsSpan(r.Offset + 2 * x, 32)).AsUInt16();

    /// <summary>One frame of one side: adds the samples that are still similar.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Vector256<ushort> v, Vector256<ushort> c, Vector256<ushort> ta, Vector256<ushort> tb, ref Vector256<ushort> diff, ref Vector256<ushort> alive, ref Vector256<ushort> sum, ref Vector256<ushort> n)
    {
        var d = Vector256.Max(v, c) - Vector256.Min(v, c);
        diff += d;
        alive &= Vector256.Equals(Vector256.Min(d, ta), d) & Vector256.Equals(Vector256.Min(diff, tb), diff);
        sum += v & alive;
        n -= alive;
    }

    private void Sixteen<T>(int p, int x, bool serial, Span<byte> dst) where T : struct, IPix
    {
        var rows = _rows.AsSpan(0, _size);
        int mid = rows.Length / 2;
        Vector256<ushort> c = Load16<T>(rows[mid], x), ta = Vector256.Create((ushort)Math.Min(_ta[p], 65535)), tb = Vector256.Create((ushort)Math.Min(_tb[p], 65535));
        Vector256<ushort> alive = Vector256<ushort>.AllBitsSet, left = default, right = default, sum = c, n = Vector256<ushort>.One;
        if (serial)
        {
            for (int j = mid - 1; j >= 0 && alive != default; j--) Add(Load16<T>(rows[j], x), c, ta, tb, ref left, ref alive, ref sum, ref n);
            alive = Vector256<ushort>.AllBitsSet;
            for (int i = mid + 1; i < rows.Length && alive != default; i++) Add(Load16<T>(rows[i], x), c, ta, tb, ref right, ref alive, ref sum, ref n);
        }
        else
            for (int j = mid - 1, i = mid + 1; j >= 0 && i < rows.Length && alive != default; j--, i++)
            {
                Add(Load16<T>(rows[j], x), c, ta, tb, ref left, ref alive, ref sum, ref n);
                Add(Load16<T>(rows[i], x), c, ta, tb, ref right, ref alive, ref sum, ref n);
            }
        var (s0, s1) = Vector256.Widen(sum);
        var (n0, n1) = Vector256.Widen(n);
        var r = Vector256.Narrow(Quotient(s0.AsInt32(), n0.AsInt32()), Quotient(s1.AsInt32(), n1.AsInt32())).AsUInt16();
        if (T.Size == 2) r.AsByte().CopyTo(dst[(2 * x)..]);
        else Vector128.Narrow(r.GetLower(), r.GetUpper()).CopyTo(dst[x..]);
    }

    private static Vector256<int> Load<T>(ReadOnlySpan<byte> r, int x, int w, Span<byte> t) where T : struct, IPix
    {
        if (w - x >= 8) return T.Load8(r, x);
        r[(x * T.Size)..].CopyTo(t);
        return T.Load8(t, 0);
    }

    private static Vector256<int> Quotient(Vector256<int> sum, Vector256<int> n) => Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(sum + (n >>> 1)) / Vector256.ConvertToSingle(n));

    private Vector256<int> Parallel<T>(Vector256<int> c, int p, int y, int x, int w, int bytes, Span<byte> t) where T : struct, IPix
    {
        Vector256<int> ta = Vector256.Create(_ta[p]), tb = Vector256.Create(_tb[p]), alive = Vector256<int>.AllBitsSet, left = default, right = default, sum = c, n = Vector256<int>.One;
        for (int j = _mid - 1, i = _mid + 1; j >= 0; j--, i++)
        {
            var v = Load<T>(_q[j].Row(p, y, bytes), x, w, t);
            var d = Vector256.Abs(v - c);
            left += d;
            alive = Vector256.AndNot(alive, Vector256.GreaterThan(d, ta) | Vector256.GreaterThan(left, tb));
            sum += v & alive;
            n -= alive;
            v = Load<T>(_q[i].Row(p, y, bytes), x, w, t);
            d = Vector256.Abs(v - c);
            right += d;
            alive = Vector256.AndNot(alive, Vector256.GreaterThan(d, ta) | Vector256.GreaterThan(right, tb));
            sum += v & alive;
            n -= alive;
            if (alive == Vector256<int>.Zero) break;
        }
        return Quotient(sum, n);
    }

    private Vector256<int> Serial<T>(Vector256<int> c, int p, int y, int x, int w, int bytes, Span<byte> t) where T : struct, IPix
    {
        Vector256<int> ta = Vector256.Create(_ta[p]), tb = Vector256.Create(_tb[p]), sum = c, n = Vector256<int>.One;
        for (int dir = -1; dir <= 1; dir += 2)
        {
            var alive = Vector256<int>.AllBitsSet;
            var diff = Vector256<int>.Zero;
            for (int i = _mid + dir; (uint)i < (uint)_size; i += dir)
            {
                var v = Load<T>(_q[i].Row(p, y, bytes), x, w, t);
                var d = Vector256.Abs(v - c);
                diff += d;
                alive = Vector256.AndNot(alive, Vector256.GreaterThan(d, ta) | Vector256.GreaterThan(diff, tb));
                sum += v & alive;
                n -= alive;
                if (alive == Vector256<int>.Zero) break;
            }
        }
        return Quotient(sum, n);
    }

    private Vector256<int> Weighted<T>(Vector256<int> c, int p, int y, int x, int w, int bytes, Span<byte> t) where T : struct, IPix
    {
        Vector256<int> ta = Vector256.Create(_ta[p]), tb = Vector256.Create(_tb[p]), alive = Vector256<int>.AllBitsSet, left = default, right = default;
        Vector256<float> sum = Vector256.ConvertToSingle(c), n = Vector256<float>.One;
        var weights = _weights[p];
        for (int j = _mid - 1, i = _mid + 1; j >= 0; j--, i++)
        {
            var v = Load<T>(_q[j].Row(p, y, bytes), x, w, t);
            var d = Vector256.Abs(v - c);
            left += d;
            alive = Vector256.AndNot(alive, Vector256.GreaterThan(d, ta) | Vector256.GreaterThan(left, tb));
            sum += Vector256.ConvertToSingle(v) * weights[j] & alive.AsSingle();
            n += Vector256.Create(weights[j]) & alive.AsSingle();
            v = Load<T>(_q[i].Row(p, y, bytes), x, w, t);
            d = Vector256.Abs(v - c);
            right += d;
            alive = Vector256.AndNot(alive, Vector256.GreaterThan(d, ta) | Vector256.GreaterThan(right, tb));
            sum += Vector256.ConvertToSingle(v) * weights[i] & alive.AsSingle();
            n += Vector256.Create(weights[i]) & alive.AsSingle();
            if (alive == Vector256<int>.Zero) break;
        }
        return Vector256.ConvertToInt32Native(Vector256.Round(sum / n));
    }

    private Vector256<int> WeightedSerial<T>(Vector256<int> c, int p, int y, int x, int w, int bytes, Span<byte> t) where T : struct, IPix
    {
        Vector256<int> ta = Vector256.Create(_ta[p]), tb = Vector256.Create(_tb[p]);
        Vector256<float> sum = Vector256.ConvertToSingle(c), n = Vector256<float>.One;
        var weights = _weights[p];
        for (int dir = -1; dir <= 1; dir += 2)
        {
            var alive = Vector256<int>.AllBitsSet;
            var diff = Vector256<int>.Zero;
            for (int i = _mid + dir; (uint)i < (uint)_size; i += dir)
            {
                var v = Load<T>(_q[i].Row(p, y, bytes), x, w, t);
                var d = Vector256.Abs(v - c);
                diff += d;
                alive = Vector256.AndNot(alive, Vector256.GreaterThan(d, ta) | Vector256.GreaterThan(diff, tb));
                sum += Vector256.ConvertToSingle(v) * weights[i] & alive.AsSingle();
                n += Vector256.Create(weights[i]) & alive.AsSingle();
                if (alive == Vector256<int>.Zero) break;
            }
        }
        return Vector256.ConvertToInt32Native(Vector256.Round(sum / n));
    }

    public override void Dispose()
    {
        for (int i = 0; i < _count; i++) _q[i].Dispose();
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}
