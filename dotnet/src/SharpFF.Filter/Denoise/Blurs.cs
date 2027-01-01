// Port of libavfilter/vf_guided.c, vf_varblur.c, vf_yaepblur.c and vf_avgblur.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterDenoiseEnd()
    {
        Add("removegrain", static () => new RemoveGrainFilter());
        Add("guided", static () => new GuidedFilter());
        Add("varblur", static () => new VariableBlurFilter());
        Add("yaepblur", static () => new YaepBlurFilter());
        Add("avgblur", static () => new AverageBlurFilter());
        Add("noise", static () => new NoiseFilter());
        Add("bitplanenoise", static () => new BitPlaneNoiseFilter());
        foreach (string n in (ReadOnlySpan<string>)["convolution", "prewitt", "sobel", "roberts", "kirsch", "scharr"]) Add(n, static () => new ConvolutionFilter());
    }

}

public sealed class GuidedFilter : SyncFilter
{
    private bool _guided;
    private int _radius, _sub, _planes;
    private float _eps;
    private float[] _i = [], _ii = [], _p = [], _ip = [], _mi = [], _mii = [], _mp = [], _mip = [], _pad = [];

    protected override bool UsesFrameSync => _guided;

    protected internal override void Init()
    {
        _guided = Options.I("guidance") != 0;
        (_radius, _sub, _planes, _eps) = (Options.I("radius"), Options.I("sub"), Options.I("planes"), (float)Options.D("eps"));
        if (Options.I("mode") == 0) _sub = 1;
        else _radius = _radius >= _sub ? _radius / _sub : 1;
        Options.SetValue("radius", _radius);
        Options.SetValue("sub", _sub);
        SetInputs(_guided ? 2 : 1);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        int n = o.Width * o.Height;
        (_i, _ii, _p, _ip) = (new float[n], new float[n], new float[n], new float[n]);
        (_mi, _mii, _mp, _mip) = (new float[n], new float[n], new float[n], new float[n]);
        _pad = new float[(o.Width + 2 * _radius + 16) * o.Height];
        if (!_guided) return;
        if (In.Width != Inputs[1]!.Width || In.Height != Inputs[1]!.Height) throw Invalid("Width and height of input videos must be same.");
        ConfigureAll(SyncExtend.Infinity, SyncExtend.Infinity);
        Sync[0].Sync = 2;
        Sync.Configure(null); // C copies the time base before this, when it is not known yet: that of the first input stays
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_guided) { base.OnFrame(pad, f); return; }
        Process(f, f);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_guided) base.OnEof(pad, pts);
        else SendEof(0, Rescale(pts, In.TimeBase, Out.TimeBase));
    }

    protected internal override bool Request() => _guided ? base.Request() : In is { Eof: false, Closed: false } && In.Src.Request();

    protected override void OnEvent()
    {
        var m = DualGet(out var g);
        Process(m, g);
    }

    private void Process(Frame f, Frame? guide)
    {
        if (!Enabled || guide == null) { Send(0, f); return; }
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((_planes >> p & 1) == 0) CopyPlane(o, p, f, p, PlaneW(p) * ((Depth + 7) / 8), PlaneH(p));
            else if (Depth <= 8) Plane<U8>(f, guide, o, p, PlaneW(p), PlaneH(p));
            else Plane<U16>(f, guide, o, p, PlaneW(p), PlaneH(p));
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Box(ReadOnlySpan<float> s, Span<float> d, int w, int h)
    {
        int r = _radius, stride = w + 2 * r + 8, n = (2 * r + 1) * (2 * r + 1);
        for (int y = 0; y < h; y++)
        {
            var line = _pad.AsSpan(y * stride, stride);
            var row = s.Slice(y * w, w);
            line[..r].Fill(row[0]);
            row.CopyTo(line[r..]);
            line[(r + w)..].Fill(row[^1]);
        }
        Span<float> last = stackalloc float[8];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x += 8)
            {
                // the order of the additions matters for the rounding
                var t = Vector256<float>.Zero;
                for (int j = -r; j <= r; j++)
                {
                    var line = _pad.AsSpan(Math.Clamp(y + j, 0, h - 1) * stride + x, 2 * r + 8);
                    for (; line.Length >= 8; line = line[1..]) t += Vector256.Create((ReadOnlySpan<float>)line);
                }
                t /= Vector256.Create((float)n);
                if (x <= w - 8) t.CopyTo(d[(y * w + x)..]);
                else
                {
                    t.CopyTo(last);
                    last[..(w - x)].CopyTo(d[(y * w + x)..]);
                }
            }
    }

    private void Plane<T>(Frame src, Frame guide, Frame dst, int p, int width, int height) where T : struct, IPix
    {
        int sub = _sub, h = (height + sub - 1) / sub, w = (width + sub - 1) / sub, n = w * h;
        float max = (1 << Depth) - 1;
        Span<float> i0 = _i.AsSpan(0, n), ii = _ii.AsSpan(0, n), g = _p.AsSpan(0, n), ip = _ip.AsSpan(0, n);
        Span<float> mi = _mi.AsSpan(0, n), mii = _mii.AsSpan(0, n), mp = _mp.AsSpan(0, n), mip = _mip.AsSpan(0, n);
        for (int y = 0, x = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = src.Row(p, y * sub, width * T.Size), r = guide.Row(p, y * sub, width * T.Size);
            for (int j = 0; j < w; j++, x++)
            {
                float a = T.Get(s, j * sub) / max, b = T.Get(r, j * sub) / max;
                (i0[x], ii[x], g[x], ip[x]) = (a, a * a, b, a * b);
            }
        }
        Box(i0, mi, w, h);
        Box(ii, mii, w, h);
        Box(g, mp, w, h);
        Box(ip, mip, w, h);
        for (int x = 0; x < n; x++)
        {
            float varI = mii[x] - mi[x] * mi[x], cov = mip[x] - mi[x] * mp[x];
            float a = cov / (varI + _eps);
            i0[x] = a;
            g[x] = mp[x] - a * mi[x];
        }
        Box(i0, mi, w, h);
        Box(g, mp, w, h);
        for (int y = 0; y < height; y++)
        {
            ReadOnlySpan<byte> s = src.Row(p, y, width * T.Size);
            var d = dst.Row(p, y, width * T.Size);
            ReadOnlySpan<float> a = mi.Slice(y / sub * w, w), b = mp.Slice(y / sub * w, w);
            int x = 0;
            if (sub == 1)
                for (; x <= width - 8; x += 8)
                    T.Store8(d, x, Vector256.ConvertToInt32Native(Vector256.Create(a.Slice(x, 8)) * Vector256.ConvertToSingle(T.Load8(s, x)) + Vector256.Create(b.Slice(x, 8)) * max));
            for (; x < width; x++) T.Put(d, x, (int)(a[x / sub] * T.Get(s, x) + b[x / sub] * max));
        }
    }


    protected override void OnOptionsChanged()
    {
        (_radius, _sub, _planes, _eps) = (Options.I("radius"), Options.I("sub"), Options.I("planes"), (float)Options.D("eps"));
        _pad = new float[(Out.Width + 2 * _radius + 16) * Out.Height];
    }
}

