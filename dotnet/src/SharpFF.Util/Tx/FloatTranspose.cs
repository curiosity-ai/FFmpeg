// Shared 8x8 transposition of 32 bit samples (float or int) for the audio DSP code.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Util.Tx;

public static class FloatTranspose
{
    /// <summary>dst[j * dstStride + i] = src[i * srcStride + j] for i, j in 0..7.</summary>
    public static void Block8x8<T>(ReadOnlySpan<T> src, int srcStride, Span<T> dst, int dstStride) where T : struct
    {
        if (!Avx.IsSupported)
        {
            for (int i = 0; i < 8; i++)
                for (int j = 0; j < 8; j++) dst[j * dstStride + i] = src[i * srcStride + j];
            return;
        }
        Vector256<float> a0 = Load(src, 0), a1 = Load(src, srcStride), a2 = Load(src, 2 * srcStride), a3 = Load(src, 3 * srcStride);
        Vector256<float> a4 = Load(src, 4 * srcStride), a5 = Load(src, 5 * srcStride), a6 = Load(src, 6 * srcStride), a7 = Load(src, 7 * srcStride);
        var t0 = Avx.UnpackLow(a0, a1).AsDouble();
        var t1 = Avx.UnpackHigh(a0, a1).AsDouble();
        var t2 = Avx.UnpackLow(a2, a3).AsDouble();
        var t3 = Avx.UnpackHigh(a2, a3).AsDouble();
        var t4 = Avx.UnpackLow(a4, a5).AsDouble();
        var t5 = Avx.UnpackHigh(a4, a5).AsDouble();
        var t6 = Avx.UnpackLow(a6, a7).AsDouble();
        var t7 = Avx.UnpackHigh(a6, a7).AsDouble();
        var u0 = Avx.UnpackLow(t0, t2).AsSingle();
        var u1 = Avx.UnpackHigh(t0, t2).AsSingle();
        var u2 = Avx.UnpackLow(t1, t3).AsSingle();
        var u3 = Avx.UnpackHigh(t1, t3).AsSingle();
        var u4 = Avx.UnpackLow(t4, t6).AsSingle();
        var u5 = Avx.UnpackHigh(t4, t6).AsSingle();
        var u6 = Avx.UnpackLow(t5, t7).AsSingle();
        var u7 = Avx.UnpackHigh(t5, t7).AsSingle();
        Store(Avx.Permute2x128(u0, u4, 0x20), dst, 0);
        Store(Avx.Permute2x128(u1, u5, 0x20), dst, dstStride);
        Store(Avx.Permute2x128(u2, u6, 0x20), dst, 2 * dstStride);
        Store(Avx.Permute2x128(u3, u7, 0x20), dst, 3 * dstStride);
        Store(Avx.Permute2x128(u0, u4, 0x31), dst, 4 * dstStride);
        Store(Avx.Permute2x128(u1, u5, 0x31), dst, 5 * dstStride);
        Store(Avx.Permute2x128(u2, u6, 0x31), dst, 6 * dstStride);
        Store(Avx.Permute2x128(u3, u7, 0x31), dst, 7 * dstStride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load<T>(ReadOnlySpan<T> s, int i) where T : struct => Vector256.Create(s.Slice(i, 8)).AsSingle();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<T>(Vector256<float> v, Span<T> d, int i) where T : struct => v.As<float, T>().CopyTo(d.Slice(i, 8));
}
