// Port of libavfilter/vf_repeatfields.c, vf_phase.c, vf_kerndeint.c and vf_tinterlace.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Numerics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

public sealed class RepeatFieldsFilter : VideoFilter
{
    private Frame? _frame;
    private int _state;

    private void SetPts(long pts, int fields)
    {
        var tick = new Rational(1001, 60000);
        _frame!.Pts = Out.FrameRate == new Rational(30000, 1001) && Out.TimeBase.ToDouble() <= tick.ToDouble() ? pts + MathUtil.RescaleQ(fields, tick, Out.TimeBase) : FFConst.NoPts;
    }

    private void CopyField(Frame s, int field)
    {
        MakeWritable(_frame!);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int n = In.Desc.LineSize(p, In.Width), h = PlaneH(p) / 2;
            for (int y = 0; y < h; y++) s.Row(p, 2 * y + field, n).CopyTo(_frame!.Row(p, 2 * y + field, n));
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_frame is null)
        {
            _frame = Clone(f);
            _frame.Pts = FFConst.NoPts;
        }
        bool tff = (f.Flags & FrameFlags.TopFieldFirst) != 0;
        if (_state == 0 && !tff || _state == 1 && tff)
        {
            Log.Warn($"[{Instance} @ 0x0] Unexpected field flags: state={_state} top_field_first={(tff ? 1 : 0)} repeat_first_field={f.RepeatPict}");
            _state ^= 1;
        }
        if (_state == 0)
        {
            Send(0, Clone(f));
            if (f.RepeatPict != 0)
            {
                CopyField(f, 0);
                SetPts(f.Pts, 2);
                _state = 1;
            }
        }
        else
        {
            CopyField(f, 1);
            Send(0, Clone(_frame));
            if (f.RepeatPict != 0)
            {
                Send(0, Clone(f));
                _state = 0;
            }
            else
            {
                CopyField(f, 0);
                SetPts(f.Pts, 1);
            }
        }
        Graph.Recycle(f);
    }

    public override void Dispose() => _frame?.Dispose();
}

public sealed class PhaseFilter : VideoFilter
{
    private const int Progressive = 0, TopFirst = 1, BottomFirst = 2, TopFirstAnalyze = 3, BottomFirstAnalyze = 4, Analyze = 5, FullAnalyze = 6, Auto = 7, AutoAnalyze = 8;
    private Frame? _frame;

    protected override void OnFrame(int pad, Frame f)
    {
        if (!Enabled)
        {
            _frame?.Dispose();
            _frame = Clone(f);
            Send(0, f);
            return;
        }
        var o = NewLike(f);
        int mode = Progressive;
        var old = _frame;
        if (old is null) old = f;
        else mode = Depth > 8 ? Mode<U16>(Options.I("mode"), old, f) : Mode<U8>(Options.I("mode"), old, f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int n = PlaneW(p) * (Depth > 8 ? 2 : 1), h = PlaneH(p);
            for (int y = 0; y < h; y++) (mode == ((y & 1) == 0 ? BottomFirst : TopFirst) ? old : f).Row(p, y, n).CopyTo(o.Row(p, y, n));
        }
        if (_frame is not null) Graph.Recycle(_frame);
        _frame = f;
        Send(0, o);
    }

