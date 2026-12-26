// The stereo3d filter. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi; ITU-R BT.601 for grey; E. Dubois, "A projection method to generate anaglyph stereo images" (ICASSP 2001),
// and the red/cyan, green/magenta and amber/blue matrices the author has published for it; the HDMI 1.4a frame packing structure
// (30 and 45 lines of active space). Sizes, aspect ratios, times and rounding were measured with the ffmpeg program.
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Takes the pictures of both eyes from one layout and puts them into another one.</summary>
internal sealed class Stereo3dFilter : VideoFilter
{
    private enum Layout { Anaglyph, Mono, Sides, Stacked, Frames, Rows, Checkers, Columns, Packed }

    /// <summary>A value of the options: the arrangement, whether the right eye comes first and whether the pictures were squeezed.</summary>
    private readonly record struct Mode(Layout Layout, bool RightFirst, bool Half = false);

    private const int FirstMono = 14;
    // values 14 to 32 of the options
    private static readonly Mode[] s_modes =
    [
        new(Layout.Mono, false), new(Layout.Mono, true), new(Layout.Rows, false), new(Layout.Rows, true), new(Layout.Sides, false), new(Layout.Sides, true),
        new(Layout.Sides, false, true), new(Layout.Sides, true, true), new(Layout.Stacked, false), new(Layout.Stacked, true), new(Layout.Stacked, false, true),
        new(Layout.Stacked, true, true), new(Layout.Frames, false), new(Layout.Frames, true), new(Layout.Checkers, false), new(Layout.Checkers, true),
        new(Layout.Columns, false), new(Layout.Columns, true), new(Layout.Packed, false),
    ];

    private Mode _in, _out;
    private bool _same;
    private int _eyeWidth, _eyeHeight, _gap;
    private int[] _matrix = [];
    private Frame? _held;
    private byte[] _lineL = [], _lineR = [];
    private int[] _steps = [];

    protected internal override void Init()
    {
        int i = Options.I("in"), o = Options.I("out");
        _in = s_modes[i - FirstMono];
        _out = o < FirstMono ? new(Layout.Anaglyph, false) : s_modes[o - FirstMono];
        _same = i == o;
        if (_out.Layout == Layout.Anaglyph) _matrix = Anaglyph(o);
    }

    protected internal override void QueryFormats()
    {
        if (_out.Layout == Layout.Anaglyph) SetFormats((int)PixelFormat.Rgb24, (int)PixelFormat.Bgr24);
        else base.QueryFormats();
    }

