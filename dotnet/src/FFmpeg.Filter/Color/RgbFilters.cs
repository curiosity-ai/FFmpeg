// Port of libavfilter/vf_colorcontrast.c, vf_colortemperature.c, vf_exposure.c, vf_vibrance.c, vf_colorlevels.c, vf_grayworld.c, vf_colorchannelmixer.c, vf_huesaturation.c,
// vf_selectivecolor.c and vf_colormap.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public sealed class ColorContrastFilter : RgbFilter
{
    private const float Epsilon = 1.1920929e-07f;
    private float _gm, _by, _rc, _gmw, _byw, _rcw, _scale, _preserve;

    protected override bool Prepare(Frame f)
    {
        (_gm, _by, _rc) = (Options.F("gm") * 0.5f, Options.F("by") * 0.5f, Options.F("rc") * 0.5f);
        (_gmw, _byw, _rcw, _preserve) = (Options.F("gmw"), Options.F("byw"), Options.F("rcw"), Options.F("pl"));
        float sum = _gmw + _byw + _rcw;
        _scale = 1f / sum;
        return sum > Epsilon;
    }

    protected override void Row(Span<float> rr, Span<float> rg, Span<float> rb, Span<float> ra)
    {
        for (int x = 0; x <= rr.Length - 8; x += 8)
        {
            Vector256<float> r = Vector256.Create<float>(rr.Slice(x, 8)), g = Vector256.Create<float>(rg.Slice(x, 8)), b = Vector256.Create<float>(rb.Slice(x, 8));
            Vector256<float> gd = g - (b + r) * 0.5f, bd = b - (r + g) * 0.5f, rd = r - (g + b) * 0.5f;
            var ng = Clamp(((g + gd * _gm) * _gmw + (g - bd * _by) * _byw + (g - rd * _rc) * _rcw) * _scale, 0, Max);
            var nb = Clamp(((b - gd * _gm) * _gmw + (b + bd * _by) * _byw + (b - rd * _rc) * _rcw) * _scale, 0, Max);
            var nr = Clamp(((r - gd * _gm) * _gmw + (r - bd * _by) * _byw + (r + rd * _rc) * _rcw) * _scale, 0, Max);
            var lf = (Max3(r, g, b) + Min3(r, g, b)) / (Max3(nr, ng, nb) + Min3(nr, ng, nb) + Vector256.Create(Epsilon));
            var p = Vector256.Create(_preserve);
            Lerp(nr, nr * lf, p).CopyTo(rr[x..]);
            Lerp(ng, ng * lf, p).CopyTo(rg[x..]);
            Lerp(nb, nb * lf, p).CopyTo(rb[x..]);
        }
    }
}

public sealed class ColorTemperatureFilter : RgbFilter
{
    private float _r, _g, _b, _mix, _preserve;

    protected override bool Prepare(Frame f)
    {
        float kelvin = Options.F("temperature") / 100.0f;
        static float Sat(float x) => Math.Clamp(x, 0f, 1f);
        if (kelvin <= 66.0f) (_r, _g) = (1.0f, Sat(0.39008157876901960784f * MathF.Log(kelvin) - 0.63184144378862745098f));
        else
        {
            float t = Math.Max(kelvin - 60.0f, 0.0f);
            (_r, _g) = (Sat(1.29293618606274509804f * MathF.Pow(t, -0.1332047592f)), Sat(1.12989086089529411765f * MathF.Pow(t, -0.0755148492f)));
        }
        _b = kelvin >= 66.0f ? 1.0f : kelvin <= 19.0f ? 0.0f : Sat(0.54320678911019607843f * MathF.Log(kelvin - 10.0f) - 1.19625408914f);
        (_mix, _preserve) = (Options.F("mix"), Options.F("pl"));
        return true;
    }

    protected override void Row(Span<float> rr, Span<float> rg, Span<float> rb, Span<float> ra)
    {
        var (mix, p, eps) = (Vector256.Create(_mix), Vector256.Create(_preserve), Vector256.Create(1.1920929e-07f));
        for (int x = 0; x <= rr.Length - 8; x += 8)
        {
            Vector256<float> r = Vector256.Create<float>(rr.Slice(x, 8)), g = Vector256.Create<float>(rg.Slice(x, 8)), b = Vector256.Create<float>(rb.Slice(x, 8));
            Vector256<float> nr = Lerp(r, r * _r, mix), ng = Lerp(g, g * _g, mix), nb = Lerp(b, b * _b, mix);
            var l = (Max3(r, g, b) + Min3(r, g, b) + eps) / (Max3(nr, ng, nb) + Min3(nr, ng, nb) + eps);
            Lerp(nr, nr * l, p).CopyTo(rr[x..]);
            Lerp(ng, ng * l, p).CopyTo(rg[x..]);
            Lerp(nb, nb * l, p).CopyTo(rb[x..]);
        }
    }
}

public sealed class ExposureFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        float black = Options.F("black"), diff = MathF.Abs(MathF.Pow(2, -Options.F("exposure")) - black), scale = 1f / (diff > 0f ? diff : 1f / 1024f);
        var o = f;
        int bytes = 4 * f.Width;
        if (!RgbFilter.Writable(f))
        {
            o = NewLike(f);
            if (f.PlaneCount > 3) CopyPlane(o, 3, f, 3, bytes, f.Height);
        }
        for (int p = 0; p < 3; p++)
            for (int y = 0; y < f.Height; y++) Apply(f.Row(p, y, bytes), o.Row(p, y, bytes), black, scale);
        if (o != f) Graph.Recycle(f);
        Send(0, o);
    }

    private static void Apply(ReadOnlySpan<byte> s, Span<byte> d, float black, float scale)
    {
        d = d[..s.Length];
        var (b, k) = (Vector256.Create(black), Vector256.Create(scale));
        int x = 0;
        for (; x <= s.Length - 64; x += 64)
        {
            ((Vector256.Create(s.Slice(x, 32)).AsSingle() - b) * k).AsByte().CopyTo(d.Slice(x, 32));
            ((Vector256.Create(s.Slice(x + 32, 32)).AsSingle() - b) * k).AsByte().CopyTo(d.Slice(x + 32, 32));
        }
        for (x /= 4; x < s.Length / 4; x++) Pix.F32(d, x, (Pix.F32(s, x) - black) * scale);
    }
}

public sealed class VibranceFilter : RgbFilter
{
    private float _ir, _ig, _ib, _sr, _sg, _sb, _rc, _gc, _bc;

    protected override bool Prepare(Frame f)
    {
        float i = Options.F("intensity"), alt = Options.B("alternate") ? 1f : -1f;
        static int Sign(float x) => x > 0 ? 1 : -1;
        (_ir, _ig, _ib) = (i * Options.F("rbal"), i * Options.F("gbal"), i * Options.F("bbal"));
        (_sr, _sg, _sb) = (alt * Sign(_ir), alt * Sign(_ig), alt * Sign(_ib));
        (_rc, _gc, _bc) = (Options.F("rlum"), Options.F("glum"), Options.F("blum"));
        return true;
    }

