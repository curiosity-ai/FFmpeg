// Port of libavfilter/vf_curves.c and vf_colorbalance.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    private static void RegisterCurves()
    {
        Add("curves", static () => new CurvesFilter());
        Add("colorbalance", static () => new ColorBalanceFilter());
    }

    internal static readonly PixelFormat[] RgbFormats = [Rgb24, Bgr24, Rgba, Bgra, Abgr, Argb, _0bgr, _0rgb, Rgb0, Bgr0, Rgb48le, Bgr48le, Rgba64le, Bgra64le,
        Gbrp, Gbrap, Gbrp9le, Gbrp10le, Gbrap10le, Gbrp12le, Gbrap12le, Gbrp14le, Gbrp16le, Gbrap16le];
}

public sealed class CurvesFilter : Filter
{
    private static readonly string?[][] s_presets =
    [
        [null, null, null, null],
        ["0.129/1 0.466/0.498 0.725/0", "0.109/1 0.301/0.498 0.517/0", "0.098/1 0.235/0.498 0.423/0", null],
        ["0/0 0.25/0.156 0.501/0.501 0.686/0.745 1/1", "0/0 0.25/0.188 0.38/0.501 0.745/0.815 1/0.815", "0/0 0.231/0.094 0.709/0.874 1/1", null],
        [null, null, null, "0/0 0.5/0.4 1/1"],
        [null, null, null, "0/0 0.149/0.066 0.831/0.905 0.905/0.98 1/1"],
        [null, null, null, "0/0 0.4/0.5 1/1"],
        [null, null, null, "0/0 0.305/0.286 0.694/0.713 1/1"],
        [null, null, null, "0/0 0.286/0.219 0.639/0.643 1/1"],
        [null, null, null, "0/1 1/0"],
        [null, null, null, "0/0 0.301/0.196 0.592/0.6 0.686/0.737 1/1"],
        ["0/0.11 0.42/0.51 1/0.95", "0/0 0.50/0.48 1/1", "0/0.22 0.49/0.44 1/0.8", null],
    ];

