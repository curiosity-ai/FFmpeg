// Port of libavfilter/vf_w3fdif.c, w3fdifdsp.c and vf_estdif.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterDeinterlacers()
    {
        Add("w3fdif", static () => new W3fdifFilter());
        Add("estdif", static () => new EstdifFilter());
        Add("fieldmatch", static () => new FieldMatchFilter());
        RegisterFieldsEnd();
    }

    static partial void RegisterFieldsEnd();
}

public sealed class W3fdifFilter : VideoFilter
{
    private Frame? _prev, _cur, _next;
    private bool _field;
    private int[] _work = [];

    protected internal override void ConfigureOutput(Link o)
    {
        if (In.Height < 3 || PlaneH(1) < 2) throw Invalid("Video of less than 3 lines is not supported");
        o.TimeBase = In.TimeBase * new Rational(1, 2);
        if (Options.I("mode") != 0) o.FrameRate = In.FrameRate * new Rational(2, 1);
        _work = new int[In.Width];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_prev is not null) Graph.Recycle(_prev);
        (_prev, _cur, _next) = (_cur, _next, f);
        _cur ??= Clone(f);
        if (_prev is null) return;
        if (!Enabled || Options.I("deint") != 0 && (_cur.Flags & FrameFlags.Interlaced) == 0)
        {
            var c = Clone(_cur);
            Graph.Recycle(_prev);
            _prev = null;
            if (c.Pts != FFConst.NoPts) c.Pts *= 2;
            Send(0, c);
            return;
        }
        Output(false);
        if (Options.I("mode") != 0) Output(true);
    }

    private void Output(bool second)
    {
        var o = NewLike(_cur!);
        o.Flags &= ~FrameFlags.Interlaced;
        if (!second) { if (o.Pts != FFConst.NoPts) o.Pts *= 2; }
        else o.Pts = _next!.Pts != FFConst.NoPts && _cur!.Pts != FFConst.NoPts ? _cur.Pts + _next.Pts : FFConst.NoPts;
        int parity = Options.I("parity");
        bool tff = _field == (parity == -1 ? (_cur!.Flags & FrameFlags.Interlaced) == 0 || (_cur.Flags & FrameFlags.TopFieldFirst) != 0 : parity == 0);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
            if (Depth <= 8) Plane<U8>(o, _cur!, _field ? _next! : _prev!, p, tff);
            else Plane<U16>(o, _cur!, _field ? _next! : _prev!, p, tff);
        if (Options.I("mode") != 0) _field = !_field;
        Send(0, o);
    }

    private static ReadOnlySpan<short> Low => [16384, 16384, 0, 0, -852, 17236, 17236, -852];
    private static ReadOnlySpan<short> High => [-2048, 4096, -2048, 0, 0, 1016, -3801, 5570, -3801, 1016];

    private void Plane<T>(Frame o, Frame cur, Frame adj, int p, bool tff) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size, filter = Options.I("filter"), max = ((1 << Depth) - 1) * 256 * 128;
        // the vectors add up to four samples in signed 16 bits
        bool fused = Avx2.IsSupported && Depth <= 12;
        for (int y = tff ? 1 : 0; y < h; y += 2) cur.Row(p, y, n).CopyTo(o.Row(p, y, n));
        for (int y = tff ? 0 : 1; y < h; y += 2)
        {
            int x = !fused ? 0 : filter == 0 ? Simple<T>(cur, adj, p, y, h, o.Row(p, y, n)) : Complex<T>(cur, adj, p, y, h, o.Row(p, y, n)), at = x * T.Size;
            if (x == w) continue;
            var work = _work.AsSpan(0, w - x);
            work.Clear();
            int lows = filter == 0 ? 2 : 4, highs = filter == 0 ? 3 : 5;
            for (int j = 0; j < lows; j += 2)
                Add2<T>(work, cur.Row(p, Wrap(y + 1 + 2 * j - lows, h), n)[at..], cur.Row(p, Wrap(y + 3 + 2 * j - lows, h), n)[at..], Low[4 * filter + j], Low[4 * filter + j + 1]);
            for (int j = 0; j < highs; j++)
            {
                int c = High[5 * filter + j], r = Wrap(y + 1 + 2 * j - highs, h);
                Add2<T>(work, cur.Row(p, r, n)[at..], adj.Row(p, r, n)[at..], c, c);
            }
            Scale<T>(work, o.Row(p, y, n)[at..], max);
        }
    }

    // One pass over all rows of a filter for up to 12 bits. The coefficients are symmetric: rows with the same one are added first. Every row is cut to the
    // same length, so that one bounds check is enough for all of them. Both return the number of samples done.

    private int Simple<T>(Frame cur, Frame adj, int p, int y, int h, Span<byte> d) where T : struct, IPix
    {
        int n = d.Length, x = 0, r0 = Wrap(y - 2, h), r2 = Wrap(y + 2, h);
        ReadOnlySpan<byte> l0 = cur.Row(p, Wrap(y - 1, h), n)[..n], l1 = cur.Row(p, Wrap(y + 1, h), n)[..n];
        ReadOnlySpan<byte> a0 = cur.Row(p, r0, n)[..n], a1 = cur.Row(p, y, n)[..n], a2 = cur.Row(p, r2, n)[..n], b0 = adj.Row(p, r0, n)[..n], b1 = adj.Row(p, y, n)[..n], b2 = adj.Row(p, r2, n)[..n];
        Vector256<short> c0 = Both(16384, -2048), c1 = Both(4096, 0), max = Vector256.Create((short)((1 << Depth) - 1));
        for (; x <= n - 16 * T.Size; x += 16 * T.Size)
        {
            var low = Load<T>(l0, x) + Load<T>(l1, x);
            var outer = Load<T>(a0, x) + Load<T>(a2, x) + Load<T>(b0, x) + Load<T>(b2, x);
            var mid = Load<T>(a1, x) + Load<T>(b1, x);
            var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(low, outer), c0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(mid, mid), c1);
            var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(low, outer), c0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(mid, mid), c1);
            Store<T>(d, x, lo, hi, max);
        }
        return x / T.Size;
    }

    private int Complex<T>(Frame cur, Frame adj, int p, int y, int h, Span<byte> d) where T : struct, IPix
    {
        int n = d.Length, x = 0, r0 = Wrap(y - 4, h), r1 = Wrap(y - 2, h), r3 = Wrap(y + 2, h), r4 = Wrap(y + 4, h);
        ReadOnlySpan<byte> l0 = cur.Row(p, Wrap(y - 3, h), n)[..n], l1 = cur.Row(p, Wrap(y - 1, h), n)[..n], l2 = cur.Row(p, Wrap(y + 1, h), n)[..n], l3 = cur.Row(p, Wrap(y + 3, h), n)[..n];
        ReadOnlySpan<byte> a0 = cur.Row(p, r0, n)[..n], a1 = cur.Row(p, r1, n)[..n], a2 = cur.Row(p, y, n)[..n], a3 = cur.Row(p, r3, n)[..n], a4 = cur.Row(p, r4, n)[..n];
        ReadOnlySpan<byte> b0 = adj.Row(p, r0, n)[..n], b1 = adj.Row(p, r1, n)[..n], b2 = adj.Row(p, y, n)[..n], b3 = adj.Row(p, r3, n)[..n], b4 = adj.Row(p, r4, n)[..n];
        Vector256<short> c0 = Both(-852, 17236), c1 = Both(1016, -3801), c2 = Both(5570, 0), max = Vector256.Create((short)((1 << Depth) - 1));
        for (; x <= n - 16 * T.Size; x += 16 * T.Size)
        {
            Vector256<short> far = Load<T>(l0, x) + Load<T>(l3, x), near = Load<T>(l1, x) + Load<T>(l2, x);
            var outer = Load<T>(a0, x) + Load<T>(a4, x) + Load<T>(b0, x) + Load<T>(b4, x);
            var inner = Load<T>(a1, x) + Load<T>(a3, x) + Load<T>(b1, x) + Load<T>(b3, x);
            var mid = Load<T>(a2, x) + Load<T>(b2, x);
            var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(far, near), c0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(outer, inner), c1) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(mid, mid), c2);
            var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(far, near), c0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(outer, inner), c1) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(mid, mid), c2);
            Store<T>(d, x, lo, hi, max);
        }
        return x / T.Size;
    }

    private static Vector256<short> Both(int a, int b) => Vector256.Create(a & 0xffff | b << 16).AsInt16();

    /// <summary>16 samples at byte x.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load<T>(ReadOnlySpan<byte> s, int x) where T : struct, IPix =>
        T.Size == 1 ? Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(x, 16))) : Vector256.Create(s.Slice(x, 32)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<T>(Span<byte> d, int x, Vector256<int> lo, Vector256<int> hi, Vector256<short> max) where T : struct, IPix
    {
        var v = Avx2.PackSignedSaturate(lo >> 15, hi >> 15);
        if (T.Size == 1) Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).CopyTo(d.Slice(x, 16));
        else Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), max).AsByte().CopyTo(d.Slice(x, 32));
    }

    private static int Wrap(int y, int h)
    {
        while (y < 0) y += 2;
        while (y >= h) y -= 2;
        return y;
    }

    private static void Add2<T>(Span<int> work, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int ca, int cb) where T : struct, IPix
    {
        int x = 0;
        if (T.Size == 1 && Avx2.IsSupported)
        {
            var c = Vector256.Create((ca & 0xffff) | cb << 16).AsInt16();
            for (; x <= work.Length - 16; x += 16)
            {
                var u = Vector128.Create(a.Slice(x, 16));
                var v = Vector128.Create(b.Slice(x, 16));
                var d = work.Slice(x, 16);
                (Vector256.Create((ReadOnlySpan<int>)d) + Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Sse2.UnpackLow(u, v)), c)).CopyTo(d);
                var e = d[8..];
                (Vector256.Create((ReadOnlySpan<int>)e) + Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(Sse2.UnpackHigh(u, v)), c)).CopyTo(e);
            }
        }
        Vector256<int> va = Vector256.Create(ca), vb = Vector256.Create(cb);
        for (; x <= work.Length - 8; x += 8)
        {
            var d = work.Slice(x, 8);
            (Vector256.Create((ReadOnlySpan<int>)d) + T.Load8(a, x) * va + T.Load8(b, x) * vb).CopyTo(d);
        }
        for (; x < work.Length; x++) work[x] += T.Get(a, x) * ca + T.Get(b, x) * cb;
    }

    private static void Scale<T>(ReadOnlySpan<int> work, Span<byte> d, int max) where T : struct, IPix
    {
        int x = 0;
        for (; x <= work.Length - 8; x += 8) T.Store8(d, x, Vector256.Min(Vector256.Max(Vector256.Create(work.Slice(x, 8)), Vector256<int>.Zero), Vector256.Create(max)) >>> 15);
        for (; x < work.Length; x++) T.Put(d, x, Math.Clamp(work[x], 0, max) >> 15);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_cur is not null)
        {
            var n = Clone(_next!);
            n.Pts = _next!.Pts * 2 - _cur.Pts;
            OnFrame(0, n);
        }
        base.OnEof(pad, pts);
    }

    public override void Dispose()
    {
        _prev?.Dispose();
        _cur?.Dispose();
        _next?.Dispose();
    }
}

