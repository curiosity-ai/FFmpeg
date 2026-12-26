// Port of the 4x4 predictors of libavcodec/h264pred_template.c and of ff_h264_idct_add_8 (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>
/// 4x4 intra prediction in a register. All directional modes choose from the same three vectors: the samples around the block, the
/// averages of two and those of three neighbours. So there is no jump that depends on the mode, and a residual can be added before the
/// block is stored.
/// </summary>
internal static partial class H264Pred
{
    private const byte Z = 0x80;

    /// <summary>
    /// For each mode the sources of the 16 samples: in the edge, in the averages of two, in those of three. The edge has the left samples
    /// from the bottom up (the lowest one twice), the corner at 5 and eight samples above, the last one repeated.
    /// </summary>
    private static ReadOnlySpan<byte> Order4x4 =>
    [
        // vertical
        6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9, 6, 7, 8, 9,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        // horizontal
        4, 4, 4, 4, 3, 3, 3, 3, 2, 2, 2, 2, 1, 1, 1, 1,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        // DC: not used
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        // down left
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        6, 7, 8, 9, 7, 8, 9, 10, 8, 9, 10, 11, 9, 10, 11, 12,
        // down right
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        4, 5, 6, 7, 3, 4, 5, 6, 2, 3, 4, 5, 1, 2, 3, 4,
        // vertical right
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        5, 6, 7, 8, Z, Z, Z, Z, Z, 5, 6, 7, Z, Z, Z, Z,
        Z, Z, Z, Z, 4, 5, 6, 7, 3, Z, Z, Z, 2, 4, 5, 6,
        // horizontal down
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        4, Z, Z, Z, 3, Z, 4, Z, 2, Z, 3, Z, 1, Z, 2, Z,
        Z, 4, 5, 6, Z, 3, Z, 4, Z, 2, Z, 3, Z, 1, Z, 2,
        // vertical left
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, Z,
        6, 7, 8, 9, Z, Z, Z, Z, 7, 8, 9, 10, Z, Z, Z, Z,
        Z, Z, Z, Z, 6, 7, 8, 9, Z, Z, Z, Z, 7, 8, 9, 10,
        // horizontal up
        Z, Z, Z, Z, Z, Z, Z, Z, Z, Z, 0, 0, 0, 0, 0, 0,
        3, Z, 2, Z, 2, Z, 1, Z, 1, Z, Z, Z, Z, Z, Z, Z,
        Z, 2, Z, 1, Z, 1, Z, 0, Z, 0, Z, Z, Z, Z, Z, Z,
    ];

    /// <summary>The predicted block, row by row. Reads all samples around it, even if the mode does not need them.</summary>
    /// <param name="b">The plane from the sample to the upper left of the block on.</param>
    /// <param name="topright">Whether the samples above right are available; otherwise the last one above is repeated.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Block4x4(ReadOnlySpan<byte> b, int stride, int mode, bool topright)
    {
        var above = b.Slice(0, 9);
        // Two loads: the samples were just stored by two different blocks, a load of all eight would wait for both to reach the cache.
        uint t0 = BinaryPrimitives.ReadUInt32LittleEndian(above.Slice(1));
        ulong t = t0 | (ulong)(topright ? BinaryPrimitives.ReadUInt32LittleEndian(above.Slice(5)) : (t0 >> 24) * 0x01010101) << 32;
        ulong left = b[4 * stride] * 0x0101UL | (ulong)b[3 * stride] << 16 | (ulong)b[2 * stride] << 24 | (ulong)b[stride] << 32;
        var e = Vector128.Create(left | (ulong)above[0] << 40 | t << 48, t >> 16 | (t >> 56) * 0x0101 << 48).AsByte();
        if (mode is Dc or > HorUp) return Dc4x4(e, mode);
        Filter4x4(e, out var two, out var three);
        var order = Order4x4.Slice(mode * 48, 48);
        return Choose(e, order.Slice(0, 16)) | Choose(two, order.Slice(16, 16)) | Choose(three, order.Slice(32, 16));
    }

    /// <summary>pshufb: zero where the index has its highest bit set.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Choose(Vector128<byte> v, ReadOnlySpan<byte> order) =>
        Ssse3.IsSupported ? Ssse3.Shuffle(v, Vector128.Create(order)) : Vector128.Shuffle(v, Vector128.Create(order));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Dc4x4(Vector128<byte> e, int mode)
    {
        if (mode == Dc128) return Vector128.Create((byte)128);
        // left samples in the bytes 1 to 4, those above in 6 to 9
        ulong lo = e.AsUInt64().ToScalar(), hi = e.AsUInt64().GetElement(1);
        uint left = (uint)(lo >> 8), top = (uint)(lo >> 48) | (uint)hi << 16;
        if (mode == LeftDc) top = left;
        else if (mode == TopDc) left = top;
        ulong pairs = (ulong)((left & 0xFF00FF) + (left >> 8 & 0xFF00FF)) + (top & 0xFF00FF) + (top >> 8 & 0xFF00FF);
        return Vector128.Create((byte)((uint)pairs + (uint)(pairs >> 16) + 4 >> 3 & 0xFF));
    }

