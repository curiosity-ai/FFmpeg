// Port of adpcm_ima_qt_compress_sample and its loops of libavcodec/adpcmenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.CPort;

internal partial class AdpcmEnc
{
    /// <summary>One channel's step index and last decoded sample.</summary>
    private struct ImaState(ADPCMChannelStatus c)
    {
        public int Previous = c.prev_sample, Index = c.step_index;

        public readonly void Store(ADPCMChannelStatus c) => (c.prev_sample, c.step_index) = (Previous, (short)Index);

        /// <summary>adpcm_ima_qt_compress_sample. The bits of the difference are random: masks instead of branches.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Encode(int sample, ReadOnlySpan<byte> steps, ReadOnlySpan<byte> changes)
        {
            int delta = sample - Previous, step = S(steps, Index), sign = delta >> 31;
            delta = (delta ^ sign) - sign;
            int difference = delta + (step >> 3);

            int fits = ~(delta - step >> 31), size = fits & 4;
            delta -= step & fits;
            step >>= 1;
            fits = ~(delta - step >> 31);
            size |= fits & 2;
            delta -= step & fits;
            step >>= 1;
            fits = ~(delta - step >> 31);
            size |= fits & 1;
            delta -= step & fits;

            difference -= delta;
            Previous = Math.Clamp(Previous + ((difference ^ sign) - sign), short.MinValue, short.MaxValue);
            Index = Math.Clamp(Index + (sbyte)changes[size], 0, 88);
            return size | sign & 8;
        }
    }

    /// <summary>
    /// Bytes with two samples each, the first in the upper half: neighbours in time with the channels byte by byte if paired,
    /// else simply the next two samples.
    /// </summary>
    private static void c2cs_ima_encode(ADPCMChannelStatus first, ADPCMChannelStatus second, PS16 samples, PU8 dst, int count, int channels, int paired)
    {
        ReadOnlySpan<byte> s = samples.A.AsSpan(samples.O, 2 * count);
        var d = dst.A.AsSpan(dst.O, count + 1 >> 1);
        ReadOnlySpan<byte> steps = ff_adpcm_step_table.Shorts16(89);
        ReadOnlySpan<byte> changes = ff_adpcm_index_table.A.AsSpan(ff_adpcm_index_table.O, 16);
        ImaState left = new(first);
        if (channels == 1)
        {
            for (; s.Length >= 4 && d.Length > 0; s = s[4..], d = d[1..])
                d[0] = (byte)(left.Encode(S(s, 0), steps, changes) << 4 | left.Encode(S(s, 1), steps, changes));
            if (s.Length >= 2) d[0] = (byte)(left.Encode(S(s, 0), steps, changes) << 4);
            left.Store(first);
            return;
        }
        ImaState right = new(second);
        if (paired != 0)
            for (; s.Length >= 8 && d.Length >= 2; s = s[8..], d = d[2..])
            {
                int l = left.Encode(S(s, 0), steps, changes) << 4, r = right.Encode(S(s, 1), steps, changes) << 4;
                d[0] = (byte)(l | left.Encode(S(s, 2), steps, changes));
                d[1] = (byte)(r | right.Encode(S(s, 3), steps, changes));
            }
        else
            for (; s.Length >= 4 && d.Length > 0; s = s[4..], d = d[1..])
                d[0] = (byte)(left.Encode(S(s, 0), steps, changes) << 4 | right.Encode(S(s, 1), steps, changes));
        left.Store(first);
        right.Store(second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int S(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadInt16LittleEndian(s.Slice(2 * i, 2));
}
