// Port of libavcodec/qpeldsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Mpeg4;

/// <summary>
/// MPEG-4 quarter-pel motion compensation. dxy = x + 4 * y in quarter samples. src must provide (size + 1) x (size + 1) samples when
/// the respective fraction is not zero; the filters mirror at the block border instead of reading further.
/// </summary>
internal static class QpelDsp
{
    /// <summary>Bytes of scratch space needed by the Mc methods.</summary>
    public const int ScratchSize = 17 * 16 * 3;

    private interface IFlag { static abstract bool On { get; } }
    private readonly struct Yes : IFlag { public static bool On => true; }
    private readonly struct No : IFlag { public static bool On => false; }

    public static void Put(int size, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy, Span<byte> tmp) => Mc<No, Yes>(size, dst, ds, src, ss, dxy, tmp);
    public static void PutNoRnd(int size, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy, Span<byte> tmp) => Mc<No, No>(size, dst, ds, src, ss, dxy, tmp);
    public static void Avg(int size, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy, Span<byte> tmp) => Mc<Yes, Yes>(size, dst, ds, src, ss, dxy, tmp);

    /// <summary>The ff_*_qpel*_mc{11,31,12,32,13,33}_old_c variants of buggy encoders; every other dxy is the normal function.</summary>
    public static void Old(bool avg, bool rnd, int size, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy, Span<byte> tmp)
    {
        if (avg) OldMc<Yes, Yes>(size, dst, ds, src, ss, dxy, tmp);
        else if (rnd) OldMc<No, Yes>(size, dst, ds, src, ss, dxy, tmp);
        else OldMc<No, No>(size, dst, ds, src, ss, dxy, tmp);
    }

    private static void Mc<TAvg, TRnd>(int n, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy, Span<byte> tmp) where TAvg : struct, IFlag where TRnd : struct, IFlag
    {
        var halfH = tmp[..272];
        var half = tmp.Slice(272, 256);
        int x = dxy & 3, y = dxy >> 2 & 3;
        if (y == 0)
        {
            if (x == 0) L2<TAvg, TRnd>(n, dst, ds, src, ss, src, ss, n);
            else if (x == 2) H<TAvg, TRnd>(n, dst, ds, src, ss, n);
            else
            {
                H<No, TRnd>(n, half, n, src, ss, n);
                L2<TAvg, TRnd>(n, dst, ds, src[(x >> 1)..], ss, half, n, n);
            }
            return;
        }
        if (x == 0)
        {
            if (y == 2) { V<TAvg, TRnd>(n, dst, ds, src, ss); return; }
            V<No, TRnd>(n, half, n, src, ss);
            L2<TAvg, TRnd>(n, dst, ds, src[((y >> 1) * ss)..], ss, half, n, n);
            return;
        }
        H<No, TRnd>(n, halfH, n, src, ss, n + 1);
        if (x != 2) L2<No, TRnd>(n, halfH, n, halfH, n, src[(x >> 1)..], ss, n + 1);
        if (y == 2) { V<TAvg, TRnd>(n, dst, ds, halfH, n); return; }
        V<No, TRnd>(n, half, n, halfH, n);
        L2<TAvg, TRnd>(n, dst, ds, halfH[((y >> 1) * n)..], n, half, n, n);
    }