    /// <summary>Stores the four rows of a block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store4x4(Span<byte> d, int stride, Vector128<byte> v)
    {
        var x = v.AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(d, x.ToScalar());
        BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(stride), x.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(2 * stride), x.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(3 * stride), x.GetElement(3));
    }

    /// <summary>The first sample, an even number, from which on a mode uses the vectors of <see cref="Order4x4"/>: never more than eight.</summary>
    private static ReadOnlySpan<byte> First4x4 => [6, 0, 0, 6, 0, 2, 0, 6, 0];

    /// <summary><see cref="Order4x4"/> as byte indices of 16 bit samples, relative to the first one.</summary>
    private static readonly byte[] _wideOrder4x4 = WideOrder4x4();

    private static byte[] WideOrder4x4()
    {
        var order = new byte[2 * Order4x4.Length];
        for (int i = 0; i < Order4x4.Length; i++)
        {
            int from = Order4x4[i] == Z ? Z : 2 * (Order4x4[i] - First4x4[i / 48]);
            (order[2 * i], order[2 * i + 1]) = ((byte)from, (byte)(from + 1));
        }
        return order;
    }

    /// <summary>The same as <see cref="Block4x4"/> for 16 bit samples. Only with AVX2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<ushort> WideBlock4x4(ReadOnlySpan<byte> b, int stride, int mode, bool topright, int depth)
    {
        var above = b.Slice(0, 18);
        ulong t0 = BinaryPrimitives.ReadUInt64LittleEndian(above.Slice(2)), t1 = topright ? BinaryPrimitives.ReadUInt64LittleEndian(above.Slice(10)) : (t0 >> 48) * 0x0001000100010001;
        ulong l3 = Sample(b, 4 * stride), l2 = Sample(b, 3 * stride), l1 = Sample(b, 2 * stride), l0 = Sample(b, stride);
        if (mode is Dc or > HorUp)
        {
            ulong left = l0 + l1 + l2 + l3, top = (t0 & 0x0000FFFF0000FFFF) + (t0 >> 16 & 0x0000FFFF0000FFFF);
            top = (uint)top + (top >> 32);
            if (mode == LeftDc) top = left;
            else if (mode == TopDc) left = top;
            return Vector256.Create((ushort)(mode == Dc128 ? 1u << (depth - 1) : (uint)(left + top + 4) >> 3));
        }
        var e = Vector256.Create(l3 * 0x10001 | l2 << 32 | l1 << 48, l0 | (ulong)Sample(b, 0) << 16 | t0 << 32, t0 >> 32 | t1 << 32, t1 >> 32 | (t1 >> 48) * 0x10001 << 32).AsUInt16();
        var next = Avx2.AlignRight(Avx2.Permute2x128(e, e, 0x81), e, 2);
        var after = Avx2.AlignRight(Avx2.Permute2x128(next, next, 0x81), next, 2);
        var two = Avx2.Average(e, next);
        var three = (e + next + next + after + Vector256.Create((ushort)2)) >>> 2;
        var first = Vector256.Create(0, 1, 2, 3, 0, 1, 2, 3) + Vector256.Create(First4x4[mode] >> 1);
        var order = _wideOrder4x4.AsSpan(mode * 96, 96);
        return Choose(e, first, order.Slice(0, 32)) | Choose(two, first, order.Slice(32, 32)) | Choose(three, first, order.Slice(64, 32));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Sample(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(i));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Choose(Vector256<ushort> v, Vector256<int> first, ReadOnlySpan<byte> order) =>
        Avx2.Shuffle(Avx2.PermuteVar8x32(v.AsInt32(), first).AsByte(), Vector256.Create(order)).AsUInt16();

    /// <summary>Stores the four rows of a block of 16 bit samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store4x4(Span<byte> d, int stride, Vector256<ushort> v)
    {
        Vector128<ulong> lo = v.GetLower().AsUInt64(), hi = v.GetUpper().AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(d, lo.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(stride), lo.GetElement(1));
        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(2 * stride), hi.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(3 * stride), hi.GetElement(1));
    }
}
