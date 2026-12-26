// SIMD version of the two-dimensional inverse transforms, port of libavcodec/vvc/itx_1d.c and itx_2d of intra.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.CPort;

namespace SharpFF.Codec.Vvc;

/// <summary>
/// The transforms are linear in 32 bit integers without intermediate rounding, so a matrix product gives the same result as the butterflies of
/// the C code. The matrices are read from the scalar functions. Input values have 16 bits (a transform range of 15).
/// </summary>
internal static class VvcItxSimd
{
    // [type][log2 size]: pairs of 16 bit factors. Row 2 * g holds the inputs 4g and 4g + 2, row 2 * g + 1 the inputs 4g + 1 and 4g + 3.
    private static readonly int[][][] s_pairs = Build();

    private static int[][][] Build()
    {
        var all = new int[3][][];
        for (int type = 0; type < 3; type++)
        {
            all[type] = new int[7][];
            for (int log2 = 2; log2 <= (type == Vvc.VVC_DCT2 ? 6 : 5); log2++)
            {
                int n = 1 << log2, inputs = Math.Min(n, type == Vvc.VVC_DCT2 ? 32 : 16);
                var m = new int[inputs * n];
                var unit = new int[64];
                for (int j = 0; j < inputs; j++)
                {
                    Array.Clear(unit);
                    unit[j] = 1;
                    Scalar(type, log2, unit.H(), (ulong)inputs);
                    unit.AsSpan(0, n).CopyTo(m.AsSpan(j * n));
                }
                var t = all[type][log2] = new int[inputs / 2 * n];
                for (int r = 0; r < inputs / 2; r++)
                    for (int i = 0, j = r / 2 * 4 + (r & 1); i < n; i++) t[r * n + i] = m[j * n + i] & 0xffff | m[(j + 2) * n + i] << 16;
            }
        }
        return all;
    }

