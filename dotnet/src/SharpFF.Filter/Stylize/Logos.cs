// Port of libavfilter/vf_removelogo.c, bbox.c, vf_addroi.c, vf_amplify.c and vf_blockdetect.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.SwScale;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterStylize()
    {
        Add("removelogo", static () => new RemoveLogoFilter());
        Add("addroi", static () => new AddRoiFilter());
        Add("amplify", static () => new AmplifyFilter());
        Add("blockdetect", static () => new BlockDetectFilter());
        RegisterStylizeMore();
    }

    static partial void RegisterStylizeMore();
}

public sealed class RemoveLogoFilter : VideoFilter
{
    private byte[] _full = [], _half = [];
    private bool[][] _circles = [];
    private int _w, _h;
    private (int X1, int Y1, int X2, int Y2) _fullBox, _halfBox;

    protected internal override void Init()
    {
        if (Options.Str("filename") is not { Length: > 0 } file) throw Invalid("The bitmap file name is mandatory");
        using (var f = FilterGraph.LoadImage(file))
        {
            (_w, _h) = (f.Width, f.Height);
            using var g = new Frame();
            var gray = f;
            if (f.PixelFormat != PixelFormat.Gray)
            {
                g.AllocVideo(PixelFormat.Gray, _w, _h);
                using var s = new Scaler(_w, _h, f.PixelFormat, _w, _h, PixelFormat.Gray);
                s.Scale(f, g);
                gray = g;
            }
            _full = new byte[_w * _h];
            for (int y = 0; y < _h; y++) gray.Row(0, y, _w).CopyTo(_full.AsSpan(y * _w));
        }
        int size = Strength(_full, _w, _h, 16), w2 = _w / 2, h2 = _h / 2;
        _half = new byte[w2 * h2];
        for (int y = 0; y < h2; y++)
            for (int x = 0; x < w2; x++)
            {
                int at = 2 * (y * _w + x);
                _half[y * w2 + x] = (byte)((_full[at] | _full[at + 1] | _full[at + _w] | _full[at + _w + 1]) != 0 ? 1 : 0);
            }
        size = Math.Max(size, Strength(_half, w2, h2, 0));
        _circles = new bool[size + 1][];
        for (int a = 0; a <= size; a++)
        {
            var c = _circles[a] = new bool[(2 * a + 1) * (2 * a + 1)];
            for (int b = -a; b <= a; b++)
                for (int k = -a; k <= a; k++) c[(b + a) * (2 * a + 1) + k + a] = b * b + k * k <= a * a;
        }
        (_fullBox, _halfBox) = (Box(_full, _w, _h), Box(_half, w2, h2));
    }

    private static int Fudge(int x) => (x >> 2) + x;

    private static int Strength(byte[] d, int w, int h, int min)
    {
        for (int i = 0; i < d.Length; i++) d[i] = (byte)(d[i] > min ? 1 : 0);
        int pass = 0;
        for (bool any = true; any;)
        {
            any = false;
            pass++;
            for (int y = 1; y < h - 1; y++)
                for (int x = 1, i = y * w + 1; x < w - 1; x++, i++)
                    if (d[i] >= pass && d[i + 1] >= pass && d[i - 1] >= pass && d[i + w] >= pass && d[i - w] >= pass)
                    {
                        d[i]++;
                        any = true;
                    }
        }
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++) d[y * w + x] = (byte)Fudge(d[y * w + x]);
        return Fudge(pass + 1);
    }

    /// <summary>ff_calculate_bounding_box.</summary>
    private static (int, int, int, int) Box(byte[] d, int w, int h)
    {
        int x1 = w, y1 = h, x2 = -1, y2 = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (d[y * w + x] != 0) (x1, y1, x2, y2) = (Math.Min(x1, x), Math.Min(y1, y), Math.Max(x2, x), Math.Max(y2, y));
        return (x1, y1, x2, y2);
    }

    protected internal override void ConfigureInput(Link l)
    {
        if (l.Width != _w || l.Height != _h) throw Invalid($"Mask image size {_w}x{_h} does not match with the input video size {l.Width}x{l.Height}");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        for (int p = 0; p < 3; p++)
        {
            int w = p == 0 ? _w : _w / 2, h = p == 0 ? _h : _h / 2, stride = f.Stride(p);
            var mask = p == 0 ? _full : _half;
            var (x1, y1, x2, y2) = p == 0 ? _fullBox : _halfBox;
            var data = f.Data(p);
            for (int y = y1; y <= y2; y++)
                for (int x = x1; x <= x2; x++)
                    if (mask[y * w + x] is var size and not 0) data[y * stride + x] = Blur(data, stride, mask, w, h, x, y, size, _circles[size]);
        }
        Send(0, f);
    }

    private static byte Blur(ReadOnlySpan<byte> data, int stride, byte[] mask, int w, int h, int x, int y, int size, bool[] circle)
    {
        int x0 = Math.Max(0, x - size), y0 = Math.Max(0, y - size), n = Math.Min(w - 1, x + size) - x0 + 1, m = Math.Min(h - 1, y + size) - y0 + 1, side = 2 * size + 1;
        uint sum = 0, count = 0;
        for (int j = 0; j < m; j++)
        {
            ReadOnlySpan<byte> k = mask.AsSpan((y0 + j) * w + x0, n), s = data.Slice((y0 + j) * stride + x0, n);
            // the circle is symmetric, so that x and y may change places
            ReadOnlySpan<bool> c = circle.AsSpan(j * side, n);
            for (int i = 0; i < k.Length; i++)
                if (k[i] == 0 && c[i])
                {
                    sum += s[i];
                    count++;
                }
        }
        return count == 0 ? (byte)255 : (byte)((sum + count / 2) / count);
    }
}

