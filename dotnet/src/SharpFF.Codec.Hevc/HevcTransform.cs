// Port of the transforms in libavcodec/hevc/dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Hevc;

/// <summary>Inverse transforms on 16 bit coefficients; the bit depth only selects the shift of the second pass.</summary>
internal static partial class HevcTransform
{
    /// <summary>transform_rdpcm.</summary>
    public static void Rdpcm(short[] c, int log2, bool vertical)
    {
        int size = 1 << log2, n = size * size;
        if (vertical)
            for (int i = size; i < n; i++) c[i] += c[i - size];
        else
            for (int y = 0; y < n; y += size)
                for (int x = 1; x < size; x++) c[y + x] += c[y + x - 1];
    }

    /// <summary>dequant: the scaling of transform skip blocks.</summary>
    public static void Dequant(short[] c, int log2, int depth)
    {
        int shift = 15 - depth - log2;
        var s = c.AsSpan(0, 1 << (2 * log2));
        if (shift > 0)
        {
            int offset = 1 << (shift - 1);
            foreach (ref short v in s) v = (short)((v + offset) >> shift);
        }
        else if (shift < 0)
            foreach (ref short v in s) v = (short)(v << -shift);
    }

    private static short Clip(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    /// <summary>transform_4x4_luma: the DST of 4x4 intra luma blocks.</summary>
    public static void Dst4(short[] c, int depth)
    {
        if (Ssse3.IsSupported)
        {
            Dst4Sse(c, depth);
            return;
        }
        var s = c.AsSpan(0, 16);
        Dst4Pass(s, 4, 1, 7);
        Dst4Pass(s, 1, 4, 20 - depth);
    }

    private static void Dst4Pass(Span<short> c, int step, int next, int shift)
    {
        int add = 1 << (shift - 1);
        for (int i = 0, p = 0; i < 4; i++, p += next)
        {
            int s0 = c[p], s1 = c[p + step], s2 = c[p + 2 * step], s3 = c[p + 3 * step];
            int c0 = s0 + s2, c1 = s2 + s3, c2 = s0 - s3, c3 = 74 * s1;
            c[p + 2 * step] = Clip((74 * (s0 - s2 + s3) + add) >> shift);
            c[p] = Clip((29 * c0 + 55 * c1 + c3 + add) >> shift);
            c[p + step] = Clip((55 * c2 - 29 * c1 + c3 + add) >> shift);
            c[p + 3 * step] = Clip((55 * c0 + 29 * c2 - c3 + add) >> shift);
        }
    }

    /// <summary>idct_NxN_dc.</summary>
    public static void IdctDc(short[] c, int log2, int depth)
    {
        int shift = 14 - depth;
        c.AsSpan(0, 1 << (2 * log2)).Fill((short)((((c[0] + 1) >> 1) + (1 << (shift - 1))) >> shift));
    }

    /// <summary>idct_NxN: all coefficients are at positions x + y &lt; <paramref name="colLimit"/> + 4, x &lt; colLimit.</summary>
    public static void Idct(short[] c, int log2, int colLimit, int depth)
    {
        if (!Avx2.IsSupported) IdctScalar(c, log2, colLimit, depth);
        else if (log2 == 2) Idct4Sse(c, depth);
        else if (log2 == 3) Idct8Avx2(c, depth);
        else IdctLarge(c, log2, colLimit, depth);
    }

    /// <summary>Matrix form of the partial butterflies.</summary>
    internal static void IdctScalar(short[] c, int log2, int colLimit, int depth)
    {
        int size = 1 << log2, limit = Math.Min(colLimit, size), limit2 = Math.Min(colLimit + 4, size), row = 32 >> log2;
        Span<int> t = stackalloc int[32];
        var m = HevcTables.Transform;
        for (int x = 0; x < limit; x++)
        {
            for (int y = 0; y < size; y++)
            {
                int sum = 64;
                for (int k = 0; k < limit2; k++) sum += m[k * row * 32 + y] * c[k * size + x];
                t[y] = sum >> 7;
            }
            for (int y = 0; y < size; y++) c[y * size + x] = Clip(t[y]);
        }
        int shift = 20 - depth, add = 1 << (shift - 1);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int sum = add;
                for (int k = 0; k < limit; k++) sum += m[k * row * 32 + x] * c[y * size + k];
                t[x] = sum >> shift;
            }
            for (int x = 0; x < size; x++) c[y * size + x] = Clip(t[x]);
        }
    }
}
