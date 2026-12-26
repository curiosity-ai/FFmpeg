// Port of libavfilter/window_func.h (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

internal static class WindowFunctions
{
    /// <summary>av_bessel_i0.</summary>
    public static double BesselI0(double x)
    {
        ReadOnlySpan<double> p1 = [-2.2335582639474375249e+15, -5.5050369673018427753e+14, -3.2940087627407749166e+13, -8.4925101247114157499e+11, -1.1912746104985237192e+10,
            -1.0313066708737980747e+08, -5.9545626019847898221e+05, -2.4125195876041896775e+03, -7.0935347449210549190e+00, -1.5453977791786851041e-02, -2.5172644670688975051e-05,
            -3.0517226450451067446e-08, -2.6843448573468483278e-11, -1.5982226675653184646e-14, -5.2487866627945699800e-18];
        ReadOnlySpan<double> q1 = [-2.2335582639474375245e+15, 7.8858692566751002988e+12, -1.2207067397808979846e+10, 1.0377081058062166144e+07, -4.8527560179962773045e+03, 1.0];
        ReadOnlySpan<double> p2 = [-2.2210262233306573296e-04, 1.3067392038106924055e-02, -4.4700805721174453923e-01, 5.5674518371240761397e+00, -2.3517945679239481621e+01, 3.1611322818701131207e+01,
            -9.6090021968656180000e+00];
        ReadOnlySpan<double> q2 = [-5.5194330231005480228e-04, 3.2547697594819615062e-02, -1.1151759188741312645e+00, 1.3982595353892851542e+01, -6.0228002066743340583e+01, 8.5539563258012929600e+01,
            -3.1446690275135491500e+01, 1.0];
        if (x == 0) return 1.0;
        x = Math.Abs(x);
        if (x <= 15)
        {
            double y = x * x;
            return Poly(p1, y) / Poly(q1, y);
        }
        double z = 1 / x - 1.0 / 15;
        return Math.Exp(x) / Math.Sqrt(x) * (Poly(p2, z) / Poly(q2, z));

        static double Poly(ReadOnlySpan<double> c, double x)
        {
            double sum = c[^1];
            for (int i = c.Length - 2; i >= 0; i--)
            {
                sum *= x;
                sum += c[i];
            }
            return sum;
        }
    }

    /// <summary>generate_window_func; returns the overlap that suits the window.</summary>
    public static float Generate(Span<float> lut, int function)
    {
        const double Pi = Math.PI;
        int size = lut.Length, last = size - 1;
        double Cos(int m, int n) => Math.Cos(m * Pi * n / last);
        for (int n = 0; n < size; n++)
        {
            double x = 2 * (n / (double)last - .5), r;
            switch (function)
            {
                case 0: r = 1; break;
                case 1: r = .5 * (1 - Cos(2, n)); break;
                case 2: r = .54 - .46 * Cos(2, n); break;
                case 3: r = .42659 - .49656 * Cos(2, n) + .076849 * Cos(4, n); break;
                case 4: r = 1.0 - Math.Abs((n - last / 2.0) / (last / 2.0)); break;
                case 5: r = 1.0 - (n - last / 2.0) / (last / 2.0) * (n - last / 2.0) / (last / 2.0); break;
                case 6:
                    r = 1.0 - 1.985844164102 * Cos(2, n) + 1.791176438506 * Cos(4, n) - 1.282075284005 * Cos(6, n) + 0.667777530266 * Cos(8, n) - 0.240160796576 * Cos(10, n)
                        + 0.056656381764 * Cos(12, n) - 0.008134974479 * Cos(14, n) + 0.000624544650 * Cos(16, n) - 0.000019808998 * Cos(18, n) + 0.000000132974 * Cos(20, n);
                    break;
                case 7: r = 0.35875 - 0.48829 * Cos(2, n) + 0.14128 * Cos(4, n) - 0.01168 * Cos(6, n); break;
                case 8: r = 0.3635819 - 0.4891775 * Cos(2, n) + 0.1365995 * Cos(4, n) - 0.0106411 * Cos(6, n); break;
                case 9: r = Math.Sin(Pi * n / last); break;
                case 10: r = 0.355768 - 0.487396 * Cos(2, n) + 0.144232 * Cos(4, n) - 0.012604 * Cos(6, n); break;
                case 11: r = 0.62 - 0.48 * Math.Abs(n / (double)last - .5) - 0.38 * Cos(2, n); break;
                case 12:
                    r = 2.0 * n / last - 1;
                    r = r == 0 ? 1 : Math.Sin(Pi * r) / (Pi * r);
                    break;
                case 13:
                    r = (n - last / 2) / (0.4 * last / 2);
                    r = Math.Exp(-0.5 * (r * r));
                    break;
                case 14:
                    float m = (float)(last / 2.0), d = MathF.Abs(n - m);
                    r = d >= 0.3 * m ? 0.5 * (1 + Math.Cos(Pi * (d - 0.3 * m) / ((1 - 0.3) * m))) : 1;
                    break;
                case 15: Dolph(lut); return .5f;
                case 16: r = x is <= -.5 or >= .5 ? 0 : CMath.FFMin(1, Math.Abs(1 / (1 + 4 * 16 * x * x))); break;
                case 17:
                    r = x switch
                    {
                        > .25 and <= .5 => -2 * MathF.Pow((float)(-1 + 2 * x), 3),
                        >= -.5 and < -.25 => 2 * MathF.Pow((float)(1 + 2 * x), 3),
                        >= -.25 and < 0 => 1 - 24 * x * x - 48 * x * x * x,
                        >= 0 and <= .25 => 1 - 24 * x * x + 48 * x * x * x,
                        _ => 0,
                    };
                    break;
                case 18: r = x is >= 0 and <= .5 ? Math.Exp(-6 * x) : x is < 0 and >= -.5 ? Math.Exp(6 * x) : 0; break;
                case 19:
                    x = Math.Abs(2 * (n / (double)last) - 1.0);
                    r = (1 - x) * Math.Cos(Pi * x) + 1.0 / Pi * Math.Sin(Pi * x);
                    break;
                default:
                    r = n * (2.0 / last) - 1.0;
                    r = BesselI0(12.0 * Math.Sqrt(1.0 - r * r)) * (1.0 / BesselI0(12.0));
                    break;
            }
            lut[n] = (float)r;
        }
        return function switch { 0 => 0, 1 or 2 or 4 or 11 => .5f, 3 or 7 or 8 => .661f, 5 => .293f, 6 => .841f, 10 => .663f, 14 => .33f, _ => .75f };
    }

    private static void Dolph(Span<float> lut)
    {
        int size = lut.Length;
        double b = Math.Cosh(7.6009022095419887 / (size - 1)), norm = 0, c = 1 - 1 / (b * b);
        for (int n = (size - 1) / 2; n >= 0; n--)
        {
            double sum = n == 0 ? 1 : 0, t = 1;
            b = 1;
            for (int j = 1; j <= n && sum != t; j++)
            {
                t = sum;
                sum += b *= c * (size - n - j) * (1.0 / j);
                b *= (n - j) * (1.0 / j);
            }
            sum /= size - 1 - n;
            norm = norm != 0 ? norm : sum;
            sum /= norm;
            lut[n] = (float)sum;
            lut[size - 1 - n] = (float)sum;
        }
    }
}