    private int Mode<T>(int mode, Frame old, Frame f) where T : struct, IPix
    {
        bool il = (f.Flags & FrameFlags.Interlaced) != 0, tff = (f.Flags & FrameFlags.TopFieldFirst) != 0;
        if (mode == Auto) mode = il ? tff ? TopFirst : BottomFirst : Progressive;
        else if (mode == AutoAnalyze) mode = il ? tff ? TopFirstAnalyze : BottomFirstAnalyze : FullAnalyze;
        if (mode <= BottomFirst) return mode;
        int shift = Depth - 8, w = f.Width, h = f.Height, n = w * T.Size;
        double factor = 1.0 / (25.0 * (1 << shift) * (1 << shift)), pdiff = 0, tdiff = 0, bdiff = 0;
        bool top = false;
        for (int y = 1; y < h - 2; y++, top = !top)
        {
            Span<byte> n0 = f.Row(0, y, n), n1 = f.Row(0, y + 1, n), n2 = f.Row(0, y + 2, n), np = f.Row(0, y - 1, n), o0 = old.Row(0, y, n), o1 = old.Row(0, y + 1, n), o2 = old.Row(0, y + 2, n), op = old.Row(0, y - 1, n);
            if (mode != Analyze) pdiff += Diff<T>(n0, n1, n2, np, w);
            bool t = mode != BottomFirstAnalyze, b = mode != TopFirstAnalyze;
            if (top ? t : b)
            {
                double d = Diff<T>(n0, o1, n2, op, w);
                if (top) tdiff += d; else bdiff += d;
            }
            if (top ? b : t)
            {
                double d = Diff<T>(o0, n1, o2, np, w);
                if (top) bdiff += d; else tdiff += d;
            }
        }
        double scale = 1.0 / (w * (h - 3)) * factor;
        pdiff *= scale;
        tdiff *= scale;
        bdiff *= scale;
        if (mode == TopFirstAnalyze) bdiff = 65536;
        else if (mode == BottomFirstAnalyze) tdiff = 65536;
        else if (mode == Analyze) pdiff = 65536;
        return bdiff < pdiff && bdiff < tdiff ? BottomFirst : tdiff < pdiff && tdiff < bdiff ? TopFirst : Progressive;
    }

    /// <summary>Squares of 4 * (a[y] - b[y + 1]) + a[y + 2] - b[y - 1]. Squares and 8-bit sums wrap around at 32 bits as in C.</summary>
    private static double Diff<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> a2, ReadOnlySpan<byte> bp, int w) where T : struct, IPix
    {
        long sum = 0;
        int x = 0;
        if (T.Size == 1)
        {
            var s = Vector256<int>.Zero;
            for (; x <= w - 8; x += 8)
            {
                var t = (T.Load8(a, x) - T.Load8(b, x) << 2) + T.Load8(a2, x) - T.Load8(bp, x);
                s += Pix.Square(t);
            }
            sum = Vector256.Sum(s);
        }
        else
        {
            var s = Vector256<long>.Zero;
            for (; x <= w - 8; x += 8)
            {
                var t = (T.Load8(a, x) - T.Load8(b, x) << 2) + T.Load8(a2, x) - T.Load8(bp, x);
                var (l, h) = Vector256.Widen(t * t);
                s += l + h;
            }
            sum = Vector256.Sum(s);
        }
        for (; x < w; x++)
        {
            int t = (T.Get(a, x) - T.Get(b, x)) * 4 + T.Get(a2, x) - T.Get(bp, x);
            sum += t * t;
        }
        return T.Size == 1 ? (int)sum : sum;
    }

    public override void Dispose() => _frame?.Dispose();
}

public sealed class KerndeintFilter : VideoFilter
{
    private Frame? _prev;
    private int _n;

