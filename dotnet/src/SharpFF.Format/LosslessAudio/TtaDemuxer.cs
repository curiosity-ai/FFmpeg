// Port of libavformat/tta.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.LosslessAudio;

public sealed class TtaDemuxer : Demuxer
{
    private int _total, _current, _frameSize, _lastFrameSize;

    /// <summary>tta_probe; a leading ID3v2 tag is skipped like av_probe_input_format does.</summary>
    public static int Probe(ReadOnlySpan<byte> b)
    {
        int id3 = FlacDemuxer.Id3v2Size(b);
        if (id3 + 14 > b.Length) return 0;
        b = b[id3..];
        return b.StartsWith("TTA1"u8) && BinaryPrimitives.ReadUInt16LittleEndian(b[4..]) is 1 or 2 && BinaryPrimitives.ReadUInt16LittleEndian(b[6..]) != 0
            && BinaryPrimitives.ReadUInt16LittleEndian(b[8..]) != 0 && BinaryPrimitives.ReadUInt32LittleEndian(b[10..]) != 0 ? 80 : 0;
    }

    public override void ReadHeader()
    {
        var extra = Id3.ReadV2(IO, Metadata, LegacyId3);
        Id3.ReadV1(IO, Metadata);
        var h = IO.ReadBytes(22);
        if (h.Length != 22 || !h.AsSpan().StartsWith("TTA1"u8)) throw SharpFFException.InvalidData("not a TTA file");
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(6)), bps = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(8)), rate = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(10));
        uint samples = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(14));
        if (rate is <= 0 or > 1000000) throw SharpFFException.InvalidData("nonsense samplerate");
        if (samples == 0) throw SharpFFException.InvalidData("invalid number of samples");
        bool check = (Detect & ErrorDetection.CrcCheck) != 0;
        if (check && ~Crc.Crc32IeeeLe.Update(uint.MaxValue, h.AsSpan(0, 18)) != BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(18))) throw SharpFFException.InvalidData("Header CRC error");
        _frameSize = rate * 256 / 245;
        _lastFrameSize = (int)(samples % (uint)_frameSize);
        if (_lastFrameSize == 0) _lastFrameSize = _frameSize;
        long total = samples / (uint)_frameSize + (_lastFrameSize < _frameSize ? 1 : 0);
        if (total is <= 0 or >= (int.MaxValue - 4) / 4) throw SharpFFException.InvalidData($"totalframes {total} invalid");
        _total = (int)total;

        var st = NewStream();
        st.SetTimeBase(1, rate);
        (st.StartTime, st.Duration) = (0, samples);
        var par = st.Par;
        (par.CodecType, par.CodecId, par.SampleRate, par.BitsPerCodedSample, par.ExtraData) = (MediaType.Audio, CodecId.Tta, rate, bps, h);
        if (channels > 0) par.ChannelLayout = ChannelLayout.Unspecified(channels);

        long pos = IO.Position + 4L * _total + 4;
        uint crc = uint.MaxValue;
        Span<byte> entry = stackalloc byte[4];
        for (int i = 0; i < _total; i++)
        {
            uint size = IO.ReadU32LE();
            if (IO.Eof || size > 0x3FFFFFFF) throw SharpFFException.InvalidData("invalid seek table");
            st.PacketIndex.Add(pos, i * (long)_frameSize, (int)size, 0, IndexFlags.Keyframe);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, size);
            crc = Crc.Crc32IeeeLe.Update(crc, entry);
            pos += size;
        }
        if (~crc != IO.ReadU32LE() && check) throw SharpFFException.InvalidData("Seek table CRC error");
        if (IO.CanSeek)
        {
            pos = IO.Position;
            Id3.ReadApe(IO, Metadata, NewStream);
            IO.Seek(pos);
        }
        Id3.Apply(extra, this, NewStream);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_current >= _total) return false;
        var index = Streams[0].PacketIndex.Span;
        if (index.Length < _total) throw SharpFFException.InvalidData("Index entry disappeared");
        ref readonly var e = ref index[_current];
        if (!IO.ReadPacket(pkt, e.Size)) return false;
        if (pkt.Size < e.Size) pkt.Flags |= PacketFlags.Corrupt;
        pkt.StreamIndex = 0;
        pkt.Dts = e.Timestamp;
        pkt.Duration = ++_current == _total ? _lastFrameSize : _frameSize;
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        var index = Streams[0].PacketIndex;
        int i = index.Search(ts, flags);
        if (i < 0) return false;
        IO.Seek(index.Span[i].Pos);
        _current = i;
        return true;
    }
}
