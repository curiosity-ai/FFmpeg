// The interlace, tinterlace, repeatfields and phase filters. Independent implementation (LGPL-2.1-or-later), not derived from the
// GPL files of FFmpeg. Sources: doc/filters.texi, libavfilter/vulkan/interlace.comp.glsl (LGPL, the two low-pass kernels), the
// repeat_first_field semantics of ITU-T H.262; frame timing, borders and the field comparison of phase were measured with the ffmpeg program.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

internal enum FieldLowPass { Off, Linear, Complex }

/// <summary>What the filters that move fields between frames share.</summary>
internal abstract class FieldPairFilter : VideoFilter
{
    private protected FieldLowPass LowPass;

    protected int RowBytes(int plane) => In.Desc.LineSize(plane, In.Width);
    private static int Rows(Link l, int plane) => l.Desc.PlaneHeight(plane, l.Height);

    protected static void MarkFields(Frame f, bool topFirst)
    {
        f.Flags = (f.Flags | FrameFlags.Interlaced) & ~FrameFlags.TopFieldFirst;
        if (topFirst) f.Flags |= FrameFlags.TopFieldFirst;
    }

    /// <summary>Copies every second line of a frame to the same lines of another one.</summary>
    protected void CopyField(Frame d, Frame s, int parity)
    {
        for (int p = 0; p < d.PlaneCount; p++)
        {
            int n = RowBytes(p), rows = Rows(In, p);
            for (int y = parity; y < rows; y += 2)
            {
                var row = d.Row(p, y, n);
                if (LowPass == FieldLowPass.Off) s.Row(p, y, n).CopyTo(row);
                else Smooth(s, p, y, rows, row);
            }
        }
    }

    /// <summary>A frame with the properties of <paramref name="like"/> and the lines of two others.</summary>
    protected Frame Weave(Frame like, Frame top, Frame bottom)
    {
        var o = NewLike(like);
        CopyField(o, top, 0);
        CopyField(o, bottom, 1);
        return o;
    }

    /// <summary>Puts all lines of a frame into every second line of one with twice the height.</summary>
    protected void Spread(Frame d, Frame s, int parity)
    {
        for (int p = 0; p < d.PlaneCount; p++)
        {
            int n = RowBytes(p), rows = Rows(Out, p);
            for (int y = parity; y < rows; y += 2) s.Row(p, y >> 1, n).CopyTo(d.Row(p, y, n));
        }
    }

    /// <summary>One line filtered with its neighbours. Neighbours are missing for the first and last lines of each field.</summary>
    private void Smooth(Frame s, int plane, int y, int rows, Span<byte> d)
    {
        int n = d.Length, line = y >> 1, last = (rows + 1 - (y & 1) >> 1) - 1, edge = LowPass == FieldLowPass.Linear ? 1 : 2;
        int above = line < edge ? 0 : 1, below = above == 0 || line <= last - edge ? 1 : 0;
        ReadOnlySpan<byte> c = s.Row(plane, y, n), p = Neighbour(-above), q = Neighbour(below);
        if (LowPass == FieldLowPass.Linear)
        {
            if (Depth > 8) Linear<U16>(d, p, c, q);
            else Linear<U8>(d, p, c, q);
        }
        else if (Depth > 8) Complex<U16>(d, Neighbour(-2 * above), p, c, q, Neighbour(2 * below), (1 << Depth) - 1);
        else Complex<U8>(d, Neighbour(-2 * above), p, c, q, Neighbour(2 * below), 255);

        ReadOnlySpan<byte> Neighbour(int offset) => s.Row(plane, Math.Clamp(y + offset, 0, rows - 1), n);
    }

