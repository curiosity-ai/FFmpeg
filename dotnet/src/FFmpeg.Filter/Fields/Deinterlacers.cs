// Port of libavfilter/vf_w3fdif.c, w3fdifdsp.c, vf_estdif.c, vf_nnedi.c and vf_pullup.c
// (LGPL-2.1-or-later; vf_nnedi.c: GPL-2.0-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterDeinterlacers()
    {
        Add("w3fdif", static () => new W3fdifFilter());
        Add("estdif", static () => new EstdifFilter());
        Add("nnedi", static () => new NnediFilter());
        Add("pullup", static () => new PullupFilter());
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
        var work = _work.AsSpan(0, w);
        for (int y = tff ? 1 : 0; y < h; y += 2) cur.Row(p, y, n).CopyTo(o.Row(p, y, n));
        for (int y = tff ? 0 : 1; y < h; y += 2)
        {
            work.Clear();
            int lows = filter == 0 ? 2 : 4, highs = filter == 0 ? 3 : 5;
            for (int j = 0; j < lows; j += 2)
                Add2<T>(work, cur.Row(p, Wrap(y + 1 + 2 * j - lows, h), n), cur.Row(p, Wrap(y + 3 + 2 * j - lows, h), n), Low[4 * filter + j], Low[4 * filter + j + 1]);
            for (int j = 0; j < highs; j++)
            {
                int c = High[5 * filter + j], r = Wrap(y + 1 + 2 * j - highs, h);
                Add2<T>(work, cur.Row(p, r, n), adj.Row(p, r, n), c, c);
            }
            Scale<T>(work, o.Row(p, y, n), max);
        }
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

public sealed class NnediFilter : DelayedDeinterlacer
{
    private const int WeightsSize = 13574928;
    private static ReadOnlySpan<byte> XDim => [8, 16, 32, 48, 8, 16, 32];
    private static ReadOnlySpan<byte> YDim => [6, 6, 6, 6, 4, 4, 4];

    private sealed class Prescreener
    {
        public readonly float[] K0 = new float[4 * 64], B0 = new float[4], K1 = new float[16], B1 = new float[4], K2 = new float[32], B2 = new float[4];
    }

    private sealed class Predictor
    {
        public int XDim, YDim, Nns, Size;
        public float[] Soft1 = [], Ell1 = [], SoftBias1 = [], EllBias1 = [], Soft2 = [], Ell2 = [], SoftBias2 = [], EllBias2 = [];
    }

    private readonly Prescreener[] _prescreener = [new(), new(), new(), new()];
    private readonly Predictor[] _models = new Predictor[2 * 5 * 7];
    private byte[]? _file;
    private float[] _input = [], _output = [];
    private byte[] _screen = [];
    private readonly float[] _window = new float[48 * 6], _activation = new float[512];

    protected override bool BothFields => Options.I("field") is -2 or > 1;
    protected override bool ScaleDuration => false;

    protected internal override void Init()
    {
        try { _file = File.ReadAllBytes(Options.Str("weights")!); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { throw Invalid("No weights file provided, aborting!"); }
        if (_file.Length != WeightsSize) throw Invalid("Unexpected weights file size.");
    }

    private ref struct FloatReader(ReadOnlySpan<byte> d)
    {
        private ReadOnlySpan<byte> _d = d;
        public void Read(Span<float> f)
        {
            for (int i = 0; i < f.Length; i++) f[i] = BinaryPrimitives.ReadSingleLittleEndian(_d[(4 * i)..]);
            _d = _d[(4 * f.Length)..];
        }
        public float[] Read(int n)
        {
            var f = new float[n];
            Read(f);
            return f;
        }
    }

    private void ReadWeights()
    {
        var r = new FloatReader(_file);
        _file = null;
        var p = _prescreener[0];
        r.Read(p.K0.AsSpan(0, 4 * 48));
        r.Read(p.B0);
        r.Read(p.K1);
        r.Read(p.B1);
        r.Read(p.K2);
        r.Read(p.B2);
        for (int i = 1; i < 4; i++)
        {
            p = _prescreener[i];
            var k0 = r.Read(4 * 64);
            r.Read(p.B0);
            var k1 = r.Read(16);
            r.Read(p.B1);
            for (int n = 0; n < 4; n++)
            {
                for (int k = 0; k < 64; k++) p.K0[n * 64 + k] = k0[k / 8 * 32 + n * 8 + k % 8];
                for (int k = 0; k < 4; k++) p.K1[n * 4 + k] = k1[k * 4 + n];
            }
        }
        for (int m = 0; m < _models.Length; m++)
        {
            int nns = 16 << m / 7 % 5, x = XDim[m % 7], y = YDim[m % 7], n = nns * x * y;
            _models[m] = new()
            {
                XDim = x, YDim = y, Nns = nns, Size = x * y,
                Soft1 = r.Read(n), Ell1 = r.Read(n), SoftBias1 = r.Read(nns), EllBias1 = r.Read(nns), Soft2 = r.Read(n), Ell2 = r.Read(n), SoftBias2 = r.Read(nns), EllBias2 = r.Read(nns),
            };
        }
        const float half = 255 / 2f;
        for (int i = 0; i < 4; i++)
        {
            int size = i == 0 ? 48 : 64;
            for (int n = 0; n < 4; n++)
            {
                var k = _prescreener[i].K0.AsSpan(n * 64, size); // C reads the 4 x 48 numbers without gaps, but uses rows of 64
                float mean = Mean(k);
                for (int j = 0; j < size; j++) k[j] = (k[j] - mean) / half;
            }
        }
        foreach (var m in _models)
        {
            SubtractMeans(m, m.Soft1, m.Ell1, m.SoftBias1);
            SubtractMeans(m, m.Soft2, m.Ell2, m.SoftBias2);
        }
    }

    private static float Mean(ReadOnlySpan<float> f)
    {
        float sum = 0;
        foreach (float v in f) sum += v;
        return sum / f.Length;
    }

    private static void SubtractMeans(Predictor m, float[] soft, float[] ell, float[] bias)
    {
        int size = m.Size, nns = m.Nns;
        float scale = 1f / nns;
        var (softMeans, ellMeans, filter) = (new double[nns], new double[nns], new double[size]);
        for (int n = 0; n < nns; n++)
        {
            softMeans[n] = Mean(soft.AsSpan(n * size, size));
            ellMeans[n] = Mean(ell.AsSpan(n * size, size));
            for (int k = 0; k < size; k++) filter[k] += soft[n * size + k] - softMeans[n];
        }
        for (int k = 0; k < size; k++) filter[k] *= scale;
        double meanBias = Mean(bias);
        for (int n = 0; n < nns; n++)
        {
            for (int k = 0; k < size; k++)
            {
                soft[n * size + k] = (float)(soft[n * size + k] - (softMeans[n] + filter[k]));
                ell[n * size + k] = (float)(ell[n * size + k] - ellMeans[n]);
            }
            bias[n] = (float)(bias[n] - meanBias);
        }
    }

    protected internal override void ConfigureOutput(Link o)
    {
        o.TimeBase = In.TimeBase * new Rational(1, 2);
        if (BothFields) o.FrameRate = In.FrameRate * new Rational(2, 1);
        if (_file is not null) ReadWeights();
        _input = new float[(In.Width + 64) * ((In.Height + 1) / 2 + 5)];
        _output = new float[In.Width];
        _screen = new byte[(In.Width + 3) & ~3];
    }

    /// <summary>scalarproduct_float with the summation order of the FMA3 version (n is a multiple of 4).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        b = b[..a.Length];
        Vector256<float> m0 = default, m1 = default;
        if (a.Length >= 32)
        {
            Vector256<float> m2 = default, m3 = default;
            while (a.Length >= 32)
            {
                var x = a[..32];
                var y = b[..32];
                m0 = Mla(V(x), V(y), m0);
                m1 = Mla(V(x[8..]), V(y[8..]), m1);
                m2 = Mla(V(x[16..]), V(y[16..]), m2);
                m3 = Mla(V(x[24..]), V(y[24..]), m3);
                a = a[32..];
                b = b[32..];
            }
            m0 += m2;
            m1 += m3;
        }
        if (a.Length >= 16)
        {
            m0 = Mla(V(a), V(b), m0);
            m1 = Mla(V(a[8..]), V(b[8..]), m1);
            a = a[16..];
            b = b[16..];
        }
        m0 += m1;
        if (a.Length >= 8)
        {
            m0 = Mla(V(a), V(b), m0);
            a = a[8..];
            b = b[8..];
        }
        var s = m0.GetLower() + m0.GetUpper();
        if (a.Length >= 4)
        {
            Vector128<float> x = Vector128.Create(a), y = Vector128.Create(b);
            s = Fma.IsSupported ? Fma.MultiplyAdd(x, y, s) : x * y + s;
        }
        return s[0] + s[2] + (s[1] + s[3]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> V(ReadOnlySpan<float> s) => Vector256.Create(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Mla(Vector256<float> a, Vector256<float> b, Vector256<float> c) => Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : a * b + c;
    private static float Dot(ReadOnlySpan<float> kernel, ReadOnlySpan<float> input, float scale, float bias) => Dot(input, kernel) * scale + bias + 1e-20f;
    private static float Elliott(float x) => x / (1f + MathF.Abs(x));

    private static void PrescreenOld(ReadOnlySpan<float> src, int stride, Span<byte> screen, int n, Prescreener m)
    {
        Span<float> input = stackalloc float[48], state = stackalloc float[12];
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < 4; i++) src.Slice(32 - 5 + i * stride + j, 12).CopyTo(input[(12 * i)..]);
            for (int k = 0; k < 4; k++) state[k] = Dot(m.K0.AsSpan(64 * k, 48), input, 1, m.B0[k]);
            for (int k = 1; k < 4; k++) state[k] = Elliott(state[k]);
            for (int k = 0; k < 4; k++) state[4 + k] = Dot(m.K1.AsSpan(4 * k, 4), state[..4], 1, m.B1[k]);
            for (int k = 4; k < 7; k++) state[k] = Elliott(state[k]);
            for (int k = 0; k < 4; k++) state[8 + k] = Dot(m.K2.AsSpan(8 * k, 8), state[..8], 1, m.B2[k]);
            screen[j] = Math.Max(state[10], state[11]) <= Math.Max(state[8], state[9]) ? (byte)255 : (byte)0;
        }
    }

    private static void PrescreenNew(ReadOnlySpan<float> src, int stride, Span<byte> screen, int n, Prescreener m)
    {
        Span<float> input = stackalloc float[64], state = stackalloc float[8];
        for (int j = 0; j < n; j += 4)
        {
            for (int i = 0; i < 4; i++) src.Slice(32 - 6 + i * stride + j, 16).CopyTo(input[(16 * i)..]);
            for (int k = 0; k < 4; k++) state[k] = Elliott(Dot(m.K0.AsSpan(64 * k, 64), input, 1, m.B0[k]));
            for (int k = 0; k < 4; k++) screen[j + k] = Dot(m.K1.AsSpan(4 * k, 4), state[..4], 1, m.B1[k]) > 0 ? (byte)1 : (byte)0;
        }
    }

    private float Wae5(ReadOnlySpan<float> soft, ReadOnlySpan<float> ell, float mean, float dev, float at)
    {
        float vsum = 0, wsum = 0;
        for (int i = 0; i < soft.Length; i++)
        {
            float s = MathF.Exp(Math.Clamp(soft[i], -80f, 80f));
            vsum += s * Elliott(ell[i]);
            wsum += s;
        }
        return wsum > 1e-10f ? at + (5f * vsum / wsum * dev + mean) : at + mean;
    }

    /// <summary>src starts at the first line of the window.</summary>
    private void Predict(ReadOnlySpan<float> src, int stride, Span<float> dst, ReadOnlySpan<byte> screen, Predictor m, bool q2)
    {
        int nns = m.Nns, size = m.Size, xd = m.XDim, at = 32 - (xd / 2 - 1);
        var input = _window.AsSpan(0, size);
        Span<float> soft = _activation.AsSpan(0, nns), ell = _activation.AsSpan(nns, nns);
        float norm = 1f / size;
        for (int i = 0; i < dst.Length; i++)
        {
            if (screen[i] != 0) continue;
            float sum = 0, sq = 0, dev = 0, inv = 0, acc = 0;
            for (int y = 0; y < m.YDim; y++)
            {
                var r = src.Slice(at + i + y * stride, xd);
                r.CopyTo(input[(y * xd)..]);
                foreach (float v in r)
                {
                    sum += v;
                    sq += v * v;
                }
            }
            float mean = sum * norm, t = sq * norm - mean * mean;
            if (!(t < 1.1920929e-07f))
            {
                dev = MathF.Sqrt(t);
                inv = 1f / dev;
            }
            for (int pass = 0; pass < (q2 ? 2 : 1); pass++)
            {
                var (ks, ke, bs, be) = pass == 0 ? (m.Soft1, m.Ell1, m.SoftBias1, m.EllBias1) : (m.Soft2, m.Ell2, m.SoftBias2, m.EllBias2);
                for (int n = 0; n < nns; n++) soft[n] = Dot(ks.AsSpan(n * size, size), input, inv, bs[n]);
                for (int n = 0; n < nns; n++) ell[n] = Dot(ke.AsSpan(n * size, size), input, inv, be[n]);
                acc = Wae5(soft, ell, mean, dev, acc);
            }
            dst[i] = acc * (q2 ? 0.5f : 1f);
        }
    }

    protected override void Deinterlace(Frame dst, Frame src)
    {
        // C compares the field number with the unshifted flag, so interlaced frames with the top field first are handled like the others
        int field = Options.I("field");
        int parity = field < 0 ? (src.Flags & FrameFlags.Interlaced) != 0 ? (src.Flags & FrameFlags.TopFieldFirst) != 0 ? 2 : 0 : 1 : (field & 1) ^ 1;
        int tff = (Field ? 1 : 0) == parity ? 1 : 0;
        for (int p = 0; p < Out.Desc.PlaneCount; p++)
        {
            int bytes = Depth > 8 ? 2 : 1, n = PlaneW(p) * bytes;
            if ((Options.I("planes") >> p & 1) == 0) CopyPlane(dst, p, src, p, n, PlaneH(p));
            else if (bytes == 1) Plane<U8>(dst, src, p, tff);
            else Plane<U16>(dst, src, p, tff);
        }
    }

    private void Plane<T>(Frame dst, Frame src, int p, int tff) where T : struct, IPix
    {
        int w = PlaneW(p), h = PlaneH(p), n = w * T.Size, stride = w + 64, y0 = 1 - tff, lines = (h - y0 + 1) / 2, first = Math.Min(tff, h - 1), last = Math.Max(h - 1 - ((h - 1 - tff) & 1), 0);
        float outScale = 1 << (Depth - 8), inScale = 1f / outScale;
        for (int y = tff; y < h; y += 2) src.Row(p, y, n).CopyTo(dst.Row(p, y, n));
        for (int i = 0; i < lines + 5; i++)
        {
            var s = src.Row(p, Math.Clamp(y0 - 5 + 2 * i, first, last), n);
            var d = _input.AsSpan(i * stride, stride);
            for (int x = 0; x < 32; x++)
            {
                d[31 - x] = T.Get(s, Math.Min(x, w - 1)) * inScale;
                d[32 + w + x] = T.Get(s, Math.Max(w - x - 1, 0)) * inScale;
            }
            for (int x = 0; x < w; x++) d[32 + x] = T.Get(s, x) * inScale;
        }
        int pscrn = Options.I("pscrn");
        var model = _models[(Options.I("etype") * 5 + Options.I("nns")) * 7 + Options.I("nsize")];
        var output = _output.AsSpan(0, w);
        if (pscrn == 0) Array.Clear(_screen);
        for (int i = 0; i < lines; i++)
        {
            ReadOnlySpan<float> window = _input.AsSpan((i + 1) * stride);
            if (pscrn == 1) PrescreenOld(window, stride, _screen, w, _prescreener[0]);
            else if (pscrn > 1) PrescreenNew(window, stride, _screen, w, _prescreener[pscrn - 1]);
            Predict(_input.AsSpan((i + 3 - model.YDim / 2) * stride), stride, output, _screen, model, Options.I("qual") == 2);
            if (pscrn > 0)
                for (int x = 0; x < w; x++)
                    if (_screen[x] != 0)
                        output[x] = 0f + -3f / 32f * window[32 + x] + 19f / 32f * window[32 + stride + x] + 19f / 32f * window[32 + 2 * stride + x] + -3f / 32f * window[32 + 3 * stride + x];
            var d = dst.Row(p, y0 + 2 * i, n);
            int max = (1 << Depth) - 1;
            for (int x = 0; x < w; x++) T.Put(d, x, Math.Clamp(ToInt32(T.Size == 1 ? output[x] : output[x] * outScale), 0, max));
        }
    }
}

public sealed class PullupFilter : VideoFilter
{
    private sealed class Buffer
    {
        public byte[][]? Planes;
        public readonly int[] Lock = new int[2];
    }

    private sealed class FieldInfo
    {
        public int Parity, Breaks, Affinity;
        public bool HaveBreaks, HaveAffinity;
        public Buffer? Buffer;
        public int[] Diffs = [], Combs = [], Vars = [];
        public FieldInfo Prev = null!, Next = null!;
    }

    private const int BreakLeft = 1, BreakRight = 2;
    private int _mp, _metricW, _metricH, _offset, _strict;
    private FieldInfo _head = null!;
    private FieldInfo? _first, _last;
    private readonly Buffer[] _buffers = new Buffer[10];
    private bool _frameLock;
    private int _length, _parity;
    private readonly Buffer?[] _in = new Buffer?[4], _out = new Buffer?[2];
    private Buffer? _whole;

    protected internal override void ConfigureOutput(Link o)
    {
        _mp = Options.I("mp");
        _strict = Options.I("sb");
        if (_mp + 1 > In.Desc.PlaneCount) throw Invalid("input format does not have such plane");
        int jl = Options.I("jl"), jr = Options.I("jr"), jt = Options.I("jt"), jb = Options.I("jb");
        long w = (PlaneW(_mp) - ((long)jl + jr) * 8) >> 3, h = (PlaneH(_mp) - ((long)jt + jb) * 2) >> 3;
        if (w <= 0 || h <= 0) throw Invalid("The borders leave no area to measure");
        (_metricW, _metricH, _offset) = ((int)w, (int)h, jl * 8 + jt * 2 * PlaneW(_mp));
        for (int i = 0; i < 10; i++) _buffers[i] = new();
        FieldInfo first = NewField(), f = first;
        for (int i = 0; i < 8; i++)
        {
            var n = NewField();
            (f.Next, n.Prev) = (n, f);
            f = n;
        }
        (f.Next, first.Prev, _head) = (first, f, first);
    }

    private FieldInfo NewField()
    {
        int n = _metricW * _metricH;
        return new() { Diffs = new int[n], Combs = new int[n], Vars = new int[n] };
    }

    private static void Acquire(Buffer? b, int parity)
    {
        if (b is null) return;
        if ((parity + 1 & 1) != 0) b.Lock[0]++;
        if ((parity + 1 & 2) != 0) b.Lock[1]++;
    }

    private static void Release(Buffer? b, int parity)
    {
        if (b is null) return;
        if ((parity + 1 & 1) != 0) b.Lock[0]--;
        if ((parity + 1 & 2) != 0) b.Lock[1]--;
    }

    /// <summary>pullup_get_buffer for both parities.</summary>
    private Buffer? GetBuffer()
    {
        foreach (var b in _buffers)
            if (b.Lock[0] == 0 && b.Lock[1] == 0)
            {
                if (b.Planes is null)
                {
                    b.Planes = new byte[In.Desc.PlaneCount][];
                    for (int p = 0; p < b.Planes.Length; p++) b.Planes[p] = new byte[PlaneW(p) * PlaneH(p)];
                }
                Acquire(b, 2);
                return b;
            }
        return null;
    }

    private static int QueueLength(FieldInfo? begin, FieldInfo? end)
    {
        if (begin is null || end is null) return 0;
        int n = 1;
        for (var f = begin; f != end; f = f.Next) n++;
        return n;
    }

    private static void ComputeBreaks(FieldInfo f0)
    {
        FieldInfo f1 = f0.Next, f2 = f1.Next, f3 = f2.Next;
        if (f0.HaveBreaks) return;
        f0.HaveBreaks = true;
        if (f0.Buffer == f2.Buffer && f1.Buffer != f3.Buffer)
        {
            f2.Breaks |= BreakRight;
            return;
        }
        if (f0.Buffer != f2.Buffer && f1.Buffer == f3.Buffer)
        {
            f1.Breaks |= BreakLeft;
            return;
        }
        int maxL = 0, maxR = 0;
        for (int i = 0; i < f2.Diffs.Length; i++)
        {
            int l = f2.Diffs[i] - f3.Diffs[i];
            maxL = Math.Max(maxL, l);
            maxR = Math.Max(maxR, -l);
        }
        if (maxL + maxR < 128) return;
        if (maxL > 4 * maxR) f1.Breaks |= BreakLeft;
        if (maxR > 4 * maxL) f2.Breaks |= BreakRight;
    }

    private static void ComputeAffinity(FieldInfo f)
    {
        if (f.HaveAffinity) return;
        f.HaveAffinity = true;
        if (f.Buffer == f.Next.Next.Buffer)
        {
            (f.Affinity, f.Next.Affinity, f.Next.Next.Affinity) = (1, 0, -1);
            f.Next.HaveAffinity = f.Next.Next.HaveAffinity = true;
            return;
        }
        int maxL = 0, maxR = 0;
        for (int i = 0; i < f.Vars.Length; i++)
        {
            int v = f.Vars[i];
            int l = Math.Max(f.Combs[i] - 2 * Math.Min(v, f.Prev.Vars[i]), 0) - Math.Max(f.Next.Combs[i] - 2 * Math.Min(v, f.Next.Vars[i]), 0);
            maxL = Math.Max(maxL, l);
            maxR = Math.Max(maxR, -l);
        }
        if (maxL + maxR < 64) return;
        if (maxR > 6 * maxL) f.Affinity = -1;
        else if (maxL > 6 * maxR) f.Affinity = 1;
    }

    private int DecideLength()
    {
        int n = QueueLength(_first, _last);
        if (n < 4) return 0;
        FieldInfo f0 = _first!, f1 = f0.Next, f2 = f1.Next, f = f0;
        for (int i = 0; i < n - 1; i++, f = f.Next)
        {
            if (i < n - 3) ComputeBreaks(f);
            ComputeAffinity(f);
        }
        if (f0.Affinity == -1) return 1;
        int l = 0;
        f = f0;
        for (int i = 0; i < 3 && l == 0; i++, f = f.Next)
            if ((f.Breaks & BreakRight) != 0 || (f.Next.Breaks & BreakLeft) != 0) l = i + 1;
        if (l == 1 && _strict < 0) l = 0;
        return l switch
        {
            1 => 1 + (_strict < 1 && f0.Affinity == 1 && f1.Affinity == -1 ? 1 : 0),
            2 => 1 + (f1.Affinity != 1 ? 1 : 0),
            3 => 2 + (f2.Affinity != 1 ? 1 : 0),
            _ => f1.Affinity == 1 ? 1 : f1.Affinity == -1 ? 2 : f2.Affinity == -1 ? f0.Affinity == 1 ? 3 : 1 : 2,
        };
    }

    private bool GetFrame()
    {
        if (_first is null) return false;
        int n = DecideLength(), aff = _first.Next.Affinity;
        if (n == 0 || _frameLock) return false;
        _frameLock = true;
        (_length, _parity, _whole) = (n, _first.Parity, null);
        for (int i = 0; i < n; i++)
        {
            _in[i] = _first.Buffer;
            _first.Buffer = null;
            _first = _first.Next;
        }
        if (n == 3 && aff == 0) aff = _in[0] == _in[1] ? -1 : 1;
        _out[_parity] = n == 3 ? _in[1 + aff] : _in[0];
        _out[_parity ^ 1] = n == 1 ? null : _in[1];
        Acquire(_out[0], 0);
        Acquire(_out[1], 1);
        if (_out[0] == _out[1])
        {
            _whole = _out[0];
            Acquire(_whole, 2);
        }
        return true;
    }

    private void ReleaseFrame()
    {
        for (int i = 0; i < _length; i++) Release(_in[i], _parity ^ i & 1);
        Release(_out[0], 0);
        Release(_out[1], 1);
        Release(_whole, 2);
        _frameLock = false;
    }

    private void Metric(int[] dest, FieldInfo fa, int pa, FieldInfo fb, int pb, int kind)
    {
        if (fa.Buffer is null || fb.Buffer is null) return;
        if (fa.Buffer == fb.Buffer && pa == pb)
        {
            Array.Clear(dest);
            return;
        }
        int w = PlaneW(_mp), a = pa * w + _offset, b = pb * w + _offset, s = 2 * w, i = 0;
        ReadOnlySpan<byte> pA = fa.Buffer.Planes![_mp], pB = fb.Buffer.Planes![_mp];
        for (int y = 0; y < _metricH; y++, a += 8 * w, b += 8 * w)
        {
            int x = 0;
            if (Avx2.IsSupported && kind == 1)
                for (; x <= _metricW - 2; x += 2, i += 2)
                {
                    int ao = a + 8 * x, bo = b + 8 * x;
                    var sum = Vector256<short>.Zero;
                    Vector256<short> ra = W(pA, ao), above = W(pB, bo - s);
                    for (int j = 0; j < 4; j++)
                    {
                        Vector256<short> rb = W(pB, bo + j * s), below = W(pA, ao + (j + 1) * s);
                        sum += Vector256.Abs((ra << 1) - above - rb) + Vector256.Abs((rb << 1) - ra - below);
                        (ra, above) = (below, rb);
                    }
                    (dest[i], dest[i + 1]) = (Vector128.Sum(sum.GetLower()), Vector128.Sum(sum.GetUpper()));
                }
            else if (Avx2.IsSupported && kind != 1)
                for (; x <= _metricW - 4; x += 4, i += 4)
                {
                    int ao = a + 8 * x, bo = b + 8 * x;
                    var sum = Vector256<ushort>.Zero;
                    if (kind == 0) for (int j = 0; j < 4; j++) sum += Avx2.SumAbsoluteDifferences(Vector256.Create(pA.Slice(ao + j * s, 32)), Vector256.Create(pB.Slice(bo + j * s, 32)));
                    else
                    {
                        for (int j = 0; j < 3; j++) sum += Avx2.SumAbsoluteDifferences(Vector256.Create(pA.Slice(ao + j * s, 32)), Vector256.Create(pA.Slice(ao + (j + 1) * s, 32)));
                        sum <<= 2;
                    }
                    var q = sum.AsInt32();
                    (dest[i], dest[i + 1], dest[i + 2], dest[i + 3]) = (q[0], q[2], q[4], q[6]);
                }
            for (; x < _metricW; x++)
            {
                int ao = a + 8 * x, bo = b + 8 * x, v = 0;
                if (kind == 0) for (int j = 0; j < 4; j++) v += AbsSum(R(pA, ao + j * s) - R(pB, bo + j * s));
                else if (kind == 1)
                    for (int j = 0; j < 4; j++)
                    {
                        var (ra, rb) = (R(pA, ao + j * s), R(pB, bo + j * s));
                        v += AbsSum((ra << 1) - R(pB, bo + (j - 1) * s) - rb) + AbsSum((rb << 1) - ra - R(pA, ao + (j + 1) * s));
                    }
                else
                {
                    for (int j = 0; j < 3; j++) v += AbsSum(R(pA, ao + j * s) - R(pA, ao + (j + 1) * s));
                    v *= 4;
                }
                dest[i++] = v;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<short> W(ReadOnlySpan<byte> s, int i) => Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(i, 16)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> R(ReadOnlySpan<byte> s, int i) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[i..])).AsByte()).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int AbsSum(Vector128<short> v) => Vector128.Sum(Vector128.Abs(v));

    private void Submit(Buffer b, int parity)
    {
        if (_head.Next == _first)
        {
            var n = NewField();
            (n.Prev, n.Next) = (_head, _first);
            _head.Next = n;
            _first.Prev = n;
        }
        if (_last is not null && _last.Parity == parity) return;
        var f = _head;
        Acquire(b, parity);
        (f.Parity, f.Buffer, f.HaveBreaks, f.HaveAffinity, f.Breaks, f.Affinity) = (parity, b, false, false, 0, 0);
        Metric(f.Diffs, f, parity, f.Prev.Prev, parity, 0);
        Metric(f.Combs, parity != 0 ? f.Prev : f, 0, parity != 0 ? f : f.Prev, 1, 1);
        Metric(f.Vars, f, parity, f, -1, 2);
        _first ??= _head;
        _last = _head;
        _head = _head.Next;
    }

    private void CopyField(Buffer dst, Buffer src, int parity)
    {
        for (int p = 0; p < dst.Planes!.Length; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            for (int y = 0; y < h >> 1; y++) src.Planes![p].AsSpan((2 * y + parity) * w, w).CopyTo(dst.Planes[p].AsSpan((2 * y + parity) * w));
        }
    }

    private void Pack()
    {
        for (int i = 0; i < 2; i++)
        {
            if (_out[i]!.Lock[i ^ 1] != 0) continue;
            _whole = _out[i];
            Acquire(_whole, 2);
            CopyField(_whole!, _out[i ^ 1]!, i ^ 1);
            return;
        }
        _whole = GetBuffer() ?? throw FFmpegException.InvalidData("pullup: no free buffer");
        CopyField(_whole, _out[0]!, 0);
        CopyField(_whole, _out[1]!, 1);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (GetBuffer() is not { } b)
        {
            if (GetFrame()) ReleaseFrame();
            Graph.Recycle(f);
            return;
        }
        for (int p = 0; p < b.Planes!.Length; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            for (int y = 0; y < h; y++) f.Row(p, y, w).CopyTo(b.Planes[p].AsSpan(y * w));
        }
        int parity = (f.Flags & FrameFlags.Interlaced) != 0 && (f.Flags & FrameFlags.TopFieldFirst) == 0 ? 1 : 0;
        Submit(b, parity);
        Submit(b, parity ^ 1);
        if (f.RepeatPict != 0) Submit(b, parity);
        Release(b, 2);
        for (int tries = 0; ; tries++)
        {
            if (!GetFrame()) break;
            if (_length >= 2)
            {
                if (_whole is null) Pack();
                var o = NewLike(f);
                for (int p = 0; p < b.Planes.Length; p++)
                {
                    int w = PlaneW(p), h = PlaneH(p);
                    for (int y = 0; y < h; y++) _whole!.Planes![p].AsSpan(y * w, w).CopyTo(o.Row(p, y, w));
                }
                ReleaseFrame();
                Send(0, o);
                break;
            }
            ReleaseFrame();
            if (tries == 2 || tries == 1 && f.RepeatPict == 0) break;
        }
        Graph.Recycle(f);
    }
}
