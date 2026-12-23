// Port of libavcodec/x86/fdct.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Codec.Dsp;

/// <summary>
/// ff_fdct_sse2, the forward DCT all mpegvideo encoders (MJPEG, MPEG-1/2/4, H.263) use on x86 for 8-bit video. It rounds differently
/// from the C default (jfdctint), so encoders need exactly this one to match the reference.
/// </summary>
public static class FdctSse2
{
    // TABLE_SSE2 of rows 0/4, 1/7, 2/6 and 3/5: the four pmaddwd operands, each repeated for both 128-bit lanes
    private static readonly short[] s_tables = MakeTables();

    private static short[] MakeTables()
    {
        ReadOnlySpan<short> c = [
            22725, 21407, 19266, 16384, 12873, 8867, 4520, 31521, 29692, 26722, 22725, 17855, 12299, 6270,
            29692, 27969, 25172, 21407, 16819, 11585, 5906, 26722, 25172, 22654, 19266, 15137, 10426, 5315];
        ReadOnlySpan<sbyte> t = [4, 4, 1, 3, -6, -2, -1, -5, 4, 4, 5, 7, 2, 6, 3, -7, -4, 4, 7, 3, 6, -2, 7, -5, 4, -4, 5, -1, 2, -6, 3, -1];
        var r = new short[4 * 64];
        for (int row = 0; row < 4; row++)
            for (int i = 0; i < 32; i++)
            {
                int v = c[7 * row + Math.Abs((int)t[i]) - 1] * Math.Sign(t[i]);
                r[64 * row + 2 * (i & ~7) + (i & 7)] = r[64 * row + 2 * (i & ~7) + (i & 7) + 8] = (short)v;
            }
        return r;
    }

    /// <summary>In-place transform of an 8x8 block in row-major order; coefficients are scaled by 8.</summary>
    public static void Transform(Span<short> block)
    {
        block = block[..64];
        if (!Avx2.IsSupported)
        {
            Scalar(block);
            return;
        }
        var r01 = Vector256.Create((ReadOnlySpan<short>)block[..16]);
        var r23 = Vector256.Create((ReadOnlySpan<short>)block.Slice(16, 16));
        var r45 = Vector256.Create((ReadOnlySpan<short>)block.Slice(32, 16));
        var r67 = Vector256.Create((ReadOnlySpan<short>)block.Slice(48, 16));
        TransformAvx2(ref r01, ref r23, ref r45, ref r67);
        r01.CopyTo(block);
        r23.CopyTo(block[16..]);
        r45.CopyTo(block[32..]);
        r67.CopyTo(block[48..]);
    }

