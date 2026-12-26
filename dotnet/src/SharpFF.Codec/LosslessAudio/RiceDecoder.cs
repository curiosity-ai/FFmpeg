// Port of get_sr_golomb_flac / get_ur_golomb_jpegls of libavcodec/golomb.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.LosslessAudio;

internal static class RiceDecoder
{
    /// <summary>
    /// Decodes dst.Length signed Rice codes with parameter k (0..30). <paramref name="data"/> is the buffer br was created on.
    /// False on an invalid code or the end of the data.
    /// </summary>
    public static bool Decode(ReadOnlySpan<byte> data, ref BitReader br, Span<int> dst, int k)
    {
        while (true)
        {
            if (k <= 24)
            {
                int bitPos = br.Position;
                dst = dst[Fast(data, ref bitPos, dst, k)..];
                br.Seek(bitPos);
            }
            if (dst.IsEmpty) return true;
            // long unary run, huge parameter or end of the buffer
            if (!Slow(ref br, k, out dst[0])) return false;
            dst = dst[1..];
        }
    }

    /// <summary>The bit state is kept in locals so that it stays in registers. Returns the number of values stored.</summary>
    private static int Fast(ReadOnlySpan<byte> data, ref int bitPos, Span<int> dst, int k)
    {
        int next = bitPos >> 3, i = 0;
        if ((uint)next + 8 > (uint)data.Length) return 0;
        ulong cache = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(next, 8)) << (bitPos & 7);
        int valid = 56 - (bitPos & 7);
        next += 7;
        while ((uint)i < (uint)dst.Length)
        {
            int z = BitOperations.LeadingZeroCount(cache);
            int len = z + 1 + k;
            if (len > valid)
            {
                if ((uint)next + 8 > (uint)data.Length) break;
                cache |= BinaryPrimitives.ReadUInt64BigEndian(data.Slice(next, 8)) >> valid;
                next += (63 - valid) >> 3;
                valid |= 56;
                z = BitOperations.LeadingZeroCount(cache);
                len = z + 1 + k;
                if (len > valid) break;
            }
            // the terminating 1 bit is extracted together with the k low bits: hence z - 1
            uint u = (uint)(cache << z >> (63 - k)) + (uint)((z - 1) << k);
            cache <<= len;
            valid -= len;
            dst[i++] = (int)(u >> 1) ^ -(int)(u & 1);
        }
        bitPos = next * 8 - valid;
        return i;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Slow(ref BitReader br, int k, out int value)
    {
        value = 0;
        int limit = k > 1 ? (int.MaxValue >> (k - 1)) + 2 : int.MaxValue;
        int z = br.ReadUnaryZeros();
        if (br.BitsLeft < 0 || z > limit - 1) return false;
        uint u = z < limit - 1 ? br.Read(k) + ((uint)z << k) : br.Read(1) + 1;
        value = (int)(u >> 1) ^ -(int)(u & 1);
        return true;
    }
}
