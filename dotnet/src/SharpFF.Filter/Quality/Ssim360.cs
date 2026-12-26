// Port of libavfilter/vf_ssim360.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class Ssim360Filter : CompareFilter
{
    private const int Right = 0, Left = 1, Top = 2, Bottom = 3, Front = 4, Back = 5;
    private const int Tb = 0, Lr = 1, Mono = 2, StereoN = 3;
    private const int Cube32 = 0, Cube23 = 1, Barrel = 2, BarrelSplit = 3, Equirect = 4, ProjectionN = 5;
    private const float Expansion = 1.01f, Pi = MathF.PI, Pi2 = MathF.PI / 2, Pi4 = MathF.PI / 4, Sqrt2 = 1.41421356237309504880f;
    private const float BarrelTheta = Expansion * 2.0f * Pi, BarrelPhi = Expansion * Pi2;
    private const int HistSize = 131072;
    private static readonly double[] s_percentiles = [1.0, 0.9, 0.8, 0.7, 0.6, 0.5, 0.4, 0.3, 0.2, 0.1, 0];

    private struct Bilinear { public int Tl, Tr, Bl, Br, Wtl, Wtr, Wbl, Wbr; }

    private readonly record struct Sampling(int Stride, int X, int Y, int RangeX, int RangeY, int Projection, float Expand);

    private int _refProjection, _mainProjection, _refStereo, _mainStereo;
    private float _refPad, _mainPad;
    private bool _tape;
    private long _net, _ssimFrames;
    private readonly double[] _coef = new double[4], _c = new double[4], _total = new double[4], _histNet = new double[4];
    private readonly double[][] _hist = new double[4][];
    private readonly double[,] _percentileSum = new double[4, 11];
    private double _sum;
    private double[] _density = [];
    private int _densityW, _densityH;
    private readonly Bilinear[]?[,] _refMap = new Bilinear[4, 2][], _mainMap = new Bilinear[4, 2][];
    private readonly int[] _length = new int[4];
    private readonly float[,] _resolution = new float[4, 2];
    private SsimSums _a = new(0), _b = new(0);
    private float[] _row = [];
    private string[] _keys = [];
    private readonly Queue<double[]> _heat = [];
    private int _heatW, _heatH;

    protected internal override void Init()
    {
        base.Init();
        (_refProjection, _mainProjection, _refStereo, _mainStereo) = (Options.I("ref_projection"), Options.I("main_projection"), Options.I("ref_stereo"), Options.I("main_stereo"));
        (_refPad, _mainPad, _tape) = ((float)Options.D("ref_pad"), (float)Options.D("main_pad"), Options.B("use_tape"));
        (_heatW, _heatH) = (Options.I("default_heatmap_width"), Options.I("default_heatmap_height"));
        if (_tape && Options.Str("heatmap_str") is { Length: > 0 } s) ParseHeat(s);
    }

    private void ParseHeat(string s)
    {
        int at = s.IndexOf('\n');
        if (at < 0) throw Invalid("Invalid heatmap syntax");
        foreach (string line in s[(at + 1)..].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var v = new double[_heatW * _heatH];
            var parts = line.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length - 1 > v.Length) throw Invalid("Too many entries in a heat map");
            for (int i = 1; i < parts.Length; i++) v[i - 1] = FilterUtil.ScanFloat(parts[i]) ?? 0;
            _heat.Enqueue(v);
        }
    }

    private static int PW(Link l, int p) => PlaneW(l, p);

    protected internal override void ConfigureOutput(Link o)
    {
        Link r = Inputs[1]!;
        SetUp(r.Desc);
        if (_mainProjection == ProjectionN) _mainProjection = _refProjection;
        if (_mainStereo == StereoN) _mainStereo = _refStereo;
        if (!IsRgb && !Options.B("compute_chroma")) Components = 1;
        int sum = 0;
        for (int i = 0; i < Components; i++) sum += PlaneH(r, i) * PW(r, i);
        for (int i = 0; i < Components; i++) _coef[i] = (double)PlaneH(r, i) * PW(r, i) / sum;
        _keys = [.. Letters.Select(static c => "lavfi.ssim360." + c)];
        if (In.Width != r.Width || In.Height != r.Height || _refProjection != _mainProjection || _refStereo != _mainStereo) _tape = true;
        if (_tape)
        {
            if (_refProjection >= ProjectionN) throw Invalid("Projection is unsupported for the tape based algorithm");
            for (int i = 0; i < Components; i++) _hist[i] = new double[HistSize];
        }
        else
        {
            (_a, _b, _row) = (new(o.Width), new(o.Width), new float[o.Width / 4 + 16]);
            Density(o.Width, o.Height);
        }
        (Sync[0].TimeBase, Sync[1].TimeBase) = (In.TimeBase, r.TimeBase);
        (Sync[0].Sync, Sync[0].Before, Sync[0].After) = (2, SyncExtend.Stop, SyncExtend.Stop);
        (Sync[1].Sync, Sync[1].Before, Sync[1].After) = (1, SyncExtend.Null, SyncExtend.Stop);
        Sync.Configure(null);
    }

    private void Density(int w, int h)
    {
        (_densityW, _densityH, _density) = (w, h, new double[w * h]);
        var v = _density;
        if (_refStereo == Tb) h >>= 1;
        else if (_refStereo == Lr) w >>= 1;
        const double e = Expansion;
        void Face(int cx, int cy, int i, int j, double d)
        {
            v[(cy - 1 - i) * w + cx - 1 - j] = d;
            v[(cy - 1 - i) * w + cx + j] = d;
            v[(cy + i) * w + cx - 1 - j] = d;
            v[(cy + i) * w + cx + j] = d;
        }
        switch (_refProjection)
        {
            case Equirect:
                for (int i = 0; i < h; i++) v.AsSpan(i * w, w).Fill(Math.Cos(((0.5 + i) / h - 0.5) * Math.PI));
                break;
            case Cube32:
                for (int i = 0; i < h / 4; i++)
                    for (int j = 0; j < w / 6; j++)
                    {
                        double r = (0.5 + i) / (h / 2) * (0.5 + i) / (h / 2) + (0.5 + j) / (w / 3) * (0.5 + j) / (w / 3);
                        r /= Expansion * Expansion;
                        double d = Math.Pow(0.25 / (r + 0.25), 1.5);
                        for (int f = 0; f < 6; f++) Face(w / 6 + (f % 3 == 0 ? 0 : f % 3 * w / 3), f < 3 ? h / 4 : h / 4 + h / 2, i, j, d);
                    }
                break;
            case Cube23:
                for (int i = 0; i < h / 6; i++)
                    for (int j = 0; j < w / 4; j++)
                    {
                        double r = (0.5 + i) / (h / 3) * (0.5 + i) / (h / 3) + (0.5 + j) / (w / 2) * (0.5 + j) / (w / 2);
                        r /= (1f + _refPad) * (1f + _refPad);
                        double d = Math.Pow(0.25 / (r + 0.25), 1.5);
                        for (int f = 0; f < 6; f++) Face(f < 3 ? w / 4 : w / 4 + w / 2, h / 6 + f % 3 * h / 3, i, j, d);
                    }
                break;
            case Barrel:
                for (int i = 0; i < h; i++)
                {
                    double d = Math.Cos(((0.5 + i) / h - 0.5) * e * (Math.PI / 2));
                    v.AsSpan(i * w, w * 4 / 5).Fill(d * d * d);
                    for (int j = w * 4 / 5; j < w; j++)
                    {
                        double dx = e * (0.5 + j - w * 0.90) / (w * 0.10), dy = e * (0.5 + i - h * (i < h / 2 ? 0.25 : 0.75)) / (h * 0.25), r = dy * dy + dx * dx;
                        if (r <= 1.0) v[i * w + j] = Math.Pow(1.0 / (r + 1.0), 1.5);
                    }
                }
                break;
        }
        if (_refStereo == Tb)
        {
            for (int i = 0; i < h; i++) v.AsSpan(i * w, w).CopyTo(v.AsSpan((i + h) * w));
        }
        else if (_refStereo == Lr)
        {
            for (int i = 0; i < h; i++)
                for (int j = 0; j < w; j++) v[i * w + j + w] = v[i * w + j];
        }
    }

    private double PlaneScore(Frame f, Frame r, int p)
    {
        int width = PW(Inputs[1]!, p) >> 2, height = PlaneH(Inputs[1]!, p) >> 2;
        double score = 0, total = 0;
        if (height > 1) _a.Load(f, r, p, 0, width, Depth);
        for (int y = 1; y < height; y++)
        {
            (_a, _b) = (_b, _a);
            _a.Load(f, r, p, 4 * y, width, Depth);
            int n = width - 1;
            if (n < 1) continue;
            SsimSums.End(_a, _b, n, Max[0], _row);
            var d = _density.AsSpan(_densityW * (int)((double)y / height * _densityH), _densityW);
            double row = 0;
            for (int i = 0; i < n; i++)
            {
                double weight = d[(int)((0.5 + i) / n * d.Length)];
                row += weight * _row[i];
                total += weight;
            }
            score += row;
        }
        return score / total;
    }

    private static float Wrap(float theta)
    {
        int n = (int)(theta / (2.0f * Pi)) - (theta < 0.0f ? 1 : 0);
        theta -= 2.0f * Pi * n;
        n = (int)(theta / Pi);
        theta -= 2.0f * Pi * n;
        return Math.Min(Pi, Math.Max(-Pi, theta));
    }

    private float Heat(double[]? map, float resolution, float pos)
    {
        if (map == null) return 1;
        float pitch = MathF.Asin(pos * 2), yaw = Wrap(Pi2 * pitch / resolution);
        float ny = 1.0f - (pitch / Pi + 0.5f), nx = yaw / 2.0f / Pi + 0.5f;
        int w = (int)Math.Min(_heatW - 1, Math.Max(0, _heatW * nx)), h = (int)Math.Min(_heatH - 1, Math.Max(0, _heatH * ny));
        return (float)map[h * _heatW + w];
    }

    private static int Sample(ReadOnlySpan<byte> d, bool wide, int max, in Bilinear m)
    {
        int v = wide ? m.Wtl * U16.Get(d, m.Tl) + m.Wtr * U16.Get(d, m.Tr) + m.Wbl * U16.Get(d, m.Bl) + m.Wbr * U16.Get(d, m.Br) : m.Wtl * d[m.Tl] + m.Wtr * d[m.Tr] + m.Wbl * d[m.Bl] + m.Wbr * d[m.Br];
        return ((v + (1 << 15)) >> 16) & max;
    }

    private double Tape(Frame main, Frame r, int p, int eye, double[]? heat)
    {
        Span<int> sums = stackalloc int[2 * 8];
        sums.Clear();
        int cur = 0, blocks = _length[p] >> 2, max = Max[0];
        bool wide = max > 255;
        double score = 0, total = 0;
        ReadOnlySpan<Bilinear> mm = _mainMap[p, eye], rm = _refMap[p, eye];
        ReadOnlySpan<byte> md = main.Data(p), rd = r.Data(p);
        for (int z = 0; z < blocks; z++)
        {
            cur ^= 8;
            for (int b = 0; b < 2; b++)
            {
                int s1 = 0, s2 = 0, ss = 0, s12 = 0;
                for (int y = 4 * z; y < 4 * z + 4; y++)
                    for (int x = 4 * b; x < 4 * b + 4; x++)
                    {
                        int u = Sample(md, wide, max, mm[8 * y + x]), v = Sample(rd, wide, max, rm[8 * y + x]);
                        s1 += u;
                        s2 += v;
                        ss += u * u + v * v;
                        s12 += u * v;
                    }
                (sums[cur + 4 * b], sums[cur + 4 * b + 1], sums[cur + 4 * b + 2], sums[cur + 4 * b + 3]) = (s1, s2, ss, s12);
            }
            if (z == 0) continue;
            int f1 = sums[0] + sums[4] + sums[8] + sums[12], f2 = sums[1] + sums[5] + sums[9] + sums[13], fs = sums[2] + sums[6] + sums[10] + sums[14], f12 = sums[3] + sums[7] + sums[11] + sums[15];
            double ssim;
            if (wide)
            {
                double c1 = .01 * .01 * 64 * max * max, c2 = .03 * .03 * 64 * 63 * max * max;
                double vars = 64.0 * fs - 1.0 * f1 * f1 - 1.0 * f2 * f2, covar = 64.0 * f12 - 1.0 * f1 * f2;
                ssim = (2.0 * f1 * f2 + c1) * (2.0 * covar + c2) / ((1.0 * f1 * f1 + 1.0 * f2 * f2 + c1) * (1.0 * vars + c2));
            }
            else
            {
                const int c1 = (int)(.01 * .01 * 255 * 255 * 64 + .5), c2 = (int)(.03 * .03 * 255 * 255 * 64 * 63 + .5);
                int vars = fs * 64 - f1 * f1 - f2 * f2, covar = f12 * 64 - f1 * f2;
                ssim = (double)(2 * f1 * f2 + c1) * (2 * covar + c2) / ((double)(f1 * f1 + f2 * f2 + c1) * (vars + c2));
            }
            float weight = Heat(heat, _resolution[p, eye], (z - 0.5f) / (blocks - 1.0f) - 0.5f);
            _hist[p][Math.Clamp(ToInt32(ssim * (HistSize - .5)), 0, HistSize - 1)] += weight;
            _histNet[p] += weight;
            score += ssim * weight;
            total += weight;
        }
        return score / total;
    }

    private static Bilinear Position(in Sampling p, float x, float y)
    {
        float fx = Math.Clamp(x * p.RangeX, 0f, p.RangeX) + p.X, fy = Math.Clamp(y * p.RangeY, 0f, p.RangeY) + p.Y;
        if (float.IsNaN(fx)) fx = p.X;
        if (float.IsNaN(fy)) fy = p.Y;
        int x0 = (int)fx, y0 = (int)fy;
        float dx = fx - x0, dy = fy - y0, ix = 1f - dx, iy = 1f - dy;
        int x1 = x0 + (dx > 1e-6 ? 1 : 0), y1 = y0 + (dy > 1e-6 ? 1 : 0);
        return new()
        {
            Tl = x0 + y0 * p.Stride, Tr = x1 + y0 * p.Stride, Bl = x0 + y1 * p.Stride, Br = x1 + y1 * p.Stride,
            Wtl = (int)(ix * iy * 65536f), Wtr = (int)(dx * iy * 65536f), Wbl = (int)(ix * dy * 65536f), Wbr = (int)(dx * dy * 65536f),
        };
    }

    private static int CubeFace(float x, float y, float z, out float fx, out float fy)
    {
        if (MathF.Abs(y) > 0.577f)
        {
            float xh = x / MathF.Abs(y), zh = z / y;
            if (MathF.Abs(xh) <= 1f && MathF.Abs(zh) <= 1f)
            {
                (fx, fy) = (xh, zh);
                return y > 0 ? Top : Bottom;
            }
        }
        if (MathF.Abs(x) > 0.577f)
        {
            float zh = -z / x, yh = y / MathF.Abs(x);
            if (MathF.Abs(zh) <= 1f && MathF.Abs(yh) <= 1f)
            {
                (fx, fy) = (zh, -yh);
                return x > 0 ? Right : Left;
            }
        }
        (fx, fy) = (x / z, -y / MathF.Abs(z));
        return z > 0 ? Front : Back;
    }

    private static Bilinear Project(float phi, float theta, in Sampling p)
    {
        float x, y, abs = MathF.Abs(phi), e = p.Expand;
        switch (p.Projection)
        {
            case Cube23:
            {
                ReadOnlySpan<int> map = [4, 0, 1, 5, 2, 3];
                theta += Pi4;
                float ax = MathF.Cos(phi) * MathF.Sin(theta), ay = MathF.Sin(phi), az = MathF.Cos(phi) * MathF.Cos(theta);
                int face = CubeFace(ax, (ay + az) / Sqrt2, (az - ay) / Sqrt2, out float fx, out float fy);
                if (face is Left or Front or Right) (fx, fy) = (-fy, fx);
                else if (face is Top or Bottom) (fx, fy) = (fx * -1f, fy * -1f);
                x = .5f * (map[face] & 1) + (fx / e + 1f) / 4f;
                y = 1f / 3f * (map[face] >> 1) + (fy / e + 1f) / 6f;
                break;
            }
            case Cube32:
            {
                int face = CubeFace(MathF.Cos(phi) * MathF.Sin(theta), MathF.Sin(phi), MathF.Cos(phi) * MathF.Cos(theta), out float fx, out float fy);
                x = 1f / 3f * (face % 3) + (fx / Expansion + 1f) / 6f;
                y = .5f * (face / 3) + (fy / Expansion + 1f) / 4f;
                break;
            }
            case Barrel:
                if (abs <= Pi4)
                {
                    x = 0.8f * (0.5f + theta / BarrelTheta);
                    y = 0.5f - phi / BarrelPhi;
                }
                else
                {
                    float r = MathF.Cos(abs) / (MathF.Sin(abs) * Expansion), cx = r * MathF.Sin(theta), cy = r * MathF.Cos(theta), offset = 0.25f;
                    if (phi < 0)
                    {
                        cy *= -1.0f;
                        offset += 0.5f;
                    }
                    x = 0.8f + 0.1f * (1.0f + cx);
                    y = offset + 0.25f * cy;
                }
                break;
            case BarrelSplit:
            {
                float turn = theta / Pi + 0.5f;
                if (turn < 0.0f) turn += 2.0f;
                int face = turn >= 1.0f ? 1 : 0;
                if (abs <= Pi4)
                {
                    x = 2.0f / 3.0f * (0.5f + (turn - face - 0.5f) / e);
                    y = 0.25f + 0.5f * face - phi / (Pi * e);
                }
                else
                {
                    float r = MathF.Cos(abs) / (MathF.Sin(abs) * e), cx = r * MathF.Sin(theta), cy = r * MathF.Cos(theta), offset = 0.25f;
                    if (face == 1)
                    {
                        cx *= -1.0f;
                        cy = cy >= 0.0f ? 1 - cy : -1 - cy;
                        offset += 0.5f;
                    }
                    if (phi < 0) cy *= -1.0f;
                    x = 2.0f / 3.0f + 0.5f / 3.0f * (1.0f + cx);
                    y = offset + 0.25f * cy / e;
                }
                break;
            }
            default:
                x = 0.5f + theta / (2.0f * Pi);
                y = 0.5f - phi / Pi;
                break;
        }
        return Position(p, x, y);
    }

    private static float Resolution(int projection, float e, int w, int h) => projection switch
    {
        Cube23 => e / (Sqrt2 * w / 4f),
        Cube32 => Expansion / (w / 6f),
        Barrel => Math.Max(BarrelTheta / (0.8f * w), BarrelPhi / h),
        BarrelSplit => Math.Max(e * Pi / (2.0f / 3.0f * w), e * Pi2 / (h / 2.0f)),
        _ => Math.Max(2.0f * Pi / w, Pi / h),
    };

    private void TapeMaps(Frame main, Frame r)
    {
        int eyes = _mainStereo != Mono && _refStereo != Mono ? 2 : 1, bytes = Max[0] > 255 ? 2 : 1;
        Sampling Of(Link l, Frame f, int p, int eye, int stereo, int projection, float pad)
        {
            int w = PW(l, p), h = PlaneH(l, p), iw = stereo == Lr ? w >> 1 : w, ih = stereo == Tb ? h >> 1 : h;
            return new(f.Stride(p) / bytes, stereo == Lr ? eye * iw : 0, stereo == Tb ? eye * ih : 0, iw - 1, ih - 1, projection, 1f + pad);
        }
        for (int p = 0; p < Components; p++)
            for (int eye = 0; eye < eyes; eye++)
            {
                Sampling rs = Of(Inputs[1]!, r, p, eye, _refStereo, _refProjection, _refPad), ms = Of(In, main, p, eye, _mainStereo, _mainProjection, _mainPad);
                float res = Resolution(_refProjection, 1f + _refPad, rs.RangeX + 1, rs.RangeY + 1), factor = Pi2 / (res * res);
                float start = factor * MathF.Sin(-Pi2 + 4.0f * res), end = factor * MathF.Sin(Pi2 - 3.0f * res), range = end - start;
                float length = (range >= 0 ? range + 2 : range - 2) / 4;
                if (!(length > 0f) || length > int.MaxValue / 4.0f) throw Invalid("invalid tape length");
                int n = _length[p] = (int)length << 2;
                if (n > 1 << 26) throw SharpFFException.NotSupported("the tape is too long");
                Bilinear[] rm = new Bilinear[8 * n], mm = new Bilinear[8 * n];
                (_refMap[p, eye], _mainMap[p, eye], _resolution[p, eye]) = (rm, mm, res);
                for (int y = 0; y < n; y++)
                {
                    float phi = MathF.Asin((start + range * (y / (n - 1.0f))) / factor), theta = Wrap(phi * Pi2 / res);
                    for (int x = 0; x < 8; x++)
                    {
                        float a = phi + res * (3.0f - x);
                        rm[8 * y + x] = Project(a, theta, rs);
                        mm[8 * y + x] = Project(a, theta, ms);
                    }
                }
            }
    }

    protected override void OnEvent()
    {
        bool skip = _net++ % (Options.I("frame_skip_ratio") + 1L) != 0;
        var f = DualGet(out var r);
        if (!skip && r != null) Compare(f, r);
        Send(0, f);
    }

    protected override void Compare(Frame f, Frame r)
    {
        if (_tape && _length[0] == 0) TapeMaps(f, r);
        _heat.TryDequeue(out var heat);
        double all = 0, p50 = 0;
        for (int i = 0; i < Components; i++)
        {
            if (_tape)
            {
                _c[i] = Tape(f, r, i, 0, heat);
                if (_refMap[i, 1] != null) _c[i] = (_c[i] + Tape(f, r, i, 1, heat)) / 2;
            }
            else _c[i] = PlaneScore(f, r, i);
            _total[i] += _c[i];
            all += _coef[i] * _c[i];
        }
        Count = ++_ssimFrames;
        _sum += all;
        if (!_tape) return;
        for (int i = 0; i < Components; i++)
        {
            int at = HistSize - 1;
            double weight = 0;
            for (int p = 0; p < s_percentiles.Length; p++)
            {
                double target = Math.Max((1.0 - s_percentiles[p]) * _histNet[i], 1);
                while (at >= 0 && weight < target) weight += _hist[i][at--];
                double v = (at + 1) / (double)(HistSize - 1);
                if (p == 5) p50 += _coef[i] * v;
                _percentileSum[i, p] += v;
            }
            Array.Clear(_hist[i]);
            _histNet[i] = 0;
        }
        for (int i = 0; i < Components; i++) Meta(f, _keys[i], CFloat((float)_c[Plane(i)], 2));
        Meta(f, "lavfi.ssim360.All", CFloat((float)p50, 2));
        Meta(f, "lavfi.ssim360.dB", CFloat((float)Db(p50, 1), 2));
        if (Stats is not { } s) return;
        s.Write($"n:{_ssimFrames} ");
        for (int i = 0; i < Components; i++) s.Write($"{Letters[i]}:{CFloat(_c[Plane(i)])} ");
        s.Write($"All:{CFloat(p50)} ({CFloat(Db(p50, 1))})\n");
    }

    private static double Db(double v, double weight) => 10 * Math.Log10(weight / (weight - v));

    protected override void Summary()
    {
        string s = "SSIM360";
        for (int i = 0; i < Components; i++) s += $" {Letters[i]}:{CFloat(_total[Plane(i)] / Count)} ({CFloat(Db(_total[Plane(i)], Count))})";
        Info($"{s} All:{CFloat(_sum / Count)} ({CFloat(Db(_sum, Count))})");
        if (!_tape) return;
        for (int p = 0; p < s_percentiles.Length; p++)
        {
            s = $"SSIM360_p{((int)(s_percentiles[p] * 100.0)).ToString(CultureInfo.InvariantCulture)}";
            for (int i = 0; i < Components; i++)
            {
                double v = _percentileSum[i, p] / Count;
                s += $" {Letters[Plane(i)]}:{CFloat(v)} ({CFloat(Db(v, 1))})";
            }
            Info(s);
        }
    }
}
