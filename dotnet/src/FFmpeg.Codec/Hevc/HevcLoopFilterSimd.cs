// SIMD versions of the deblocking and SAO filters in HevcLoopFilter.cs, port of libavcodec/hevc/dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Hevc;

internal sealed partial class HevcDsp<T>
{
    // ------------------------------------------------------------------ deblocking

    /// <summary>8 samples as 16 bit integers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> LoadHalf(byte[] a, int i) => T.Size == 1 ? Simd.Widen8(Simd.Load8(a, i)) : Simd.Load16(a, i).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreHalf(byte[] a, int i, Vector128<short> v)
    {
        if (T.Size == 1) Simd.Store8(a, i, Simd.PackUs(v, v));
        else Simd.Store16(a, i, Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)MaxValue)).AsByte());
    }

    /// <summary>One vector with a value for each group of four lines.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Two(int a, int b) => Vector128.Create(Vector64.Create((short)a), Vector64.Create((short)b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp(Vector128<short> v, Vector128<short> limit) => Vector128.Min(Vector128.Max(v, -limit), limit);

    /// <summary>Filters 8 lines; false if nothing changed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool LumaKernel(ref Vector128<short> p3, ref Vector128<short> p2, ref Vector128<short> p1, ref Vector128<short> p0,
        ref Vector128<short> q0, ref Vector128<short> q1, ref Vector128<short> q2, ref Vector128<short> q3, int beta, int tc0, int tc1, int noP, int noQ)
    {
        beta <<= T.Depth - 8;
        tc0 <<= T.Depth - 8;
        tc1 <<= T.Depth - 8;
        Vector128<short> dp = Vector128.Abs(p2 - p1 - p1 + p0), dq = Vector128.Abs(q2 - q1 - q1 + q0), d = dp + dq;
        int d0 = d[0], d3 = d[3], d4 = d[4], d7 = d[7];
        bool on0 = d0 + d3 < beta, on1 = d4 + d7 < beta;
        if (!(on0 | on1)) return false;
        Vector128<short> flat = Vector128.Abs(p3 - p0) + Vector128.Abs(q3 - q0), step = Vector128.Abs(p0 - q0);
        int beta3 = beta >> 3, beta2 = beta >> 2, tc25a = (tc0 * 5 + 1) >> 1, tc25b = (tc1 * 5 + 1) >> 1, side = (beta + (beta >> 1)) >> 3;
        bool strong0 = on0 && d0 << 1 < beta2 && d3 << 1 < beta2 && flat[0] < beta3 && flat[3] < beta3 && step[0] < tc25a && step[3] < tc25a;
        bool strong1 = on1 && d4 << 1 < beta2 && d7 << 1 < beta2 && flat[4] < beta3 && flat[7] < beta3 && step[4] < tc25b && step[7] < tc25b;
        var tc = Two(tc0, tc1);
        Vector128<short> n2 = p2, n1 = p1, n0 = p0, m0 = q0, m1 = q1, m2 = q2;
        if (strong0 != on0 || strong1 != on1)
        {
            var delta = (((q0 - p0) << 3) + (q0 - p0) - ((q1 - p1) << 1) - (q1 - p1) + Vector128.Create((short)8)) >> 4;
            var active = Vector128.LessThan(Vector128.Abs(delta), tc * Vector128.Create((short)10)) & Two(on0 && !strong0 ? -1 : 0, on1 && !strong1 ? -1 : 0);
            delta = Clamp(delta, tc) & active;
            n0 = p0 + delta;
            m0 = q0 - delta;
            var half = tc >> 1;
            Vector128<short> one = Vector128<short>.One;
            var ndP = Two(dp[0] + dp[3] < side ? -1 : 0, dp[4] + dp[7] < side ? -1 : 0) & active;
            var ndQ = Two(dq[0] + dq[3] < side ? -1 : 0, dq[4] + dq[7] < side ? -1 : 0) & active;
            n1 = p1 + (Clamp((((p2 + p0 + one) >> 1) - p1 + delta) >> 1, half) & ndP);
            m1 = q1 + (Clamp((((q2 + q0 + one) >> 1) - q1 - delta) >> 1, half) & ndQ);
        }
        if (strong0 | strong1)
        {
            var mask = Two(strong0 ? -1 : 0, strong1 ? -1 : 0);
            Vector128<short> t = tc << 1, two = Vector128.Create((short)2), four = Vector128.Create((short)4), mid = p0 + q0, sum = p1 + mid;
            Vector128<short> a0 = p0 + Clamp(((p2 + sum + sum + q1 + four) >> 3) - p0, t), a1 = p1 + Clamp(((p2 + sum + two) >> 2) - p1, t);
            var a2 = p2 + Clamp((((p3 + p2) << 1) + p2 + sum + four >> 3) - p2, t);
            sum = q1 + mid;
            Vector128<short> b0 = q0 + Clamp(((q2 + sum + sum + p1 + four) >> 3) - q0, t), b1 = q1 + Clamp(((q2 + sum + two) >> 2) - q1, t);
            var b2 = q2 + Clamp((((q3 + q2) << 1) + q2 + sum + four >> 3) - q2, t);
            n0 = Vector128.ConditionalSelect(mask, a0, n0);
            n1 = Vector128.ConditionalSelect(mask, a1, n1);
            n2 = Vector128.ConditionalSelect(mask, a2, n2);
            m0 = Vector128.ConditionalSelect(mask, b0, m0);
            m1 = Vector128.ConditionalSelect(mask, b1, m1);
            m2 = Vector128.ConditionalSelect(mask, b2, m2);
        }
        if ((noP | noQ) != 0)
        {
            Vector128<short> keepP = Two(-(noP & 1), -(noP >> 1)), keepQ = Two(-(noQ & 1), -(noQ >> 1));
            n0 = Vector128.ConditionalSelect(keepP, p0, n0);
            n1 = Vector128.ConditionalSelect(keepP, p1, n1);
            n2 = Vector128.ConditionalSelect(keepP, p2, n2);
            m0 = Vector128.ConditionalSelect(keepQ, q0, m0);
            m1 = Vector128.ConditionalSelect(keepQ, q1, m1);
            m2 = Vector128.ConditionalSelect(keepQ, q2, m2);
        }
        (p2, p1, p0, q0, q1, q2) = (n2, n1, n0, m0, m1, m2);
        return true;
    }

    private static void LumaHorizontalSimd(byte[] a, int off, int stride, int beta, int tc0, int tc1, int noP, int noQ)
    {
        int o = off - 4 * stride;
        Vector128<short> p3 = LoadHalf(a, o), p2 = LoadHalf(a, o + stride), p1 = LoadHalf(a, o + 2 * stride), p0 = LoadHalf(a, o + 3 * stride);
        Vector128<short> q0 = LoadHalf(a, off), q1 = LoadHalf(a, off + stride), q2 = LoadHalf(a, off + 2 * stride), q3 = LoadHalf(a, off + 3 * stride);
        if (!LumaKernel(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3, beta, tc0, tc1, noP, noQ)) return;
        StoreHalf(a, o + stride, p2);
        StoreHalf(a, o + 2 * stride, p1);
        StoreHalf(a, o + 3 * stride, p0);
        StoreHalf(a, off, q0);
        StoreHalf(a, off + stride, q1);
        StoreHalf(a, off + 2 * stride, q2);
    }

    /// <summary>Transposes 8x8 bytes; every vector holds two rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeBytes(ref Vector128<byte> r01, ref Vector128<byte> r23, ref Vector128<byte> r45, ref Vector128<byte> r67)
    {
        // interleave rows 0/4, 1/5, 2/6, 3/7, then twice again: a perfect shuffle of the 64 bytes
        Vector128<byte> a = Simd.ZipLow(r01, r45), b = Simd.ZipHigh(r01, r45), c = Simd.ZipLow(r23, r67), d = Simd.ZipHigh(r23, r67);
        Vector128<byte> e = Simd.ZipLow(a, c), f = Simd.ZipHigh(a, c), g = Simd.ZipLow(b, d), h = Simd.ZipHigh(b, d);
        r01 = Simd.ZipLow(e, g);
        r23 = Simd.ZipHigh(e, g);
        r45 = Simd.ZipLow(f, h);
        r67 = Simd.ZipHigh(f, h);
    }

    private static void LumaVerticalSimd(byte[] a, int off, int stride, int beta, int tc0, int tc1, int noP, int noQ)
    {
        int o = off - 4 * T.Size;
        if (T.Size == 1)
        {
            var r01 = Sse2.UnpackLow(Simd.Load8(a, o).AsInt64(), Simd.Load8(a, o + stride).AsInt64()).AsByte();
            var r23 = Sse2.UnpackLow(Simd.Load8(a, o + 2 * stride).AsInt64(), Simd.Load8(a, o + 3 * stride).AsInt64()).AsByte();
            var r45 = Sse2.UnpackLow(Simd.Load8(a, o + 4 * stride).AsInt64(), Simd.Load8(a, o + 5 * stride).AsInt64()).AsByte();
            var r67 = Sse2.UnpackLow(Simd.Load8(a, o + 6 * stride).AsInt64(), Simd.Load8(a, o + 7 * stride).AsInt64()).AsByte();
            TransposeBytes(ref r01, ref r23, ref r45, ref r67);
            Vector128<short> p3 = Vector128.WidenLower(r01).AsInt16(), p2 = Vector128.WidenUpper(r01).AsInt16();
            Vector128<short> p1 = Vector128.WidenLower(r23).AsInt16(), p0 = Vector128.WidenUpper(r23).AsInt16();
            Vector128<short> q0 = Vector128.WidenLower(r45).AsInt16(), q1 = Vector128.WidenUpper(r45).AsInt16();
            Vector128<short> q2 = Vector128.WidenLower(r67).AsInt16(), q3 = Vector128.WidenUpper(r67).AsInt16();
            if (!LumaKernel(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3, beta, tc0, tc1, noP, noQ)) return;
            r01 = Simd.PackUs(p3, p2);
            r23 = Simd.PackUs(p1, p0);
            r45 = Simd.PackUs(q0, q1);
            r67 = Simd.PackUs(q2, q3);
            TransposeBytes(ref r01, ref r23, ref r45, ref r67);
            StorePair(a, o, stride, r01);
            StorePair(a, o + 2 * stride, stride, r23);
            StorePair(a, o + 4 * stride, stride, r45);
            StorePair(a, o + 6 * stride, stride, r67);
        }
        else
        {
            Vector128<short> p3 = LoadHalf(a, o), p2 = LoadHalf(a, o + stride), p1 = LoadHalf(a, o + 2 * stride), p0 = LoadHalf(a, o + 3 * stride);
            Vector128<short> q0 = LoadHalf(a, o + 4 * stride), q1 = LoadHalf(a, o + 5 * stride), q2 = LoadHalf(a, o + 6 * stride), q3 = LoadHalf(a, o + 7 * stride);
            Simd.Transpose8(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
            if (!LumaKernel(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3, beta, tc0, tc1, noP, noQ)) return;
            Simd.Transpose8(ref p3, ref p2, ref p1, ref p0, ref q0, ref q1, ref q2, ref q3);
            StoreHalf(a, o, p3);
            StoreHalf(a, o + stride, p2);
            StoreHalf(a, o + 2 * stride, p1);
            StoreHalf(a, o + 3 * stride, p0);
            StoreHalf(a, o + 4 * stride, q0);
            StoreHalf(a, o + 5 * stride, q1);
            StoreHalf(a, o + 6 * stride, q2);
            StoreHalf(a, o + 7 * stride, q3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePair(byte[] a, int i, int stride, Vector128<byte> v)
    {
        Simd.Store8(a, i, v);
        Simd.Store8(a, i + stride, Sse2.ShiftRightLogical128BitLane(v, 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> ChromaDelta(Vector128<short> p1, Vector128<short> p0, Vector128<short> q0, Vector128<short> q1, int tc0, int tc1) =>
        Clamp((((q0 - p0) << 2) + p1 - q1 + Vector128.Create((short)4)) >> 3, Two(tc0 << (T.Depth - 8), tc1 << (T.Depth - 8)));

    private static void ChromaHorizontalSimd(byte[] a, int off, int stride, int tc0, int tc1, int noP, int noQ)
    {
        Vector128<short> p0 = LoadHalf(a, off - stride), q0 = LoadHalf(a, off);
        var delta = ChromaDelta(LoadHalf(a, off - 2 * stride), p0, q0, LoadHalf(a, off + stride), tc0, tc1);
        StoreHalf(a, off - stride, p0 + Vector128.AndNot(delta, Two(-(noP & 1), -(noP >> 1))));
        StoreHalf(a, off, q0 - Vector128.AndNot(delta, Two(-(noQ & 1), -(noQ >> 1))));
    }

    private static void ChromaVerticalSimd(byte[] a, int off, int stride, int tc0, int tc1, int noP, int noQ)
    {
        int o = off - 2 * T.Size;
        Vector128<short> p1, p0, q0, q1;
        if (T.Size == 1)
        {
            // four samples per line: 4x8 transposition
            var x = Simd.ZipLow(Simd.ZipLow(Simd.Load4(a, o), Simd.Load4(a, o + 4 * stride)), Simd.ZipLow(Simd.Load4(a, o + 2 * stride), Simd.Load4(a, o + 6 * stride)));
            var y = Simd.ZipLow(Simd.ZipLow(Simd.Load4(a, o + stride), Simd.Load4(a, o + 5 * stride)), Simd.ZipLow(Simd.Load4(a, o + 3 * stride), Simd.Load4(a, o + 7 * stride)));
            Vector128<byte> lo = Simd.ZipLow(x, y), hi = Simd.ZipHigh(x, y);
            (p1, p0) = (Vector128.WidenLower(lo).AsInt16(), Vector128.WidenUpper(lo).AsInt16());
            (q0, q1) = (Vector128.WidenLower(hi).AsInt16(), Vector128.WidenUpper(hi).AsInt16());
        }
        else
        {
            Vector128<short> r0 = Simd.Load8(a, o).AsInt16(), r1 = Simd.Load8(a, o + stride).AsInt16(), r2 = Simd.Load8(a, o + 2 * stride).AsInt16(), r3 = Simd.Load8(a, o + 3 * stride).AsInt16();
            Vector128<short> r4 = Simd.Load8(a, o + 4 * stride).AsInt16(), r5 = Simd.Load8(a, o + 5 * stride).AsInt16(), r6 = Simd.Load8(a, o + 6 * stride).AsInt16(), r7 = Simd.Load8(a, o + 7 * stride).AsInt16();
            Vector128<short> x = Simd.ZipLow(r0, r4), y = Simd.ZipLow(r2, r6), z = Simd.ZipLow(r1, r5), w = Simd.ZipLow(r3, r7);
            Vector128<short> xl = Simd.ZipLow(x, y), xh = Simd.ZipHigh(x, y), zl = Simd.ZipLow(z, w), zh = Simd.ZipHigh(z, w);
            (p1, p0, q0, q1) = (Simd.ZipLow(xl, zl), Simd.ZipHigh(xl, zl), Simd.ZipLow(xh, zh), Simd.ZipHigh(xh, zh));
        }
        var delta = ChromaDelta(p1, p0, q0, q1, tc0, tc1);
        p0 += Vector128.AndNot(delta, Two(-(noP & 1), -(noP >> 1)));
        q0 -= Vector128.AndNot(delta, Two(-(noQ & 1), -(noQ >> 1)));
        o += T.Size;
        if (T.Size == 1)
        {
            var v = Simd.PackUs(p0, q0);
            var pairs = Simd.ZipLow(v, Sse2.ShiftRightLogical128BitLane(v, 8)).AsUInt64();
            ulong lo = pairs.ToScalar(), hi = pairs.GetElement(1);
            for (int i = 0; i < 4; i++, o += stride, lo >>= 16) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(o, 2), (ushort)lo);
            for (int i = 0; i < 4; i++, o += stride, hi >>= 16) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(a.AsSpan(o, 2), (ushort)hi);
        }
        else
        {
            var max = Vector128.Create((short)MaxValue);
            p0 = Vector128.Min(Vector128.Max(p0, Vector128<short>.Zero), max);
            q0 = Vector128.Min(Vector128.Max(q0, Vector128<short>.Zero), max);
            Vector128<byte> lo = Simd.ZipLow(p0, q0).AsByte(), hi = Simd.ZipHigh(p0, q0).AsByte();
            for (int i = 0; i < 4; i++, o += stride, lo = Sse2.ShiftRightLogical128BitLane(lo, 4)) Simd.Store4(a, o, lo);
            for (int i = 0; i < 4; i++, o += stride, hi = Sse2.ShiftRightLogical128BitLane(hi, 4)) Simd.Store4(a, o, hi);
        }
    }

    // ------------------------------------------------------------------ SAO

    /// <summary>Looks up the offset of every sample: bands (two tables of 16) or edge categories (one table).</summary>
    private interface ISao
    {
        static abstract Vector256<sbyte> Offsets8(Vector256<byte> v, Vector256<byte> a, Vector256<byte> b, Vector256<sbyte> t0, Vector256<sbyte> t1);
        static abstract Vector256<short> Offsets16(Vector256<short> v, Vector256<short> a, Vector256<short> b, Vector256<sbyte> t0, Vector256<sbyte> t1);
        static abstract bool Neighbours { get; }
    }

    private readonly struct SaoBandOp : ISao
    {
        public static bool Neighbours => false;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<sbyte> Offsets8(Vector256<byte> v, Vector256<byte> a, Vector256<byte> b, Vector256<sbyte> t0, Vector256<sbyte> t1)
        {
            var i = v >>> 3; // an index with the top bit set gives 0
            return Avx2.Shuffle(t0, (i + Vector256.Create((byte)0x70)).AsSByte()) | Avx2.Shuffle(t1, (i - Vector256.Create((byte)16)).AsSByte());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Offsets16(Vector256<short> v, Vector256<short> a, Vector256<short> b, Vector256<sbyte> t0, Vector256<sbyte> t1)
        {
            var i = ((v >>> (T.Depth - 5)) | Vector256.Create(unchecked((short)0x8000))).AsByte();
            return (Avx2.Shuffle(t0, Avx2.Add(i, Vector256.Create((short)0x70).AsByte()).AsSByte()) |
                Avx2.Shuffle(t1, Avx2.Subtract(i, Vector256.Create((short)16).AsByte()).AsSByte())).AsInt16() << 8 >> 8;
        }
    }

    private readonly struct SaoEdgeOp : ISao
    {
        public static bool Neighbours => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<sbyte> Offsets8(Vector256<byte> v, Vector256<byte> a, Vector256<byte> b, Vector256<sbyte> t0, Vector256<sbyte> t1)
        {
            var top = Vector256.Create((byte)0x80);
            Vector256<sbyte> s = (v ^ top).AsSByte(), sa = (a ^ top).AsSByte(), sb = (b ^ top).AsSByte();
            var i = Vector256.GreaterThan(sa, s) - Vector256.GreaterThan(s, sa) + Vector256.GreaterThan(sb, s) - Vector256.GreaterThan(s, sb);
            return Avx2.Shuffle(t0, i + Vector256.Create((sbyte)2));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Offsets16(Vector256<short> v, Vector256<short> a, Vector256<short> b, Vector256<sbyte> t0, Vector256<sbyte> t1)
        {
            var i = Vector256.GreaterThan(a, v) - Vector256.GreaterThan(v, a) + Vector256.GreaterThan(b, v) - Vector256.GreaterThan(v, b);
            return Avx2.Shuffle(t0, (i + Vector256.Create((short)2)).AsSByte()).AsInt16() << 8 >> 8;
        }
    }

    private static void SaoSimd<TOp>(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, Vector256<sbyte> t0, Vector256<sbyte> t1, int nb,
        int w, int h) where TOp : struct, ISao
    {
        for (int y = 0; y < h; y++, off += stride, srcOff += srcStride)
            if (T.Size == 1)
            {
                var top = Vector256.Create((byte)0x80);
                for (int x = 0; x < w; x += 32)
                {
                    int o = srcOff + x;
                    var v = Vector256.Create(new ReadOnlySpan<byte>(src, o, 32));
                    Vector256<byte> a = v, b = v;
                    if (TOp.Neighbours)
                    {
                        a = Vector256.Create(new ReadOnlySpan<byte>(src, o + nb, 32));
                        b = Vector256.Create(new ReadOnlySpan<byte>(src, o - nb, 32));
                    }
                    v = Avx2.AddSaturate((v ^ top).AsSByte(), TOp.Offsets8(v, a, b, t0, t1)).AsByte() ^ top;
                    int n = w - x, d = off + x;
                    if (n >= 32)
                    {
                        v.CopyTo(new Span<byte>(dst, d, 32));
                        continue;
                    }
                    var part = v.GetLower();
                    if (n >= 16)
                    {
                        Simd.Store16(dst, d, part);
                        part = v.GetUpper();
                        n -= 16;
                        d += 16;
                    }
                    StoreTail(dst, d, part, n);
                }
            }
            else
                for (int x = 0; x < w; x += 16)
                {
                    int o = srcOff + 2 * x;
                    var v = Load(src, o);
                    Vector256<short> a = v, b = v;
                    if (TOp.Neighbours)
                    {
                        a = Load(src, o + nb);
                        b = Load(src, o - nb);
                    }
                    v += TOp.Offsets16(v, a, b, t0, t1);
                    int n = w - x;
                    if ((n & 1) != 0 && n < 16)
                    {
                        v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)MaxValue));
                        for (int i = 0; i < n; i++) T.Set(dst, off + 2 * (x + i), v[i]);
                    }
                    else StoreClipped(dst, off + 2 * x, v, n);
                }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTail(byte[] dst, int d, Vector128<byte> v, int n)
    {
        if (n == 0) return;
        StorePart(dst, d, v, n);
        if ((n & 1) != 0) dst[d + n - 1] = v.GetElement(n - 1);
    }

    private static void SaoBandSimd(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> table, int w, int h)
    {
        Span<sbyte> t = stackalloc sbyte[32];
        for (int i = 0; i < 32; i++) t[i] = (sbyte)table[i];
        Vector128<sbyte> lo = Vector128.Create((ReadOnlySpan<sbyte>)t), hi = Vector128.Create((ReadOnlySpan<sbyte>)t[16..]);
        SaoSimd<SaoBandOp>(dst, off, stride, src, srcOff, srcStride, Vector256.Create(lo, lo), Vector256.Create(hi, hi), 0, w, h);
    }

    private static void SaoEdgeSimd(byte[] dst, int off, int stride, byte[] src, int srcOff, int srcStride, ReadOnlySpan<short> table, int neighbour, int w, int h)
    {
        var t = Vector128.Create((sbyte)table[0], (sbyte)table[1], (sbyte)table[2], (sbyte)table[3], (sbyte)table[4], 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        SaoSimd<SaoEdgeOp>(dst, off, stride, src, srcOff, srcStride, Vector256.Create(t, t), Vector256<sbyte>.Zero, neighbour, w, h);
    }
}