public sealed class VariableBlurFilter : SyncFilter
{
    private int _min, _max, _planes;
    private uint[] _sat32 = [];
    private ulong[] _sat64 = [];
    private double[] _satF = [];

    protected internal override void Init()
    {
        (_min, _max, _planes) = (Options.I("min_r"), Options.I("max_r"), Options.I("planes"));
        if (_max <= _min) _max = _min + 1;
        SetInputs(2);
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if (In.Width != Inputs[1]!.Width || In.Height != Inputs[1]!.Height) throw Invalid($"First input link main parameters (size {In.Width}x{In.Height}) do not match the corresponding second input link radius parameters");
        int n = (o.Width + 1) * (o.Height + 1);
        if (Depth <= 8) _sat32 = new uint[n];
        else if (Depth <= 16) _sat64 = new ulong[n];
        else _satF = new double[n];
        Sync.ConfigureDual(In, Inputs[1]!, Options);
        o.TimeBase = Sync.TimeBase;
    }

    protected override void OnEvent()
    {
        var f = DualGetWritable(out var radius);
        if (radius != null)
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                int w = PlaneW(p), h = PlaneH(p);
                if ((_planes >> p & 1) == 0 || w < 2 || h < 2) continue;
                if (Depth <= 8) Plane8(f, radius, p, w, h);
                else if (Depth <= 16) Plane16(f, radius, p, w, h);
                else PlaneF(f, radius, p, w, h);
            }
        Send(0, f);
    }

    private (float Min, float Scale) Range(int depth)
    {
        float lo = 2f * _min + 1f, hi = 2f * _max + 1f;
        return (lo, (hi - lo) / ((1 << depth) - 1));
    }

    private readonly ref struct Area
    {
        public readonly int TL, TR, BL, BR, Div;
        public Area(int r, int x, int y, int w, int h, int stride)
        {
            int l = x - Math.Min(r, x), rr = x + Math.Min(r, w - x - 1), t = y - Math.Min(r, y), b = y + Math.Min(r, h - y - 1);
            (TL, TR, BL, BR, Div) = (t * stride + l, t * stride + rr, b * stride + l, b * stride + rr, (rr - l) * (b - t));
        }
    }

    private void Plane8(Frame f, Frame radius, int p, int w, int h)
    {
        int stride = Out.Width + 1;
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(p, y, w);
            ReadOnlySpan<uint> a = _sat32.AsSpan(y * stride, w);
            var d = _sat32.AsSpan((y + 1) * stride, w);
            uint sum = 0;
            for (int x = 1; x < d.Length; x++) d[x] = (sum += s[x - 1]) + a[x];
        }
        var (lo, scale) = Range(Depth);
        int max = (1 << Depth) - 1;
        ReadOnlySpan<uint> sat = _sat32;
        for (int y = 0; y < h; y++)
        {
            var r = radius.Row(p, y, w);
            var d = f.Row(p, y, w);
            for (int x = 0; x < w; x++)
            {
                float rf = Math.Clamp(lo + Math.Max(0f, 2 * r[x] + 1 - lo) * scale, lo, int.MaxValue / 2);
                int ri = (int)MathF.Floor(rf);
                Area a = new(ri, x, y, w, h, stride), b = new(ri + 1, x, y, w, h, stride);
                float p0 = (sat[a.BR] + sat[a.TL] - sat[a.BL] - sat[a.TR]) / (uint)a.Div, n0 = (sat[b.BR] + sat[b.TL] - sat[b.BL] - sat[b.TR]) / (uint)b.Div;
                d[x] = (byte)Math.Clamp((int)MathF.Round(p0 + (n0 - p0) * (rf - ri)), 0, max);
            }
        }
    }

    private void Plane16(Frame f, Frame radius, int p, int w, int h)
    {
        int stride = Out.Width + 1;
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(p, y, 2 * w);
            ReadOnlySpan<ulong> a = _sat64.AsSpan(y * stride, w);
            var d = _sat64.AsSpan((y + 1) * stride, w);
            ulong sum = 0;
            for (int x = 1; x < d.Length; x++) d[x] = (sum += (uint)U16.Get(s, x - 1)) + a[x];
        }
        var (lo, scale) = Range(Depth);
        int max = (1 << Depth) - 1;
        ReadOnlySpan<ulong> sat = _sat64;
        for (int y = 0; y < h; y++)
        {
            var r = radius.Row(p, y, 2 * w);
            var d = f.Row(p, y, 2 * w);
            for (int x = 0; x < w; x++)
            {
                float rf = Math.Clamp(lo + Math.Max(0f, 2 * U16.Get(r, x) + 1 - lo) * scale, lo, int.MaxValue / 2);
                int ri = (int)MathF.Floor(rf);
                Area a = new(ri, x, y, w, h, stride), b = new(ri + 1, x, y, w, h, stride);
                float p0 = (sat[a.BR] + sat[a.TL] - sat[a.BL] - sat[a.TR]) / (ulong)a.Div, n0 = (sat[b.BR] + sat[b.TL] - sat[b.BL] - sat[b.TR]) / (ulong)b.Div;
                U16.Put(d, x, Math.Clamp((int)MathF.Round(p0 + (n0 - p0) * (rf - ri)), 0, max));
            }
        }
    }

    private void PlaneF(Frame f, Frame radius, int p, int w, int h)
    {
        int stride = Out.Width + 1;
        for (int y = 0; y < h; y++)
        {
            var s = f.Row(p, y, 4 * w);
            ReadOnlySpan<double> a = _satF.AsSpan(y * stride, w);
            var d = _satF.AsSpan((y + 1) * stride, w);
            double sum = 0;
            for (int x = 1; x < d.Length; x++) d[x] = (sum += Pix.F32(s, x - 1)) + a[x];
        }
        var (lo, scale) = Range(1);
        ReadOnlySpan<double> sat = _satF;
        for (int y = 0; y < h; y++)
        {
            var r = radius.Row(p, y, 4 * w);
            var d = f.Row(p, y, 4 * w);
            for (int x = 0; x < w; x++)
            {
                float m = 2 * Pix.F32(r, x) + 1 - lo, rf = Math.Clamp(lo + (0f > m ? 0f : m) * scale, lo, int.MaxValue / 2);
                int ri = (int)MathF.Floor(rf);
                Area a = new(ri, x, y, w, h, stride), b = new(ri + 1, x, y, w, h, stride);
                float p0 = (float)((sat[a.BR] + sat[a.TL] - sat[a.BL] - sat[a.TR]) / a.Div), n0 = (float)((sat[b.BR] + sat[b.TL] - sat[b.BL] - sat[b.TR]) / b.Div);
                Pix.F32(d, x, p0 + (n0 - p0) * (rf - ri));
            }
        }
    }

    protected override void OnOptionsChanged() => (_min, _max, _planes) = (Options.I("min_r"), Options.I("max_r"), Options.I("planes"));
}

