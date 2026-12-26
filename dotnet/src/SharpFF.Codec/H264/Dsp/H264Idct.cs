// Port of libavcodec/h264idct_template.c and h264addpx_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>
/// Inverse transforms on coefficients stored as 32 bit. Every function clears the coefficients it used. The 8 bit variants
/// calculate with 16 bit like the C code and its assembly (h264_idct.asm), so that overflows in damaged streams agree too.
/// </summary>
internal static class H264Idct
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row(ReadOnlySpan<int> b, int i) =>
        Simd.PackSs(Vector128.Create(b.Slice(i, 4)), Vector128.Create(b.Slice(i + 4, 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Row2(ReadOnlySpan<int> b, int i) =>
        Simd.PackSs(Vector128.Create(b.Slice(i, 4)), Vector128.Create(b.Slice(i + 16, 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly4(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3)
    {
        var z0 = r0 + r2;
        var z1 = r0 - r2;
        var z2 = (r1 >> 1) - r3;
        var z3 = r1 + (r3 >> 1);
        r0 = z0 + z3;
        r1 = z1 + z2;
        r2 = z1 - z2;
        r3 = z0 - z3;
    }

    /// <summary>h264_add8x4_idct_sse2: two horizontally adjacent 4x4 blocks of 8 bit video.</summary>
    public static void Add4Pair8(byte[] dst, int o, int stride, int[] coef, int c)
    {
        var blk = coef.AsSpan(c, 32);
        Vector128<short> r0 = Row2(blk, 0), r1 = Row2(blk, 4), r2 = Row2(blk, 8), r3 = Row2(blk, 12);
        Clear16(blk.Slice(0, 16));
        Clear16(blk.Slice(16, 16));
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        // transpose both halves
        Vector128<int> a = Simd.ZipLow(r0, r1).AsInt32(), b = Simd.ZipLow(r2, r3).AsInt32();
        Vector128<int> d = Simd.ZipHigh(r0, r1).AsInt32(), e = Simd.ZipHigh(r2, r3).AsInt32();
        Vector128<int> a0 = Simd.ZipLow(a, b), a1 = Simd.ZipHigh(a, b), d0 = Simd.ZipLow(d, e), d1 = Simd.ZipHigh(d, e);
        r0 = Simd.Low64(a0, d0).AsInt16() + Vector128.Create((short)32);
        r1 = Simd.High64(a0, d0).AsInt16();
        r2 = Simd.Low64(a1, d1).AsInt16();
        r3 = Simd.High64(a1, d1).AsInt16();
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        AddRows8(dst, o, stride, r0, r1);
        AddRows8(dst, o + 2 * stride, stride, r2, r3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRows8(byte[] dst, int o, int stride, Vector128<short> r0, Vector128<short> r1)
    {
        var v = Simd.PackUs(Simd.Widen8(Simd.Load8(dst, o)) + (r0 >> 6), Simd.Widen8(Simd.Load8(dst, o + stride)) + (r1 >> 6)).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(dst.AsSpan(o, 8), v.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(dst.AsSpan(o + stride, 8), v.GetElement(1));
    }

    private static void Add4Px8(byte[] dst, int o, int stride, int[] coef, int c)
    {
        var p01 = Simd.ZipLow(Simd.Load4(dst, o).AsInt32(), Simd.Load4(dst, o + stride).AsInt32());
        var p23 = Simd.ZipLow(Simd.Load4(dst, o + 2 * stride).AsInt32(), Simd.Load4(dst, o + 3 * stride).AsInt32());
        H264Pred.Store4x4(dst.AsSpan(o), stride, Add4x4(Simd.Low64(p01, p23).AsByte(), coef.AsSpan(c, 16)));
    }

    /// <summary>Adds the residual to a block of 4x4 samples in a register.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Add4x4(Vector128<byte> p, Span<int> blk)
    {
        Vector128<short> r01 = Row(blk, 0), r23 = Row(blk, 8);
        Clear16(blk);
        Vector128<short> r0 = r01, r1 = Vector128.Shuffle(r01.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
        Vector128<short> r2 = r23, r3 = Vector128.Shuffle(r23.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        Vector128<int> a = Simd.ZipLow(r0, r1).AsInt32(), b = Simd.ZipLow(r2, r3).AsInt32();
        r0 = Simd.ZipLow(a, b).AsInt16();
        r2 = Simd.ZipHigh(a, b).AsInt16();
        r1 = Vector128.Shuffle(r0.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
        r3 = Vector128.Shuffle(r2.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
        r0 += Vector128.Create((short)32);
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        var d01 = Simd.Low64(r0.AsInt32(), r1.AsInt32()).AsInt16() >> 6;
        var d23 = Simd.Low64(r2.AsInt32(), r3.AsInt32()).AsInt16() >> 6;
        var zero = Vector128<byte>.Zero;
        return Simd.PackUs(Simd.ZipLow(p, zero).AsInt16() + d01, Simd.ZipHigh(p, zero).AsInt16() + d23);
    }

    /// <summary>The same if there is only a DC coefficient.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> AddDc4x4(Vector128<byte> p, int coef)
    {
        int dc = (coef + 32) >> 6;
        // the sum of the sample and either sign of the offset, limited to a byte
        var plus = Vector128.Create((byte)Math.Clamp(dc, 0, 255));
        var minus = Vector128.Create((byte)Math.Clamp(-dc, 0, 255));
        return Vector128.SubtractSaturate(Vector128.AddSaturate(p, plus), minus);
    }

    /// <summary>h264_idct_dc_add8_sse2: the DC of two adjacent blocks.</summary>
    public static void Dc4Pair8(byte[] dst, int o, int stride, int[] coef, int c)
    {
        var d = Vector128.Create((ushort)((coef[c] + 32) >> 6) * 0x0001000100010001UL, (ushort)((coef[c + 16] + 32) >> 6) * 0x0001000100010001UL).AsInt16();
        coef[c] = 0;
        coef[c + 16] = 0;
        for (int i = 0; i < 4; i++, o += stride)
        {
            var v = Simd.Widen8(Simd.Load8(dst, o)) + d;
            Simd.Store8(dst, o, Simd.PackUs(v, v));
        }
    }

    /// <summary>Two horizontally adjacent 4x4 blocks.</summary>
    public static void Add4Pair<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            Add4Pair8(dst, o, stride, coef, c);
            return;
        }
        var blk = coef.AsSpan(c, 32);
        var r0 = LoadPair(blk, 0) + Vector256.Create(32, 0, 0, 0, 32, 0, 0, 0);
        var r1 = LoadPair(blk, 4);
        var r2 = LoadPair(blk, 8);
        var r3 = LoadPair(blk, 12);
        Clear16(blk.Slice(0, 16));
        Clear16(blk.Slice(16, 16));
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        if (Avx2.IsSupported)
        {
            Vector256<long> a = Avx2.UnpackLow(r0, r1).AsInt64(), b = Avx2.UnpackLow(r2, r3).AsInt64(), d = Avx2.UnpackHigh(r0, r1).AsInt64(), e = Avx2.UnpackHigh(r2, r3).AsInt64();
            r0 = Avx2.UnpackLow(a, b).AsInt32();
            r1 = Avx2.UnpackHigh(a, b).AsInt32();
            r2 = Avx2.UnpackLow(d, e).AsInt32();
            r3 = Avx2.UnpackHigh(d, e).AsInt32();
        }
        else
        {
            Vector128<int> a0 = r0.GetLower(), a1 = r1.GetLower(), a2 = r2.GetLower(), a3 = r3.GetLower();
            Vector128<int> b0 = r0.GetUpper(), b1 = r1.GetUpper(), b2 = r2.GetUpper(), b3 = r3.GetUpper();
            Simd.Transpose4(ref a0, ref a1, ref a2, ref a3);
            Simd.Transpose4(ref b0, ref b1, ref b2, ref b3);
            r0 = Vector256.Create(a0, b0);
            r1 = Vector256.Create(a1, b1);
            r2 = Vector256.Create(a2, b2);
            r3 = Vector256.Create(a3, b3);
        }
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        AddRows16(dst, o, stride, r0 >> 6, r1 >> 6, P.Depth);
        AddRows16(dst, o + 2 * stride, stride, r2 >> 6, r3 >> 6, P.Depth);
    }

    /// <summary>The same row of both blocks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> LoadPair(ReadOnlySpan<int> b, int i) => Vector256.Create(Vector128.Create(b.Slice(i, 4)), Vector128.Create(b.Slice(i + 16, 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly4(ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3)
    {
        var z0 = r0 + r2;
        var z1 = r0 - r2;
        var z2 = (r1 >> 1) - r3;
        var z3 = r1 + (r3 >> 1);
        r0 = z0 + z3;
        r1 = z1 + z2;
        r2 = z1 - z2;
        r3 = z0 - z3;
    }

    /// <summary>The DC of two adjacent blocks.</summary>
    public static void Dc4Pair<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            Dc4Pair8(dst, o, stride, coef, c);
            return;
        }
        var d = Vector256.Create(Vector128.Create((coef[c] + 32) >> 6), Vector128.Create((coef[c + 16] + 32) >> 6));
        coef[c] = 0;
        coef[c + 16] = 0;
        AddRows16(dst, o, stride, d, d, P.Depth);
        AddRows16(dst, o + 2 * stride, stride, d, d, P.Depth);
    }

    private static void Add8Px8(byte[] dst, int o, int stride, int[] coef, int c)
    {
        var blk = coef.AsSpan(c, 64);
        Vector128<short> r0 = Row(blk, 0), r1 = Row(blk, 8), r2 = Row(blk, 16), r3 = Row(blk, 24);
        Vector128<short> r4 = Row(blk, 32), r5 = Row(blk, 40), r6 = Row(blk, 48), r7 = Row(blk, 56);
        Clear64(blk);
        Butterfly8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Simd.Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        r0 += Vector128.Create((short)32);
        Butterfly8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        AddRows8(dst, o, stride, r0, r1);
        AddRows8(dst, o + 2 * stride, stride, r2, r3);
        AddRows8(dst, o + 4 * stride, stride, r4, r5);
        AddRows8(dst, o + 6 * stride, stride, r6, r7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly8(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3,
        ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7)
    {
        var a0 = r0 + r4;
        var a2 = r0 - r4;
        var a4 = (r2 >> 1) - r6;
        var a6 = (r6 >> 1) + r2;
        var b0 = a0 + a6;
        var b2 = a2 + a4;
        var b4 = a2 - a4;
        var b6 = a0 - a6;
        var a1 = r5 - r3 - r7 - (r7 >> 1);
        var a3 = r1 + r7 - r3 - (r3 >> 1);
        var a5 = r7 - r1 + r5 + (r5 >> 1);
        var a7 = r3 + r5 + r1 + (r1 >> 1);
        var b1 = (a7 >> 2) + a1;
        var b3 = a3 + (a5 >> 2);
        var b5 = (a3 >> 2) - a5;
        var b7 = a7 - (a1 >> 2);
        r0 = b0 + b7;
        r7 = b0 - b7;
        r1 = b2 + b5;
        r6 = b2 - b5;
        r2 = b4 + b3;
        r5 = b4 - b3;
        r3 = b6 + b1;
        r4 = b6 - b1;
    }

    public static void Add4<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            Add4Px8(dst, o, stride, coef, c);
            return;
        }
        Residual4x4(coef.AsSpan(c, 16), out var r01, out var r23);
        AddRows16(dst, o, stride, r01, P.Depth);
        AddRows16(dst, o + 2 * stride, stride, r23, P.Depth);
    }

    /// <summary>The transform of high bit depth video: two rows in each vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Residual4x4(Span<int> blk, out Vector128<short> r01, out Vector128<short> r23)
    {
        // adding the rounding term in memory would delay the load
        var r0 = Vector128.Create<int>(blk) + Vector128.CreateScalar(32);
        var r1 = Vector128.Create<int>(blk.Slice(4, 4));
        var r2 = Vector128.Create<int>(blk.Slice(8, 4));
        var r3 = Vector128.Create<int>(blk.Slice(12, 4));
        Clear16(blk);
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        Simd.Transpose4(ref r0, ref r1, ref r2, ref r3);
        Butterfly4(ref r0, ref r1, ref r2, ref r3);
        r01 = Simd.PackSs(r0 >> 6, r1 >> 6);
        r23 = Simd.PackSs(r2 >> 6, r3 >> 6);
    }

    /// <summary>Adds the residual to a block of 4x4 samples of 16 bits in a register.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> Add4x4(Vector256<ushort> p, Span<int> blk, int depth)
    {
        Residual4x4(blk, out var r01, out var r23);
        return AddLimited(p, Vector256.Create(r01, r23), depth);
    }

    /// <summary>The same if there is only a DC coefficient.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> AddDc4x4(Vector256<ushort> p, int coef, int depth) =>
        AddLimited(p, Vector256.Create((short)Math.Clamp((coef + 32) >> 6, short.MinValue, short.MaxValue)), depth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> AddLimited(Vector256<ushort> p, Vector256<short> r, int depth) =>
        Vector256.Min(Vector256.Max(Simd.AddSaturate(p.AsInt16(), r), Vector256<short>.Zero), Vector256.Create((short)((1 << depth) - 1))).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly4(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        var z0 = r0 + r2;
        var z1 = r0 - r2;
        var z2 = (r1 >> 1) - r3;
        var z3 = r1 + (r3 >> 1);
        r0 = z0 + z3;
        r1 = z1 + z2;
        r2 = z1 - z2;
        r3 = z0 - z3;
    }

    public static void Dc4<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        var dc = Vector128.Create((coef[c] + 32) >> 6);
        coef[c] = 0;
        if (P.Size == 1)
        {
            for (int i = 0; i < 4; i++, o += stride) P.Store4(dst, o, P.Load4(dst, o) + dc);
            return;
        }
        var d = Simd.PackSs(dc, dc);
        AddRows16(dst, o, stride, d, P.Depth);
        AddRows16(dst, o + 2 * stride, stride, d, P.Depth);
    }

    public static void Dc8<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        int dc = (coef[c] + 32) >> 6;
        coef[c] = 0;
        if (P.Size == 1)
        {
            for (int i = 0; i < 8; i++, o += stride) P.Store8(dst, o, P.Load8(dst, o) + Vector256.Create(dc));
            return;
        }
        for (int i = 0; i < 4; i++, o += 2 * stride) AddRows16(dst, o, stride, Vector256.Create(dc), Vector256.Create(dc), P.Depth);
    }

    /// <summary>Adds the residual to two rows of four samples of more than 8 bits. Its saturation to 16 bits cannot change the clipped sum.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRows16(byte[] dst, int o, int stride, Vector128<short> r, int depth)
    {
        Span<byte> d0 = dst.AsSpan(o, 8), d1 = dst.AsSpan(o + stride, 8);
        var d = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(d0), BinaryPrimitives.ReadUInt64LittleEndian(d1)).AsInt16();
        var v = Vector128.Min(Vector128.Max(Simd.AddSaturate(d, r), Vector128<short>.Zero), Vector128.Create((short)((1 << depth) - 1))).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(d0, v.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(d1, v.GetElement(1));
    }

    /// <summary>The same for two rows of eight samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRows16(byte[] dst, int o, int stride, Vector256<int> r0, Vector256<int> r1, int depth)
    {
        Span<byte> d0 = dst.AsSpan(o, 16), d1 = dst.AsSpan(o + stride, 16);
        var r = Avx2.IsSupported ? Avx2.Permute4x64(Avx2.PackSignedSaturate(r0, r1).AsInt64(), 0xD8).AsInt16()
            : Vector256.Create(Simd.PackSs(r0.GetLower(), r0.GetUpper()), Simd.PackSs(r1.GetLower(), r1.GetUpper()));
        var d = Vector256.Create(Vector128.Create((ReadOnlySpan<byte>)d0), Vector128.Create((ReadOnlySpan<byte>)d1)).AsInt16();
        var v = Vector256.Min(Vector256.Max(Simd.AddSaturate(d, r), Vector256<short>.Zero), Vector256.Create((short)((1 << depth) - 1))).AsByte();
        v.GetLower().CopyTo(d0);
        v.GetUpper().CopyTo(d1);
    }

    /// <summary>As Simd.ClearBlock, but without a call for the remainder, before which the JIT would save all vector registers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Clear16(Span<int> b)
    {
        Vector256<int>.Zero.CopyTo(b);
        Vector256<int>.Zero.CopyTo(b.Slice(8, 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Clear64(Span<int> b)
    {
        Clear16(b.Slice(0, 16));
        Clear16(b.Slice(16, 16));
        Clear16(b.Slice(32, 16));
        Clear16(b.Slice(48, 16));
    }

    public static void Add8<P>(byte[] dst, int o, int stride, int[] coef, int c) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            Add8Px8(dst, o, stride, coef, c);
            return;
        }
        var blk = coef.AsSpan(c, 64);
        var r0 = Vector256.Create<int>(blk) + Vector256.CreateScalar(32);
        var r1 = Vector256.Create<int>(blk.Slice(8, 8));
        var r2 = Vector256.Create<int>(blk.Slice(16, 8));
        var r3 = Vector256.Create<int>(blk.Slice(24, 8));
        var r4 = Vector256.Create<int>(blk.Slice(32, 8));
        var r5 = Vector256.Create<int>(blk.Slice(40, 8));
        var r6 = Vector256.Create<int>(blk.Slice(48, 8));
        var r7 = Vector256.Create<int>(blk.Slice(56, 8));
        Clear64(blk);
        Butterfly8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Transpose8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Butterfly8(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        AddRows16(dst, o, stride, r0 >> 6, r1 >> 6, P.Depth);
        AddRows16(dst, o + 2 * stride, stride, r2 >> 6, r3 >> 6, P.Depth);
        AddRows16(dst, o + 4 * stride, stride, r4 >> 6, r5 >> 6, P.Depth);
        AddRows16(dst, o + 6 * stride, stride, r6 >> 6, r7 >> 6, P.Depth);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly8(ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3,
        ref Vector256<int> r4, ref Vector256<int> r5, ref Vector256<int> r6, ref Vector256<int> r7)
    {
        var a0 = r0 + r4;
        var a2 = r0 - r4;
        var a4 = (r2 >> 1) - r6;
        var a6 = (r6 >> 1) + r2;
        var b0 = a0 + a6;
        var b2 = a2 + a4;
        var b4 = a2 - a4;
        var b6 = a0 - a6;
        var a1 = r5 - r3 - r7 - (r7 >> 1);
        var a3 = r1 + r7 - r3 - (r3 >> 1);
        var a5 = r7 - r1 + r5 + (r5 >> 1);
        var a7 = r3 + r5 + r1 + (r1 >> 1);
        var b1 = (a7 >> 2) + a1;
        var b3 = a3 + (a5 >> 2);
        var b5 = (a3 >> 2) - a5;
        var b7 = a7 - (a1 >> 2);
        r0 = b0 + b7;
        r7 = b0 - b7;
        r1 = b2 + b5;
        r6 = b2 - b5;
        r2 = b4 + b3;
        r5 = b4 - b3;
        r3 = b6 + b1;
        r4 = b6 - b1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8(ref Vector256<int> r0, ref Vector256<int> r1, ref Vector256<int> r2, ref Vector256<int> r3,
        ref Vector256<int> r4, ref Vector256<int> r5, ref Vector256<int> r6, ref Vector256<int> r7)
    {
        if (Avx2.IsSupported)
        {
            var t0 = Avx2.UnpackLow(r0, r1).AsInt64();
            var t1 = Avx2.UnpackHigh(r0, r1).AsInt64();
            var t2 = Avx2.UnpackLow(r2, r3).AsInt64();
            var t3 = Avx2.UnpackHigh(r2, r3).AsInt64();
            var t4 = Avx2.UnpackLow(r4, r5).AsInt64();
            var t5 = Avx2.UnpackHigh(r4, r5).AsInt64();
            var t6 = Avx2.UnpackLow(r6, r7).AsInt64();
            var t7 = Avx2.UnpackHigh(r6, r7).AsInt64();
            var u0 = Avx2.UnpackLow(t0, t2).AsInt32();
            var u1 = Avx2.UnpackHigh(t0, t2).AsInt32();
            var u2 = Avx2.UnpackLow(t1, t3).AsInt32();
            var u3 = Avx2.UnpackHigh(t1, t3).AsInt32();
            var u4 = Avx2.UnpackLow(t4, t6).AsInt32();
            var u5 = Avx2.UnpackHigh(t4, t6).AsInt32();
            var u6 = Avx2.UnpackLow(t5, t7).AsInt32();
            var u7 = Avx2.UnpackHigh(t5, t7).AsInt32();
            r0 = Avx2.Permute2x128(u0, u4, 0x20);
            r1 = Avx2.Permute2x128(u1, u5, 0x20);
            r2 = Avx2.Permute2x128(u2, u6, 0x20);
            r3 = Avx2.Permute2x128(u3, u7, 0x20);
            r4 = Avx2.Permute2x128(u0, u4, 0x31);
            r5 = Avx2.Permute2x128(u1, u5, 0x31);
            r6 = Avx2.Permute2x128(u2, u6, 0x31);
            r7 = Avx2.Permute2x128(u3, u7, 0x31);
            return;
        }
        Vector128<int> a0 = r0.GetLower(), a1 = r1.GetLower(), a2 = r2.GetLower(), a3 = r3.GetLower();
        Vector128<int> b0 = r0.GetUpper(), b1 = r1.GetUpper(), b2 = r2.GetUpper(), b3 = r3.GetUpper();
        Vector128<int> c0 = r4.GetLower(), c1 = r5.GetLower(), c2 = r6.GetLower(), c3 = r7.GetLower();
        Vector128<int> d0 = r4.GetUpper(), d1 = r5.GetUpper(), d2 = r6.GetUpper(), d3 = r7.GetUpper();
        Simd.Transpose4(ref a0, ref a1, ref a2, ref a3);
        Simd.Transpose4(ref b0, ref b1, ref b2, ref b3);
        Simd.Transpose4(ref c0, ref c1, ref c2, ref c3);
        Simd.Transpose4(ref d0, ref d1, ref d2, ref d3);
        r0 = Vector256.Create(a0, c0);
        r1 = Vector256.Create(a1, c1);
        r2 = Vector256.Create(a2, c2);
        r3 = Vector256.Create(a3, c3);
        r4 = Vector256.Create(b0, d0);
        r5 = Vector256.Create(b1, d1);
        r6 = Vector256.Create(b2, d2);
        r7 = Vector256.Create(b3, d3);
    }

    /// <summary>ff_h264_add_pixels4/8: adds the residual without clipping.</summary>
    public static void AddPixels<P>(byte[] dst, int o, int stride, int[] coef, int c, int n) where P : struct, IPixel
    {
        var blk = coef.AsSpan(c, n * n);
        for (int y = 0; y < n; y++, o += stride)
            for (int x = 0; x < n; x++)
                P.Set(dst, o + x * P.Size, P.Get(dst, o + x * P.Size) + blk[y * n + x]);
        blk.Clear();
    }

    private static int Wrap(int v, bool wide) => wide ? v : (short)v;

    /// <summary>ff_h264_luma_dc_dequant_idct: writes the DC of 16 blocks of 16 coefficients.</summary>
    public static void LumaDc(Span<int> output, ReadOnlySpan<int> input, int qmul, bool wide)
    {
        var t = new InlineArray16<int>();
        input = input[..16];
        output = output[..256];
        for (int i = 0; i < 16; i += 4)
        {
            int z0 = input[i] + input[i + 1], z1 = input[i] - input[i + 1], z2 = input[i + 2] - input[i + 3], z3 = input[i + 2] + input[i + 3];
            t[i] = z0 + z3;
            t[i + 1] = z0 - z3;
            t[i + 2] = z1 - z2;
            t[i + 3] = z1 + z2;
        }
        for (int i = 0; i < 4; i++)
        {
            int o = ((i & 1) * 2 + (i >> 1) * 8) * 16;
            int z0 = t[i] + t[8 + i], z1 = t[i] - t[8 + i], z2 = t[4 + i] - t[12 + i], z3 = t[4 + i] + t[12 + i];
            output[o] = Wrap((Wrap(z0 + z3, wide) * qmul + 128) >> 8, wide);
            output[o + 16] = Wrap((Wrap(z1 + z2, wide) * qmul + 128) >> 8, wide);
            output[o + 64] = Wrap((Wrap(z1 - z2, wide) * qmul + 128) >> 8, wide);
            output[o + 80] = Wrap((Wrap(z0 - z3, wide) * qmul + 128) >> 8, wide);
        }
    }

    public static void ChromaDc422(Span<int> b, int qmul, bool wide)
    {
        var t = new InlineArray8<int>();
        for (int i = 0; i < 4; i++)
        {
            t[2 * i] = b[32 * i] + b[32 * i + 16];
            t[2 * i + 1] = b[32 * i] - b[32 * i + 16];
        }
        for (int i = 0; i < 2; i++)
        {
            int o = i * 16;
            int z0 = t[i] + t[4 + i], z1 = t[i] - t[4 + i], z2 = t[2 + i] - t[6 + i], z3 = t[2 + i] + t[6 + i];
            b[o] = Wrap(((z0 + z3) * qmul + 128) >> 8, wide);
            b[32 + o] = Wrap(((z1 + z2) * qmul + 128) >> 8, wide);
            b[64 + o] = Wrap(((z1 - z2) * qmul + 128) >> 8, wide);
            b[96 + o] = Wrap(((z0 - z3) * qmul + 128) >> 8, wide);
        }
    }

    public static void ChromaDc(Span<int> s, int qmul, bool wide)
    {
        int a = s[0], b = s[16], c = s[32], d = s[48];
        int e = a - b;
        a += b;
        b = c - d;
        c += d;
        s[0] = Wrap(((a + c) * qmul) >> 7, wide);
        s[16] = Wrap(((e + b) * qmul) >> 7, wide);
        s[32] = Wrap(((a - c) * qmul) >> 7, wide);
        s[48] = Wrap(((e - b) * qmul) >> 7, wide);
    }
}