    protected internal override void ConfigureInput(Link l)
    {
        if (MathUtil.CeilRShift(l.Height, l.Desc.Log2ChromaH) < 4) throw Invalid("Input height is too small");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        o.Flags &= ~FrameFlags.Interlaced;
        var d = In.Desc;
        int thresh = Options.I("thresh"), order = Options.I("order"), field = 1 - order;
        bool map = Options.B("map"), sharp = Options.B("sharp"), twoway = Options.B("twoway"), rgb = d.Has(PixFmtFlags.Rgb), yuyv = In.PixelFormat == PixelFormat.Yuyv422, first = _n++ == 0;
        for (int p = 0; p < d.PlaneCount; p++)
        {
            int h = p == 0 ? In.Height : MathUtil.CeilRShift(In.Height, d.Log2ChromaH), w = d.LineSize(p, In.Width);
            for (int y = field; y < h; y += 2) f.Row(p, y, w).CopyTo(o.Row(p, y, w));
            f.Row(p, 1 - order, w).CopyTo(o.Row(p, order, w));
            f.Row(p, 3 - order, w).CopyTo(o.Row(p, 2 + order, w));
            f.Row(p, h - 1 - order, w).CopyTo(o.Row(p, h - 2 + order, w));
            f.Row(p, h - 3 - order, w).CopyTo(o.Row(p, h - 4 + order, w));
            // C leaves these lines of planes with an odd height as they were in the buffer
            if ((h & 1) != 0) for (int y = Math.Max(h - 5 + order, 4 + order); y < h; y += 2) f.Row(p, y, w).CopyTo(o.Row(p, y, w));
            for (int y = 5 - field; y <= h - 5 - field; y += 2)
            {
                var dst = o.Row(p, y, w);
                var src = f.Row(p, y, w);
                if (thresh == 0 || first) Line(f, p, y, w, dst, 0, w, map, sharp, twoway, rgb, yuyv);
                else
                {
                    Span<byte> sp = f.Row(p, y - 1, w), sn = f.Row(p, y + 1, w), q = _prev!.Row(p, y, w), qp = _prev.Row(p, y - 1, w), qn = _prev.Row(p, y + 1, w);
                    src.CopyTo(dst);
                    var t = Vector256.Create((byte)thresh);
                    int x = 0;
                    for (; x <= w - 32 && !map; x += 32)
                    {
                        var m = Vector256.Max(Vector256.Max(RowOps.AbsDiff(RowOps.V<byte>(q, x), RowOps.V<byte>(src, x)), RowOps.AbsDiff(RowOps.V<byte>(qp, x), RowOps.V<byte>(sp, x))), RowOps.AbsDiff(RowOps.V<byte>(qn, x), RowOps.V<byte>(sn, x)));
                        uint bits = Vector256.GreaterThan(m, t).ExtractMostSignificantBits();
                        if (bits == 0) continue;
                        Line(f, p, y, w, dst, x, x + 32, false, sharp, twoway, rgb, yuyv);
                        for (bits = ~bits; bits != 0; bits &= bits - 1)
                        {
                            int i = x + BitOperations.TrailingZeroCount(bits);
                            dst[i] = src[i];
                        }
                    }
                    for (; x < w; x++)
                        if (Math.Abs(q[x] - src[x]) > thresh || Math.Abs(qp[x] - sp[x]) > thresh || Math.Abs(qn[x] - sn[x]) > thresh)
                        {
                            Line(f, p, y, w, dst, x, x + 1, map, sharp, twoway, rgb, yuyv);
                            if (map && (rgb || yuyv)) x |= 3;
                        }
                }
            }
        }
        _prev?.Dispose();
        _prev = f;
        Send(0, o);
    }

    private void Line(Frame f, int p, int y, int w, Span<byte> dst, int from, int to, bool map, bool sharp, bool twoway, bool rgb, bool yuyv)
    {
        if (map)
        {
            for (int x = from; x < to; x++)
            {
                if (rgb || yuyv)
                {
                    x &= ~3;
                    for (int i = 0; i < 4 && x + i < dst.Length; i++) dst[x + i] = rgb ? (byte)255 : (i & 1) == 0 ? (byte)0xeb : (byte)0x80;
                    x += 3;
                }
                else dst[x] = p == 0 ? (byte)235 : (byte)128;
            }
            return;
        }
        // the previous frame counts as black at the start
        ReadOnlySpan<byte> R(Frame? g, int row) => g is null ? Zero(w) : g.Row(p, row, w);
        ReadOnlySpan<byte> s = f.Row(p, y, w), sp = f.Row(p, y - 1, w), sn = f.Row(p, y + 1, w), spp = f.Row(p, y - 2, w), snn = f.Row(p, y + 2, w), q = R(_prev, y), qpp = R(_prev, y - 2), qnn = R(_prev, y + 2);
        if (!sharp)
        {
            int x = from;
            if (!yuyv)
            {
                Vector256<int> lo = Vector256.Create(rgb ? 0 : 16), hi = Vector256.Create(rgb ? 255 : p == 0 ? 235 : 240);
                for (; x <= to - 8; x += 8)
                {
                    var v = (U8.Load8(sp, x) + U8.Load8(sn, x) << 3) + (U8.Load8(q, x) << 1) - U8.Load8(qpp, x) - U8.Load8(qnn, x);
                    if (twoway) v += (U8.Load8(s, x) << 1) - U8.Load8(spp, x) - U8.Load8(snn, x);
                    U8.Store8(dst, x, Vector256.Min(Vector256.Max(v >> 4, lo), hi));
                }
            }
            for (; x < to; x++)
            {
                int v = 8 * (sp[x] + sn[x]) + 2 * q[x] - qpp[x] - qnn[x];
                if (twoway) v += 2 * s[x] - spp[x] - snn[x];
                dst[x] = (byte)Math.Clamp(v >> 4, rgb ? 0 : 16, rgb ? 255 : yuyv ? (x & 1) != 0 ? 240 : 235 : p == 0 ? 235 : 240);
            }
            return;
        }
        ReadOnlySpan<byte> s3 = f.Row(p, y - 3, w), n3 = f.Row(p, y + 3, w), s4 = f.Row(p, y - 4, w), n4 = f.Row(p, y + 4, w), q4 = R(_prev, y - 4), r4 = R(_prev, y + 4);
        for (int x = from; x < to; x++)
        {
            double v = twoway
                ? 0.526 * (sp[x] + sn[x]) + 0.170 * (s[x] + q[x]) - 0.116 * (spp[x] + snn[x] + qpp[x] + qnn[x]) - 0.026 * (s3[x] + n3[x]) + 0.031 * (s4[x] + n4[x] + q4[x] + r4[x])
                : 0.526 * (sp[x] + sn[x]) + 0.170 * q[x] - 0.116 * (qpp[x] + qnn[x]) - 0.026 * (s3[x] + n3[x]) + 0.031 * (q4[x] + q4[x]);
            dst[x] = (byte)Math.Clamp((int)v, rgb ? 0 : 16, rgb ? 255 : yuyv ? (x & 1) != 0 ? 240 : 235 : p == 0 ? 235 : 240);
        }
    }