public sealed class YaepBlurFilter : VideoFilter
{
    private int _radius;
    private ulong[] _sat = [], _square = [];

    private void SetRadius(Link l) => _radius = Math.Min(Options.I("radius"), (Math.Min(l.Width, l.Height) + 1) >> 1);

    protected internal override void ConfigureInput(Link l)
    {
        SetRadius(l);
        _sat = new ulong[(l.Width + 1) * (l.Height + 1)];
        _square = new ulong[_sat.Length];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if (_radius == 0 || (Options.I("planes") >> p & 1) == 0) continue;
            if (Depth <= 8) Plane<U8>(f, p, PlaneW(p), PlaneH(p));
            else Plane<U16>(f, p, PlaneW(p), PlaneH(p));
        }
        Send(0, f);
    }

    private void Plane<T>(Frame f, int p, int w, int h) where T : struct, IPix
    {
        int stride = In.Width + 1, r = _radius;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * T.Size);
            ReadOnlySpan<ulong> a = _sat.AsSpan(y * stride + 1, w), b = _square.AsSpan(y * stride + 1, w);
            Span<ulong> c = _sat.AsSpan((y + 1) * stride + 1, w), d = _square.AsSpan((y + 1) * stride + 1, w);
            ulong sum = 0, sq = 0;
            for (int x = 0; x < c.Length; x++)
            {
                ulong v = (uint)T.Get(s, x);
                c[x] = (sum += v) + a[x];
                d[x] = (sq += v * v) + b[x];
            }
        }
        ulong sigma = (uint)Options.I("sigma");
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(y - r, 0), y1 = Math.Min(y + r + 1, h);
            ReadOnlySpan<ulong> s0 = _sat.AsSpan(y0 * stride, w + 1), s1 = _sat.AsSpan(y1 * stride, w + 1), q0 = _square.AsSpan(y0 * stride, w + 1), q1 = _square.AsSpan(y1 * stride, w + 1);
            var d = f.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Max(x - r, 0), x1 = Math.Min(x + r + 1, w);
                ulong n = (uint)((y1 - y0) * (x1 - x0)), sum = s1[x1] - s1[x0] - s0[x1] + s0[x0], sq = q1[x1] - q1[x0] - q0[x1] + q0[x0];
                ulong mean = sum / n, var = (sq - sum * sum / n) / n;
                T.Put(d, x, (int)((sigma * mean + var * (uint)T.Get(d, x)) / (sigma + var)));
            }
        }
    }

    protected override void OnOptionsChanged() => SetRadius(In);
}

