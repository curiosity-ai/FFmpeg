// Port of libavcodec/cabac.c, cabac.h and cabac_functions.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.H264;

namespace SharpFF.Codec.Dsp;

/// <summary>
/// CABAC decoding engine for H.264 and HEVC. The arithmetic is that of the C code with CABAC_BITS = 48 and 64 bit
/// registers, so the refill branch is rarely taken. Two differences shorten the dependency chain from bin to bin: the range is kept
/// at the top of a register, and instead of low the reader holds range - low, whose difference to the LPS range has the sign that tells the
/// symbols apart (it is never zero, as the end marker is always set). Copy the struct to a local in hot loops and never pass that by reference, so
/// that its four fields (the most the JIT promotes) live in registers. The array needs 8 readable bytes after the payload.
/// </summary>
internal struct CabacReader
{
    /// <summary>Bit 0 of the nine bit range.</summary>
    private const int Unit = 54;
    /// <summary>Position of the end marker, the lowest set bit, once all loaded bits are used up.</summary>
    private const int Empty = Unit - 1;
    /// <summary>Shift by which only the fraction of low, i.e. bits still loaded, remains.</summary>
    private const int Drop = 64 - Empty;

    private byte[] _buf;
    /// <summary>range - low, always positive.</summary>
    private long _diff;
    private long _range;
    private int _pos;

