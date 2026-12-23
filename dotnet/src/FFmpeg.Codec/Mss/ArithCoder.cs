// Port of the arithmetic decoders of libavcodec/mss1.c and mss2.c (LGPL-2.1-or-later).
using System.Numerics;
using FFmpeg.Codec.CPort;

namespace FFmpeg.Codec.Mss;

/// <summary>ArithCoder of MSS1 (16 bits, fed bit by bit) or MSS2 (24 bits, fed with bytes).</summary>
internal sealed class ArithCoder
{
    public int Low, High, Value, Overread;
    private BitCtx? _bits;
    private HPtr<byte> _bytes;
    private int _pos, _size;

    /// <summary>arith_init.</summary>
    public void Init1(BitCtx gb) => (Low, High, Value, Overread, _bits) = (0, 0xFFFF, (int)Lib.GetBits(gb, 16), 0, gb);

    /// <summary>arith2_init.</summary>
    public void Init2(HPtr<byte> p, int size)
    {
        (_bits, _bytes, _pos, _size, Low, High, Value, Overread) = (null, p, 0, size, 0, 0xFFFFFF, 0, 0);
        if (size < 3) _pos = size;
        else
        {
            Value = p[0] << 16 | p[1] << 8 | p[2];
            _pos = 3;
        }
    }

    private void Normalise()
    {
        if (_bits is null)
        {
            while ((High >> 15) - (Low >> 15) < 2)
            {
                if (((Low ^ High) & 0x10000) != 0)
                {
                    High ^= 0x8000;
                    Value ^= 0x8000;
                    Low ^= 0x8000;
                }
                High = (ushort)High << 8 | 0xFF;
                Value = (ushort)Value << 8 | (_pos < _size ? _bytes[_pos++] : 0);
                Low = (ushort)Low << 8;
            }
            return;
        }
        for (;;)
        {
            if (High >= 0x8000)
            {
                if (Low < 0x8000)
                {
                    if (Low < 0x4000 || High >= 0xC000) return;
                    Value -= 0x4000;
                    Low -= 0x4000;
                    High -= 0x4000;
                }
                else
                {
                    Value -= 0x8000;
                    Low -= 0x8000;
                    High -= 0x8000;
                }
            }
            Value <<= 1;
            Low <<= 1;
            High = High << 1 | 1;
            if (Lib.GetBitsLeft(_bits) < 1) Overread++;
            Value |= (int)Lib.GetBits1(_bits);
        }
    }

    public int GetBit()
    {
        int range = High - Low + 1, bit = 2 * Value - Low >= High ? 1 : 0;
        if (bit != 0) Low += range >> 1;
        else High = Low + (range >> 1) - 1;
        Normalise();
        return bit;
    }

    /// <summary>arith_get_bits (MSS1).</summary>
    public int GetBits(int bits)
    {
        int range = High - Low + 1, val = ((Value - Low + 1 << bits) - 1) / range, prob = range * val;
        High = (prob + range >> bits) + Low - 1;
        Low += prob >> bits;
        Normalise();
        return val;
    }

    private static int Scaled(int value, int n, int range)
    {
        int split = (n << 1) - range;
        return value > split ? split + (value - split >> 1) : value;
    }

    private void Rescale(int range, int low, int high, int n)
    {
        int split = (n << 1) - range;
        High = (high > split ? split + (high - split << 1) : high) + Low - 1;
        Low += low > split ? split + (low - split << 1) : low;
    }

    /// <summary>L. Stuiver and A. Moffat: "Piecewise Integer Mapping for Arithmetic Coding."</summary>
    private static int Scale(int range, int n)
    {
        int scale = BitOperations.Log2((uint)range | 1) - BitOperations.Log2((uint)n | 1);
        return n << scale > range ? scale - 1 : scale;
    }

    public int GetNumber(int n)
    {
        int range = High - Low + 1, val;
        if (_bits is null)
        {
            int scale = Scale(range, n);
            n <<= scale;
            val = Scaled(Value - Low, n, range) >> scale;
            Rescale(range, val << scale, val + 1 << scale, n);
        }
        else
        {
            val = ((Value - Low + 1) * n - 1) / range;
            int prob = range * val;
            High = (prob + range) / n + Low - 1;
            Low += prob / n;
        }
        Normalise();
        return val;
    }

    public int GetModelSym(Model m)
    {
        var probs = m.CumProb;
        int range = High - Low + 1, n = probs[0], i = 1;
        if (_bits is null)
        {
            int scale = Scale(range, n);
            n <<= scale;
            int val = Scaled(Value - Low, n, range) >> scale;
            while (probs[i] > val) i++;
            Rescale(range, probs[i] << scale, probs[i - 1] << scale, n);
        }
        else
        {
            int val = ((Value - Low + 1) * n - 1) / range;
            while (probs[i] > val) i++;
            High = range * probs[i - 1] / n + Low - 1;
            Low += range * probs[i] / n;
        }
        int sym = m.Idx2sym[i];
        Mss12.Mss12ModelUpdate(m, i);
        Normalise();
        return sym;
    }

    /// <summary>arith2_get_consumed_bytes.</summary>
    public int ConsumedBytes
    {
        get
        {
            int diff = (High >> 16) - (Low >> 16), bits = 1;
            for (; (diff & 0x80) == 0 && bits < 32; diff <<= 1) bits++;
            return (bits + (_pos - 3 << 3) + 7 >> 3) + ((Low >> 16) + 1 == High >> 16 ? 1 : 0);
        }
    }
}
