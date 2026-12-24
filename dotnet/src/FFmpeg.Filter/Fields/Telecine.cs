// Port of libavfilter/vf_decimate.c, vf_telecine.c, vf_detelecine.c, vf_repeatfields.c, vf_phase.c, vf_kerndeint.c, vf_tinterlace.c, vf_il.c
// (LGPL-2.1-or-later; vf_repeatfields.c, vf_phase.c, vf_kerndeint.c and vf_tinterlace.c: GPL-2.0-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterFieldsMore()
    {
        Add("decimate", static () => new DecimateFilter());
        Add("telecine", static () => new TelecineFilter());
        Add("detelecine", static () => new DetelecineFilter());
        Add("repeatfields", static () => new RepeatFieldsFilter());
        Add("phase", static () => new PhaseFilter());
        Add("kerndeint", static () => new KerndeintFilter());
        Add("tinterlace", static () => new TInterlaceFilter());
        Add("interlace", static () => new TInterlaceFilter());
        Add("il", static () => new IlFilter());
        RegisterDeinterlacers();
    }

    static partial void RegisterDeinterlacers();
}

public sealed class DecimateFilter : QueueFilter
{
    private int _cycle, _blockX, _blockY, _fid, _nx, _ny;
    private bool _ppsrc, _chroma, _mixed, _got0, _got1;
    private Frame?[] _queue = [], _clean = [];
    private long[] _max = [], _total = [], _diffs = [];
    private Frame? _last;
    private long _lastPts, _lastDuration, _startPts = FFConst.NoPts, _scThresh, _dupThresh;
    private Rational _tb, _nondec, _dec;

    protected internal override void Init()
    {
        (_cycle, _blockX, _blockY, _ppsrc, _chroma, _mixed) = (Options.I("cycle"), Options.I("blockx"), Options.I("blocky"), Options.B("ppsrc"), Options.B("chroma"), Options.B("mixed"));
        SetInputs(_ppsrc ? 2 : 1);
        if ((_blockX & _blockX - 1) != 0 || (_blockY & _blockY - 1) != 0) throw Invalid("blockx and blocky settings must be power of two");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var d = In.Desc;
        int w = In.Width, h = In.Height, max = (1 << Depth) - 1;
        if (_chroma && (_blockX / 2 >> d.Log2ChromaW == 0 || _blockY / 2 >> d.Log2ChromaH == 0)) throw Invalid("blockx and blocky are too small for the chroma subsampling");
        _scThresh = (long)((long)max * w * h * Options.D("scthresh") / 100);
        _dupThresh = (long)((long)max * _blockX * _blockY * Options.D("dupthresh") / 100);
        _nx = (w + _blockX / 2 - 1) / (_blockX / 2);
        _ny = (h + _blockY / 2 - 1) / (_blockY / 2);
        _diffs = new long[_nx * _ny];
        (_queue, _clean, _max, _total) = (new Frame?[_cycle], new Frame?[_cycle], new long[_cycle], new long[_cycle]);
        _tb = In.TimeBase;
        if (In.FrameRate.Num == 0 || In.FrameRate.Den == 0) throw Invalid("The input needs a constant frame rate; current rate of " + In.FrameRate + " is invalid");
        _nondec = In.FrameRate.Invert();
        _dec = _nondec * new Rational(_cycle, _cycle - 1);
        if (_mixed) o.TimeBase = FilterUtil.Gcd(_nondec, _dec);
        else
        {
            o.TimeBase = _dec;
            o.FrameRate = _dec.Invert();
        }
        var s = _ppsrc ? Inputs[1]! : In;
        (o.Width, o.Height) = (s.Width, s.Height);
    }

    private void Diffs(int slot, Frame a, Frame b)
    {
        Array.Clear(_diffs);
        var d = In.Desc;
        for (int p = 0; p < (_chroma && d.PlaneCount > 2 ? 3 : 1); p++)
        {
            int w = PlaneW(p), h = PlaneH(p), bx = _blockX / 2, by = _blockY / 2, size = Depth == 8 ? 1 : 2;
            if (p != 0)
            {
                bx >>= d.Log2ChromaW;
                by >>= d.Log2ChromaH;
            }
            for (int y = 0; y < h; y++)
            {
                Span<byte> r = a.Row(p, y, w * size), s = b.Row(p, y, w * size);
                var row = _diffs.AsSpan(y / by * _nx);
                for (int x = 0, i = 0; x < w; x += bx, i++)
                {
                    int n = Math.Min(w - x, bx) * size;
                    row[i] += (long)Pix.Sad(r.Slice(x * size, n), s.Slice(x * size, n), size == 2);
                }
            }
        }
        long max = -1, total = 0;
        for (int i = 0; i < _ny - 1; i++)
            for (int j = 0; j < _nx - 1; j++)
                max = Math.Max(max, _diffs[i * _nx + j] + _diffs[i * _nx + j + 1] + _diffs[(i + 1) * _nx + j] + _diffs[(i + 1) * _nx + j + 1]);
        foreach (long v in _diffs) total += v;
        (_max[slot], _total[slot]) = (max, total);
    }