public sealed class AddRoiFilter : VideoFilter
{
    private static readonly string[] s_names = ["iw", "ih"], s_params = ["x", "y", "w", "h"];
    private readonly Expr[] _exprs = new Expr[4];
    private readonly byte[] _region = new byte[28];

    protected internal override void Init()
    {
        for (int i = 0; i < 4; i++) _exprs[i] = Expr.Parse(Options.Str(s_params[i]), s_names);
    }

    protected internal override void ConfigureInput(Link l)
    {
        Span<int> r = stackalloc int[4];
        double[] vars = [l.Width, l.Height];
        for (int i = 0; i < 4; i++)
        {
            int max = i switch { 0 => l.Width, 1 => l.Height, 2 => l.Width - r[0], _ => l.Height - r[1] };
            double v = _exprs[i].Eval(vars);
            r[i] = (int)(v < 0 ? 0 : v > max ? max : v);
        }
        var q = Rational.FromDouble(Options.D("qoffset"), int.MaxValue);
        // AVRegionOfInterest: self_size, top, bottom, left, right, qoffset
        Span<int> fields = [28, r[1], r[1] + r[3], r[0], r[0] + r[2], q.Num, q.Den];
        for (int i = 0; i < 7; i++) BinaryPrimitives.WriteInt32LittleEndian(_region.AsSpan(4 * i), fields[i]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        const int type = 18;
        var old = Options.B("clear") ? null : f.SideData?.Find(static s => s.Type == type);
        f.SideData = f.SideData?.FindAll(static s => s.Type != type) ?? [];
        f.SideData.Add(new(type, old == null ? _region : [.. old.Data, .. _region]));
        Send(0, f);
    }
}

public sealed class AmplifyFilter : VideoFilter
{
    private Frame[] _frames = [];
    private int _count, _radius;
    private int[] _sum = [], _src = [];
    private float[] _fsum = [];

    protected internal override void Init()
    {
        _radius = Options.I("radius");
        _frames = new Frame[2 * _radius + 1];
    }

    protected internal override void ConfigureOutput(Link o) => (_sum, _src, _fsum) = (new int[o.Width + 8], new int[o.Width + 8], new float[o.Width + 8]);

    protected override void OnFrame(int pad, Frame f)
    {
        if (_count < _frames.Length)
        {
            _frames[_count++] = f;
            return;
        }
        Graph.Recycle(_frames[0]);
        _frames.AsSpan(1).CopyTo(_frames);
        _frames[^1] = f;
        Frame o;
        if (Enabled)
        {
            o = NewLike(_frames[0]);
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                int w = PlaneW(p), h = PlaneH(p);
                if ((Options.I("planes") >> p & 1) == 0) CopyPlane(o, p, _frames[_radius], p, w * In.Desc.Comp[0].Step, h);
                else if (Depth <= 8) Plane<U8>(o, p, w, h);
                else if (Depth <= 16) Plane<U16>(o, p, w, h);
                else Float(o, p, w, h);
            }
        }
        else
        {
            o = Clone(_frames[_radius]);
            o.Pts = _frames[0].Pts;
        }
        Send(0, o);
    }

