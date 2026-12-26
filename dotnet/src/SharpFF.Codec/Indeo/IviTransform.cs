// Port of the inverse transforms of libavcodec/ivi_dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Indeo;

/// <summary>What the coefficients of a block are; the numbers are the ones that Indeo 4 uses. The one-dimensional ones transform rows or columns.</summary>
internal enum IviTransformType
{
    Haar8 = 0, HaarRows8 = 1, HaarColumns8 = 2, None8 = 3, Slant8 = 4, SlantRows8 = 5, SlantColumns8 = 6,
    Haar4 = 10, Slant4 = 11, HaarRows4 = 13, HaarColumns4 = 14, SlantRows4 = 15, SlantColumns4 = 16,
}

/// <summary>
/// The inverse transforms of Indeo 4 and 5. Coefficients have 32 bits, the results are cut to 16.
/// Those of 4x4 samples read and write back the 4 samples behind each row too.
/// </summary>
internal static class IviTransform
{
    /// <summary>Writes the block for the coefficients.</summary>
    public static void Apply(IviTransformType type, ReadOnlySpan<int> coefficients, Span<short> to, int pitch)
    {
        if (type >= IviTransformType.Haar4) Apply4(type, coefficients, to, pitch);
        else Apply8(type, coefficients, to, pitch);
    }