    /// <summary>filter_frame; f is null when the end has been reached.</summary>
    private void Input(int pad, Frame? f)
    {
        ref var slot = ref (pad == 0 ? _queue : _clean)[_fid];
        slot?.Dispose();
        slot = f;
        if (pad == 0) _got0 = true; else _got1 = true;
        if (!_got0 || _ppsrc && !_got1) return;
        _got0 = _got1 = false;
        f = _queue[_fid];
        int drop = int.MinValue;
        if (f is not null)
        {
            var prev = _fid != 0 ? _queue[_fid - 1] : _last;
            if (prev is null) (_max[_fid], _total[_fid]) = (long.MaxValue, long.MaxValue);
            else Diffs(_fid, prev, f);
            if (++_fid != _cycle) return;
            _last?.Dispose();
            _last = Clone(f);
            _fid = 0;
            int lowest = 0, scene = -1, dup = -1;
            for (int i = 0; i < _cycle; i++)
            {
                if (_total[i] > _scThresh) scene = i;
                if (_max[i] < _max[lowest]) lowest = i;
            }
            if (_max[lowest] < _dupThresh) dup = lowest;
            drop = _mixed && dup < 0 ? -1 : scene >= 0 && dup < 0 ? scene : lowest;
        }
        for (int i = 0; i < _cycle && _queue[i] is { } q; i++)
        {
            _queue[i] = null;
            if (i == drop)
            {
                _clean[i]?.Dispose();
                _clean[i] = null;
                Graph.Recycle(q);
                continue;
            }
            if (q.Pts != FFConst.NoPts && _startPts == FFConst.NoPts) _startPts = MathUtil.RescaleQ(q.Pts, _tb, Out.TimeBase);
            if (_ppsrc)
            {
                Graph.Recycle(q);
                if (_clean[i] is not { } c) continue;
                q = c;
                _clean[i] = null;
            }
            q.Pts = _lastDuration != 0 ? _lastPts + _lastDuration : _startPts == FFConst.NoPts ? 0 : _startPts;
            q.Duration = _mixed ? Div(drop < 0 ? _nondec : _dec, Out.TimeBase).Num : 1;
            (_lastDuration, _lastPts) = (q.Duration, q.Pts);
            Send(0, q);
        }
    }

    protected override bool Step()
    {
        bool any = false;
        if (!_got0 && HasFrame(0))
        {
            Input(0, Take(0));
            any = true;
        }
        if (_ppsrc && !_got1 && HasFrame(1))
        {
            Input(1, Take(1));
            any = true;
        }
        if (any) return true;
        int end = !_got0 && Ended(0) ? 0 : _ppsrc && !_got1 && Ended(1) ? 1 : -1;
        if (end < 0) return false;
        if (_ppsrc) Input(1 - end, null);
        Input(end, null);
        SendEof(0, _lastPts);
        return false;
    }

    protected override bool Wants(int pad) => pad == 0 ? !_got0 : !_got1;

    public override void Dispose()
    {
        foreach (var f in _queue) f?.Dispose();
        foreach (var f in _clean) f?.Dispose();
        _last?.Dispose();
        base.Dispose();
    }
}

/// <summary>What telecine and detelecine have in common.</summary>
public abstract class PulldownFilter : VideoFilter
{
    protected string Pattern = "";
    protected int Pos, First, Digits, Sum, MaxDigit;
    protected Frame? Temp;
    protected bool Occupied;
    protected Rational PtsFactor;
    private Rational _unit;
    private long _start = FFConst.NoPts;

