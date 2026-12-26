// Port of libavcodec/atrac.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Atrac;

/// <summary>AtracGainInfo.</summary>
internal sealed class AtracGainInfo
{
    public int NumPoints;
    public readonly int[] LevCode = new int[7], LocCode = new int[7];

    public void CopyFrom(AtracGainInfo o)
    {
        NumPoints = o.NumPoints;
        o.LevCode.CopyTo(LevCode, 0);
        o.LocCode.CopyTo(LocCode, 0);
    }

    public void Clear()
    {
        NumPoints = 0;
        Array.Clear(LevCode);
        Array.Clear(LocCode);
    }
}

/// <summary>Gain compensation of ATRAC3 and ATRAC3+.</summary>
internal sealed class AtracGain
{
    private readonly float[] _tab1 = new float[16], _tab2 = new float[31];
    private readonly int _offset, _locScale, _locSize;

    public AtracGain(int id2ExpOffset, int locScale)
    {
        (_offset, _locScale, _locSize) = (id2ExpOffset, locScale, 1 << locScale);
        for (int i = 0; i < 16; i++) _tab1[i] = MathF.Pow(2f, id2ExpOffset - i);
        for (int i = -15; i < 16; i++) _tab2[i + 15] = MathF.Pow(2f, -1f / _locSize * i);
    }

    /// <summary>ff_atrac_gain_compensation: v has 2 * n samples, its second half replaces prev.</summary>
    public void Compensate(ReadOnlySpan<float> v, Span<float> prev, AtracGainInfo now, AtracGainInfo next, int n, Span<float> o)
    {
        float scale = next.NumPoints != 0 ? _tab1[next.LevCode[0]] : 1f;
        prev = prev[..n];
        int pos = 0;
        for (int i = 0; i < now.NumPoints; i++)
        {
            int last = now.LocCode[i] << _locScale, code = now.LevCode[i];
            float lev = _tab1[code], inc = _tab2[(i + 1 < now.NumPoints ? now.LevCode[i + 1] : _offset) - code + 15];
            for (; pos < last; pos++) o[pos] = (v[pos] * scale + prev[pos]) * lev;
            for (; pos < last + _locSize; pos++)
            {
                o[pos] = (v[pos] * scale + prev[pos]) * lev;
                lev *= inc;
            }
        }
        var s = Vector256.Create(scale);
        for (; pos <= n - 8; pos += 8) (Vector256.Create(v.Slice(pos, 8)) * s + Vector256.Create((ReadOnlySpan<float>)prev.Slice(pos, 8))).CopyTo(o.Slice(pos, 8));
        for (; pos < n; pos++) o[pos] = v[pos] * scale + prev[pos];
        v.Slice(n, n).CopyTo(prev);
    }
}

internal static class AtracDsp
{
    public static readonly float[] SfTable = MakeSf();
    private static readonly float[] s_window = MakeWindow();

    private static float[] MakeSf()
    {
        var t = new float[64];
        for (int i = 0; i < t.Length; i++) t[i] = (float)Math.Pow(2.0, (i - 15) / 3.0);
        return t;
    }

    private static float[] MakeWindow()
    {
        ReadOnlySpan<float> half =
        [
            -0.00001461907f, -0.00009205479f, -0.000056157569f, 0.00030117269f, 0.0002422519f, -0.00085293897f, -0.0005205574f, 0.0020340169f,
            0.00078333891f, -0.0042153862f, -0.00075614988f, 0.0078402944f, -0.000061169922f, -0.01344162f, 0.0024626821f, 0.021736089f,
            -0.007801671f, -0.034090221f, 0.01880949f, 0.054326009f, -0.043596379f, -0.099384367f, 0.13207909f, 0.46424159f,
        ];
        var w = new float[48];
        for (int i = 0; i < 24; i++) w[i] = w[47 - i] = half[i] * 2f;
        return w;
    }

    /// <summary>ff_atrac_iqmf: o (2 * n samples) may alias the inputs; temp needs 2 * n + 46.</summary>
    public static void Iqmf(ReadOnlySpan<float> lo, ReadOnlySpan<float> hi, int n, Span<float> o, Span<float> delay, Span<float> temp)
    {
        delay[..46].CopyTo(temp);
        Span<float> p = temp.Slice(46, 2 * n);
        lo = lo[..n];
        hi = hi[..n];
        for (int i = 0; i < lo.Length; i++)
        {
            float a = lo[i], b = hi[i];
            p[2 * i] = a + b;
            p[2 * i + 1] = a - b;
        }
        ReadOnlySpan<float> w = s_window;
        Vector256<float> w0 = Vector256.Create(w), w1 = Vector256.Create(w[8..]), w2 = Vector256.Create(w[16..]);
        Vector256<float> w3 = Vector256.Create(w[24..]), w4 = Vector256.Create(w[32..]), w5 = Vector256.Create(w[40..]);
        o = o[..(2 * n)];
        for (int j = 0; j + 1 < o.Length; j += 2)
        {
            ReadOnlySpan<float> s = temp.Slice(j, 48);
            var v = Vector256.Create(s) * w0 + Vector256.Create(s[8..]) * w1 + Vector256.Create(s[16..]) * w2
                + Vector256.Create(s[24..]) * w3 + Vector256.Create(s[32..]) * w4 + Vector256.Create(s[40..]) * w5;
            var h = v.GetLower() + v.GetUpper();
            o[j] = h[1] + h[3];
            o[j + 1] = h[0] + h[2];
        }
        temp.Slice(2 * n, 46).CopyTo(delay);
    }

    /// <summary>The filterbank of ATRAC3: four bands of 256 samples in place.</summary>
    public static void Synthesis4(Span<float> p, float[] delay1, float[] delay2, float[] delay3, Span<float> temp)
    {
        Iqmf(p, p[256..], 256, p, delay1, temp);
        Iqmf(p[768..], p[512..], 256, p[512..], delay2, temp);
        Iqmf(p, p[512..], 512, p, delay3, temp);
    }
}
