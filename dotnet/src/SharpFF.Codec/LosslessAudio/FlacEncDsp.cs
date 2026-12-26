// Port of libavcodec/flacencdsp.c, the encoder half of flacdsp_lpc_template.c and the sample loops of flacenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.LosslessAudio;

internal static class FlacEncDsp
{
    public static void Deinterleave16(ReadOnlySpan<byte> src, Span<int> l, Span<int> r)
    {
        r = r[..l.Length];
        while (l.Length >= 8)
        {
            var v = Vector256.Create(src[..32]).AsInt32();
            ((v << 16) >> 16).CopyTo(l);
            (v >> 16).CopyTo(r);
            src = src[32..];
            l = l[8..];
            r = r[8..];
        }
        for (int i = 0; i < l.Length; i++)
        {
            int v = BinaryPrimitives.ReadInt32LittleEndian(src[(4 * i)..]);
            (l[i], r[i]) = ((short)v, v >> 16);
        }
    }

    public static void Deinterleave32(ReadOnlySpan<byte> src, Span<int> l, Span<int> r, int shift)
    {
        r = r[..l.Length];
        for (int i = 0; i < l.Length; i++)
        {
            long v = BinaryPrimitives.ReadInt64LittleEndian(src[(8 * i)..]);
            (l[i], r[i]) = ((int)v >> shift, (int)(v >> 32) >> shift);
        }
    }

    public static void MidSide(Span<int> l, Span<int> r)
    {
        r = r[..l.Length];
        while (l.Length >= 8)
        {
            Vector256<int> a = Vector256.Create<int>(l), b = Vector256.Create<int>(r);
            ((a + b) >> 1).CopyTo(l);
            (a - b).CopyTo(r);
            l = l[8..];
            r = r[8..];
        }
        for (int i = 0; i < l.Length; i++) (l[i], r[i]) = ((l[i] + r[i]) >> 1, l[i] - r[i]);
    }

    /// <summary>dst = a - b; dst may be a or b.</summary>
    public static void Difference(ReadOnlySpan<int> a, ReadOnlySpan<int> b, Span<int> dst)
    {
        b = b[..a.Length];
        dst = dst[..a.Length];
        while (a.Length >= 8)
        {
            (Vector256.Create(a) - Vector256.Create(b)).CopyTo(dst);
            a = a[8..];
            b = b[8..];
            dst = dst[8..];
        }
        for (int i = 0; i < a.Length; i++) dst[i] = a[i] - b[i];
    }

    /// <summary>First half of estimate_stereo_mode: sums of absolute second order residuals of left, right, mid and side.</summary>
    public static void StereoSums(ReadOnlySpan<int> l, ReadOnlySpan<int> r, Span<ulong> sum, bool wide)
    {
        ulong s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        r = r[..l.Length];
        int i = 2;
        if (!wide)
        {
            Vector256<ulong> v0 = default, v1 = default, v2 = default, v3 = default;
            for (; i <= l.Length - 8; i += 8)
            {
                ReadOnlySpan<int> a = l.Slice(i - 2, 10), b = r.Slice(i - 2, 10);
                var lt = Vector256.Create(a.Slice(2, 8)) - (Vector256.Create(a.Slice(1, 8)) << 1) + Vector256.Create(a[..8]);
                var rt = Vector256.Create(b.Slice(2, 8)) - (Vector256.Create(b.Slice(1, 8)) << 1) + Vector256.Create(b[..8]);
                Add(ref v2, Vector256.Abs((lt + rt) >> 1));
                Add(ref v3, Vector256.Abs(lt - rt));
                Add(ref v0, Vector256.Abs(lt));
                Add(ref v1, Vector256.Abs(rt));
            }
            (s0, s1, s2, s3) = (Vector256.Sum(v0), Vector256.Sum(v1), Vector256.Sum(v2), Vector256.Sum(v3));
        }
        for (; i < l.Length; i++)
        {
            long lt = (long)l[i] - 2L * l[i - 1] + l[i - 2], rt = (long)r[i] - 2L * r[i - 1] + r[i - 2];
            s2 += (ulong)Math.Abs((lt + rt) >> 1);
            s3 += (ulong)Math.Abs(lt - rt);
            s0 += (ulong)Math.Abs(lt);
            s1 += (ulong)Math.Abs(rt);
        }
        (sum[0], sum[1], sum[2], sum[3]) = (s0, s1, s2, s3);
    }

