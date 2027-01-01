// Port of libavfilter/vf_xfade.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class XFadeFilter : VideoFilter
{
    private enum T
    {
        Custom = -1, Fade, WipeLeft, WipeRight, WipeUp, WipeDown, SlideLeft, SlideRight, SlideUp, SlideDown, CircleCrop, RectCrop, Distance, FadeBlack, FadeWhite, Radial, SmoothLeft, SmoothRight, SmoothUp,
        SmoothDown, CircleOpen, CircleClose, VertOpen, VertClose, HorzOpen, HorzClose, Dissolve, Pixelize, DiagTl, DiagTr, DiagBl, DiagBr, HlSlice, HrSlice, VuSlice, VdSlice, HBlur, FadeGrays, WipeTl,
        WipeTr, WipeBl, WipeBr, SqueezeH, SqueezeV, ZoomIn, FadeFast, FadeSlow, HlWind, HrWind, VuWind, VdWind, CoverLeft, CoverRight, CoverUp, CoverDown, RevealLeft, RevealRight, RevealUp, RevealDown,
    }

    private readonly Queue<Frame>[] _queue = [new(), new()];
    private readonly bool[] _ended = new bool[2];
    private readonly long[] _endPts = new long[2];
    private T _t;
    private long _pts, _start = FFConst.NoPts, _offset = FFConst.NoPts, _firstEof, _framePts, _duration;
    private bool _firstDone, _busy;
    private int _max;
    private readonly int[] _black = new int[4], _white = new int[4];
    private float[] _w = [];
    private int[] _index = [];
    private Expr? _expr;
    private Frame? _a, _b;

    protected internal override void Init()
    {
        InputTypes = [MediaType.Video, MediaType.Video];
        _t = (T)Options.I("transition");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        Link a = Inputs[0]!, b = Inputs[1]!;
        if (a.Width != b.Width || a.Height != b.Height) throw Invalid($"First input link main parameters (size {a.Width}x{a.Height}) do not match the corresponding second input link xfade parameters (size {b.Width}x{b.Height})");
        if (a.TimeBase != b.TimeBase) throw Invalid($"First input link main timebase ({a.TimeBase}) do not match the corresponding second input link xfade timebase ({b.TimeBase})");
        if (a.FrameRate.Num == 0 || a.FrameRate.Den == 0) throw Invalid("The inputs needs to be a constant frame rate");
        if (a.FrameRate != b.FrameRate) throw Invalid($"First input link main frame rate ({a.FrameRate}) do not match the corresponding second input link xfade frame rate ({b.FrameRate})");
        bool rgb = a.Desc.Has(PixFmtFlags.Rgb);
        _max = (1 << Depth) - 1;
        _black[1] = _black[2] = rgb ? 0 : _max / 2;
        _black[3] = _white[0] = _white[3] = _max;
        _white[1] = _white[2] = rgb ? _max : _max / 2;
        _framePts = MathUtil.RescaleQ(1, new(a.FrameRate.Den, a.FrameRate.Num), o.TimeBase);
        _duration = MathUtil.RescaleQ(Options.L("duration"), new(1, 1000000), o.TimeBase);
        if (_duration == 0) _duration = 1;
        _w = new float[o.Width];
        _index = new int[o.Width];
        if (_t != T.Custom) return;
        var f = new (string, Func<double, double, double>)[8];
        for (int i = 0; i < 8; i++)
        {
            int p = Math.Min(i & 3, a.Desc.PlaneCount - 1);
            bool second = i >= 4;
            f[i] = ($"{(second ? 'b' : 'a')}{i & 3}", (x, y) => Pixel((second ? _b : _a)!, p, x, y));
        }
        _expr = Expr.Parse(Options.Get("expr") ?? throw Invalid("custom transition without expression"), ["X", "Y", "W", "H", "A", "B", "PLANE", "P"], null, f);
    }

    private double Pixel(Frame f, int p, double x, double y)
    {
        int xi = (int)(x > 0 ? Math.Min(x, f.Width - 1) : 0), yi = (int)(y > 0 ? Math.Min(y, f.Height - 1) : 0);
        return Depth > 8 ? U16.Get(f.Row(p, yi, f.Width * 2), xi) : f.Row(p, yi, f.Width)[xi];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (pad == 0 && _firstDone) { Graph.Recycle(f); return; }
        _queue[pad].Enqueue(f);
        Activate();
    }

    protected override void OnEof(int pad, long pts)
    {
        (_ended[pad], _endPts[pad]) = (true, pts);
        Activate();
    }

    protected internal override bool Request()
    {
        int want = _firstDone || (_queue[0].Count > 0 && _start != FFConst.NoPts) ? 1 : 0;
        return Inputs[want] is { Eof: false, Closed: false } l && l.Src.Request();
    }

    private void Activate()
    {
        if (_busy) return;
        _busy = true;
        while (!Out.Eof && Step()) { }
        _busy = false;
    }

    private bool Step()
    {
        Queue<Frame> qa = _queue[0], qb = _queue[1];
        if (_firstDone)
        {
            if (qb.TryDequeue(out var f))
            {
                if (_offset == FFConst.NoPts) _offset = _firstEof - f.Pts;
                f.Pts += _offset;
                Send(0, f);
                return true;
            }
            if (!_ended[1]) return false;
            if (_offset == FFConst.NoPts) _offset = _firstEof - _endPts[1];
            SendEof(0, _endPts[1] + _offset);
            return false;
        }
        if (qa.TryPeek(out var first))
        {
            _pts = first.Pts;
            if (_start == FFConst.NoPts) _start = _pts + MathUtil.RescaleQ(Options.L("offset"), new(1, 1000000), In.TimeBase);
            if (_start > _pts) { Send(0, qa.Dequeue()); return true; }
            if (qb.TryDequeue(out var b))
            {
                var a = qa.Dequeue();
                if (_offset == FFConst.NoPts) _offset = _pts - b.Pts;
                bool last = _pts - _start > _duration;
                var o = Mix(a, b);
                Graph.Recycle(a);
                Graph.Recycle(b);
                if (last)
                {
                    _firstDone = true;
                    while (qa.TryDequeue(out var f)) Graph.Recycle(f);
                    CloseInput(0);
                }
                Send(0, o);
                return true;
            }
            if (_ended[1]) SendEof(0, _pts);
            return false;
        }
        if (!_ended[0]) return false;
        if (_start != FFConst.NoPts) _firstEof = _endPts[0] > _pts ? _endPts[0] : _pts + Math.Max(_framePts, 1);
        return _firstDone = true;
    }

    private Frame Mix(Frame a, Frame b)
    {
        float progress = Math.Clamp(1f - (float)(_pts - _start) / _duration, 0f, 1f);
        var o = NewLike(a);
        if (Depth <= 8) Transition<U8>(a, b, o, progress);
        else Transition<U16>(a, b, o, progress);
        o.Pts = _pts;
        return o;
    }

    private static float Mix(float a, float b, float m) => a * m + b * (1f - m);
    private static float Fract(float a) => a - MathF.Floor(a);
    /// <summary>av_clipf, which turns not a number into the lower limit (pictures of 1x1).</summary>
    private static float Clip(float v) => float.IsNaN(v) ? 0f : Math.Clamp(v, 0f, 1f);
    private static float Smooth(float e0, float e1, float x)
    {
        float t = Clip((x - e0) / (e1 - e0));
        return t * t * (3f - 2f * t);
    }
    private static float Smooth01(float x)
    {
        float t = Clip(x);
        return t * t * (3f - 2f * t);
    }
    private static float Rand(int x, int y)
    {
        float r = MathF.Sin(x * 12.9898f + y * 78.233f) * 43758.545f;
        return r - MathF.Floor(r);
    }
    private static float Hypot(float x, float y) => (float)Math.Sqrt((double)x * x + (double)y * y);

    private static void MixRow<P>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, ReadOnlySpan<float> m) where P : struct, IPix
    {
        int x = 0;
        for (; x <= m.Length - 8; x += 8)
        {
            var w = Vector256.Create(m.Slice(x, 8));
            P.Store8(d, x, Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(P.Load8(a, x)) * w + Vector256.ConvertToSingle(P.Load8(b, x)) * (Vector256<float>.One - w)));
        }
        for (; x < m.Length; x++) P.Put(d, x, (int)Mix(P.Get(a, x), P.Get(b, x), m[x]));
    }

    /// <summary>a before the cut, b from there.</summary>
    private static void Split<P>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int cut) where P : struct, IPix
    {
        cut = Math.Clamp(cut * P.Size, 0, d.Length);
        a[..cut].CopyTo(d);
        b[cut..d.Length].CopyTo(d[cut..]);
    }

    private void Transition<P>(Frame a, Frame b, Frame o, float progress) where P : struct, IPix
    {
        int w = o.Width, h = o.Height, n = w * P.Size, planes = In.Desc.PlaneCount;
        float inv = 1f - progress;
        switch (_t)
        {
            case T.WipeLeft: Wipe(b, a, (int)(w * progress), h, false, true); break;
            case T.WipeRight: Wipe(a, b, (int)(w * inv), h, false, true); break;
            case T.WipeUp: Wipe(b, a, 0, (int)(h * progress), true, false); break;
            case T.WipeDown: Wipe(a, b, 0, (int)(h * inv), true, false); break;
            case T.WipeTl: Wipe(b, a, (int)(w * progress), (int)(h * progress), true, true); break;
            case T.WipeTr: Corner((int)(w * inv), (int)(h * progress), true, false); break;
            case T.WipeBl: Corner((int)(w * progress), (int)(h * inv), false, true); break;
            case T.WipeBr: Corner((int)(w * inv), (int)(h * inv), false, false); break;
            case T.SlideLeft: Horizontal((int)(-progress * w), true, true); break;
            case T.SlideRight: Horizontal((int)(progress * w), true, true); break;
            case T.CoverLeft: Horizontal((int)(-progress * w), false, true); break;
            case T.CoverRight: Horizontal((int)(progress * w), false, true); break;
            case T.RevealLeft: Horizontal((int)(-progress * w), true, false); break;
            case T.RevealRight: Horizontal((int)(progress * w), true, false); break;
            case T.SlideUp: Vertical((int)(-progress * h), true, true); break;
            case T.SlideDown: Vertical((int)(progress * h), true, true); break;
            case T.CoverUp: Vertical((int)(-progress * h), false, true); break;
            case T.CoverDown: Vertical((int)(progress * h), false, true); break;
            case T.RevealUp: Vertical((int)(-progress * h), true, false); break;
            case T.RevealDown: Vertical((int)(progress * h), true, false); break;
            case T.CircleCrop:
            {
                float z = MathF.Pow(2f * MathF.Abs(progress - 0.5f), 3f) * Hypot(w / 2, h / 2);
                for (int y = 0; y < h; y++)
                {
                    // distances grow from the centre outwards
                    int l = w / 2, r = w / 2;
                    while (l > 0 && !(z < Hypot(l - 1 - w / 2, y - h / 2))) l--;
                    while (r < w && !(z < Hypot(r - w / 2, y - h / 2))) r++;
                    Inside(y, l, r);
                }
                break;
            }
            case T.RectCrop:
            {
                int zh = (int)(MathF.Abs(progress - 0.5f) * h), zw = (int)(MathF.Abs(progress - 0.5f) * w);
                for (int y = 0; y < h; y++) if (Math.Abs(y - h / 2) < zh) Inside(y, Math.Max(w / 2 - zw + 1, 0), Math.Min(w / 2 + zw, w)); else Inside(y, 0, 0);
                break;
            }
            case T.Distance: Distance<P>(a, b, o, progress); break;
            case T.FadeBlack: FadeOver<P>(a, b, o, progress, _black); break;
            case T.FadeWhite: FadeOver<P>(a, b, o, progress, _white); break;
            case T.FadeGrays: FadeGrays<P>(a, b, o, progress); break;
            case T.FadeFast: FadeCurve<P>(a, b, o, progress, true); break;
            case T.FadeSlow: FadeCurve<P>(a, b, o, progress, false); break;
            case T.Dissolve:
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++) _index[x] = Rand(x, y) * 2f + progress * 2f - 1.5f >= 0.5f ? 1 : 0;
                    for (int p = 0; p < planes; p++)
                    {
                        ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                        var d = o.Row(p, y, n);
                        for (int x = 0; x < w; x++) P.Put(d, x, _index[x] != 0 ? P.Get(sa, x) : P.Get(sb, x));
                    }
                }
                break;
            case T.Pixelize:
            {
                float dist = MathF.Ceiling(Math.Min(progress, inv) * 50f) / 50f, sq = 2f * dist * Math.Min(w, h) / 20f;
                for (int x = 0; x < w; x++) _index[x] = dist > 0f ? (int)Math.Min((MathF.Floor(x / sq) + .5f) * sq, w - 1) : x;
                for (int y = 0; y < h; y++)
                {
                    int sy = dist > 0f ? (int)Math.Min((MathF.Floor(y / sq) + .5f) * sq, h - 1) : y;
                    for (int p = 0; p < planes; p++)
                    {
                        ReadOnlySpan<byte> sa = a.Row(p, sy, n), sb = b.Row(p, sy, n);
                        var d = o.Row(p, y, n);
                        for (int x = 0; x < w; x++) P.Put(d, x, (int)Mix(P.Get(sa, _index[x]), P.Get(sb, _index[x]), progress));
                    }
                }
                break;
            }
            case T.HBlur: HBlur<P>(a, b, o, progress); break;
            case T.SqueezeH:
                for (int y = 0; y < h; y++)
                {
                    float z = progress > 0f ? .5f + (y / (float)h - .5f) / progress : -1f;
                    bool outside = z < 0f || z > 1f;
                    int yy = outside ? y : (int)MathF.Round(z * (h - 1f), MidpointRounding.ToEven);
                    for (int p = 0; p < planes; p++) (outside ? b : a).Row(p, yy, n).CopyTo(o.Row(p, y, n));
                }
                break;
            case T.SqueezeV:
                for (int x = 0; x < w; x++)
                {
                    float z = progress > 0f ? .5f + (x / (float)w - .5f) / progress : -1f;
                    _index[x] = z < 0f || z > 1f ? -1 : (int)MathF.Round(z * (w - 1f), MidpointRounding.ToEven);
                }
                for (int p = 0; p < planes; p++)
                    for (int y = 0; y < h; y++)
                    {
                        ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                        var d = o.Row(p, y, n);
                        for (int x = 0; x < w; x++) P.Put(d, x, _index[x] < 0 ? P.Get(sb, x) : P.Get(sa, _index[x]));
                    }
                break;
            case T.ZoomIn:
            {
                float zf = Smooth(0.5f, 1f, progress), m = Smooth(0f, 0.5f, progress);
                for (int x = 0; x < w; x++) _index[x] = (int)MathF.Ceiling((0.5f + (x / (float)w - 0.5f) * zf) * ((float)w - 1));
                for (int p = 0; p < planes; p++)
                    for (int y = 0; y < h; y++)
                    {
                        ReadOnlySpan<byte> sa = a.Row(p, (int)MathF.Ceiling((0.5f + (y / (float)h - 0.5f) * zf) * ((float)h - 1)), n), sb = b.Row(p, y, n);
                        var d = o.Row(p, y, n);
                        for (int x = 0; x < w; x++) P.Put(d, x, (int)Mix(P.Get(sa, _index[x]), P.Get(sb, x), m));
                    }
                break;
            }
            case T.Custom: Custom<P>(a, b, o, progress); break;
            default: Weighted<P>(a, b, o, progress); break;
        }

        // first where the coordinate is beyond the limits, second elsewhere
        void Wipe(Frame beyond, Frame within, int zx, int zy, bool byRow, bool byColumn)
        {
            for (int p = 0; p < planes; p++)
                for (int y = 0; y < h; y++)
                {
                    var d = o.Row(p, y, n);
                    if (byRow && y > zy) beyond.Row(p, y, n).CopyTo(d);
                    else if (!byColumn) within.Row(p, y, n).CopyTo(d);
                    else Split<P>(within.Row(p, y, n), beyond.Row(p, y, n), d, zx + 1);
                }
        }

        // the first picture in one corner, the second elsewhere
        void Corner(int zx, int zy, bool top, bool left)
        {
            for (int p = 0; p < planes; p++)
                for (int y = 0; y < h; y++)
                {
                    var d = o.Row(p, y, n);
                    if (y <= zy != top) b.Row(p, y, n).CopyTo(d);
                    else if (left) Split<P>(a.Row(p, y, n), b.Row(p, y, n), d, zx + 1);
                    else Split<P>(b.Row(p, y, n), a.Row(p, y, n), d, zx + 1);
                }
        }

        // b is visible at x + z inside the picture; each picture moves or stays
        void Horizontal(int z, bool moveA, bool moveB)
        {
            int size = P.Size, from = Math.Max(-z, 0) * size, to = Math.Min(w - z, w) * size, shift = z * size;
            for (int p = 0; p < planes; p++)
                for (int y = 0; y < h; y++)
                {
                    ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                    var d = o.Row(p, y, n);
                    sa.Slice(moveA && z < 0 ? n + shift : 0, from).CopyTo(d);
                    sb.Slice(moveB ? from + shift : from, to - from).CopyTo(d[from..]);
                    sa.Slice(moveA && z > 0 ? 0 : to, n - to).CopyTo(d[to..]);
                }
        }

        void Vertical(int z, bool moveA, bool moveB)
        {
            for (int p = 0; p < planes; p++)
                for (int y = 0; y < h; y++)
                {
                    int zy = z + y, wrapped = zy < 0 ? zy + h : zy >= h ? zy - h : zy;
                    bool second = zy >= 0 && zy < h;
                    (second ? b : a).Row(p, (second ? moveB : moveA) ? wrapped : y, n).CopyTo(o.Row(p, y, n));
                }
        }

        void Inside(int y, int l, int r)
        {
            var s = progress < 0.5f ? b : a;
            for (int p = 0; p < planes; p++)
            {
                var d = o.Row(p, y, n);
                if (r <= l) { Pix.Fill(d, _black[p], P.Size == 2); continue; }
                Pix.Fill(d[..(l * P.Size)], _black[p], P.Size == 2);
                s.Row(p, y, n)[(l * P.Size)..(r * P.Size)].CopyTo(d[(l * P.Size)..]);
                Pix.Fill(d[(r * P.Size)..], _black[p], P.Size == 2);
            }
        }
    }

    /// <summary>Transitions that mix with a weight by position.</summary>
    private void Weighted<P>(Frame a, Frame b, Frame o, float progress) where P : struct, IPix
    {
        int w = o.Width, h = o.Height, n = w * P.Size, cx = w / 2, cy = h / 2;
        float fw = w, fh = h, two = progress * 2f, z = Hypot(cx, cy), w2 = (float)(w / 2.0), h2 = (float)(h / 2.0);
        var m = _w.AsSpan(0, w);
        bool swap = _t is not (T.Fade or T.CircleOpen);
        for (int y = 0; y < h; y++)
        {
            switch (_t)
            {
                case T.Fade: if (y == 0) m.Fill(progress); break;
                case T.Radial: for (int x = 0; x < w; x++) m[x] = Smooth01((float)(MathF.Atan2(x - cx, y - cy) - (progress - 0.5f) * (Math.PI * 2.5f))); break;
                case T.SmoothLeft: if (y == 0) for (int x = 0; x < w; x++) m[x] = Smooth01(1f + x / fw - two); break;
                case T.SmoothRight: if (y == 0) for (int x = 0; x < w; x++) m[x] = Smooth01(1f + (fw - 1 - x) / fw - two); break;
                case T.SmoothUp: m.Fill(Smooth01(1f + y / fh - two)); break;
                case T.SmoothDown: m.Fill(Smooth01(1f + (fh - 1 - y) / fh - two)); break;
                case T.CircleOpen: { float p = (progress - 0.5f) * 3f; for (int x = 0; x < w; x++) m[x] = Smooth01(Hypot(x - cx, y - cy) / z + p); break; }
                case T.CircleClose: { float p = (1f - progress - 0.5f) * 3f; for (int x = 0; x < w; x++) m[x] = Smooth01(Hypot(x - cx, y - cy) / z + p); break; }
                case T.VertOpen: if (y == 0) for (int x = 0; x < w; x++) m[x] = Smooth01(2f - MathF.Abs((x - w2) / w2) - two); break;
                case T.VertClose: if (y == 0) for (int x = 0; x < w; x++) m[x] = Smooth01(1f + MathF.Abs((x - w2) / w2) - two); break;
                case T.HorzOpen: m.Fill(Smooth01(2f - MathF.Abs((y - h2) / h2) - two)); break;
                case T.HorzClose: m.Fill(Smooth01(1f + MathF.Abs((y - h2) / h2) - two)); break;
                case T.DiagTl: for (int x = 0; x < w; x++) m[x] = Smooth01(1f + x / fw * y / fh - two); break;
                case T.DiagTr: for (int x = 0; x < w; x++) m[x] = Smooth01(1f + (fw - 1 - x) / fw * y / fh - two); break;
                case T.DiagBl: for (int x = 0; x < w; x++) m[x] = Smooth01(1f + x / fw * (fh - 1 - y) / fh - two); break;
                case T.DiagBr: for (int x = 0; x < w; x++) m[x] = Smooth01(1f + (fw - 1 - x) / fw * (fh - 1 - y) / fh - two); break;
                case T.HlSlice: if (y == 0) for (int x = 0; x < w; x++) m[x] = Slice(x / fw, 10f * x / fw); break;
                case T.HrSlice: if (y == 0) for (int x = 0; x < w; x++) m[x] = Slice((fw - 1 - x) / fw, 10f * ((fw - 1 - x) / fw)); break;
                case T.VuSlice: m.Fill(Slice(y / fh, 10f * y / fh)); break;
                case T.VdSlice: m.Fill(Slice((fh - 1 - y) / fh, 10f * ((fh - 1 - y) / fh))); break;
                case T.HlWind: { float r = Rand(0, y); for (int x = 0; x < w; x++) m[x] = Wind(1f - x / fw, r); break; }
                case T.HrWind: { float r = Rand(0, y); for (int x = 0; x < w; x++) m[x] = Wind(x / fw, r); break; }
                case T.VuWind: for (int x = 0; x < w; x++) m[x] = Wind(1f - y / fh, Rand(x, 0)); break;
                case T.VdWind: for (int x = 0; x < w; x++) m[x] = Wind(y / fh, Rand(x, 0)); break;
            }
            for (int p = 0; p < In.Desc.PlaneCount; p++)
                if (swap) MixRow<P>(b.Row(p, y, n), a.Row(p, y, n), o.Row(p, y, n), m);
                else MixRow<P>(a.Row(p, y, n), b.Row(p, y, n), o.Row(p, y, n), m);
        }

        float Slice(float at, float ten) => Smooth(-0.5f, 0f, at - progress * 1.5f) <= Fract(ten) ? 0f : 1f;
        float Wind(float at, float r) => Smooth(0f, -0.2f, at * (1f - 0.2f) + 0.2f * r - (1f - progress) * (1f + 0.2f));
    }

    private void Distance<P>(Frame a, Frame b, Frame o, float progress) where P : struct, IPix
    {
        int w = o.Width, n = w * P.Size, planes = In.Desc.PlaneCount;
        float max = _max;
        for (int y = 0; y < o.Height; y++)
        {
            Array.Clear(_w);
            for (int p = 0; p < planes; p++)
            {
                ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                for (int x = 0; x < w; x++)
                {
                    float d = P.Get(sa, x) / max - P.Get(sb, x) / max;
                    _w[x] += d * d;
                }
            }
            for (int p = 0; p < planes; p++)
            {
                ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                var d = o.Row(p, y, n);
                for (int x = 0; x < w; x++)
                {
                    float vb = P.Get(sb, x);
                    P.Put(d, x, (int)Mix(MathF.Sqrt(_w[x]) <= progress ? P.Get(sa, x) : vb, vb, progress));
                }
            }
        }
    }

    private void FadeOver<P>(Frame a, Frame b, Frame o, float progress, int[] colour) where P : struct, IPix
    {
        int w = o.Width, n = w * P.Size;
        float m0 = Smooth(1f - 0.2f, 1f, progress), m1 = Smooth(0.2f, 1f, progress);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            float bg = colour[p];
            var (vb, v0, v1, vp, one) = (Vector256.Create(bg), Vector256.Create(m0), Vector256.Create(m1), Vector256.Create(progress), Vector256<float>.One);
            for (int y = 0; y < o.Height; y++)
            {
                ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                var d = o.Row(p, y, n);
                int x = 0;
                for (; x <= w - 8; x += 8)
                {
                    var fa = Vector256.ConvertToSingle(P.Load8(sa, x)) * v0 + vb * (one - v0);
                    var fb = vb * v1 + Vector256.ConvertToSingle(P.Load8(sb, x)) * (one - v1);
                    P.Store8(d, x, Vector256.ConvertToInt32Native(fa * vp + fb * (one - vp)));
                }
                for (; x < w; x++) P.Put(d, x, (int)Mix(Mix(P.Get(sa, x), bg, m0), Mix(bg, P.Get(sb, x), m1), progress));
            }
        }
    }

    private void FadeGrays<P>(Frame a, Frame b, Frame o, float progress) where P : struct, IPix
    {
        int w = o.Width, n = w * P.Size, planes = In.Desc.PlaneCount, mid = (_max + 1) / 2;
        bool rgb = In.Desc.Has(PixFmtFlags.Rgb);
        float m0 = Smooth(1f - 0.2f, 1f, progress), m1 = Smooth(0.2f, 1f, progress);
        for (int y = 0; y < o.Height; y++)
            for (int p = planes - 1; p >= 0; p--)
            {
                ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n), a0 = a.Row(0, y, n), b0 = b.Row(0, y, n);
                ReadOnlySpan<byte> a1 = rgb ? a.Row(1, y, n) : a0, a2 = rgb ? a.Row(2, y, n) : a0, b1 = rgb ? b.Row(1, y, n) : b0, b2 = rgb ? b.Row(2, y, n) : b0;
                var d = o.Row(p, y, n);
                for (int x = 0; x < w; x++)
                {
                    int va = P.Get(sa, x), vb = P.Get(sb, x), ga, gb;
                    if (p == 3) (ga, gb) = (va, vb);
                    else if (rgb) (ga, gb) = ((P.Get(a0, x) + P.Get(a1, x) + P.Get(a2, x)) / 3, (P.Get(b0, x) + P.Get(b1, x) + P.Get(b2, x)) / 3);
                    else if (p == 0) (ga, gb) = (va, vb);
                    else ga = gb = mid;
                    P.Put(d, x, (int)Mix(Mix(va, ga, m0), Mix(gb, vb, m1), progress));
                }
            }
    }

    /// <summary>The mixing weight depends on the difference of the samples.</summary>
    private void FadeCurve<P>(Frame a, Frame b, Frame o, float progress, bool fast) where P : struct, IPix
    {
        int w = o.Width, n = w * P.Size;
        float imax = 1f / _max;
        var table = _curve ??= new float[_max + 1];
        for (int i = 0; i <= _max; i++) table[i] = MathF.Pow(progress, 1f + MathF.Log(fast ? 1f + i * imax : 2f - i * imax));
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            for (int y = 0; y < o.Height; y++)
            {
                ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                var d = o.Row(p, y, n);
                for (int x = 0; x < w; x++)
                {
                    int va = P.Get(sa, x), vb = P.Get(sb, x);
                    P.Put(d, x, (int)Mix(va, vb, table[Math.Abs(va - vb)]));
                }
            }
    }

    private float[]? _curve;

    private void HBlur<P>(Frame a, Frame b, Frame o, float progress) where P : struct, IPix
    {
        int w = o.Width, n = w * P.Size;
        float prog = progress <= 0.5f ? progress * 2f : (1f - progress) * 2f;
        int size = (int)(1 + w / 2 * prog);
        for (int y = 0; y < o.Height; y++)
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                var d = o.Row(p, y, n);
                float s0 = 0, s1 = 0, cnt = size;
                for (int x = 0; x < size; x++) { s0 += P.Get(sa, x); s1 += P.Get(sb, x); }
                for (int x = 0; x < w; x++)
                {
                    P.Put(d, x, (int)Mix(s0 / cnt, s1 / cnt, progress));
                    if (x + size < w)
                    {
                        s0 += P.Get(sa, x + size) - P.Get(sa, x);
                        s1 += P.Get(sb, x + size) - P.Get(sb, x);
                    }
                    else
                    {
                        s0 -= P.Get(sa, x);
                        s1 -= P.Get(sb, x);
                        cnt--;
                    }
                }
            }
    }

    private void Custom<P>(Frame a, Frame b, Frame o, float progress) where P : struct, IPix
    {
        int w = o.Width, n = w * P.Size;
        Span<double> v = stackalloc double[8];
        (_a, _b, v[2], v[3], v[7]) = (a, b, w, o.Height, progress);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            v[6] = p;
            for (int y = 0; y < o.Height; y++)
            {
                ReadOnlySpan<byte> sa = a.Row(p, y, n), sb = b.Row(p, y, n);
                var d = o.Row(p, y, n);
                v[1] = y;
                for (int x = 0; x < w; x++)
                {
                    (v[0], v[4], v[5]) = (x, P.Get(sa, x), P.Get(sb, x));
                    P.Put(d, x, (int)_expr!.Eval(v));
                }
            }
        }
        _a = _b = null;
    }

    public override void Dispose()
    {
        foreach (var q in _queue) while (q.TryDequeue(out var f)) f.Dispose();
    }
}
