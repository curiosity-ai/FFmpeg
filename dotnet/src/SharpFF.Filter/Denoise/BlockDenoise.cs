// Port of libavfilter/vf_fftdnoiz.c and vf_bm3d.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Filter;

public sealed class FftDnoizFilter : VideoFilter
{
    private int _b, _o, _prevCount, _nextCount, _batch, _rowBatch;
    private Fft _fft = null!, _ifft = null!, _ifftRows = null!;
    private float[] _win = [], _re = [], _im = [], _out = [], _rows = [];
    private sealed class Spectrum { public float[] Re = [], Im = []; }
    /// <summary>Spectra of the current, previous and next block.</summary>
    private readonly Spectrum[] _spectra = [new(), new(), new()];
    private Frame? _prev, _cur, _next;
    private bool _curDisabled, _nextDisabled;

    protected internal override void ConfigureOutput(Link o)
    {
        _b = Options.I("block");
        _o = (int)MathF.Round(_b * (float)Options.D("overlap"));
        (_prevCount, _nextCount) = (Options.I("prev"), Options.I("next"));
        // about 32 is fastest, but it has to divide the block size
        _batch = 32;
        while (_b % _batch != 0) _batch--;
        if (_batch < 8) _batch = _b;
        _rowBatch = Math.Min(_b - _o, 32);
        _fft = new(_b, false, _batch);
        _ifft = new(_b, true, _batch);
        _ifftRows = new(_b, true, _rowBatch);
        _out = new float[(_b - _o) * (_b - _o)];
        var lut = new float[_b + 1];
        WindowFunctions.Generate(lut, Options.I("window"));
        _win = new float[_b * _b];
        for (int y = 0; y < _b; y++) for (int x = 0; x < _b; x++) _win[y * _b + x] = lut[y] * lut[x];
        (_re, _im, _rows) = (new float[_b * _b], new float[_b * _b], new float[_b * _b]);
        foreach (var s in _spectra) (s.Re, s.Im) = (new float[_b * _b], new float[_b * _b]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _curDisabled = _nextCount > 0 ? _nextDisabled : !Enabled;
        _nextDisabled = !Enabled;
        if (_nextCount > 0 && _prevCount > 0)
        {
            if (_prev is not null) Graph.Recycle(_prev);
            (_prev, _cur, _next) = (_cur, _next, f);
            if (_prev is null && _cur is not null) _prev = Clone(_cur);
            if (_cur is null) return;
        }
        else if (_nextCount > 0)
        {
            if (_cur is not null) Graph.Recycle(_cur);
            (_cur, _next) = (_next, f);
            if (_cur is null) return;
        }
        else if (_prevCount > 0)
        {
            if (_prev is not null) Graph.Recycle(_prev);
            (_prev, _cur) = (_cur, f);
            _prev ??= Clone(_cur);
        }
        else
        {
            if (!Enabled || (Options.I("planes") & ((1 << In.Desc.PlaneCount) - 1)) == 0)
            {
                Send(0, f);
                return;
            }
            _cur = f;
        }
        var o = NewLike(_cur);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if ((Options.I("planes") >> p & 1) == 0 || _curDisabled) CopyPlane(o, p, _cur, p, w * (Depth > 8 ? 2 : 1), h);
            else if (Depth <= 8) Plane<U8>(o, p, w, h);
            else Plane<U16>(o, p, w, h);
        }
        if (_nextCount == 0 && _prevCount == 0)
        {
            Graph.Recycle(_cur);
            _cur = null;
        }
        Send(0, o);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_next is not null) OnFrame(0, Clone(_next));
        base.OnEof(pad, pts);
    }

    private void Plane<T>(Frame o, int p, int w, int h) where T : struct, IPix
    {
        int size = _b - _o, nox = (w + size - 1) / size, noy = (h + size - 1) / size;
        for (int y = 0; y < noy; y++)
            for (int x = 0; x < nox; x++)
            {
                if (_next is not null) Import<T>(_next, p, w, h, y, x, _spectra[2]);
                if (_prev is not null) Import<T>(_prev, p, w, h, y, x, _spectra[1]);
                Import<T>(_cur!, p, w, h, y, x, _spectra[0]);
                Shrink();
                Export<T>(o, p, w, h, y, x);
            }
    }

    private static int Mirror(int x, int w)
    {
        if (w == 0) return 0;
        while ((uint)x > (uint)w)
        {
            x = -x;
            if (x < 0) x += 2 * w;
        }
        return x;
    }

    /// <summary>The spectrum of a block: all rows are transformed side by side, then all columns.</summary>
    private void Import<T>(Frame f, int p, int w, int h, int by, int bx, Spectrum spectrum) where T : struct, IPix
    {
        int b = _b, half = _o / 2, size = b - _o, rh = Math.Min(b, h - by * size + half), rw = Math.Min(b, w - bx * size + half), left = bx * size - half, last = w - 1 - bx * size;
        float scale = 1f / ((1f + _prevCount + _nextCount) * b * b);
        for (int i = 0; i < rh; i++)
        {
            var s = f.Row(p, Mirror(by * size + i - half, h - 1), w * T.Size);
            var re = _rows.AsSpan(i * b, b);
            ReadOnlySpan<float> win = _win.AsSpan(i * b, b);
            int j = 0;
            for (int m = Math.Min(half, rw); j < m; j++) re[j] = T.Get(s, Mirror(j - half, last) + bx * size) * scale * win[j];
            for (; j <= rw - 8; j += 8) (Vector256.ConvertToSingle(T.Load8(s, left + j)) * scale * Vector256.Create(win.Slice(j, 8))).CopyTo(re.Slice(j, 8));
            for (; j < rw; j++) re[j] = T.Get(s, left + j) * scale * win[j];
            re[rw..].Fill(re[rw - 1]);
        }
        // groups of rows, then of columns: value i of transform k at i * batch + k
        int batch = _batch, group = batch * b, square = batch * batch;
        Array.Clear(spectrum.Im);
        for (int y = 0; y < rh; y += batch)
        {
            Transpose(_rows.AsSpan(y * b), b, spectrum.Re.AsSpan(y * b), batch, Math.Min(batch, rh - y), b);
            _fft.TransformSplit(spectrum.Re.AsSpan(y * b, group), spectrum.Im.AsSpan(y * b, group));
            for (int x = 0; x < b; x += batch)
            {
                Transpose(spectrum.Re.AsSpan(y * b + x * batch, square), batch, _re.AsSpan(x * b + y * batch, square), batch, batch, Math.Min(batch, rh - y));
                Transpose(spectrum.Im.AsSpan(y * b + x * batch, square), batch, _im.AsSpan(x * b + y * batch, square), batch, batch, Math.Min(batch, rh - y));
            }
        }
        for (int x = 0; x < b * b; x += group)
        {
            Span<float> re = _re.AsSpan(x, group), im = _im.AsSpan(x, group);
            for (int i = rh; i < b; i++)
            {
                re.Slice((rh - 1) * batch, batch).CopyTo(re[(i * batch)..]);
                im.Slice((rh - 1) * batch, batch).CopyTo(im[(i * batch)..]);
            }
            _fft.TransformSplit(re, im);
        }
        (spectrum.Re, _re, spectrum.Im, _im) = (_re, spectrum.Re, _im, spectrum.Im);
    }

    /// <summary>d[x, y] = s[y, x].</summary>
    private static void Transpose(ReadOnlySpan<float> s, int ss, Span<float> d, int ds, int rows, int columns)
    {
        int y = 0;
        for (; y <= rows - 8; y += 8)
        {
            int x = 0;
            for (; x <= columns - 8; x += 8) FloatTranspose.Block8x8(s[(y * ss + x)..], ss, d[(x * ds + y)..], ds);
            for (; x < columns; x++) for (int k = y; k < y + 8; k++) d[x * ds + k] = s[k * ss + x];
        }
        for (; y < rows; y++) for (int x = 0; x < columns; x++) d[x * ds + y] = s[y * ss + x];
    }

    private void Export<T>(Frame f, int p, int w, int h, int by, int bx) where T : struct, IPix
    {
        int b = _b, half = _o / 2, size = b - _o, rw = Math.Min(size, w - bx * size), rh = Math.Min(size, h - by * size), max = (1 << Depth) - 1;
        var s = _spectra[0];
        int batch = _batch, group = batch * b, rows = _rowBatch;
        for (int x = 0; x < b * b; x += group) _ifft.TransformSplit(s.Re.AsSpan(x, group), s.Im.AsSpan(x, group));
        // only the rows that are not dropped
        for (int y = 0; y < rh; y += rows)
        {
            int n = Math.Min(rows, rh - y);
            for (int x = 0; x < b; x += batch)
            {
                Transpose(s.Re.AsSpan(x * b + (half + y) * batch), batch, _re.AsSpan(x * rows), rows, n, batch);
                Transpose(s.Im.AsSpan(x * b + (half + y) * batch), batch, _im.AsSpan(x * rows), rows, n, batch);
            }
            _ifftRows.TransformSplit(_re.AsSpan(0, b * rows), _im.AsSpan(0, b * rows));
            Transpose(_re.AsSpan(half * rows), rows, _out.AsSpan(y * size), size, rw, n);
        }
        Vector256<float> limit = Vector256.Create(2147483520f);
        for (int i = 0; i < rh; i++)
        {
            var d = f.Row(p, by * size + i, w * T.Size)[(bx * size * T.Size)..];
            ReadOnlySpan<float> r = _out.AsSpan(i * size, rw), win = _win.AsSpan((i + half) * b + half, rw);
            int j = 0;
            for (; j <= r.Length - 8; j += 8)
            {
                var v = Vector256.Create(r.Slice(j, 8)) / Vector256.Create(win.Slice(j, 8));
                if (!Avx.IsSupported || !Vector256.LessThanAll(Vector256.Abs(v), limit)) for (int k = j; k < j + 8; k++) Put(d, r, win, k);
                else T.Store8(d, j, Vector256.Min(Vector256.Max(Avx.ConvertToVector256Int32(v), default), Vector256.Create(max)));
            }
            for (; j < r.Length; j++) Put(d, r, win, j);
        }

        void Put(Span<byte> d, ReadOnlySpan<float> r, ReadOnlySpan<float> win, int j) => T.Put(d, j, Math.Clamp((int)(long)MathF.Round(r[j] / win[j]), 0, max));
    }

    private void Shrink()
    {
        int n = _b * _b, points = 1 + (_prev is null ? 0 : 1) + (_next is null ? 0 : 1), i = 0;
        float depth = (1 << (Depth - 8)) * (1 << (Depth - 8)), sigma = (float)Options.D("sigma") * depth / (points == 1 ? _b * _b : (float)points * _b * _b), limit = 1f - (float)Options.D("amount");
        Span<float> cr = _spectra[0].Re, ci = _spectra[0].Im;
        var other = _spectra[_prev is not null ? 1 : 2];
        ReadOnlySpan<float> pr = other.Re, pi = other.Im, nr = _spectra[2].Re, ni = _spectra[2].Im;
        bool hard = Options.I("method") == 1;
        var s = new Gain(sigma, limit, hard);
        for (; i <= n - 8; i += 8)
        {
            Vector256<float> r = L(cr, i), m = L(ci, i);
            if (points == 2)
            {
                Vector256<float> r0 = L(pr, i), m0 = L(pi, i);
                Vector256<float> ar = r0 + r, ai = m0 + m, br = r0 - r, bi = m0 - m, ga = s.Of(ar, ai), gb = s.Of(br, bi);
                (r, m) = (ar * ga - br * gb, ai * ga - bi * gb);
            }
            else if (points == 3)
            {
                Vector256<float> r0 = L(pr, i), m0 = L(pi, i), r2 = L(nr, i), m2 = L(ni, i);
                (var o0, var o1, var o2) = Three((r0, m0), (r, m), (r2, m2));
                Vector256<float> g0 = s.Of(o0.Re, o0.Im), g1 = s.Of(o1.Re, o1.Im), g2 = s.Of(o2.Re, o2.Im);
                (_, _, (r, m)) = Three((o0.Re * g0, o0.Im * g0), (o1.Re * g1, o1.Im * g1), (o2.Re * g2, o2.Im * g2));
            }
            else
            {
                var g = s.Of(r, m);
                (r, m) = (r * g, m * g);
            }
            r.CopyTo(cr[i..]);
            m.CopyTo(ci[i..]);
        }
        if (i >= n) return;
        // sizes that are not a multiple of eight: the last elements again as one vector
        Span<float> t = stackalloc float[48];
        t.Clear();
        int left = n - i;
        ReadOnlySpan<float> z = t;
        cr[i..].CopyTo(t);
        ci[i..].CopyTo(t[8..]);
        pr[i..].CopyTo(t[16..]);
        pi[i..].CopyTo(t[24..]);
        nr[i..].CopyTo(t[32..]);
        ni[i..].CopyTo(t[40..]);
        Vector256<float> qr = L(z, 0), qi = L(z, 8);
        if (points == 1)
        {
            var g = s.Of(qr, qi);
            (qr, qi) = (qr * g, qi * g);
        }
        else if (points == 2)
        {
            Vector256<float> ar = L(z, 16) + qr, ai = L(z, 24) + qi, br = L(z, 16) - qr, bi = L(z, 24) - qi, ga = s.Of(ar, ai), gb = s.Of(br, bi);
            (qr, qi) = (ar * ga - br * gb, ai * ga - bi * gb);
        }
        else
        {
            var (o0, o1, o2) = Three((L(z, 16), L(z, 24)), (qr, qi), (L(z, 32), L(z, 40)));
            Vector256<float> g0 = s.Of(o0.Re, o0.Im), g1 = s.Of(o1.Re, o1.Im), g2 = s.Of(o2.Re, o2.Im);
            (_, _, (qr, qi)) = Three((o0.Re * g0, o0.Im * g0), (o1.Re * g1, o1.Im * g1), (o2.Re * g2, o2.Im * g2));
        }
        qr.CopyTo(t);
        qi.CopyTo(t[8..]);
        t[..left].CopyTo(cr[i..]);
        t.Slice(8, left).CopyTo(ci[i..]);

        static Vector256<float> L(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, 8));
    }

    /// <summary>A forward transform of three points; the inverse one has outputs 1 and 2 exchanged.</summary>
    private static ((Vector256<float> Re, Vector256<float> Im), (Vector256<float> Re, Vector256<float> Im), (Vector256<float> Re, Vector256<float> Im)) Three(
        (Vector256<float> Re, Vector256<float> Im) a, (Vector256<float> Re, Vector256<float> Im) b, (Vector256<float> Re, Vector256<float> Im) c)
    {
        Vector256<float> sr = b.Re + c.Re, si = b.Im + c.Im, dr = (b.Im - c.Im) * 0.8660254037844386f, di = (b.Re - c.Re) * 0.8660254037844386f, hr = a.Re - sr * 0.5f, hi = a.Im - si * 0.5f;
        return ((a.Re + sr, a.Im + si), (hr + dr, hi - di), (hr - dr, hi + di));
    }

    private readonly struct Gain(float sigma, float limit, bool hard)
    {
        private readonly Vector256<float> _sigma = Vector256.Create(sigma), _limit = Vector256.Create(limit);
        public Vector256<float> Of(Vector256<float> re, Vector256<float> im)
        {
            var power = re * re + im * im;
            return hard ? Vector256.ConditionalSelect(Vector256.LessThan(power, _sigma), _limit, Vector256<float>.One) : Vector256.Max(_limit, (power - _sigma) / (power + Vector256.Create(1e-15f)));
        }
    }

    public override void Dispose()
    {
        _prev?.Dispose();
        _cur?.Dispose();
        _next?.Dispose();
    }
}