public sealed class AverageBlurFilter : VideoFilter
{
    private int _rx, _ry;
    private int[] _sum = [];
    private long[] _wide = [];

    protected internal override void ConfigureInput(Link l)
    {
        (_rx, _ry) = (Options.I("sizeX"), Options.I("sizeY"));
        if (_ry <= 0) _ry = _rx;
        _rx = Math.Min(PlaneW(l, 1) / 2, _rx);
        _ry = Math.Min(PlaneH(l, 1) / 2, _ry);
        Options.SetValue("sizeX", _rx);
        Options.SetValue("sizeY", _ry);
        if (l.Desc.Comp[0].Depth <= 8) _sum = new int[l.Width + 2 * _rx + 8];
        else _wide = new long[l.Width + 2 * _rx + 8];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, f, p, w * ((Depth + 7) / 8), h);
            else if (Depth <= 8) Plane8(f, o, p, w, h);
            else Plane16(f, o, p, w, h);
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Plane8(Frame src, Frame dst, int p, int w, int h)
    {
        int rx = _rx, ry = _ry, area = (2 * rx + 1) * (2 * ry + 1);
        ulong m = area < 65536 ? ((1UL << 40) + (uint)area - 1) / (uint)area : 0;
        var c = _sum.AsSpan(rx, w);
        ReadOnlySpan<byte> s = src.Row(p, 0, w);
        for (int x = 0; x < c.Length; x++) c[x] = s[x] * (ry + 1);
        for (int y = 1; y <= ry; y++)
        {
            s = src.Row(p, y, w);
            for (int x = 0; x < c.Length; x++) c[x] += s[x];
        }
        for (int y = 0; y < h; y++)
        {
            if (y > 0)
            {
                ReadOnlySpan<byte> a = src.Row(p, Math.Min(y + ry, h - 1), w), b = src.Row(p, Math.Max(y - ry - 1, 0), w);
                int x = 0;
                for (; x <= w - 8; x += 8) (Vector256.Create((ReadOnlySpan<int>)c[x..]) + U8.Load8(a, x) - U8.Load8(b, x)).CopyTo(c[x..]);
                for (; x < w; x++) c[x] += a[x] - b[x];
            }
            _sum.AsSpan(0, rx).Fill(c[0]);
            _sum.AsSpan(rx + w, rx).Fill(c[^1]);
            var d = dst.Row(p, y, w);
            int sum = 0;
            foreach (int v in _sum.AsSpan(0, 2 * rx + 1)) sum += v;
            ReadOnlySpan<int> gone = _sum.AsSpan(0, d.Length), come = _sum.AsSpan(2 * rx + 1, d.Length);
            if (m != 0)
                for (int x = 0; x < d.Length; x++)
                {
                    d[x] = (byte)((ulong)(uint)sum * m >> 40);
                    sum += come[x] - gone[x];
                }
            else
                for (int x = 0; x < d.Length; x++)
                {
                    d[x] = (byte)(sum / area);
                    sum += come[x] - gone[x];
                }
        }
    }

