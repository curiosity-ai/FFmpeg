using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Dsp;

/// <summary>Copies blocks of 1 to 128 bytes per row without a call for each of them.</summary>
internal static class BlockCopy
{
    /// <summary>Copies <paramref name="h"/> rows of <paramref name="n"/> bytes between blocks that do not overlap.</summary>
    public static void Copy(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int n, int h)
    {
        if (n >= 32)
        {
            for (; h > 0; h--, d += dStride, s += sStride)
            {
                var from = new ReadOnlySpan<byte>(src, s, n);
                var to = new Span<byte>(dst, d, n);
                int x = 0;
                for (; x <= n - 32; x += 32) Vector256.Create(from.Slice(x, 32)).CopyTo(to.Slice(x, 32));
                if (x != n) Vector256.Create(from.Slice(n - 32, 32)).CopyTo(to.Slice(n - 32, 32));
            }
        }
        else if (n >= 16)
        {
            for (; h > 0; h--, d += dStride, s += sStride)
            {
                Vector128<byte> a = Simd.Load16(src, s), b = Simd.Load16(src, s + n - 16);
                Simd.Store16(dst, d, a);
                Simd.Store16(dst, d + n - 16, b);
            }
        }
        else if (n >= 8)
        {
            for (; h > 0; h--, d += dStride, s += sStride)
            {
                ulong a = Read8(src, s), b = Read8(src, s + n - 8);
                Write8(dst, d, a);
                Write8(dst, d + n - 8, b);
            }
        }
        else if (n >= 4)
        {
            for (; h > 0; h--, d += dStride, s += sStride)
            {
                uint a = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(src, s, 4)), b = BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(src, s + n - 4, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, d, 4), a);
                BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, d + n - 4, 4), b);
            }
        }
        else
        {
            for (; h > 0; h--, d += dStride, s += sStride)
                for (int x = 0; x < n; x++) dst[d + x] = src[s + x];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read8(byte[] a, int i) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, i, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write8(byte[] a, int i, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, i, 8), v);
}