    /// <summary>ff_init_cabac_decoder; false if the first bits are invalid.</summary>
    public bool Init(byte[] buf, int pos)
    {
        _buf = buf;
        // 56 bits, the first nine of which are the integer part; the lowest set bit marks the end of the loaded data
        ulong low = (BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(pos, 8)) >> 8 << 7) | 64;
        _pos = pos + 7;
        _range = 0x1FEL << Unit;
        _diff = _range - (long)low;
        return (ulong)_range >= low;
    }

    /// <summary>Takes over the state of a local copy of this reader; leaves out the buffer, whose store would need a write barrier.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Update(in CabacReader copy) => (_diff, _range, _pos) = (copy._diff, copy._range, copy._pos);

    /// <summary>True if the next 64 bins may reach <paramref name="end"/>.</summary>
    public readonly bool IsNear(int end) => _pos + 16 > end;

    /// <summary>Offset of the first byte not consumed yet: where PCM samples start after a terminating bin.</summary>
    public readonly int Position => _pos - ((Empty - BitOperations.TrailingZeroCount(_diff)) >> 3);

    /// <summary>
    /// Keeps the read position near <paramref name="end"/> once it is far behind that. The bytes from there on must be zero, so the decoded
    /// bins do not change; <see cref="FetchPosition"/> keeps its parity.
    /// </summary>
    public void ClampOverread(int end)
    {
        if (_pos > end + 64) _pos -= (_pos - end - 32) & ~1;
    }

    /// <summary>Position of skip_bytes for the checked reader of HEVC, whose read pointer stops at the first fetch at or after the end.</summary>
    public readonly int CheckedPosition(int start, int end)
    {
        int fetch = FetchPosition(start), stop = Math.Max(end + ((fetch ^ end) & 1), (start + 3) & ~1);
        return Position - Math.Max(fetch - stop, 0);
    }

    /// <summary>
    /// Where the C code, which fetches two bytes at a time at even addresses, would have its read pointer. Offsets into the
    /// buffer must have the parity of the addresses in C.
    /// </summary>
    public readonly int FetchPosition(int start)
    {
        int bits = BitOperations.TrailingZeroCount(_diff) - (Empty - 47) + 8 * (_pos - start - 7);
        return (start & 1) == 0 ? start + 2 + 2 * ((bits + 9) >> 4) : start + 3 + 2 * ((bits + 1) >> 4);
    }

    /// <summary>Appends 48 bits: replaces the marker by them and a new marker.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        int pos = _pos;
        byte[] b = _buf;
        ulong w = pos <= b.Length - 8 ? BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(pos, 8)) >> 16 << (Empty - 47) : 0;
        _diff += ((1L << Empty) - (1L << (Empty - 48)) - (long)w) << (BitOperations.TrailingZeroCount(_diff) - Empty);
        _pos = pos + 6;
    }

    /// <summary>What <see cref="Get(ulong, out byte)"/> needs to know about a context.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Entry(byte state) => H264Tables.CabacStates[state];

    /// <summary>get_cabac.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(ref byte state) => Get(Entry(state), out state);

    /// <summary>get_cabac for a context whose table entry is already loaded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(ulong e, out byte next)
    {
        long range = _range;
        long lps = (long)(e << ((int)(range >>> (Unit + 3)) & 24)) & (255L << Unit);
        long diff = _diff - lps;
        range -= lps;
        long mask = diff >> 63; // -1 for the less probable symbol
        int bin = ((int)e ^ (int)mask) & 1; // the MPS keeps its value in the next state, so bit 0 of the entry is that of the state
        next = (byte)(e >> ((int)mask & 8));
        diff += lps & mask;
        range ^= (range ^ lps) & mask;
        int zeros = BitOperations.LeadingZeroCount((ulong)range); // shift + 1
        diff <<= zeros + 63; // the same as zeros - 1, but two equal shift counts would become a separate AND instruction
        _range = range << (zeros - 1);
        _diff = diff;
        if (diff << Drop == 0) Refill();
        return bin;
    }

    /// <summary>get_cabac_bypass.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Bypass()
    {
        long range = _range, diff = _diff * 2 - range; // range - 2 * low
        long mask = diff >> 63;
        diff += range & mask;
        _diff = diff;
        if (diff << Drop == 0) Refill();
        return -(int)mask;
    }

    /// <summary>get_cabac_bypass_sign: <paramref name="val"/> if the bin is 1, -val if it is 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BypassSign(int val)
    {
        int mask = Bypass() - 1;
        return (val ^ mask) - mask;
    }

    /// <summary>
    /// <paramref name="n"/> (at most 23) bypass bins, first one in the highest bit. A run of bypass bins is the quotient of low by
    /// the scaled range.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BypassBits(int n)
    {
        long range = _range;
        ulong low = (ulong)(range - _diff);
        int avail = Empty - BitOperations.TrailingZeroCount(low);
        if (n <= avail)
        {
            uint r = (uint)(range >>> Unit), q = (uint)(low >> (Unit - n)) / r;
            long diff = range - (long)((low << n) - ((ulong)(q * r) << Unit));
            _diff = diff;
            if (diff << Drop == 0) Refill();
            return (int)q;
        }
        int v = 0;
        do v = v << 1 | Bypass();
        while (--n > 0);
        return v;
    }

    /// <summary>coeff_abs_level_remaining of HEVC; an over-long prefix yields 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CoeffRemaining(int rice)
    {
        long range = _range;
        ulong low = (ulong)(range - _diff);
        int n = Math.Min(Empty - BitOperations.TrailingZeroCount(low), 16);
        uint r = (uint)(range >>> Unit), q = (uint)(low >> (Unit - n)) / r;
        uint zeros = ~q << (32 - n);
        int prefix = BitOperations.LeadingZeroCount(zeros), suffix = prefix < 3 ? rice : prefix - 3 + rice;
        int used = prefix + 1 + suffix;
        if (used <= n)
        {
            q >>= n - used;
            long diff = range - (long)((low << used) - ((ulong)(q * r) << Unit));
            _diff = diff;
            if (diff << Drop == 0) Refill();
            int bits = (int)(q & ((1u << suffix) - 1));
            return ((prefix < 3 ? prefix : (1 << (prefix - 3)) + 2) << rice) + bits;
        }
        prefix = 0;
        while (prefix < 31 && Bypass() != 0) prefix++;
        suffix = prefix < 3 ? rice : prefix - 3 + rice;
        if (prefix == 31 || suffix > 22) return 0;
        int v = 0;
        for (; suffix > 0; suffix--) v = v << 1 | Bypass();
        return ((prefix < 3 ? prefix : (1 << (prefix - 3)) + 2) << rice) + v;
    }

    /// <summary>get_cabac_terminate.</summary>
    public bool Terminate()
    {
        _range -= 2L << Unit;
        _diff -= 2L << Unit;
        if (_diff <= 0) return true;
        int shift = (int)(_range >>> (Unit + 8)) ^ 1;
        _range <<= shift;
        _diff <<= shift;
        if (_diff << Drop == 0) Refill();
        return false;
    }
}
