// Port of libavfilter/vf_decimate.c, vf_telecine.c, vf_detelecine.c and vf_il.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterFieldsMore()
    {
        Add("decimate", static () => new DecimateFilter());
        Add("telecine", static () => new TelecineFilter());
        Add("detelecine", static () => new DetelecineFilter());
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
            int left = Avx2.IsSupported && bx >= 8 ? w & ~31 : 0;
            if (left > 0) Columns(a, b, p, h, left, bx, by, size == 2);
            for (int y = 0; y < h && left < w; y++)
            {
                Span<byte> r = a.Row(p, y, w * size), s = b.Row(p, y, w * size);
                var row = _diffs.AsSpan(y / by * _nx);
                for (int x = left, i = left / bx; x < w; x = (x & -bx) + bx, i++)
                {
                    int n = Math.Min(w - x, bx - (x & bx - 1)) * size;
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

    /// <summary>The differences of the first <paramref name="end"/> samples of all rows, 32 columns at a time.</summary>
    private void Columns(Frame a, Frame b, int p, int h, int end, int bx, int by, bool wide)
    {
        int shift = BitOperations.Log2((uint)bx), sa = a.Stride(p), sb = b.Stride(p);
        ReadOnlySpan<byte> da = a.Data(p), db = b.Data(p);
        for (int y = 0, n = 0; y < h; y += by, n++)
        {
            var row = _diffs.AsSpan(n * _nx, _nx);
            int last = Math.Min(y + by, h);
            for (int x = 0; x < end; x += 32)
            {
                var sum = Vector256<ulong>.Zero;
                if (wide)
                    for (int i = y; i < last; i++)
                    {
                        var r = da.Slice(i * sa + 2 * x, 64);
                        var s = db.Slice(i * sb + 2 * x, 64);
                        var v = Avx2.PermuteVar8x32(Avx2.HorizontalAdd(Halves(r, s), Halves(r[32..], s[32..])).AsUInt32(), Vector256.Create(0u, 1, 4, 5, 2, 3, 6, 7)).AsUInt64();
                        sum += (v & Vector256.Create(0xFFFFFFFFul)) + (v >>> 32);
                    }
                else for (int i = y; i < last; i++)
                    sum += Avx2.SumAbsoluteDifferences(Vector256.Create(da.Slice(i * sa + x, 32)), Vector256.Create(db.Slice(i * sb + x, 32))).AsUInt64();
                if (bx >= 32) { row[x >> shift] += (long)Vector256.Sum(sum); continue; }
                row[x >> shift] += (long)sum[0];
                row[x + 8 >> shift] += (long)sum[1];
                row[x + 16 >> shift] += (long)sum[2];
                row[x + 24 >> shift] += (long)sum[3];
            }
        }

        // differences of 16 samples of 16 bits, neighbours added
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Halves(ReadOnlySpan<byte> r, ReadOnlySpan<byte> s)
        {
            var (x, y) = (Vector256.Create(r[..32]).AsUInt16(), Vector256.Create(s[..32]).AsUInt16());
            var d = (Vector256.Max(x, y) - Vector256.Min(x, y)).AsUInt32();
            return ((d >>> 16) + (d & Vector256.Create(0xFFFFu))).AsInt32();
        }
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
        if (Pattern.Length == 0) throw SharpFFException.InvalidData("No pattern provided.");
        foreach (char c in Pattern)
        {
            if (!char.IsAsciiDigit(c)) throw SharpFFException.InvalidData("Provided pattern includes non-numeric characters.");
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
        if (start >= Sum) throw SharpFFException.InvalidData("Provided start_frame is too big.");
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