    private static void Scalar(int type, int log2, HPtr<int> c, ulong nz)
    {
        switch (type * 8 + log2)
        {
            case Vvc.VVC_DCT2 * 8 + 2: Vvc.VvcInvDct2_4(c, 1, nz); break;
            case Vvc.VVC_DCT2 * 8 + 3: Vvc.VvcInvDct2_8(c, 1, nz); break;
            case Vvc.VVC_DCT2 * 8 + 4: Vvc.VvcInvDct2_16(c, 1, nz); break;
            case Vvc.VVC_DCT2 * 8 + 5: Vvc.VvcInvDct2_32(c, 1, nz); break;
            case Vvc.VVC_DCT2 * 8 + 6: Vvc.VvcInvDct2_64(c, 1, nz); break;
            case Vvc.VVC_DST7 * 8 + 2: Vvc.VvcInvDst7_4(c, 1, nz); break;
            case Vvc.VVC_DST7 * 8 + 3: Vvc.VvcInvDst7_8(c, 1, nz); break;
            case Vvc.VVC_DST7 * 8 + 4: Vvc.VvcInvDst7_16(c, 1, nz); break;
            case Vvc.VVC_DST7 * 8 + 5: Vvc.VvcInvDst7_32(c, 1, nz); break;
            case Vvc.VVC_DCT8 * 8 + 2: Vvc.VvcInvDct8_4(c, 1, nz); break;
            case Vvc.VVC_DCT8 * 8 + 3: Vvc.VvcInvDct8_8(c, 1, nz); break;
            case Vvc.VVC_DCT8 * 8 + 4: Vvc.VvcInvDct8_16(c, 1, nz); break;
            default: Vvc.VvcInvDct8_32(c, 1, nz); break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Load(int[] a, int o, bool four) => four ? Vector128.Create(a, o).ToVector256() : Vector256.Create(a, o);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(int[] a, int o, Vector256<int> v, bool four)
    {
        if (four) v.GetLower().CopyTo(a, o);
        else v.CopyTo(a, o);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul(Vector256<int> pair, Vector256<int> factors) => Avx2.MultiplyAddAdjacent(pair.AsInt16(), factors.AsInt16());

    /// <summary>Whether <see cref="Run"/> supports a block of this size.</summary>
    public static bool Supports(int w, int h, int range) => Avx2.IsSupported && range == 15 && w >= 4 && h >= 4;

    /// <summary>Transforms columns, then rows. Coefficients outside of the first nzw columns and nzh rows are 0.</summary>
    public static void Run(int[] a, int o, int log2W, int log2H, int trh, int trv, int nzw, int nzh, int shift)
    {
        int w = 1 << log2W, h = 1 << log2H, rows = nzh == 1 && trv == Vvc.VVC_DCT2 ? 1 : h;
        if (rows == 1) for (int x = 0; x < nzw; x++) a[o + x] = Math.Clamp(a[o + x] * 64 + 64 >> 7, short.MinValue, short.MaxValue);
        else Columns(a, o, w, h, nzw, s_pairs[trv][log2H], nzh + 3 >> 2, trv == Vvc.VVC_DCT2);

        if (nzw == 1 && trh == Vvc.VVC_DCT2)
        {
            for (int y = 0; y < rows; y++) a.AsSpan(o + y * w, w).Fill(a[o + y * w] * 64 + (1 << shift - 1) >> shift);
        }
        else Rows(a, o, w, rows, s_pairs[trh][log2W], nzw + 3 >> 2, trh == Vvc.VVC_DCT2 && w >= 16, shift);
        if (rows == 1) for (int y = 1; y < h; y++) a.AsSpan(o, w).CopyTo(a.AsSpan(o + y * w));
    }

    private static void Columns(int[] a, int o, int w, int h, int columns, int[] t, int groups, bool symmetric)
    {
        InlineArray8<Vector256<int>> evenBuf = default;
        Span<Vector256<int>> even = evenBuf;
        InlineArray8<Vector256<int>> oddBuf = default;
        Span<Vector256<int>> odd = oddBuf;
        even = even[..groups];
        odd = odd[..groups];
        Vector256<int> round = Vector256.Create(64), min = Vector256.Create((int)short.MinValue), max = Vector256.Create((int)short.MaxValue);
        bool four = w == 4;
        for (int x = 0; x < columns; x += 8, o += 8)
        {
            for (int g = 0, p = o; g < groups; g++, p += 4 * w)
            {
                even[g] = Avx2.Blend(Load(a, p, four).AsInt16(), (Load(a, p + 2 * w, four) << 16).AsInt16(), 0xaa).AsInt32();
                odd[g] = Avx2.Blend(Load(a, p + w, four).AsInt16(), (Load(a, p + 3 * w, four) << 16).AsInt16(), 0xaa).AsInt32();
            }
            for (int i = 0, n = symmetric ? h >> 1 : h; i < n; i++)
            {
                Vector256<int> e = round, d = Vector256<int>.Zero;
                for (int g = 0, k = i; g < even.Length; g++, k += 2 * h)
                {
                    e += Mul(even[g], Vector256.Create(t[k]));
                    d += Mul(odd[g], Vector256.Create(t[k + h]));
                }
                Store(a, o + i * w, Vector256.Min(Vector256.Max((e + d) >> 7, min), max), four);
                if (symmetric) Store(a, o + (h - 1 - i) * w, Vector256.Min(Vector256.Max((e - d) >> 7, min), max), four);
            }
        }
    }

    private static void Rows(int[] a, int o, int w, int rows, int[] t, int groups, bool symmetric, int shift)
    {
        InlineArray16<int> pairsBuf = default;
        Span<int> pairs = pairsBuf;
        pairs = pairs[..(2 * groups)];
        var round = Vector256.Create(1 << shift - 1);
        var reverse = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        bool four = w == 4;
        for (int y = 0; y < rows; y++, o += w)
        {
            var row = a.AsSpan(o, 4 * groups);
            for (int g = 0; g < pairs.Length; g += 2)
            {
                var c = row.Slice(2 * g, 4);
                pairs[g] = c[0] & 0xffff | c[2] << 16;
                pairs[g + 1] = c[1] & 0xffff | c[3] << 16;
            }
            for (int i = 0, n = symmetric ? w >> 1 : w; i < n; i += 8)
            {
                Vector256<int> e = round, d = Vector256<int>.Zero;
                for (int g = 0, k = i; g + 1 < pairs.Length; g += 2, k += 2 * w)
                {
                    e += Mul(Vector256.Create(pairs[g]), Load(t, k, four));
                    d += Mul(Vector256.Create(pairs[g + 1]), Load(t, k + w, four));
                }
                Store(a, o + i, Vector256.ShiftRightArithmetic(e + d, shift), four);
                if (symmetric) Store(a, o + w - 8 - i, Avx2.PermuteVar8x32(Vector256.ShiftRightArithmetic(e - d, shift), reverse), four);
            }
        }
    }
}