    protected override void Row(Span<float> rr, Span<float> rg, Span<float> rb, Span<float> ra)
    {
        float max = Max, scale = 1f / max;
        var one = Vector256<float>.One;
        for (int x = 0; x <= rr.Length - 8; x += 8)
        {
            Vector256<float> r = Vector256.Create<float>(rr.Slice(x, 8)) * scale, g = Vector256.Create<float>(rg.Slice(x, 8)) * scale, b = Vector256.Create<float>(rb.Slice(x, 8)) * scale;
            Vector256<float> sat = Max3(r, g, b) - Min3(r, g, b), luma = g * _gc + r * _rc + b * _bc;
            (Lerp(luma, r, one + _ir * (one - _sr * sat)) * max).CopyTo(rr[x..]);
            (Lerp(luma, g, one + _ig * (one - _sg * sat)) * max).CopyTo(rg[x..]);
            (Lerp(luma, b, one + _ib * (one - _sb * sat)) * max).CopyTo(rb[x..]);
        }
    }
}

public sealed class ColorLevelsFilter : RgbFilter
{
    private readonly float[] _coeff = new float[4], _fmin = new float[4], _fout = new float[4];
    private readonly int[] _min = new int[4], _out = new int[4];
    private static readonly string[] s_names = ["r", "g", "b", "a"];
    private int _preserve;
    private protected override bool WithAlpha => true;

    protected override bool Prepare(Frame f)
    {
        _preserve = Options.I("preserve");
        double scale = Depth == 32 ? 1 : Depth > 8 ? 65535 : 255;
        for (int i = 0; i < Layout.Count; i++)
        {
            string n = s_names[i];
            double imin = Options.D(n + "imin"), imax = Options.D(n + "imax"), omin = Options.D(n + "omin"), omax = Options.D(n + "omax");
            if (Depth == 32)
            {
                float a = (float)imin, b = (float)imax, c = (float)omin, d = (float)omax;
                if (a < 0) a = Extreme(f, i, false);
                if (b < 0) b = Extreme(f, i, true);
                (_coeff[i], _fmin[i], _fout[i]) = ((float)((d - c) / (double)(b - a)), a, c);
                continue;
            }
            int lo = (int)Math.Round(imin * scale), hi = (int)Math.Round(imax * scale), ol = (int)Math.Round(omin * scale), oh = (int)Math.Round(omax * scale);
            if (lo < 0) lo = (int)Extreme(f, i, false);
            if (hi < 0) hi = (int)Extreme(f, i, true);
            _coeff[i] = (float)((oh - ol) / (double)(hi - lo));
            (_fmin[i], _fout[i]) = (_min[i], _out[i]) = (lo, ol);
        }
        return true;
    }

    /// <summary>The smallest or largest sample. C looks for them in the first plane only, for planar formats i samples to the right.</summary>
    private float Extreme(Frame f, int c, bool max)
    {
        bool planar = In.Desc.Has(PixFmtFlags.Planar);
        int size = Layout.SampleSize, step = Layout.Step, off = planar ? In.Desc.Comp[c].Plane : In.Desc.Comp[c].Offset / size;
        float r = max ? 0 : Depth == 32 ? 1 : Depth > 8 ? 65535 : 255;
        for (int y = 0; y < f.Height; y++)
        {
            ReadOnlySpan<byte> s = f.Row(0, y, (f.Width * step + (planar ? off : 0)) * size);
            for (int x = 0; x < f.Width; x++)
            {
                float v = size == 4 ? Pix.F32(s, x + off) : size == 2 ? U16.Get(s, x * step + off) : s[x * step + off];
                r = max ? Math.Max(r, v) : Math.Min(r, v);
            }
        }
        return r;
    }

    protected override void Row(Span<float> r, Span<float> g, Span<float> b, Span<float> a)
    {
        if (Layout.Count == 4) Linear(a, 3);
        if (_preserve == 0)
        {
            Linear(r, 0);
            Linear(g, 1);
            Linear(b, 2);
            return;
        }
        for (int x = 0; x < In.Width; x++)
        {
            float ir = r[x], ig = g[x], ib = b[x];
            if (Depth == 32)
            {
                float or = (ir - _fmin[0]) * _coeff[0] + _fout[0], og = (ig - _fmin[1]) * _coeff[1] + _fout[1], ob = (ib - _fmin[2]) * _coeff[2] + _fout[2];
                var (i, o) = Lightness(_preserve, ir, ig, ib, or, og, ob, 1f);
                float ratio = o > 0f ? i / o : 1f;
                (r[x], g[x], b[x]) = (or * ratio, og * ratio, ob * ratio);
            }
            else
            {
                int or = Floats.Int(((int)ir - _min[0]) * _coeff[0] + _out[0]), og = Floats.Int(((int)ig - _min[1]) * _coeff[1] + _out[1]), ob = Floats.Int(((int)ib - _min[2]) * _coeff[2] + _out[2]);
                var (i, o) = Lightness(_preserve, ir, ig, ib, or, og, ob, Max);
                if (o > 0f)
                {
                    float ratio = i / o;
                    (or, og, ob) = (Floats.Int(or * ratio), Floats.Int(og * ratio), Floats.Int(ob * ratio));
                }
                (r[x], g[x], b[x]) = (or, og, ob);
            }
        }
    }

    private void Linear(Span<float> s, int c)
    {
        var (min, k, o) = (Vector256.Create(_fmin[c]), Vector256.Create(_coeff[c]), Vector256.Create(_fout[c]));
        for (int x = 0; x <= s.Length - 8; x += 8) ((Vector256.Create<float>(s.Slice(x, 8)) - min) * k + o).CopyTo(s[x..]);
    }
}

public sealed class GrayWorldFilter : VideoFilter
{
    private float[] _lab = [];

