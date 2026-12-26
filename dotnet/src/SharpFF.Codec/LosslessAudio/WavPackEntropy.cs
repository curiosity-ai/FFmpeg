// Port of wv_get_value of libavcodec/wavpack.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

internal struct WavPackChannel
{
    public int Median0, Median1, Median2, SlowLevel, ErrorLimit;
    public uint BitrateAcc, BitrateDelta;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Dec0() => Median0 -= (Median0 + 126) / 128 * 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Dec1() => Median1 -= (Median1 + 62) / 64 * 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Dec2() => Median2 -= (Median2 + 30) / 32 * 2;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Inc0() => Median0 += (Median0 + 128) / 128 * 5;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Inc1() => Median1 += (Median1 + 64) / 64 * 5;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Inc2() => Median2 += (Median2 + 32) / 32 * 5;
}

internal static class WavPackEntropy
{
    /// <summary>
    /// Decodes residuals until the output is full or the data ends; returns the number of samples (per channel) decoded. Data must be
    /// readable at least 32 bytes behind size. right is empty for mono.
    /// </summary>
    public static int Decode(ReadOnlySpan<byte> data, int size, Span<int> left, Span<int> right, ReadOnlySpan<WavPackChannel> channels, bool hybrid, bool hybridBitrate) =>
        hybrid ? DecodeHybrid(data, size, left, right, channels, hybridBitrate) : DecodeLossless(data, size, left, right, channels);

    private static int DecodeLossless(ReadOnlySpan<byte> data, int size, Span<int> left, Span<int> right, ReadOnlySpan<WavPackChannel> channels)
    {
        // only the medians are used; separate locals so that they live in registers
        WavPackChannel c0 = channels[0], c1 = channels[1];
        ulong cache = 0;
        int valid = 0, next = 0, zeroes = 0;
        bool zero = false, one = false, stereo = right.Length != 0, h = false;
        long end = size * 8L;
        if (stereo) right = right[..left.Length];
        for (int i = 0; i < left.Length; i++)
        {
            if (!Value(data, end, ref cache, ref valid, ref next, ref zero, ref one, ref zeroes, ref c0, ref c1, ref c0, ref h, false, false, false, out left[i])) return i;
            if (stereo && !Value(data, end, ref cache, ref valid, ref next, ref zero, ref one, ref zeroes, ref c0, ref c1, ref c1, ref h, false, false, false, out right[i])) return i;
        }
        return left.Length;
    }

    private static int DecodeHybrid(ReadOnlySpan<byte> data, int size, Span<int> left, Span<int> right, ReadOnlySpan<WavPackChannel> channels, bool bitrate)
    {
        WavPackChannel c0 = channels[0], c1 = channels[1];
        ulong cache = 0;
        int valid = 0, next = 0, zeroes = 0;
        bool zero = false, one = false, stereo = right.Length != 0;
        long end = size * 8L;
        for (int i = 0; i < left.Length; i++)
        {
            if (!Value(data, end, ref cache, ref valid, ref next, ref zero, ref one, ref zeroes, ref c0, ref c1, ref c0, ref stereo, true, true, bitrate, out left[i])) return i;
            if (stereo && !Value(data, end, ref cache, ref valid, ref next, ref zero, ref one, ref zeroes, ref c0, ref c1, ref c1, ref stereo, true, false, bitrate, out right[i])) return i;
        }
        return left.Length;
    }