    private byte[] _zero = [];
    private ReadOnlySpan<byte> Zero(int n)
    {
        if (_zero.Length < n) _zero = new byte[n];
        return _zero.AsSpan(0, n);
    }

    public override void Dispose() => _prev?.Dispose();
}

public sealed class TInterlaceFilter : VideoFilter
{
    private const int Merge = 0, DropEven = 1, DropOdd = 2, Pad = 3, InterleaveTop = 4, InterleaveBottom = 5, InterlaceX2 = 6, MergeX2 = 7;
    private const int Vlpf = 1, Cvlpf = 2, ExactTb = 4, BypassIl = 8;
    private int _mode, _flags;
    private Rational _pre;
    private Frame? _cur, _next, _black;
    private CaptionFifo _cc = null!;

    protected internal override void Init()
    {
        if (Name == "interlace")
        {
            _mode = Options.I("scan") + InterleaveTop;
            _flags = BypassIl | Options.I("lowpass") switch { 1 => Vlpf, 2 => Cvlpf, _ => 0 };
        }
        else (_mode, _flags) = (Options.I("mode"), Options.I("flags"));
    }

    protected internal override void ConfigureOutput(Link o)
    {
        bool tall = _mode is Merge or Pad or MergeX2;
        if (tall)
        {
            o.Height = In.Height * 2;
            o.Sar = In.Sar * new Rational(2, 1);
        }
        if (_mode == Pad)
        {
            var draw = DrawContext.Create(o);
            _black = NewVideo(o);
            draw.Fill(_black, draw.MakeColor(16), 0, 0, o.Width, o.Height);
            if (o.ColorRange == ColorRange.Jpeg || Array.IndexOf(List("tinterlace.full_scale_yuvj_pix_fmts"), (int)o.PixelFormat) >= 0)
                for (int y = 0; y < o.Height; y++) _black.Row(0, y, o.Width * (Depth > 8 ? 2 : 1)).Clear();
        }
        if ((_flags & (Vlpf | Cvlpf)) != 0 && _mode is not (InterleaveTop or InterleaveBottom))
        {
            Log.Warn($"[{Instance} @ 0x0] low_pass_filter flags ignored with mode {_mode}");
            _flags &= ~(Vlpf | Cvlpf);
        }
        _pre = In.TimeBase;
        if (_mode == InterlaceX2)
        {
            _pre = new(_pre.Num, _pre.Den * 2);
            o.FrameRate = In.FrameRate * new Rational(2, 1);
            o.TimeBase = In.TimeBase * new Rational(1, 2);
        }
        else if (_mode != MergeX2 && _mode != Pad)
        {
            o.FrameRate = In.FrameRate * new Rational(1, 2);
            o.TimeBase = In.TimeBase * new Rational(2, 1);
        }
        var t = o.TimeBase;
        bool Is(int n, int d) => (long)t.Num * d == (long)t.Den * n;
        if (!(Is(1, 25) || Is(1, 30) || Is(1001, 30000)) || (_flags & ExactTb) != 0) o.TimeBase = _pre;
        _cc = new(o.FrameRate);
    }