    private static Vector256<ushort> Load16<T>(ReadOnlySpan<byte> s, int x) where T : struct, IPix =>
        T.Size == 2 ? Vector256.Create(s.Slice(2 * x, 32)).AsUInt16() : Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256());

    private static void Store16<T>(Span<byte> d, int x, Vector256<ushort> v) where T : struct, IPix
    {
        if (T.Size == 2) v.AsByte().CopyTo(d[(2 * x)..]);
        else Vector128.Narrow(v.GetLower(), v.GetUpper()).CopyTo(d[x..]);
    }

    /// <summary>1/4, 1/2, 1/4.</summary>
    private static void Linear<T>(Span<byte> d, ReadOnlySpan<byte> above, ReadOnlySpan<byte> line, ReadOnlySpan<byte> below) where T : struct, IPix
    {
        int x = 0, n = d.Length / T.Size;
        if (T.Size == 1 && Vector256.IsHardwareAccelerated)
            for (; x <= n - 32; x += 32)
            {
                var (p0, p1) = Vector256.Widen(Vector256.Create(above.Slice(x, 32)));
                var (c0, c1) = Vector256.Widen(Vector256.Create(line.Slice(x, 32)));
                var (q0, q1) = Vector256.Widen(Vector256.Create(below.Slice(x, 32)));
                var one = Vector256<ushort>.One;
                Vector256.Narrow(c0 + c0 + p0 + q0 + one >> 2, c1 + c1 + p1 + q1 + one >> 2).CopyTo(d[x..]);
            }
        for (; x <= n - 16; x += 16)
        {
            var c = Load16<T>(line, x);
            Store16<T>(d, x, c + c + Load16<T>(above, x) + Load16<T>(below, x) + Vector256<ushort>.One >> 2);
        }
        for (; x < n; x++) T.Put(d, x, 2 * T.Get(line, x) + T.Get(above, x) + T.Get(below, x) + 1 >> 2);
    }

    /// <summary>-1/8, 1/4, 3/4, 1/4, -1/8, but never past the unfiltered line on the other side of its neighbours.</summary>
    private static void Complex<T>(Span<byte> d, ReadOnlySpan<byte> above2, ReadOnlySpan<byte> above, ReadOnlySpan<byte> line, ReadOnlySpan<byte> below, ReadOnlySpan<byte> below2, int max)
        where T : struct, IPix
    {
        // the sums reach 10 * 4095
        int x = 0, n = d.Length / T.Size;
        var (limit, four) = (Vector256.Create((ushort)max), Vector256.Create((ushort)4));
        for (; x <= n - 16; x += 16)
        {
            Vector256<ushort> c = Load16<T>(line, x), sides = Load16<T>(above, x) + Load16<T>(below, x), far = Load16<T>(above2, x) + Load16<T>(below2, x), twice = c + c;
            var plus = (twice + c + sides << 1) + four;
            var v = Vector256.Min(Vector256.SubtractSaturate(plus, far) >> 3, limit);
            Store16<T>(d, x, Vector256.ConditionalSelect(Vector256.GreaterThan(sides, twice), Vector256.Max(v, c), Vector256.Min(v, c)));
        }
        for (; x < n; x++)
        {
            int c = T.Get(line, x), sides = T.Get(above, x) + T.Get(below, x);
            int v = Math.Clamp(6 * c + 2 * sides - T.Get(above2, x) - T.Get(below2, x) + 4 >> 3, 0, max);
            T.Put(d, x, sides > 2 * c ? Math.Max(v, c) : Math.Min(v, c));
        }
    }

    protected static long FrameDuration(Link o) => o.FrameRate.Num == 0 || o.FrameRate.Den == 0 ? 0 : MathUtil.RescaleQ(1, o.FrameRate.Invert(), o.TimeBase);
}

/// <summary>interlace and tinterlace: make interlaced video from pairs of frames.</summary>
internal sealed class InterlaceFilter : FieldPairFilter
{
    // modes of tinterlace
    private const int Merge = 0, DropEven = 1, DropOdd = 2, Pad = 3, InterleaveTop = 4, InterleaveBottom = 5, InterlaceX2 = 6, MergeX2 = 7;