    /// <summary>After this at least 56 bits are valid.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Refill(ReadOnlySpan<byte> data, ref ulong cache, ref int valid, ref int next)
    {
        cache |= BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(next, 8)) << valid;
        next += (63 - valid) >> 3;
        valid |= 56;
    }

    /// <summary>get_unary_0_33.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Unary(ref ulong cache, ref int valid)
    {
        int n = Math.Min(BitOperations.TrailingZeroCount(~cache), 33), used = Math.Min(n + 1, 33);
        cache >>= used;
        valid -= used;
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Read(ref ulong cache, ref int valid, int n)
    {
        uint v = (uint)(cache & ((1UL << n) - 1));
        cache >>= n;
        valid -= n;
        return v;
    }

    /// <summary>The rarely used run length and escape codes: t continues with t - 1 bits. Returns -1 at the end of the data.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LongCode(ReadOnlySpan<byte> data, long end, ref ulong cache, ref int valid, ref int next)
    {
        Refill(data, ref cache, ref valid, ref next);
        int t = Unary(ref cache, ref valid);
        long left = end - (next * 8L - valid);
        if (t < 2) return left < 0 ? -1 : t;
        if (t >= 32 || left < t - 1) return -1;
        Refill(data, ref cache, ref valid, ref next);
        return (int)(Read(ref cache, ref valid, t - 1) | 1u << (t - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Value(ReadOnlySpan<byte> data, long end, ref ulong cache, ref int valid, ref int next, ref bool zero, ref bool one, ref int zeroes,
        ref WavPackChannel c0, ref WavPackChannel c1, ref WavPackChannel c, ref bool stereo, bool hybrid, bool first, bool bitrate, out int value)
    {
        value = 0;
        if ((uint)c0.Median0 < 2 && (uint)c1.Median0 < 2 && !zero && !one)
        {
            if (zeroes != 0)
            {
                if (--zeroes != 0)
                {
                    if (hybrid) c.SlowLevel -= Decay(c.SlowLevel);
                    return true;
                }
            }
            else
            {
                (ulong ca, int va, int ne) = (cache, valid, next); // copies keep the hot locals out of memory
                zeroes = LongCode(data, end, ref ca, ref va, ref ne);
                (cache, valid, next) = (ca, va, ne);
                if (zeroes < 0) return false;
                if (zeroes != 0)
                {
                    c0.Median0 = c0.Median1 = c0.Median2 = c1.Median0 = c1.Median1 = c1.Median2 = 0;
                    if (hybrid) c.SlowLevel -= Decay(c.SlowLevel);
                    return true;
                }
            }
        }

        Refill(data, ref cache, ref valid, ref next);
        int t;
        if (zero)
        {
            t = 0;
            zero = false;
        }
        else
        {
            t = Unary(ref cache, ref valid);
            if (t >= 16)
            {
                if (next * 8L - valid > end) return false;
                if (t == 16)
                {
                    (ulong ca, int va, int ne) = (cache, valid, next);
                    int more = LongCode(data, end, ref ca, ref va, ref ne);
                    (cache, valid, next) = (ca, va, ne);
                    if (more < 0) return false;
                    t += more;
                }
                Refill(data, ref cache, ref valid, ref next);
            }
            if (hybrid && next * 8L - valid > end) return false; // the lossless tail below checks it
            bool odd = (t & 1) != 0;
            t = one ? (t >> 1) + 1 : t >> 1;
            one = odd;
            zero = !odd;
        }
        if (hybrid && first && !UpdateErrorLimit(ref c0, ref c1, stereo, bitrate)) return false;

        int b, add;
        if (t == 0)
        {
            b = 0;
            add = c.Median0 >> 4;
            c.Dec0();
        }
        else
        {
            b = (c.Median0 >> 4) + 1;
            c.Inc0();
            if (t == 1)
            {
                add = c.Median1 >> 4;
                c.Dec1();
            }
            else
            {
                b += (c.Median1 >> 4) + 1;
                add = c.Median2 >> 4;
                c.Inc1();
                if (t == 2) c.Dec2();
                else
                {
                    b += (add + 1) * (t - 2);
                    c.Inc2();
                }
            }
        }

        int ret;
        if (!hybrid || c.ErrorLimit == 0)
        {
            ret = b;
            if (add != 0) // get_tail
            {
                int p = MathUtil.Log2((uint)add);
                uint e = (uint)((1L << (p + 1)) - add - 1), res = Read(ref cache, ref valid, p);
                if ((int)res >= (int)e) res = res * 2 - e + Read(ref cache, ref valid, 1);
                ret += (int)res;
            }
            if (next * 8L - valid >= end) return false;
        }
        else
        {
            int mid = (int)(((uint)b * 2 + (uint)add + 1) >> 1);
            while (add > c.ErrorLimit)
            {
                if (next * 8L - valid >= end) return false;
                if (valid < 8) Refill(data, ref cache, ref valid, ref next);
                if (Read(ref cache, ref valid, 1) != 0)
                {
                    add -= mid - b;
                    b = mid;
                }
                else add = mid - b - 1;
                mid = (int)(((uint)b * 2 + (uint)add + 1) >> 1);
            }
            ret = mid;
            if (valid < 8)
            {
                if (next + 8 > data.Length) return false;
                Refill(data, ref cache, ref valid, ref next);
            }
        }
        int sign = -(int)Read(ref cache, ref valid, 1);
        if (hybrid && bitrate) c.SlowLevel += WavPackMath.Log2((uint)ret) - Decay(c.SlowLevel);
        value = ret ^ sign;
        return true;
    }

    private static int Decay(int a) => (a + 0x80) >> 8;

    private static bool UpdateErrorLimit(ref WavPackChannel c0, ref WavPackChannel c1, bool stereo, bool bitrate)
    {
        if (c0.BitrateAcc > uint.MaxValue - c0.BitrateDelta) return false;
        c0.BitrateAcc += c0.BitrateDelta;
        int br0 = (int)(c0.BitrateAcc >> 16), sl0 = Decay(c0.SlowLevel), br1 = 0, sl1 = 0;
        if (stereo)
        {
            if (c1.BitrateAcc > uint.MaxValue - c1.BitrateDelta) return false;
            c1.BitrateAcc += c1.BitrateDelta;
            (br1, sl1) = ((int)(c1.BitrateAcc >> 16), Decay(c1.SlowLevel));
            if (bitrate)
            {
                int balance = (sl1 - sl0 + br1 + 1) >> 1;
                if (balance > br0) (br1, br0) = (br0 * 2, 0);
                else if (-balance > br0) (br0, br1) = (br0 * 2, 0);
                else (br1, br0) = (br0 + balance, br0 - balance);
            }
        }
        c0.ErrorLimit = Limit(br0, sl0, bitrate);
        if (stereo) c1.ErrorLimit = Limit(br1, sl1, bitrate);
        return true;
    }

    private static int Limit(int br, int sl, bool bitrate) =>
        !bitrate ? WavPackMath.Exp2((short)br) : sl - br > -0x100 ? WavPackMath.Exp2((short)(sl - br + 0x100)) : 0;
}