    private readonly string?[] _points = new string?[4];
    private readonly byte[][] _lut = new byte[3][];
    private readonly ushort[][] _lut16 = new ushort[3][];
    private static readonly string[] s_names = ["red", "green", "blue", "master"];
    private string? _all;
    private bool _pchip, _psfileRead, _plotted;
    private int _preset;

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(FilterRegistry.RgbFormats));

    protected internal override void Init()
    {
        for (int i = 0; i < 4; i++) _points[i] = Options.Get(s_names[i]);
        _all = Options.Get("all");
        _preset = Options.I("preset");
        SetPoints();
    }

    private void ReadPhotoshop(string file)
    {
        byte[] b;
        try { b = File.ReadAllBytes(file); }
        catch (Exception e) when (FileErrors.Is(e)) { throw FileErrors.Of("curves", e, file, ErrorCode.NoDevice); }
        int pos = 2, curves = Read();
        for (int i = 0; i < Math.Min(curves, 4); i++)
        {
            var s = new System.Text.StringBuilder();
            for (int n = Read(); n > 0; n--)
            {
                int y = Read(), x = Read();
                s.Append(CultureInfo.InvariantCulture, $"{x / 255.0:F6}/{y / 255.0:F6} ");
            }
            if (s.Length > 0) _points[(i + 3) & 3] ??= s.ToString();
        }

        int Read()
        {
            if (pos + 2 > b.Length) throw SharpFFException.InvalidData("curves: truncated curves file");
            pos += 2;
            return BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(pos - 2));
        }
    }

    private static (double X, double Y)[] Parse(string? s, int scale)
    {
        var r = new List<(double X, double Y)>();
        var p = s.AsSpan();
        while (!p.IsEmpty)
        {
            double x = Next(ref p), y = Next(ref p);
            if (x is < 0 or > 1 || y is < 0 or > 1) throw SharpFFException.InvalidArgument($"Invalid key point coordinates ({x};{y}), x and y must be in the [0;1] range.");
            if (double.IsNaN(x) || double.IsNaN(y)) throw SharpFFException.InvalidArgument("Invalid key point coordinates");
            if (r.Count > 0 && (int)(r[^1].X * scale) >= (int)(x * scale))
                throw SharpFFException.InvalidArgument($"Key point coordinates ({r[^1].X};{r[^1].Y}) and ({x};{y}) are too close from each other or not strictly increasing on the x-axis");
            r.Add((x, y));
        }
        return [.. r];

        static double Next(ref ReadOnlySpan<char> p)
        {
            double v = Expr.ParseNumber(p, out int n);
            p = p[Math.Min(n + 1, p.Length)..];
            return v;
        }
    }

    private static ushort Clip(double v, int max) => (ushort)Math.Clamp(CMath.ToInt(v), 0, max);

    private static void Natural(Span<ushort> y, (double X, double Y)[] p, int scale)
    {
        int n = p.Length;
        double[] h = new double[n - 1], r = new double[n], bd = new double[n], md = new double[n], ad = new double[n];
        for (int i = 0; i < n - 1; i++) h[i] = p[i + 1].X - p[i].X;
        for (int i = 1; i < n - 1; i++) r[i] = 6 * ((p[i + 1].Y - p[i].Y) / h[i] - (p[i].Y - p[i - 1].Y) / h[i - 1]);
        md[0] = md[n - 1] = 1;
        for (int i = 1; i < n - 1; i++) (bd[i], md[i], ad[i]) = (h[i - 1], 2 * (h[i - 1] + h[i]), h[i]);
        for (int i = 1; i < n; i++)
        {
            double den = md[i] - bd[i] * ad[i - 1], k = den != 0 ? 1.0 / den : 1.0;
            ad[i] *= k;
            r[i] = (r[i] - bd[i] * r[i - 1]) * k;
        }
        for (int i = n - 2; i >= 0; i--) r[i] -= ad[i] * r[i + 1];
        y[..(int)(p[0].X * scale)].Fill(Clip(p[0].Y * scale, scale));
        for (int i = 0; i < n - 1; i++)
        {
            double a = p[i].Y, b = (p[i + 1].Y - a) / h[i] - h[i] * r[i] / 2.0 - h[i] * (r[i + 1] - r[i]) / 6.0, c = r[i] / 2.0, d = (r[i + 1] - r[i]) / (6.0 * h[i]);
            int start = (int)(p[i].X * scale), end = (int)(p[i + 1].X * scale);
            for (int x = start; x <= end; x++)
            {
                double xx = (x - start) * 1.0 / scale, yy = a + b * xx + c * xx * xx + d * xx * xx * xx;
                y[x] = Clip(yy * scale, scale);
            }
        }
        y[(int)(p[n - 1].X * scale)..].Fill(Clip(p[n - 1].Y * scale, scale));
    }

    private static int Sign(double x) => x > 0 ? 1 : x < 0 ? -1 : 0;

    private static double Edge(double h0, double h1, double m0, double m1)
    {
        double d = ((2 * h0 + h1) * m0 - h0 * m1) / (h0 + h1);
        return Sign(d) != Sign(m0) ? 0 : Sign(m0) != Sign(m1) && Math.Abs(d) > 3 * Math.Abs(m0) ? 3 * m0 : d;
    }

    /// <summary>Piecewise monotonic cubic interpolation.</summary>
    private static void Pchip(Span<ushort> y, (double X, double Y)[] p, int scale)
    {
        int n = p.Length;
        double[] xi = new double[n], fi = new double[n], di = new double[n], h = new double[n - 1], m = new double[n - 1];
        for (int i = 0; i < n; i++) (xi[i], fi[i]) = (p[i].X * scale, p[i].Y * scale);
        for (int i = 0; i < n - 1; i++)
        {
            h[i] = xi[i + 1] - xi[i];
            m[i] = (fi[i + 1] - fi[i]) / h[i];
        }
        if (n == 2)
        {
            double b = fi[0] - xi[0] * m[0];
            for (int i = 0; i < y.Length; i++) y[i] = Clip(i * m[0] + b, scale);
            return;
        }
        for (int i = 0; i < n - 2; i++)
        {
            if (Sign(m[i + 1]) != Sign(m[i]) || m[i + 1] == 0 || m[i] == 0) continue;
            double w1 = 2 * h[i + 1] + h[i], w2 = h[i + 1] + 2 * h[i];
            di[i + 1] = (w1 + w2) / (w1 / m[i] + w2 / m[i + 1]);
        }
        di[0] = Edge(h[0], h[1], m[0], m[1]);
        di[n - 1] = Edge(h[n - 2], h[n - 3], m[n - 2], m[n - 3]);
        int x = 0;
        for (; x < xi[0]; x++) y[x] = Clip(fi[0], scale);
        for (int i = 0; i < n - 1; i++)
            for (; x < xi[i + 1]; x++)
            {
                double xx = (x - xi[i]) / h[i];
                y[x] = Clip(Half(1 - xx, fi[i], -h[i] * di[i]) + Half(xx, fi[i + 1], h[i] * di[i + 1]), scale);
            }
        if (x > 0) y[x..].Fill(Clip(fi[n - 1], scale));

        static double Half(double x, double f, double d)
        {
            double x2 = x * x, x3 = x2 * x;
            return f * (3.0 * x2 - 2.0 * x3) + d * (x3 - x2);
        }
    }

    protected internal override void ConfigureInput(Link l)
    {
        int depth = l.Desc.Comp[0].Depth, size = 1 << depth;
        var graph = new ushort[4][];
        var points = new (double, double)[4][];
        for (int i = 0; i < 4; i++)
        {
            var g = graph[i] = new ushort[depth > 8 ? 65536 : 256];
            var p = points[i] = Parse(_points[i], size - 1);
            var y = g.AsSpan(0, size);
            if (p.Length == 0) for (int x = 0; x < size; x++) y[x] = (ushort)x;
            else if (p.Length == 1) y.Fill(Clip(p[0].Item2 * (size - 1), size - 1));
            else if (_pchip) Pchip(y, p, size - 1);
            else Natural(y, p, size - 1);
        }
        for (int i = 0; i < 3; i++)
        {
            if (_points[3] is not null) for (int x = 0; x < size; x++) graph[i][x] = graph[3][graph[i][x]];
            if (depth > 8) _lut16[i] = graph[i];
            else _lut[i] = Array.ConvertAll(graph[i], static v => (byte)v);
        }
        if (Options.Get("plot") is not { } file || _plotted) return;
        Plot(file, graph, points, size);
        _plotted = true;
    }

    private static void Plot(string file, ushort[][] graph, (double X, double Y)[][] points, int size)
    {
        ReadOnlySpan<string> colors = ["red", "green", "blue", "#404040"];
        double scale = 1.0 / (size - 1);
        var c = CultureInfo.InvariantCulture;
        try
        {
            using var w = new StreamWriter(file);
            w.Write("set xtics 0.1\nset ytics 0.1\nset size square\nset grid\n");
            for (int i = 0; i < 4; i++)
            {
                w.Write($"{(i > 0 ? ", " : "plot ")}'-' using 1:2 with lines lc '{colors[i]}' title ''");
                if (points[i].Length > 0) w.Write($", '-' using 1:2 with points pointtype 3 lc '{colors[i]}' title ''");
            }
            w.Write("\n");
            for (int i = 0; i < 4; i++)
            {
                for (int x = 0; x < size; x++) w.Write(string.Create(c, $"{x * scale:F6} {graph[i][x] * scale:F6}\n"));
                w.Write("e\n");
                foreach (var (x, y) in points[i]) w.Write(string.Create(c, $"{x:F6} {y:F6}\n"));
                if (points[i].Length > 0) w.Write("e\n");
            }
        }
        catch (Exception e) when (FileErrors.Is(e)) { Log.Write(LogLevel.Error, $"Cannot open file '{file}' for writing: {e.Message}"); }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        bool wide = d.Comp[0].Depth > 8;
        for (int y = 0; y < f.Height; y++)
        {
            if (d.Has(PixFmtFlags.Planar))
                for (int c = 0; c < 3; c++)
                    if (wide) FilterUtil.Lookup16(f.Row(d.Comp[c].Plane, y, f.Width * 2), _lut16[c]);
                    else FilterUtil.Lookup(f.Row(d.Comp[c].Plane, y, f.Width), _lut[c]);
            else
            {
                int step = d.Comp[0].Step;
                var row = f.Row(0, y, f.Width * step);
                if (wide) Packed16(row, step, d.Comp[0].Offset, d.Comp[1].Offset, d.Comp[2].Offset);
                else Packed8(row, step, d.Comp[0].Offset, d.Comp[1].Offset, d.Comp[2].Offset);
            }
        }
        Send(0, f);
    }

    private void Packed8(Span<byte> p, int step, int r, int g, int b)
    {
        ReadOnlySpan<byte> tr = _lut[0].AsSpan(0, 256), tg = _lut[1].AsSpan(0, 256), tb = _lut[2].AsSpan(0, 256);
        for (; p.Length >= step; p = p[step..])
        {
            p[r] = tr[p[r]];
            p[g] = tg[p[g]];
            p[b] = tb[p[b]];
        }
    }

    private void Packed16(Span<byte> p, int step, int r, int g, int b)
    {
        ReadOnlySpan<ushort> tr = _lut16[0].AsSpan(0, 65536), tg = _lut16[1].AsSpan(0, 65536), tb = _lut16[2].AsSpan(0, 65536);
        for (; p.Length >= step; p = p[step..])
        {
            Map(p.Slice(r, 2), tr);
            Map(p.Slice(g, 2), tg);
            Map(p.Slice(b, 2), tb);
        }

        static void Map(Span<byte> p, ReadOnlySpan<ushort> t) => BinaryPrimitives.WriteUInt16LittleEndian(p, t[BinaryPrimitives.ReadUInt16LittleEndian(p)]);
    }

    /// <summary>curves_init: fills the curves that have no points yet.</summary>
    private void SetPoints()
    {
        _pchip = Options.I("interp") == 1;
        for (int i = 0; i < 3; i++) _points[i] ??= _all;
        if (!_psfileRead && Options.Get("psfile") is { } file)
        {
            ReadPhotoshop(file);
            _psfileRead = true;
        }
        for (int i = 0; i < 4; i++) _points[i] ??= s_presets[_preset][i];
        _preset = 0; // a later command starts without it
    }

    protected override bool OnCommand(string cmd, string arg)
    {
        if (!Options.SetRuntime(Name, cmd, arg)) return false;
        int curve = cmd switch { "red" or "r" => 0, "green" or "g" => 1, "blue" or "b" => 2, "master" or "m" => 3, _ => -1 };
        if (curve >= 0) _points[curve] = arg;
        else if (cmd == "plot") _plotted = false;
        else
        {
            if (cmd == "psfile") _psfileRead = false;
            if (cmd == "preset") _preset = Options.I("preset");
            _all = cmd == "all" ? arg : null;
            Array.Clear(_points);
        }
        SetPoints();
        ConfigureInput(In);
        return true;
    }
}

