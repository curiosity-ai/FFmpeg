// Port of loops of libavcodec/ac3dsp.c and libavutil/fixed_dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Ac3;
using FFmpeg.Util;

namespace FFmpeg.Codec.CPort;

internal partial class Ac3Base
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static Vector256<int> Load(PS32 p, int i) => Vector256.Create((ReadOnlySpan<byte>)p.A.AsSpan(p.O + 4 * i, 32)).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static void Store(PS32 p, int i, Vector256<int> v) => v.AsByte().CopyTo(p.A.AsSpan(p.O + 4 * i, 32));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static Vector256<int> Odd(Vector256<int> v) => (v.AsUInt64() >>> 32).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static Vector256<long> MulEven(Vector256<int> a, Vector256<int> b) =>
        Avx2.IsSupported ? Avx2.Multiply(a, b) : (a.AsInt64() << 32 >> 32) * (b.AsInt64() << 32 >> 32);
    /// <summary>Low halves of (x + 2^30) >> 31, from the products of the even and the odd lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected static Vector256<int> Round31(Vector256<long> even, Vector256<long> odd)
    {
        var r = Vector256.Create(0x40000000L);
        return ((even + r).AsUInt64() >>> 31 & Vector256.Create(0xffffffffUL) | (odd + r).AsUInt64() << 1 & Vector256.Create(0xffffffff00000000)).AsInt32();
    }
    private protected static Vector256<int> Reversed => Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);

    public void vector_fmul_add_c(PS32 dst, PS32 src0, PS32 src1, PS32 src2, int len)
    {
        int i = 0;
        for (; i <= len - 8; i += 8)
        {
            Vector256<int> a = Load(src0, i), b = Load(src1, i);
            Store(dst, i, Load(src2, i) + Round31(MulEven(a, b), MulEven(Odd(a), Odd(b))));
        }
        for (; i < len; i++) dst[i] = src2[i] + (int)((long)src0[i] * src1[i] + 0x40000000 >> 31);
    }

    /// <summary>The length is a multiple of 8, as for the callers of the C function.</summary>
    public void vector_fmul_c(PS32 dst, PS32 src0, PS32 src1, int len)
    {
        for (int i = 0; i < len; i += 8)
        {
            Vector256<int> a = Load(src0, i), b = Load(src1, i);
            Store(dst, i, Round31(MulEven(a, b), MulEven(Odd(a), Odd(b))));
        }
    }

    public void vector_fmul_reverse_c(PS32 dst, PS32 src0, PS32 src1, int len)
    {
        var rev = Reversed;
        for (int i = 0; i < len; i += 8)
        {
            Vector256<int> a = Load(src0, i), b = Vector256.Shuffle(Load(src1, len - 8 - i), rev);
            Store(dst, i, Round31(MulEven(a, b), MulEven(Odd(a), Odd(b))));
        }
    }

    public void ac3_exponent_min_c(PU8 exp, int num_reuse_blocks, int nb_coefs) => Ac3EncDsp.ExponentMin(exp.Bytes(256 * (num_reuse_blocks + 1)), num_reuse_blocks);

    /// <summary>As the assembly: whole groups of 16.</summary>
    public void ac3_extract_exponents_c(PU8 exp, PS32 coef, int nb_coefs)
    {
        Span<int> c = stackalloc int[256];
        while (nb_coefs > 0)
        {
            int n = Math.Min(nb_coefs, 256);
            Bytes.Read(coef.A.AsSpan(coef.O, 4 * n), c[..n]);
            Ac3EncDsp.ExtractExponents(exp.Bytes(n), c[..n]);
            (exp, coef, nb_coefs) = (exp + n, coef + n, nb_coefs - n);
        }
    }

    public void ac3_bit_alloc_calc_bap_c(PS16 mask, PS16 psd, int start, int end, int snr_offset, int floor, PU8 bap_tab, PU8 bap)
    {
        if (snr_offset == -960) { memset(bap, 0, 256); return; }
        if (start >= end) return;
        ReadOnlySpan<byte> tab = bap_tab.Bytes(64);
        var b = bap.Bytes(end);
        ReadOnlySpan<byte> p = psd.A.AsSpan(psd.O, 2 * end);
        int bin = start, band = start < 28 ? start : ff_ac3_bin_to_band_tab[start];
        do
        {
            int t = (Math.Max(mask[band] - snr_offset - floor, 0) & 0x1FE0) + floor, stop = Math.Min(ff_ac3_band_start_tab[++band], end);
            var d = b[bin..stop];
            var q = p[(2 * bin)..(2 * stop)];
            for (int i = 0; i < d.Length; i++) d[i] = tab[Math.Clamp((BinaryPrimitives.ReadInt16LittleEndian(q[(2 * i)..]) - t) >> 5, 0, 63) & 63];
            bin = stop;
        } while (bin < end);
    }
}
