// Port of the entropy decoders of libavcodec/apedec.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

internal struct ApeRice
{
    public uint K, Sum;
    public static ApeRice Initial => new() { K = 10, Sum = 1 << 14 };

    /// <summary>update_rice.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Update(uint x)
    {
        uint lim = K != 0 ? 1u << (int)(K + 4) : 0;
        Sum += (x + 1) / 2 - ((Sum + 16) >> 5);
        if (Sum < lim) K--;
        else if (Sum >= 1u << (int)(K + 5) && K < 24) K++;
    }
}

/// <summary>APERangecoder; copied to a local for a block of samples.</summary>
internal ref struct ApeRangeDecoder(ReadOnlySpan<byte> data, int position, int end)
{
    private const uint Bottom = 1u << 23;
    /// <summary>What a value that needs too many bits decodes to: AVERROR_INVALIDDATA, which C stores as a sample.</summary>
    private const int BadValue = -0x41444E49;

    private readonly ReadOnlySpan<byte> _data = data;
    private readonly int _end = end;
    private uint _low, _range, _help, _buffer;
    public int Position = position;
    public bool Error;

    private static ReadOnlySpan<ushort> Counts3970 =>
    [
        0, 14824, 28224, 39348, 47855, 53994, 58171, 60926, 62682, 63786, 64463, 64878, 65126, 65276, 65365, 65419, 65450, 65469, 65480, 65487, 65491, 65493,
    ];
    private static ReadOnlySpan<ushort> Counts3980 =>
    [
        0, 19578, 36160, 48417, 56323, 60899, 63265, 64435, 64971, 65232, 65351, 65416, 65447, 65466, 65476, 65482, 65485, 65488, 65490, 65491, 65492, 65493,
    ];

    public ApeRangeDecoder(ReadOnlySpan<byte> data, int end, in ApeRangeState s) : this(data, s.Position, end) =>
        (_low, _range, _buffer) = (s.Low, s.Range, s.Buffer);

    public readonly ApeRangeState Save() => new(Position, _low, _range, _buffer);

    /// <summary>range_start_decoding.</summary>
    public void Start()
    {
        _buffer = _data[Position++];
        (_low, _range) = (_buffer >> 1, 128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Normalize()
    {
        while (_range <= Bottom)
        {
            _buffer <<= 8;
            if (Position < _end) _buffer += _data[Position++];
            else Error = true;
            _low = _low << 8 | _buffer >> 1 & 0xFF;
            _range <<= 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Frequency(uint total)
    {
        Normalize();
        _help = _range / total;
        uint sym = _low / _help;
        _low -= _help * sym;
        _range = _help;
        return sym;
    }

    /// <summary>range_decode_bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Bits(int n)
    {
        Normalize();
        _help = _range >> n;
        uint sym = _low / _help;
        _low -= _help * sym;
        _range = _help;
        return sym;
    }

    /// <summary>range_get_symbol.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Symbol(ReadOnlySpan<ushort> counts)
    {
        Normalize();
        _help = _range >> 16;
        uint cf = _low / _help;
        if (cf > 65492)
        {
            _low -= _help * cf;
            _range = _help;
            if (cf > 65535) Error = true;
            return cf - 65535 + 63;
        }
        int s = 0;
        while (counts[s + 1] <= cf) s++;
        _low -= _help * counts[s];
        _range = _help * (uint)(counts[s + 1] - counts[s]);
        return (uint)s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Unfold(uint x) => (int)((x >> 1 ^ (x & 1) - 1) + 1);

    /// <summary>ape_decode_value_3900.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Value3900(ref ApeRice rice, bool before3910)
    {
        uint overflow = Symbol(Counts3970), x;
        int k;
        if (overflow == 63) (k, overflow) = ((int)Bits(5), 0);
        else k = rice.K < 1 ? 0 : (int)rice.K - 1;
        if ((uint)k > 31) return BadValue;
        if (k <= 16 || before3910)
        {
            if (k > 23) return BadValue;
            x = Bits(k);
        }
        else
        {
            x = Bits(16);
            x |= Bits(k - 16) << 16;
        }
        x += overflow << k;
        rice.Update(x);
        return Unfold(x);
    }

    /// <summary>ape_decode_value_3990.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Value3990(ref ApeRice rice)
    {
        uint pivot = Math.Max(rice.Sum >> 5, 1), overflow = Symbol(Counts3980), v;
        if (overflow == 63)
        {
            overflow = Bits(16) << 16;
            overflow |= Bits(16);
        }
        if (pivot < 0x10000) v = Frequency(pivot);
        else
        {
            int bits = 16 - BitOperations.LeadingZeroCount(pivot);
            uint high = Frequency((pivot >> bits) + 1);
            v = (high << bits) + Frequency(1u << bits);
        }
        uint x = v + overflow * pivot;
        rice.Update(x);
        return Unfold(x);
    }
}

internal readonly record struct ApeRangeState(int Position, uint Low, uint Range, uint Buffer);

/// <summary>The Rice coders of versions before 3.90.</summary>
internal static class ApeRiceDecoder
{
    /// <summary>get_unary(gb, 1, get_bits_left(gb)).</summary>
    private static uint Unary(ref BitReader br)
    {
        int left = br.BitsLeft;
        return left <= 0 ? 0 : (uint)Math.Min(br.ReadUnaryZeros(), left);
    }

    private static uint Rice(ref BitReader br, uint k)
    {
        uint x = Unary(ref br);
        return k != 0 ? x << (int)k | br.Read((int)k) : x;
    }

    private static uint K(uint sum) => sum == 0 ? 0 : (uint)BitOperations.Log2(sum) + 1;

    /// <summary>decode_array_0000 (before 3.86); false when the data ends.</summary>
    public static bool DecodeArray(ref BitReader br, Span<int> output)
    {
        uint sum = 0, k;
        int i = 0, n = output.Length;
        for (; i < Math.Min(n, 5); i++) sum += (uint)(output[i] = (int)Rice(ref br, 10));
        if (n > 5)
        {
            k = K(sum / 10);
            if (k >= 24) return true;
            for (; i < Math.Min(n, 64); i++)
            {
                sum += (uint)(output[i] = (int)Rice(ref br, k));
                k = K(sum / (uint)((i + 1) * 2));
                if (k >= 24) return true;
            }
        }
        if (n > 64)
        {
            k = K(sum >> 7);
            uint max = 1u << (int)(k + 7), min = k != 0 ? 1u << (int)(k + 6) : 0;
            for (; i < n; i++)
            {
                if (br.BitsLeft < 1) return false;
                sum += (uint)(output[i] = (int)Rice(ref br, k)) - (uint)output[i - 64];
                while (sum < min)
                {
                    k--;
                    min = k != 0 ? min >> 1 : 0;
                    max >>= 1;
                }
                while (sum >= max)
                {
                    if (++k > 24) return true;
                    max <<= 1;
                    min = min != 0 ? min << 1 : 128;
                }
            }
        }
        foreach (ref int v in output) v = (v >> 1 ^ (v & 1) - 1) + 1;
        return true;
    }

    /// <summary>ape_decode_value_3860 for a run of samples; false after an error.</summary>
    public static bool Decode3860(ref BitReader br, Span<int> output, ref ApeRice rice, bool escapes)
    {
        foreach (ref int v in output)
        {
            uint overflow = Unary(ref br), x;
            if (escapes)
            {
                rice.K += overflow / 16 * 4;
                overflow %= 16;
            }
            if (rice.K == 0) x = overflow;
            else if (rice.K <= 25) x = (overflow << (int)rice.K) + br.Read((int)rice.K);
            else return false;
            rice.Sum += x - (rice.Sum + 8 >> 4);
            if (rice.Sum < (rice.K != 0 ? 1u << (int)(rice.K + 4) : 0)) rice.K--;
            else if (rice.Sum >= 1u << (int)(rice.K + 5) && rice.K < 24) rice.K++;
            v = (int)((x >> 1 ^ (x & 1) - 1) + 1);
        }
        return true;
    }
}
