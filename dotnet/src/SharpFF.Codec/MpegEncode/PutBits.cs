// Port of libavcodec/put_bits.h as used by the mpegvideo encoders (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

/// <summary>MSB first bit writer that can be stored in fields and copied by value (macroblock decision restores earlier states).</summary>
internal struct PutBits
{
    public byte[] Buf;
    /// <summary>First byte, next byte to write and end of the buffer.</summary>
    public int Start, Pos, End;
    private ulong _acc;
    private int _n; // pending bits, < 64

    public PutBits(byte[] buf, int start, int size)
    {
        Buf = buf;
        Start = Pos = start;
        End = start + size;
        _acc = 0;
        _n = 0;
    }

    public readonly int Count => (Pos - Start) * 8 + _n;
    /// <summary>put_bytes_count(pb, round_up).</summary>
    public readonly int Bytes => Count >> 3;
    public readonly int BytesUp => (Count + 7) >> 3;
    public readonly int BytesLeft => End - Pos - (_n >> 3);

    /// <summary>Writes the low n (0..32) bits of v; the higher bits of v must be zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(int n, uint v)
    {
        int total = _n + n;
        if (total >= 64)
        {
            // what is left of the accumulator above the pending bits was written before
            total -= 64;
            BinaryPrimitives.WriteUInt64BigEndian(Buf.AsSpan(Pos, 8), _acc << (n - total) | (ulong)v >> total);
            Pos += 8;
            _acc = v;
        }
        else _acc = _acc << n | v;
        _n = total;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(int n, int v) => Put(n, (uint)v);

    /// <summary>put_sbits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutS(int n, int v) => Put(n, (uint)v & (uint)((1UL << n) - 1));

    /// <summary>flush_put_bits: pads with zeros to a byte boundary.</summary>
    public void Flush()
    {
        while (_n > 0)
        {
            Buf[Pos++] = (byte)(_n >= 8 ? _acc >> (_n - 8) : _acc << (8 - _n));
            _n -= 8;
        }
        _n = 0;
        _acc = 0;
    }

    /// <summary>put_bits_le. A buffer is written either with this or with the other methods.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutLe(int n, uint v)
    {
        _acc |= (ulong)v << _n;
        _n += n;
        if (_n < 32) return;
        BinaryPrimitives.WriteUInt32LittleEndian(Buf.AsSpan(Pos, 4), (uint)_acc);
        Pos += 4;
        _n -= 32;
        _acc >>= 32;
    }

    /// <summary>flush_put_bits_le.</summary>
    public void FlushLe()
    {
        for (; _n > 0; _n -= 8, _acc >>= 8) Buf[Pos++] = (byte)_acc;
        _n = 0;
        _acc = 0;
    }

    /// <summary>align_put_bits.</summary>
    public void Align() => Put(-_n & 7, 0);

    /// <summary>ff_copy_bits.</summary>
    public void Copy(byte[] src, int off, int bits)
    {
        if (bits <= 0) return;
        if ((_n & 7) == 0 && bits >= 256)
        {
            Flush();
            int bytes = bits >> 3;
            src.AsSpan(off, bytes).CopyTo(Buf.AsSpan(Pos));
            Pos += bytes;
            off += bytes;
            bits &= 7;
        }
        for (; bits >= 32; bits -= 32, off += 4) Put(32, BinaryPrimitives.ReadUInt32BigEndian(src.AsSpan(off, 4)));
        for (; bits >= 8; bits -= 8) Put(8, src[off++]);
        if (bits > 0) Put(bits, (uint)(src[off] >> (8 - bits)));
    }

    /// <summary>Moves the contents to a larger buffer.</summary>
    public void Rebase(byte[] buf, int start, int size)
    {
        Buf.AsSpan(Start, Pos - Start).CopyTo(buf.AsSpan(start));
        Buf = buf;
        Pos += start - Start;
        Start = start;
        End = start + size;
    }
}