    private static void OldMc<TAvg, TRnd>(int n, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy, Span<byte> tmp) where TAvg : struct, IFlag where TRnd : struct, IFlag
    {
        int x = dxy & 3, y = dxy >> 2 & 3;
        if ((x & 1) == 0 || y == 0) { Mc<TAvg, TRnd>(n, dst, ds, src, ss, dxy, tmp); return; }
        var halfH = tmp[..272];
        var halfV = tmp.Slice(272, 256);
        var halfHV = tmp.Slice(272 + 256, 256);
        int right = x >> 1, down = y >> 1;
        H<No, TRnd>(n, halfH, n, src, ss, n + 1);
        V<No, TRnd>(n, halfV, n, src[right..], ss);
        V<No, TRnd>(n, halfHV, n, halfH, n);
        if (y == 2) { L2<TAvg, TRnd>(n, dst, ds, halfV, n, halfHV, n, n); return; }
        src = src[(right + down * ss)..];
        ReadOnlySpan<byte> h = halfH[(down * n)..];
        int bias = TRnd.On ? 2 : 1;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                int v = (src[j * ss + i] + h[j * n + i] + halfV[j * n + i] + halfHV[j * n + i] + bias) >> 2;
                ref byte d = ref dst[j * ds + i];
                d = (byte)(TAvg.On ? (d + v + 1) >> 1 : v);
            }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Average(Vector128<byte> a, Vector128<byte> b) => Dsp.HpelDsp.Avg(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<TAvg>(int n, Span<byte> dst, Vector128<byte> v) where TAvg : struct, IFlag
    {
        if (n == 16)
        {
            dst = dst[..16];
            if (TAvg.On) v = Average(v, Vector128.Create((ReadOnlySpan<byte>)dst));
            v.CopyTo(dst);
        }
        else
        {
            dst = dst[..8];
            if (TAvg.On) v = Average(v, Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(dst)).AsByte());
            BinaryPrimitives.WriteUInt64LittleEndian(dst, v.AsUInt64().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(int n, ReadOnlySpan<byte> s, int o) =>
        n == 16 ? Vector128.Create(s.Slice(o, 16)) : Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8))).AsByte();

    /// <summary>pixels{8,16}_l2: average of two blocks (which may be the same one for a plain copy).</summary>
    private static void L2<TAvg, TRnd>(int n, Span<byte> dst, int ds, ReadOnlySpan<byte> a, int sa, ReadOnlySpan<byte> b, int sb, int h) where TAvg : struct, IFlag where TRnd : struct, IFlag
    {
        for (int y = 0; y < h; y++)
        {
            var (p, q) = (Load(n, a, y * sa), Load(n, b, y * sb));
            Store<TAvg>(n, dst[(y * ds)..], TRnd.On ? Average(p, q) : ~Average(~p, ~q));
        }
    }