    private (float Threshold, float Tolerance, float Factor, float Low, float High) Values() =>
        ((float)Options.D("threshold"), (float)Options.D("tolerance"), (float)Options.D("factor"), (float)Options.D("low"), (float)Options.D("high"));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Amplify(Vector256<float> src, Vector256<float> sum, Vector256<float> scale, Vector256<float> threshold, Vector256<float> tolerance, Vector256<float> factor, Vector256<float> low, Vector256<float> high)
    {
        var diff = src - sum * scale;
        var abs = Vector256.Abs(diff);
        var amp = Vector256.MinNative(abs * factor, Vector256.ConditionalSelect(Vector256.GreaterThanOrEqual(diff, Vector256<float>.Zero), high, low)) | diff & Vector256.Create(-0f);
        return Vector256.ConditionalSelect(Vector256.LessThan(abs, threshold) & Vector256.GreaterThan(abs, tolerance), src + amp, src);
    }

    private void Plane<T>(Frame o, int p, int w, int h) where T : struct, IPix
    {
        var (th, tol, k, lo, hi) = Values();
        Vector256<float> scale = Vector256.Create(1f / _frames.Length), vt = Vector256.Create(th), vo = Vector256.Create(tol), vk = Vector256.Create(k), vl = Vector256.Create((float)(int)lo), vh = Vector256.Create((float)(int)hi);
        var max = Vector256.Create((1 << Depth) - 1);
        var (sum, src) = (_sum, _src);
        for (int y = 0; y < h; y++)
        {
            Array.Clear(sum);
            foreach (var f in _frames)
            {
                ReadOnlySpan<byte> r = f.Row(p, y, w * T.Size);
                int x = 0;
                for (; x <= w - 8; x += 8) (Vector256.Create(sum.AsSpan(x, 8)) + T.Load8(r, x)).CopyTo(sum, x);
                for (; x < w; x++) sum[x] += T.Get(r, x);
            }
            Pix.Load<T>(_frames[_radius].Row(p, y, w * T.Size), src.AsSpan(0, w));
            for (int x = 0; x < w; x += 8)
            {
                var v = Amplify(Vector256.ConvertToSingle(Vector256.Create(src.AsSpan(x, 8))), Vector256.ConvertToSingle(Vector256.Create(sum.AsSpan(x, 8))), scale, vt, vo, vk, vl, vh);
                Vector256.Clamp(Vector256.ConvertToInt32(Vector256.Round(v)), Vector256<int>.Zero, max).CopyTo(sum, x);
            }
            Pix.Store<T>(sum.AsSpan(0, w), o.Row(p, y, w * T.Size));
        }
    }

    private void Float(Frame o, int p, int w, int h)
    {
        var (th, tol, k, lo, hi) = Values();
        float scale = 1f / _frames.Length;
        for (int y = 0; y < h; y++)
        {
            var sum = _fsum.AsSpan(0, w);
            sum.Clear();
            foreach (var f in _frames)
            {
                ReadOnlySpan<byte> r = f.Row(p, y, 4 * w);
                for (int x = 0; x < sum.Length; x++) sum[x] += Pix.F32(r, x);
            }
            ReadOnlySpan<byte> s = _frames[_radius].Row(p, y, 4 * w);
            var d = o.Row(p, y, 4 * w);
            for (int x = 0; x < sum.Length; x++)
            {
                float v = Pix.F32(s, x), diff = v - sum[x] * scale, abs = MathF.Abs(diff);
                if (abs < th && abs > tol) v += MathF.CopySign(MathF.Min(abs * k, diff >= 0 ? hi : lo), diff);
                Pix.F32(d, x, v);
            }
        }
    }

    public override void Dispose()
    {
        for (int i = 0; i < _count; i++) _frames[i].Dispose();
    }
}

public sealed class BlockDetectFilter : VideoFilter
{
    private float[] _grad = [], _row = [];
    private double _total;
    private long _frames;

