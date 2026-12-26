// Replacement for libavcodec/get_bits.h / bitstream.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>
/// MSB-first bit reader with a 64-bit cache. Reading past the end yields zero bits and a negative <see cref="BitsLeft"/>;
/// it never throws. After any Refill at least 56 bits are buffered.
/// Performance: in hot loops copy the struct to a local (<c>var br = ctx;</c>), work on the local, and store it back:
/// the JIT can then keep the cache in registers.
/// </summary>
public ref struct BitReader
{
    private ReadOnlySpan<byte> _buf;
    private ulong _cache;    // valid bits are left-aligned
    private int _valid;      // number of valid bits in _cache
    private int _next;       // next byte to load
    private readonly int _sizeBits;

    /// <param name="data">Payload; pass <c>packet.PaddedData</c> plus <paramref name="sizeBytes"/> to keep the fast refill path up to the last byte.</param>
    /// <param name="sizeBytes">Real payload size when data includes padding.</param>
    public BitReader(ReadOnlySpan<byte> data, int sizeBytes = -1)
    {
        _buf = data;
        _sizeBits = checked((sizeBytes < 0 ? data.Length : sizeBytes) * 8);
        Refill();
    }

    public readonly int SizeInBits => _sizeBits;
    /// <summary>The buffer that positions count from, for loops with their own bit reading.</summary>
    public readonly ReadOnlySpan<byte> Buffer => _buf;
    /// <summary>The bits at hand for a loop that keeps them in locals: left-aligned bits, their number, and the next byte to load.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly void GetState(out ulong cache, out int valid, out int next) => (cache, valid, next) = (_cache, _valid, _next);
    /// <summary>Puts back what <see cref="GetState"/> returned, after reading and refilling in the same way as this struct.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetState(ulong cache, int valid, int next) => (_cache, _valid, _next) = (cache, valid, next);
    /// <summary>get_bits_count.</summary>
    public readonly int Position { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _next * 8 - _valid; }
    /// <summary>get_bits_left.</summary>
    public readonly int BitsLeft { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _sizeBits - Position; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        int next = _next;
        if ((uint)next + 8 <= (uint)_buf.Length)
        {
            _cache |= BinaryPrimitives.ReadUInt64BigEndian(_buf.Slice(next, 8)) >> _valid;
            _next = next + ((63 - _valid) >> 3);
            _valid |= 56;
        }
        else RefillSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefillSlow()
    {
        while (_valid <= 56)
        {
            if ((uint)_next < (uint)_buf.Length) _cache |= (ulong)_buf[_next] << (56 - _valid);
            _next++;
            _valid += 8;
        }
    }

    /// <summary>Guarantees n (&lt;= 56) buffered bits so that several *Unchecked calls can follow.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ensure(int n) { if (_valid < n) Refill(); }

    /// <summary>get_bits: n in 1..32 (0 also returns 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read(int n)
    {
        if (_valid < n) Refill();
        return ReadUnchecked(n);
    }

    /// <summary>Read without refill; requires a preceding <see cref="Ensure"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUnchecked(int n)
    {
        uint r = (uint)(_cache >> 1 >> (63 - n));
        _cache <<= n;
        _valid -= n;
        return r;
    }

    /// <summary>get_sbits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSigned(int n)
    {
        if (n == 0) return 0;
        if (_valid < n) Refill();
        int r = (int)((long)_cache >> (64 - n));
        _cache <<= n;
        _valid -= n;
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBit()
    {
        if (_valid < 1) Refill();
        bool r = (long)_cache < 0;
        _cache <<= 1;
        _valid--;
        return r;
    }

    /// <summary>get_bits1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBit1() => ReadBit() ? 1 : 0;

    /// <summary>get_bits64: n in 0..64.</summary>
    public ulong ReadLong(int n) => n <= 32 ? Read(n) : (ulong)Read(n - 32) << 32 | Read(32);

    /// <summary>show_bits: n in 1..32.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Peek(int n)
    {
        if (_valid < n) Refill();
        return (uint)(_cache >> 1 >> (63 - n));
    }

    /// <summary>The next bits left-aligned in 64 bits (at least 56 valid).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong PeekCache() { Refill(); return _cache; }

    /// <summary>skip_bits for n already buffered (after Peek/Ensure).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SkipUnchecked(int n) { _cache <<= n; _valid -= n; }

    /// <summary>skip_bits_long: any n; negative counts go back, but not before the start of the data.</summary>
    public void Skip(int n)
    {
        if (n >= 0 && n < _valid) { SkipUnchecked(n); return; }
        Seek((int)Math.Clamp(Position + (long)n, 0, int.MaxValue - 128));
    }

    /// <summary>Absolute reposition in bits.</summary>
    public void Seek(int bitPos)
    {
        _next = bitPos >> 3;
        _cache = 0;
        _valid = 0;
        Refill();
        SkipUnchecked(bitPos & 7);
    }

    /// <summary>align_get_bits.</summary>
    public void AlignToByte() => SkipUnchecked(_valid & 7);

    /// <summary>Number of leading zero bits before the next 1 (get_unary with stop=1), consuming the terminator; stops at the end of data.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadUnaryZeros()
    {
        int total = 0;
        while (true)
        {
            int z = BitOperations.LeadingZeroCount(_cache);
            if (z < _valid)
            {
                SkipUnchecked(z);
                SkipUnchecked(1);
                return total + z;
            }
            total += _valid;
            _cache = 0;
            _valid = 0;
            if (BitsLeft <= 0) return total;
            Refill();
        }
    }

    /// <summary>get_ue_golomb_long.</summary>
    public uint ReadUe()
    {
        ulong c = PeekCache();
        int z = BitOperations.LeadingZeroCount(c);
        if (z > 32) { Skip(z < 56 ? 2 * z + 1 : 65); return uint.MaxValue; }
        if (2 * z + 1 <= 56)
        {
            uint r = (uint)((c >> (63 - 2 * z)) - 1);
            SkipUnchecked(2 * z + 1);
            return r;
        }
        SkipUnchecked(z);
        return (uint)(ReadLong(z + 1) - 1);
    }

    /// <summary>get_se_golomb_long.</summary>
    public int ReadSe()
    {
        uint u = ReadUe();
        int half = (int)(u >> 1);
        return (u & 1) != 0 ? half + 1 : -half;
    }

    /// <summary>get_vlc2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadVlc(Vlc vlc)
    {
        if (_valid < 32) Refill();
        int bits = vlc.Bits;
        ReadOnlySpan<int> t = vlc.Table;
        int e = t[(int)(_cache >> (64 - bits))];
        int len = (sbyte)e;
        while (len < 0)
        {
            SkipUnchecked(bits);
            bits = -len;
            e = t[(e >> 8) + (int)(_cache >> (64 - bits))];
            len = (sbyte)e;
        }
        SkipUnchecked(len);
        return e >> 8;
    }
}

/// <summary>LSB-first bit reader (get_bits.h with BITSTREAM_READER_LE). Same over-read rules as <see cref="BitReader"/>.</summary>
public ref struct BitReaderLE
{
    private ReadOnlySpan<byte> _buf;
    private ulong _cache;
    private int _valid, _next;
    private readonly int _sizeBits;

    public BitReaderLE(ReadOnlySpan<byte> data, int sizeBytes = -1)
    {
        _buf = data;
        _sizeBits = checked((sizeBytes < 0 ? data.Length : sizeBytes) * 8);
        Refill();
    }

    public readonly int SizeInBits => _sizeBits;
    public readonly int Position => _next * 8 - _valid;
    public readonly int BitsLeft => _sizeBits - Position;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        if ((uint)_next + 8 <= (uint)_buf.Length)
        {
            _cache |= BinaryPrimitives.ReadUInt64LittleEndian(_buf.Slice(_next, 8)) << _valid;
            _next += (63 - _valid) >> 3;
            _valid |= 56;
            return;
        }
        while (_valid <= 56)
        {
            if ((uint)_next < (uint)_buf.Length) _cache |= (ulong)_buf[_next] << _valid;
            _next++;
            _valid += 8;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Peek(int n)
    {
        if (_valid < n) Refill();
        return (uint)(_cache & ((1UL << n) - 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SkipUnchecked(int n) { _cache >>= n; _valid -= n; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Read(int n)
    {
        uint r = Peek(n);
        SkipUnchecked(n);
        return r;
    }

    /// <summary>Makes sure that the next 56 bits are in the cache, for reads with <see cref="PeekUnchecked"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fill() => Refill();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint PeekUnchecked(int n) => (uint)_cache & (1u << n) - 1;

    /// <summary>get_vlc2, with a table created for little-endian codes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadVlc(Vlc vlc)
    {
        if (_valid < 32) Refill();
        int bits = vlc.Bits;
        ReadOnlySpan<int> t = vlc.Table;
        int e = t[(int)_cache & ((1 << bits) - 1)];
        int len = (sbyte)e;
        while (len < 0)
        {
            SkipUnchecked(bits);
            bits = -len;
            e = t[(e >> 8) + ((int)_cache & ((1 << bits) - 1))];
            len = (sbyte)e;
        }
        SkipUnchecked(len);
        return e >> 8;
    }

    public int ReadSigned(int n) => n == 0 ? 0 : (int)(Read(n) << (32 - n)) >> (32 - n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBit() => Read(1) != 0;
    public ulong ReadLong(int n) => n <= 32 ? Read(n) : Read(32) | (ulong)Read(n - 32) << 32;

    /// <summary>skip_bits_long: any n; negative counts go back, but not before the start of the data.</summary>
    public void Skip(int n)
    {
        if (n >= 0 && n < _valid) { SkipUnchecked(n); return; }
        Seek((int)Math.Clamp(Position + (long)n, 0, int.MaxValue - 128));
    }

    public void Seek(int bitPos)
    {
        _next = bitPos >> 3;
        _cache = 0;
        _valid = 0;
        Refill();
        SkipUnchecked(bitPos & 7);
    }

    public void AlignToByte() => SkipUnchecked(_valid & 7);

    /// <summary>Trailing zero count before the next 1, consuming the terminator; stops at the end of data.</summary>
    public int ReadUnaryZeros()
    {
        int total = 0;
        while (true)
        {
            int z = BitOperations.TrailingZeroCount(_cache);
            if (z < _valid)
            {
                SkipUnchecked(z);
                SkipUnchecked(1);
                return total + z;
            }
            total += _valid;
            _cache = 0;
            _valid = 0;
            if (BitsLeft <= 0) return total;
            Refill();
        }
    }
}