    /// <summary>The transform on rows held in registers; needs AVX2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void TransformAvx2(ref Vector256<short> r01, ref Vector256<short> r23, ref Vector256<short> r45, ref Vector256<short> r67)
    {
        Vector128<short> r0 = r01.GetLower(), r1 = r01.GetUpper(), r2 = r23.GetLower(), r3 = r23.GetUpper();
        Vector128<short> r4 = r45.GetLower(), r5 = r45.GetUpper(), r6 = r67.GetLower(), r7 = r67.GetUpper();
        Vector128<short> tg1 = Vector128.Create((short)13036), tg2 = Vector128.Create((short)27146), tg3 = Vector128.Create((short)-21746);
        Vector128<short> cos4 = Vector128.Create((short)23170), one = Vector128<short>.One;

        var s16 = Sse2.AddSaturate(r1, r6) << 3;
        var s25 = Sse2.AddSaturate(r5, r2) << 3;
        var s07 = Sse2.AddSaturate(r0, r7) << 3;
        var s34 = Sse2.AddSaturate(r3, r4) << 3;
        var e0 = Sse2.AddSaturate(s16, s25);
        var e1 = Sse2.SubtractSaturate(s16, s25);
        var f0 = Sse2.AddSaturate(s07, s34);
        var f1 = Sse2.SubtractSaturate(s07, s34);
        var o0 = Sse2.AddSaturate(f0, e0);
        var o4 = Sse2.SubtractSaturate(f0, e0);
        var o2 = Sse2.AddSaturate(Sse2.MultiplyHigh(tg2, e1), f1) | one;
        var o6 = Sse2.SubtractSaturate(Sse2.MultiplyHigh(f1, tg2), e1) | one;

        var d16 = Sse2.SubtractSaturate(r1, r6) << 4;
        var d25 = Sse2.SubtractSaturate(r2, r5) << 4;
        var d34 = Sse2.SubtractSaturate(r3, r4) << 3;
        var d07 = Sse2.SubtractSaturate(r0, r7) << 3;
        var p = Sse2.MultiplyHigh(Sse2.AddSaturate(d16, d25), cos4) | one;
        var q = Sse2.MultiplyHigh(Sse2.SubtractSaturate(d16, d25), cos4);
        var a = Sse2.AddSaturate(d34, q);
        var b = Sse2.SubtractSaturate(d34, q);
        var c = Sse2.SubtractSaturate(d07, p);
        var d = Sse2.AddSaturate(d07, p);
        var o1 = Sse2.AddSaturate(Sse2.MultiplyHigh(tg1, a), d) | one;
        var o3 = Sse2.SubtractSaturate(c, Sse2.AddSaturate(Sse2.MultiplyHigh(tg3, b), b));
        var o5 = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.MultiplyHigh(tg3, c), c), b);
        var o7 = Sse2.SubtractSaturate(Sse2.MultiplyHigh(d, tg1), a);

        ReadOnlySpan<short> t = s_tables.AsSpan(0, 256);
        var r04 = Rows(Vector256.Create(o0, o4), t[..64]);
        var r17 = Rows(Vector256.Create(o1, o7), t.Slice(64, 64));
        var r26 = Rows(Vector256.Create(o2, o6), t.Slice(128, 64));
        var r35 = Rows(Vector256.Create(o3, o5), t.Slice(192, 64));
        r01 = Avx2.Permute2x128(r04, r17, 0x20);
        r23 = Avx2.Permute2x128(r26, r35, 0x20);
        r45 = Avx2.Permute2x128(r04, r35, 0x31);
        r67 = Avx2.Permute2x128(r26, r17, 0x31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rows(Vector256<short> v, ReadOnlySpan<short> t)
    {
        var rev = Avx2.Shuffle(v.AsByte(), Vector256.Create((byte)14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1, 14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1)).AsInt16();
        var x1 = Avx2.UnpackLow(Avx2.AddSaturate(v, rev).AsInt32(), Avx2.SubtractSaturate(v, rev).AsInt32()).AsInt16();
        var x2 = Avx2.Shuffle(x1.AsInt32(), 78).AsInt16();
        var rnd = Vector256.Create(1 << 16);
        var lo = Avx2.MultiplyAddAdjacent(x1, Vector256.Create(t[..16])) + Avx2.MultiplyAddAdjacent(x2, Vector256.Create(t.Slice(16, 16))) + rnd;
        var hi = Avx2.MultiplyAddAdjacent(x2, Vector256.Create(t.Slice(32, 16))) + Avx2.MultiplyAddAdjacent(x1, Vector256.Create(t.Slice(48, 16))) + rnd;
        return Avx2.PackSignedSaturate(lo >> 17, hi >> 17);
    }

    private static int Add(int a, int b) => MathUtil.ClipInt16(a + b);
    private static int Mul(int a, int b) => a * b >> 16;

    /// <summary>The same operations without SIMD.</summary>
    internal static void Scalar(Span<short> block)
    {
        Span<short> o = stackalloc short[64];
        for (int x = 0; x < 8; x++)
        {
            int r0 = block[x], r1 = block[8 + x], r2 = block[16 + x], r3 = block[24 + x], r4 = block[32 + x], r5 = block[40 + x], r6 = block[48 + x], r7 = block[56 + x];
            int s16 = (short)(Add(r1, r6) << 3), s25 = (short)(Add(r5, r2) << 3), s07 = (short)(Add(r0, r7) << 3), s34 = (short)(Add(r3, r4) << 3);
            int e0 = Add(s16, s25), e1 = Add(s16, -s25), f0 = Add(s07, s34), f1 = Add(s07, -s34);
            int d16 = (short)(Add(r1, -r6) << 4), d25 = (short)(Add(r2, -r5) << 4), d34 = (short)(Add(r3, -r4) << 3), d07 = (short)(Add(r0, -r7) << 3);
            int p = Mul(Add(d16, d25), 23170) | 1, q = Mul(Add(d16, -d25), 23170);
            int a = Add(d34, q), b = Add(d34, -q), c = Add(d07, -p), d = Add(d07, p);
            o[x] = (short)Add(f0, e0);
            o[32 + x] = (short)Add(f0, -e0);
            o[16 + x] = (short)(Add(Mul(27146, e1), f1) | 1);
            o[48 + x] = (short)(Add(Mul(27146, f1), -e1) | 1);
            o[8 + x] = (short)(Add(Mul(13036, a), d) | 1);
            o[24 + x] = (short)Add(c, -Add(Mul(-21746, b), b));
            o[40 + x] = (short)Add(Add(Mul(-21746, c), c), b);
            o[56 + x] = (short)Add(Mul(13036, d), -a);
        }
        Span<int> v = stackalloc int[8];
        for (int y = 0; y < 8; y++)
        {
            var r = o.Slice(8 * y, 8);
            ReadOnlySpan<short> t = s_tables.AsSpan(64 * (y > 4 ? 8 - y : y & 3), 64);
            for (int i = 0; i < 2; i++)
            {
                (v[i], v[4 + i]) = (Add(r[i], r[7 - i]), Add(r[2 + i], r[5 - i]));
                (v[2 + i], v[6 + i]) = (Add(r[i], -r[7 - i]), Add(r[2 + i], -r[5 - i]));
            }
            for (int i = 0; i < 8; i++)
            {
                int k = 2 * (i & 3), sum = 1 << 16;
                var (t1, t2) = i < 4 ? (0, 16) : (48, 32);
                sum += v[k] * t[t1 + k] + v[k + 1] * t[t1 + k + 1] + v[k ^ 4] * t[t2 + k] + v[(k ^ 4) + 1] * t[t2 + k + 1];
                block[8 * y + i] = MathUtil.ClipInt16(sum >> 17);
            }
        }
    }
}
