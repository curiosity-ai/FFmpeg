// Port of the arithmetic decoders of libavcodec/mss1.c and mss2.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Mss;

/// <summary>ArithCoder of MSS1 (16 bits, fed bit by bit) or MSS2 (24 bits, fed with bytes).</summary>
internal sealed class ArithCoder
{
    /// <summary>MSS1 stops if so many bits after the end of the data are used.</summary>
    private const int MostMissingBits = 16;

    private int _low, _high, _value, _missingBits;
    private bool _bitwise;
    private byte[] _data = [];
    /// <summary>In bits or bytes.</summary>
    private int _position, _end;
    private int _start;

    public bool IsAtEnd => _missingBits > MostMissingBits;

    /// <summary>arith_init.</summary>
    public void StartBits(byte[] data, int start, int size)
    {
        (_bitwise, _data, _position, _end) = (true, data, 8 * start, 8 * (start + size));
        (_low, _high, _value, _missingBits) = (0, 0xFFFF, ReadBits(16), 0);
    }

    /// <summary>arith2_init.</summary>
    public void StartBytes(byte[] data, int start, int size)
    {
        (_bitwise, _data, _position, _end) = (false, data, start, start + size);
        (_low, _high, _value, _missingBits) = (0, 0xFFFFFF, 0, 0);
        _start = start;
        if (size < 3) _position = _end;
        else
        {
            _value = data[start] << 16 | data[start + 1] << 8 | data[start + 2];
            _position += 3;
        }
    }

    /// <summary>Up to 16 bits; behind the end come zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadBits(int n)
    {
        int p = _position >> 3, missing = _position + n - _end;
        if (missing > 0 || p + 4 > _data.Length) return ReadLastBits(n);
        uint v = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(p, 4)) << (_position & 7);
        _position += n;
        return (int)(v >> 32 - n);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ReadLastBits(int n)
    {
        int v = 0;
        for (; n > 0; n--)
        {
            v <<= 1;
            if (_position < _end) v |= _data[_position >> 3] >> 7 - (_position & 7) & 1;
            else _missingBits++;
            _position++;
        }
        return v;
    }

    /// <summary>Takes out the bits that are settled and reads new ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalise()
    {
        if (_bitwise)
        {
            if ((_low & 0x8000) == (_high & 0x8000) || (_low & 0x4000) > (_high & 0x4000)) NormaliseBits();
            return;
        }
        while ((_high >> 15) - (_low >> 15) < 2)
        {
            if (((_low ^ _high) & 0x10000) != 0)
            {
                _high ^= 0x8000;
                _value ^= 0x8000;
                _low ^= 0x8000;
            }
            _high = (ushort)_high << 8 | 0xFF;
            _value = (ushort)_value << 8 | ((uint)_position < (uint)_end ? _data[_position++] : 0);
            _low = (ushort)_low << 8;
        }
    }

    /// <summary>arith_normalise, for all bits at once. The value is always between the limits.</summary>
    private void NormaliseBits()
    {
        // the bits that the limits have in common
        int n = BitOperations.LeadingZeroCount((uint)(_low ^ _high) << 16 | 0x8000);
        int low = _low << n & 0xFFFF, high = (_high << n | (1 << n) - 1) & 0xFFFF, value = _value << n & 0xFFFF;
        // After 0 and 1 they can go on with 1 and 0: these are left out, and the first ones remain.
        int crossed = BitOperations.LeadingZeroCount(~((uint)(low & ~high) << 17));
        if (crossed > 0)
        {
            low = low << crossed & 0x7FFF;
            high = high << crossed & 0x7FFF | 0x8000 | (1 << crossed) - 1;
            value = (value << crossed) - (0x8000 * ((1 << crossed) - 1));
            n += crossed;
        }
        (_low, _high) = (low, high);
        _value = value | (n > 0 ? ReadBits(n) : 0);
    }

    public bool ReadBit()
    {
        int range = _high - _low + 1;
        bool bit = 2 * _value - _low >= _high;
        if (bit) _low += range >> 1;
        else _high = _low + (range >> 1) - 1;
        Normalise();
        return bit;
    }

    /// <summary>arith_get_bits: 8 bits (MSS1).</summary>
    public int ReadByte()
    {
        int range = _high - _low + 1, v = ((_value - _low + 1 << 8) - 1) / range, prob = range * v;
        _high = (prob + range >> 8) + _low - 1;
        _low += prob >> 8;
        Normalise();
        return v;
    }

    /// <summary>L. Stuiver and A. Moffat: "Piecewise Integer Mapping for Arithmetic Coding." The number of bits to shift n by for the range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Scale(int range, int n)
    {
        int scale = BitOperations.Log2((uint)range) - BitOperations.Log2((uint)n);
        return n << scale > range ? scale - 1 : scale;
    }

    /// <summary>arith2_get_scaled_value: from <paramref name="split"/> on, two values are one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Shrink(int value, int split) => value > split ? split + (value - split >> 1) : value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Stretch(int value, int split) => value > split ? 2 * value - split : value;

    /// <summary>A number below <paramref name="n"/>.</summary>
    public int ReadNumber(int n)
    {
        int range = _high - _low + 1, v;
        if (_bitwise)
        {
            v = ((_value - _low + 1) * n - 1) / range;
            int prob = range * v;
            _high = (prob + range) / n + _low - 1;
            _low += prob / n;
        }
        else
        {
            int scale = Scale(range, n), split = (n << scale + 1) - range;
            v = Shrink(_value - _low, split) >> scale;
            _high = _low + Stretch(v + 1 << scale, split) - 1;
            _low += Stretch(v << scale, split);
        }
        Normalise();
        return v;
    }

    /// <summary>arith_get_model_sym: the next symbol, which is counted.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSymbol(ArithModel model)
    {
        var sums = model.Sums;
        int low = _low, range = _high - low + 1, n = sums[0], i = 1;
        if (_bitwise)
        {
            int v = ((_value - low + 1) * n - 1) / range;
            while (sums[i] > v) i++;
            // The first symbol is the most frequent one, and nothing is behind the last one.
            _high = (i == 1 ? range : range * sums[i - 1] / n) + low - 1;
            if (sums[i] != 0) _low = low + range * sums[i] / n;
        }
        else
        {
            int scale = Scale(range, n), split = (n << scale + 1) - range, v = Shrink(_value - low, split) >> scale;
            while (sums[i] > v) i++;
            _high = low + Stretch(sums[i - 1] << scale, split) - 1;
            _low = low + Stretch(sums[i] << scale, split);
        }
        int symbol = model.Count(i);
        Normalise();
        return symbol;
    }

    /// <summary>arith2_get_consumed_bytes.</summary>
    public int ConsumedBytes
    {
        get
        {
            int diff = (_high >> 16) - (_low >> 16), bits = 1;
            for (; (diff & 0x80) == 0 && bits < 32; diff <<= 1) bits++;
            return (bits + (_position - _start - 3 << 3) + 7 >> 3) + ((_low >> 16) + 1 == _high >> 16 ? 1 : 0);
        }
    }
}
