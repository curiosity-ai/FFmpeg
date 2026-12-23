// Replacement for libavcodec/put_bits.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace FFmpeg.Codec;

/// <summary>MSB-first bit writer over a caller supplied span. Overflow throws (span bounds check). Call Flush at the end.</summary>
public ref struct BitWriter(Span<byte> buffer)
{
    private readonly Span<byte> _buf = buffer;
    private ulong _acc;   // low _n bits are pending
    private int _n;
    private int _pos;

    /// <summary>put_bits_count.</summary>
    public readonly int Position => _pos * 8 + _n;
    /// <summary>Bytes completely written so far (all of them after Flush).</summary>
    public readonly int BytesWritten => _pos;
    public readonly int BitsLeft => _buf.Length * 8 - Position;

    /// <summary>put_bits: n in 0..32; bits above n must be zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(int n, uint value)
    {
        if (_n + n > 64) Drain();
        _acc = _acc << n | value;
        _n += n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Drain()
    {   // _n in 33..64 here
        BinaryPrimitives.WriteUInt32BigEndian(_buf.Slice(_pos, 4), (uint)(_acc >> (_n - 32)));
        _pos += 4;
        _n -= 32;
    }

    /// <summary>put_sbits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSigned(int n, int value) => Write(n, (uint)value & (uint)((1UL << n) - 1));
    public void WriteBit(bool b) => Write(1, b ? 1u : 0u);
    public void WriteLong(int n, ulong value)
    {
        if (n > 32) { Write(n - 32, (uint)(value >> 32)); n = 32; }
        Write(n, (uint)(value & (n == 32 ? uint.MaxValue : (1UL << n) - 1)));
    }

    /// <summary>set_ue_golomb_long.</summary>
    public void WriteUe(uint v)
    {
        ulong x = (ulong)v + 1;
        int e = BitOperations.Log2(x);
        WriteLong(2 * e + 1, x);
    }
    public void WriteSe(int v) => WriteUe(v > 0 ? (uint)(2 * v - 1) : (uint)(-2 * (long)v));

    /// <summary>align_put_bits: zero-pads to a byte boundary.</summary>
    public void AlignToByte() => Write(-_n & 7, 0);

    /// <summary>flush_put_bits: zero-pads to a byte and stores everything. Writing may continue afterwards.</summary>
    public void Flush()
    {
        AlignToByte();
        while (_n > 0)
        {
            _n -= 8;
            _buf[_pos++] = (byte)(_acc >> _n);
        }
        _acc = 0;
    }

    /// <summary>Byte-aligned bulk copy.</summary>
    public void WriteBytes(ReadOnlySpan<byte> data)
    {
        if ((_n & 7) == 0)
        {
            Flush();
            data.CopyTo(_buf[_pos..]);
            _pos += data.Length;
        }
        else foreach (byte b in data) Write(8, b);
    }
}