    protected internal override void Init()
    {
        (Pattern, First) = (Options.Str("pattern"), Options.I("first_field"));
        if (Pattern.Length == 0) throw FFmpegException.InvalidData("No pattern provided.");
        foreach (char c in Pattern)
        {
            if (!char.IsAsciiDigit(c)) throw FFmpegException.InvalidData("Provided pattern includes non-numeric characters.");
            Digits++;
            Sum += c - '0';
            MaxDigit = Math.Max(MaxDigit, c - '0');
        }
    }

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d => (d.Flags & (PixFmtFlags.Bitstream | PixFmtFlags.Palette)) == 0));

    protected internal override void ConfigureOutput(Link o)
    {
        if (In.FrameRate.Num == 0 || In.FrameRate.Den == 0) throw Invalid("The input needs a constant frame rate; current rate of " + In.FrameRate + " is invalid");
        o.FrameRate = In.FrameRate * PtsFactor.Invert();
        o.TimeBase = In.TimeBase * PtsFactor;
        if (o.TimeBase.Num <= 0 || o.TimeBase.Den <= 0) throw Invalid("invalid pattern");
        _unit = (o.FrameRate * o.TimeBase).Invert();
    }

    protected void Seen(Frame f)
    {
        if (_start == FFConst.NoPts) _start = f.Pts;
    }

    protected void Keep(Frame f)
    {
        if (Temp is not null) Graph.Recycle(Temp);
        Temp = Clone(f);
        Occupied = true;
    }

    /// <summary>A frame with field <paramref name="field"/> of a and the other one of b.</summary>
    protected Frame Weave(Frame a, Frame b, int field)
    {
        var o = NewVideo(In);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int n = In.Desc.LineSize(p, In.Width), h = PlaneH(p);
            for (int y = 0; y < h; y++) ((y & 1) == field ? a : b).Row(p, y, n).CopyTo(o.Row(p, y, n));
        }
        return o;
    }

    protected long NextPts() => (_start == FFConst.NoPts ? 0 : _start) + MathUtil.Rescale(Out.FrameCount, _unit.Num, _unit.Den);

    public override void Dispose() => Temp?.Dispose();
}

public sealed class TelecineFilter : PulldownFilter
{
    private const FrameFlags Fields = FrameFlags.Interlaced | FrameFlags.TopFieldFirst;
    private readonly FrameFlags[] _flags = new FrameFlags[5];
    private readonly Frame?[] _out = new Frame?[5];

    protected internal override void Init()
    {
        base.Init();
        PtsFactor = new(2 * Digits, Sum);
        if (Sum == 0) throw Invalid("empty pattern");
        Info($"Telecine pattern {Pattern} yields up to {(MaxDigit + 1) / 2} frames per frame, pts advance factor: {PtsFactor.Num}/{PtsFactor.Den}");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        Seen(f);
        int len = Pattern[Pos++] - '0', n = 0;
        if (Pos == Pattern.Length) Pos = 0;
        if (len == 0) { Graph.Recycle(f); return; }
        if (Occupied)
        {
            _out[n] = Weave(Temp!, f, First);
            _flags[n] = (_flags[n] | Fields) & ~(First != 0 ? FrameFlags.TopFieldFirst : 0);
            n++;
            len--;
            Occupied = false;
        }
        for (; len >= 2; len -= 2, n++)
        {
            _out[n] = Clone(f);
            // the C filter reuses its frames and only ever adds these flags
            _flags[n] |= f.Flags & Fields;
        }
        if (len >= 1) Keep(f);
        for (int i = 0; i < n; i++)
        {
            var o = _out[i]!;
            _out[i] = null;
            o.CopyProps(f);
            o.Flags = o.Flags & ~Fields | _flags[i];
            o.Pts = NextPts();
            Send(0, o);
        }
        Graph.Recycle(f);
    }
}

public sealed class DetelecineFilter : PulldownFilter
{
    private int _skip, _initLen;

    protected internal override void Init()
    {
        base.Init();
        PtsFactor = new(Sum, 2 * Digits);
        int start = Options.I("start_frame");
        if (start >= Sum) throw FFmpegException.InvalidData("Provided start_frame is too big.");
        for (int fields = 0; start != 0 && Pos < Pattern.Length;)
        {
            fields += Pattern[Pos++] - '0';
            if (fields >= 2 * start)
            {
                _initLen = fields - 2 * start;
                break;
            }
        }
        Info($"Detelecine pattern {Pattern} removes up to {(MaxDigit + 1) / 2} frames per frame, pts advance factor: {PtsFactor.Num}/{PtsFactor.Den}");
    }

    private int NextLength(int len)
    {
        while (len == 0 && Pos < Pattern.Length) len = Pattern[Pos++] - '0';
        if (Pos >= Pattern.Length) Pos = 0;
        return len;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        Seen(f);
        if (_skip >= 2)
        {
            _skip -= 2;
            Graph.Recycle(f);
            return;
        }
        if (_skip == 1)
        {
            Keep(f);
            _skip--;
            Graph.Recycle(f);
            return;
        }
        Frame? a = null, b = null;
        int len = _initLen;
        _initLen = 0;
        len = NextLength(len);
        if (len == 0) { Graph.Recycle(f); return; }
        if (len == 1 && Occupied)
        {
            Occupied = false;
            a = Clone(Temp!);
            len = NextLength(0);
        }
        if (Occupied)
        {
            b = Weave(f, Temp!, First);
            Occupied = false;
            if (len <= 2) Keep(f);
            len = len >= 3 ? len - 3 : 0;
        }
        else if (len >= 2)
        {
            b = Clone(f);
            len -= 2;
        }
        else if (len == 1)
        {
            b = Clone(f);
            Keep(f);
            len--;
        }
        if (len == 1 && Occupied)
        {
            len--;
            Occupied = false;
        }
        _skip = len;
        Emit(a, f);
        Emit(b, f);
        Graph.Recycle(f);
    }