public sealed class Bm3dFilter : SyncFilter
{
    private struct Match
    {
        public long Score;
        public int X, Y;
    }

    private bool _final, _ref, _single;
    private int _size, _step, _group, _range, _mstep, _matches;
    private float _sigma, _thMse, _hard;
    private Dct _dct = null!, _idct = null!;
    private Dct? _groupDct, _groupIdct;
    private LaneDct? _lanes, _inverseLanes;
    private Vector256<float>[] _lane = [];
    private readonly Match[] _match = new Match[257];
    private float[] _num = [], _den = [], _buf = [], _rbuf = [], _t = [], _u = [], _z = [], _rz = [], _g = [];

    protected internal override void Init()
    {
        (_final, _ref) = (Options.I("estim") == 1, Options.B("ref"));
        _ref |= _final;
        (_size, _step, _group, _range, _mstep) = (Options.I("block"), Options.I("bstep"), Options.I("group"), Options.I("range"), Options.I("mstep"));
        (_sigma, _thMse, _hard) = ((float)Options.D("sigma"), (float)Options.D("thmse"), (float)Options.D("hdthr"));
        if (_thMse == 0) _thMse = _final ? 200f + _sigma * 10f : 400f + _sigma * 80f;
        _step = Math.Min(_step, _size);
        _mstep = Math.Min(_mstep, _range);
        SetInputs(_ref ? 2 : 1);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            if ((Options.I("planes") >> p & 1) != 0 && (PlaneW(p) < _size || PlaneH(p) < _size)) throw Invalid("bm3d: a plane is smaller than the block size");
        if ((_size & 1) != 0 || _group > 1 && ((_group & 1) != 0 || _group == 2)) throw Invalid("bm3d: unsupported block or group size");
        _dct = new(_size, false);
        _idct = new(_size, true, 0.5f / _size);
        if (_group > 1) (_groupDct, _groupIdct) = (new(_group, false), new(_group, true, 0.5f / _group));
        if (LaneDct.Supports(_size) && _size >= 8) (_lanes, _inverseLanes, _lane) = (new(_size, false), new(_size, true, 0.5f / _size), new Vector256<float>[_size * _size / 8]);
        int n = _size * _size;
        (_num, _den) = (new float[In.Width * In.Height], new float[In.Width * In.Height]);
        (_buf, _z, _t, _u) = (new float[n * _group], new float[n * (_group + 2)], new float[_size + 2], new float[_size + 2]);
        _g = new float[_group + 2];
        _single = _lanes is not null && _group == 1 && !_final;
        if (_final) (_rbuf, _rz) = (new float[n * _group], new float[n * (_group + 2)]);
        if (!_ref) return;
        if (Inputs[0]!.Width != Inputs[1]!.Width || Inputs[0]!.Height != Inputs[1]!.Height) throw Invalid("bm3d: input sizes differ");
        ConfigureAll(SyncExtend.Stop, SyncExtend.Stop);
        Sync.Configure(null);
    }

