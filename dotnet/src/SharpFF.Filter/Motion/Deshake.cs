// Port of libavfilter/vf_deshake.c and transform.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class DeshakeFilter : VideoFilter
{
    private const int Blank = 0, Original = 1, Clamp = 2;
    private int _rx, _ry, _edge, _blockSize, _contrast, _cx, _cy, _cw, _ch;
    private bool _smart;
    private readonly int[] _counts = new int[129 * 129];
    private double[] _angles = [];
    private byte[] _cur = [], _ref = [], _plane = [];
    private bool _hasRef;
    private StatsFile? _log;
    // average and last transform: x, y, angle; the zoom is always 0
    private double _avgX, _avgY, _avgAngle, _lastX, _lastY, _lastAngle;

    protected internal override void Init()
    {
        (_rx, _ry, _edge, _contrast, _cx, _cy, _cw, _ch) = (Options.I("rx"), Options.I("ry"), Options.I("edge"), Options.I("contrast"), Options.I("x"), Options.I("y"), Options.I("w"), Options.I("h"));
        _blockSize = Math.Clamp(Options.I("blocksize") / 2, 4, 128);
        _smart = Options.I("search") == 1 && _rx != 0 && _ry != 0;
        if (_rx % 16 != 0) throw Invalid("rx must be a multiple of 16");
        // C goes on without the log
        try { _log = StatsFile.Open(Options.Get("filename")); }
        catch (SharpFFException e) when (e.InnerException is not null) { Log.Write(LogLevel.Error, e.Message); }
        _log?.Write("Ori x, Avg x, Fin x, Ori y, Avg y, Fin y, Ori angle, Avg angle, Fin angle, Ori zoom, Avg zoom, Fin zoom\n");
        if (_cx > 0)
        {
            _cw += _cx & 15;
            _cx &= ~15;
        }
    }

    protected internal override void ConfigureInput(Link l)
    {
        _cur = new byte[l.Width * l.Height];
        _ref = new byte[l.Width * l.Height];
        _plane = new byte[l.Width * l.Height];
        _angles = new double[l.Width * l.Height / (16 * _blockSize) + 1];
    }

    private static double CleanMean(Span<double> v)
    {
        v.Sort();
        int cut = v.Length / 5;
        double mean = 0;
        foreach (double d in v[cut..^cut]) mean += d;
        return mean / (v.Length - cut * 2);
    }

    /// <summary>find_block_motion; the vector keeps its value if nothing is better.</summary>
    private void FindBlock(int at, ref int mx, ref int my)
    {
        int smallest = int.MaxValue, w = In.Width;
        ReadOnlySpan<byte> a = _ref.AsSpan(at), b = _cur;
        int step = _smart ? 2 : 1, inset = _smart ? 1 : 0;
        for (int y = -_ry + inset; y <= _ry - inset; y += step)
            for (int x = -_rx + inset; x <= _rx - inset; x += step)
            {
                int d = Sad(a, b[(at - x - y * w)..], w);
                if (d < smallest) (smallest, mx, my) = (d, x, y);
            }
        if (_smart)
        {
            int x0 = mx, y0 = my;
            for (int y = y0 - 1; y <= y0 + 1; y++)
                for (int x = x0 - 1; x <= x0 + 1; x++)
                {
                    if (x == x0 && y == y0) continue;
                    int d = Sad(a, b[(at - x - y * w)..], w);
                    if (d < smallest) (smallest, mx, my) = (d, x, y);
                }
        }
        if (smallest > 512) (mx, my) = (-1, -1);
    }

    private static int Sad(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int stride)
    {
        if (!Avx2.IsSupported) return (int)MotionEstimator.Sad(a, 0, b, 0, stride, 16, 16);
        var sum = Vector256<ulong>.Zero;
        for (int y = 0; y < 16; y += 2)
        {
            int p = y * stride, q = p + stride;
            sum += Avx2.SumAbsoluteDifferences(Vector256.Create(Vector128.Create(a.Slice(p, 16)), Vector128.Create(a.Slice(q, 16))), Vector256.Create(Vector128.Create(b.Slice(p, 16)), Vector128.Create(b.Slice(q, 16)))).AsUInt64();
        }
        return (int)Vector256.Sum(sum);
    }

    private int BlockContrast(int at)
    {
        int hi = 0, lo = 255;
        for (int y = 0; y <= _blockSize * 2; y++)
            foreach (byte v in _cur.AsSpan(at + y * In.Width, 16))
                if (v < lo) lo = v;
                else if (v > hi) hi = v;
        return hi - lo;
    }

    private static double BlockAngle(int x, int y, int mx, int my)
    {
        double d = Math.Atan2(y + my, x + mx) - Math.Atan2(y, x);
        return d > Math.PI ? d - 2 * Math.PI : d < -Math.PI ? d + 2 * Math.PI : d;
    }

    /// <summary>find_motion in the area that starts at <paramref name="origin"/>.</summary>
    private (double X, double Y, double Angle) FindMotion(int origin, int width, int height)
    {
        int mx = 0, my = 0, n = 0, sumX = 0, sumY = 0, columns = 2 * _ry + 1;
        var counts = _counts.AsSpan(0, (2 * _rx + 1) * columns);
        counts.Clear();
        for (int y = _ry; y < height - _ry - Math.Max(_blockSize * 2, 15); y += _blockSize * 2)
            for (int x = _rx; x < width - _rx - 16; x += 16)
            {
                int at = origin + x + y * In.Width;
                if (BlockContrast(at) <= _contrast) continue;
                FindBlock(at, ref mx, ref my);
                if (mx == -1 || my == -1) continue;
                counts[(mx + _rx) * columns + my + _ry]++;
                if (x > _rx && y > _ry) _angles[n++] = BlockAngle(x, y, mx, my);
                sumX += mx;
                sumY += my;
            }
        double angle = 0, tx = 0, ty = 0;
        if (n > 0)
        {
            sumX /= n;
            sumY /= n;
            angle = CleanMean(_angles.AsSpan(0, n));
            if (angle < 0.001) angle = 0;
        }
        int max = 0;
        for (int y = 2 * _ry; y >= 0; y--)
            for (int x = 0; x <= 2 * _rx; x++)
                if (counts[x * columns + y] > max) (max, tx, ty) = (counts[x * columns + y], x - _rx, y - _ry);
        double px = sumX - width / 2.0, py = sumY - height / 2.0, cos = Math.Cos(angle), sin = Math.Sin(angle);
        tx += (cos - 1) * px - sin * py;
        ty += sin * px + (cos - 1) * py;
        return (Math.Clamp((float)tx, -_rx * 2, _rx * 2), Math.Clamp((float)ty, -_ry * 2, _ry * 2), Math.Clamp((float)angle, -0.1f, 0.1f));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height, origin = 0, width = w, height = h;
        MotionEstimator.Load(f, 0, w, h, _cur);
        if (!_hasRef) _cur.CopyTo(_ref, 0);
        _hasRef = true;
        if (_cx >= 0 && _cy >= 0 && _cw >= 0 && _ch >= 0)
        {
            _cx = Math.Min(_cx, w);
            _cy = Math.Min(_cy, h);
            if ((uint)_cx + (uint)_cw > (uint)w) _cw = w - _cx;
            if ((uint)_cy + (uint)_ch > (uint)h) _ch = h - _cy;
            _cw &= ~15;
            (origin, width, height) = (_cy * w + _cx, _cw, _ch);
        }
        var t = FindMotion(origin, width, height);
        const float alpha = (float)(2.0 / 20);
        _avgX = alpha * t.X + (1.0 - alpha) * _avgX;
        _avgY = alpha * t.Y + (1.0 - alpha) * _avgY;
        _avgAngle = alpha * t.Angle + (1.0 - alpha) * _avgAngle;
        double x = _avgX - t.X, y = _avgY - t.Y, angle = _avgAngle - t.Angle;
        _log?.Write($"{t.X:F6}, {_avgX:F6}, {x:F6}, {t.Y:F6}, {_avgY:F6}, {y:F6}, {t.Angle:F6}, {_avgAngle:F6}, {angle:F6}, {0.0:F6}, {0.0:F6}, {0.0:F6}\n");
        (_lastX, _lastY, _lastAngle) = (x, y, angle) = ((x + _lastX) * 0.9, (y + _lastY) * 0.9, (angle + _lastAngle) * 0.9);

        var o = NewLike(f);
        for (int p = 0; p < 3; p++)
        {
            int pw = PlaneW(In, p), ph = PlaneH(In, p);
            if (p == 0) Transform(_cur, o, 0, pw, ph, (float)x, (float)y, (float)angle);
            else
            {
                MotionEstimator.Load(f, p, pw, ph, _plane);
                Transform(_plane, o, p, pw, ph, (float)(x / (w / pw)), (float)(y / (h / ph)), (float)angle);
            }
        }
        (_cur, _ref) = (_ref, _cur);
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>ff_affine_transform with bilinear interpolation.</summary>
    private void Transform(ReadOnlySpan<byte> s, Frame o, int plane, int w, int h, float shiftX, float shiftY, float angle)
    {
        float cos = (float)Math.Cos(angle), m1 = (float)-Math.Sin(angle), m3 = -m1;
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(plane, y, w);
            for (int x = 0; x < d.Length; x++)
            {
                float u = x * cos + y * m1 + shiftX, v = x * m3 + y * cos + shiftY;
                int def = 0;
                if (_edge > Clamp)
                {
                    d[x] = s[Mirror((int)u, w - 1) + Mirror((int)v, h - 1) * w];
                    continue;
                }
                if (_edge == Original) def = s[y * w + x];
                else if (_edge == Clamp)
                {
                    v = Math.Min(Math.Max(v, 0f), h - 1);
                    u = Math.Min(Math.Max(u, 0f), w - 1);
                    def = s[(int)v * w + (int)u];
                }
                if (u < -1 || u > w || v < -1 || v > h)
                {
                    d[x] = (byte)def;
                    continue;
                }
                int xf = (int)u, xc = xf + 1, yf = (int)v, yc = yf + 1;
                int v1 = At(s, xc, yc, w, h, def), v2 = At(s, xc, yf, w, h, def), v3 = At(s, xf, yc, w, h, def), v4 = At(s, xf, yf, w, h, def);
                d[x] = (byte)(int)(v1 * (u - xf) * (v - yf) + v2 * ((u - xf) * (yc - v)) + v3 * (xc - u) * (v - yf) + v4 * ((xc - u) * (yc - v)));
            }
        }
    }

    private static int At(ReadOnlySpan<byte> s, int x, int y, int w, int h, int def) => (uint)x >= (uint)w || (uint)y >= (uint)h ? def : s[x + y * w];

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

    public override void Dispose()
    {
        _log?.Dispose();
        base.Dispose();
    }
}
