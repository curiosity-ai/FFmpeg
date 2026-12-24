// Port of openh264 codec/common/inc/golomb_common.h, codec/encoder/core/inc/set_mb_syn_cabac.h and
// codec/encoder/core/src/set_mb_syn_cabac.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace FFmpeg.Codec.OpenH264;

/// <summary>Most significant bit first. Copy it to a local for a run of writes and store it back.</summary>
internal struct BitWriter
{
    public byte[] Buffer;
    public int Position;
    private uint _bits;
    private int _left;

    public BitWriter(byte[] buffer, int position)
    {
        Buffer = buffer;
        Position = position;
        _left = 32;
    }

    public readonly int BitCount => (Position << 3) + 32 - _left;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(int n, uint value)
    {
        if (n < _left)
        {
            _bits = (_bits << n) | value;
            _left -= n;
        }
        else
        {
            Spill(n - _left, value);
        }
    }

    private void Spill(int rest, uint value)
    {
        // _left is 32 only when no bit is pending, where the shift count would wrap.
        uint high = _left == 32 ? 0 : _bits << _left;
        BinaryPrimitives.WriteUInt32BigEndian(Buffer.AsSpan(Position, 4), high | (value >> rest));
        Position += 4;
        _bits = value & ((1u << rest) - 1);
        _left = 32 - rest;
    }

    public void PutFlag(bool value) => Put(1, value ? 1u : 0u);

    /// <summary>ue(v).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutUe(int value)
    {
        uint v = (uint)value + 1;
        int bits = 32 - BitOperations.LeadingZeroCount(v);
        if (bits <= 16)
        {
            Put(2 * bits - 1, v);
        }
        else
        {
            Put(bits - 1, 0);
            Put(bits, v);
        }
    }

    /// <summary>se(v).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutSe(int value) => PutUe(value > 0 ? 2 * value - 1 : -2 * value);

    /// <summary>Length of ue(value).</summary>
    public static int UeSize(int value) => 2 * BitOperations.Log2((uint)value + 1) + 1;

    public static int SeSize(int value) => UeSize(value > 0 ? 2 * value - 1 : -2 * value);

    /// <summary>Fills the last byte with ones, as a CABAC slice needs after its header.</summary>
    public void AlignOnes()
    {
        int n = _left & 7;
        if (n != 0) Put(n, (1u << n) - 1);
        Flush();
    }

    /// <summary>rbsp_trailing_bits().</summary>
    public void PutTrailing()
    {
        Put(1, 1);
        int n = _left & 7;
        if (n != 0) Put(n, 0);
        Flush();
    }

    private void Flush()
    {
        int bytes = (32 - _left) >> 3;
        for (int i = bytes - 1; i >= 0; i--) Buffer[Position++] = (byte)(_bits >> (8 * i));
        _bits = 0;
        _left = 32;
    }
}

/// <summary>The arithmetic coder. The low register collects up to 63 bits before it is written, so carries are rare.</summary>
internal struct CabacWriter
{
    public const int ContextCount = 460;

    private ulong _low;
    private int _lowBits;
    private int _renorm;
    private uint _range;
    private byte[] _buffer;
    private int _start;
    public int Position;
    /// <summary>State in bits 1..6, most probable symbol in bit 0.</summary>
    private byte[] _contexts;

    public void Start(byte[] buffer, int position, byte[] contexts)
    {
        _buffer = buffer;
        _start = Position = position;
        _contexts = contexts;
        _low = 0;
        _lowBits = 9;
        _renorm = 0;
        _range = 510;
    }

    public readonly int BitCount => ((Position - _start) << 3) + _lowBits - 9;