    private void Emit(Frame? o, Frame f)
    {
        if (o is null) return;
        o.CopyProps(f);
        o.Pts = NextPts();
        Send(0, o);
    }
}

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
        if (_state == 0 && !tff || _state == 1 && tff) _state ^= 1;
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

    /// <summary>Squares of 4 * (a[y] - b[y + 1]) + a[y + 2] - b[y - 1]; 8-bit sums have 32 bits in C.</summary>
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
            sum = (uint)Vector256.Sum(s);
        }
        else
        {
            var s = Vector256<long>.Zero;
            for (; x <= w - 8; x += 8)
            {
                var t = (T.Load8(a, x) - T.Load8(b, x) << 2) + T.Load8(a2, x) - T.Load8(bp, x);
                var (l, h) = Vector256.Widen((t * t).AsUInt32());
                s += (l + h).AsInt64();
            }
            sum = Vector256.Sum(s);
        }
        for (; x < w; x++)
        {
            int t = (T.Get(a, x) - T.Get(b, x)) * 4 + T.Get(a2, x) - T.Get(bp, x);
            sum += (uint)(t * t);
        }
        return T.Size == 1 ? (uint)sum : sum;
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
        if (_mode is not (InterleaveTop or InterleaveBottom)) _flags &= ~(Vlpf | Cvlpf);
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
            int lines = PlaneH(p), n = PlaneW(p) * (wide ? 2 : 1);
            lines = (lines + (from == 0 ? 1 : 0)) / step;
            int s = from == 1 ? 1 : 0;
            for (int h = lines, d = to; h > 0; h--, s += step, d += 2)
            {
                Span<byte> a = src.Row(p, s, n), o = dst.Row(p, d, n);
                if ((_flags & (Vlpf | Cvlpf)) == 0) { a.CopyTo(o); continue; }
                int complex = (_flags & Cvlpf) != 0 ? 1 : 0, up = -1, down = 1;
                if (h >= lines - complex) up = 0;
                else if (h <= 1 + complex) down = 0;
                Span<byte> b = src.Row(p, s + up, n), c = src.Row(p, s + down, n);
                if (complex != 0)
                {
                    Span<byte> b2 = src.Row(p, s + 2 * up, n), c2 = src.Row(p, s + 2 * down, n);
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
                int field = (int)(Out.FrameCount & 1);
                CopyField(o, cur, 2, field);
                CopyField(o, _black!, 2, 1 - field);
                break;
            case InterleaveTop or InterleaveBottom:
                if ((_flags & BypassIl) != 0 && (cur.Flags & FrameFlags.Interlaced) != 0)
                {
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
                o.Pts = Rescale(o.Pts, _pre, Out.TimeBase);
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
        o.Pts = Rescale(o.Pts, _pre, Out.TimeBase);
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

public sealed class IlFilter : VideoFilter
{
    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d => !d.Has(PixFmtFlags.Palette)));

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        var d = In.Desc;
        for (int p = 0; p < d.PlaneCount; p++)
        {
            string c = d.Has(PixFmtFlags.Alpha) && p == d.PlaneCount - 1 && p > 0 ? "alpha" : p == 0 ? "luma" : "chroma";
            int mode = Options.I(c + "_mode"), n = d.LineSize(p, In.Width), h = c == "chroma" ? MathUtil.CeilRShift(In.Height, d.Log2ChromaH) : In.Height, m = h >> 1, a = Options.I(c + "_swap");
            for (int y = 0; y < m; y++)
                for (int k = 0; k < 2; k++)
                {
                    int full = 2 * y + (k ^ a);
                    var (s, t) = mode switch { 2 => (full, y + k * m), 1 => (y + k * m, full), _ => (full, 2 * y + k) };
                    f.Row(p, s, n).CopyTo(o.Row(p, t, n));
                }
            // C leaves the last line of an odd height undefined
            if ((h & 1) != 0) f.Row(p, h - 1, n).CopyTo(o.Row(p, h - 1, n));
        }
        Graph.Recycle(f);
        Send(0, o);
    }
}
