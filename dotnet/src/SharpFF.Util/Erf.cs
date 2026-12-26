// The error function of fdlibm in the evaluation order of glibc, for results equal to those of the C library.
// Copyright (C) 1993 by Sun Microsystems, Inc. All rights reserved. Permission to use, copy, modify, and distribute this
// software is freely granted, provided that this notice is preserved.
namespace SharpFF.Util;

public static partial class CMath
{
    private const double Erx = 8.45062911510467529297e-01, Efx = 1.28379167095512586316e-01;
    private const double
        Pp0 = 1.28379167095512558561e-01, Pp1 = -3.25042107247001499370e-01, Pp2 = -2.84817495755985104766e-02, Pp3 = -5.77027029648944159157e-03, Pp4 = -2.37630166566501626084e-05,
        Qq1 = 3.97917223959155352819e-01, Qq2 = 6.50222499887672944485e-02, Qq3 = 5.08130628187576562776e-03, Qq4 = 1.32494738004321644526e-04, Qq5 = -3.96022827877536812320e-06,
        Pa0 = -2.36211856075265944077e-03, Pa1 = 4.14856118683748331666e-01, Pa2 = -3.72207876035701323847e-01, Pa3 = 3.18346619901161753674e-01, Pa4 = -1.10894694282396677476e-01, Pa5 = 3.54783043256182359371e-02, Pa6 = -2.16637559486879084300e-03,
        Qa1 = 1.06420880400844228286e-01, Qa2 = 5.40397917702171048937e-01, Qa3 = 7.18286544141962662868e-02, Qa4 = 1.26171219808761642112e-01, Qa5 = 1.36370839120290507362e-02, Qa6 = 1.19844998467991074170e-02,
        Ra0 = -9.86494403484714822705e-03, Ra1 = -6.93858572707181764372e-01, Ra2 = -1.05586262253232909814e+01, Ra3 = -6.23753324503260060396e+01, Ra4 = -1.62396669462573470355e+02, Ra5 = -1.84605092906711035994e+02, Ra6 = -8.12874355063065934246e+01, Ra7 = -9.81432934416914548592e+00,
        Sa1 = 1.96512716674392571292e+01, Sa2 = 1.37657754143519042600e+02, Sa3 = 4.34565877475229228821e+02, Sa4 = 6.45387271733267880336e+02, Sa5 = 4.29008140027567833386e+02, Sa6 = 1.08635005541779435134e+02, Sa7 = 6.57024977031928170135e+00, Sa8 = -6.04244152148580987438e-02,
        Rb0 = -9.86494292470009928597e-03, Rb1 = -7.99283237680523006574e-01, Rb2 = -1.77579549177547519889e+01, Rb3 = -1.60636384855821916062e+02, Rb4 = -6.37566443368389627722e+02, Rb5 = -1.02509513161107724954e+03, Rb6 = -4.83519191608651397019e+02,
        Sb1 = 3.03380607434824582924e+01, Sb2 = 3.25792512996573918826e+02, Sb3 = 1.53672958608443695994e+03, Sb4 = 3.19985821950859553908e+03, Sb5 = 2.55305040643316442583e+03, Sb6 = 4.74528541206955367215e+02, Sb7 = -2.24409524465858183362e+01;

