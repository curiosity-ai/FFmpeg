// Port of libavfilter/vf_shuffleframes.c, vf_random.c, vf_freezeframes.c, vf_untile.c, vf_dejudder.c, vf_fsync.c, vf_ccrepack.c, ccfifo.c,
// vf_vfrdet.c, vf_deflicker.c, vf_photosensitivity.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTemporalMore()
    {
        Add("shuffleframes", static () => new ShuffleFramesFilter());
        Add("random", static () => new RandomFilter());
        Add("freezeframes", static () => new FreezeFramesFilter());
        Add("untile", static () => new UntileFilter());
        Add("dejudder", static () => new DejudderFilter());
        Add("fsync", static () => new FsyncFilter());
        Add("ccrepack", static () => new CcRepackFilter());
        Add("vfrdet", static () => new VfrDetFilter());
        Add("deflicker", static () => new DeflickerFilter());
        Add("photosensitivity", static () => new PhotosensitivityFilter());
        RegisterTemporalMix();
    }

    static partial void RegisterTemporalMix();
}

public sealed class ShuffleFramesFilter : VideoFilter
{
    private int[] _map = [];
    private Frame?[] _frames = [];
    private long[] _pts = [];
    private int _count;

    protected internal override void Init()
    {
        string s = Options.Str("mapping");
        int n = 1 + s.Count(static c => c is '|' or ' ');
        _map = new int[n];
        var items = s.Split(['|', ' '], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < n; i++)
        {
            if (i >= items.Length || FilterUtil.ScanInt(items[i]) is not { } v) throw Invalid("Invalid mapping.");
            if (v < -1 || v >= n) throw Invalid($"Index {v} out of range: [-1, {n - 1}].");
            _map[i] = v;
        }
        (_frames, _pts) = (new Frame?[n], new long[n]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _frames[_count] = f;
        _pts[_count++] = f.Pts;
        if (_count < _map.Length) return;
        for (int i = 0; i < _map.Length; i++)
        {
            if (_map[i] < 0) continue;
            var o = Clone(_frames[_map[i]]!);
            o.Pts = _pts[i];
            Send(0, o);
        }
        _count = 0;
        for (int i = 0; i < _frames.Length; i++)
        {
            Graph.Recycle(_frames[i]!);
            _frames[i] = null;
        }
    }

    public override void Dispose()
    {
        foreach (var f in _frames) f?.Dispose();
    }
}

public sealed class RandomFilter : VideoFilter
{
    private Lfg _lfg = null!;
    private Frame?[] _frames = [];
    private long[] _pts = [], _duration = [];
    private int _filled, _count;

    protected internal override void Init()
    {
        long seed = Options.L("seed");
        _lfg = new(seed < 0 ? (uint)Random.Shared.Next() : (uint)seed);
        _count = Options.I("frames");
        (_frames, _pts, _duration) = (new Frame?[_count], new long[_count], new long[_count]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_filled < _count)
        {
            _frames[_filled] = f;
            _duration[_filled] = f.Duration;
            _pts[_filled++] = f.Pts;
            return;
        }
        int i = (int)(_lfg.Next() % (uint)_count);
        var o = _frames[i]!;
        (o.Pts, o.Duration) = (_pts[0], _duration[0]);
        _pts.AsSpan(1).CopyTo(_pts);
        _duration.AsSpan(1).CopyTo(_duration);
        _frames[i] = f;
        (_pts[^1], _duration[^1]) = (f.Pts, f.Duration);
        Send(0, o);
    }

    protected override void OnEof(int pad, long pts)
    {
        for (int i = _count - 1, k = 0; i >= 0; i--)
        {
            if (_frames[i] is not { } o) continue;
            _frames[i] = null;
            (o.Pts, o.Duration) = (_pts[k], _duration[k]);
            k++;
            Send(0, o);
        }
        base.OnEof(pad, pts);
    }

    public override void Dispose()
    {
        foreach (var f in _frames) f?.Dispose();
    }
}

public sealed class FreezeFramesFilter : QueueFilter
{
    private long _first, _last, _replace, _seen0, _seen1;
    private Frame? _frame;