    /// <summary>copy_picture_field: src lines "from" (0 upper, 1 lower, 2 all) to every second line of dst starting with "to".</summary>
    private void CopyField(Frame dst, Frame src, int from, int to)
    {
        bool wide = Depth > 8;
        int step = from == 2 ? 1 : 2, max = (1 << Depth) - 1;
        for (int p = 0; p < In.Desc.NbComponents; p++)
        {
            int lines = PlaneH(p), n = PlaneW(p) * (wide ? 2 : 1), last = lines - 1; // C reads below fields of one or two lines
            lines = (lines + (from == 0 ? 1 : 0)) / step;
            int s = from == 1 ? 1 : 0;
            int height = dst.Height == In.Height ? PlaneH(p) : p is 1 or 2 ? -(-dst.Height >> In.Desc.Log2ChromaH) : dst.Height;
            for (int h = lines, d = to; h > 0 && d < height; h--, s += step, d += 2) // C writes the line below an odd plane into the padding
            {
                Span<byte> a = src.Row(p, s, n), o = dst.Row(p, d, n);
                if ((_flags & (Vlpf | Cvlpf)) == 0) { a.CopyTo(o); continue; }
                int complex = (_flags & Cvlpf) != 0 ? 1 : 0, up = -1, down = 1;
                if (h >= lines - complex) up = 0;
                else if (h <= 1 + complex) down = 0;
                Span<byte> b = src.Row(p, s + up, n), c = src.Row(p, Math.Min(s + down, last), n);
                if (complex != 0)
                {
                    Span<byte> b2 = src.Row(p, s + 2 * up, n), c2 = src.Row(p, Math.Min(s + 2 * down, last), n);
                    if (wide) Complex<U16>(a, b, c, b2, c2, o, max); else Complex<U8>(a, b, c, b2, c2, o, max);
                }
                else if (wide) RowOps.Run<ushort, WideOp>(default, a, b, c, c, o);
                else RowOps.Run<byte, ByteOp>(default, a, b, c, c, o);
            }
        }
    }

    private readonly struct ByteOp : IRowOp<byte>
    {
        public Vector256<byte> Do(Vector256<byte> a, Vector256<byte> b, Vector256<byte> c, Vector256<byte> d)
        {
            // like the assembly, with averages that round up
            if (Avx2.IsSupported) return ~Avx2.Average(~a, ~Avx2.Average(b, c));
            var (al, ah) = Vector256.Widen(a);
            var (bl, bh) = Vector256.Widen(b);
            var (cl, ch) = Vector256.Widen(c);
            return Vector256.Narrow(al + al + bl + cl + Vector256<ushort>.One >> 2, ah + ah + bh + ch + Vector256<ushort>.One >> 2);
        }
    }

    private readonly struct WideOp : IRowOp<ushort>
    {
        public Vector256<ushort> Do(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> c, Vector256<ushort> d)
        {
            if (Avx2.IsSupported) return ~Avx2.Average(~a, ~Avx2.Average(b, c));
            var (al, ah) = Vector256.Widen(a);
            var (bl, bh) = Vector256.Widen(b);
            var (cl, ch) = Vector256.Widen(c);
            return Vector256.Narrow(al + al + bl + cl + Vector256<uint>.One >> 2, ah + ah + bh + ch + Vector256<uint>.One >> 2);
        }
    }

