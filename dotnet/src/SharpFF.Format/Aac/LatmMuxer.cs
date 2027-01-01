// Port of libavformat/latmenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Format.Aac;

/// <summary>LOAS/LATM ("latm") for AAC, ALS and already packed LATM streams.</summary>
internal sealed class LatmMuxer : Muxer
{
    private LatmPacker? _packer;

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId is not (CodecId.Aac or CodecId.Aac_latm or CodecId.Mp4als)) throw SharpFFException.InvalidArgument("Only AAC, LATM and ALS are supported");
        _packer = new(Streams[0].Par, Options.GetInt("smc-interval", 0x14, 1, 0xffff));
    }

    public override void WritePacket(Packet pkt) => IO.Write(_packer!.Pack(pkt));
}

/// <summary>Builds one AudioSyncStream frame per packet; also used by the MPEG-TS muxer.</summary>
internal sealed class LatmPacker
{
    private readonly CodecParameters _par;
    private const int MaxExtra = 1024, MaxFrame = 0x1fff;
    private readonly byte[] _buf = new byte[MaxFrame + MaxExtra + 1024];
    private readonly int _interval;
    private int _offset, _channelConfig, _counter;
    private AudioObjectType _type;
    private AdtsToAsc? _toAsc;
    private bool _checked;

    private void DecodeExtraData(ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxExtra) throw SharpFFException.InvalidData("Extradata is larger than currently supported.");
        if (!Mpeg4AudioConfig.TryParse(data, true, out var m4)) throw SharpFFException.InvalidData("invalid AudioSpecificConfig");
        if (m4.ObjectType > AudioObjectType.Sbr && m4.ObjectType != AudioObjectType.Als) throw SharpFFException.InvalidData($"Muxing MPEG-4 AOT {(int)m4.ObjectType} in LATM is not supported");
        (_offset, _channelConfig, _type) = (m4.SpecificOffset, m4.ChannelConfig, m4.ObjectType);
    }

    public LatmPacker(CodecParameters par, int interval = 0x14)
    {
        if (interval is < 1 or > 0xffff) throw SharpFFException.InvalidArgument("smc-interval is out of range");
        (_par, _interval) = (par, interval);
        if (par.CodecId != CodecId.Aac_latm && par.ExtraData.Length > 0) DecodeExtraData(par.ExtraData);
    }

    private static void CopyBits(ref BitWriter w, ReadOnlySpan<byte> src, int bits)
    {
        for (; bits >= 32; bits -= 32, src = src[4..]) w.Write(32, BinaryPrimitives.ReadUInt32BigEndian(src));
        for (; bits >= 8; bits -= 8, src = src[1..]) w.Write(8, src[0]);
        if (bits > 0) w.Write(bits, (uint)src[0] >> (8 - bits));
    }

    /// <summary>latm_write_frame_header</summary>
    private void WriteFrameHeader(ref BitWriter w, ReadOnlySpan<byte> extra)
    {
        w.WriteBit(_counter != 0);
        if (_counter == 0)
        {
            w.Write(2, 1);          // audioMuxVersion 0, allStreamsSameTimeFraming
            w.Write(6 + 4 + 3, 0);  // numSubFrames, numProgram, numLayer
            if (_type == AudioObjectType.Als) CopyBits(ref w, extra[(_offset >> 3)..], (extra.Length - (_offset >> 3)) * 8);
            else
            {
                // assumes not scalable and dependsOnCoreCoder == 0
                CopyBits(ref w, extra, _offset + 3);
                if (_channelConfig == 0)
                {
                    var r = new BitReader(extra);
                    r.Skip(_offset + 3);
                    AdtsToAsc.CopyPce(ref w, ref r);
                }
            }
            w.Write(3, 0);      // frameLengthType
            w.Write(8, 0xff);   // latmBufferFullness
            w.Write(2, 0);      // otherDataPresent, crcCheckPresent
        }
        _counter = (_counter + 1) % _interval;
    }

    /// <summary>The bytes to write for a packet, valid until the next call.</summary>
    public ReadOnlySpan<byte> Pack(Packet pkt)
    {
        var par = _par;
        if (!_checked)
        {
            _checked = true;
            if (par.CodecId == CodecId.Aac && AdtsToAsc.IsAdts(pkt.Data)) _toAsc = new(par.ExtraData);
        }
        _toAsc?.Filter(pkt);
        ReadOnlySpan<byte> d = pkt.Data;
        if (par.CodecId == CodecId.Aac_latm) return d;
        if (par.ExtraData.Length == 0)
        {
            if (d.Length > 2 && d[0] == 0x56 && d[1] >> 4 == 0xe && (BinaryPrimitives.ReadUInt16BigEndian(d[1..]) & MaxFrame) + 3 == d.Length)
                return d;
            if (pkt.GetSideData(PacketSideDataType.NewExtradata) is not { Length: > 0 } extra) throw SharpFFException.InvalidData("missing AudioSpecificConfig");
            DecodeExtraData(extra);
            par.ExtraData = extra;
        }
        if (d.Length > MaxFrame) throw TooLarge();
        var w = new BitWriter(_buf.AsSpan(3));
        WriteFrameHeader(ref w, par.ExtraData);
        int i = 0;
        for (; i <= d.Length - 255; i += 255) w.Write(8, 255);
        w.Write(8, (uint)(d.Length - i));
        if (d.Length > 0 && (d[0] & 0xe1) == 0x81)
        {   // convert a byte-aligned data stream element to a non-aligned one
            w.Write(8, d[0] & 0xfeu);
            d = d[1..];
        }
        CopyBits(ref w, d, d.Length * 8);
        w.Flush();
        int len = w.BytesWritten;
        if (len > MaxFrame) throw TooLarge();
        (_buf[0], _buf[1], _buf[2]) = (0x56, (byte)(0xe0 | len >> 8), (byte)len);
        return _buf.AsSpan(0, len + 3);
    }

    private static SharpFFException TooLarge() => SharpFFException.InvalidData("LATM packet size larger than maximum size 0x1fff");
}