    protected internal override void Init()
    {
        SetInputs(2);
        (_first, _last, _replace) = (Options.L("first"), Options.L("last"), Options.L("replace"));
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (In.Width != Inputs[1]!.Width || In.Height != Inputs[1]!.Height) throw Invalid("Input frame sizes do not match.");
    }

    private bool Drop => _seen0 >= _first && _seen0 <= _last;

    protected override bool Step()
    {
        if ((!Drop || _frame is not null) && HasFrame(0))
        {
            bool drop = Drop;
            var f = Take(0);
            _seen0++;
            if (drop)
            {
                long pts = f.Pts;
                Graph.Recycle(f);
                f = Clone(_frame!);
                f.Pts = pts;
            }
            Send(0, f);
            return true;
        }
        if (HasFrame(1))
        {
            var f = Take(1);
            if (_seen1++ == _replace)
            {
                _frame?.Dispose();
                _frame = f;
            }
            else Graph.Recycle(f);
            return true;
        }
        for (int i = 0; i < 2; i++)
            if (Ended(i))
            {
                SendEof(0, Rescale(EndPts(i), Inputs[i]!.TimeBase, Out.TimeBase));
                return false;
            }
        return false;
    }

    protected override bool Wants(int pad) => pad == 0 ? !Drop || _frame is not null : _frame is null;

    public override void Dispose()
    {
        _frame?.Dispose();
        base.Dispose();
    }
}

public sealed class UntileFilter : VideoFilter
{
    private int _w, _h;
    private long _dpts;
    private readonly int[] _step = new int[4];

    protected internal override void Init()
    {
        (_w, _h) = Options.Size("layout");
        if (_w <= 0 || _h <= 0 || _w > uint.MaxValue / _h) throw Invalid($"Tile size {_w}x{_h} is insane.");
    }

    protected internal override void QueryFormats() =>
        SetFormats(FormatLists.Where(static d => (d.Flags & PixFmtFlags.Bitstream) == 0 && (d.Has(PixFmtFlags.Planar) || d.Log2ChromaW == 0 && d.Log2ChromaH == 0)));

    protected internal override void ConfigureOutput(Link o)
    {
        var d = In.Desc;
        if (In.Width % (_w << d.Log2ChromaW) != 0 || In.Height % (_h << d.Log2ChromaH) != 0) throw Invalid($"Input resolution {In.Width}x{In.Height} not multiple of layout {_w}x{_h}.");
        (o.Width, o.Height) = (In.Width / _w, In.Height / _h);
        int n = _w * _h;
        o.FrameRate = In.FrameRate * new Rational(n, 1);
        var dt = o.FrameRate.Num != 0 ? o.FrameRate.Invert() : In.TimeBase * new Rational(1, n);
        o.TimeBase = FilterUtil.Gcd(In.TimeBase, dt);
        _dpts = MathUtil.RescaleQ(1, dt, o.TimeBase);
        FilterUtil.MaxPixelSteps(d, _step);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        long pts = Rescale(f.Pts, In.TimeBase, Out.TimeBase);
        var d = In.Desc;
        for (int i = 0; i < _w * _h; i++)
        {
            var o = Clone(f);
            int x = Out.Width * (i % _w), y = Out.Height * (i / _w);
            (o.Width, o.Height) = (Out.Width, Out.Height);
            for (int p = 0; p < o.PlaneCount; p++)
            {
                if (p > 0 && d.Has(PixFmtFlags.Palette)) break;
                bool c = p is 1 or 2;
                o.Planes[p].Offset += (c ? y >> d.Log2ChromaH : y) * o.Planes[p].Stride + (c ? x >> d.Log2ChromaW : x) * _step[p];
            }
            o.Pts = pts;
            pts += _dpts;
            Send(0, o);
        }
        Graph.Recycle(f);
    }
}

public sealed class DejudderFilter : VideoFilter
{
    private long[] _ring = [];
    private int _i1, _i2 = 1, _i3 = 2, _i4 = 3, _start, _cycle;
    private long _newPts;

