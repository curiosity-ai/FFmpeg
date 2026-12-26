// Port of the big numbers of libavcodec/xface.c and xfaceenc.c, and of the colour count of libavcodec/smcenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;

namespace SharpFF.Codec.CPort;

internal partial class XFaceEnc
{
    // 546 bytes at most, the lowest 32 bits first
    private readonly uint[] _number = new uint[140];
    private int _words;

    /// <summary>Joins all ranges to one number and returns its digits to the base 94, the lowest one first.</summary>
    private int c2cs_print(ProbRangesQueue pq, PS8 digits)
    {
        _words = 0;
        while (pq.prob_ranges_idx > 0)
        {
            var p = pq.prob_ranges[--pq.prob_ranges_idx];
            Push(p.range, p.offset);
        }

        const int digit = 94;
        int n = 0;
        while (_words != 0)
        {
            var (high, low) = Math.DivRem(DivideSmall(digit * digit), digit);
            digits[n++] = (sbyte)(low + '!');
            if (_words != 0 || high != 0) digits[n++] = (sbyte)(high + '!');
        }
        return n;
    }

    /// <summary>push_integer: number = number / range * 256 + number % range + offset. A range of 0 stands for 256.</summary>
    private void Push(uint range, uint offset)
    {
        if (range == 0)
        {
            // Nothing changes but the lowest byte, which has room for the offset
            _number[0] = (_words == 0 ? 0 : _number[0]) + offset;
            if (_words == 0 && offset != 0) _words = 1;
            return;
        }
        // The dividends have 40 bits, for which the inverse is exact
        ulong inverse = ulong.MaxValue / range + 1, rest = 0;
        uint above = 0; // the quotient of the word above
        int n = _words;
        var number = _number.AsSpan(0, n + 1);
        for (int i = n - 1; i >= 0; i--)
        {
            ulong v = rest << 32 | number[i];
            uint q = range == 1 ? number[i] : (uint)Math.BigMul(v, inverse, out _); // the inverse of 1 has 65 bits
            rest = v - (ulong)q * range;
            number[i + 1] = above << 8 | q >> 24;
            above = q;
        }
        number[0] = (above << 8) + (uint)rest + offset;
        // The highest word may be 0 now, or the one above it is used
        n++;
        while (n > 0 && number[n - 1] == 0) n--;
        _words = n;
    }

    /// <summary>Divides by a number with up to 14 bits and returns the remainder.</summary>
    private int DivideSmall(uint divisor)
    {
        ulong inverse = ulong.MaxValue / divisor + 1, rest = 0;
        var number = _number.AsSpan(0, _words);
        for (int i = number.Length - 1; i >= 0; i--)
        {
            ulong v = rest << 32 | number[i];
            uint q = (uint)Math.BigMul(v, inverse, out _);
            rest = v - (ulong)q * divisor;
            number[i] = q;
        }
        if (number[^1] == 0) _words--;
        return (int)rest;
    }
}

internal partial class SmcEnc
{
    /// <summary>The different colours of a block in ascending order; C sorts the pixels for that. Returns their number.</summary>
    private static int c2cs_distinct(PU8 pixels, long stride, int width, int height, PU8 values)
    {
        Span<ulong> used = stackalloc ulong[4];
        used.Clear();
        for (int y = 0; y < height; y++)
        {
            var row = pixels.A.AsSpan(pixels.O + y * (int)stride, width);
            if (row.Length == 4)
            {
                uint four = BinaryPrimitives.ReadUInt32LittleEndian(row);
                used[(int)(four >> 6 & 3)] |= 1UL << (int)four;
                used[(int)(four >> 14 & 3)] |= 1UL << (int)(four >> 8);
                used[(int)(four >> 22 & 3)] |= 1UL << (int)(four >> 16);
                used[(int)(four >> 30)] |= 1UL << (int)(four >> 24);
            }
            else foreach (byte b in row) used[b >> 6] |= 1UL << b;
        }
        var d = values.Bytes(16);
        int n = 0;
        for (int i = 0; i < 4; i++)
            for (ulong bits = used[i]; bits != 0 && n < d.Length; bits &= bits - 1) d[n++] = (byte)(64 * i + BitOperations.TrailingZeroCount(bits));
        return n;
    }
}