    protected override bool UsesFrameSync => _ref;

    protected override void OnFrame(int pad, Frame f)
    {
        if (_ref) base.OnFrame(pad, f);
        else
        {
            var o = Filter(f, f);
            Graph.Recycle(f);
            Send(0, o);
        }
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_ref) base.OnEof(pad, pts);
        else SendEof(0, pts);
    }

    protected internal override bool Request() => _ref ? base.Request() : In is { Eof: false, Closed: false } l && l.Src.Request();

    protected override void OnEvent()
    {
        Frame src = Sync.Peek(0)!, r = Sync.Peek(1)!;
        long pts = MathUtil.RescaleQ(src.Pts, Sync.TimeBase, Out.TimeBase);
        var o = Filter(src, r);
        o.Pts = pts;
        Send(0, o);
    }

    private Frame Filter(Frame f, Frame r)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if ((Options.I("planes") >> p & 1) == 0 || !Enabled) CopyPlane(o, p, f, p, w * (Depth > 8 ? 2 : 1), h);
            else if (Depth <= 8) Plane<U8>(o, f, r, p, w, h);
            else Plane<U16>(o, f, r, p, w, h);
        }
        return o;
    }

    private void Plane<T>(Frame o, Frame f, Frame r, int p, int w, int h) where T : struct, IPix
    {
        int bottom = Math.Max(0, h - _size), right = Math.Max(0, w - _size);
        _num.AsSpan(0, w * h).Clear();
        _den.AsSpan(0, w * h).Clear();
        for (int j = 0; j < bottom + _step; j += _step)
        {
            j = Math.Min(j, bottom);
            for (int i = 0; i < right + _step; i += _step)
            {
                i = Math.Min(i, right);
                Matching<T>(r, p, w, h, j, i);
                if (_final) Final<T>(f, r, p, w);
                else Basic<T>(f, p, w);
            }
        }
        int max = (1 << Depth) - 1;
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w * T.Size);
            ReadOnlySpan<float> n = _num.AsSpan(y * w, w), m = _den.AsSpan(y * w, w);
            int x = 0;
            var top = Vector256.Create(max);
            for (; x <= n.Length - 8; x += 8) T.Store8(d, x, Vector256.Clamp(Vector256.ConvertToInt32(Vector256.Round(Vector256.Create(n.Slice(x, 8)) / Vector256.Create(m.Slice(x, 8)))), default, top));
            for (; x < n.Length; x++) T.Put(d, x, Math.Clamp((int)(long)MathF.Round(n[x] / m[x]), 0, max));
        }
    }

    private static int Boundary(int pos, int edge, int range, int step)
    {
        range = range / step * step;
        if (pos == edge) return edge;
        int b;
        if (pos > edge) for (b = pos - range; b < edge;) b += step;
        else for (b = pos + range; b > edge;) b -= step;
        return b;
    }

    private void Matching<T>(Frame f, int p, int w, int h, int y, int x) where T : struct, IPix
    {
        _match[0] = new() { Score = 0, X = x, Y = y };
        _matches = 1;
        if (_group == 1 || _thMse <= 0) return;
        int range = Math.Min(_range, Math.Max(w, h)) / _mstep * _mstep, l = Boundary(x, 0, range, _mstep), r = Boundary(x, w - _size, range, _mstep), t = Boundary(y, 0, range, _mstep), b = Boundary(y, h - _size, range, _mstep);
        double max = (1 << Depth) - 1, limit = _thMse * ((double)_group * _size * _size * _range * _range / (max * max));
        int stride = f.Stride(p), size = _size;
        ReadOnlySpan<byte> d = f.Data(p), a = d[(y * stride + x * T.Size)..];
        for (int j = t; j <= b; j += _mstep)
            for (int i = l; i <= r; i += _mstep)
            {
                if (j == y && i == x) continue;
                var s = d[(j * stride + i * T.Size)..];
                long dist = 0;
                for (int k = 0; k < size; k++)
                {
                    var ra = a.Slice(k * stride, size * T.Size);
                    var rb = s.Slice(k * stride, size * T.Size);
                    int c = 0;
                    var sum = Vector256<int>.Zero;
                    for (; c <= size - 8; c += 8)
                    {
                        var v = T.Load8(ra, c) - T.Load8(rb, c);
                        sum += v * v;
                        if (T.Size == 1) continue;
                        dist += (long)Vector256.Sum(Vector256.WidenLower(sum.AsUInt32()) + Vector256.WidenUpper(sum.AsUInt32()));
                        sum = default;
                    }
                    if (T.Size == 1) dist += Vector256.Sum(sum);
                    for (; c < size; c++)
                    {
                        long v = T.Get(ra, c) - T.Get(rb, c);
                        dist += v * v;
                    }
                }
                if (dist > limit || dist == 0) continue;
                if (_matches >= _group)
                {
                    if (dist >= _match[_matches - 1].Score) continue;
                    _matches = _group - 1;
                }
                int at = _matches++;
                for (; at > 0 && _match[at - 1].Score > dist; at--) _match[at] = _match[at - 1];
                _match[at] = new() { Score = dist, X = i, Y = j };
            }
    }

    private void Forward<T>(Frame f, int p, float[] d) where T : struct, IPix
    {
        int n = _size;
        for (int k = 0; k < _matches; k++)
        {
            var m = _match[k];
            var b = d.AsSpan(k * n * n, n * n);
            if (_lanes is not null)
            {
                Forward<T>(f, p, m, b);
                continue;
            }
            for (int i = 0; i < n; i++)
            {
                var s = f.Row(p, m.Y + i, (m.X + n) * T.Size);
                for (int j = 0; j < n; j++) _t[j] = T.Get(s, m.X + j);
                _dct.Transform(_t, _u);
                for (int j = 0; j < n; j++) b[j * n + i] = _u[j];
            }
            for (int i = 0; i < n; i++)
            {
                b.Slice(i * n, n).CopyTo(_t);
                _dct.Transform(_t, _u);
                _u.AsSpan(0, n).CopyTo(b[(i * n)..]);
            }
        }
    }

    /// <summary>
    /// The same for eight rows or columns at a time. d has the horizontal frequencies of the first vertical one, then those of the second one...;
    /// for the final estimate, which adds up in this order, the other way round as above.
    /// </summary>
    private void Forward<T>(Frame f, int p, Match m, Span<float> d) where T : struct, IPix
    {
        int n = _size;
        Span<Vector256<float>> v = _lane;
        for (int i = 0; i < n; i++)
        {
            ReadOnlySpan<byte> s = f.Row(p, m.Y + i, (m.X + n) * T.Size)[(m.X * T.Size)..];
            for (int x = 0; x < n; x += 8) v[(x >> 3) * n + i] = Vector256.ConvertToSingle(T.Load8(s, x));
        }
        TransposeAll(v, n);
        for (int x = 0; x < n; x += 8) _lanes!.Transform(v.Slice((x >> 3) * n, n));
        TransposeAll(v, n);
        for (int x = 0; x < n; x += 8) _lanes!.Transform(v.Slice((x >> 3) * n, n));
        if (_final) TransposeAll(v, n);
        for (int x = 0; x < n; x += 8)
        {
            var c = v.Slice((x >> 3) * n, n);
            for (int j = 0; j < c.Length; j++) c[j].CopyTo(d[(j * n + x)..]);
        }
    }

    private void Inverse(Match m, ReadOnlySpan<float> b, int w, float weight)
    {
        int n = _size;
        Span<Vector256<float>> v = _lane;
        for (int j = 0; j < n; j++)
            for (int x = 0; x < n; x += 8) v[(x >> 3) * n + j] = Vector256.Create(b.Slice(j * n + x, 8));
        if (_final) TransposeAll(v, n);
        for (int x = 0; x < n; x += 8) _inverseLanes!.Transform(v.Slice((x >> 3) * n, n));
        TransposeAll(v, n);
        for (int x = 0; x < n; x += 8) _inverseLanes!.Transform(v.Slice((x >> 3) * n, n));
        TransposeAll(v, n);
        var vw = Vector256.Create(weight);
        for (int i = 0; i < n; i++)
        {
            Span<float> num = _num.AsSpan((m.Y + i) * w + m.X, n), den = _den.AsSpan((m.Y + i) * w + m.X, n);
            for (int x = 0; x < n; x += 8)
            {
                Span<float> a = num.Slice(x, 8), c = den.Slice(x, 8);
                (Vector256.Create<float>(a) + v[(x >> 3) * n + i] * vw).CopyTo(a);
                (Vector256.Create<float>(c) + vw).CopyTo(c);
            }
        }
    }

    /// <summary>Transposes n x n values in columns of eight.</summary>
    private static void TransposeAll(Span<Vector256<float>> v, int n)
    {
        for (int x = 0; x < n; x += 8)
            for (int y = x; y < n; y += 8)
            {
                var a = v.Slice((x >> 3) * n + y, 8);
                LaneDct.Transpose(ref a[0], ref a[1], ref a[2], ref a[3], ref a[4], ref a[5], ref a[6], ref a[7]);
                if (x == y) continue;
                var b = v.Slice((y >> 3) * n + x, 8);
                LaneDct.Transpose(ref b[0], ref b[1], ref b[2], ref b[3], ref b[4], ref b[5], ref b[6], ref b[7]);
                for (int i = 0; i < 8; i++) (a[i], b[i]) = (b[i], a[i]);
            }
    }

    private void Group(float[] buf, float[] z)
    {
        int n = _size * _size, g = _group + 2;
        for (int i = 0; i < n; i++)
        {
            var d = z.AsSpan(i * g, g);
            for (int k = 0; k < _matches; k++) d[k] = buf[k * n + i];
            if (_groupDct is null) continue;
            // the elements after the matched blocks keep what the previous block left there, like in the reference
            d.CopyTo(_g);
            _groupDct.Transform(_g, d);
        }
    }

    private void Inverse(int p, int w, float weight)
    {
        int n = _size, g = _group + 2;
        for (int i = 0; i < n * n && !_single; i++)
        {
            var z = _z.AsSpan(i * g, g);
            if (_groupIdct is not null)
            {
                z.CopyTo(_g);
                _groupIdct.Transform(_g, z);
            }
            for (int k = 0; k < _matches; k++) _buf[k * n * n + i] = z[k];
        }
        // like in the reference all blocks are added where the first one is, not where they come from
        var m = _match[0];
        for (int k = 0; k < _matches; k++)
        {
            var b = _buf.AsSpan(k * n * n, n * n);
            if (_inverseLanes is not null)
            {
                Inverse(m, b, w, weight);
                continue;
            }
            for (int i = 0; i < n; i++)
            {
                b.Slice(i * n, n).CopyTo(_t);
                _idct.Transform(_t, _u);
                _u.AsSpan(0, n).CopyTo(b[(i * n)..]);
            }
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++) _t[j] = b[j * n + i];
                _idct.Transform(_t, _u);
                Span<float> num = _num.AsSpan((m.Y + i) * w + m.X, n), den = _den.AsSpan((m.Y + i) * w + m.X, n);
                for (int j = 0; j < num.Length; j++)
                {
                    num[j] += _u[j] * weight;
                    den[j] += weight;
                }
            }
        }
    }

    private void Basic<T>(Frame f, int p, int w) where T : struct, IPix
    {
        int n = _size, g = _group + 2, retained = 0;
        Forward<T>(f, p, _buf);
        if (!_single) Group(_buf, _z);
        Span<float> t = stackalloc float[4];
        t[0] = (float)(_hard * _sigma * 1.41421356237309504880 * 4f * n * n * (1 << (Depth - 8)) / 255f);
        t[1] = t[0] * MathF.Sqrt(2f);
        t[2] = t[0] * 2f;
        t[3] = t[0] * MathF.Sqrt(8f);
        if (_single)
        {
            for (int i = 0; i < n; i++)
            {
                var b = _buf.AsSpan(i * n, n);
                var limit = Vector256.Create(i == 0 ? t[2] : t[1]);
                float first = b[0];
                for (int x = 0; x < n; x += 8)
                {
                    var v = Vector256.Create<float>(b.Slice(x, 8));
                    var keep = Vector256.GreaterThan(Vector256.Abs(v), limit);
                    retained += System.Numerics.BitOperations.PopCount(keep.ExtractMostSignificantBits());
                    (v & keep).CopyTo(b[x..]);
                }
                // the first column has a threshold of its own
                if (b[0] != 0) retained--;
                b[0] = 0;
                if (!(MathF.Abs(first) > (i == 0 ? t[3] : t[2]))) continue;
                b[0] = first;
                retained++;
            }
        }
        for (int i = 0; i < n * n && !_single; i++)
        {
            int c = (i < n ? 1 : 0) + (i % n == 0 ? 1 : 0);
            var z = _z.AsSpan(i * g, _matches);
            for (int k = 0; k < z.Length; k++)
                if (MathF.Abs(z[k]) > t[c + (k == 0 ? 1 : 0)]) retained++;
                else z[k] = 0;
        }
        Inverse(p, w, retained < 1 ? 1f : 1f / retained);
    }

    private void Final<T>(Frame f, Frame r, int p, int w) where T : struct, IPix
    {
        int n = _size, g = _group + 2;
        Forward<T>(f, p, _buf);
        Forward<T>(r, p, _rbuf);
        Group(_buf, _z);
        Group(_rbuf, _rz);
        float sigma = _sigma * _sigma, sum = 0;
        for (int i = 0; i < n * n; i++)
        {
            Span<float> z = _z.AsSpan(i * g, _matches), q = _rz.AsSpan(i * g, _matches);
            for (int k = 0; k < z.Length; k++)
            {
                float v = q[k] * q[k], c = v / (v + sigma);
                if (float.IsNaN(c)) c = 1;
                z[k] *= c;
                sum += c * c;
            }
        }
        Inverse(p, w, 1f / Math.Max(sum, 1e-15f));
    }
}
