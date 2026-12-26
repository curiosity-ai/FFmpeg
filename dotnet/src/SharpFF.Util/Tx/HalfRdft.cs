// Port of the half-complex RDFT, DCT-I and DST-I of libavutil/tx_template.c (LGPL-2.1-or-later).
namespace SharpFF.Util.Tx;

/// <summary>AV_TX_FLOAT_DCT_I / AV_TX_FLOAT_DST_I, forward. For lengths where the RDFT length is not a multiple of 4 the C code has quirks
/// (wrongly scaled middle coefficients); they are reproduced because WMA Voice depends on them.</summary>
public sealed class DctI
{
    private readonly Fft _fft;
    private readonly bool _sine;
    private readonly int _n;
    private readonly float[] _tmp, _cos, _sin, _fact = new float[8];

    public DctI(int length, bool sine, float scale = 1f)
    {
        (_n, _sine) = (length, sine);
        int len = (length - 1 + (sine ? 2 : 0)) * 2, len4 = MathUtil.Align(len, 4) / 4;
        _fft = new(len >> 1, false);
        _tmp = new float[(length + 1) * 2];
        double f = 2 * Math.PI / len, m = scale;
        _fact[0] = _fact[1] = _fact[2] = (float)m;
        _fact[3] = (float)-m;
        _fact[4] = (float)(0.5 * m);
        _fact[5] = sine ? (float)(-0.5 * m) : 1 / scale;
        _fact[6] = (float)(0.5 * m);
        _fact[7] = (float)(-0.5 * m);
        _cos = new float[len4 + 1];
        _sin = new float[len4 + 1];
        for (int i = 0; i < len4; i++)
        {
            _cos[i] = (float)Math.Cos(i * f);
            _sin[i] = -(float)Math.Cos((len - i * 4) / 4.0 * f);
        }
        if (len4 == len >> 2) (_cos[len4], _sin[len4]) = (_sin[0], 0); // C reads one element too far, into the next table
    }

    /// <summary>dst needs 2 * (length + 1) floats of room.</summary>
    public void Transform(ReadOnlySpan<float> src, Span<float> dst)
    {
        Span<float> t = _tmp;
        if (_sine)
        {
            int n = _n + 1;
            t[0] = 0;
            for (int i = 1; i < n; i++)
            {
                float a = src[i - 1];
                t[i] = -a;
                t[2 * n - i] = a;
            }
            t[n] = 0;
            Half(2 * n, dst);
        }
        else
        {
            int n = _n - 1;
            for (int i = 0; i < n; i++) t[i] = t[2 * n - i] = src[i];
            t[n] = src[n];
            Half(2 * n, dst);
        }
    }

    private void Half(int len, Span<float> d)
    {
        int len2 = len >> 1, len4 = len >> 2;
        bool mod2 = (len & 2) != 0;
        ReadOnlySpan<float> f = _fact, tcos = _cos, tsin = _sin;
        _fft.Transform(_tmp.AsSpan(0, len), d);
        float dc = d[0], mid = 0;
        d[0] = f[0] * (dc + d[1]);
        dc = f[1] * (dc - d[1]);
        d[2 * len4] *= f[2];
        if (!mod2) d[2 * len4 + 1] *= f[3];
        else mid = Pair(d, len4, len4 + 1, f, tcos[len4], tsin[len4]).Second;
        for (int i = 1; i <= len4; i++)
        {
            var (a, b) = Pair(d, i, len2 - i, f, tcos[i], tsin[i]);
            if (_sine) (d[i - 1], d[len - i - 1]) = (a, b);
            else (d[i], d[len - i]) = (a, b);
        }
        for (int i = 1; i < len4 + (_sine ? 1 : 0); i++) d[len2 - i] = d[len - i];
        if (!_sine)
        {
            d[len2] = dc;
            if (mod2) d[len4 + 1] = mid * f[5];
        }
        else if (mod2) d[len4] = mid;
    }

    private (float First, float Second) Pair(ReadOnlySpan<float> d, int i, int j, ReadOnlySpan<float> f, float c, float s)
    {
        float sr = d[2 * i], si = d[2 * i + 1], lr = d[2 * j], li = d[2 * j + 1];
        float t0 = _sine ? f[5] * (si - li) : f[4] * (sr + lr), t1 = f[6] * (si + li), t2 = f[7] * (sr - lr);
        if (_sine)
        {
            float t3 = t1 * s + t2 * c;
            return (t3 - t0, t0 + t3);
        }
        else
        {
            float t3 = t1 * c - t2 * s;
            return (t0 + t3, t0 - t3);
        }
    }
}