    protected internal override void Init()
    {
        _cycle = Options.I("cycle");
        _ring = new long[_cycle + 2];
        _start = _cycle + 2;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        o.TimeBase = In.TimeBase * new Rational(1, 2 * _cycle);
        o.FrameRate = In.FrameRate * new Rational(2 * _cycle, 1);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        long next = f.Pts;
        if (next != FFConst.NoPts)
        {
            if (_start != 0)
            {
                _start--;
                _newPts = next * 2 * _cycle;
            }
            else
            {
                if (next < _ring[_i2])
                {
                    long offset = next + _ring[_i3] - _ring[_i4] - _ring[_i1];
                    foreach (ref long v in _ring.AsSpan()) v += offset;
                }
                _newPts += (_cycle - 1) * (_ring[_i3] - _ring[_i1]) + (_cycle + 1) * (next - _ring[_i4]);
            }
            _ring[_i2] = next;
            (_i1, _i2, _i3, _i4) = (_i2, _i3, _i4, (_i4 + 1) % (_cycle + 2));
            f.Pts = _newPts;
        }
        Send(0, f);
    }
}

public sealed class FsyncFilter : VideoFilter
{
    private string _map = "";
    private int _at;

    protected internal override void Init()
    {
        try { _map = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Options.Str("file"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { throw Invalid($"fsync: cannot read '{Options.Str("file")}'"); }
    }

    private bool Line(out long input, out long output, out Rational tb, out int next)
    {
        while (_at < _map.Length && _map[_at] == '\n') _at++;
        (input, output, tb, next) = (0, 0, default, _at);
        int zero = _map.IndexOf('\0', _at);
        if ((zero < 0 ? _map.Length : zero) - _at < 3) return false;
        while (next < _map.Length && _map[next] is not ('\n' or '\0')) next++;
        var s = _map.AsSpan(_at, next - _at);
        if (!FilterUtil.ScanLong(ref s, out input) || !FilterUtil.ScanLong(ref s, out output) || !FilterUtil.ScanLong(ref s, out long num) || s.IsEmpty || s[0] != '/') throw SharpFFException.InvalidData("Unexpected format found in map file");
        s = s[1..];
        if (!FilterUtil.ScanLong(ref s, out long den)) throw SharpFFException.InvalidData("Unexpected format found in map file");
        tb = new((int)num, (int)den);
        return true;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (!Line(out _, out _, out var tb, out _)) throw SharpFFException.InvalidData("Unexpected format found in map file");
        if (tb.Num <= 0 || tb.Den <= 0) throw Invalid("invalid time base in map file");
        o.FrameRate = new(1, 0);
        o.TimeBase = tb;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        while (Line(out long input, out long output, out var tb, out int next) && f.Pts >= input)
        {
            var o = Clone(f);
            (o.Pts, o.TimeBase) = (output, tb);
            _at = next;
            Send(0, o);
            if (AllOutputsDone) break;
        }
        Graph.Recycle(f);
    }
}

/// <summary>CCFifo: spreads closed caption bytes evenly over the frames of a stream.</summary>
internal sealed class CaptionFifo(Rational rate)
{
    private const int A53Cc = 1, Limit = 6000;
    private static readonly (int Num, int Den, int Count, int Num608)[] s_rates = [(15, 1, 40, 4), (24, 1, 25, 3), (24000, 1001, 25, 3), (30, 1, 20, 2), (30000, 1001, 20, 2), (60, 1, 10, 1), (60000, 1001, 10, 1)];
    private readonly (int Num, int Den, int Count, int Num608) _r = Array.Find(s_rates, r => r.Num == rate.Num && r.Den == rate.Den);
    private readonly Queue<(byte, byte, byte)> _q608 = new(), _q708 = new();
    private bool _detected;

    public void Extract(Frame f)
    {
        if (_r.Count == 0 || f.SideData?.Find(static s => s.Type == A53Cc) is not { } sd) return;
        _detected = true;
        var d = sd.Data;
        for (int i = 0; i + 3 <= d.Length; i += 3)
        {
            var e = (d[i], d[i + 1], d[i + 2]);
            if ((d[i] & 3) < 2) { if (_q608.Count < Limit) _q608.Enqueue(e); }
            else if ((d[i] & 4) != 0 && _q708.Count < Limit) _q708.Enqueue(e);
        }
        f.SideData!.RemoveAll(static s => s.Type == A53Cc);
    }

    public void Inject(Frame f)
    {
        if (_r.Count == 0 || !_detected) return;
        var d = new byte[_r.Count * 3];
        int n608 = Math.Min(_r.Num608, _q608.Count);
        for (int i = 0; i < _r.Count; i++)
            (d[3 * i], d[3 * i + 1], d[3 * i + 2]) = i < n608 ? _q608.Dequeue() : _q708.Count > 0 ? _q708.Dequeue() : ((byte)0xfa, (byte)0, (byte)0);
        (f.SideData ??= []).Add(new(A53Cc, d));
    }
}

public sealed class CcRepackFilter : VideoFilter
{
    private CaptionFifo _fifo = null!;
    protected internal override void ConfigureInput(Link l) => _fifo = new(l.FrameRate);

    protected override void OnFrame(int pad, Frame f)
    {
        _fifo.Extract(f);
        _fifo.Inject(f);
        Send(0, f);
    }
}

public sealed class VfrDetFilter : VideoFilter
{
    private long _prev = FFConst.NoPts, _delta = FFConst.NoPts, _min = long.MaxValue, _max = long.MinValue, _avg, _vfr, _cfr;

    protected override void OnFrame(int pad, Frame f)
    {
        if (_prev != FFConst.NoPts)
        {
            long d = f.Pts - _prev;
            if (_delta == FFConst.NoPts) _delta = _min = _max = d;
            if (_delta != d)
            {
                _vfr++;
                _delta = d;
                (_min, _max) = (Math.Min(d, _min), Math.Max(d, _max));
                _avg += d;
            }
            else _cfr++;
        }
        _prev = f.Pts;
        Send(0, f);
    }

    public override void Dispose()
    {
        if (!WantInfo) return;
        string s = $"VFR:{CFloat(_vfr / (float)(_vfr + _cfr))} ({_vfr}/{_cfr})";
        if (_vfr != 0) s += $" min: {_min} max: {_max} avg: {_avg / _vfr}";
        Info(s);
    }
}

public sealed class DeflickerFilter : VideoFilter
{
    private int _size, _available;
    private float[] _lum = [], _sorted = [];
    private int[] _hist = [];
    private readonly Queue<Frame> _queue = new();
    private bool _eof;

    protected internal override void ConfigureInput(Link l)
    {
        _size = Options.I("size");
        (_lum, _sorted, _hist) = (new float[_size], new float[_size], new int[1 << Depth]);
    }

    private float Luminance(Frame f)
    {
        Array.Clear(_hist);
        int w = In.Width;
        for (int y = 0; y < In.Height; y++)
        {
            if (Depth == 8) foreach (byte b in f.Row(0, y, w)) _hist[b]++;
            else
            {
                var r = f.Row(0, y, 2 * w);
                for (int x = 0; x < w; x++) _hist[Math.Min(U16.Get(r, x), _hist.Length - 1)]++;
            }
        }
        long sum = 0;
        for (int i = 0; i < _hist.Length; i++) sum += (long)_hist[i] * i;
        return 1.0f * sum / (In.Height * w);
    }

    private float Factor()
    {
        var l = _lum.AsSpan();
        float f = 0;
        int n = _size;
        switch (Options.I("mode"))
        {
            case 0:
                foreach (float v in l) f += v;
                f /= n;
                break;
            case 1:
                double sum = 0;
                int i = 0;
                for (; i < n && l[i] != 0; i++) sum += Math.Log(l[i]);
                f = i < n ? 0 : (float)Math.Exp(sum / n);
                break;
            case 2:
                foreach (float v in l) f += 1.0f / v;
                f = n / f;
                break;
            case 3:
                foreach (float v in l) f += v * v;
                f /= n;
                f = MathF.Sqrt(f);
                break;
            case 4:
                foreach (float v in l) f += v * v * v;
                f /= n;
                f = MathF.Cbrt(f);
                break;
            case 5:
                double min = Math.Pow(2.2250738585072014e-308, 0.5 / n), s = 0;
                float max = 0;
                foreach (float v in l) max = Math.Max(max, v);
                if (max > 0)
                    foreach (float v in l)
                    {
                        double ratio = v / max;
                        if (ratio > min) s += Math.Pow(ratio, n);
                    }
                f = (float)(max * Math.Pow(s / n, 1.0 / n));
                break;
            default:
                l.CopyTo(_sorted);
                Array.Sort(_sorted);
                f = _sorted[n >> 1];
                break;
        }
        return f / l[0];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_queue.Count < _size && !_eof)
        {
            _lum[_available++] = Luminance(f);
            _queue.Enqueue(f);
            return;
        }
        var s = _queue.Peek();
        var o = NewLike(s);
        float k = _lum[0] > 0 ? Factor() : 1;
        bool bypass = Options.B("bypass");
        int depth = Depth, planes = In.Desc.NbComponents;
        if (!bypass)
        {
            float c = Math.Clamp(k, 0f, (1 << depth) - 1);
            for (int y = 0; y < In.Height; y++)
            {
                if (depth == 8) Scale<U8>(s.Row(0, y, In.Width), o.Row(0, y, In.Width), c, 255);
                else Scale<U16>(s.Row(0, y, 2 * In.Width), o.Row(0, y, 2 * In.Width), c, (1 << depth) - 1);
            }
        }
        for (int p = bypass ? 0 : 1; p < planes; p++) CopyPlane(o, p, s, p, PlaneW(p) * (depth > 8 ? 2 : 1), PlaneH(p));
        Meta(o, "lavfi.deflicker.luminance", CFloat(_lum[0]));
        Meta(o, "lavfi.deflicker.new_luminance", CFloat(_lum[0] * k));
        Meta(o, "lavfi.deflicker.relative_change", CFloat(k - 1.0f));
        Graph.Recycle(_queue.Dequeue());
        _lum.AsSpan(1).CopyTo(_lum);
        _lum[_available - 1] = Luminance(f);
        _queue.Enqueue(f);
        Send(0, o);
    }

    private static void Scale<T>(ReadOnlySpan<byte> s, Span<byte> d, float f, int max) where T : struct, IPix
    {
        int n = d.Length / T.Size, x = 0;
        for (; x <= n - 8; x += 8) T.Store8(d, x, Vector256.Min(Vector256.ConvertToInt32Native(Vector256.Min(Vector256.ConvertToSingle(T.Load8(s, x)) * f, Vector256.Create((float)max))), Vector256.Create(max)));
        for (; x < n; x++) T.Put(d, x, (int)Math.Min(T.Get(s, x) * f, max));
    }

    protected override void OnEof(int pad, long pts)
    {
        while (_available > 0)
        {
            // the last frame that was received, as long as the queue is full
            Frame? last = null;
            int i = 0;
            foreach (var q in _queue) if (i++ == _available - 1) last = q;
            var f = Clone(last!);
            if (!_eof) for (int k = _available; k < _size; k++) _lum[k] = _lum[_available - 1];
            _eof = true;
            OnFrame(pad, f);
            _available--;
        }
        base.OnEof(pad, pts);
    }

    public override void Dispose()
    {
        while (_queue.TryDequeue(out var f)) f.Dispose();
    }
}

public sealed class PhotosensitivityFilter : VideoFilter
{
    private int[] _history = [];
    private int _pos, _count, _threshold, _frames, _skip;
    private readonly int[] _last = new int[8 * 8 * 3], _cur = new int[8 * 8 * 3];
    private Frame? _lastFrame;

