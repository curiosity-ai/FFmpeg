// Port of the float readers and writers of libswscale/input.c and libswscale/output.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.SwScale;

/// <summary>
/// Conversion between float samples and the 16-bit samples libswscale works with internally:
/// <c>lrintf(av_clipf(65535 * x, 0, 65535))</c> on input, <c>x * (1 / 65535f)</c> on output.
/// </summary>
internal static class FloatRows
{
    public const float ToFloat = 1.0f / 65535.0f;

    private static Vector256<byte> Swap32Mask => Vector256.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12,
        3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);

    // av_clipf: a NaN becomes 0
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Quantize(float x)
    {
        x *= 65535.0f;
        x = x > 0.0f ? x : 0.0f;
        x = x < 65535.0f ? x : 65535.0f;
        return (int)MathF.Round(x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Quantize(Vector256<float> x)
    {
        var max = Vector256.Create(65535.0f);
        x = Avx.Min(Avx.Max(x * max, Vector256<float>.Zero), max);
        return Avx.ConvertToVector256Int32(x);
    }

    /// <summary>Eight samples of three planes as 16-bit values minus 32768: r and g in the words of rg, b in the low words of bo.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Words(ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b, int i, out Vector256<short> rg, out Vector256<short> bo)
    {
        var vr = Quantize(Vector256.Create(r.Slice(4 * i, 32)).AsSingle());
        var vg = Quantize(Vector256.Create(g.Slice(4 * i, 32)).AsSingle());
        var vb = Quantize(Vector256.Create(b.Slice(4 * i, 32)).AsSingle());
        var flip = Vector256.Create((ushort)0x8000);
        rg = ((vr | vg << 16).AsUInt16() ^ flip).AsInt16();
        bo = (vb.AsUInt16() ^ flip).AsInt16();
    }

    /// <summary>half2float for values that are clipped to 0..1 afterwards: negative numbers and NaN give 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> HalfToSingle(Vector256<int> h)
    {
        var abs = h & Vector256.Create(0x7fff);
        var normal = ((abs << 13) + Vector256.Create(0x38000000)).AsSingle();
        var small = Avx.ConvertToVector256Single(abs) * Vector256.Create(1.0f / (1 << 24));
        var r = Vector256.ConditionalSelect(Vector256.LessThan(abs, Vector256.Create(0x400)).AsSingle(), small, normal);
        var zero = Vector256.GreaterThan(h, Vector256.Create(0x7c00));
        return Vector256.AndNot(r, zero.AsSingle());
    }

    private static ushort Half16(int h)
    {
        return h > 0x7c00 ? (ushort)0 : (ushort)Quantize((float)BitConverter.UInt16BitsToHalf((ushort)h));
    }

    /// <summary>Converts <paramref name="n"/> consecutive float (or half) samples.</summary>
    public static void ToUInt16(ReadOnlySpan<byte> s, Span<ushort> d, int n, bool half, bool be)
    {
        int i = 0;
        if (half)
        {
            if (Avx2.IsSupported)
                for (; i <= n - 16; i += 16)
                {
                    var v = Vector256.Create(s.Slice(2 * i, 32));
                    if (be) v = Avx2.Shuffle(v, Pixels.Swap16Mask256);
                    var (a, b) = Vector256.Widen(v.AsUInt16());
                    Pack(Quantize(HalfToSingle(a.AsInt32())), Quantize(HalfToSingle(b.AsInt32()))).CopyTo(d.Slice(i));
                }
            for (; i < n; i++) d[i] = Half16(be ? BinaryPrimitives.ReadUInt16BigEndian(s[(2 * i)..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]));
            return;
        }
        if (Avx512BW.IsSupported && !be)
        {
            var (max, order) = (Vector512.Create(65535.0f), Vector512.Create(0L, 2, 4, 6, 1, 3, 5, 7));
            for (; i <= n - 32; i += 32)
            {
                var a = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Vector512.Create(s.Slice(4 * i, 64)).AsSingle() * max, default), max));
                var b = Avx512F.ConvertToVector512Int32(Avx512F.Min(Avx512F.Max(Vector512.Create(s.Slice(4 * i + 64, 64)).AsSingle() * max, default), max));
                Avx512F.PermuteVar8x64(Avx512BW.PackUnsignedSaturate(a, b).AsInt64(), order).AsUInt16().CopyTo(d.Slice(i, 32));
            }
        }
        if (Avx2.IsSupported)
            for (; i <= n - 16; i += 16)
            {
                var a = Vector256.Create(s.Slice(4 * i, 32));
                var b = Vector256.Create(s.Slice(4 * i + 32, 32));
                if (be) (a, b) = (Avx2.Shuffle(a, Swap32Mask), Avx2.Shuffle(b, Swap32Mask));
                Pack(Quantize(a.AsSingle()), Quantize(b.AsSingle())).CopyTo(d.Slice(i));
            }
        for (; i < n; i++) d[i] = (ushort)Quantize(be ? BinaryPrimitives.ReadSingleBigEndian(s[(4 * i)..]) : BinaryPrimitives.ReadSingleLittleEndian(s[(4 * i)..]));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<ushort> Pack(Vector256<int> a, Vector256<int> b) => Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a, b).AsInt64(), 0xD8).AsUInt16();
    }

    /// <summary>Converts little-endian 16-bit samples to float.</summary>
    public static void ToSingle(ReadOnlySpan<byte> s, Span<byte> d, int n, bool be)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            var f = Vector256.Create(ToFloat);
            for (; i <= n - 16; i += 16)
            {
                var (a, b) = Vector256.Widen(Vector256.Create(s.Slice(2 * i, 32)).AsUInt16());
                var x = (Avx.ConvertToVector256Single(a.AsInt32()) * f).AsByte();
                var y = (Avx.ConvertToVector256Single(b.AsInt32()) * f).AsByte();
                if (be) (x, y) = (Avx2.Shuffle(x, Swap32Mask), Avx2.Shuffle(y, Swap32Mask));
                x.CopyTo(d.Slice(4 * i));
                y.CopyTo(d.Slice(4 * i + 32));
            }
        }
        for (; i < n; i++) Write(d, i, BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]) * ToFloat, be);
    }

    /// <summary>Adds <paramref name="offset"/>, clips to 16 bits and converts to float.</summary>
    public static void ToSingle(ReadOnlySpan<int> s, Span<byte> d, int n, int offset, bool be)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            var (f, o) = (Vector256.Create(ToFloat), Vector256.Create(offset));
            for (; i <= n - 8; i += 8) Store(d.Slice(4 * i, 32), Clip16(Vector256.Create(s.Slice(i, 8)) + o), f, be);
        }
        for (; i < n; i++) Write(d, i, Math.Clamp(s[i] + offset, 0, 65535) * ToFloat, be);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Clip16(Vector256<int> v) => Vector256.Min(Vector256.Max(v, Vector256<int>.Zero), Vector256.Create(65535));

    /// <summary>Stores eight 16-bit values as floats; f is 1 / 65535f.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Span<byte> d, Vector256<int> v, Vector256<float> f, bool be)
    {
        var x = (Avx.ConvertToVector256Single(v) * f).AsByte();
        (be ? Avx2.Shuffle(x, Swap32Mask) : x).CopyTo(d);
    }

    public static void Write(Span<byte> d, int i, float v, bool be)
    {
        if (be) BinaryPrimitives.WriteSingleBigEndian(d[(4 * i)..], v); else BinaryPrimitives.WriteSingleLittleEndian(d[(4 * i)..], v);
    }

    /// <summary>fillPlane32 for a float alpha row.</summary>
    public static void FillOne(Span<byte> d, int n, bool be)
    {
        int i = 0;
        var one = Vector256.Create(be ? BinaryPrimitives.ReverseEndianness(BitConverter.SingleToInt32Bits(1.0f)) : BitConverter.SingleToInt32Bits(1.0f)).AsByte();
        for (; i <= n - 8; i += 8) one.CopyTo(d.Slice(4 * i));
        for (; i < n; i++) Write(d, i, 1.0f, be);
    }

    /// <summary>uint_y_to_float_y_wrapper: 8-bit gray to native float.</summary>
    public static void Gray8ToSingle(ReadOnlySpan<byte> s, Span<byte> d, int n)
    {
        const float Mul = 1.0f / 255.0f;
        int i = 0;
        if (Avx2.IsSupported)
        {
            var f = Vector256.Create(Mul);
            for (; i <= n - 16; i += 16)
            {
                var v = Vector128.Create(s.Slice(i, 16));
                (Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(v)) * f).AsByte().CopyTo(d.Slice(4 * i));
                (Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(Sse2.ShiftRightLogical128BitLane(v, 8))) * f).AsByte().CopyTo(d.Slice(4 * i + 32));
            }
        }
        for (; i < n; i++) Write(d, i, s[i] * Mul, false);
    }

    /// <summary>float_y_to_uint_y_wrapper: native float to 8-bit gray; lrintf returns a long that C then cuts to int.</summary>
    public static void SingleToGray8(ReadOnlySpan<byte> s, Span<byte> d, int n)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            var f = Vector256.Create(255.0f);
            for (; i <= n - 16; i += 16)
            {
                var a = Avx.ConvertToVector256Int32(Vector256.Create(s.Slice(4 * i, 32)).AsSingle() * f);
                var b = Avx.ConvertToVector256Int32(Vector256.Create(s.Slice(4 * i + 32, 32)).AsSingle() * f);
                if (((Vector256.Equals(a, Vector256.Create(int.MinValue)) | Vector256.Equals(b, Vector256.Create(int.MinValue)))) != Vector256<int>.Zero)
                {
                    for (int k = i; k < i + 16; k++) d[k] = Gray8(s, k);
                    continue;
                }
                var w = Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsInt16();
                Sse2.PackUnsignedSaturate(w.GetLower(), w.GetUpper()).CopyTo(d.Slice(i));
            }
        }
        for (; i < n; i++) d[i] = Gray8(s, i);

        static byte Gray8(ReadOnlySpan<byte> s, int i)
        {
            float v = MathF.Round(255.0f * BinaryPrimitives.ReadSingleLittleEndian(s[(4 * i)..]));
            long l = MathF.Abs(v) < 9.2e18f ? (long)v : long.MinValue;
            return SharpFF.Util.MathUtil.ClipUInt8((int)l);
        }
    }
}