    private int _mode;
    private bool _bypass, _oddFrame;
    private Frame? _held;
    private long _duration;

    protected internal override void Init()
    {
        if (Name == "interlace")
        {
            (_mode, _bypass) = (Options.I("scan") == 0 ? InterleaveTop : InterleaveBottom, true);
            LowPass = (FieldLowPass)Options.I("lowpass");
            return;
        }
        _mode = Options.I("mode");
        if (_mode is not (InterleaveTop or InterleaveBottom)) return;
        int flags = Options.I("flags");
        LowPass = (flags & 2) != 0 ? FieldLowPass.Complex : (flags & 1) != 0 ? FieldLowPass.Linear : FieldLowPass.Off;
        _bypass = (flags & 8) != 0;
    }

    private bool IsTall => _mode is Merge or Pad or MergeX2;

    protected internal override void ConfigureOutput(Link o)
    {
        if (_mode is not (InterleaveTop or InterleaveBottom) && (Options.I("flags") & 3) != 0)
            Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] low_pass_filter flags ignored with mode {_mode}");
        if (IsTall)
        {
            o.Height *= 2;
            if (o.Sar.Num != 0) o.Sar = Rational.Reduce(o.Sar.Num * 2L, o.Sar.Den);
        }
        Rational r = o.FrameRate, tb = o.TimeBase;
        if (_mode == InterlaceX2) (o.FrameRate, o.TimeBase) = (Rational.Reduce(r.Num * 2L, r.Den), Rational.Reduce(tb.Num, tb.Den * 2L));
        else if (_mode is not (Pad or MergeX2)) o.FrameRate = Rational.Reduce(r.Num, r.Den * 2L);
        _duration = FrameDuration(o);
    }

    protected override void OnFrame(int pad, Frame next)
    {
        if (_held is not { } cur)
        {
            _held = next;
            _oddFrame = true;
            return;
        }
        bool keep = false;
        switch (_mode)
        {
            case Merge:
                var tall = NewLike(cur);
                Spread(tall, cur, 0);
                Spread(tall, next, 1);
                MarkFields(tall, true);
                Emit(tall);
                break;
            case DropEven or DropOdd:
                Emit(Clone(_mode == DropEven ? cur : next));
                break;
            case Pad:
                var padded = NewLike(cur);
                Spread(padded, cur, _oddFrame ? 0 : 1);
                Blacken(padded, _oddFrame ? 1 : 0);
                Emit(padded);
                keep = true;
                break;
            case MergeX2:
                var woven = NewLike(cur);
                Spread(woven, cur, _oddFrame ? 0 : 1);
                Spread(woven, next, _oddFrame ? 1 : 0);
                MarkFields(woven, true);
                Emit(woven);
                keep = true;
                break;
            case InterlaceX2:
                Double(cur, next);
                keep = true;
                break;
            default:
                if (_bypass && (cur.Flags & FrameFlags.Interlaced) != 0)
                {
                    Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] video is already interlaced, adjusting framerate only");
                    var whole = Clone(cur);
                    if (whole.Pts != FFConst.NoPts) whole.Pts /= 2;
                    Send(0, whole);
                    keep = true;
                    break;
                }
                bool top = _mode == InterleaveTop;
                var pair = Weave(cur, top ? cur : next, top ? next : cur);
                MarkFields(pair, top);
                Emit(pair);
                break;
        }
        Graph.Recycle(cur);
        _oddFrame = !_oddFrame;
        if (keep) _held = next;
        else
        {
            Graph.Recycle(next);
            _held = null;
        }
    }

    private void Emit(Frame f)
    {
        f.Duration = _duration;
        if (IsTall) f.SampleAspectRatio = Out.Sar;
        Send(0, f);
    }

    /// <summary>The frame itself, then the field after it together with the first field of the next frame.</summary>
    private void Double(Frame cur, Frame next)
    {
        var first = Clone(cur);
        first.Flags |= FrameFlags.Interlaced;
        if (first.Pts != FFConst.NoPts) first.Pts *= 2;
        Send(0, first);
        bool nextTop = (next.Flags & FrameFlags.TopFieldFirst) != 0;
        var between = Weave(next, nextTop ? next : cur, nextTop ? cur : next);
        MarkFields(between, !nextTop);
        between.Duration = _duration;
        between.Pts = cur.Pts != FFConst.NoPts && next.Pts != FFConst.NoPts ? cur.Pts + next.Pts : FFConst.NoPts;
        Send(0, between);
    }

    /// <summary>Black for every second line; the alpha plane gets the same value as luma.</summary>
    private void Blacken(Frame f, int parity)
    {
        int max = (1 << Depth) - 1;
        bool full = In.ColorRange == ColorRange.Jpeg || In.PixelFormat is PixelFormat.Yuvj420p or PixelFormat.Yuvj422p or PixelFormat.Yuvj444p or PixelFormat.Yuvj440p or PixelFormat.Yuvj411p or PixelFormat.Gray;
        int black = (16 * max + 127) / 255;
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int v = p is 1 or 2 ? full ? max + 1 >> 1 : (128 * max + 127) / 255 : p == 0 && full ? 0 : black;
            int n = RowBytes(p), rows = Out.Desc.PlaneHeight(p, Out.Height);
            for (int y = parity; y < rows; y += 2) Pix.Fill(f.Row(p, y, n), v, Depth > 8);
        }
    }

    public override void Dispose() => _held?.Dispose();
}

