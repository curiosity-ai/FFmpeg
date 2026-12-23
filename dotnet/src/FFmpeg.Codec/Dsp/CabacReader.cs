// Port of libavcodec/cabac.c, cabac.h and cabac_functions.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.H264;

namespace FFmpeg.Codec.Dsp;

/// <summary>
/// CABAC decoding engine for H.264 and HEVC. The arithmetic is that of the C code with CABAC_BITS = 48 and 64 bit
/// registers, so the refill branch is rarely taken. Copy the struct to a local in hot loops and never pass that by reference, so
/// that its four fields (the most the JIT promotes) live in registers. The array needs 8 readable bytes after the payload.
/// </summary>
internal struct CabacReader
{
    private const int Bits = 48;
    private const ulong Mask = (1UL << Bits) - 1;
    /// <summary>Shift by which only the fraction of low, i.e. bits still loaded, remains.</summary>
    private const int Drop = 64 - Bits;

    private byte[] _buf;
    private ulong _low;
    private uint _range;
    private int _pos;

    /// <summary>ff_init_cabac_decoder; false if the first bits are invalid.</summary>
    public bool Init(byte[] buf, int pos)
    {
        _buf = buf;
        // 56 bits, the first nine of which are the integer part; the lowest set bit marks the end of the loaded data
        _low = (BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(pos, 8)) >> 8 << 2) | 2;
        _pos = pos + 7;
        _range = 0x1FE;
        return (ulong)_range << (Bits + 1) >= _low;
    }

    /// <summary>Offset of the first byte not consumed yet: where PCM samples start after a terminating bin.</summary>
    public readonly int Position => _pos - ((Bits - BitOperations.TrailingZeroCount(_low)) >> 3);

    /// <summary>
    /// Where the C code, which fetches two bytes at a time at even addresses, would have its read pointer. Offsets into the
    /// buffer must have the parity of the addresses in C.
    /// </summary>
    public readonly int FetchPosition(int start)
    {
        int bits = BitOperations.TrailingZeroCount(_low) - 1 + 8 * (_pos - start - 7);
        return (start & 1) == 0 ? start + 2 + 2 * ((bits + 9) >> 4) : start + 3 + 2 * ((bits + 1) >> 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        int pos = _pos;
        byte[] b = _buf;
        ulong w = pos <= b.Length - 8 ? BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(pos, 8)) >> 16 << 1 : 0;
        _low += (w - Mask) << (BitOperations.TrailingZeroCount(_low) - Bits);
        _pos = pos + 6;
    }

    /// <summary>get_cabac.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(ref byte state)
    {
        ulong e = H264Tables.CabacStates[state & 127];
        uint range = _range;
        ulong low = _low;
        uint lps = (byte)(e >> (int)((range >> 3) & 24));
        range -= lps;
        ulong scaled = (ulong)range << (Bits + 1);
        long mask = (long)(scaled - low) >> 63; // -1 for the less probable symbol
        low -= scaled & (ulong)mask;
        range += (lps - range) & (uint)mask;
        int bin = (state ^ (int)mask) & 1;
        state = (byte)(e >> (32 + ((int)mask & 8)));
        int shift = BitOperations.LeadingZeroCount(range) - 23;
        low <<= shift;
        _range = range << shift;
        _low = low;
        if (low << Drop == 0) Refill();
        return bin;
    }

    /// <summary>get_cabac_bypass.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Bypass()
    {
        _low <<= 1;
        if (_low << Drop == 0) Refill();
        ulong scaled = (ulong)_range << (Bits + 1);
        long mask = (long)(scaled - _low) >> 63;
        _low -= scaled & (ulong)mask;
        return -(int)mask;
    }

    /// <summary>get_cabac_bypass_sign: <paramref name="val"/> if the bin is 1, -val if it is 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BypassSign(int val)
    {
        int mask = Bypass() - 1;
        return (val ^ mask) - mask;
    }

    /// <summary>get_cabac_terminate.</summary>
    public bool Terminate()
    {
        _range -= 2;
        if (_low >= (ulong)_range << (Bits + 1)) return true;
        int shift = (int)((_range - 0x100) >> 31);
        _range <<= shift;
        _low <<= shift;
        if (_low << Drop == 0) Refill();
        return false;
    }
}
