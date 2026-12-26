// Vectorised sample loops of libavcodec/pcm.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Pcm;

/// <summary>Byte-level PCM conversions. Sources and destinations are raw little-endian sample bytes; dst is as long as needed for src.</summary>
public static class PcmDsp
{
    /// <summary>Flips the top bit of every sample of 1, 2 or 4 bytes (signed/unsigned conversion).</summary>
    public static void FlipSign(ReadOnlySpan<byte> src, Span<byte> dst, int bytesPerSample)
    {
        var x = bytesPerSample switch { 1 => Vector256.Create(0x80808080u), 2 => Vector256.Create(0x80008000u), _ => Vector256.Create(0x80000000u) };
        dst = dst[..src.Length];
        while (src.Length >= 32)
        {
            (Vector256.Create(src).AsUInt32() ^ x).AsByte().CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (int i = 0; i < src.Length; i++) dst[i] = (byte)(src[i] ^ x.AsByte()[i]);
    }

    public static void Swap16(ReadOnlySpan<byte> src, Span<byte> dst, ushort xor = 0)
    {
        dst = dst[..src.Length];
        var x = Vector256.Create(xor).AsByte();
        while (src.Length >= 32)
        {
            var v = Vector256.Create(src).AsUInt16();
            ((v << 8 | v >>> 8).AsByte() ^ x).CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (int i = 0; i + 2 <= src.Length; i += 2)
            BinaryPrimitives.WriteUInt16LittleEndian(dst[i..], (ushort)(BinaryPrimitives.ReadUInt16BigEndian(src[i..]) ^ xor));
    }

    public static void Swap32(ReadOnlySpan<byte> src, Span<byte> dst, uint xor = 0)
    {
        dst = dst[..src.Length];
        var x = Vector256.Create(xor).AsByte();
        while (src.Length >= 32)
        {
            (Vector256.Shuffle(Vector256.Create(src), Vector256.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12,
                19, 18, 17, 16, 23, 22, 21, 20, 27, 26, 25, 24, 31, 30, 29, 28)) ^ x).CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (int i = 0; i + 4 <= src.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(dst[i..], BinaryPrimitives.ReadUInt32BigEndian(src[i..]) ^ xor);
    }

    public static void Swap64(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        dst = dst[..src.Length];
        while (src.Length >= 32)
        {
            Vector256.Shuffle(Vector256.Create(src), Vector256.Create((byte)7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8,
                23, 22, 21, 20, 19, 18, 17, 16, 31, 30, 29, 28, 27, 26, 25, 24)).CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (int i = 0; i + 8 <= src.Length; i += 8)
            BinaryPrimitives.WriteUInt64LittleEndian(dst[i..], BinaryPrimitives.ReadUInt64BigEndian(src[i..]));
    }

    /// <summary>24 bit samples to the top of 32 bit samples; xor = 0x80000000 for unsigned input.</summary>
    public static void Expand24(ReadOnlySpan<byte> src, Span<byte> dst, bool bigEndian, uint xor = 0)
    {
        int n = src.Length / 3;
        src = src[..(n * 3)];
        dst = dst[..(n * 4)];
        var x = Vector256.Create(xor).AsByte();
        // indices >= 32 give zero; both lanes use bytes 0..11 of their own 16 byte load
        var shuf = bigEndian
            ? Vector256.Create((byte)255, 2, 1, 0, 255, 5, 4, 3, 255, 8, 7, 6, 255, 11, 10, 9, 255, 18, 17, 16, 255, 21, 20, 19, 255, 24, 23, 22, 255, 27, 26, 25)
            : Vector256.Create((byte)255, 0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255, 16, 17, 18, 255, 19, 20, 21, 255, 22, 23, 24, 255, 25, 26, 27);
        while (src.Length >= 28)
        {
            var v = Vector256.Create(Vector128.Create(src), Vector128.Create(src[12..]));
            (Vector256.ShuffleNative(v, shuf) & Vector256.Create(0xFFFFFF00u).AsByte() ^ x).CopyTo(dst);
            src = src[24..];
            dst = dst[32..];
        }
        for (int i = 0, j = 0; i + 3 <= src.Length && j + 4 <= dst.Length; i += 3, j += 4)
        {
            uint v = bigEndian ? (uint)(src[i] << 16 | src[i + 1] << 8 | src[i + 2]) : (uint)(src[i] | src[i + 1] << 8 | src[i + 2] << 16);
            BinaryPrimitives.WriteUInt32LittleEndian(dst[j..], v << 8 ^ xor);
        }
    }

    /// <summary>Top 24 bits of 32 bit samples to packed 24 bit.</summary>
    public static void Pack24(ReadOnlySpan<byte> src, Span<byte> dst, bool bigEndian, uint xor = 0)
    {
        int n = src.Length / 4;
        src = src[..(n * 4)];
        dst = dst[..(n * 3)];
        var x = Vector256.Create(xor).AsByte();
        var shuf = bigEndian
            ? Vector256.Create((byte)3, 2, 1, 7, 6, 5, 11, 10, 9, 15, 14, 13, 255, 255, 255, 255, 19, 18, 17, 23, 22, 21, 27, 26, 25, 31, 30, 29, 255, 255, 255, 255)
            : Vector256.Create((byte)1, 2, 3, 5, 6, 7, 9, 10, 11, 13, 14, 15, 255, 255, 255, 255, 17, 18, 19, 21, 22, 23, 25, 26, 27, 29, 30, 31, 255, 255, 255, 255);
        while (dst.Length >= 28)
        {
            var v = Vector256.ShuffleNative(Vector256.Create(src) ^ x, shuf);
            v.GetLower().CopyTo(dst);
            v.GetUpper().CopyTo(dst[12..]);
            src = src[32..];
            dst = dst[24..];
        }
        for (int i = 0, j = 0; i + 4 <= src.Length && j + 3 <= dst.Length; i += 4, j += 3)
        {
            uint v = (BinaryPrimitives.ReadUInt32LittleEndian(src[i..]) ^ xor) >> 8;
            if (bigEndian) (dst[j], dst[j + 1], dst[j + 2]) = ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
            else (dst[j], dst[j + 1], dst[j + 2]) = ((byte)v, (byte)(v >> 8), (byte)(v >> 16));
        }
    }

    /// <summary>8 bit codes to 16 bit samples through a 256 entry table.</summary>
    public static void Lookup(ReadOnlySpan<byte> src, Span<byte> dst, ReadOnlySpan<short> table)
    {
        table = table[..256];
        while (src.Length >= 4 && dst.Length >= 8)
        {
            ulong v = (ushort)table[src[0]] | (ulong)(ushort)table[src[1]] << 16 | (ulong)(ushort)table[src[2]] << 32 | (ulong)(ushort)table[src[3]] << 48;
            BinaryPrimitives.WriteUInt64LittleEndian(dst, v);
            src = src[4..];
            dst = dst[8..];
        }
        for (int i = 0; i < src.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(dst[(2 * i)..], table[src[i]]);
    }

    /// <summary>16 bit samples to companded bytes through a 16384 entry table.</summary>
    public static void Compand(ReadOnlySpan<byte> src, Span<byte> dst, ReadOnlySpan<byte> table)
    {
        table = table[..16384];
        while (src.Length >= 8 && dst.Length >= 4)
        {
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(src) ^ 0x8000800080008000;
            dst[3] = table[(int)(v >> 50)];
            dst[0] = table[(int)(v >> 2) & 16383];
            dst[1] = table[(int)(v >> 18) & 16383];
            dst[2] = table[(int)(v >> 34) & 16383];
            src = src[8..];
            dst = dst[4..];
        }
        for (int i = 0; i < dst.Length; i++) dst[i] = table[(BinaryPrimitives.ReadInt16LittleEndian(src[(2 * i)..]) + 32768) >> 2];
    }

    public static void ScaleFloat(Span<byte> data, float scale)
    {
        while (data.Length >= 32)
        {
            (Vector256.Create((ReadOnlySpan<byte>)data).AsSingle() * scale).AsByte().CopyTo(data);
            data = data[32..];
        }
        for (; data.Length >= 4; data = data[4..]) BinaryPrimitives.WriteSingleLittleEndian(data, BinaryPrimitives.ReadSingleLittleEndian(data) * scale);
    }

    /// <summary>The bits of 0 to 15 in reversed order.</summary>
    private static Vector128<byte> ReversedNibbles => Vector128.Create((byte)0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15);

    /// <summary>D-Cinema audio: the bits of a 16-bit sample in reversed order, 4 bits for sync flags on top and 4 below. By nibbles, 5 samples at a time.</summary>
    public static void PackCinema(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (; src.Length >= 16 && dst.Length >= 16; src = src[10..], dst = dst[15..])
        {
            var x = Vector128.Create(src);
            var low = Vector128.ShuffleNative(ReversedNibbles, x & Vector128.Create((byte)15));
            var high = Vector128.ShuffleNative(ReversedNibbles, x >>> 4) << 4;
            (Vector128.Shuffle(low, Vector128.Create((byte)0, 1, 255, 2, 3, 255, 4, 5, 255, 6, 7, 255, 8, 9, 255, 255))
                | Vector128.Shuffle(high, Vector128.Create((byte)255, 0, 1, 255, 2, 3, 255, 4, 5, 255, 6, 7, 255, 8, 9, 255))).CopyTo(dst);
        }
        for (; src.Length >= 2; src = src[2..], dst = dst[3..])
        {
            int v = (Reverse(src[1]) + (Reverse(src[0]) << 8)) << 4;
            (dst[0], dst[1], dst[2]) = ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }
    }

    /// <summary>The reverse of <see cref="PackCinema"/>.</summary>
    public static void ExpandCinema(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (; src.Length >= 16 && dst.Length >= 16; src = src[15..], dst = dst[10..])
        {
            var x = Vector128.Create(src);
            var low = Vector128.ShuffleNative(ReversedNibbles, x & Vector128.Create((byte)15));
            var high = Vector128.ShuffleNative(ReversedNibbles, x >>> 4) << 4;
            (Vector128.Shuffle(low, Vector128.Create((byte)0, 1, 3, 4, 6, 7, 9, 10, 12, 13, 255, 255, 255, 255, 255, 255))
                | Vector128.Shuffle(high, Vector128.Create((byte)1, 2, 4, 5, 7, 8, 10, 11, 13, 14, 255, 255, 255, 255, 255, 255))).CopyTo(dst);
        }
        for (; src.Length >= 3; src = src[3..], dst = dst[2..])
        {
            int v = (src[0] << 16 | src[1] << 8 | src[2]) >> 4;
            BinaryPrimitives.WriteUInt16LittleEndian(dst, (ushort)(Reverse(v >> 8) + (Reverse(v) << 8)));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Reverse(int b) => (byte)(((ulong)(b & 255) * 0x0202020202 & 0x010884422010) % 1023);
}
