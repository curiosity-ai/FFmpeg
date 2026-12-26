// Port of loops of libavcodec/ac3dsp.c and libavutil/fixed_dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Ac3;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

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
        // The threshold of each coefficient. Every band of more than one writes 32 values: the next one corrects those behind it.
        Span<short> thresholds = stackalloc short[256 + 32];
        int bin = start, band = start < 28 ? start : ff_ac3_bin_to_band_tab[start];
        do
        {
            short t = (short)((Math.Max(mask[band] - snr_offset - floor, 0) & 0x1FE0) + floor);
            if (band < 28) thresholds[bin] = t;
            else
            {
                Vector256.Create(t).CopyTo(thresholds.Slice(bin, 16));
                Vector256.Create(t).CopyTo(thresholds.Slice(bin + 16, 16));
            }
            bin = ff_ac3_band_start_tab[++band];
        } while (bin < end);

        Vector128<byte> tab0 = Vector128.Create(tab), tab1 = Vector128.Create(tab[16..]), tab2 = Vector128.Create(tab[32..]), tab3 = Vector128.Create(tab[48..]);
        for (bin = start; bin <= end - 16; bin += 16)
        {
            var v = Vector256.SubtractSaturate(Shorts.Load(p, bin), Vector256.Create((ReadOnlySpan<short>)thresholds.Slice(bin, 16))) >> 5;
            v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)63));
            var i = Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte();
            // Numbers from 16 on give 0
            var sixteen = Vector128.Create((byte)16);
            var r = Vector128.Shuffle(tab0, i);
            i -= sixteen;
            r |= Vector128.Shuffle(tab1, i);
            i -= sixteen;
            r |= Vector128.Shuffle(tab2, i);
            (r | Vector128.Shuffle(tab3, i - sixteen)).CopyTo(b.Slice(bin, 16));
        }
        for (; bin < end; bin++) b[bin] = tab[Math.Clamp(p.S(bin) - thresholds[bin] >> 5, 0, 63) & 63];
    }

    /// <summary>Counts with a comparison for each value: a table of counters waits for itself when a value repeats.</summary>
    public void ac3_update_bap_counts_c(PU16 mant_cnt, PU8 bap, int len)
    {
        if (len <= 0) return;
        ReadOnlySpan<byte> b = bap.Bytes(len);
        if (len < 32)
        {
            foreach (byte v in b) mant_cnt[v]++;
            return;
        }
        int whole = len / 32, rest = len & 31;
        for (int value = 0; value < 16; value++)
        {
            var wanted = Vector256.Create((byte)value);
            int count = 0;
            for (int i = 0; i < whole; i++) count += System.Numerics.BitOperations.PopCount(Vector256.Equals(Vector256.Create(b.Slice(32 * i, 32)), wanted).ExtractMostSignificantBits());
            // The last 32, without those that are in the groups above
            if (rest != 0) count += System.Numerics.BitOperations.PopCount(Vector256.Equals(Vector256.Create(b[^32..]), wanted).ExtractMostSignificantBits() >> 32 - rest);
            mant_cnt[value] += (ushort)count;
        }
    }

    public void ac3_sum_square_butterfly_int32_c(PS64 sum, PS32 coef0, PS32 coef1, int len)
    {
        Vector256<long> left = default, right = default, middle = default, side = default;
        int i = 0;
        for (; i <= len - 8; i += 8)
        {
            Vector256<int> l = Load(coef0, i), r = Load(coef1, i), m = l + r, d = l - r;
            left += MulEven(l, l) + MulEven(Odd(l), Odd(l));
            right += MulEven(r, r) + MulEven(Odd(r), Odd(r));
            middle += MulEven(m, m) + MulEven(Odd(m), Odd(m));
            side += MulEven(d, d) + MulEven(Odd(d), Odd(d));
        }
        long s0 = Vector256.Sum(left), s1 = Vector256.Sum(right), s2 = Vector256.Sum(middle), s3 = Vector256.Sum(side);
        for (; i < len; i++)
        {
            int l = coef0[i], r = coef1[i], m = l + r, d = l - r;
            (s0, s1, s2, s3) = (s0 + (long)l * l, s1 + (long)r * r, s2 + (long)m * m, s3 + (long)d * d);
        }
        (sum[0], sum[1], sum[2], sum[3]) = (s0, s1, s2, s3);
    }
}