    protected internal override void ConfigureInput(Link l) => (_grad, _row) = (new float[l.Width * l.Height], new float[l.Width]);

    /// <summary>|p3 - p4| relative to the differences around it.</summary>
    private static void Ratio(ReadOnlySpan<byte> p0, ReadOnlySpan<byte> p1, ReadOnlySpan<byte> p2, ReadOnlySpan<byte> p3, ReadOnlySpan<byte> p4, ReadOnlySpan<byte> p5, ReadOnlySpan<byte> p6, ReadOnlySpan<byte> p7, Span<float> d)
    {
        int x = 0;
        for (; x <= d.Length - 8; x += 8)
        {
            Vector256<int> a = U8.Load8(p0, x), b = U8.Load8(p1, x), c = U8.Load8(p2, x), e = U8.Load8(p3, x), f = U8.Load8(p4, x), g = U8.Load8(p5, x), h = U8.Load8(p6, x), i = U8.Load8(p7, x);
            var t = Vector256.Abs(a - b) + Vector256.Abs(b - c) + Vector256.Abs(c - e) + Vector256.Abs(f - g) + Vector256.Abs(g - h) + Vector256.Abs(h - i);
            (Vector256.ConvertToSingle(Vector256.Abs(e - f)) / Vector256.ConvertToSingle(Vector256.Max(t, Vector256<int>.One))).CopyTo(d[x..]);
        }
        for (; x < d.Length; x++)
        {
            int t = Math.Abs(p0[x] - p1[x]) + Math.Abs(p1[x] - p2[x]) + Math.Abs(p2[x] - p3[x]) + Math.Abs(p4[x] - p5[x]) + Math.Abs(p5[x] - p6[x]) + Math.Abs(p6[x] - p7[x]);
            d[x] = Math.Abs(p3[x] - p4[x]) / (float)Math.Max(1, t);
        }
    }

    /// <summary>Compares the values at multiples of each period with the others.</summary>
    private float Periods(float best, int n, int step)
    {
        for (int period = Options.I("period_min"); period <= Options.I("period_max"); period++)
        {
            float block = 0, other = 0;
            int nb = 0, no = 0;
            for (int i = 3; i < n - 4; i++)
                if (i % period == period - 1)
                {
                    block += Math.Max(Math.Max(_grad[i * step], _grad[(i + 1) * step]), _grad[(i - 1) * step]);
                    nb++;
                }
                else
                {
                    other += _grad[i * step];
                    no++;
                }
            if (nb == 0 || no == 0) continue;
            float t = block / nb / (other / no);
            best = best > t ? best : t;
        }
        return best;
    }

    /// <summary>calculate_blockiness: the sums in the first row and column are never reset, as in the reference.</summary>
    private float Plane(Frame f, int p, int w, int h)
    {
        int n = w - 7;
        if (n > 0)
            for (int y = 1; y < h; y++)
            {
                ReadOnlySpan<byte> s = f.Row(p, y, w);
                var g = _grad.AsSpan(y * w + 3, n);
                Ratio(s, s[1..], s[2..], s[3..], s[4..], s[5..], s[6..], s[7..], g);
                var t = _grad.AsSpan(3, n);
                for (int i = 0; i < t.Length; i++) t[i] += g[i];
            }
        float best = Periods(0, w, 1);
        for (int y = 3; y < h - 4; y++)
        {
            ReadOnlySpan<byte> R(int k) => f.Row(p, y + k, w)[1..];
            var g = _grad.AsSpan(y * w + 1, w - 1);
            Ratio(R(-3), R(-2), R(-1), R(0), R(1), R(2), R(3), R(4), g);
            float sum = _grad[y * w];
            foreach (float v in g) sum += v;
            _grad[y * w] = sum;
        }
        return Periods(best, h, w);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        float block = 0;
        int n = 0;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            n++;
            block += Plane(f, p, PlaneW(p), PlaneH(p));
        }
        if (n > 0) block /= n;
        _total += block;
        Meta(f, "lavfi.block", CFloat(block));
        _frames++;
        Send(0, f);
    }

    public override void Dispose()
    {
        if (_frames > 0) Info($"block mean: {CFloat(_total / _frames, 7)}");
    }
}
