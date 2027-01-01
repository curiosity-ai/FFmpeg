// Port of libavcodec/faanidct.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Dsp;

/// <summary>The floating point IDCT of <c>-idct faani</c>; coefficients are in natural order.</summary>
internal static class FaanIdct
{
    private const double B0 = 1.0, B1 = 1.3870398453221474618216, B2 = 1.3065629648763765278566, B3 = 1.1758756024193587169745, B4 = 1.0,
        B5 = 0.7856949583871021812779, B6 = 0.5411961001461969843997, B7 = 0.2758993793829430123360, A4 = 0.70710678118654752438, A2 = 0.92387953251128675613;

    private static readonly float[] s_prescale = MakePrescale();

    private static float[] MakePrescale()
    {
        ReadOnlySpan<double> b = [B0, B1, B2, B3, B4, B5, B6, B7];
        var t = new float[64];
        for (int i = 0; i < 64; i++) t[i] = (float)(b[i >> 3] * b[i & 7] / 8);
        return t;
    }

    /// <summary>One direction; the constants are double as in C, the variables float.</summary>
    private static void Pass(Span<float> temp, int x, int y)
    {
        for (int i = 0; i < y * 8; i += y)
        {
            float s17 = temp[1 * x + i] + temp[7 * x + i], d17 = temp[1 * x + i] - temp[7 * x + i];
            float s53 = temp[5 * x + i] + temp[3 * x + i], d53 = temp[5 * x + i] - temp[3 * x + i];
            float od07 = s17 + s53, od25 = (float)((s17 - s53) * (2 * A4));
            float od34 = (float)(d17 * (2 * (B6 - A2)) - d53 * (2 * A2)), od16 = (float)(d53 * (2 * (A2 - B2)) + d17 * (2 * A2));
            od16 -= od07;
            od25 -= od16;
            od34 += od25;
            float s26 = temp[2 * x + i] + temp[6 * x + i], d26 = temp[2 * x + i] - temp[6 * x + i];
            d26 = (float)(d26 * (2 * A4));
            d26 -= s26;
            float s04 = temp[0 * x + i] + temp[4 * x + i], d04 = temp[0 * x + i] - temp[4 * x + i];
            float os07 = s04 + s26, os34 = s04 - s26, os16 = d04 + d26, os25 = d04 - d26;
            temp[0 * x + i] = os07 + od07;
            temp[7 * x + i] = os07 - od07;
            temp[1 * x + i] = os16 + od16;
            temp[6 * x + i] = os16 - od16;
            temp[2 * x + i] = os25 + od25;
            temp[5 * x + i] = os25 - od25;
            temp[3 * x + i] = os34 - od34;
            temp[4 * x + i] = os34 + od34;
        }
    }

    private static void Run(ReadOnlySpan<short> block, Span<float> temp)
    {
        block = block[..64];
        var scale = s_prescale.AsSpan(0, 64);
        for (int i = 0; i < 64; i++) temp[i] = block[i] * scale[i];
        Pass(temp, 1, 8);
        Pass(temp, 8, 1);
    }

    /// <summary>lrintf.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round(float v) => (int)MathF.Round(v);

    public static void Transform(Span<short> block)
    {
        Span<float> t = stackalloc float[64];
        Run(block, t);
        for (int i = 0; i < 64; i++) block[i] = (short)Round(t[i]);
    }

    public static void Put(ReadOnlySpan<short> block, Span<byte> dst, int stride)
    {
        Span<float> t = stackalloc float[64];
        Run(block, t);
        for (int y = 0; y < 8; y++)
        {
            var d = dst.Slice(y * stride, 8);
            for (int x = 0; x < 8; x++) d[x] = MathUtil.ClipUInt8(Round(t[8 * y + x]));
        }
    }

    public static void Add(ReadOnlySpan<short> block, Span<byte> dst, int stride)
    {
        Span<float> t = stackalloc float[64];
        Run(block, t);
        for (int y = 0; y < 8; y++)
        {
            var d = dst.Slice(y * stride, 8);
            for (int x = 0; x < 8; x++) d[x] = MathUtil.ClipUInt8(d[x] + Round(t[8 * y + x]));
        }
    }
}
