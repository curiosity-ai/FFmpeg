using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Dsp;

/// <summary>Bounds-checked vector loads, stores and the few operations without a portable equivalent.</summary>
internal static class Simd
{
    /// <summary>
    /// Clears a coefficient block with 256 bit stores. Span.Clear uses 512 bit ones, and while those are in flight the CPU runs vector
    /// arithmetic on fewer ports: the transform next to it then takes up to 30 % longer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ClearBlock(Span<short> block)
    {
        while (block.Length >= 16)
        {
            Vector256<short>.Zero.CopyTo(block);
            block = block.Slice(16);
        }
        if (!block.IsEmpty) block.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ClearBlock(Span<int> block)
    {
        while (block.Length >= 8)
        {
            Vector256<int>.Zero.CopyTo(block);
            block = block.Slice(8);
        }
        if (!block.IsEmpty) block.Clear();
    }

    /// <summary>Span.Fill for short runs of bytes, which it stores one by one below the size of its vectors.</summary>
    public static void Fill(Span<byte> d, byte v)
    {
        int n = d.Length;
        if (n >= 16)
        {
            var x = Vector128.Create(v);
            for (int i = 0; i <= n - 16; i += 16) x.CopyTo(d.Slice(i));
            x.CopyTo(d.Slice(n - 16));
        }
        else if (n >= 8)
        {
            ulong x = v * 0x0101010101010101UL;
            BinaryPrimitives.WriteUInt64LittleEndian(d, x);
            BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(n - 8), x);
        }
        else if (n >= 4)
        {
            uint x = v * 0x01010101U;
            BinaryPrimitives.WriteUInt32LittleEndian(d, x);
            BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(n - 4), x);
        }
        else
            for (int i = 0; i < d.Length; i++) d[i] = v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Load16(byte[] a, int i) => Vector128.Create(new ReadOnlySpan<byte>(a, i, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Load8(byte[] a, int i) =>
        Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, i, 8))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Load4(byte[] a, int i) =>
        Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(a, i, 4))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store16(byte[] a, int i, Vector128<byte> v) => v.CopyTo(new Span<byte>(a, i, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store8(byte[] a, int i, Vector128<byte> v) =>
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, i, 8), v.AsUInt64().ToScalar());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store4(byte[] a, int i, Vector128<byte> v) =>
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(a, i, 4), v.AsUInt32().ToScalar());

    /// <summary>Zero extends 16 bytes to 16 bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Widen16(Vector128<byte> v)
    {
        if (Avx2.IsSupported) return Avx2.ConvertToVector256Int16(v);
        var (lo, hi) = Vector128.Widen(v);
        return Vector256.Create(lo, hi).AsInt16();
    }

    /// <summary>Zero extends the low 8 bytes to 16 bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> Widen8(Vector128<byte> v) => Vector128.WidenLower(v).AsInt16();

    /// <summary>Zero extends the low 8 bytes to 32 bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Widen8To32(Vector128<byte> v)
    {
        if (Avx2.IsSupported) return Avx2.ConvertToVector256Int32(v);
        var (lo, hi) = Vector128.Widen(Vector128.WidenLower(v));
        return Vector256.Create(lo, hi).AsInt32();
    }

    /// <summary>Shuffles the bytes of each half; an index of 255 gives 0, other indices are below 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> ShuffleLanes(Vector256<byte> v, Vector256<byte> order) => Avx2.IsSupported ? Avx2.Shuffle(v, order)
        : Vector256.Create(Vector128.Shuffle(v.GetLower(), order.GetLower()), Vector128.Shuffle(v.GetUpper(), order.GetUpper()));

    /// <summary>Narrows signed 16 bit to bytes with unsigned saturation.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> PackUs(Vector256<short> v) => PackUs(v.GetLower(), v.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> PackUs(Vector128<short> lo, Vector128<short> hi)
    {
        if (Sse2.IsSupported) return Sse2.PackUnsignedSaturate(lo, hi);
        var max = Vector128.Create((short)255);
        return Vector128.Narrow(Vector128.Clamp(lo, Vector128<short>.Zero, max).AsUInt16(), Vector128.Clamp(hi, Vector128<short>.Zero, max).AsUInt16());
    }

    /// <summary>Narrows signed 32 bit to 16 bit with signed saturation.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> PackSs(Vector128<int> lo, Vector128<int> hi)
    {
        if (Sse2.IsSupported) return Sse2.PackSignedSaturate(lo, hi);
        Vector128<int> min = Vector128.Create((int)short.MinValue), max = Vector128.Create((int)short.MaxValue);
        return Vector128.Narrow(Vector128.Clamp(lo, min, max), Vector128.Clamp(hi, min, max));
    }

    /// <summary>(a + b + 1) >> 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Average(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.Average(a, b);
        return (a | b) - (((a ^ b) >>> 1) & Vector128.Create((byte)0x7F));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> AddSaturate(Vector256<short> a, Vector256<short> b) =>
        Avx2.IsSupported ? Avx2.AddSaturate(a, b) : Vector256.Create(AddSaturate(a.GetLower(), b.GetLower()), AddSaturate(a.GetUpper(), b.GetUpper()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> AddSaturate(Vector128<short> a, Vector128<short> b) => Vector128.AddSaturate(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> ZipLow(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b)
            : Vector128.Shuffle(Vector128.Create(a.GetLower(), b.GetLower()), Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> ZipHigh(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
            : Vector128.Shuffle(Vector128.Create(a.GetUpper(), b.GetUpper()), Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> ZipLow(Vector128<short> a, Vector128<short> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b)
            : Vector128.Shuffle(Vector128.Create(a.GetLower(), b.GetLower()), Vector128.Create((short)0, 4, 1, 5, 2, 6, 3, 7));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<short> ZipHigh(Vector128<short> a, Vector128<short> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
            : Vector128.Shuffle(Vector128.Create(a.GetUpper(), b.GetUpper()), Vector128.Create((short)0, 4, 1, 5, 2, 6, 3, 7));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> ZipLow(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b) : Vector128.Create(a[0], b[0], a[1], b[1]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> ZipHigh(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : Vector128.Create(a[2], b[2], a[3], b[3]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> Low64(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a.AsInt64(), b.AsInt64()).AsInt32() : Vector128.Create(a.GetLower(), b.GetLower());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> High64(Vector128<int> a, Vector128<int> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a.AsInt64(), b.AsInt64()).AsInt32() : Vector128.Create(a.GetUpper(), b.GetUpper());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Transpose4(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        var t0 = ZipLow(a, b);
        var t1 = ZipHigh(a, b);
        var t2 = ZipLow(c, d);
        var t3 = ZipHigh(c, d);
        a = Low64(t0, t2);
        b = High64(t0, t2);
        c = Low64(t1, t3);
        d = High64(t1, t3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Transpose8(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3,
        ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7)
    {
        Vector128<int> a0 = ZipLow(r0, r1).AsInt32(), a1 = ZipHigh(r0, r1).AsInt32(), a2 = ZipLow(r2, r3).AsInt32(), a3 = ZipHigh(r2, r3).AsInt32();
        Vector128<int> a4 = ZipLow(r4, r5).AsInt32(), a5 = ZipHigh(r4, r5).AsInt32(), a6 = ZipLow(r6, r7).AsInt32(), a7 = ZipHigh(r6, r7).AsInt32();
        Vector128<int> b0 = ZipLow(a0, a2), b1 = ZipHigh(a0, a2), b2 = ZipLow(a4, a6), b3 = ZipHigh(a4, a6);
        Vector128<int> b4 = ZipLow(a1, a3), b5 = ZipHigh(a1, a3), b6 = ZipLow(a5, a7), b7 = ZipHigh(a5, a7);
        r0 = Low64(b0, b2).AsInt16();
        r1 = High64(b0, b2).AsInt16();
        r2 = Low64(b1, b3).AsInt16();
        r3 = High64(b1, b3).AsInt16();
        r4 = Low64(b4, b6).AsInt16();
        r5 = High64(b4, b6).AsInt16();
        r6 = Low64(b5, b7).AsInt16();
        r7 = High64(b5, b7).AsInt16();
    }

    /// <summary>pmaddwd for 256 bits: sums of the products of neighbouring pairs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> MulAddPairs(Vector256<short> a, Vector256<short> b) => Avx2.IsSupported ? Avx2.MultiplyAddAdjacent(a, b)
        : Vector256.Create(MulAddPairs(a.GetLower(), b.GetLower()), MulAddPairs(a.GetUpper(), b.GetUpper()));

    /// <summary>a * x + b * y for interleaved 16 bit pairs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> MulAddPairs(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyAddAdjacent(a, b);
        var lo = Vector128.WidenLower(a) * Vector128.WidenLower(b);
        var hi = Vector128.WidenUpper(a) * Vector128.WidenUpper(b);
        return Vector128.Create(lo[0] + lo[1], lo[2] + lo[3], hi[0] + hi[1], hi[2] + hi[3]);
    }
}

/// <summary>
/// Sample storage of a decoder working on byte planes. All offsets are in bytes; samples deeper than 8 bits are 16 bit
/// little endian. Implemented by empty structs so that every depth gets its own specialised code.
/// </summary>
internal interface IPixel
{
    static abstract int Depth { get; }
    /// <summary>Bytes per sample.</summary>
    static abstract int Size { get; }
    static abstract int Get(byte[] a, int i);
    /// <summary>Stores the low bits, without clipping.</summary>
    static abstract void Set(byte[] a, int i, int v);
    static abstract void Put4(byte[] a, int i, int v0, int v1, int v2, int v3);
    static abstract Vector128<int> Load4(byte[] a, int i);
    static abstract Vector256<int> Load8(byte[] a, int i);
    /// <summary>Clips to the sample range and stores.</summary>
    static abstract void Store4(byte[] a, int i, Vector128<int> v);
    static abstract void Store8(byte[] a, int i, Vector256<int> v);
}

internal readonly struct Px8 : IPixel
{
    public static int Depth => 8;
    public static int Size => 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(byte[] a, int i) => a[i];
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(byte[] a, int i, int v) => a[i] = (byte)v;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put4(byte[] a, int i, int v0, int v1, int v2, int v3) =>
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(a, i, 4), (uint)(v0 | v1 << 8 | v2 << 16 | v3 << 24));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> Load4(byte[] a, int i)
    {
        var v = Simd.Load4(a, i);
        return Sse41.IsSupported ? Sse41.ConvertToVector128Int32(v) : Vector128.WidenLower(Vector128.WidenLower(v)).AsInt32();
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Load8(byte[] a, int i) => Simd.Widen8To32(Simd.Load8(a, i));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store4(byte[] a, int i, Vector128<int> v)
    {
        var s = Simd.PackSs(v, v);
        Simd.Store4(a, i, Simd.PackUs(s, s));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store8(byte[] a, int i, Vector256<int> v)
    {
        var s = Simd.PackSs(v.GetLower(), v.GetUpper());
        Simd.Store8(a, i, Simd.PackUs(s, s));
    }
}

internal static class Px16
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(byte[] a, int i) => BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(a, i, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(byte[] a, int i, int v) => BinaryPrimitives.WriteUInt16LittleEndian(new Span<byte>(a, i, 2), (ushort)v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put4(byte[] a, int i, int v0, int v1, int v2, int v3) =>
        BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, i, 8), (uint)(v0 | v1 << 16) | (ulong)(uint)(v2 | v3 << 16) << 32);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> Load4(byte[] a, int i) => Vector128.WidenLower(Simd.Load8(a, i).AsUInt16()).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Load8(byte[] a, int i)
    {
        var v = Simd.Load16(a, i).AsUInt16();
        return Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt32();
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store4(byte[] a, int i, Vector128<int> v, int max)
    {
        v = Vector128.Clamp(v, Vector128<int>.Zero, Vector128.Create(max));
        Simd.Store8(a, i, Vector128.Narrow(v, v).AsByte());
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store8(byte[] a, int i, Vector256<int> v, int max)
    {
        v = Vector256.Clamp(v, Vector256<int>.Zero, Vector256.Create(max));
        Simd.Store16(a, i, Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte());
    }
}

internal readonly struct Px9 : IPixel
{
    public static int Depth => 9;
    public static int Size => 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(byte[] a, int i) => Px16.Get(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(byte[] a, int i, int v) => Px16.Set(a, i, v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put4(byte[] a, int i, int v0, int v1, int v2, int v3) => Px16.Put4(a, i, v0, v1, v2, v3);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Load4(byte[] a, int i) => Px16.Load4(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Load8(byte[] a, int i) => Px16.Load8(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store4(byte[] a, int i, Vector128<int> v) => Px16.Store4(a, i, v, (1 << 9) - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store8(byte[] a, int i, Vector256<int> v) => Px16.Store8(a, i, v, (1 << 9) - 1);
}

internal readonly struct Px10 : IPixel
{
    public static int Depth => 10;
    public static int Size => 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(byte[] a, int i) => Px16.Get(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(byte[] a, int i, int v) => Px16.Set(a, i, v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put4(byte[] a, int i, int v0, int v1, int v2, int v3) => Px16.Put4(a, i, v0, v1, v2, v3);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Load4(byte[] a, int i) => Px16.Load4(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Load8(byte[] a, int i) => Px16.Load8(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store4(byte[] a, int i, Vector128<int> v) => Px16.Store4(a, i, v, (1 << 10) - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store8(byte[] a, int i, Vector256<int> v) => Px16.Store8(a, i, v, (1 << 10) - 1);
}

internal readonly struct Px12 : IPixel
{
    public static int Depth => 12;
    public static int Size => 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(byte[] a, int i) => Px16.Get(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(byte[] a, int i, int v) => Px16.Set(a, i, v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put4(byte[] a, int i, int v0, int v1, int v2, int v3) => Px16.Put4(a, i, v0, v1, v2, v3);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Load4(byte[] a, int i) => Px16.Load4(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Load8(byte[] a, int i) => Px16.Load8(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store4(byte[] a, int i, Vector128<int> v) => Px16.Store4(a, i, v, (1 << 12) - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store8(byte[] a, int i, Vector256<int> v) => Px16.Store8(a, i, v, (1 << 12) - 1);
}

internal readonly struct Px14 : IPixel
{
    public static int Depth => 14;
    public static int Size => 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Get(byte[] a, int i) => Px16.Get(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Set(byte[] a, int i, int v) => Px16.Set(a, i, v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put4(byte[] a, int i, int v0, int v1, int v2, int v3) => Px16.Put4(a, i, v0, v1, v2, v3);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector128<int> Load4(byte[] a, int i) => Px16.Load4(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector256<int> Load8(byte[] a, int i) => Px16.Load8(a, i);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store4(byte[] a, int i, Vector128<int> v) => Px16.Store4(a, i, v, (1 << 14) - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Store8(byte[] a, int i, Vector256<int> v) => Px16.Store8(a, i, v, (1 << 14) - 1);
}