    protected internal override void ConfigureInput(Link l) => _lab = new float[l.Width * l.Height * 3];

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (f.ColorTransfer == 2) f.ColorTransfer = 8;
        int w = f.Width, h = f.Height, n = w * h;
        Span<float> l = _lab.AsSpan(0, n), a = _lab.AsSpan(n, n), b = _lab.AsSpan(2 * n, n);
        float asum = 0, bsum = 0;
        static float Log(float v) => v > 0f ? MathF.Log(v) : -1024f;
        for (int y = 0, i = 0; y < h; y++)
        {
            ReadOnlySpan<byte> rg = f.Row(0, y, 4 * w), rb = f.Row(1, y, 4 * w), rr = f.Row(2, y, 4 * w);
            float la = 0, lb = 0;
            for (int x = 0; x < w; x++, i++)
            {
                float r = Pix.F32(rr, x), g = Pix.F32(rg, x), bl = Pix.F32(rb, x);
                float l0 = Log(0.3811f * r + 0.5783f * g + 0.0402f * bl), l1 = Log(0.1967f * r + 0.7244f * g + 0.0782f * bl), l2 = Log(0.0241f * r + 0.1288f * g + 0.8444f * bl);
                l[i] = 0.5774f * l0 + 0.5774f * l1 + 0.5774f * l2;
                la += a[i] = 0.40825f * l0 + 0.40825f * l1 + -0.816458f * l2;
                lb += b[i] = 0.707f * l0 + -0.707f * l1 + 0f * l2;
            }
            asum += la;
            bsum += lb;
        }
        float aa = asum / n, ba = bsum / n;
        for (int y = 0, i = 0; y < h; y++)
        {
            Span<byte> rg = f.Row(0, y, 4 * w), rb = f.Row(1, y, 4 * w), rr = f.Row(2, y, 4 * w);
            for (int x = 0; x < w; x++, i++)
            {
                float v = l[i], ca = a[i] - aa, cb = b[i] - ba;
                float l0 = MathF.Exp(0.57735f * v + 0.40825f * ca + 0.707f * cb), l1 = MathF.Exp(0.57735f * v + 0.40825f * ca + -0.707f * cb), l2 = MathF.Exp(0.57735f * v + -0.8165f * ca + 0f * cb);
                Pix.F32(rr, x, 4.4679f * l0 + -3.5873f * l1 + 0.1193f * l2);
                Pix.F32(rg, x, -1.2186f * l0 + 2.3809f * l1 + -0.1624f * l2);
                Pix.F32(rb, x, 0.0497f * l0 + -0.2439f * l1 + 1.2045f * l2);
            }
        }
        Send(0, f);
    }
}

public sealed class ColorChannelMixerFilter : RgbFilter
{
    private readonly double[] _k = new double[16];
    private int _preserve;
    private float _amount;
    private readonly double[][] _in = new double[4][];
    /// <summary>The lightness of the input, then that of the output, for a row.</summary>
    private float[] _light = [];
    private ulong[] _packed = [], _sums = [];
    private bool _alpha;

    protected internal override void ConfigureOutput(Link o)
    {
        const string names = "rgba";
        for (int i = 0; i < 16; i++) _k[i] = Options.D($"{names[i / 4]}{names[i % 4]}");
        (_preserve, _amount, _alpha) = (Options.I("pc"), (float)Options.D("pa"), In.Desc.NbComponents == 4);
        if (Packs) PackTable();
        else if (Depth < 32)
        {
            for (int c = 0; c < 4; c++) _in[c] = new double[Floats.Padded(In.Width)];
            _light = new float[2 * Floats.Padded(In.Width)];
        }
    }

    private protected override bool WithAlpha => true;
    protected override bool Prepare(Frame f) => true;

    protected override void OnFrame(int pad, Frame f)
    {
        if (!Packs) { base.OnFrame(pad, f); return; }
        MakeWritable(f);
        Bytes(f);
        Send(0, f);
    }

    /// <summary>Table lookups are the fastest for bytes.</summary>
    private bool Packs => _preserve == 0 && Depth == 8;

    /// <summary>Added to every 16-bit lane of the packed table, so that no lane borrows from the next one: the factors are within +-2.</summary>
    private int Bias => 2 << Depth;

    /// <summary>For each input sample the four outputs in the lanes of an ulong. Inputs and lanes are in the order of the bytes of a pixel; planes are in the order r, g, b, a.</summary>
    private void PackTable()
    {
        int n = Layout.Step == 1 ? Layout.Count : Layout.Step, size = 1 << Depth;
        _packed = new ulong[n * size];
        _sums = new ulong[In.Width + 7 & ~7];
        Span<int> component = [-1, -1, -1, -1];
        for (int c = 0; c < Layout.Count; c++) component[Layout.Step == 1 ? c : Layout.Offset(c)] = c;
        for (int i = 0; i < n; i++)
            for (int v = 0; v < size; v++)
            {
                ulong t = 0;
                for (int o = 0; o < n; o++)
                {
                    // a byte without a component stays as it is
                    int c = component[i], d = component[o], k = c < 0 || d < 0 ? i == o ? v : 0 : (int)Math.Round(v * _k[4 * d + c]);
                    t |= (ulong)(k + Bias) << 16 * o;
                }
                _packed[size * i + v] = t;
            }
    }

    private void Bytes(Frame f)
    {
        int w = f.Width, step = Layout.Step, n = step == 1 ? Layout.Count : step;
        ReadOnlySpan<ulong> t0 = _packed.AsSpan(0, 256), t1 = _packed.AsSpan(256, 256), t2 = _packed.AsSpan(512, 256), t3 = n == 4 ? _packed.AsSpan(768, 256) : t2;
        var sums = _sums.AsSpan(0, w);
        for (int y = 0; y < f.Height; y++)
        {
            if (step == 1)
            {
                Span<byte> r = Layout.Row(f, 0, y)[..w], g = Layout.Row(f, 1, y)[..w], b = Layout.Row(f, 2, y)[..w], a = n == 4 ? Layout.Row(f, 3, y)[..w] : r;
                if (n == 4) for (int x = 0; x < sums.Length; x++) sums[x] = t0[r[x]] + t1[g[x]] + t2[b[x]] + t3[a[x]];
                else for (int x = 0; x < sums.Length; x++) sums[x] = t0[r[x]] + t1[g[x]] + t2[b[x]];
                StorePlanes(sums, r, g, b, n == 4 ? a : default, n * Bias);
                continue;
            }
            var d = f.Row(0, y, w * step);
            ReadOnlySpan<byte> s = d;
            if (n == 4)
                for (int x = 0; x < sums.Length; x++, s = s[4..])
                {
                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(s);
                    sums[x] = t0[(byte)v] + t1[(byte)(v >> 8)] + t2[(byte)(v >> 16)] + t3[(byte)(v >> 24)];
                }
            else
                for (int x = 0; x < sums.Length; x++, s = s[3..]) sums[x] = t0[s[0]] + t1[s[1]] + t2[s[2]];
            StorePacked(sums, d, step, step * Bias);
        }
    }

    /// <summary>Eight pixels of four bytes from the sums of n table entries.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Clip(ReadOnlySpan<ulong> s, int x, Vector256<short> bias) =>
        Avx2.Permute4x64(Avx2.PackUnsignedSaturate(Vector256.Create(s.Slice(x, 4)).AsInt16() - bias, Vector256.Create(s.Slice(x + 4, 4)).AsInt16() - bias).AsInt64(), 0xD8).AsByte();

    private static byte Clip(ulong s, int lane, int bias) => (byte)Math.Clamp((int)(ushort)(s >> 16 * lane) - bias, 0, 255);

    private static void StorePacked(ReadOnlySpan<ulong> s, Span<byte> d, int step, int bias)
    {
        int x = 0;
        if (Avx2.IsSupported)
        {
            var v = Vector256.Create((short)bias);
            for (; x <= s.Length - 8 && step * x + PackedRgb.Need(step) <= d.Length; x += 8) PackedRgb.Store(d, x, step, Clip(s, x, v).AsInt32());
        }
        for (; x < s.Length; x++) for (int i = 0; i < step; i++) d[step * x + i] = Clip(s[x], i, bias);
    }