/// <summary>Deinterlacers that need only one frame, but the timestamp of the next one.</summary>
public abstract class DelayedDeinterlacer : VideoFilter
{
    private Frame? _prev;
    protected bool Field;
    protected abstract bool BothFields { get; }
    protected abstract bool ScaleDuration { get; }

    protected abstract void Deinterlace(Frame dst, Frame src);

    private void Output(Frame src, long pts, long duration)
    {
        var o = NewLike(src);
        o.Flags &= ~FrameFlags.Interlaced;
        o.Pts = pts;
        if (ScaleDuration) o.Duration = duration;
        Deinterlace(o, src);
        if (BothFields) Field = !Field;
        Send(0, o);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var p = _prev;
        _prev = f;
        if (p is null) return;
        if (!Enabled || Options.I("deint") != 0 && (p.Flags & FrameFlags.Interlaced) == 0)
        {
            p.Pts *= 2;
            if (ScaleDuration) p.Duration *= 2;
            Send(0, p);
            return;
        }
        long next = f.Pts, duration = f.Duration;
        bool both = BothFields;
        Output(p, p.Pts * 2, p.Duration * (both ? 1 : 2));
        if (both) Output(p, p.Pts + next, duration);
        Graph.Recycle(p);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_prev is not null)
        {
            var n = Clone(_prev);
            n.Pts = _prev.Pts + MathUtil.RescaleQ(1, Out.FrameRate.Invert(), Out.TimeBase);
            OnFrame(0, n);
        }
        base.OnEof(pad, pts);
    }

    public override void Dispose() => _prev?.Dispose();
}

