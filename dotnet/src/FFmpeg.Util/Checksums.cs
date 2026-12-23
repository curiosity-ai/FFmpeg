// Ports of libavutil/adler32.c and libavutil/crc.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Util;

public static class Adler32
{
    private const uint Base = 65521;

    /// <summary>av_adler32_update (note: FFmpeg's framecrc seeds with 0, zlib with 1).</summary>
    public static uint Update(uint adler, ReadOnlySpan<byte> buf)
    {
        uint s1 = adler & 0xffff, s2 = adler >> 16;
        if (Avx2.IsSupported && buf.Length >= 64)
        {
            var weights = Vector256.Create((sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
                16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
            var ones = Vector256<short>.One;
            while (buf.Length >= 32)
            {
                int blocks = Math.Min(buf.Length / 32, 5552 / 32);
                var chunk = buf[..(blocks * 32)];
                buf = buf[(blocks * 32)..];
                s2 += s1 * (uint)chunk.Length;
                Vector256<uint> a = default, prefix = default, b = default;
                while (chunk.Length >= 32)
                {
                    var v = Vector256.Create(chunk);
                    chunk = chunk[32..];
                    prefix += a;
                    a += Avx2.SumAbsoluteDifferences(v, Vector256<byte>.Zero).AsUInt32();
                    b += Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(v, weights), ones).AsUInt32();
                }
                s1 += Vector256.Sum(a);
                s2 = (uint)((s2 + Vector256.Sum(b) + 32UL * Vector256.Sum(prefix)) % Base);
                s1 %= Base;
            }
        }
        while (!buf.IsEmpty)
        {
            int n = Math.Min(buf.Length, 3800);
            foreach (byte x in buf[..n]) { s1 += x; s2 += s1; }
            s1 %= Base;
            s2 %= Base;
            buf = buf[n..];
        }
        return s2 << 16 | s1;
    }
}

/// <summary>av_crc with slicing-by-4 tables. State/bit order conventions are identical to C.</summary>
public sealed class Crc
{
    private readonly uint[] _t;

    /// <summary>av_crc_init(le, bits, poly).</summary>
    public Crc(bool le, int bits, uint poly)
    {
        _t = new uint[1024];
        for (uint i = 0; i < 256; i++)
        {
            uint c;
            if (le)
            {
                c = i;
                for (int j = 0; j < 8; j++) c = (c >> 1) ^ (poly & (0u - (c & 1)));
                _t[i] = c;
            }
            else
            {
                c = i << 24;
                for (int j = 0; j < 8; j++) c = (c << 1) ^ ((poly << (32 - bits)) & (uint)((int)c >> 31));
                _t[i] = BinaryPrimitivesReverse(c);
            }
        }
        for (int i = 0; i < 256; i++)
            for (int j = 0; j < 3; j++)
                _t[256 * (j + 1) + i] = (_t[256 * j + i] >> 8) ^ _t[_t[256 * j + i] & 0xFF];
    }

    private static uint BinaryPrimitivesReverse(uint v) => System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(v);

    /// <summary>av_crc.</summary>
    public uint Update(uint crc, ReadOnlySpan<byte> buf)
    {
        var t = _t.AsSpan(0, 1024);
        while (buf.Length >= 4)
        {
            crc ^= System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf);
            buf = buf[4..];
            crc = t[(int)(768 + (crc & 0xFF))] ^ t[(int)(512 + (crc >> 8 & 0xFF))] ^ t[(int)(256 + (crc >> 16 & 0xFF))] ^ t[(int)(crc >> 24)];
        }
        foreach (byte b in buf) crc = t[(byte)crc ^ b] ^ (crc >> 8);
        return crc;
    }

    // av_crc_get_table ids
    public static readonly Crc Crc8Atm = new(false, 8, 0x07);
    public static readonly Crc Crc8Ebu = new(false, 8, 0x1D);
    public static readonly Crc Crc16Ansi = new(false, 16, 0x8005);
    public static readonly Crc Crc16Ccitt = new(false, 16, 0x1021);
    public static readonly Crc Crc24Ieee = new(false, 24, 0x864CFB);
    public static readonly Crc Crc32Ieee = new(false, 32, 0x04C11DB7);
    public static readonly Crc Crc32IeeeLe = new(true, 32, 0xEDB88320);
    public static readonly Crc Crc16AnsiLe = new(true, 16, 0xA001);
}