    private static void H<TAvg, TRnd>(int n, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h) where TAvg : struct, IFlag where TRnd : struct, IFlag
    {
        if (!Avx2.IsSupported) { Scalar<TAvg, TRnd>(n, dst, ds, 1, src, ss, 1, h); return; }
        if (n == 16)
        {
            // a = src[0..15] and b = src[1..16] in both lanes; lane k produces the outputs 8k .. 8k + 7
            var c0 = Vector256.Create((short)(20 | -6 << 8)).AsSByte();
            var c1 = Vector256.Create((short)(3 | -1 << 8)).AsSByte();
            var bias = Vector256.Create((short)(TRnd.On ? 16 : 15));
            var s0 = Vector256.Create((byte)0, 0, 1, 0, 2, 1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6, 8, 7, 9, 8, 10, 9, 11, 10, 12, 11, 13, 12, 14, 13, 15, 14);
            var s1 = Vector256.Create((byte)1, 2, 0, 1, 0, 0, 1, 0, 2, 1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6, 8, 7, 9, 8, 10, 9, 11, 10, 12, 11, 13, 12);
            var s2 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15, 15);
            var s3 = Vector256.Create((byte)2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15, 15, 15, 14, 14, 13);
            for (int y = 0; y < h; y++)
            {
                var row = src.Slice(y * ss, 17);
                var a = Vector256.Create(Vector128.Create(row), Vector128.Create(row));
                var b = Vector256.Create(Vector128.Create(row[1..]), Vector128.Create(row[1..]));
                var sum = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(a, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(b, s2), c0)
                    + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(a, s1), c1) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(b, s3), c1);
                sum = (sum + bias) >> 5;
                Store<TAvg>(16, dst[(y * ds)..], Sse2.PackUnsignedSaturate(sum.GetLower(), sum.GetUpper()));
            }
        }
        else
        {
            // src[0..7], src[1..8]
            var c0 = Vector128.Create((short)(20 | -6 << 8)).AsSByte();
            var c1 = Vector128.Create((short)(3 | -1 << 8)).AsSByte();
            var bias = Vector128.Create((short)(TRnd.On ? 16 : 15));
            var s0 = Vector128.Create((byte)0, 0, 1, 0, 2, 1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6);
            var s1 = Vector128.Create((byte)1, 2, 0, 1, 0, 0, 1, 0, 2, 1, 3, 2, 4, 3, 5, 4);
            var s2 = Vector128.Create((byte)8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15, 15);
            var s3 = Vector128.Create((byte)10, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15, 15, 15, 14, 14, 13);
            for (int y = 0; y < h; y++)
            {
                var row = src.Slice(y * ss, 9);
                var a = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(row), BinaryPrimitives.ReadUInt64LittleEndian(row[1..])).AsByte();
                var sum = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(a, s0), c0) + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(a, s2), c0)
                    + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(a, s1), c1) + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(a, s3), c1);
                sum = (sum + bias) >> 5;
                Store<TAvg>(8, dst[(y * ds)..], Sse2.PackUnsignedSaturate(sum, sum));
            }
        }
    }

    private static void V<TAvg, TRnd>(int n, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss) where TAvg : struct, IFlag where TRnd : struct, IFlag
    {
        if (!Avx2.IsSupported) { Scalar<TAvg, TRnd>(n, dst, 1, ds, src, 1, ss, n); return; }
        if (n == 16)
        {
            var bias = Vector256.Create((short)(TRnd.On ? 16 : 15));
            var (k20, k6, k3) = (Vector256.Create((short)20), Vector256.Create((short)6), Vector256.Create((short)3));
            var r0 = W(src, 0);
            var r1 = W(src, ss);
            var r2 = W(src, 2 * ss);
            var r3 = W(src, 3 * ss);
            var (m1, m2, m3) = (r0, r1, r2);
            for (int y = 0; y < 16; y++)
            {
                var r4 = W(src, (y + 4 <= 16 ? y + 4 : 29 - y) * ss);
                var sum = ((r0 + r1) * k20 - (m1 + r2) * k6 + (m2 + r3) * k3 - (m3 + r4) + bias) >> 5;
                Store<TAvg>(16, dst[(y * ds)..], Sse2.PackUnsignedSaturate(sum.GetLower(), sum.GetUpper()));
                m3 = m2; m2 = m1; m1 = r0; r0 = r1; r1 = r2; r2 = r3; r3 = r4;
            }
        }
        else
        {
            var bias = Vector128.Create((short)(TRnd.On ? 16 : 15));
            var (k20, k6, k3) = (Vector128.Create((short)20), Vector128.Create((short)6), Vector128.Create((short)3));
            var r0 = W8(src, 0);
            var r1 = W8(src, ss);
            var r2 = W8(src, 2 * ss);
            var r3 = W8(src, 3 * ss);
            var (m1, m2, m3) = (r0, r1, r2);
            for (int y = 0; y < 8; y++)
            {
                var r4 = W8(src, (y + 4 <= 8 ? y + 4 : 13 - y) * ss);
                var sum = ((r0 + r1) * k20 - (m1 + r2) * k6 + (m2 + r3) * k3 - (m3 + r4) + bias) >> 5;
                Store<TAvg>(8, dst[(y * ds)..], Sse2.PackUnsignedSaturate(sum, sum));
                m3 = m2; m2 = m1; m1 = r0; r0 = r1; r1 = r2; r2 = r3; r3 = r4;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> W(ReadOnlySpan<byte> s, int o) => Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(o, 16)));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> W8(ReadOnlySpan<byte> s, int o) => Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8))).AsByte()).AsInt16();
    }

    /// <summary>One-dimensional filter over n samples spaced px/qx, repeated for the given number of lines spaced dl/sl.</summary>
    private static void Scalar<TAvg, TRnd>(int n, Span<byte> dst, int dl, int px, ReadOnlySpan<byte> src, int sl, int qx, int lines) where TAvg : struct, IFlag where TRnd : struct, IFlag
    {
        int bias = TRnd.On ? 16 : 15;
        for (int y = 0; y < lines; y++)
            for (int x = 0; x < n; x++)
            {
                int At(ReadOnlySpan<byte> s, int i) => s[y * sl + (i < 0 ? -1 - i : i > n ? 2 * n + 1 - i : i) * qx];
                int v = (At(src, x) + At(src, x + 1)) * 20 - (At(src, x - 1) + At(src, x + 2)) * 6 + (At(src, x - 2) + At(src, x + 3)) * 3 - (At(src, x - 3) + At(src, x + 4));
                v = Math.Clamp((v + bias) >> 5, 0, 255);
                ref byte d = ref dst[y * dl + x * px];
                d = (byte)(TAvg.On ? (d + v + 1) >> 1 : v);
            }
    }
}
