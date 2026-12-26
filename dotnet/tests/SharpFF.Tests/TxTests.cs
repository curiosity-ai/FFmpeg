using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Tests;

/// <summary>Checks the fast transforms against the defining sums of libavutil/tx.h (naive codelets of tx_template.c).</summary>
public class TxTests
{
    private static float[] Noise(int n, int seed = 1)
    {
        var r = new Random(seed);
        var a = new float[n];
        for (int i = 0; i < n; i++) a[i] = r.NextSingle() * 2 - 1;
        return a;
    }

    private static void Close(ReadOnlySpan<double> e, ReadOnlySpan<float> a, double minSnr = 110)
    {
        Assert.Equal(e.Length, a.Length);
        double sig = 0, err = 0;
        for (int i = 0; i < e.Length; i++) { sig += e[i] * e[i]; err += (e[i] - a[i]) * (e[i] - a[i]); }
        Assert.True(err == 0 || 10 * Math.Log10(sig / err) > minSnr, $"n={e.Length} snr={10 * Math.Log10(sig / err):F1}");
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(7), InlineData(8), InlineData(9), InlineData(15), InlineData(16)]
    [InlineData(32), InlineData(60), InlineData(64), InlineData(77), InlineData(120), InlineData(128), InlineData(240), InlineData(256), InlineData(480), InlineData(512), InlineData(1024)]
    public void FftMatchesDefinition(int n)
    {
        var x = Noise(2 * n);
        foreach (int dir in new[] { -1, 1 })
        {
            var e = new double[2 * n];
            for (int k = 0; k < n; k++)
                for (int i = 0; i < n; i++)
                {
                    var (s, c) = Math.SinCos(dir * 2 * Math.PI * (k * i % n) / n);
                    e[2 * k] += x[2 * i] * c - x[2 * i + 1] * s;
                    e[2 * k + 1] += x[2 * i] * s + x[2 * i + 1] * c;
                }
            var y = (float[])x.Clone();
            new Fft(n, dir > 0).Transform(y, y);
            Close(e, y);
        }
    }

    [Theory]
    [InlineData(32), InlineData(36), InlineData(64), InlineData(120), InlineData(128), InlineData(240), InlineData(256), InlineData(480), InlineData(512), InlineData(960), InlineData(1024)]
    public void MdctMatchesDefinition(int n)
    {
        const float scale = 0.25f;
        var x = Noise(2 * n);
        var e = new double[n];
        for (int k = 0; k < n; k++)
            for (int i = 0; i < 2 * n; i++)
                e[k] += x[i] * scale * Math.Cos(Math.PI / n * (i + 0.5 + n / 2.0) * (k + 0.5));
        var y = new float[n * 3];
        new Mdct(n, false, scale).Transform(x, y);
        Close(e, y.AsSpan(0, n));
        new Mdct(n, false, scale).Transform(x, y, 3);
        for (int i = 0; i < n; i++) y[i] = y[3 * i];
        Close(e, y.AsSpan(0, n));

        // tx.h leaves the sign to the implementation: the C inverse is the negated textbook sum
        var full = new double[2 * n];
        for (int i = 0; i < 2 * n; i++)
            for (int k = 0; k < n; k++)
                full[i] -= x[k] * scale * Math.Cos(Math.PI / n * (i + 0.5 + n / 2.0) * (k + 0.5));
        var z = new float[2 * n];
        new Mdct(n, true, scale, true).Transform(x, z);
        Close(full, z);
        var h = x.AsSpan(0, n).ToArray();
        new Mdct(n, true, scale).Transform(h, h);
        Close(full.AsSpan(n / 2, n), h);
    }

    [Theory]
    [InlineData(4), InlineData(60), InlineData(64), InlineData(512)]
    public void RdftAndDct(int n)
    {
        var x = Noise(n + 2);
        var e = new double[n + 2];
        for (int k = 0; k <= n / 2; k++)
            for (int i = 0; i < n; i++)
            {
                var (s, c) = Math.SinCos(-2 * Math.PI * k * i / n);
                e[2 * k] += x[i] * c;
                e[2 * k + 1] += x[i] * s;
            }
        var y = new float[n + 2];
        new Rdft(n, false).Transform((float[])x.Clone(), y);
        Close(e, y);
        var back = new float[n];
        new Rdft(n, true, 1f / n).Transform(y, back);
        Close(Array.ConvertAll(x[..n], static v => (double)v), back);

        var d2 = new double[n];
        for (int k = 0; k < n; k++)
            for (int i = 0; i < n; i++) d2[k] += x[i] * Math.Cos(Math.PI * k * (2 * i + 1) / (2.0 * n));
        new Dct(n, false).Transform((float[])x.Clone(), y);
        Close(Array.ConvertAll(d2, static v => 2 * v), y.AsSpan(0, n), 90);
        new Dct(n, true, 0.5f / n).Transform(y, back);
        Close(Array.ConvertAll(x[..n], static v => (double)v), back, 90);
    }

    [Fact]
    public void FloatDspMatchesScalar()
    {
        foreach (int n in new[] { 1, 7, 8, 16, 33, 128 })
        {
            float[] a = Noise(2 * n, 3), b = Noise(2 * n, 4), w = Noise(2 * n, 5), d = new float[2 * n];
            var e = new double[2 * n];
            for (int i = 0; i < n; i++)
            {
                int j = n - 1 - i;
                e[i] = (double)a[i] * w[2 * n - 1 - i] - (double)b[j] * w[i];
                e[2 * n - 1 - i] = (double)a[i] * w[i] + (double)b[j] * w[2 * n - 1 - i];
            }
            FloatDsp.MulWindow(d, a, b, w, n);
            Close(e, d);
            for (int i = 0; i < 2 * n; i++) e[i] = (double)a[i] * b[2 * n - 1 - i];
            FloatDsp.MulReverse(d, a, b);
            Close(e, d);
            for (int i = 0; i < 2 * n; i++) e[i] = (double)a[i] * b[i] + w[i];
            FloatDsp.MulAdd(d, a, b, w);
            Close(e, d);
            d = (float[])a.Clone();
            for (int i = 0; i < 2 * n; i++) e[i] = a[i] + b[i] * 0.7;
            FloatDsp.MacScalar(d, b, 0.7f);
            Close(e, d);
            float[] p = (float[])a.Clone(), q = (float[])b.Clone();
            FloatDsp.Butterflies(p, q);
            for (int i = 0; i < 2 * n; i++) Assert.Equal((a[i] + b[i], a[i] - b[i]), (p[i], q[i]));
        }
    }
}