    /// <summary>Adds the eight unsigned 32-bit lanes of v to the 64-bit lanes of acc.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(ref Vector256<ulong> acc, Vector256<int> v)
    {
        var u = v.AsUInt64();
        acc += (u & Vector256.Create(0xFFFFFFFFUL)) + (u >>> 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ZigZag(Vector256<int> v) => (v << 1) ^ (v >> 31);

    /// <summary>Sum of the zigzag-mapped residuals.</summary>
    public static ulong ZigZagSum(ReadOnlySpan<int> res) => ShiftedSum(res, 0);

    /// <summary>rice_count_exact.</summary>
    public static ulong RiceCountExact(ReadOnlySpan<int> res, int k) => ShiftedSum(res, k) + (ulong)((long)res.Length * (k + 1));

    private static ulong ShiftedSum(ReadOnlySpan<int> res, int k)
    {
        Vector256<ulong> a = default, b = default;
        while (res.Length >= 16)
        {
            Add(ref a, ZigZag(Vector256.Create(res)) >>> k);
            Add(ref b, ZigZag(Vector256.Create(res.Slice(8, 8))) >>> k);
            res = res[16..];
        }
        if (res.Length >= 8)
        {
            Add(ref a, ZigZag(Vector256.Create(res)) >>> k);
            res = res[8..];
        }
        ulong sum = Vector256.Sum(a + b);
        foreach (int v in res) sum += (uint)(v << 1 ^ v >> 31) >> k;
        return sum;
    }

    /// <summary>flac_lpc_encode_c_16: 32-bit wrapping sums. coefs[0] belongs to the newest sample.</summary>
    public static void LpcEncode16(Span<int> res, ReadOnlySpan<int> smp, ReadOnlySpan<int> coefs, int shift)
    {
        int order = coefs.Length, i = order;
        res = res[..smp.Length];
        smp[..order].CopyTo(res);
        for (; i <= smp.Length - 16; i += 16)
        {
            // h[k .. k + 15] are the samples coefs[order - 1 - k] applies to
            var h = smp.Slice(i - order, order + 16);
            Vector256<int> p0 = default, p1 = default;
            foreach (int cf in coefs)
            {
                var c = Vector256.Create(cf);
                h = h[..^1];
                var w = h[^16..];
                p0 += c * Vector256.Create(w);
                p1 += c * Vector256.Create(w.Slice(8, 8));
            }
            var s = smp.Slice(i, 16);
            var d = res.Slice(i, 16);
            (Vector256.Create(s) - (p0 >> shift)).CopyTo(d);
            (Vector256.Create(s.Slice(8, 8)) - (p1 >> shift)).CopyTo(d.Slice(8, 8));
        }
        for (; i < smp.Length; i++)
        {
            var h = smp.Slice(i - order, order);
            int p = 0;
            for (int j = 0; j < coefs.Length; j++) p += coefs[j] * h[^(j + 1)];
            res[i] = smp[i] - (p >> shift);
        }
    }

    /// <summary>flac_lpc_encode_c_32 for predictions known to fit 32 bits, so clipping and the sign of the 64-bit shift do not matter.</summary>
    public static void LpcEncode32(Span<int> res, ReadOnlySpan<int> smp, ReadOnlySpan<int> coefs, int shift)
    {
        int order = coefs.Length, i = order;
        res = res[..smp.Length];
        smp[..order].CopyTo(res);
        var low = Vector256.Create(0xFFFFFFFFL);
        for (; i <= smp.Length - 8; i += 8)
        {
            var h = smp.Slice(i - order, order + 8);
            Vector256<long> even = default, odd = default;
            foreach (int cf in coefs)
            {
                var c = Vector256.Create(cf);
                h = h[..^1];
                var x = Vector256.Create(h[^8..]);
                even += MulEven(x, c);
                odd += MulEven((x.AsInt64() >>> 32).AsInt32(), c);
            }
            var p = (even >>> shift) & low | (odd >>> shift) << 32;
            (Vector256.Create(smp.Slice(i, 8)) - p.AsInt32()).CopyTo(res.Slice(i, 8));
        }
        for (; i < smp.Length; i++)
        {
            var h = smp.Slice(i - order, order);
            long p = 0;
            for (int j = 0; j < coefs.Length; j++) p += (long)coefs[j] * h[^(j + 1)];
            res[i] = smp[i] - (int)(p >> shift);
        }
    }

    /// <summary>Signed 32x32→64 product of the even lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<long> MulEven(Vector256<int> a, Vector256<int> b) =>
        Avx2.IsSupported ? Avx2.Multiply(a, b) : ((a.AsInt64() << 32) >> 32) * ((b.AsInt64() << 32) >> 32);

    /// <summary>lpc_encode_with_residual_limit(_33bps): false if a residual is outside (INT32_MIN, INT32_MAX].</summary>
    public static bool LpcEncodeLimited<T>(Span<int> res, ReadOnlySpan<T> smp, ReadOnlySpan<int> coefs, int shift) where T : struct, IBinaryInteger<T>
    {
        int order = coefs.Length;
        res = res[..smp.Length];
        for (int i = 0; i < order; i++) res[i] = int.CreateTruncating(smp[i]);
        for (int i = order; i < smp.Length; i++)
        {
            var h = smp.Slice(i - order, order);
            long p = 0;
            for (int j = 0; j < coefs.Length; j++) p += coefs[j] * long.CreateTruncating(h[^(j + 1)]);
            long t = long.CreateTruncating(smp[i]) - (p >> shift);
            if (t is <= int.MinValue or > int.MaxValue) return false;
            res[i] = (int)t;
        }
        return true;
    }

    /// <summary>encode_residual_fixed.</summary>
    public static void FixedEncode(Span<int> res, ReadOnlySpan<int> smp, int order)
    {
        res = res[..smp.Length];
        if (order == 0) { smp.CopyTo(res); return; }
        smp[..order].CopyTo(res);
        int i = order;
        for (; i <= smp.Length - 8; i += 8)
        {
            var h = smp.Slice(i - order, order + 8);
            Vector256<int> a = Vector256.Create(h[^8..]), b = Vector256.Create(h[^9..]), r;
            if (order == 1) r = a - b;
            else
            {
                var c = Vector256.Create(h[^10..]);
                if (order == 2) r = a - (b << 1) + c;
                else
                {
                    var d = Vector256.Create(h[^11..]);
                    if (order == 3) { var t = b - c; r = a - d - (t + t + t); }
                    else r = a + Vector256.Create(h[^12..]) - ((b + d) << 2) + (c << 2) + (c << 1);
                }
            }
            r.CopyTo(res[i..]);
        }
        for (; i < smp.Length; i++)
            res[i] = order switch
            {
                1 => smp[i] - smp[i - 1],
                2 => smp[i] - 2 * smp[i - 1] + smp[i - 2],
                3 => smp[i] - 3 * smp[i - 1] + 3 * smp[i - 2] - smp[i - 3],
                _ => smp[i] - 4 * smp[i - 1] + 6 * smp[i - 2] - 4 * smp[i - 3] + smp[i - 4],
            };
    }

    /// <summary>encode_residual_fixed_with_residual_limit(_33bps): false if a residual is outside (INT32_MIN, INT32_MAX].</summary>
    public static bool FixedEncodeLimited<T>(Span<int> res, ReadOnlySpan<T> smp, int order) where T : struct, IBinaryInteger<T>
    {
        res = res[..smp.Length];
        for (int i = 0; i < order; i++) res[i] = int.CreateTruncating(smp[i]);
        for (int i = order; i < smp.Length; i++)
        {
            long t = S(smp, i);
            if (order == 1) t -= S(smp, i - 1);
            else if (order == 2) t += -2 * S(smp, i - 1) + S(smp, i - 2);
            else if (order == 3) t += 3 * (S(smp, i - 2) - S(smp, i - 1)) - S(smp, i - 3);
            else if (order == 4) t += -4 * (S(smp, i - 1) + S(smp, i - 3)) + 6 * S(smp, i - 2) + S(smp, i - 4);
            // order 0 with 33-bit input: C only rejects INT32_MIN and truncates the rest
            if (order == 0 ? t == int.MinValue : t is <= int.MinValue or > int.MaxValue) return false;
            res[i] = (int)t;
        }
        return true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long S(ReadOnlySpan<T> s, int i) => long.CreateTruncating(s[i]);
    }

    /// <summary>MD5 input for 24-bit audio: the upper three bytes of every little-endian 32-bit sample.</summary>
    public static void Pack24(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        var idx = Vector128.Create((byte)1, 2, 3, 5, 6, 7, 9, 10, 11, 13, 14, 15, 255, 255, 255, 255);
        while (dst.Length >= 16)
        {
            Vector128.Shuffle(Vector128.Create(src[..16]), idx).CopyTo(dst);
            src = src[16..];
            dst = dst[12..];
        }
        for (; dst.Length >= 3; src = src[4..], dst = dst[3..]) (dst[0], dst[1], dst[2]) = (src[1], src[2], src[3]);
    }
}