public sealed class ColorBalanceFilter : Filter
{
    private readonly float[] _p = new float[9]; // shadows, midtones, highlights of r, g, b
    private bool _keepLightness;
    private float[] _row = [];

    protected override bool GenericTimeline => true;
    protected override bool NeedsWritable => true;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Of(FilterRegistry.RgbFormats));

    protected internal override void Init()
    {
        for (int i = 0; i < 9; i++) _p[i] = (float)Options.Double($"{"rgb"[i % 3]}{"smh"[i / 3]}", -1, 1);
        _keepLightness = Options.Bool("pl");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        int depth = d.Comp[0].Depth, n = f.Width + 7 & ~7;
        if (_row.Length < 3 * n) _row = new float[3 * n];
        Span<float> r = _row.AsSpan(0, n), g = _row.AsSpan(n, n), b = _row.AsSpan(2 * n, n);
        bool planar = d.Has(PixFmtFlags.Planar);
        for (int y = 0; y < f.Height; y++)
        {
            for (int c = 0; c < 3; c++)
            {
                var t = c == 0 ? r : c == 1 ? g : b;
                var p = d.Comp[c];
                Load(f.Row(planar ? p.Plane : 0, y, f.Width * p.Step)[p.Offset..], t[..f.Width], p.Step, depth > 8);
            }
            Process(r, g, b, (1 << depth) - 1);
            for (int c = 0; c < 3; c++)
            {
                var p = d.Comp[c];
                Store(c == 0 ? r[..f.Width] : c == 1 ? g[..f.Width] : b[..f.Width], f.Row(planar ? p.Plane : 0, y, f.Width * p.Step)[p.Offset..], p.Step, depth > 8);
            }
        }
        Send(0, f);
    }

    private static void Load(ReadOnlySpan<byte> s, Span<float> d, int step, bool wide)
    {
        if (wide)
        {
            for (int i = 0, o = 0; i < d.Length; i++, o += step) d[i] = BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
            return;
        }
        if (step == 1)
            for (; d.Length >= 8; d = d[8..], s = s[8..])
                Vector256.ConvertToSingle(Vector256.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte()).ToVector256()).AsInt32()).CopyTo(d);
        for (int i = 0, o = 0; i < d.Length; i++, o += step) d[i] = s[o];
    }

    /// <summary>The values are integers in range already.</summary>
    private static void Store(ReadOnlySpan<float> s, Span<byte> d, int step, bool wide)
    {
        if (wide)
        {
            for (int i = 0, o = 0; i < s.Length; i++, o += step) BinaryPrimitives.WriteUInt16LittleEndian(d[o..], (ushort)(int)s[i]);
            return;
        }
        if (step == 1)
            for (; s.Length >= 8; s = s[8..], d = d[8..])
            {
                var v = Vector256.ConvertToInt32(Vector256.Create(s)).AsUInt32();
                var h = Vector128.Narrow(v.GetLower(), v.GetUpper());
                BinaryPrimitives.WriteUInt64LittleEndian(d, Vector128.Narrow(h, h).AsUInt64().ToScalar());
            }
        for (int i = 0, o = 0; i < s.Length; i++, o += step) d[o] = (byte)(int)s[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Max(Vector256<float> a, Vector256<float> b) => Vector256.ConditionalSelect(Vector256.GreaterThan(a, b), a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Min(Vector256<float> a, Vector256<float> b) => Vector256.ConditionalSelect(Vector256.GreaterThan(a, b), b, a);
    /// <summary>av_clipf to 0..1: NaN gives 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Clip(Vector256<float> a)
    {
        a = Vector256.ConditionalSelect(Vector256.GreaterThan(a, Vector256<float>.Zero), a, Vector256<float>.Zero);
        return Vector256.ConditionalSelect(Vector256.LessThan(a, Vector256<float>.One), a, Vector256<float>.One);
    }

    private void Process(Span<float> pr, Span<float> pg, Span<float> pb, float range)
    {
        const float a = 4f, b0 = 0.333f, scale = 0.7f;
        var (va, vb, vs, half, one, vmax) = (Vector256.Create(a), Vector256.Create(b0), Vector256.Create(scale), Vector256.Create(0.5f), Vector256<float>.One, Vector256.Create(range));
        var (s0, m0, h0) = (Vector256.Create(_p[0]), Vector256.Create(_p[3]), Vector256.Create(_p[6]));
        var (s1, m1, h1) = (Vector256.Create(_p[1]), Vector256.Create(_p[4]), Vector256.Create(_p[7]));
        var (s2, m2, h2) = (Vector256.Create(_p[2]), Vector256.Create(_p[5]), Vector256.Create(_p[8]));
        for (; pr.Length >= 8; pr = pr[8..], pg = pg[8..], pb = pb[8..])
        {
            var r = Vector256.Create((ReadOnlySpan<float>)pr) / vmax;
            var g = Vector256.Create((ReadOnlySpan<float>)pg) / vmax;
            var b = Vector256.Create((ReadOnlySpan<float>)pb) / vmax;
            var l = Max(Max(r, g), b) + Min(Min(r, g), b);
            var ks = Clip((vb - l) * va + half) * vs;
            var km = Clip((l - vb) * va + half) * Clip((one - l - vb) * va + half) * vs;
            var kh = Clip((l + vb - one) * va + half) * vs;
            r = Clip(r + s0 * ks + m0 * km + h0 * kh);
            g = Clip(g + s1 * ks + m1 * km + h1 * kh);
            b = Clip(b + s2 * ks + m2 * km + h2 * kh);
            if (_keepLightness) Lightness(ref r, ref g, ref b, l * half);
            Vector256.Round(r * vmax).CopyTo(pr);
            Vector256.Round(g * vmax).CopyTo(pg);
            Vector256.Round(b * vmax).CopyTo(pb);
        }
    }

    private static void Lightness(ref Vector256<float> r, ref Vector256<float> g, ref Vector256<float> b, Vector256<float> l)
    {
        var (max, min, sixty, one, two) = (Max(Max(r, g), b), Min(Min(r, g), b), Vector256.Create(60f), Vector256<float>.One, Vector256.Create(2f));
        var d = max - min;
        var h = sixty * (Vector256.Create(4f) + (r - g) / d);
        h = Vector256.ConditionalSelect(Vector256.Equals(max, g), sixty * (two + (b - r) / d), h);
        h = Vector256.ConditionalSelect(Vector256.Equals(max, r), sixty * (Vector256<float>.Zero + (g - b) / d), h);
        h = Vector256.AndNot(h, Vector256.Equals(r, g) & Vector256.Equals(g, b));
        h = Vector256.ConditionalSelect(Vector256.LessThan(h, Vector256<float>.Zero), h + Vector256.Create(360f), h);
        var s = Vector256.AndNot(d / (one - Vector256.Abs(two * l - one)), Vector256.Equals(max, one) | Vector256.Equals(min, Vector256<float>.Zero));
        var a = s * Min(l, one - l);
        h /= Vector256.Create(30f);
        r = Hue(h, l, a);
        g = Hue(Vector256.Create(8f) + h, l, a);
        b = Hue(Vector256.Create(4f) + h, l, a);
    }

    private static Vector256<float> Hue(Vector256<float> k, Vector256<float> l, Vector256<float> a)
    {
        var twelve = Vector256.Create(12f);
        k = Vector256.ConditionalSelect(Vector256.GreaterThanOrEqual(k, twelve), k - twelve, k); // fmodf: k is below 24
        var t = Min(Min(k - Vector256.Create(3f), Vector256.Create(9f) - k), Vector256<float>.One);
        return Clip(l - a * Max(t, -Vector256<float>.One));
    }

    protected override void OnOptionsChanged() => Init();
}