/// <summary>Shows repeated fields as frames of their own.</summary>
internal sealed class RepeatFieldsFilter : FieldPairFilter
{
    private Frame? _field;
    private bool _bottomNext;

    protected override void OnFrame(int pad, Frame f)
    {
        bool repeat = f.RepeatPict != 0, topFirst = (f.Flags & FrameFlags.TopFieldFirst) != 0;
        if (topFirst == _bottomNext)
            Log.Write(LogLevel.Error, $"[{Instance} @ 0x0] Unexpected field flags: state={(_bottomNext ? 1 : 0)} top_field_first={(topFirst ? 1 : 0)} repeat_first_field={f.RepeatPict}");
        _bottomNext = topFirst == repeat;
        if (_field is null)
        {
            _field = NewLike(f);
            _field.Pts = FFConst.NoPts; // all woven frames have the properties of the first frame, but no time
            CopyField(_field, f, 0);
        }
        if (topFirst)
        {
            if (repeat) CopyField(_field, f, 0);
            Send(0, f);
            return;
        }
        // the bottom field comes first, so the top one before it is that of an earlier frame
        var o = Weave(_field, _field, f);
        Send(0, o);
        if (repeat)
        {
            Send(0, f);
            return;
        }
        CopyField(_field, f, 0);
        Graph.Recycle(f);
    }

    public override void Dispose() => _field?.Dispose();
}

/// <summary>Delays one field by a frame, always or where that gives the smoother picture.</summary>
internal sealed class PhaseFilter : FieldPairFilter
{
    private Frame? _prev;