public sealed class EstdifFilter : DelayedDeinterlacer
{
    private const int Margin = 80;
    private int _stride, _lastPlane = -1;
    private int[] _lines = [], _cost = [], _edge = [];
    private readonly int[] _rowAt = new int[6];

    protected override bool BothFields => Options.I("mode") != 0;
    protected override bool ScaleDuration => true;

    protected internal override void ConfigureOutput(Link o)
    {
        if (In.Height < 3) throw Invalid("Video of less than 3 lines is not supported");
        o.TimeBase = In.TimeBase * new Rational(1, 2);
        if (Options.I("mode") != 0) o.FrameRate = In.FrameRate * new Rational(2, 1);
        _stride = In.Width + 2 * Margin + 8;
        _lines = new int[6 * _stride];
        _edge = new int[_stride];
        _cost = new int[(4 * 15 + 1) * (In.Width + 8)];
    }

    protected override void Deinterlace(Frame dst, Frame src)
    {
        int parity = Options.I("parity");
        bool tff = Field == (parity == -1 ? (src.Flags & FrameFlags.Interlaced) == 0 || (src.Flags & FrameFlags.TopFieldFirst) != 0 : parity == 0);
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
            if (Depth <= 8) Plane<U8>(dst, src, p, tff);
            else Plane<U16>(dst, src, p, tff);
        _lastPlane = -1;
    }