    /// <summary>Three rows (R, G, B) of factors for R, G, B of the left and of the right eye in 16.16.</summary>
    private static int[] Anaglyph(int mode)
    {
        double[] zero = [0, 0, 0], grey = [.299, .587, .114], r = [1, 0, 0], g = [0, 1, 0], b = [0, 0, 1];
        // which eye each output channel shows, for red/cyan, green/magenta, yellow/blue, red/blue and red/green glasses
        bool[] right = mode switch { < 4 => [false, true, true], < 8 => [true, false, true], < 12 => [true, true, false], _ => [false, true, true] };
        double[][] left = [zero, zero, zero], other = [zero, zero, zero], own = [r, g, b];
        switch (mode)
        {
            case 3:
                left = [[.456, .500, .176], [-.040, -.038, -.016], [-.015, -.021, -.005]];
                other = [[-.043, -.088, -.002], [.378, .734, -.018], [-.072, -.113, 1.226]];
                break;
            case 7:
                left = [[-.062, -.158, -.039], [.284, .668, .143], [-.015, -.027, .021]];
                other = [[.529, .705, .024], [-.016, -.015, -.065], [.009, .075, .937]];
                break;
            case 11:
                left = [[1.062, -.205, .299], [-.026, .908, .068], [-.038, -.173, .022]];
                other = [[-.016, -.123, -.017], [.006, .062, -.017], [.094, .185, .911]];
                break;
            default:
                // grey for all channels, for the single channel of its eye ("half colour") or for none
                int kind = mode >= 12 ? 0 : mode & 3;
                for (int c = 0; c < 3; c++)
                {
                    bool alone = Array.FindAll(right, x => x == right[c]).Length == 1;
                    if (mode == 12 && c == 1 || mode == 13 && c == 2) continue;
                    (right[c] ? other : left)[c] = kind == 0 || kind == 1 && alone ? grey : own[c];
                }
                break;
        }
        var m = new int[18];
        for (int c = 0; c < 3; c++)
            for (int k = 0; k < 3; k++) (m[6 * c + k], m[6 * c + 3 + k]) = (Fixed(left[c][k]), Fixed(other[c][k]));
        // two factors differ by one unit from the rounded values, as measured
        if (mode == 7) m[1]++;
        if (mode == 11) m[3]++;
        return m;

        static int Fixed(double v) => (int)Math.Floor(v * 65536 + .5);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var l = In;
        int w = l.Width, h = l.Height, cw = PlaneW(l, 1), ch = PlaneH(l, 1);
        (_eyeWidth, _eyeHeight) = (w, h);
        if (_in.Layout is Layout.Sides or Layout.Columns)
        {
            if (((w | cw) & 1) != 0) throw Invalid((cw & 1) != 0 && cw != w ? "chroma width must be even" : "width must be even");
            _eyeWidth = w / 2;
        }
        else if (_in.Layout is Layout.Stacked or Layout.Rows)
        {
            if (((h | ch) & 1) != 0) throw Invalid((ch & 1) != 0 && ch != h ? "chroma height must be even" : "height must be even");
            _eyeHeight = h / 2;
        }
        Rational rate = o.FrameRate, tb = o.TimeBase, sar = o.Sar;
        if (_in.Layout == Layout.Frames) (rate, tb) = (new(rate.Num, rate.Den * 2), new(tb.Num * 2, tb.Den));
        if (_out.Layout == Layout.Frames) (rate, tb) = (new(rate.Num * 2, rate.Den), new(tb.Num, tb.Den * 2));
        (o.FrameRate, o.TimeBase) = (rate, tb);
        if (_same) return;
        if (_in.Half) sar = _in.Layout == Layout.Sides ? new(sar.Num * 2, sar.Den) : new(sar.Num, sar.Den * 2);
        if (_out.Half) sar = _out.Layout == Layout.Sides ? new(sar.Num, sar.Den * 2) : new(sar.Num * 2, sar.Den);
        o.Sar = sar;
        (o.Width, o.Height) = (_eyeWidth, _eyeHeight);
        if (_out.Layout is Layout.Sides or Layout.Columns or Layout.Checkers) o.Width *= 2;
        else if (_out.Layout is Layout.Stacked or Layout.Rows or Layout.Packed) o.Height *= 2;
        // checkers from rows show every line of an eye twice
        if (_out.Layout == Layout.Checkers && _in.Layout == Layout.Rows) o.Height *= 2;
        if (_out.Layout == Layout.Packed)
        {
            if (_eyeHeight is not (720 or 1080)) throw Invalid("Only 720 and 1080 height supported");
            _gap = _eyeHeight / 24;
            o.Height += _gap;
        }
        _steps = new int[l.Desc.PlaneCount];
        for (int p = 0; p < _steps.Length; p++) _steps[p] = FilterUtil.PixelStep(l.Desc, p);
        (_lineL, _lineR) = (new byte[l.Desc.LineSize(0, w)], new byte[l.Desc.LineSize(0, w)]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_same)
        {
            Send(0, f);
            return;
        }
        if (_in.Layout == Layout.Frames)
        {
            if (_held is null)
            {
                _held = f;
                return;
            }
            Frame first = _held;
            _held = null;
            if (_out.Layout == Layout.Frames)
            {
                // both pictures change places, their times do not
                (first.Pts, f.Pts, first.Duration, f.Duration) = (f.Pts, first.Pts, f.Duration, first.Duration);
                Send(0, f);
                Send(0, first);
                return;
            }
            var o = NewLike(first);
            if (o.Pts != FFConst.NoPts) o.Pts /= 2;
            Finish(o, _in.RightFirst ? f : first, _in.RightFirst ? first : f);
            Graph.Recycle(first);
            Graph.Recycle(f);
            return;
        }
        if (_out.Layout == Layout.Frames)
        {
            // the second picture's time is half-way to the next frame, so a frame waits for that
            if (_held is { } cur)
            {
                for (int i = 0; i < 2; i++)
                {
                    var o = NewLike(cur);
                    o.Pts = cur.Pts == FFConst.NoPts || f.Pts == FFConst.NoPts ? FFConst.NoPts : cur.Pts + (i == 0 ? cur : f).Pts;
                    CopyEye(o, cur, i == 1 != _out.RightFirst);
                    o.SampleAspectRatio = Out.Sar;
                    Send(0, o);
                }
                Graph.Recycle(cur);
            }
            _held = f;
            return;
        }
        Finish(NewLike(f), f, f);
        Graph.Recycle(f);
    }

