// Port of libavformat/ape.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.LosslessAudio;

/// <summary>Monkey's Audio.</summary>
public sealed class ApeDemuxer : Demuxer
{
    private const int MinVersion = 3800, MaxVersion = 3990;
    private const int Flag8Bit = 1, FlagPeakLevel = 4, Flag24Bit = 8, FlagSeekElements = 16, FlagCreateWavHeader = 32;

    private struct Frame
    {
        public long Pos, Size;
        public int Skip;
    }

    private Frame[] _frames = [];
    private uint _blocksPerFrame, _finalBlocks;
    private int _current;

    /// <summary>ape_probe; a leading ID3v2 tag is skipped like av_probe_input_format does.</summary>
    public static int Probe(ReadOnlySpan<byte> b)
    {
        int id3 = FlacDemuxer.Id3v2Size(b);
        if (id3 + 6 > b.Length) return 0;
        b = b[id3..];
        return !b.StartsWith("MAC "u8) ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(b[4..]) is >= MinVersion and <= MaxVersion ? 100 : 25;
    }

    public override void ReadHeader()
    {
        var extra = Id3.ReadV2(IO, Metadata, LegacyId3);
        Id3.ReadV1(IO, Metadata);
        uint junk = (uint)IO.Position;
        if (!IO.ReadBytes(4).AsSpan().SequenceEqual("MAC "u8)) throw SharpFFException.InvalidData("not a Monkey's Audio file");
        int version = (short)IO.ReadU16LE();
        if (version is < MinVersion or > MaxVersion) throw SharpFFException.NotSupported($"Unsupported file version - {version / 1000}.{version % 1000 / 10:00}");

        uint descriptor = 0, header, seekTable, wavHeader, wavTail, total, rate;
        int compression, flags, bps, channels;
        if (version >= 3980)
        {
            IO.Skip(2);
            (descriptor, header, seekTable, wavHeader) = (IO.ReadU32LE(), IO.ReadU32LE(), IO.ReadU32LE(), IO.ReadU32LE());
            IO.Skip(8); // audio data length
            wavTail = IO.ReadU32LE();
            IO.Skip(16); // md5
            if (descriptor > 52) IO.Skip(descriptor - 52);
            (compression, flags) = (IO.ReadU16LE(), IO.ReadU16LE());
            (_blocksPerFrame, _finalBlocks, total) = (IO.ReadU32LE(), IO.ReadU32LE(), IO.ReadU32LE());
            (bps, channels, rate) = (IO.ReadU16LE(), IO.ReadU16LE(), IO.ReadU32LE());
        }
        else
        {
            header = 32;
            (compression, flags, channels, rate) = (IO.ReadU16LE(), IO.ReadU16LE(), IO.ReadU16LE(), IO.ReadU32LE());
            (wavHeader, wavTail, total, _finalBlocks) = (IO.ReadU32LE(), IO.ReadU32LE(), IO.ReadU32LE(), IO.ReadU32LE());
            if ((flags & FlagPeakLevel) != 0)
            {
                IO.Skip(4);
                header += 4;
            }
            if ((flags & FlagSeekElements) != 0)
            {
                seekTable = IO.ReadU32LE() * 4;
                header += 4;
            }
            else seekTable = total * 4;
            bps = (flags & Flag8Bit) != 0 ? 8 : (flags & Flag24Bit) != 0 ? 24 : 16;
            _blocksPerFrame = version >= 3950 ? 73728 * 4 : version >= 3900 || compression >= 4000 ? 73728 : 9216u;
            if ((flags & FlagCreateWavHeader) == 0) IO.Skip(wavHeader);
        }
        if (total == 0 || IO.Eof) throw SharpFFException.InvalidArgument("No frames in the file!");
        if (seekTable / 4 < total) throw SharpFFException.InvalidData($"Number of seek entries is less than number of frames: {seekTable / 4} vs. {total}");
        // C allocates first and then finds the table truncated
        if (total > int.MaxValue / 64 || IO.CanSeek && total * 4L > IO.Length - IO.Position) throw SharpFFException.InvalidData("seektable truncated");

        var frames = _frames = new Frame[total];
        uint first = junk + descriptor + header + seekTable + wavHeader;
        if (version < 3810) first += total;
        frames[0].Pos = first;
        IO.Skip(4);
        for (int i = 1; i < frames.Length; i++)
        {
            frames[i].Pos = (uint)(IO.ReadU32LE() + junk);
            frames[i - 1].Size = frames[i].Pos - frames[i - 1].Pos;
            frames[i].Skip = (int)(frames[i].Pos - frames[0].Pos) & 3;
            if (IO.Eof) throw SharpFFException.InvalidData("seektable truncated");
        }
        IO.Skip(seekTable / 4 - total);

        long file = IO.CanSeek ? IO.Length : 0, final = 0;
        if (file > 0)
        {
            final = file - frames[^1].Pos - wavTail;
            final -= final & 3;
        }
        frames[^1].Size = file <= 0 || final <= 0 ? _finalBlocks * 8L : final;
        foreach (ref var f in frames.AsSpan())
        {
            f.Pos -= f.Skip;
            f.Size += f.Skip;
            if (f.Size > int.MaxValue - 3) throw SharpFFException.InvalidData("frame too large");
            f.Size = (int)f.Size + 3 & ~3;
        }
        if (version < 3810)
            for (int i = 0; i < frames.Length; i++)
            {
                int bits = IO.ReadByte();
                if (i > 0 && bits != 0) frames[i - 1].Size += 4;
                frames[i].Skip = (frames[i].Skip << 3) + bits;
                if (IO.Eof) throw SharpFFException.InvalidData("bittable truncated");
            }
        Log.Verbose($"Decoding file - v{version / 1000}.{version % 1000 / 10:00}, compression level {compression}");

        var st = NewStream();
        var par = st.Par;
        (par.CodecType, par.CodecId, par.CodecTag, par.SampleRate, par.BitsPerCodedSample) =
            (MediaType.Audio, CodecId.Ape, BinaryPrimitives.ReadUInt32LittleEndian("APE "u8), (int)rate, bps);
        if (channels > 0) par.ChannelLayout = ChannelLayout.Unspecified(channels);
        (st.FrameCount, st.StartTime, st.Duration) = (total, 0, (total - 1L) * _blocksPerFrame + _finalBlocks);
        st.SetTimeBase(1, (int)rate);
        par.ExtraData = [(byte)version, (byte)(version >> 8), (byte)compression, (byte)(compression >> 8), (byte)flags, (byte)(flags >> 8)];
        for (int i = 0; i < frames.Length; i++) st.PacketIndex.Add(frames[i].Pos, i * (long)_blocksPerFrame, 0, 0, IndexFlags.Keyframe);

        if (IO.CanSeek)
        {
            Id3.ReadApe(IO, Metadata, NewStream);
            IO.Seek(0);
        }
        Id3.Apply(extra, this, NewStream);
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_current >= _frames.Length || IO.Eof) return false;
        ref readonly var f = ref _frames[_current];
        IO.Seek(f.Pos);
        uint blocks = _current == _frames.Length - 1 ? _finalBlocks : _blocksPerFrame;
        long pts = _current++ * (long)_blocksPerFrame;
        if (f.Size is <= 0 or > int.MaxValue - 8) throw SharpFFException.InvalidData($"invalid packet size: {f.Size}");
        int size = (int)f.Size;
        if (IO.CanSeek) size = (int)Math.Min(size, Math.Max(0, IO.Length - f.Pos)); // bounds the allocation
        var d = pkt.Alloc(size + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(d, blocks);
        BinaryPrimitives.WriteInt32LittleEndian(d[4..], f.Skip);
        int read = size == 0 ? 0 : IO.ReadExact(d[8..]);
        if (read == 0) return false;
        pkt.Shrink(read + 8);
        (pkt.Pts, pkt.StreamIndex, pkt.Duration) = (pts, 0, (int)blocks);
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        var index = Streams[streamIndex].PacketIndex;
        int i = index.Search(ts, flags);
        if (i < 0) return false;
        IO.Seek(index.Span[i].Pos);
        _current = i;
        return true;
    }
}
