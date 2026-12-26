// Port of parts of LAME libmp3lame/util.c (LGPL-2.0-or-later; Copyright (c) 1999 Albert L Faber, 2000-2005 Alexander Leidinger).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Lame;

internal static class LameMath
{
    public const double Ln2 = 0.69314718055994530942, Ln10 = 2.30258509299404568402, Sqrt2 = 1.41421356237309504880;

    private static readonly float[] s_log = InitLog();

    private static float[] InitLog()
    {
        var t = new float[513];
        for (int j = 0; j <= 512; j++) t[j] = (float)(Math.Log(1.0f + j / 512f) / Math.Log(2.0f));
        return t;
    }

    /// <summary>Interpolated from a table: part of the format of the decisions, a better logarithm gives another stream.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FastLog2(float x)
    {
        int bits = BitConverter.SingleToInt32Bits(x);
        float exponent = (bits >> 23 & 0xFF) - 0x7f;
        float partial = (bits & 16383) * (1.0f / 16384);
        int i = (bits & 0x7fffff) >> 14;
        ReadOnlySpan<float> log = s_log;
        return exponent + (log[i] * (1.0f - partial) + log[i + 1] * partial);
    }

    /// <summary>Not rounded to float, as the macro in C.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double FastLog10(float x) => FastLog2(x) * (Ln2 / Ln10);

    public static float FrequencyToBark(float freq)
    {
        if (freq < 0) freq = 0;
        freq = (float)(freq * 0.001);
        return (float)(13.0 * Math.Atan(.76 * freq) + 3.5 * Math.Atan(freq * freq / (7.5 * 7.5)));
    }
}