    public static double Erf(double x)
    {
        if (double.IsNaN(x)) return x;
        double a = Math.Abs(x), y;
        if (a < 0.84375)
        {
            if (a < 3.725290298461914e-9) return a < 2.2250738585072014e-308 * 16 ? 0.0625 * (16.0 * x + 16.0 * Efx * x) : x + Efx * x;
            double z = x * x, z2 = z * z, z4 = z2 * z2;
            double r = Pp0 + z * Pp1 + z2 * (Pp2 + z * Pp3) + z4 * Pp4, s = 1 + z * Qq1 + z2 * (Qq2 + z * Qq3) + z4 * (Qq4 + z * Qq5);
            return x + x * (r / s);
        }
        if (a < 1.25)
        {
            double s = a - 1, s2 = s * s, s4 = s2 * s2, s6 = s4 * s2;
            double p = Pa0 + s * Pa1 + s2 * (Pa2 + s * Pa3) + s4 * (Pa4 + s * Pa5) + s6 * Pa6, q = 1 + s * Qa1 + s2 * (Qa2 + s * Qa3) + s4 * (Qa4 + s * Qa5) + s6 * Qa6;
            y = Erx + p / q;
        }
        else if (a >= 6) y = 1;
        else
        {
            double s = 1 / (a * a), s2 = s * s, s4 = s2 * s2, s6 = s4 * s2, r, t;
            if (BitConverter.DoubleToInt64Bits(a) >> 32 < 0x4006DB6E)
            {
                r = Ra0 + s * Ra1 + s2 * (Ra2 + s * Ra3) + s4 * (Ra4 + s * Ra5) + s6 * (Ra6 + s * Ra7);
                t = 1 + s * Sa1 + s2 * (Sa2 + s * Sa3) + s4 * (Sa4 + s * Sa5) + s6 * (Sa6 + s * Sa7) + s4 * s4 * Sa8;
            }
            else
            {
                r = Rb0 + s * Rb1 + s2 * (Rb2 + s * Rb3) + s4 * (Rb4 + s * Rb5) + s6 * Rb6;
                t = 1 + s * Sb1 + s2 * (Sb2 + s * Sb3) + s4 * (Sb4 + s * Sb5) + s6 * (Sb6 + s * Sb7);
            }
            double z = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(a) & ~0xffffffffL);
            y = 1 - Math.Exp(-z * z - 0.5625) * Math.Exp((z - a) * (z + a) + r / t) / a;
        }
        return x >= 0 ? y : -y;
    }

    public static float Erf(float x)
    {
        if (float.IsNaN(x)) return x;
        float a = MathF.Abs(x), y;
        if (a < 0.84375f)
        {
            if (a < 3.7252903e-9f) return x + (float)Efx * x;
            float z = x * x;
            float r = (float)Pp0 + z * ((float)Pp1 + z * ((float)Pp2 + z * ((float)Pp3 + z * (float)Pp4)));
            float s = 1 + z * ((float)Qq1 + z * ((float)Qq2 + z * ((float)Qq3 + z * ((float)Qq4 + z * (float)Qq5))));
            return x + x * (r / s);
        }
        if (a < 1.25f)
        {
            float s = a - 1;
            float p = (float)Pa0 + s * ((float)Pa1 + s * ((float)Pa2 + s * ((float)Pa3 + s * ((float)Pa4 + s * ((float)Pa5 + s * (float)Pa6)))));
            float q = 1 + s * ((float)Qa1 + s * ((float)Qa2 + s * ((float)Qa3 + s * ((float)Qa4 + s * ((float)Qa5 + s * (float)Qa6)))));
            y = (float)Erx + p / q;
        }
        else if (a >= 6) y = 1;
        else
        {
            float s = 1 / (a * a), r, t;
            if (BitConverter.SingleToInt32Bits(a) < 0x4036DB6E)
            {
                r = (float)Ra0 + s * ((float)Ra1 + s * ((float)Ra2 + s * ((float)Ra3 + s * ((float)Ra4 + s * ((float)Ra5 + s * ((float)Ra6 + s * (float)Ra7))))));
                t = 1 + s * ((float)Sa1 + s * ((float)Sa2 + s * ((float)Sa3 + s * ((float)Sa4 + s * ((float)Sa5 + s * ((float)Sa6 + s * ((float)Sa7 + s * (float)Sa8)))))));
            }
            else
            {
                r = (float)Rb0 + s * ((float)Rb1 + s * ((float)Rb2 + s * ((float)Rb3 + s * ((float)Rb4 + s * ((float)Rb5 + s * (float)Rb6)))));
                t = 1 + s * ((float)Sb1 + s * ((float)Sb2 + s * ((float)Sb3 + s * ((float)Sb4 + s * ((float)Sb5 + s * ((float)Sb6 + s * (float)Sb7))))));
            }
            float z = BitConverter.Int32BitsToSingle((int)(BitConverter.SingleToInt32Bits(a) & 0xfffff000));
            y = 1 - MathF.Exp(-z * z - 0.5625f) * MathF.Exp((z - a) * (z + a) + r / t) / a;
        }
        return x >= 0 ? y : -y;
    }
}
