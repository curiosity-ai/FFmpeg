// Port of MKSCALE16 of libavcodec/rawdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Raw;

/// <summary>Samples of 9 to 15 bits, repeated from the top to fill 16 bits.</summary>
internal static class RawBits
{
    /// <summary>Samples in 16 bits each.</summary>
    public static void Scale(ReadOnlySpan<byte> from, Span<byte> to, int bits, bool bigEndian)
    {
        from = from[..to.Length];
        int i = 0;
        for (; i <= to.Length - 16; i += 16)
        {
            var v = Vector128.Create(from.Slice(i, 16)).AsUInt16();
            if (bigEndian) v = Swap(v);
            v = Scale(v, bits);
            (bigEndian ? Swap(v) : v).AsByte().CopyTo(to.Slice(i, 16));
        }
        for (; i < to.Length - 1; i += 2) Store(to[i..], Scale(bigEndian ? from[i] << 8 | from[i + 1] : from[i] | from[i + 1] << 8, bits), bigEndian);
    }

    /// <summary>Samples without gaps, the first at the top of the first byte.</summary>
    public static void ScalePacked(ReadOnlySpan<byte> from, Span<byte> to, int bits, bool bigEndian)
    {
        // Eight samples are as many bytes as one has bits. Each needs up to three of them, which are moved to the top of 32 bits and then
        // shifted by a multiplication.
        Span<byte> pick = stackalloc byte[32];
        Span<uint> factors = stackalloc uint[8];
        for (int i = 0; i < 8; i++)
        {
            int at = i * bits >> 3;
            (pick[4 * i], pick[4 * i + 1], pick[4 * i + 2], pick[4 * i + 3]) = (255, (byte)(at + 2), (byte)(at + 1), (byte)at);
            if (at + 2 > 15) pick[4 * i + 1] = 255;
            factors[i] = 1u << (i * bits & 7);
        }
        int samples = to.Length / 2, done = ScaleGroups(from, to, bits, bigEndian, Vector128.Create(pick[..16]), Vector128.Create(pick[16..]), Vector128.Create(factors[..4]), Vector128.Create(factors[4..]));
        var reader = new BitReader(from[(done / 8 * bits)..]);
        for (; done < samples; done++) Store(to[(2 * done)..], Scale((int)reader.Read(bits), bits), bigEndian);
    }

    private static int ScaleGroups(ReadOnlySpan<byte> from, Span<byte> to, int bits, bool bigEndian,
        Vector128<byte> pick0, Vector128<byte> pick1, Vector128<uint> factors0, Vector128<uint> factors1)
    {
        int done = 0;
        for (; from.Length >= 16 && to.Length >= 16; from = from[bits..], to = to[16..], done += 8)
        {
            var bytes = Vector128.Create(from[..16]);
            var v = Vector128.Narrow(
                Vector128.ShiftRightLogical(Vector128.Shuffle(bytes, pick0).AsUInt32() * factors0, 32 - bits),
                Vector128.ShiftRightLogical(Vector128.Shuffle(bytes, pick1).AsUInt32() * factors1, 32 - bits));
            v = Scale(v, bits);
            (bigEndian ? Swap(v) : v).AsByte().CopyTo(to);
        }
        return done;
    }

    /// <summary>Reverses the bytes of words of 2 or 4 bytes; what is left behind the last one stays.</summary>
    public static void SwapBytes(ReadOnlySpan<byte> from, Span<byte> to, int size)
    {
        to = to[..from.Length];
        var order = size == 2
            ? Vector128.Create((byte)1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14)
            : Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12);
        int i = 0;
        for (; i <= from.Length - 16; i += 16) Vector128.Shuffle(Vector128.Create(from.Slice(i, 16)), order).CopyTo(to.Slice(i, 16));
        for (; i <= from.Length - size; i += size)
        {
            from.Slice(i, size).CopyTo(to[i..]);
            to.Slice(i, size).Reverse();
        }
        from[i..].CopyTo(to[i..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Scale(Vector128<ushort> v, int bits) => Vector128.ShiftLeft(v, 16 - bits) | Vector128.ShiftRightLogical(v, 2 * bits - 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Swap(Vector128<ushort> v) => Vector128.ShiftLeft(v, 8) | Vector128.ShiftRightLogical(v, 8);

    private static int Scale(int v, int bits) => v << 16 - bits | v >> 2 * bits - 16;

    private static void Store(Span<byte> to, int v, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(to, (ushort)v);
        else BinaryPrimitives.WriteUInt16LittleEndian(to, (ushort)v);
    }
}
