// Port of libavcodec/kbdwin.c (LGPL-2.1-or-later).
namespace SharpFF.Util;

/// <summary>Kaiser-Bessel derived windows.</summary>
public static class Kbd
{
    /// <summary>ff_kbd_window_init.</summary>
    public static float[] Window(double alpha, int n)
    {
        var temp = new double[n / 2 + 1];
        double alpha2 = 4 * (alpha * Math.PI / n) * (alpha * Math.PI / n), scale = 0, sum = 0;
        for (int i = 0; i <= n / 2; i++)
        {
            temp[i] = BesselI0(Math.Sqrt(i * (double)(n - i) * alpha2));
            scale += temp[i] * (i != 0 && i < n / 2 ? 2 : 1);
        }
        scale = 1 / (scale + 1);
        var w = new float[n];
        for (int i = 0; i < n; i++)
        {
            sum += temp[i <= n / 2 ? i : n - i];
            w[i] = (float)Math.Sqrt(sum * scale);
        }
        return w;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, q = x * x / 4;
        for (int k = 1; term > sum * 1e-18; k++)
        {
            term *= q / ((double)k * k);
            sum += term;
        }
        return sum;
    }
}