    /// <summary>Initial context states for a model (0 for I slices, cabac_init_idc + 1 for P) and slice QP.</summary>
    public static void InitContexts(Span<byte> contexts, int model, int qp)
    {
        var table = Tables.CabacContexts;
        for (int i = 0; i < ContextCount; i++)
        {
            int m = table[(i * 4 + model) * 2], n = table[(i * 4 + model) * 2 + 1];
            int pre = Math.Clamp(((m * qp) >> 4) + n, 1, 126);
            contexts[i] = (byte)(pre <= 63 ? (63 - pre) << 1 : ((pre - 64) << 1) | 1);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(int context, int bin)
    {
        ref byte state = ref _contexts[context];
        int s = state;
        uint lps = Tables.CabacRangeLps[(s >> 1) * 4 + (int)((_range >> 6) & 3)];
        uint range = _range - lps;
        if ((s & 1) == bin)
        {
            int shift = (int)(range >> 8) ^ 1;
            _range = range << shift;
            _renorm += shift;
            state = (byte)(Tables.CabacTransition[(s >> 1) * 2 + 1] << 1 | bin);
        }
        else
        {
            state = (byte)(Tables.CabacTransition[(s >> 1) * 2] << 1 | (s < 2 ? bin : s & 1));
            PutLps(range, lps);
        }
    }

    private void PutLps(uint range, uint lps)
    {
        UpdateLow();
        _low += range;
        int shift = BitOperations.LeadingZeroCount(lps) - 23;
        _range = lps << shift;
        _renorm = shift;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutBypass(int bin)
    {
        _renorm++;
        UpdateLow();
        _low += (uint)-bin & _range;
    }

    /// <summary>end_of_slice_flag = 0 and the like.</summary>
    public void PutNotEnd()
    {
        _range -= 2;
        int shift = (int)(_range >> 8) ^ 1;
        _range <<= shift;
        _renorm += shift;
    }

    /// <summary>Exp-Golomb code of order k in bypass bins.</summary>
    public void PutBypassUe(int k, int value)
    {
        while (value >= 1 << k)
        {
            PutBypass(1);
            value -= 1 << k++;
        }
        PutBypass(0);
        while (k-- > 0) PutBypass((value >> k) & 1);
    }

    /// <summary>Ends the slice, stop bit included.</summary>
    public void Finish()
    {
        _range -= 2;
        UpdateLow();
        _low += _range;
        _range = 2 << 7;
        _renorm = 7;
        UpdateLow();
        _low |= 0x80;
        int bits = _lowBits;
        ulong low = _low << (63 - bits);
        if ((long)low < 0) Carry();
        for (; (bits -= 8) >= 0; low <<= 8) _buffer[Position++] = (byte)(low >> 55);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateLow()
    {
        if (_lowBits + _renorm < 64)
        {
            _lowBits += _renorm;
            _low <<= _renorm;
        }
        else
        {
            WriteLow();
        }
        _renorm = 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteLow()
    {
        do
        {
            int shift = 63 - _lowBits;
            _low <<= shift;
            if ((long)_low < 0) Carry();
            var to = _buffer.AsSpan(Position, 6);
            BinaryPrimitives.WriteUInt32BigEndian(to, (uint)(_low >> 31));
            BinaryPrimitives.WriteUInt16BigEndian(to[4..], (ushort)(_low >> 15));
            Position += 6;
            _renorm -= shift;
            _lowBits = 15;
            _low &= 0x7fff;
        } while (_lowBits + _renorm > 63);
        _lowBits += _renorm;
        _low <<= _renorm;
    }

    private readonly void Carry()
    {
        for (int i = Position - 1; i >= _start && ++_buffer[i] == 0; i--) { }
    }

    /// <summary>Remembers what a later carry could change in the bytes already written; the struct itself is copied by the caller.</summary>
    public readonly (int Position, byte Value) SaveCarry()
    {
        int i = Position - 1;
        while (i > _start && _buffer[i] == 0xff) i--;
        return i < _start ? (i, (byte)0) : (i, _buffer[i]);
    }

    /// <summary>Undoes carries since <see cref="SaveCarry"/>. Call it on the restored copy.</summary>
    public readonly void RestoreCarry((int Position, byte Value) saved)
    {
        if (saved.Position < _start) return;
        _buffer[saved.Position] = saved.Value;
        _buffer.AsSpan(saved.Position + 1, Position - saved.Position - 1).Fill(0xff);
    }
}
