// Replacement for libavcodec/put_bits.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec;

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

    /// <summary>Starts a run of table-driven codes; nothing else may be written until <see cref="EndCodes"/>.</summary>
    internal CodePacker BeginCodes()
    {
        while (_n >= 8)
        {
            _n -= 8;
            _buf[_pos++] = (byte)(_acc >> _n);
        }
        return new(_buf, _pos, _acc << 1 << (63 - _n), (uint)_n);
    }

    internal void EndCodes(in CodePacker p)
    {
        _pos = p.Position;
        _n = (int)p.Bits;
        _acc = p.Accumulator >> 1 >> (63 - _n);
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

/// <summary>
/// Writes runs of variable length codes, four at a time, without a branch per code. A code is a table entry with the bits at the top and
/// the length (at most 32) in the low byte. The buffer needs 8 bytes beyond the last code.
/// </summary>
internal ref struct CodePacker(Span<byte> buffer, int position, ulong accumulator, uint bits)
{
    private readonly Span<byte> _buf = buffer;
    private ulong _acc = accumulator; // the pending bits are at the top
    private int _pos = position;
    private uint _n = bits;           // 0..7 between two calls

    public readonly int Position => _pos;
    public readonly uint Bits => _n;
    public readonly ulong Accumulator => _acc;

    public static ulong Entry(uint code, int length) => length == 0 ? 0 : (ulong)code << (64 - length) | (uint)length;

    /// <summary>The caller keeps the state in locals during a loop.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ulong a, ulong b, ulong c, ulong d)
    {
        // The sum of the lengths is in the low byte of n; shift counts only use its low 6 bits.
        ulong acc = _acc | a >> (int)_n, n = _n + a;
        acc |= b >> (int)n;
        n += b;
        acc |= c >> (int)n;
        n += c;
        acc |= d >> (int)n;
        n += d;
        if ((byte)n > 56)
        {
            // not in a method of its own: that would take the address of this and keep the state in memory
            Write(a);
            Write(b);
            Write(c);
            Write(d);
            return;
        }
        Commit(acc, (uint)(byte)n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ulong a)
    {
        uint n = _n;
        Commit(_acc | a >> (int)n, n + (byte)a);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Commit(ulong acc, uint n)
    {
        acc &= ~255UL; // the lengths of the entries
        BinaryPrimitives.WriteUInt64BigEndian(_buf.Slice(_pos, 8), acc);
        _pos += (int)(n >> 3);
        _acc = acc << (int)(n & 56);
        _n = n & 7;
    }

    /// <summary>One code per byte.</summary>
    public void Write(ReadOnlySpan<byte> symbols, ReadOnlySpan<ulong> table)
    {
        var w = this;
        var t = table[..256];
        for (; symbols.Length >= 4; symbols = symbols[4..])
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(symbols);
            w.Write(t[(byte)v], t[(byte)(v >> 8)], t[(byte)(v >> 16)], t[(int)(v >> 24)]);
        }
        foreach (byte b in symbols) w.Write(t[b]);
        this = w;
    }
}
