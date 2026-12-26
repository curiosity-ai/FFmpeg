// Port of the decoding half of libavcodec/opus/rc.{c,h} (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Opus;

/// <summary>OpusRangeCoder: the range decoder reads from the start of the frame, raw bits come from its end.</summary>
internal ref struct OpusRangeDecoder
{
    private const uint Top = 1u << 31, Bottom = Top >> 8;
    private readonly ReadOnlySpan<byte> _data; // what follows the frame is readable, like in C
    private readonly int _bitEnd;              // the position of the reader sticks 8 bits after the end of the frame
    private int _bitPos;
    private int _rawPos;
    private uint _rawCacheLength, _rawCache;
    public uint Range, Value, TotalBits;
    /// <summary>rb.bytes: raw bytes that are left.</summary>
    public int RawBytes;

    /// <summary>ff_opus_rc_dec_init; at least 2 readable bytes must follow the frame.</summary>
    public OpusRangeDecoder(ReadOnlySpan<byte> data, int size)
    {
        _data = data[..(size + 2)];
        _bitEnd = size * 8 + 8;
        _bitPos = 7;
        Range = 128;
        Value = 127u - (uint)(data[0] >> 1);
        TotalBits = 9;
        Normalize();
    }

    /// <summary>ff_opus_rc_dec_raw_init with the end and the length of the raw data.</summary>
    public void InitRaw(int end) => (_rawPos, RawBytes, _rawCacheLength, _rawCache) = (end, end, 0, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalize()
    {
        if (Range <= Bottom) Refill();
    }

    private void Refill()
    {
        if (Range == 0) Range = 1; // only in damaged frames; C would not return
        do
        {
            int i = _bitPos >> 3, two = _data[i] << 8 | ((uint)(i + 1) < (uint)_data.Length ? _data[i + 1] : 0);
            uint b = (uint)(two >> (8 - (_bitPos & 7))) & 0xff;
            _bitPos = Math.Min(_bitPos + 8, _bitEnd);
            Value = (Value << 8 | b ^ 0xff) & (Top - 1);
            Range <<= 8;
            TotalBits += 8;
        }
        while (Range <= Bottom);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Update(uint scale, uint low, uint high, uint total)
    {
        uint skip = scale * (total - high);
        Value -= skip;
        Range = low != 0 ? scale * (high - low) : Range - skip;
        Normalize();
    }

    /// <summary>opus_rc_tell.</summary>
    public readonly int Tell => (int)TotalBits - BitOperations.Log2(Range) - 1;

    /// <summary>opus_rc_tell_frac: in 1/8 bits.</summary>
    public readonly int TellFrac
    {
        get
        {
            uint n = (uint)BitOperations.Log2(Range) + 1, range = Range >> ((int)n - 16);
            for (int i = 0; i < 3; i++)
            {
                range = range * range >> 15;
                uint bit = range >> 16;
                n = n << 1 | bit;
                range >>= (int)bit;
            }
            return (int)((TotalBits << 3) - n);
        }
    }

    /// <summary>ff_opus_rc_dec_cdf: the first entry of the model is the total, a power of two.</summary>
    public int ReadCdf(ReadOnlySpan<ushort> model)
    {
        uint total = model[0], scale = Range >> BitOperations.Log2(total), low = 0, high;
        uint v = Math.Min(Value, scale * total - 1);
        // symbol >= cdf[k] is the same as value < scale * (total - cdf[k])
        int k = 1;
        while (v < scale * (total - (high = model[k]))) { low = high; k++; }
        Update(scale, low, high, total);
        return k - 1;
    }

    /// <summary>ff_opus_rc_dec_log: a flag that is set with a probability of 1 / 2^bits.</summary>
    public bool ReadLog(int bits)
    {
        uint scale = Range >> bits;
        bool set = Value < scale;
        if (set) Range = scale;
        else
        {
            Value -= scale;
            Range -= scale;
        }
        Normalize();
        return set;
    }

    /// <summary>ff_opus_rc_get_raw.</summary>
    public uint ReadRaw(int count)
    {
        while (RawBytes != 0 && _rawCacheLength < (uint)count)
        {
            _rawCache |= (uint)_data[--_rawPos] << (int)_rawCacheLength;
            _rawCacheLength += 8;
            RawBytes--;
        }
        uint value = _rawCache & ((1u << count) - 1);
        _rawCache >>= count;
        _rawCacheLength -= (uint)count;
        TotalBits += (uint)count;
        return value;
    }

    private static uint Symbol(uint value, uint scale, uint total) => total - Math.Min(value / scale + 1, total);

    /// <summary>ff_opus_rc_dec_uint.</summary>
    public uint ReadUint(uint size)
    {
        int bits = size > 1 ? BitOperations.Log2(size - 1) + 1 : 0;
        uint total = bits > 8 ? ((size - 1) >> (bits - 8)) + 1 : size, scale = Range / total, k = Symbol(Value, scale, total);
        Update(scale, k, k + 1, total);
        return bits > 8 ? Math.Min(k << (bits - 8) | ReadRaw(bits - 8), size - 1) : k;
    }

    /// <summary>ff_opus_rc_dec_uint_step.</summary>
    public int ReadStep(int k0)
    {
        uint n = (uint)k0 + 1, total = n * 3 + (uint)k0, scale = Range / total, symbol = Symbol(Value, scale, total);
        uint k = symbol < n * 3 ? symbol / 3 : symbol - n * 2;
        Update(scale, k <= k0 ? 3 * k : k - n + 3 * n, k <= k0 ? 3 * (k + 1) : k + 1 - n + 3 * n, total);
        return (int)k;
    }

    /// <summary>ff_opus_rc_dec_uint_tri.</summary>
    public int ReadTriangular(int qn)
    {
        uint half = (uint)(qn >> 1) + 1, total = half * half, scale = Range / total, center = Symbol(Value, scale, total), k, low, symbol;
        if (center < total >> 1)
        {
            k = ((uint)Math.Sqrt(8 * center + 1) - 1) >> 1;
            low = k * (k + 1) >> 1;
            symbol = k + 1;
        }
        else
        {
            uint n = (uint)qn + 1;
            k = (2 * n - (uint)Math.Sqrt(8 * (total - center - 1) + 1)) >> 1;
            low = total - ((n - k) * (n + 1 - k) >> 1);
            symbol = n - k;
        }
        Update(scale, low, low + symbol, total);
        return (int)k;
    }

    /// <summary>ff_opus_rc_dec_laplace.</summary>
    public int ReadLaplace(uint symbol, int decay)
    {
        int value = 0;
        uint scale = Range >> 15, low = 0, center = Symbol(Value, scale, 1 << 15);
        if (center >= symbol)
        {
            value++;
            low = symbol;
            symbol = 1 + ((32768 - 32 - symbol) * (uint)(16384 - decay) >> 15);
            while (symbol > 1 && center >= low + 2 * symbol)
            {
                value++;
                symbol *= 2;
                low += symbol;
                symbol = ((symbol - 2) * (uint)decay >> 15) + 1;
            }
            if (symbol <= 1)
            {
                int distance = (int)(center - low) >> 1;
                value += distance;
                low += 2 * (uint)distance;
            }
            if (center < low + symbol) value = -value;
            else low += symbol;
        }
        Update(scale, low, Math.Min(low + symbol, 32768), 32768);
        return value;
    }
}
