// Port of libavcodec/bsf/{dca_core,truehd_core}.c and of ff_mlp_read_major_sync's checks (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Codec.Mlp;
using FFmpeg.Util;

namespace FFmpeg.Format;

/// <summary>Keeps only the core of DTS-HD packets.</summary>
internal sealed class DcaCoreFilter : PacketFilter
{
    public override CodecParameters OutputParameters { get; }

    public DcaCoreFilter(CodecParameters par) => (OutputParameters = par.Clone()).Profile = -99;

    public override bool Filter(Packet p)
    {
        var d = p.Data;
        if (d.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(d) != 0x7ffe8001) return true;
        int size = d.Length < 8 ? 1 : ((d[5] << 16 | d[6] << 8 | d[7]) >> 4 & 0x3fff) + 1;
        if (size <= d.Length) p.Shrink(size);
        return true;
    }
}

/// <summary>Removes the substreams with objects (Atmos) from TrueHD.</summary>
internal sealed class TrueHdCoreFilter : PacketFilter
{
    private int _substreams;
    private byte[] _unit = [];

    public override CodecParameters OutputParameters { get; }

    public TrueHdCoreFilter(CodecParameters par) => (OutputParameters = par.Clone()).Profile = -99;

    public override bool Filter(Packet p)
    {
        var d = p.Data;
        if (d.Length < 4) throw FFmpegException.InvalidData("TrueHD packet too small");
        int inSize = (BinaryPrimitives.ReadUInt16BigEndian(d) & 0xfff) * 2;
        if (inSize < 4 || inSize > d.Length) throw FFmpegException.InvalidData("invalid TrueHD access unit size");
        int pos = 4;
        bool header = d.Length >= 8 && BinaryPrimitives.ReadUInt32BigEndian(d[4..]) == 0xf8726fba;
        if (header)
        {
            if (MlpCommon.MajorSyncSize(d[4..], out _substreams) is not (> 0 and var n)) throw FFmpegException.InvalidData("invalid TrueHD major sync");
            pos += n;
        }
        if (_substreams > 4) throw FFmpegException.InvalidData("too many TrueHD substreams");

        Span<ushort> units = stackalloc ushort[4], optional = stackalloc ushort[4];
        int last = 0, bytes = 0;
        for (int i = 0; i < _substreams; i++)
        {
            if (pos + 2 > d.Length) throw FFmpegException.InvalidData("truncated TrueHD access unit");
            units[i] = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
            pos += 2;
            if (i < 3) (last, bytes) = ((units[i] & 0xfff) * 2, bytes + 2);
            if ((units[i] & 0x8000) == 0) continue;
            if (pos + 2 > d.Length) throw FFmpegException.InvalidData("truncated TrueHD access unit");
            optional[i] = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
            pos += 2;
            if (i < 3) bytes += 2;
        }
        int end = pos - 4, size = end + 4 + last;
        if (size >= inSize) return true;

        int reduce = end - (header ? 28 : 0) - bytes;
        if (reduce < 0) throw FFmpegException.InvalidData("invalid TrueHD access unit");
        ushort dts = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
        Span<byte> sync = stackalloc byte[28];
        if (header)
        {
            d.Slice(4, 28).CopyTo(sync);
            sync[16] = (byte)(sync[16] & 0x0c | Math.Min(_substreams, 3) << 4);
            sync[17] &= 0x7f;
            sync[25] &= 0xfe;
            BinaryPrimitives.WriteUInt16LittleEndian(sync[26..], MlpCommon.Checksum16(sync[..26]));
        }
        size -= reduce;
        if (_unit.Length < size) _unit = new byte[size * 2];
        d.Slice(reduce, size).CopyTo(_unit);
        d = _unit.AsSpan(0, size);

        BinaryPrimitives.WriteUInt16BigEndian(d[2..], dts);
        int parity = dts ^ size / 2, o = header ? 32 : 4;
        for (int i = 0; i < Math.Min(_substreams, 3); i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(d[o..], units[i]);
            parity ^= units[i];
            o += 2;
            if ((units[i] & 0x8000) == 0) continue;
            BinaryPrimitives.WriteUInt16BigEndian(d[o..], optional[i]);
            parity ^= optional[i];
            o += 2;
        }
        parity ^= parity >> 8;
        parity ^= parity >> 4;
        BinaryPrimitives.WriteUInt16BigEndian(d, (ushort)((parity & 0xf ^ 0xf) << 12 | size / 2 & 0xfff));
        if (header) sync.CopyTo(d[4..]);
        p.CopyFrom(d);
        return true;
    }
}
