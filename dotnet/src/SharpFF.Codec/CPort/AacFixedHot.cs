// Port of loops of libavcodec/sbrdsp_fixed.c and sbrdsp_template.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.CPort;

internal partial class AacFixed
{
    public void sbr_sum64x5_c(PS32 z)
    {
        for (int k = 0; k < 64; k += 8) Store(z, k, Load(z, k) + Load(z, k + 64) + Load(z, k + 128) + Load(z, k + 192) + Load(z, k + 256));
    }

    public void sbr_qmf_deint_bfly_c(PS32 v, PS32 src0, PS32 src1)
    {
        var round = Vector256.Create(16);
        for (int i = 0; i < 64; i += 8)
        {
            var a = Load(src0, i) + round;
            var b = Vector256.Shuffle(Load(src1, 56 - i), Reversed);
            Store(v, i, a - b >> 5);
            Store(v, 120 - i, Vector256.Shuffle(a + b >> 5, Reversed));
        }
    }

    public void sbr_hf_gen_c(PS32 high, PS32 low, PS32 alpha0, PS32 alpha1, int bw, int start, int end)
    {
        static int Scale(int a, int b) => (int)((long)a * b + 0x40000000 >> 31);
        int c2 = Scale(alpha0[0], bw), c3 = Scale(alpha0[1], bw);
        bw = Scale(bw, bw);
        int c0 = Scale(alpha1[0], bw), c1 = Scale(alpha1[1], bw), i = start;
        Vector256<int> v0 = Vector256.Create(c0), v1 = Vector256.Create(c1), v2 = Vector256.Create(c2), v3 = Vector256.Create(c3);
        var round = Vector256.Create(0x10000000L);
        for (; i <= end - 4; i += 4)
        {   // the real parts are in the even lanes
            Vector256<int> x0 = Load(low, 2 * i), x1 = Load(low, 2 * i - 2), x2 = Load(low, 2 * i - 4), i1 = Odd(x1), i2 = Odd(x2);
            var re = (x0.AsInt64() << 32 >> 3) + MulEven(x2, v0) - MulEven(i2, v1) + MulEven(x1, v2) - MulEven(i1, v3) + round;
            var im = (x0.AsInt64() >> 32 << 29) + MulEven(i2, v0) + MulEven(x2, v1) + MulEven(i1, v2) + MulEven(x1, v3) + round;
            Store(high, 2 * i, ((re >>> 29) & Vector256.Create(0xffffffffL) | im << 3 & Vector256.Create(unchecked((long)0xffffffff00000000))).AsInt32());
        }
        for (; i < end; i++)
        {
            int r1 = low[2 * i - 2], i1 = low[2 * i - 1], r2 = low[2 * i - 4], i2 = low[2 * i - 3];
            high[2 * i] = (int)(low[2 * i] * 0x20000000L + (long)r2 * c0 - (long)i2 * c1 + (long)r1 * c2 - (long)i1 * c3 + 0x10000000 >> 29);
            high[2 * i + 1] = (int)(low[2 * i + 1] * 0x20000000L + (long)i2 * c0 + (long)r2 * c1 + (long)i1 * c2 + (long)r1 * c3 + 0x10000000 >> 29);
        }
    }

    public void autocorrelate(PS32 x, SPtr<SoftFloat> phi, int lag)
    {
        // sums over x[i] and the conjugate of x[i + lag], i = 1..37
        Vector256<long> re = default, im = default;
        for (int i = 1; i < 37; i += 4)
        {
            Vector256<int> a = Load(x, 2 * i), b = Load(x, 2 * (i + lag)), ai = Odd(a), bi = Odd(b);
            re += MulEven(a, b) + MulEven(ai, bi);
            im += MulEven(a, bi) - MulEven(ai, b);
        }
        long r = Vector256.Sum(re) + Re(37), m = Vector256.Sum(im) + Im(37);
        if (lag == 0)
        {
            phi[2 * 4 + 2] = autocorr_calc(r + Re(0));
            phi[4] = autocorr_calc(r + Re(38));
            return;
        }
        phi[(2 - lag) * 4 + 2] = autocorr_calc(r + Re(0));
        phi[(2 - lag) * 4 + 3] = autocorr_calc(m + Im(0));
        if (lag != 1) return;
        phi[0] = autocorr_calc(r + Re(38));
        phi[1] = autocorr_calc(m + Im(38));

        long Re(int i) => (long)x[2 * i] * x[2 * (i + lag)] + (long)x[2 * i + 1] * x[2 * (i + lag) + 1];
        long Im(int i) => (long)x[2 * i] * x[2 * (i + lag) + 1] - (long)x[2 * i + 1] * x[2 * (i + lag)];
    }
}