    private void Plane16(Frame src, Frame dst, int p, int w, int h)
    {
        int rx = _rx, ry = _ry, area = (2 * rx + 1) * (2 * ry + 1);
        ulong m = area < 4096 ? ((1UL << 40) + (uint)area - 1) / (uint)area : 0;
        var c = _wide.AsSpan(rx, w);
        ReadOnlySpan<byte> s = src.Row(p, 0, 2 * w);
        for (int x = 0; x < c.Length; x++) c[x] = U16.Get(s, x) * (ry + 1);
        for (int y = 1; y <= ry; y++)
        {
            s = src.Row(p, y, 2 * w);
            for (int x = 0; x < c.Length; x++) c[x] += U16.Get(s, x);
        }
        for (int y = 0; y < h; y++)
        {
            if (y > 0)
            {
                ReadOnlySpan<byte> a = src.Row(p, Math.Min(y + ry, h - 1), 2 * w), b = src.Row(p, Math.Max(y - ry - 1, 0), 2 * w);
                for (int x = 0; x < c.Length; x++) c[x] += U16.Get(a, x) - U16.Get(b, x);
            }
            _wide.AsSpan(0, rx).Fill(c[0]);
            _wide.AsSpan(rx + w, rx).Fill(c[^1]);
            var d = dst.Row(p, y, 2 * w);
            long sum = 0;
            foreach (long v in _wide.AsSpan(0, 2 * rx + 1)) sum += v;
            ReadOnlySpan<long> gone = _wide.AsSpan(0, w), come = _wide.AsSpan(2 * rx + 1, w);
            for (int x = 0; x < gone.Length; x++)
            {
                U16.Put(d, x, m != 0 ? (int)((ulong)sum * m >> 40) : (int)(sum / area));
                sum += come[x] - gone[x];
            }
        }
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);
}