    private void Finish(Frame o, Frame left, Frame right)
    {
        o.SampleAspectRatio = Out.Sar;
        switch (_out.Layout)
        {
            case Layout.Mono: CopyEye(o, _out.RightFirst ? right : left, _out.RightFirst); break;
            case Layout.Anaglyph: Mix(o, left, right); break;
            default: Arrange(o, left, right); break;
        }
        Send(0, o);
    }

    private int EyeBytes(int plane) => PlaneW(plane) * _steps[plane] / (_in.Layout is Layout.Sides or Layout.Columns ? 2 : 1);
    private int EyeRows(int plane) => _in.Layout is Layout.Stacked or Layout.Rows ? PlaneH(plane) / 2 : PlaneH(plane);

    /// <summary>A row of one eye's picture, in the frame if possible.</summary>
    private ReadOnlySpan<byte> EyeRow(Frame f, int plane, int y, bool right, byte[] buffer)
    {
        int n = EyeBytes(plane), second = right != _in.RightFirst ? 1 : 0;
        switch (_in.Layout)
        {
            case Layout.Sides: return f.Row(plane, y, 2 * n).Slice(second * n, n);
            case Layout.Stacked: return f.Row(plane, y + second * EyeRows(plane), n);
            case Layout.Rows: return f.Row(plane, 2 * y + second, n);
            case Layout.Columns:
                var d = buffer.AsSpan(0, n);
                Split(f.Row(plane, y, 2 * n), d, _steps[plane], second);
                return d;
            default: return f.Row(plane, y, n);
        }
    }

    private void CopyEye(Frame o, Frame f, bool right)
    {
        for (int p = 0; p < o.PlaneCount; p++)
            for (int y = 0; y < EyeRows(p); y++) EyeRow(f, p, y, right, _lineL).CopyTo(o.Row(p, y, EyeBytes(p)));
    }

    private void Arrange(Frame o, Frame left, Frame right)
    {
        var layout = _out.Layout;
        for (int p = 0; p < o.PlaneCount; p++)
        {
            int n = EyeBytes(p), rows = EyeRows(p), step = _steps[p];
            if (layout == Layout.Packed)
            {
                int sy = p is 1 or 2 ? In.Desc.Log2ChromaH : 0, second = _eyeHeight + _gap >> sy;
                for (int y = rows; y < second; y++) o.Row(p, y, n).Clear();
                for (int y = 0; y < rows; y++)
                {
                    EyeRow(left, p, y, false, _lineL).CopyTo(o.Row(p, y, n));
                    EyeRow(right, p, y, true, _lineL).CopyTo(o.Row(p, y + second, n));
                }
                continue;
            }
            bool twice = layout == Layout.Checkers && _in.Layout == Layout.Rows;
            int lines = twice ? Out.Desc.PlaneHeight(p, Out.Height) : rows;
            for (int y = 0; y < lines; y++)
            {
                int from = twice ? y >> 1 : y;
                ReadOnlySpan<byte> a = EyeRow(left, p, from, false, _lineL), b = EyeRow(right, p, from, true, _lineR);
                if (_out.RightFirst != (layout == Layout.Checkers && (y & 1) != 0))
                {
                    var t = a;
                    a = b;
                    b = t;
                }
                switch (layout)
                {
                    case Layout.Sides:
                        var d = o.Row(p, y, 2 * n);
                        a.CopyTo(d);
                        b.CopyTo(d[n..]);
                        break;
                    case Layout.Stacked:
                        a.CopyTo(o.Row(p, y, n));
                        b.CopyTo(o.Row(p, y + rows, n));
                        break;
                    case Layout.Rows:
                        a.CopyTo(o.Row(p, 2 * y, n));
                        b.CopyTo(o.Row(p, 2 * y + 1, n));
                        break;
                    default:
                        Join(a, b, o.Row(p, y, 2 * n), step);
                        break;
                }
            }
        }
    }