    private static void StorePlanes(ReadOnlySpan<ulong> s, Span<byte> r, Span<byte> g, Span<byte> b, Span<byte> a, int bias)
    {
        int x = 0, n = a.IsEmpty ? 3 : 4;
        if (Avx2.IsSupported)
        {
            var vb = Vector256.Create((short)bias);
            var pick = Vector256.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15, 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
            for (; x <= s.Length - 8; x += 8)
            {
                var v = Avx2.PermuteVar8x32(Avx2.Shuffle(Clip(s, x, vb), pick).AsInt32(), Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7)).AsUInt64();
                BinaryPrimitives.WriteUInt64LittleEndian(r[x..], v.GetElement(0));
                BinaryPrimitives.WriteUInt64LittleEndian(g[x..], v.GetElement(1));
                BinaryPrimitives.WriteUInt64LittleEndian(b[x..], v.GetElement(2));
                if (n == 4) BinaryPrimitives.WriteUInt64LittleEndian(a[x..], v.GetElement(3));
            }
        }
        for (; x < s.Length; x++)
        {
            (r[x], g[x], b[x]) = (Clip(s[x], 0, bias), Clip(s[x], 1, bias), Clip(s[x], 2, bias));
            if (n == 4) a[x] = Clip(s[x], 3, bias);
        }
    }

    /// <summary>Integer samples. C adds up products rounded to integers, from tables that are larger than the first level cache at more than 8 bits.</summary>
    private void IntegerRow(Span<float> r, Span<float> g, Span<float> b, Span<float> a)
    {
        var k = _k;
        ReadOnlySpan<double> ir = Widen(r, _in[0]), ig = Widen(g, _in[1]), ib = Widen(b, _in[2]), ia = _alpha ? Widen(a, _in[3]) : default;
        if (_preserve != 0)
        {
            Preserve(r, g, b, ir, ig, ib, ia);
            if (_alpha) Mix(ir, ig, ib, ia, k.AsSpan(12, 4), a);
            return;
        }
        Mix(ir, ig, ib, ia, k.AsSpan(0, 4), r);
        Mix(ir, ig, ib, ia, k.AsSpan(4, 4), g);
        Mix(ir, ig, ib, ia, k.AsSpan(8, 4), b);
        if (_alpha) Mix(ir, ig, ib, ia, k.AsSpan(12, 4), a);
    }

    private static ReadOnlySpan<double> Widen(ReadOnlySpan<float> s, double[] d)
    {
        var o = d.AsSpan(0, s.Length);
        for (int x = 0; x <= s.Length - 8; x += 8)
        {
            var v = Vector256.Create(s.Slice(x, 8));
            Vector256.WidenLower(v).CopyTo(o.Slice(x, 4));
            Vector256.WidenUpper(v).CopyTo(o.Slice(x + 4, 4));
        }
        return o;
    }

    /// <summary>One output component as the sum of the rounded products with the four factors; without alpha a is empty.</summary>
    private static void Mix(ReadOnlySpan<double> r, ReadOnlySpan<double> g, ReadOnlySpan<double> b, ReadOnlySpan<double> a, ReadOnlySpan<double> k, Span<float> d)
    {
        // Adding 1.5 * 2^52 rounds to the nearest (even) integer and leaves it in the low bits. No FMA: C rounds the product first.
        const double round = 6755399441055744.0;
        int x = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<double> kr = Vector512.Create(k[0]), kg = Vector512.Create(k[1]), kb = Vector512.Create(k[2]), ka = Vector512.Create(k[3]), n = Vector512.Create(round);
            for (; x <= d.Length - 8; x += 8)
            {
                var sum = (Vector512.Create(r.Slice(x, 8)) * kr + n).AsInt64() + (Vector512.Create(g.Slice(x, 8)) * kg + n).AsInt64() + (Vector512.Create(b.Slice(x, 8)) * kb + n).AsInt64();
                if (!a.IsEmpty) sum += (Vector512.Create(a.Slice(x, 8)) * ka + n).AsInt64();
                var v = Avx512F.IsSupported ? Avx512F.ConvertToVector256Int32(sum) : Vector256.Narrow(sum.GetLower(), sum.GetUpper());
                Vector256.ConvertToSingle(v).CopyTo(d.Slice(x, 8));
            }
        }
        else
        {
            Vector256<double> kr = Vector256.Create(k[0]), kg = Vector256.Create(k[1]), kb = Vector256.Create(k[2]), ka = Vector256.Create(k[3]), n = Vector256.Create(round);
            for (; x <= d.Length - 8; x += 8)
            {
                Vector256<long> lo = Four(r, g, b, a, x), hi = Four(r, g, b, a, x + 4);
                Vector256.ConvertToSingle(Vector256.Narrow(lo, hi)).CopyTo(d.Slice(x, 8));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            Vector256<long> Four(ReadOnlySpan<double> r, ReadOnlySpan<double> g, ReadOnlySpan<double> b, ReadOnlySpan<double> a, int x)
            {
                var sum = (Vector256.Create(r.Slice(x, 4)) * kr + n).AsInt64() + (Vector256.Create(g.Slice(x, 4)) * kg + n).AsInt64() + (Vector256.Create(b.Slice(x, 4)) * kb + n).AsInt64();
                return a.IsEmpty ? sum : sum + (Vector256.Create(a.Slice(x, 4)) * ka + n).AsInt64();
            }
        }
    }

    /// <summary>Mixes the colours and moves them towards the lightness of the input.</summary>
    private void Preserve(Span<float> r, Span<float> g, Span<float> b, ReadOnlySpan<double> ir, ReadOnlySpan<double> ig, ReadOnlySpan<double> ib, ReadOnlySpan<double> ia)
    {
        // r, g and b still hold the input
        var lin = _light;
        Lightness(r, g, b, lin);
        Mix(ir, ig, ib, ia, _k.AsSpan(0, 4), r);
        Mix(ir, ig, ib, ia, _k.AsSpan(4, 4), g);
        Mix(ir, ig, ib, ia, _k.AsSpan(8, 4), b);
        var lout = _light.AsSpan(r.Length, r.Length);
        Lightness(r, g, b, lout);
        Vector256<float> dark = Vector256.Create(1f / (Max * 2f)), amount = Vector256.Create(_amount), limit = Vector256.Create(2147483648f);
        for (int x = 0; x <= r.Length - 8; x += 8)
        {
            Vector256<float> l = Vector256.Create<float>(lout.Slice(x, 8)), k = Vector256.Create(lin.AsSpan(x, 8));
            k /= Vector256.ConditionalSelect(Vector256.LessThanOrEqual(l, Vector256<float>.Zero), dark, l);
            Span<float> dr = r.Slice(x, 8), dg = g.Slice(x, 8), db = b.Slice(x, 8);
            Vector256<float> or = Vector256.Create<float>(dr), og = Vector256.Create<float>(dg), ob = Vector256.Create<float>(db);
            or = Lerp(or, Clamp(or, 0, Max) * k, amount);
            og = Lerp(og, Clamp(og, 0, Max) * k, amount);
            ob = Lerp(ob, Clamp(ob, 0, Max) * k, amount);
            Rounded(or, limit).CopyTo(dr);
            Rounded(og, limit).CopyTo(dg);
            Rounded(ob, limit).CopyTo(db);
        }
    }

    /// <summary>To the nearest integers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Rounded(Vector256<float> v, Vector256<float> limit) =>
        Vector256.GreaterThanOrEqualAny(Vector256.Abs(v), limit) ? Wrapped(v) : Vector256.Round(v, MidpointRounding.ToEven);

    /// <summary>C keeps the low 32 bits of a 64-bit integer.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector256<float> Wrapped(Vector256<float> v)
    {
        for (int i = 0; i < 8; i++) v = v.WithElement(i, Math.Clamp((int)(long)MathF.Round(v[i], MidpointRounding.ToEven), -1, 65536));
        return v;
    }

    /// <summary>The lightness of preserve_color.h for a row.</summary>
    private void Lightness(ReadOnlySpan<float> r, ReadOnlySpan<float> g, ReadOnlySpan<float> b, Span<float> d)
    {
        var max = Vector256.Create((float)Max);
        for (int x = 0; x <= r.Length - 8; x += 8)
        {
            Vector256<float> vr = Vector256.Create(r.Slice(x, 8)), vg = Vector256.Create(g.Slice(x, 8)), vb = Vector256.Create(b.Slice(x, 8)), l;
            switch (_preserve)
            {
                case 1: l = Max3(vr, vg, vb) + Min3(vr, vg, vb); break;
                case 2: l = Max3(vr, vg, vb); break;
                case 3: l = (vr + vg + vb + Vector256<float>.One) / Vector256.Create(3f); break;
                case 4: l = vr + vg + vb; break;
                case 5:
                    (vr, vg, vb) = (vr / max, vg / max, vb / max);
                    l = Vector256.Sqrt(vr * vr + vg * vg + vb * vb);
                    break;
                default:
                    (vr, vg, vb) = (vr / max, vg / max, vb / max);
                    l = vr * vr * vr + vg * vg * vg + vb * vb * vb;
                    break;
            }
            l.CopyTo(d.Slice(x, 8));
        }
        if (_preserve == 6) foreach (ref float l in d[..r.Length]) l = MathF.Cbrt(l);
    }

    protected override void Row(Span<float> r, Span<float> g, Span<float> b, Span<float> a)
    {
        if (Depth < 32)
        {
            IntegerRow(r, g, b, a);
            return;
        }
        var k = _k;
        for (int x = 0; x < In.Width; x++)
        {
            float ir = r[x], ig = g[x], ib = b[x], ia = _alpha ? a[x] : 0;
            float or = (float)(k[0] * ir + k[1] * ig + k[2] * ib + (_alpha ? k[3] * ia : 0)), og = (float)(k[4] * ir + k[5] * ig + k[6] * ib + (_alpha ? k[7] * ia : 0)), ob = (float)(k[8] * ir + k[9] * ig + k[10] * ib + (_alpha ? k[11] * ia : 0));
            if (_preserve != 0)
            {
                var (lin, lout) = Lightness(_preserve, ir, ig, ib, or, og, ob, 1);
                if (lout <= 0f) lout = 1f / (1 * 2f);
                float m = lin / lout;
                (or, og, ob) = (Lerp(or, or * m, _amount), Lerp(og, og * m, _amount), Lerp(ob, ob * m, _amount));
            }
            (r[x], g[x], b[x]) = (or, og, ob);
            if (_alpha) a[x] = (float)(k[12] * ir + k[13] * ig + k[14] * ib + k[15] * ia);
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class HueSaturationFilter : VideoFilter
{
    private RgbLayout _layout;
    private readonly long[] _m = new long[9];
    private bool _small;

    protected internal override void ConfigureInput(Link l) => _layout = new(l.Desc);

    protected internal override void ConfigureOutput(Link o)
    {
        float i = 1f + Options.F("intensity"), rw = Options.F("rw"), gw = Options.F("gw"), bw = Options.F("bw"), hue = Options.F("hue"), sat = 1f + Options.F("saturation");
        var m = Mat(1, 0, 0, 0, 1, 0, 0, 0, 1);
        m = Mul(Mat(i, 0, 0, 0, i, 0, 0, 0, i), m);
        float s = 1f - sat;
        m = Mul(Mat(s * rw + sat, s * rw, s * rw, s * gw, s * gw + sat, s * gw, s * bw, s * bw, s * bw + sat), m);
        float mag = (float)Math.Sqrt(2), xs = 1f / mag, xc = 1f / mag;
        m = Mul(X(xs, xc), m);
        mag = MathF.Sqrt(3f);
        float ys = -1f / mag, yc = (float)(1.41421356237309504880 / mag), zx = 0, zy = 0;
        m = Mul(Y(ys, yc), m);
        bool light = Options.B("lightness");
        if (light)
        {
            float lx = rw * m[0] + gw * m[4] + bw * m[8] + m[12], ly = rw * m[1] + gw * m[5] + bw * m[9] + m[13], lz = rw * m[2] + gw * m[6] + bw * m[10] + m[14];
            (zx, zy) = lz != 0 ? (lx / lz, ly / lz) : (0f, 0f);
            m = Mul(Shear(zx, zy), m);
        }
        float zs = MathF.Sin((float)(hue * Math.PI / 180f)), zc = MathF.Cos((float)(hue * Math.PI / 180f));
        m = Mul(Mat(zc, zs, 0, -zs, zc, 0, 0, 0, 1), m);
        if (light) m = Mul(Shear(-zx, -zy), m);
        m = Mul(Y(-ys, yc), m);
        m = Mul(X(-xs, xc), m);
        for (int y = 0; y < 3; y++) for (int x = 0; x < 3; x++) _m[3 * y + x] = (long)MathF.Round(m[4 * y + x] * 65536, MidpointRounding.ToEven);
        // products of bytes fit in 32 bits
        _small = true;
        for (int x = 0; x < 3; x++) _small &= (Math.Abs((double)_m[x]) + Math.Abs((double)_m[3 + x]) + Math.Abs((double)_m[6 + x])) * 255 < int.MaxValue;
    }

    private static float[] Mat(float a, float b, float c, float d, float e, float f, float g, float h, float i) => [a, b, c, 0, d, e, f, 0, g, h, i, 0, 0, 0, 0, 1];
    private static float[] X(float s, float c) => Mat(1, 0, 0, 0, c, s, 0, -s, c);
    private static float[] Y(float s, float c) => Mat(c, 0, -s, 0, 1, 0, s, 0, c);
    private static float[] Shear(float x, float y) => Mat(1, 0, x, 0, 1, y, 0, 0, 1);

    /// <summary>matrix_multiply(a, b): rows of b times columns of a.</summary>
    private static float[] Mul(float[] a, float[] b)
    {
        var t = new float[16];
        for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) t[4 * y + x] = b[4 * y] * a[x] + b[4 * y + 1] * a[4 + x] + b[4 * y + 2] * a[8 + x] + b[4 * y + 3] * a[12 + x];
        return t;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (Depth > 8) Process<U16>(f);
        else Process<U8>(f);
        Send(0, f);
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        int step = _layout.Step, colors = Options.I("colors"), max = (1 << Depth) - 1;
        float strength = Options.F("strength");
        bool all = strength >= 99f && colors == 0x3F, wide = Depth > 8;
        var m = _m;
        long m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3], m4 = m[4], m5 = m[5], m6 = m[6], m7 = m[7], m8 = m[8];
        for (int y = 0; y < f.Height; y++)
        {
            Span<byte> rr = _layout.Row(f, 0, y), rg = _layout.Row(f, 1, y), rb = _layout.Row(f, 2, y);
            int x0 = 0;
            if (!wide && _small) x0 = step == 1 ? PlanarVectors(rr, rg, rb, f.Width, colors, strength, all) : PackedVectors(f.Row(0, y, f.Width * step), f.Width, colors, strength, all);
            for (int x = x0 * step; x < f.Width * step; x += step)
            {
                int r = T.Get(rr, x), g = T.Get(rg, x), b = T.Get(rb, x);
                int nr = (int)(r * m0 + g * m3 + b * m6 >> 16), ng = (int)(r * m1 + g * m4 + b * m7 >> 16), nb = (int)(r * m2 + g * m5 + b * m8 >> 16);
                if (!all)
                {
                    int lo = Math.Min(Math.Min(r, g), b), hi = Math.Max(Math.Max(r, g), b);
                    int flags = (r == hi ? 1 : 0) | (r == lo ? 8 : 0) | (g == hi ? 4 : 0) | (g == lo ? 32 : 0) | (b == hi ? 16 : 0) | (b == lo ? 2 : 0);
                    if ((colors & flags) == 0) continue;
                    int k = 0;
                    if ((colors & 1) != 0) k = Math.Max(k, r - Math.Max(g, b));
                    if ((colors & 2) != 0) k = Math.Max(k, Math.Min(r, g) - b);
                    if ((colors & 4) != 0) k = Math.Max(k, g - Math.Max(r, b));
                    if ((colors & 8) != 0) k = Math.Max(k, Math.Min(g, b) - r);
                    if ((colors & 16) != 0) k = Math.Max(k, b - Math.Max(r, g));
                    if ((colors & 32) != 0) k = Math.Max(k, Math.Min(r, b) - g);
                    k = (int)Math.Min(k * strength, max);
                    if (wide) (nr, ng, nb) = (r + (int)((nr - r) * (long)k / max), g + (int)((ng - g) * (long)k / max), b + (int)((nb - b) * (long)k / max));
                    else (nr, ng, nb) = (r + (((nr - r) * k + 128) * 257 >> 16), g + (((ng - g) * k + 128) * 257 >> 16), b + (((nb - b) * k + 128) * 257 >> 16));
                }
                T.Put(rr, x, Math.Clamp(nr, 0, max));
                T.Put(rg, x, Math.Clamp(ng, 0, max));
                T.Put(rb, x, Math.Clamp(nb, 0, max));
            }
        }
    }

    private int PlanarVectors(Span<byte> rr, Span<byte> rg, Span<byte> rb, int w, int colors, float strength, bool all)
    {
        int x = 0;
        for (; x <= w - 8; x += 8)
        {
            var (r, g, b) = (U8.Load8(rr, x), U8.Load8(rg, x), U8.Load8(rb, x));
            Turn(ref r, ref g, ref b, colors, strength, all);
            U8.Store8(rr, x, r);
            U8.Store8(rg, x, g);
            U8.Store8(rb, x, b);
        }
        return x;
    }

    private int PackedVectors(Span<byte> row, int w, int colors, float strength, bool all)
    {
        int step = _layout.Step, need = PackedRgb.Need(step), sr = 8 * _layout.Offset(0), sg = 8 * _layout.Offset(1), sb = 8 * _layout.Offset(2), x = 0;
        var low = Vector256.Create(255);
        var keep = Vector256.Create(~(255 << sr | 255 << sg | 255 << sb));
        for (; x <= w - 8 && x * step + need <= row.Length; x += 8)
        {
            // the store changes the four bytes after its pixels
            var v = PackedRgb.Load(row, x, step);
            int rest = step == 3 ? BinaryPrimitives.ReadInt32LittleEndian(row.Slice(x * 3 + 24, 4)) : 0;
            var (r, g, b) = (v >>> sr & low, v >>> sg & low, v >>> sb & low);
            Turn(ref r, ref g, ref b, colors, strength, all);
            PackedRgb.Store(row, x, step, v & keep | r << sr | g << sg | b << sb);
            if (step == 3) BinaryPrimitives.WriteInt32LittleEndian(row.Slice(x * 3 + 24, 4), rest);
        }
        return x;
    }

    /// <summary>Eight pixels, clipped to bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Turn(ref Vector256<int> r, ref Vector256<int> g, ref Vector256<int> b, int colors, float strength, bool all)
    {
        var m = _m;
        Vector256<int> zero = default, top = Vector256.Create(255);
        var nr = r * Vector256.Create((int)m[0]) + g * Vector256.Create((int)m[3]) + b * Vector256.Create((int)m[6]) >> 16;
        var ng = r * Vector256.Create((int)m[1]) + g * Vector256.Create((int)m[4]) + b * Vector256.Create((int)m[7]) >> 16;
        var nb = r * Vector256.Create((int)m[2]) + g * Vector256.Create((int)m[5]) + b * Vector256.Create((int)m[8]) >> 16;
        if (!all)
        {
            Vector256<int> lo = Vector256.Min(Vector256.Min(r, g), b), hi = Vector256.Max(Vector256.Max(r, g), b), k = zero, use = zero;
            if ((colors & 1) != 0) (k, use) = (Vector256.Max(k, r - Vector256.Max(g, b)), use | Vector256.Equals(r, hi));
            if ((colors & 2) != 0) (k, use) = (Vector256.Max(k, Vector256.Min(r, g) - b), use | Vector256.Equals(b, lo));
            if ((colors & 4) != 0) (k, use) = (Vector256.Max(k, g - Vector256.Max(r, b)), use | Vector256.Equals(g, hi));
            if ((colors & 8) != 0) (k, use) = (Vector256.Max(k, Vector256.Min(g, b) - r), use | Vector256.Equals(r, lo));
            if ((colors & 16) != 0) (k, use) = (Vector256.Max(k, b - Vector256.Max(r, g)), use | Vector256.Equals(b, hi));
            if ((colors & 32) != 0) (k, use) = (Vector256.Max(k, Vector256.Min(r, b) - g), use | Vector256.Equals(g, lo));
            k = Vector256.ConvertToInt32Native(Vector256.Min(Vector256.ConvertToSingle(k) * Vector256.Create(strength), Vector256.Create(255f)));
            nr = Mix(r, nr, k, use);
            ng = Mix(g, ng, k, use);
            nb = Mix(b, nb, k, use);
        }
        r = Vector256.Min(Vector256.Max(nr, zero), top);
        g = Vector256.Min(Vector256.Max(ng, zero), top);
        b = Vector256.Min(Vector256.Max(nb, zero), top);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mix(Vector256<int> v, Vector256<int> to, Vector256<int> k, Vector256<int> use)
    {
        var t = (to - v) * k + Vector256.Create(128);
        return v + ((t + (t << 8) >> 16) & use);
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class SelectiveColorFilter : VideoFilter
{
    private static readonly string[] s_ranges = ["reds", "yellows", "greens", "cyans", "blues", "magentas", "whites", "neutrals", "blacks"];
    private RgbLayout _layout;
    private bool _relative;
    private readonly List<(int Range, float C, float M, float Y, float K)> _list = [];
    private (int Range, float C, float M, float Y, float K)[] _ranges = [];

    protected internal override void ConfigureInput(Link l)
    {
        _layout = new(l.Desc);
        _relative = Options.I("correction_method") == 1;
        if (Options.Get("psfile") is { } file) ReadPhotoshop(file);
        else for (int i = 0; i < 9; i++) if (Options.Get(s_ranges[i]) is { } s) Register(i, Scan(s));
        _ranges = [.. _list];
    }

    /// <summary>sscanf "%f %f %f %f".</summary>
    private static float[] Scan(string s)
    {
        var v = new float[4];
        var r = s.AsSpan();
        for (int i = 0; i < 4; i++)
        {
            r = r.TrimStart();
            int n = 0;
            bool ok = false;
            for (int k = r.Length; k > 0 && !ok; k--) if (ok = float.TryParse(r[..k], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out v[i])) n = k;
            if (!ok) { v[i] = 0; break; }
            r = r[n..];
        }
        return v;
    }

    private void Register(int range, float[] v)
    {
        if (Array.TrueForAll(v, static x => x == 0)) return;
        foreach (float x in v) if (x < -1.0 || x > 1.0) throw Invalid($"Invalid {s_ranges[range]} adjustments ({v[0]} {v[1]} {v[2]} {v[3]}). Settings must be set in [-1;1] range");
        _list.Add((range, v[0], v[1], v[2], v[3]));
    }

    private void ReadPhotoshop(string file)
    {
        byte[] d;
        try { d = File.ReadAllBytes(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new FFmpegException(ErrorCode.IO, e.Message); }
        int p = 0;
        short Next()
        {
            if (p + 2 > d.Length) throw FFmpegException.InvalidData("selective color file too short");
            p += 2;
            return (short)(d[p - 2] << 8 | d[p - 1]);
        }
        Next();
        int method = (ushort)Next();
        if (method >= 2) throw FFmpegException.InvalidData("Invalid selective color correction method");
        _relative = method == 1;
        for (int i = 0; i < 4; i++) Next();
        for (int i = 0; i < 9; i++) Register(i, [Next() / 100f, Next() / 100f, Next() / 100f, Next() / 100f]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        if (_ranges.Length > 0)
        {
            if (Depth > 8) Process<U16>(f);
            else Process<U8>(f);
        }
        Send(0, f);
    }

    private int Adjust(int scale, float value, float adjust, float k)
    {
        float max = 1f - value, res = (-1f - adjust) * k - adjust;
        if (_relative) res *= max;
        return (int)MathF.Round(Math.Clamp(res, -value, max) * scale, MidpointRounding.ToEven);
    }

    private void Process<T>(Frame f) where T : struct, IPix
    {
        int step = _layout.Step, max = (1 << Depth) - 1, mid = 1 << Depth - 1;
        float norm = 1f / max;
        for (int y = 0; y < f.Height; y++)
        {
            Span<byte> rr = _layout.Row(f, 0, y), rg = _layout.Row(f, 1, y), rb = _layout.Row(f, 2, y);
            for (int x = 0; x < f.Width * step; x += step)
            {
                int r = T.Get(rr, x), g = T.Get(rg, x), b = T.Get(rb, x), lo = Math.Min(Math.Min(r, g), b), hi = Math.Max(Math.Max(r, g), b), ar = 0, ag = 0, ab = 0;
                foreach (var q in _ranges)
                {
                    bool hit = q.Range switch
                    {
                        0 => r == hi, 1 => b == lo, 2 => g == hi, 3 => r == lo, 4 => b == hi, 5 => g == lo, 6 => lo > mid, 7 => hi != 0 && lo != max, _ => hi < mid,
                    };
                    if (!hit) continue;
                    int scale = q.Range switch
                    {
                        0 or 2 or 4 => hi - (r + g + b - lo - hi),
                        1 or 3 or 5 => r + g + b - lo - hi - lo,
                        6 => (lo << 1) - max,
                        7 => max * 2 - (Math.Abs((hi << 1) - max) + Math.Abs((lo << 1) - max)) + 1 >> 1,
                        _ => max - (hi << 1),
                    };
                    if (scale <= 0) continue;
                    ar += Adjust(scale, r * norm, q.C, q.K);
                    ag += Adjust(scale, g * norm, q.M, q.K);
                    ab += Adjust(scale, b * norm, q.Y, q.K);
                }
                if ((ar | ag | ab) == 0) continue;
                T.Put(rr, x, Math.Clamp(r + ar, 0, max));
                T.Put(rg, x, Math.Clamp(g + ag, 0, max));
                T.Put(rb, x, Math.Clamp(b + ab, 0, max));
            }
        }
    }
}

public sealed class ColorMapFilter : SyncFilter
{
    private const int MaxSize = 64;
    private int _w, _h, _size, _maps;
    private bool _changed, _weighted;
    private readonly float[,] _source = new float[MaxSize, 3], _given = new float[MaxSize, 3], _target = new float[MaxSize, 3], _linear = new float[4, 3], _coeff = new float[MaxSize, 3];

    protected internal override void Init()
    {
        SetInputs(3);
        (_w, _h) = Options.Size("patch_size");
        _size = Options.I("nb_patches");
    }

    protected internal override void ConfigureOutput(Link o)
    {
        ConfigureAll(SyncExtend.Stop, SyncExtend.Infinity);
        Sync.Configure(null);
        o.TimeBase = Sync.TimeBase;
    }

    protected override void OnEvent()
    {
        var f = Sync.Take(0)!;
        _weighted = Options.I("kernel") == 1;
        Import(Sync.Peek(1)!, _source, false);
        Import(Sync.Peek(2)!, _given, true);
        if (_changed) Build();
        _changed = false;
        if (Enabled) Apply(f);
        f.Pts = SyncPts;
        Send(0, f);
    }

    private void Import(Frame f, float[,] to, bool target)
    {
        int idx = 0;
        for (int p = 0; p < 3; p++)
        {
            int c = p == 0 ? 1 : p == 1 ? 2 : 0;
            idx = 0;
            for (int y = _h / 2; y < f.Height && idx < MaxSize; y += _h)
            {
                ReadOnlySpan<byte> s = f.Row(p, y, 4 * f.Width);
                for (int x = _w / 2; x < f.Width && idx < MaxSize; x += _w, idx++)
                {
                    float v = Pix.F32(s, x);
                    if (to[idx, c] != v) _changed = true;
                    to[idx, c] = v;
                }
            }
        }
        if (_size == 0) _size = Math.Min(idx, MaxSize);
        if (!target) _maps = Math.Min(idx, _size);
    }

    private float Kernel(float r, float g, float b, int i)
    {
        float dr = r - _source[i, 0], dg = g - _source[i, 1], db = b - _source[i, 2];
        if (!_weighted) return MathF.Sqrt(dr * dr + dg * dg + db * db);
        float rm = (r + _source[i, 0]) * 0.5f;
        return MathF.Sqrt(dr * dr * (2f + rm) + dg * dg * 4f + db * db * (3f - rm));
    }

    private static bool Triangular(double[] a, int[] p, int n)
    {
        p[n - 1] = n - 1;
        for (int k = 0; k < n; k++)
        {
            int m = k;
            for (int i = k + 1; i < n; i++) if (Math.Abs(a[k + n * i]) > Math.Abs(a[k + n * m])) m = i;
            p[k] = m;
            double t = a[k + n * m];
            (a[k + n * m], a[k + n * k]) = (a[k + n * k], t);
            if (t == 0) return false;
            for (int i = k + 1; i < n; i++) a[k + n * i] /= -t;
            if (k != m) for (int i = k + 1; i < n; i++) (a[i + n * m], a[i + n * k]) = (a[i + n * k], a[i + n * m]);
            for (int j = k + 1; j < n; j++) for (int i = k + 1; i < n; i++) a[i + n * j] += a[k + j * n] * a[i + k * n];
        }
        return true;
    }

    private static void Back(double[] a, int[] p, double[] b, int n)
    {
        for (int k = 0; k < n - 1; k++)
        {
            int m = p[k];
            double t = b[m];
            (b[m], b[k]) = (b[k], t);
            for (int i = k + 1; i < n; i++) b[i] += a[k + n * i] * t;
        }
        for (int k = n - 1; k > 0; k--)
        {
            double t = b[k] /= a[k + n * k];
            for (int i = 0; i < k; i++) b[i] -= a[k + n * i] * t;
        }
        b[0] /= a[0];
    }

    private void Build()
    {
        bool relative = Options.I("type") == 0;
        int n = _maps;
        for (int j = 0; j < n; j++) for (int c = 0; c < 3; c++) _target[j, c] = relative ? _source[j, c] + _given[j, c] : _given[j, c];
        ReadOnlySpan<byte> idx = [0, 1, 2, 1, 0, 2, 2, 0, 1], didx = [0, 1, 2, 2, 0, 2, 1, 2, 0, 2, 2, 1];
        var s = _source;
        for (int c = 0; c < 3; c++)
        {
            for (int j = 0; j < n; j++) _coeff[j, c] = 0f;
            for (int j = 0; j < 4; j++) _linear[j, c] = j == c + 1 ? 1f : 0f;
            if (n == 0) continue;
            if (n == 1)
            {
                float div = MathF.Abs(s[0, c]) < 1e-6f ? 1e-6f : s[0, c];
                _linear[1 + c, c] = _target[0, c] / div;
                continue;
            }
            int m = n <= 4 ? n : n + 4;
            double[] a = new double[m * m], b = new double[m];
            for (int i = 0; i < n; i++) b[i] = _target[i, c];
            if (n <= 4)
                for (int i = 0; i < n; i++)
                {
                    a[i * n] = 1;
                    if (n == 2) a[i * n + 1] = s[i, c];
                    else if (n == 3) (a[i * n + 1], a[i * n + 2]) = (s[i, idx[3 * c]], s[i, idx[3 * c + 1]] + s[i, idx[3 * c + 2]]);
                    else (a[i * n + 1], a[i * n + 2], a[i * n + 3]) = (s[i, 0], s[i, 1], s[i, 2]);
                }
            else
            {
                for (int j = 0; j < n; j++) for (int i = j; i < n; i++) a[j * m + i] = a[i * m + j] = Kernel(s[i, 0], s[i, 1], s[i, 2], j);
                for (int i = 0; i < n; i++)
                {
                    a[i * m + n] = a[n * m + i] = 1;
                    for (int k = 0; k < 3; k++) a[i * m + n + 1 + k] = a[(n + 1 + k) * m + i] = s[i, k];
                }
            }
            var pivot = new int[m];
            if (!Triangular(a, pivot, m)) continue;
            Back(a, pivot, b, m);
            switch (n)
            {
                case 2: (_linear[0, c], _linear[1 + c, c]) = ((float)b[0], (float)b[1]); break;
                case 3: for (int i = 0; i < 4; i++) _linear[i, c] = (float)b[didx[4 * c + i]]; break;
                case 4: for (int i = 0; i < 4; i++) _linear[i, c] = (float)b[i]; break;
                default:
                    for (int i = 0; i < n; i++) _coeff[i, c] = (float)b[i];
                    for (int i = 0; i < 4; i++) _linear[i, c] = (float)b[n + i];
                    break;
            }
        }
    }

    private void Apply(Frame f)
    {
        var l = _linear;
        int w = f.Width;
        for (int y = 0; y < f.Height; y++)
        {
            Span<byte> rg = f.Row(0, y, 4 * w), rb = f.Row(1, y, 4 * w), rr = f.Row(2, y, 4 * w);
            for (int x = 0; x < w; x++)
            {
                float r = Pix.F32(rr, x), g = Pix.F32(rg, x), b = Pix.F32(rb, x);
                float nr = l[0, 0] + (l[1, 0] * r + l[2, 0] * g + l[3, 0] * b), ng = l[0, 1] + (l[1, 1] * r + l[2, 1] * g + l[3, 1] * b), nb = l[0, 2] + (l[1, 2] * r + l[2, 2] * g + l[3, 2] * b);
                if (_maps > 4)
                    for (int z = 0; z < _maps; z++)
                    {
                        float k = Kernel(r, g, b, z);
                        nr += k * _coeff[z, 0];
                        ng += k * _coeff[z, 1];
                        nb += k * _coeff[z, 2];
                    }
                Pix.F32(rr, x, nr);
                Pix.F32(rg, x, ng);
                Pix.F32(rb, x, nb);
            }
        }
    }
}
