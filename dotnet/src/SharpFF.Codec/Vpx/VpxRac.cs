// Port of libavcodec/vpx_rac.{c,h} and vp89_rac.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

/// <summary>
/// The VP7/VP8/VP9 bool decoder with a 64 bit window. Each decoder works on its own zero padded copy of the partition (see
/// <see cref="VpxRacBuffer"/>), so refills need no end-of-data branch. Copy the struct to a local in hot loops.
/// </summary>
internal struct VpxRac
{
    /// <summary>Zero bytes that must follow each partition.</summary>
    public const int Padding = 8;

    private ulong _value;   // the 8 bits compared with the split are at the top
    private int _high;
    private int _count;     // valid bits of _value beyond the top 8
    private int _pos;       // next byte; may run past _limit
    private int _limit;     // first zero byte after the data
    private byte[] _buf;
    private int _endReached;

    /// <param name="pos">Start of the partition in its padded copy.</param>
    /// <param name="limit">Position behind the last byte C would load; <see cref="Padding"/> zero bytes follow.</param>
    public VpxRac(byte[] buf, int pos, int limit)
    {
        _buf = buf;
        _pos = pos + 8;
        _limit = limit;
        _value = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(pos, 8));
        _high = 255;
        _count = 56;
        _endReached = 0;
    }

    /// <summary>Takes over the state of a local copy of this decoder; leaves out the buffer, whose store would need a write barrier.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Update(in VpxRac copy) => (_value, _high, _count, _pos, _endReached) = (copy._value, copy._high, copy._count, copy._pos, copy._endReached);

    /// <summary>vpx_rac_is_end: true when the data ended some calls ago.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsEnd()
    {
        // equivalent to end <= buffer &amp;&amp; bits >= 0 of the 16 bit refill in C
        if (8 * (_pos - _limit) - _count >= 0) _endReached++;
        return _endReached > 10;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Renorm()
    {
        int shift = BitOperations.LeadingZeroCount((uint)_high) - 24;
        _high <<= shift;
        _value <<= shift;
        _count -= shift;
        if (_count < 0)
        {
            int valid = _count + 8;
            _value |= BinaryPrimitives.ReadUInt64BigEndian(new ReadOnlySpan<byte>(_buf, Math.Min(_pos, _limit), 8)) >> valid;
            int bytes = (64 - valid) >> 3;
            _pos += bytes;
            _count += bytes * 8;
        }
    }

    /// <summary>vpx_rac_get_prob without a data dependent branch.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(int prob)
    {
        Renorm();
        int low = 1 + (((_high - 1) * prob) >> 8);
        ulong split = (ulong)(uint)low << 56;
        int bit = _value >= split ? 1 : 0;
        _value -= split & (ulong)-(long)bit;
        _high = low + ((_high - 2 * low) & -bit);
        return bit;
    }

    /// <summary>vpx_rac_get_prob_branchy: for decisions that are branched on anyway.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool GetBranchy(int prob)
    {
        Renorm();
        int low = 1 + (((_high - 1) * prob) >> 8);
        ulong split = (ulong)(uint)low << 56;
        if (_value >= split)
        {
            _high -= low;
            _value -= split;
            return true;
        }
        _high = low;
        return false;
    }

    /// <summary>vp89_rac_get.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Bit() => Get(128);

    /// <summary>vp89_rac_get_uint.</summary>
    public int UInt(int bits)
    {
        int v = 0;
        while (bits-- > 0) v = v << 1 | Get(128);
        return v;
    }

    /// <summary>vp89_rac_get_tree.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Tree(ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> probs)
    {
        int i = 0;
        do i = tree[2 * i + Get(probs[i])];
        while (i > 0);
        return -i;
    }
}

/// <summary>Owns the padded partition copies of one frame.</summary>
internal sealed class VpxRacBuffer
{
    private byte[] _buf = [];
    private int _used;

    public int Used => _used;
    /// <summary>Forgets the partitions added since <see cref="Used"/> had this value.</summary>
    public void Rewind(int used) => _used = used;

    /// <summary>Starts a new frame; <paramref name="total"/> is the size of the whole packet, <paramref name="partitions"/> an upper bound of Add calls.</summary>
    public void Reset(int total, int partitions)
    {
        int need = total + partitions * (VpxRac.Padding + 8);
        if (_buf.Length < need) _buf = new byte[need + need / 2];
        _used = 0;
    }

    /// <summary>
    /// ff_vpx_init_range_decoder for <paramref name="size"/> bytes at <paramref name="start"/>. As in C, up to two bytes behind the
    /// partition are part of the data, therefore the whole padded packet is passed.
    /// </summary>
    public VpxRac Add(ReadOnlySpan<byte> packet, int start, int size)
    {
        if (size < 1) throw SharpFFException.InvalidData("empty partition");
        int loaded = size <= 3 ? 3 : 3 + ((size - 3 + 1) & ~1);
        int pos = _used, end = pos + loaded;
        packet.Slice(start, loaded).CopyTo(_buf.AsSpan(pos));
        _buf.AsSpan(end, VpxRac.Padding).Clear();
        _used = end + VpxRac.Padding;
        return new VpxRac(_buf, pos, end);
    }
}