    /// <summary>The block for a DC coefficient alone.</summary>
    public static void ApplyDc(IviTransformType type, int dc, Span<short> to, int pitch)
    {
        int size = type >= IviTransformType.Haar4 ? 4 : 8;
        switch (type)
        {
            case IviTransformType.None8 or IviTransformType.SlantRows8 or IviTransformType.SlantColumns8 or IviTransformType.SlantRows4 or IviTransformType.SlantColumns4:
                for (int y = 0; y < size; y++) to.Slice(y * pitch, size).Clear();
                if (type == IviTransformType.None8) to[0] = (short)dc;
                else if (type is IviTransformType.SlantRows8 or IviTransformType.SlantRows4) to[..size].Fill((short)(dc + 1 >> 1));
                else
                    for (int y = 0; y < size; y++) to[y * pitch] = (short)(dc + 1 >> 1);
                break;
            default:
                bool slant = type is IviTransformType.Slant8 or IviTransformType.Slant4;
                var v = Vector128.Create((short)(slant ? dc + 1 >> 1 : dc >> 3));
                if (size == 8)
                    for (int y = 0; y < 8; y++) v.CopyTo(to.Slice(y * pitch, 8));
                else
                    for (int y = 0; y < 4; y++) PutFirst4(to, y * pitch, v);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Load8(ReadOnlySpan<int> s, int row) => Vector256.Create(s.Slice(8 * row, 8));

    private static void Apply8(IviTransformType type, ReadOnlySpan<int> s, Span<short> to, int pitch)
    {
        s = s[..64];
        Vector256<int> v0 = Load8(s, 0), v1 = Load8(s, 1), v2 = Load8(s, 2), v3 = Load8(s, 3), v4 = Load8(s, 4), v5 = Load8(s, 5), v6 = Load8(s, 6), v7 = Load8(s, 7);
        var round = Vector256<int>.Zero;
        switch (type)
        {
            case IviTransformType.Slant8:
                Slant(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Slant(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                round = Vector256<int>.One;
                break;
            case IviTransformType.SlantRows8:
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Slant(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                round = Vector256<int>.One;
                break;
            case IviTransformType.SlantColumns8:
                Slant(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                round = Vector256<int>.One;
                break;
            case IviTransformType.Haar8:
                var scale = Vector256.Create(2, 2, 2, 2, 1, 1, 1, 1);
                v0 *= scale;
                v1 *= scale;
                v2 *= scale;
                v3 *= scale;
                Haar(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                goto case IviTransformType.HaarRows8;
            case IviTransformType.HaarRows8:
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Haar(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                Transpose(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                break;
            case IviTransformType.HaarColumns8:
                Haar(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
                break;
        }
        int shift = round[0];
        Store(to, 0, v0, round, shift);
        Store(to, pitch, v1, round, shift);
        Store(to, 2 * pitch, v2, round, shift);
        Store(to, 3 * pitch, v3, round, shift);
        Store(to, 4 * pitch, v4, round, shift);
        Store(to, 5 * pitch, v5, round, shift);
        Store(to, 6 * pitch, v6, round, shift);
        Store(to, 7 * pitch, v7, round, shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<short> to, int at, Vector256<int> v, Vector256<int> round, int shift)
    {
        v = v + round >> shift;
        Vector128.Narrow(v.GetLower(), v.GetUpper()).CopyTo(to.Slice(at, 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<int>, Vector256<int>) Halves(Vector256<int> a, Vector256<int> b) => (a + b >> 1, a - b >> 1);

    /// <summary>INV_HAAR8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Haar(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3, ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7)
    {
        var (t1, t5) = Halves(v0 + v0, v1 + v1);
        (t1, var t3) = Halves(t1, v2);
        (t5, var t7) = Halves(t5, v3);
        var (s4, s5, s6, s7) = (v4, v5, v6, v7);
        (v0, v1) = Halves(t1, s4);
        (v2, v3) = Halves(t3, s5);
        (v4, v5) = Halves(t5, s6);
        (v6, v7) = Halves(t7, s7);
    }

    /// <summary>IVI_INV_SLANT8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Slant(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3, ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7)
    {
        var (two, four) = (Vector256.Create(2), Vector256.Create(4));
        var t4 = v3 + (v1 * 4 - v3 + four >> 3);
        var t5 = v1 + (four - v1 - v3 * 4 >> 3);
        (var t1, t5) = (v0 + t5, v0 - t5);
        var (t2, t6) = (v4 + v5, v4 - v5);
        var (t7, t3) = (v7 + v6, v7 - v6);
        (t4, var t8) = (t4 + v2, t4 - v2);
        (t1, t2) = (t1 + t2, t1 - t2);
        (t4, t3) = ((t4 + t3 * 2 + two >> 2) + t4, (t4 * 2 - t3 + two >> 2) - t3);
        (t5, t6) = (t5 + t6, t5 - t6);
        (t8, t7) = ((t8 + t7 * 2 + two >> 2) + t8, (t8 * 2 - t7 + two >> 2) - t7);
        (v0, v3) = (t1 + t4, t1 - t4);
        (v1, v2) = (t2 + t3, t2 - t3);
        (v4, v7) = (t5 + t8, t5 - t8);
        (v5, v6) = (t6 + t7, t6 - t7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<int>, Vector256<int>) Zip(Vector256<int> a, Vector256<int> b) => Avx2.IsSupported
        ? (Avx2.UnpackLow(a, b), Avx2.UnpackHigh(a, b))
        : (Vector256.Create(Simd.ZipLow(a.GetLower(), b.GetLower()), Simd.ZipLow(a.GetUpper(), b.GetUpper())),
           Vector256.Create(Simd.ZipHigh(a.GetLower(), b.GetLower()), Simd.ZipHigh(a.GetUpper(), b.GetUpper())));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<int> v0, ref Vector256<int> v1, ref Vector256<int> v2, ref Vector256<int> v3, ref Vector256<int> v4, ref Vector256<int> v5, ref Vector256<int> v6, ref Vector256<int> v7)
    {
        var (a0, a1) = Zip(v0, v2);
        var (a2, a3) = Zip(v1, v3);
        var (a4, a5) = Zip(v4, v6);
        var (a6, a7) = Zip(v5, v7);
        var (b0, b1) = Zip(a0, a2);
        var (b2, b3) = Zip(a1, a3);
        var (b4, b5) = Zip(a4, a6);
        var (b6, b7) = Zip(a5, a7);
        (v0, v4) = (Vector256.Create(b0.GetLower(), b4.GetLower()), Vector256.Create(b0.GetUpper(), b4.GetUpper()));
        (v1, v5) = (Vector256.Create(b1.GetLower(), b5.GetLower()), Vector256.Create(b1.GetUpper(), b5.GetUpper()));
        (v2, v6) = (Vector256.Create(b2.GetLower(), b6.GetLower()), Vector256.Create(b2.GetUpper(), b6.GetUpper()));
        (v3, v7) = (Vector256.Create(b3.GetLower(), b7.GetLower()), Vector256.Create(b3.GetUpper(), b7.GetUpper()));
    }

    private static void Apply4(IviTransformType type, ReadOnlySpan<int> s, Span<short> to, int pitch)
    {
        s = s[..16];
        Vector128<int> v0 = Vector128.Create(s[..4]), v1 = Vector128.Create(s.Slice(4, 4)), v2 = Vector128.Create(s.Slice(8, 4)), v3 = Vector128.Create(s.Slice(12, 4));
        bool slant = type is IviTransformType.Slant4 or IviTransformType.SlantRows4 or IviTransformType.SlantColumns4;
        if (type == IviTransformType.Haar4)
        {
            var scale = Vector128.Create(2, 2, 1, 1);
            v0 *= scale;
            v1 *= scale;
        }
        if (type is not (IviTransformType.SlantRows4 or IviTransformType.HaarRows4))
        {
            if (slant) Slant(ref v0, ref v1, ref v2, ref v3);
            else Haar(ref v0, ref v1, ref v2, ref v3);
        }
        if (type is not (IviTransformType.SlantColumns4 or IviTransformType.HaarColumns4))
        {
            Simd.Transpose4(ref v0, ref v1, ref v2, ref v3);
            if (slant) Slant(ref v0, ref v1, ref v2, ref v3);
            else Haar(ref v0, ref v1, ref v2, ref v3);
            Simd.Transpose4(ref v0, ref v1, ref v2, ref v3);
        }
        if (slant)
        {
            var one = Vector128<int>.One;
            v0 = v0 + one >> 1;
            v1 = v1 + one >> 1;
            v2 = v2 + one >> 1;
            v3 = v3 + one >> 1;
        }
        Vector128<short> a = Vector128.Narrow(v0, v1), b = Vector128.Narrow(v2, v3);
        PutFirst4(to, 0, a);
        PutFirst4(to, pitch, Simd.High64(a.AsInt32(), a.AsInt32()).AsInt16());
        PutFirst4(to, 2 * pitch, b);
        PutFirst4(to, 3 * pitch, Simd.High64(b.AsInt32(), b.AsInt32()).AsInt16());
    }

    public static Vector128<short> First4 => Vector128.Create(-1L, 0).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutFirst4(Span<short> to, int at, Vector128<short> v)
    {
        to = to.Slice(at, 8);
        Vector128.ConditionalSelect(First4, v, Vector128.Create<short>(to)).CopyTo(to);
    }

    /// <summary>INV_HAAR4.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Haar(ref Vector128<int> v0, ref Vector128<int> v1, ref Vector128<int> v2, ref Vector128<int> v3)
    {
        Vector128<int> t0 = v0 + v1 >> 1, t1 = v0 - v1 >> 1, s2 = v2, s3 = v3;
        v0 = t0 + s2 >> 1;
        v1 = t0 - s2 >> 1;
        v2 = t1 + s3 >> 1;
        v3 = t1 - s3 >> 1;
    }

    /// <summary>IVI_INV_SLANT4.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Slant(ref Vector128<int> v0, ref Vector128<int> v1, ref Vector128<int> v2, ref Vector128<int> v3)
    {
        var two = Vector128.Create(2);
        Vector128<int> t1 = v0 + v2, t2 = v0 - v2, t4 = (v1 + v3 * 2 + two >> 2) + v1, t3 = (v1 * 2 - v3 + two >> 2) - v3;
        v0 = t1 + t4;
        v1 = t2 + t3;
        v2 = t2 - t3;
        v3 = t1 - t4;
    }
}
