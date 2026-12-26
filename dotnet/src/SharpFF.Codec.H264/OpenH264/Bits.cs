// Port of openh264 codec/common/inc/golomb_common.h, codec/encoder/core/inc/set_mb_syn_cabac.h and
// codec/encoder/core/src/set_mb_syn_cabac.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.OpenH264;

/// <summary>
/// Most significant bit first, written in groups of 32 bits. Copy it to a local for a run of writes and store it back;
/// every method called on that local must be inlined, or it lives in memory.
/// </summary>
internal struct BitWriter
{
    public byte[] Buffer;
    public int Position;
    /// <summary>Bits not written yet, fewer than 32 of them, below what is left of older ones.</summary>
    private ulong _bits;
    private int _count;

    public BitWriter(byte[] buffer, int position)
    {
        Buffer = buffer;
        Position = position;
    }

    public readonly int BitCount => (Position << 3) + _count;

    /// <summary>Up to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Put(int n, uint value)
    {
        _bits = (_bits << n) | value;
        _count += n;
        if (_count < 32) return;
        _count -= 32;
        BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(Buffer, Position, 4), (uint)(_bits >> _count));
        Position += 4;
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
        int n = -_count & 7;
        if (n != 0) Put(n, (1u << n) - 1);
        Flush();
    }

    /// <summary>rbsp_trailing_bits().</summary>
    public void PutTrailing()
    {
        Put(1, 1);
        int n = -_count & 7;
        if (n != 0) Put(n, 0);
        Flush();
    }

    private void Flush()
    {
        int bytes = _count >> 3;
        for (int i = bytes - 1; i >= 0; i--) Buffer[Position++] = (byte)(_bits >> (8 * i));
        _count = 0;
    }
}

/// <summary>
/// The arithmetic coder. The low register collects up to 63 bits before some are written, so carries are rare.
/// Which symbol comes is hard to predict, so <see cref="Put"/> does without a branch on it.
/// Like <see cref="BitWriter"/>, use it as a local for a run of symbols.
/// </summary>
internal struct CabacWriter
{
    public const int ContextCount = 460;

    /// <summary>Per context state and symbol: the next state.</summary>
    private static readonly byte[] Next = MakeNext();

    private ulong _low;
    /// <summary>Position of the carry bit in the low register.</summary>
    private int _lowBits;
    /// <summary>Bits the reference has not shifted in yet, which it does not count in the size.</summary>
    private int _pending;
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
        _pending = 0;
        _range = 510;
    }

    public readonly int BitCount => ((Position - _start) << 3) + _lowBits - _pending - 9;

    private static byte[] MakeNext()
    {
        var next = new byte[256];
        for (int s = 0; s < 128; s++)
        {
            int likely = s & 1;
            next[2 * s + likely] = (byte)(Tables.CabacTransition[(s >> 1) * 2 + 1] << 1 | likely);
            // In state 0 the symbols change places.
            next[2 * s + (likely ^ 1)] = (byte)(Tables.CabacTransition[(s >> 1) * 2] << 1 | (s < 2 ? likely ^ 1 : likely));
        }
        return next;
    }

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
        state = Next[(byte)(2 * s + bin)];
        uint lps = Tables.CabacRangeLps[((s << 1) & 0xfc) | (int)((_range >> 6) & 3)];
        uint range = _range - lps;
        uint unlikely = (uint)-((s ^ bin) & 1);
        _low += range & unlikely;
        range = (range & ~unlikely) | (lps & unlikely);
        int shift = BitOperations.LeadingZeroCount(range) - 23;
        _range = range << shift;
        _pending = (_pending & (int)~unlikely) + shift;
        Shift(shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PutBypass(int bin)
    {
        _low = (_low << 1) + ((uint)-bin & _range);
        _pending = 0;
        _lowBits++;
        if (_lowBits >= FullBits) Write();
    }

    /// <summary>end_of_slice_flag = 0 and the like.</summary>
    public void PutNotEnd()
    {
        _range -= 2;
        int shift = (int)(_range >> 8) ^ 1;
        _range <<= shift;
        _pending += shift;
        Shift(shift);
    }

    /// <summary>Exp-Golomb code of order k in bypass bins.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
        _low = (_low + _range - 2) << 7 | 0x80;
        int bits = _lowBits + 7;
        ulong low = _low << (63 - bits);
        if ((long)low < 0) Carry();
        for (; (bits -= 8) >= 0; low <<= 8) _buffer[Position++] = (byte)(low >> 55);
    }

    /// <summary>From here on the next symbol could overflow the low register; a symbol adds up to 7 bits.</summary>
    private const int FullBits = 56;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Shift(int n)
    {
        _low <<= n;
        _lowBits += n;
        if (_lowBits >= FullBits) Write();
    }

    /// <summary>Writes 40 bits. Inlined apart from the write itself, so that the struct can stay in registers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write()
    {
        _lowBits -= 40;
        Write(_buffer, _start, Position, _low >> _lowBits);
        Position += 5;
        _low &= (1UL << _lowBits) - 1;
    }

    /// <param name="bits">40 bits, the carry on top.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Write(byte[] buffer, int start, int position, ulong bits)
    {
        if (bits >> 40 != 0) Carry(buffer, start, position);
        var to = buffer.AsSpan(position, 5);
        to[0] = (byte)(bits >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(to[1..], (uint)bits);
    }

    private readonly void Carry() => Carry(_buffer, _start, Position);

    private static void Carry(byte[] buffer, int start, int position)
    {
        for (int i = position - 1; i >= start && ++buffer[i] == 0; i--) { }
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