    protected internal override void ConfigureInput(Link l)
    {
        (_frames, _skip) = (Options.I("frames"), Options.I("skip"));
        _history = new int[_frames];
        _threshold = ToInt32(8 * 8 * 4 * 256 * Options.F("threshold") / 128);
    }

    private int Convert(Frame f)
    {
        int w = f.Width, h = f.Height, skip = _skip, bad = 0;
        for (int gy = 0; gy < 8; gy++)
            for (int gx = 0; gx < 8; gx++)
            {
                int x0 = w * gx / 8, x1 = w * (gx + 1) / 8, y0 = h * gy / 8, y1 = h * (gy + 1) / 8, a = 0, b = 0, c = 0;
                for (int y = y0; y < y1; y += skip)
                {
                    var r = f.Row(0, y, 3 * w);
                    for (int x = x0; x < x1; x += skip)
                    {
                        var p = r.Slice(3 * x, 3);
                        a += p[0];
                        b += p[1];
                        c += p[2];
                    }
                }
                int area = (x1 - x0 + skip - 1) / skip * ((y1 - y0 + skip - 1) / skip);
                if (area != 0) (a, b, c) = (a / area, b / area, c / area);
                var g = _cur.AsSpan((gy * 8 + gx) * 3, 3);
                (g[0], g[1], g[2]) = ((byte)a, (byte)b, (byte)c);
            }
        for (int i = 0; i < _cur.Length; i++) bad += Math.Abs(_cur[i] - _last[i]);
        return bad;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int current = 0, threshold = int.MaxValue;
        if (_count != 0)
        {
            int start = _frames + _pos - _count;
            for (int i = 1; i < _count; i++) current += i * _history[(start + i) % _frames];
            current /= _count;
            threshold = _threshold * _count;
        }
        int bad = Convert(f), next = current + bad, fixedBad;
        float factor = 1;
        if (next < threshold || _lastFrame is null || Options.B("bypass"))
        {
            if (_lastFrame is not null) Graph.Recycle(_lastFrame);
            _lastFrame = f;
            _cur.CopyTo(_last, 0);
            fixedBad = next;
        }
        else
        {
            factor = (float)(threshold - current) / (next - current) * Options.F("blend");
            if (factor <= 0) (bad, fixedBad) = (0, current);
            else
            {
                MakeWritable(_lastFrame);
                int s = (ushort)(int)(factor * 0x100), t = (ushort)(0x100 - s);
                for (int y = 0; y < f.Height; y++)
                {
                    Span<byte> d = _lastFrame.Row(0, y, 3 * f.Width), a = f.Row(0, y, 3 * f.Width);
                    int x = 0;
                    for (; x <= d.Length - 8; x += 8) U8.Store8(d, x, U8.Load8(d, x) * t + U8.Load8(a, x) * s >> 8 & Vector256.Create(255));
                    for (; x < d.Length; x++) d[x] = (byte)(d[x] * t + a[x] * s >> 8);
                }
                bad = Convert(_lastFrame);
                fixedBad = current + bad;
                _cur.CopyTo(_last, 0);
            }
        }
        _history[_pos] = bad;
        _pos = (_pos + 1) % _frames;
        if (_count < _frames) _count++;
        var o = NewLike(f);
        Meta(o, "lavfi.photosensitivity.badness", CFloat((float)next / threshold));
        Meta(o, "lavfi.photosensitivity.fixed-badness", CFloat((float)fixedBad / threshold));
        Meta(o, "lavfi.photosensitivity.frame-badness", CFloat((float)bad / threshold));
        Meta(o, "lavfi.photosensitivity.factor", CFloat(factor));
        CopyPlane(o, 0, _lastFrame, 0, 3 * f.Width, f.Height);
        if (!ReferenceEquals(f, _lastFrame)) Graph.Recycle(f);
        Send(0, o);
    }

    public override void Dispose() => _lastFrame?.Dispose();
}
