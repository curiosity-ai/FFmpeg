// Port of libvpx vpx_dsp/bitwriter.{c,h}, vpx_dsp/bitwriter_buffer.c and vp8/encoder/boolhuff.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.LibVpx;

/// <summary>
/// The arithmetic coder of VP8 and VP9. Where C moves one byte at a time out of a 32 bit register, this one moves six out of 64 bits; the bytes are the
/// same. Copy the struct to a local in hot loops.
/// </summary>
internal struct BoolWriter
{
    private readonly byte[] _buffer;
    private readonly int _start;
    private ulong _low;
    private uint _range;
    /// <summary>The next byte to store is _low >> _shift.</summary>
    private int _shift;
    private int _pos;

    public BoolWriter(byte[] buffer, int start)
    {
        (_buffer, _start, _pos, _range) = (buffer, start, start, 255);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int bit, int prob)
    {
        uint split = 1 + ((_range - 1) * (uint)prob >> 8);
        uint mask = (uint)-bit;
        _low += split & mask;
        uint range = split + (_range - 2 * split & mask);
        int shift = BitOperations.LeadingZeroCount(range) - 24;
        _range = range << shift;
        _low <<= shift;
        _shift += shift;
        if (_shift >= 48) Flush();
    }

    public void Write(bool bit, int prob) => Write(bit ? 1 : 0, prob);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Flush()
    {
        int keep = _shift - 40;
        ulong top = _low >> keep;
        if (top >> 48 != 0) Carry();
        // the two bytes behind the six are garbage that the next flush overwrites
        BinaryPrimitives.WriteUInt64BigEndian(_buffer.AsSpan(_pos, 8), top << 16);
        _pos += 6;
        _low &= (1UL << keep) - 1;
        _shift -= 48;
    }

    private readonly void Carry()
    {
        int i = _pos - 1;
        while (_buffer[i] == 255) _buffer[i--] = 0;
        _buffer[i]++;
    }

    public void WriteBit(int bit) => Write(bit, 128);

    public void WriteLiteral(int value, int bits)
    {
        for (int i = bits - 1; i >= 0; i--) Write(value >> i & 1, 128);
    }

    /// <summary>vpx_stop_encode without its last step, vp8_stop_encode; returns the size.</summary>
    public int Finish()
    {
        for (int i = 0; i < 32; i++) Write(0, 128);
        // C has stored one byte less than there are whole ones behind the first two
        int end = _pos + (_shift >> 3) - 2;
        while (_shift >= 0)
        {
            ulong top = _low >> _shift;
            if (top >> 8 != 0) Carry();
            _buffer[_pos++] = (byte)top;
            _low &= (1UL << _shift) - 1;
            if (_shift < 8) break;
            _shift -= 8;
        }
        return end - _start;
    }

    /// <summary>vpx_stop_encode: the data must not end like a superframe index.</summary>
    public int FinishVp9()
    {
        int size = Finish();
        if ((_buffer[_start + size - 1] & 0xe0) == 0xc0) _buffer[_start + size++] = 0;
        return size;
    }
}

/// <summary>vpx_write_bit_buffer: bits, the first one at the top of a byte.</summary>
internal struct RawBitWriter(byte[] buffer, int start)
{
    private readonly byte[] _buffer = buffer;
    public int BitOffset = start * 8;

    public readonly int Bytes => (BitOffset >> 3) + ((BitOffset & 7) != 0 ? 1 : 0) - start;

    public void Bit(int bit)
    {
        int p = BitOffset >> 3, q = 7 - (BitOffset & 7);
        if (q == 7) _buffer[p] = (byte)(bit << q);
        else _buffer[p] = (byte)(_buffer[p] & ~(1 << q) | bit << q);
        BitOffset++;
    }

    public void Bit(bool bit) => Bit(bit ? 1 : 0);

    public void Literal(int value, int bits)
    {
        for (int i = bits - 1; i >= 0; i--) Bit(value >> i & 1);
    }

    /// <summary>vpx_wb_write_inv_signed_literal.</summary>
    public void SignedLiteral(int value, int bits)
    {
        Literal(Math.Abs(value), bits);
        Bit(value < 0);
    }
}