    /// <summary>Every second pixel of a row.</summary>
    private static void Split(ReadOnlySpan<byte> s, Span<byte> d, int step, int second)
    {
        s = s[(second * step)..];
        if (step == 1)
        {
            for (int x = 0; x < d.Length; x++) d[x] = s[2 * x];
            return;
        }
        for (int x = 0; x < d.Length; x += step) s.Slice(2 * x, step).CopyTo(d.Slice(x, step));
    }

    /// <summary>The pixels of two rows in turn.</summary>
    private static void Join(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d, int step)
    {
        int x = 0;
        if (step is 1 or 2 or 4 or 8)
            for (; x <= a.Length - 16; x += 16)
            {
                Vector128<byte> p = Vector128.Create(a.Slice(x, 16)), q = Vector128.Create(b.Slice(x, 16));
                var (lo, hi) = step switch
                {
                    1 => (Low(p, q), High(p, q)),
                    2 => (Vector128.Shuffle(p, s_pairLow) & s_evenPairs | Vector128.Shuffle(q, s_pairLow) & ~s_evenPairs,
                        Vector128.Shuffle(p, s_pairHigh) & s_evenPairs | Vector128.Shuffle(q, s_pairHigh) & ~s_evenPairs),
                    4 => (Vector128.Create(p.AsUInt32()[0], q.AsUInt32()[0], p.AsUInt32()[1], q.AsUInt32()[1]).AsByte(),
                        Vector128.Create(p.AsUInt32()[2], q.AsUInt32()[2], p.AsUInt32()[3], q.AsUInt32()[3]).AsByte()),
                    _ => (Vector128.Create(p.GetLower(), q.GetLower()), Vector128.Create(p.GetUpper(), q.GetUpper())),
                };
                lo.CopyTo(d[(2 * x)..]);
                hi.CopyTo(d[(2 * x + 16)..]);
            }
        for (; x < a.Length; x += step)
        {
            a.Slice(x, step).CopyTo(d.Slice(2 * x, step));
            b.Slice(x, step).CopyTo(d.Slice(2 * x + step, step));
        }

        static Vector128<byte> Low(Vector128<byte> p, Vector128<byte> q) => (Vector128.WidenLower(p) | Vector128.WidenLower(q) << 8).AsByte();
        static Vector128<byte> High(Vector128<byte> p, Vector128<byte> q) => (Vector128.WidenUpper(p) | Vector128.WidenUpper(q) << 8).AsByte();
    }

    private static readonly Vector128<byte> s_pairLow = Vector128.Create((byte)0, 1, 0, 1, 2, 3, 2, 3, 4, 5, 4, 5, 6, 7, 6, 7);
    private static readonly Vector128<byte> s_pairHigh = Vector128.Create((byte)8, 9, 8, 9, 10, 11, 10, 11, 12, 13, 12, 13, 14, 15, 14, 15);
    private static readonly Vector128<byte> s_evenPairs = Vector128.Create(0x0000ffffu).AsByte();