    protected override void OnFrame(int pad, Frame f)
    {
        if (!Enabled || _prev is null)
        {
            Keep(f);
            Send(0, f);
            return;
        }
        char mode = Choose("ptbTBuUaA"[Options.I("mode")], f, _prev);
        var o = mode switch
        {
            't' => Weave(f, f, _prev),
            'b' => Weave(f, _prev, f),
            _ => Clone(f),
        };
        Keep(f);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Keep(Frame f)
    {
        if (_prev is { } old) Graph.Recycle(old);
        _prev = Clone(f);
    }

    private char Choose(char mode, Frame cur, Frame prev)
    {
        if (mode is 'a' or 'A')
        {
            if ((cur.Flags & FrameFlags.Interlaced) != 0) mode = (cur.Flags & FrameFlags.TopFieldFirst) != 0 ? 't' : 'b';
            else mode = 'p';
            if (Options.I("mode") == 8) mode = mode == 'p' ? 'U' : char.ToUpperInvariant(mode);
        }
        const double excluded = 65536;
        double p = mode is 'T' or 'B' or 'U' ? Roughness(cur, cur) : excluded;
        double t = mode is 'T' or 'u' or 'U' ? Roughness(cur, prev) : excluded;
        double b = mode is 'B' or 'u' or 'U' ? Roughness(prev, cur) : excluded;
        return mode is 'p' or 't' or 'b' ? mode : mode == 'u' ? t < b ? 't' : 'b' : t < b && t < p ? 't' : b < p ? 'b' : 'p';
    }

    /// <summary>Mean square of -1 4 -4 1 down the columns of the first plane with these two fields.</summary>
    private double Roughness(Frame top, Frame bottom)
    {
        int w = In.Width, h = In.Height, n = w * (Depth > 8 ? 2 : 1);
        if (h < 4) return 0;
        double sum = 0;
        for (int y = 1; y < h - 2; y++)
        {
            Frame here = (y & 1) == 0 ? top : bottom, there = (y & 1) == 0 ? bottom : top;
            ReadOnlySpan<byte> a = there.Row(0, y - 1, n), b = here.Row(0, y, n), c = there.Row(0, y + 1, n), d = here.Row(0, y + 2, n);
            sum += Depth > 8 ? Wide(a, b, c, d) : Narrow(a, b, c, d);
        }
        return sum / (25.0 * w * (h - 3)) / Math.Pow(4, Depth - 8);
    }

    private static long Narrow(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d)
    {
        b = b[..a.Length];
        c = c[..a.Length];
        d = d[..a.Length];
        long total = 0;
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
            while (x <= a.Length - 32)
            {
                // four squares of at most 1275 per lane and round
                var sum = Vector256<int>.Zero;
                for (int end = Math.Min(a.Length - 32, x + 32 * 256); x <= end; x += 32)
                {
                    var (a0, a1) = Vector256.Widen(Vector256.Create(a.Slice(x, 32)));
                    var (b0, b1) = Vector256.Widen(Vector256.Create(b.Slice(x, 32)));
                    var (c0, c1) = Vector256.Widen(Vector256.Create(c.Slice(x, 32)));
                    var (d0, d1) = Vector256.Widen(Vector256.Create(d.Slice(x, 32)));
                    var e0 = ((b0 - c0 << 2) + d0 - a0).AsInt16();
                    var e1 = ((b1 - c1 << 2) + d1 - a1).AsInt16();
                    sum += Pix.MulAdd(e0, e0) + Pix.MulAdd(e1, e1);
                }
                total += Vector256.Sum(Vector256.WidenLower(sum) + Vector256.WidenUpper(sum));
            }
        for (; x < a.Length; x++)
        {
            int e = 4 * (b[x] - c[x]) + d[x] - a[x];
            total += e * e;
        }
        return total;
    }

    private static double Wide(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c, ReadOnlySpan<byte> d)
    {
        int x = 0, n = a.Length / 2;
        var sum = Vector256<double>.Zero;
        for (; x <= n - 8; x += 8)
        {
            var e = (U16.Load8(b, x) - U16.Load8(c, x) << 2) + U16.Load8(d, x) - U16.Load8(a, x);
            var (lo, hi) = (Vector256.ConvertToDouble(Vector256.WidenLower(e)), Vector256.ConvertToDouble(Vector256.WidenUpper(e)));
            sum += lo * lo + hi * hi;
        }
        double total = Vector256.Sum(sum);
        for (; x < n; x++)
        {
            double e = 4 * (U16.Get(b, x) - U16.Get(c, x)) + U16.Get(d, x) - U16.Get(a, x);
            total += e * e;
        }
        return total;
    }

    public override void Dispose() => _prev?.Dispose();
}
