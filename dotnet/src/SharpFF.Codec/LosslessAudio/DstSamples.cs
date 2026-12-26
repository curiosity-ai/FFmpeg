// Port of build_filter, ac_get and the sample loop of libavcodec/dstdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.LosslessAudio;

/// <summary>
/// The arithmetic coded samples of Direct Stream Transfer. A sample is one bit, which counts as 1 or -1 in a filter of up to 128 taps.
/// The prediction selects the probability that the sample differs from its sign.
/// C sums 16 table entries for every sample. Only the samples of the byte in work are new to it, so here a byte starts with the sums of
/// everything older for all of its 8 samples at once, and every sample adds one table entry for the new ones.
/// </summary>
internal sealed class DstSamples
{
    public const int MaxFilters = 12, Taps = 128;
    private const int MaxChannels = 6;

    /// <summary>For the 32 groups of 4 older samples, newest first, and their 16 values: the parts of the next 8 predictions.</summary>
    [InlineArray(32 * 16)]
    private struct OldParts { private Vector128<short> _first; }

    /// <summary>For up to 7 new samples below a leading 1: the part of the prediction.</summary>
    [InlineArray(256)]
    private struct NewParts { private short _first; }

    /// <summary>What a channel uses: the number of samples without a probability table, its filter and its probabilities.</summary>
    internal struct Channel
    {
        public int Plain, Filter, Probabilities, LastProbability;
        /// <summary>The last 128 samples, the newest at bit 0.</summary>
        internal ulong Low, High;
        /// <summary>The samples of the current byte after a leading 1.</summary>
        internal int Current;
    }

    private readonly OldParts[] _old = new OldParts[MaxFilters];
    private readonly NewParts[] _new = new NewParts[MaxFilters];

    /// <summary>build_filter for one filter; false if the sum of 8 taps does not fit into 16 bits.</summary>
    public bool SetFilter(int index, ReadOnlySpan<int> taps)
    {
        for (int i = 0; i < taps.Length; i += 8)
        {
            long sum = 0;
            foreach (int c in taps.Slice(i, Math.Min(8, taps.Length - i))) sum += Math.Abs((long)c);
            if (sum > short.MaxValue) return false;
        }
        // Zeros behind, for the last samples of a byte.
        Span<short> t = stackalloc short[Taps + 8];
        t.Clear();
        for (int i = 0; i < taps.Length; i++) t[i] = (short)taps[i];

        Span<Vector128<short>> old = _old[index];
        for (int group = 0; group < 32; group++)
        {
            var parts = old.Slice(group * 16, 16);
            var none = Vector128<short>.Zero;
            for (int i = 0; i < 4; i++) none -= Vector128.Create<short>(t.Slice(4 * group + i, 8));
            parts[0] = none;
            for (int i = 0; i < 4; i++)
            {
                var add = Vector128.Create<short>(t.Slice(4 * group + i, 8)) * 2;
                for (int k = 0; k < 1 << i; k++) parts[(1 << i) + k] = parts[k] + add;
            }
        }
        Span<short> recent = _new[index];
        for (int count = 0; count < 8; count++)
            for (int k = 0; k < 1 << count; k++)
            {
                int sum = 0;
                for (int i = 0; i < count; i++) sum += (k >> i & 1) != 0 ? t[i] : -t[i];
                recent[(1 << count) + k] = (short)sum;
            }
        return true;
    }

    /// <summary>
    /// Decodes a frame, <paramref name="dst"/>, with the coder in state (a, c) at a bit position of <paramref name="data"/>.
    /// After the end of the data there are zeros.
    /// </summary>
    public void Decode(Span<byte> dst, Span<Channel> channels, ReadOnlySpan<int> probabilities, ReadOnlySpan<byte> data, long position, uint a, uint c)
    {
        Span<short> old = stackalloc short[8 * MaxChannels];
        foreach (ref var channel in channels) channel.Low = channel.High = 0xAAAAAAAAAAAAAAAA;
        OldParts[] oldParts = _old;
        NewParts[] newParts = _new;
        ulong bits = 0;
        int left = 0;
        for (int start = 0; start < dst.Length / channels.Length * 8; start += 8)
        {
            for (int i = 0; i < channels.Length; i++)
            {
                ref var channel = ref channels[i];
                SumOld(in oldParts[channel.Filter], channel.Low, channel.High).CopyTo(old.Slice(8 * i, 8));
                channel.Current = 1;
            }
            for (int bit = 0; bit < 8; bit++)
            {
                int at = bit;
                foreach (ref var channel in channels)
                {
                    int current = channel.Current, predicted = (short)(old[at] + ((ReadOnlySpan<short>)newParts[channel.Filter])[current & 255]), p = 128;
                    at += 8;
                    if (start + bit >= channel.Plain) p = probabilities[channel.Probabilities + Math.Min(Math.Abs(predicted) >> 3, channel.LastProbability)];
                    // ac_get
                    uint q = (a >> 8 | a >> 7 & 1) * (uint)p, rest = a - q;
                    // A branch: the predictions are mostly right, and then the next sample does not have to wait for this comparison
                    int one = 1;
                    if (c < rest) a = rest;
                    else
                    {
                        one = 0;
                        a = q;
                        c -= rest;
                    }
                    if (a < 2048)
                    {
                        int n = BitOperations.LeadingZeroCount(a | 1) - 20;
                        if (left < n)
                        {
                            // The few bits that remain are read again.
                            position -= left;
                            bits = Load(data, position) << (int)(position & 7);
                            left = 56;
                            position += 56;
                        }
                        a <<= n;
                        c = c << n | (uint)(bits >> 1 >> 63 - n);
                        bits <<= n;
                        left -= n;
                    }
                    channel.Current = current * 2 | (predicted >>> 31) ^ one;
                }
            }
            var line = dst.Slice(start / 8 * channels.Length, channels.Length);
            for (int i = 0; i < line.Length; i++)
            {
                ref var channel = ref channels[i];
                channel.High = channel.High << 8 | channel.Low >> 56;
                channel.Low = channel.Low << 8 | (byte)channel.Current;
                line[i] = (byte)channel.Current;
            }
        }
    }

    private static Vector128<short> SumOld(in OldParts parts, ulong low, ulong high)
    {
        ReadOnlySpan<Vector128<short>> p = parts;
        var sum = Vector128<short>.Zero;
        for (int group = 0; group < 256; group += 16)
        {
            sum += p[(group | (int)low & 15) & 511] + p[(256 | group | (int)high & 15) & 511];
            low >>= 4;
            high >>= 4;
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load(ReadOnlySpan<byte> data, long position)
    {
        long i = position >> 3;
        return i <= data.Length - 8 ? BinaryPrimitives.ReadUInt64BigEndian(data.Slice((int)i, 8)) : LoadLast(data, i);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong LoadLast(ReadOnlySpan<byte> data, long i)
    {
        ulong v = 0;
        for (int k = 0; k < 8; k++, i++) v = v << 8 | (i < data.Length ? data[(int)i] : 0u);
        return v;
    }
}
