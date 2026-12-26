// Port of the encoder functions of libavcodec/ac3dsp.c and x86/ac3dsp.asm (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Ac3;

internal static class Ac3EncDsp
{
    public static ReadOnlySpan<byte> BapBits => [0, 0, 0, 3, 0, 4, 5, 6, 7, 8, 9, 10, 11, 12, 14, 16];

    /// <summary>ac3_exponent_min: exp[0..256] = minimum over the block and the reuse blocks after it.</summary>
    public static void ExponentMin(Span<byte> exp, int reuseBlocks)
    {
        if (reuseBlocks == 0) return;
        for (int i = 0; i < 256; i += 32)
        {
            var m = Vector256.Create(exp.Slice(i, 32));
            for (int b = 1; b <= reuseBlocks; b++) m = Vector256.Min(m, Vector256.Create(exp.Slice(i + b * 256, 32)));
            m.CopyTo(exp.Slice(i, 32));
        }
    }

    /// <summary>float_to_fixed24; the length is a multiple of 8.</summary>
    public static void FloatToFixed24(Span<int> dst, ReadOnlySpan<float> src)
    {
        dst = dst[..src.Length];
        for (int i = 0; i + 8 <= src.Length; i += 8)
        {
            var v = Vector256.Create(src.Slice(i, 8)) * 16777216f;
            (Avx.IsSupported ? Avx.ConvertToVector256Int32(v) : Vector256.ConvertToInt32(Vector256.Round(v))).CopyTo(dst.Slice(i, 8));
        }
    }

    /// <summary>
    /// ac3_extract_exponents; the length is a multiple of 16. As in the assembly, values of 2^24 and more give 0
    /// (the C version wraps to 255).
    /// </summary>
    public static void ExtractExponents(Span<byte> exp, ReadOnlySpan<int> coef)
    {
        exp = exp[..coef.Length];
        for (int i = 0; i + 16 <= coef.Length; i += 16)
        {
            var a = Exponent(Vector256.Create(coef.Slice(i, 8)));
            var b = Exponent(Vector256.Create(coef.Slice(i + 8, 8)));
            var w = Vector256.Narrow(a, b); // 0..24
            Vector128.Narrow(w.GetLower(), w.GetUpper()).AsByte().CopyTo(exp.Slice(i, 16));
        }

        static Vector256<int> Exponent(Vector256<int> v)
        {
            var f = Vector256.ConvertToSingle(Vector256.Abs(v) << 1 | Vector256<int>.One);
            return Vector256.Max(Vector256.Create(151) - (f.AsInt32() >>> 23), Vector256<int>.Zero);
        }
    }

    /// <summary>mecc.sad[0] on 16 lines of 16 bytes.</summary>
    public static int Sad256(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        a = a[..256];
        b = b[..256];
        if (Avx2.IsSupported)
        {
            var s = Vector256<ulong>.Zero;
            for (int i = 0; i < 256; i += 32)
                s += Avx2.SumAbsoluteDifferences(Vector256.Create(a.Slice(i, 32)), Vector256.Create(b.Slice(i, 32))).AsUInt64();
            return (int)Vector256.Sum(s);
        }
        int sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum;
    }

    /// <summary>ac3_sum_square_butterfly_float: energies of l, r, l + r and l - r, added in the order of the C loop.</summary>
    public static Vector128<float> SumSquareButterfly(ReadOnlySpan<float> l, ReadOnlySpan<float> r)
    {
        r = r[..l.Length];
        var sum = Vector128<float>.Zero;
        for (int i = 0; i < l.Length; i++)
        {
            float a = l[i], b = r[i];
            var v = Vector128.Create(a, b, a + b, a - b);
            sum += v * v;
        }
        return sum;
    }

    /// <summary>ac3_update_bap_counts.</summary>
    public static void UpdateBapCounts(Span<ushort> counts, ReadOnlySpan<byte> bap)
    {
        counts = counts[..16];
        foreach (byte b in bap) counts[b & 15]++;
    }

    /// <summary>ac3_compute_mantissa_size.</summary>
    public static int MantissaSize(ReadOnlySpan<ushort> counts)
    {
        int bits = 0;
        var table = BapBits;
        for (; counts.Length >= 16; counts = counts[16..])
        {
            bits += counts[1] / 3 * 5 + (counts[2] / 3 + (counts[4] >> 1)) * 7 + counts[3] * 3;
            for (int bap = 5; bap < 16; bap++) bits += counts[bap] * table[bap];
        }
        return bits;
    }
}
