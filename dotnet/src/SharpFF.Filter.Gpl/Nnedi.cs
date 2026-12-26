// Port of libavfilter/vf_nnedi.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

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