    private static int Wrap(int y, int h)
    {
        while (y < 0) y += 2;
        while (y >= h) y -= 2;
        return y;
    }

    /// <summary>The slot of a row of samples, extended on both sides by repeating the border samples.</summary>
    private int Line<T>(Frame src, int p, int y, int w, int keep) where T : struct, IPix
    {
        for (int i = 0; i < 6; i++) if (_rowAt[i] == y) return i * _stride;
        int s = 0;
        while (_rowAt[s] >= keep && _rowAt[s] <= keep + 10) s++;
        _rowAt[s] = y;
        var l = _lines.AsSpan(s * _stride, _stride);
        Pix.Load<T>(src.Row(p, y, w * T.Size), l.Slice(Margin, w));
        l[..Margin].Fill(l[Margin]);
        l[(Margin + w)..].Fill(l[Margin + w - 1]);
        return s * _stride;
    }

    private void Plane<T>(Frame dst, Frame src, int p, bool tff) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size;
        for (int y = tff ? 1 : 0; y < h; y += 2) src.Row(p, y, n).CopyTo(dst.Row(p, y, n));
        if (p != _lastPlane) _rowAt.AsSpan().Fill(-1000);
        _lastPlane = p;
        Span<int> at = stackalloc int[6];
        for (int y = tff ? 0 : 1; y < h; y += 2)
        {
            for (int i = 0; i < 6; i++) at[i] = Line<T>(src, p, Wrap(y - 5 + 2 * i, h), w, y - 5);
            ReadOnlySpan<int> all = _lines;
            Row<T>(dst.Row(p, y, n), w, all.Slice(at[2], _stride), all.Slice(at[3], _stride), all.Slice(at[1], _stride), all.Slice(at[4], _stride), all.Slice(at[0], _stride), all.Slice(at[5], _stride));
        }
    }

    /// <summary>The cost of every pixel of a row for one slope.</summary>
    private void Costs(int s, int w, int redge, int ecost, int mcost, int dcost, Span<int> d, ReadOnlySpan<int> prev, ReadOnlySpan<int> next, ReadOnlySpan<int> prev2, ReadOnlySpan<int> next2)
    {
        // absolute differences around the edge, for x = -redge .. w + redge
        int count = w + 2 * redge, a = Margin - redge + s, b = Margin - redge - s, x = 0;
        var e = _edge.AsSpan();
        for (; x < count; x += 8)
        {
            Vector256<int> pa = Vector256.Create(prev.Slice(a + x, 8)), pb = Vector256.Create(prev.Slice(b + x, 8)), na = Vector256.Create(next.Slice(a + x, 8)), nb = Vector256.Create(next.Slice(b + x, 8));
            (Vector256.Abs(pa - nb) + Vector256.Abs(Vector256.Create(prev2.Slice(a + x, 8)) - pb) + Vector256.Abs(na - Vector256.Create(next2.Slice(b + x, 8)))).CopyTo(e.Slice(x, 8));
        }
        var (ve, vm, vd) = (Vector256.Create(ecost), Vector256.Create(mcost), Vector256.Create(dcost * Math.Abs(s)));
        ReadOnlySpan<int> re = e;
        for (x = 0; x < w; x += 8)
        {
            var sum = Vector256<int>.Zero;
            for (int j = 0; j <= 2 * redge; j++) sum += Vector256.Create(re.Slice(x + j, 8));
            var m = (Vector256.Create(prev.Slice(Margin + x + s, 8)) + Vector256.Create(next.Slice(Margin + x - s, 8)) + Vector256<int>.One) >> 1;
            var c = Vector256.Abs(Vector256.Create(prev.Slice(Margin + x, 8)) - m) + Vector256.Abs(Vector256.Create(next.Slice(Margin + x, 8)) - m);
            (sum * ve + c * vm + vd).CopyTo(d.Slice(x, 8));
        }
    }

    private void Row<T>(Span<byte> dst, int w, ReadOnlySpan<int> prev, ReadOnlySpan<int> next, ReadOnlySpan<int> prev2, ReadOnlySpan<int> next2, ReadOnlySpan<int> prev3, ReadOnlySpan<int> next3) where T : struct, IPix
    {
        int r = Options.I("rslope"), redge = Options.I("redge"), ecost = Options.I("ecost"), mcost = Options.I("mcost"), dcost = Options.I("dcost"), interp = Options.I("interp"), stride = w + 8;
        for (int s = -2 * r; s <= 2 * r; s++) Costs(s, w, redge, ecost, mcost, dcost, _cost.AsSpan((s + 2 * r) * stride, stride), prev, next, prev2, next2);
        ReadOnlySpan<int> costs = _cost;
        int k = 0, max = (1 << Depth) - 1;
        for (int x = 0; x < w; x++)
        {
            int best = int.MaxValue, slope = 0, i, at;
            if (Math.Abs(k) > r)
            {
                for (i = -r, at = r * stride + x; i <= r; i++, at += stride)
                    if (costs[at] < best) (best, slope) = (costs[at], i);
                for (i = k - r; i <= k + r; i++)
                {
                    int c = Math.Abs(i) <= 2 * r ? costs[(i + 2 * r) * stride + x] : Cost(x, i, w, redge, ecost, mcost, dcost, prev, next, prev2, next2);
                    if (c < best) (best, slope) = (c, i);
                }
            }
            else
                for (i = k - r, at = (k + r) * stride + x; i <= k + r; i++, at += stride)
                {
                    int c = costs[at];
                    if (c < best) (best, slope) = (c, i);
                }
            k = slope;
            int v;
            if (Math.Abs(k) <= 15)
            {
                int z = Margin + x;
                v = interp switch
                {
                    0 => (prev[z + k] + next[z - k] + 1) >> 1,
                    1 => Math.Clamp((9 * (prev[z + k] + next[z - k]) - (prev2[z + 3 * k] + next2[z - 3 * k]) + 8) >> 4, 0, max),
                    _ => Math.Clamp((20 * (prev[z + k] + next[z - k]) - 5 * (prev2[z + 3 * k] + next2[z - 3 * k]) + prev3[z + 5 * k] + next3[z - 5 * k] + 16) >> 5, 0, max),
                };
            }
            else
                v = interp switch
                {
                    0 => (At(prev, x + k, w) + At(next, x - k, w) + 1) >> 1,
                    1 => Math.Clamp((9 * (At(prev, x + k, w) + At(next, x - k, w)) - (At(prev2, x + 3 * k, w) + At(next2, x - 3 * k, w)) + 8) >> 4, 0, max),
                    _ => Math.Clamp((20 * (At(prev, x + k, w) + At(next, x - k, w)) - 5 * (At(prev2, x + 3 * k, w) + At(next2, x - 3 * k, w)) + At(prev3, x + 5 * k, w) + At(next3, x - 5 * k, w) + 16) >> 5, 0, max),
                };
            T.Put(dst, x, v);
        }
    }

    private static int At(ReadOnlySpan<int> l, int x, int w) => l[Margin + Math.Clamp(x, 0, w - 1)];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Cost(int x, int s, int w, int redge, int ecost, int mcost, int dcost, ReadOnlySpan<int> prev, ReadOnlySpan<int> next, ReadOnlySpan<int> prev2, ReadOnlySpan<int> next2)
    {
        int sum = 0;
        for (int j = -redge; j <= redge; j++)
        {
            int a = x + s + j, b = x - s + j;
            sum += Math.Abs(At(prev, a, w) - At(next, b, w)) + Math.Abs(At(prev2, a, w) - At(prev, b, w)) + Math.Abs(At(next, a, w) - At(next2, b, w));
        }
        int m = (At(prev, x + s, w) + At(next, x - s, w) + 1) >> 1;
        return ecost * sum + mcost * (Math.Abs(At(prev, x, w) - m) + Math.Abs(At(next, x, w) - m)) + dcost * Math.Abs(s);
    }
}
