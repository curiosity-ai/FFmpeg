// Port of libavcodec/bsf/pgs_frame_merge.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>Joins the segments of a display set in one packet.</summary>
internal sealed class PgsFrameMergeFilter : PacketFilter
{
    private const int Presentation = 0x16, EndDisplaySet = 0x80;

    private readonly Packet _in = new(), _buffer = new();
    private byte[] _data = [];
    private int _size;
    private bool _presentationFound;
    private PacketFlags _flags;

    public override bool Filter(Packet pkt)
    {
        if (pkt.Size == 0) return false;
        _in.MoveFrom(pkt);
        return Next(pkt);
    }

    public override bool Next(Packet pkt)
    {
        if (_in.Size == 0) return false;
        _in.Flags &= ~PacketFlags.Key; // found in the stream
        ReadOnlySpan<byte> d = _in.Data;
        int size = d.Length, i = 0;
        bool display = false, presentation = false;
        while (i + 3 <= d.Length)
        {
            int type = d[i], length = BinaryPrimitives.ReadUInt16BigEndian(d[(i + 1)..]) + 3;
            if (i + length > d.Length || type == Presentation && (_presentationFound || length < 11)) break;
            if (type == Presentation)
            {
                _presentationFound = presentation = true;
                if ((d[i + 10] & 0xc0) != 0) _flags |= PacketFlags.Key; else _flags &= ~PacketFlags.Key;
            }
            i += length;
            if (type != EndDisplaySet) continue;
            (size, display) = (i, true);
            break;
        }
        if (display && _size == 0 && size == d.Length) return Output(pkt, _in);
        if (!display && i != d.Length)
        {
            Log.Warn("Failed to parse PGS segments.");
            (size, display) = (d.Length, true);
            _flags |= PacketFlags.Corrupt;
        }
        if (presentation) _buffer.CopyProps(_in);
        if (_data.Length - _size < size) Array.Resize(ref _data, Math.Max(checked(_size + size), _data.Length * 2));
        d[..size].CopyTo(_data.AsSpan(_size));
        _size += size;
        if (size == d.Length) _in.Unref(); else _in.TrimStart(size);
        return display && OutputBuffer(pkt);
    }

    public override bool Flush(Packet pkt)
    {
        if (_size == 0) return false;
        _flags |= PacketFlags.Corrupt;
        return OutputBuffer(pkt);
    }

    private bool OutputBuffer(Packet pkt)
    {
        _buffer.CopyFrom(_data.AsSpan(0, _size));
        _size = 0;
        return Output(pkt, _buffer);
    }

    private bool Output(Packet pkt, Packet src)
    {
        if (!_presentationFound) _flags |= PacketFlags.Corrupt;
        _presentationFound = false;
        src.Flags |= _flags;
        _flags = PacketFlags.None;
        pkt.MoveFrom(src);
        return true;
    }
}