    /// <summary>Each output channel is a weighted sum of both eyes' channels.</summary>
    private void Mix(Frame o, Frame left, Frame right)
    {
        int n = EyeBytes(0);
        bool bgr = In.PixelFormat == PixelFormat.Bgr24;
        int ri = bgr ? 2 : 0, bi = 2 - ri;
        ReadOnlySpan<int> m = _matrix;
        for (int y = 0; y < _eyeHeight; y++)
        {
            ReadOnlySpan<byte> l = EyeRow(left, 0, y, false, _lineL), r = EyeRow(right, 0, y, true, _lineR);
            var d = o.Row(0, y, n);
            int x = 0;
            if (Avx2.IsSupported) x = MixRow(l, r, d, ri);
            for (; x < n; x += 3)
            {
                int lr = l[x + ri], lg = l[x + 1], lb = l[x + bi], rr = r[x + ri], rg = r[x + 1], rb = r[x + bi];
                d[x + ri] = MathUtil.ClipUInt8(m[0] * lr + m[1] * lg + m[2] * lb + m[3] * rr + m[4] * rg + m[5] * rb >> 16);
                d[x + 1] = MathUtil.ClipUInt8(m[6] * lr + m[7] * lg + m[8] * lb + m[9] * rr + m[10] * rg + m[11] * rb >> 16);
                d[x + bi] = MathUtil.ClipUInt8(m[12] * lr + m[13] * lg + m[14] * lb + m[15] * rr + m[16] * rg + m[17] * rb >> 16);
            }
        }
    }

    private int MixRow(ReadOnlySpan<byte> l, ReadOnlySpan<byte> r, Span<byte> d, int ri)
    {
        ReadOnlySpan<int> m = _matrix;
        // each lane: four pixels of three bytes, one channel to the low byte of four ints
        var first = Lanes(0);
        var second = Lanes(1);
        var third = Lanes(2);
        var (pr, pb) = ri == 0 ? (first, third) : (third, first);
        var (max, zero) = (Vector256.Create(255), Vector256<int>.Zero);
        var gather = Vector256.Create(Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255), Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255));
        var (rows0, rows1, rows2) = (Row(m, 0), Row(m, 6), Row(m, 12));
        int x = 0;
        for (; x <= d.Length - 28; x += 24)
        {
            var a = Vector256.Create(Vector128.Create(l.Slice(x, 16)), Vector128.Create(l.Slice(x + 12, 16)));
            var b = Vector256.Create(Vector128.Create(r.Slice(x, 16)), Vector128.Create(r.Slice(x + 12, 16)));
            Vector256<int> lr = Avx2.Shuffle(a, pr).AsInt32(), lg = Avx2.Shuffle(a, second).AsInt32(), lb = Avx2.Shuffle(a, pb).AsInt32();
            Vector256<int> rr = Avx2.Shuffle(b, pr).AsInt32(), rg = Avx2.Shuffle(b, second).AsInt32(), rb = Avx2.Shuffle(b, pb).AsInt32();
            var or = Sum(rows0, lr, lg, lb, rr, rg, rb);
            var og = Sum(rows1, lr, lg, lb, rr, rg, rb);
            var ob = Sum(rows2, lr, lg, lb, rr, rg, rb);
            var v = Avx2.Shuffle(((ri == 0 ? or : ob) | og << 8 | (ri == 0 ? ob : or) << 16).AsByte(), gather);
            v.GetLower().CopyTo(d[x..]);
            v.GetUpper().CopyTo(d[(x + 12)..]);
        }
        return x;

        Vector256<int> Sum((Vector256<int>, Vector256<int>, Vector256<int>, Vector256<int>, Vector256<int>, Vector256<int>) k,
            Vector256<int> lr, Vector256<int> lg, Vector256<int> lb, Vector256<int> rr, Vector256<int> rg, Vector256<int> rb) =>
            Vector256.Min(Vector256.Max(lr * k.Item1 + lg * k.Item2 + lb * k.Item3 + rr * k.Item4 + rg * k.Item5 + rb * k.Item6 >> 16, zero), max);

        static (Vector256<int>, Vector256<int>, Vector256<int>, Vector256<int>, Vector256<int>, Vector256<int>) Row(ReadOnlySpan<int> m, int i) =>
            (Vector256.Create(m[i]), Vector256.Create(m[i + 1]), Vector256.Create(m[i + 2]), Vector256.Create(m[i + 3]), Vector256.Create(m[i + 4]), Vector256.Create(m[i + 5]));

        static Vector256<byte> Lanes(int c)
        {
            var v = Vector128.Create(0xffffff00u | (uint)c, 0xffffff00u | (uint)(c + 3), 0xffffff00u | (uint)(c + 6), 0xffffff00u | (uint)(c + 9)).AsByte();
            return Vector256.Create(v, v);
        }
    }

    public override void Dispose() => _held?.Dispose();
}
