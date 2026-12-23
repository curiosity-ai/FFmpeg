// Port of libavcodec/vpx_rac.{c,h} (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace FFmpeg.Codec.CPort;

/// <summary>VPXRangeCoder with the 16 bit refill of C. The data needs FFConst.InputPadding readable bytes behind it.</summary>
internal sealed class VpxRangeCoder
{
    public int High, Bits, Pos, End, EndReached;
    public uint CodeWord;
    public byte[] Buf = [];
}

internal static partial class Lib
{
    /// <summary>ff_vpx_init_range_decoder.</summary>
    public static int VpxInitRangeDecoder(VpxRangeCoder c, HPtr<byte> buf, int size)
    {
        if (size < 1) return ErrInvalidData;
        (c.High, c.Bits, c.Buf, c.Pos, c.End, c.EndReached) = (255, -16, buf.A!, buf.O + 3, buf.O + size, 0);
        c.CodeWord = (uint)(buf[0] << 16 | buf[1] << 8 | buf[2]);
        return 0;
    }

    public static int VpxRacIsEnd(VpxRangeCoder c)
    {
        if (c.End <= c.Pos && c.Bits >= 0) c.EndReached++;
        return c.EndReached > 10 ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VpxRacRenorm(VpxRangeCoder c)
    {
        int shift = BitOperations.LeadingZeroCount((uint)c.High) - 24;
        c.High <<= shift;
        uint w = c.CodeWord << shift;
        int bits = c.Bits + shift;
        if (bits >= 0 && c.Pos < c.End)
        {
            w |= (uint)BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(c.Buf, c.Pos, 2)) << bits;
            c.Pos += 2;
            bits -= 16;
        }
        c.Bits = bits;
        return w;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int VpxRacSplit(VpxRangeCoder c, uint w, int low)
    {
        uint split = (uint)low << 16;
        if (w >= split)
        {
            c.High -= low;
            c.CodeWord = w - split;
            return 1;
        }
        c.High = low;
        c.CodeWord = w;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int VpxRacGetProbBranchy(VpxRangeCoder c, int prob)
    {
        uint w = VpxRacRenorm(c);
        return VpxRacSplit(c, w, 1 + ((c.High - 1) * prob >> 8));
    }

    public static int VpxRacGetProb(VpxRangeCoder c, int prob) => VpxRacGetProbBranchy(c, prob);

    /// <summary>An equiprobable bit; rounds the split differently from a probability of 128.</summary>
    public static int VpxRacGet(VpxRangeCoder c)
    {
        uint w = VpxRacRenorm(c);
        return VpxRacSplit(c, w, c.High + 1 >> 1);
    }
}
