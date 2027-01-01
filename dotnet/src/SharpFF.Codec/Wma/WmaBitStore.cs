// Port of ff_wma_copy_bits and the save_bits functions of libavcodec/wmaprodec.c and wmalosslessdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.Wma;

/// <summary>The bit reservoir of WMA Pro and Lossless: bits of a frame collected from several packets.</summary>
internal sealed class WmaBitStore(int size)
{
    private readonly byte[] _data = new byte[size + 64];
    private int _written; // position of the bit writer
    public int Size => size;
    /// <summary>num_saved_bits</summary>
    public int Bits;
    /// <summary>frame_offset</summary>
    public int Offset;
    /// <summary>Bit position of the reader of the saved frame.</summary>
    public int Position;
    public int Written => _written;

    public BitReader Reader()
    {
        var r = new BitReader(_data.AsSpan(0, (Bits + 7) >> 3));
        r.Skip(Position);
        return r;
    }

    public void ResetWriter() => _written = 0;

    /// <summary>Copies <paramref name="len"/> bits at bit <paramref name="pos"/> of <paramref name="src"/>.</summary>
    public void Save(ReadOnlySpan<byte> src, int pos, int len, bool append)
    {
        if (!append)
        {
            Offset = Bits = _written = pos & 7;
            _data[0] = 0;
        }
        Bits += len;
        int d = _written;
        _written += len;
        int shift = (pos & 7) - (d & 7), s = pos >> 3, o = d >> 3;
        if (shift == 0)
        {
            int head = d & 7, end = (head + len + 7) >> 3;
            byte first = _data[o];
            src.Slice(s, end).CopyTo(_data.AsSpan(o));
            if (head > 0) _data[o] = (byte)((first & 0xff00 >> head) | (_data[o] & 0xff >> head));
        }
        else
        {
            var r = new BitReader(src);
            r.Skip(pos);
            int n = Math.Min(-d & 7, len);
            if (n > 0)
            {
                int used = d & 7;
                _data[o] = (byte)((_data[o] & 0xff00 >> used) | (int)r.Read(n) << (8 - used - n));
                (o, len) = (o + 1, len - n);
            }
            for (; len >= 32; len -= 32, o += 4) BinaryPrimitives.WriteUInt32BigEndian(_data.AsSpan(o), r.Read(32));
            for (; len >= 8; len -= 8) _data[o++] = (byte)r.Read(8);
            if (len > 0) _data[o++] = (byte)(r.Read(len) << (8 - len));
        }
        int tail = _written & 7; // the bits after the end are zero
        if (tail > 0) _data[_written >> 3] &= (byte)(0xff00 >> tail);
        Position = Offset;
    }

    public void Clear() => (Bits, Offset, Position, _written) = (0, 0, 0, 0);
}
