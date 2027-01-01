// Port of libavformat/adtsenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Format.Aac;

/// <summary>Raw ADTS AAC. Options: write_id3v2, write_apetag, write_mpeg2.</summary>
public sealed class AdtsMuxer : Muxer
{
    private const int MaxFrameBytes = (1 << 14) - 1;
    private bool _writeAdts, _apeTag;
    private uint _objectType, _rateIndex, _channelConfig, _mpegId;
    private byte[] _pce = [];

    private void DecodeExtraData(ReadOnlySpan<byte> data)
    {
        if (!Mpeg4AudioConfig.TryParse(data, true, out var cfg)) throw SharpFFException.InvalidData("Error parsing AudioSpecificConfig extradata!");
        _objectType = (uint)cfg.ObjectType - 1;
        _rateIndex = (uint)cfg.SamplingIndex;
        _channelConfig = (uint)cfg.ChannelConfig;
        if (_objectType > 3) throw SharpFFException.InvalidData($"MPEG-4 AOT {_objectType + 1} is not allowed in ADTS");
        if (_rateIndex == 15) throw SharpFFException.InvalidData("Escape sample rate index illegal in ADTS");
        if (_channelConfig > 7) throw SharpFFException.InvalidData("channelConfiguration > 7 is not supported in ADTS");
        var br = new BitReader(data);
        br.Skip(cfg.SpecificOffset);
        if (br.ReadBit()) throw SharpFFException.InvalidData("960/120 MDCT window is not allowed in ADTS");
        if (br.ReadBit()) throw SharpFFException.InvalidData("Scalable configurations are not allowed in ADTS");
        if (br.ReadBit()) throw SharpFFException.InvalidData("Extension flag is not allowed in ADTS");
        if (_channelConfig == 0)
        {
            Span<byte> pce = stackalloc byte[320];
            int size = (AdtsToAsc.CopyPce(data, br.Position, pce, true, out _) + 3) / 8;
            _pce = pce[..size].ToArray();
        }
        _writeAdts = true;
    }

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId != CodecId.Aac) throw SharpFFException.InvalidArgument("adts: exactly one AAC audio stream is required");
        _apeTag = Options.GetBool("write_apetag", 0) != 0;
        _mpegId = Options.GetBool("write_mpeg2", 0) != 0 ? 1u : 0;
        if (Streams[0].Par.ExtraData is { Length: > 0 } extra) DecodeExtraData(extra);
        if (Options.GetBool("write_id3v2", 0) != 0) Id3Writer.WriteSimple(this, 4);
    }

    public override void WritePacket(Packet pkt)
    {
        if (pkt.Size == 0) return;
        var par = Streams[0].Par;
        if (par.ExtraData.Length == 0 && pkt.GetSideData(PacketSideDataType.NewExtradata) is { Length: > 0 } extra)
        {
            DecodeExtraData(extra);
            par.ExtraData = extra;
        }
        if (_writeAdts)
        {
            uint size = (uint)(AdtsHeader.Size + pkt.Size + _pce.Length);
            if (size > MaxFrameBytes) throw SharpFFException.InvalidData($"frame size too large: {size} (max {MaxFrameBytes})");
            Span<byte> buf = stackalloc byte[AdtsHeader.Size];
            var w = new BitWriter(buf);
            w.Write(12, 0xfff);
            w.Write(1, _mpegId);
            w.Write(3, 1);  // layer 0, protection absent
            w.Write(2, _objectType);
            w.Write(4, _rateIndex);
            w.Write(1, 0);  // private bit
            w.Write(3, _channelConfig);
            w.Write(4, 0);  // original, home, copyright id bit and start
            w.Write(13, size);
            w.Write(11, 0x7ff); // buffer fullness
            w.Write(2, 0);  // one raw data block
            w.Flush();
            IO.Write(buf);
            IO.Write(_pce);
            _pce = [];
        }
        IO.Write(pkt.Data);
    }

    public override void WriteTrailer()
    {
        if (_apeTag) TagWriter.WriteApe(IO, Metadata);
    }
}