    private static void Complex<T>(ReadOnlySpan<byte> s, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> a2, ReadOnlySpan<byte> b2, Span<byte> d, int max) where T : struct, IPix
    {
        int w = d.Length / T.Size, x = 0;
        for (; x <= w - 8; x += 8)
        {
            var v = T.Load8(s, x);
            var ab = T.Load8(a, x) + T.Load8(b, x);
            var r = (Vector256.Create(4) + (v * 3 + ab << 1) - T.Load8(a2, x) - T.Load8(b2, x)) >> 3;
            r = Vector256.Min(Vector256.Max(r, Vector256<int>.Zero), Vector256.Create(max));
            T.Store8(d, x, Vector256.ConditionalSelect(Vector256.GreaterThan(ab, v + v), Vector256.Max(r, v), Vector256.Min(r, v)));
        }
        for (; x < w; x++)
        {
            int v = T.Get(s, x), ab = T.Get(a, x) + T.Get(b, x), r = Math.Clamp(4 + ((3 * v + ab) << 1) - T.Get(a2, x) - T.Get(b2, x) >> 3, 0, max);
            T.Put(d, x, ab > 2 * v ? Math.Max(r, v) : Math.Min(r, v));
        }
    }

    private void Release(ref Frame? f)
    {
        if (f is not null) Graph.Recycle(f);
        f = null;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        Release(ref _cur);
        (_cur, _next) = (_next, f);
        _cc.Extract(f);
        if (_cur is not { } cur) return;
        Frame o;
        switch (_mode)
        {
            case MergeX2 or Merge:
                o = NewLike(cur);
                o.Flags |= FrameFlags.Interlaced | FrameFlags.TopFieldFirst;
                o.SampleAspectRatio = cur.SampleAspectRatio * new Rational(2, 1);
                int second = _mode == MergeX2 ? (int)(In.FrameCount & 1) : 1;
                CopyField(o, cur, 2, 1 - second);
                CopyField(o, f, 2, second);
                if (_mode == Merge) Release(ref _next);
                break;
            case DropOdd or DropEven:
                o = Clone(_mode == DropEven ? cur : f);
                Release(ref _next);
                break;
            case Pad:
                o = NewLike(cur);
                o.SampleAspectRatio = cur.SampleAspectRatio * new Rational(2, 1);
                int field = (int)(Out.FramesIn & 1);
                CopyField(o, cur, 2, field);
                CopyField(o, _black!, 2, 1 - field);
                break;
            case InterleaveTop or InterleaveBottom:
                if ((_flags & BypassIl) != 0 && (cur.Flags & FrameFlags.Interlaced) != 0)
                {
                    Log.Warn($"[{Instance} @ 0x0] video is already interlaced, adjusting framerate only");
                    o = Clone(cur);
                    o.Pts /= 2;
                    _cc.Inject(o);
                    Send(0, o);
                    return;
                }
                bool top = _mode == InterleaveTop;
                o = NewLike(cur);
                o.Flags = (o.Flags | FrameFlags.Interlaced | FrameFlags.TopFieldFirst) & ~(top ? 0 : FrameFlags.TopFieldFirst);
                CopyField(o, cur, top ? 0 : 1, top ? 0 : 1);
                CopyField(o, f, top ? 1 : 0, top ? 1 : 0);
                Release(ref _next);
                break;
            default:
                o = Clone(cur);
                o.Flags |= FrameFlags.Interlaced;
                if (cur.Pts != FFConst.NoPts) o.Pts = cur.Pts * 2;
                o.Pts = MathUtil.RescaleQ(o.Pts, _pre, Out.TimeBase); // also an unknown one, as in C
                _cc.Inject(o);
                Send(0, o);
                bool tff = (f.Flags & FrameFlags.TopFieldFirst) != 0;
                o = NewLike(f);
                o.Flags = (o.Flags | FrameFlags.Interlaced | FrameFlags.TopFieldFirst) & ~(tff ? FrameFlags.TopFieldFirst : 0);
                o.Pts = f.Pts != FFConst.NoPts && cur.Pts != FFConst.NoPts ? cur.Pts + f.Pts : FFConst.NoPts;
                CopyField(o, cur, tff ? 1 : 0, tff ? 1 : 0);
                CopyField(o, f, tff ? 0 : 1, tff ? 0 : 1);
                break;
        }
        o.Pts = MathUtil.RescaleQ(o.Pts, _pre, Out.TimeBase); // also an unknown one, as in C
        o.Duration = Out.FrameRate.Num == 0 ? 0 : MathUtil.RescaleQ(1, Out.FrameRate.Invert(), Out.TimeBase);
        _cc.Inject(o);
        Send(0, o);
    }

    public override void Dispose()
    {
        _cur?.Dispose();
        _next?.Dispose();
        _black?.Dispose();
    }
}
