// Port of libavformat/au.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

public sealed class AuDemuxer : PcmDemuxerBase
{
    private int _size;

    public static int Probe(ReadOnlySpan<byte> b)
    {
        if (b.Length < 24 || !b[..4].SequenceEqual(".snd"u8)) return 0;
        for (int i = 4; i < 24; i += 4) if (BinaryPrimitives.ReadUInt32LittleEndian(b[i..]) == 0) return 0;
        return 100;
    }

    /// <summary>au_read_annotation: key=value lines ended by NUL.</summary>
    private void ReadAnnotation(int size)
    {
        long next = IO.Position + size;
        var b = AudioFileTags.ReadChunk(IO, size);
        if (b.Length < size) throw new SharpFFException(ErrorCode.EndOfFile, "truncated AU annotation");
        IO.Seek(next);
        ReadOnlySpan<byte> s = b;
        while (true)
        {
            int eq = s.IndexOfAny((byte)0, (byte)'=');
            if (eq < 0 || s[eq] == 0) return;
            string key = Encoding.UTF8.GetString(s[..eq]).ToLowerInvariant();
            s = s[(eq + 1)..];
            int end = s.IndexOfAny((byte)0, (byte)'\n');
            if (end < 0) return;
            if (key is "title" or "artist" or "album" or "track" or "genre") Meta.Set(Metadata, key, Encoding.UTF8.GetString(s[..end]));
            if (s[end] == 0) return;
            s = s[(end + 1)..];
        }
    }

    public override void ReadHeader()
    {
        var io = IO;
        if (io.ReadU32LE() != Bytes.Tag(".snd")) throw SharpFFException.InvalidData("not an AU file");
        int size = (int)io.ReadU32BE(), dataSize = (int)io.ReadU32BE();
        if (dataSize < -1) throw SharpFFException.InvalidData($"Invalid negative data size '{dataSize}' found");
        uint id = io.ReadU32BE(), rate = io.ReadU32BE(), channels = io.ReadU32BE();
        if (size > 24) ReadAnnotation(size - 24);
        var codec = RiffTags.GetId(AudioFileTags.Au, id);
        if (codec == CodecId.None) throw SharpFFException.NotSupported($"unknown or unsupported codec tag: {id}");
        int bps = AudioUtil.BitsPerSample(codec), ba = 0;
        if (codec == CodecId.Adpcm_g726le) bps = id switch { AudioFileTags.AuG726Bits2 => 2, 23 => ba = 4, 25 => ba = 3, _ => ba = 5 };
        if (channels == 0 || channels >= int.MaxValue / (1024 * bps >> 3)) throw SharpFFException.InvalidData($"Invalid number of channels {channels}");
        if (rate is 0 or > int.MaxValue) throw SharpFFException.InvalidData($"Invalid sample rate: {rate}");
        var st = NewStream();
        var par = st.Par;
        (par.CodecType, par.CodecTag, par.CodecId, par.SampleRate, par.BitsPerCodedSample) = (MediaType.Audio, id, codec, (int)rate, bps);
        par.ChannelLayout = ChannelLayout.Unspecified((int)channels);
        par.BitRate = unchecked(channels * rate * (uint)bps);
        par.BlockAlign = ba != 0 ? ba : (int)Math.Max(bps * channels / 8, 1);
        if (dataSize != -1) st.Duration = ((long)dataSize << 3) / (channels * (long)bps);
        st.StartTime = 0;
        st.SetTimeBase(1, (int)rate);
        _size = DefaultPacketSize(par);
        DataOffset = io.Position;
    }

    public override bool ReadPacket(Packet pkt) => ReadChunk(pkt, _size, true);
}

public sealed class AuMuxer : Muxer
{
    internal override CodecTag[][] TagTables => [AudioFileTags.Au];
    private int _headerSize;

    private uint G726Tag(CodecParameters par)
    {
        long bps = par.BitsPerCodedSample;
        if (bps <= 0)
        {
            if (par.BitRate <= 0 || par.SampleRate <= 0 || par.ChannelLayout.Channels <= 0) throw SharpFFException.InvalidArgument("Cannot determine G.726LE bit width");
            bps = MathUtil.Rescale(par.BitRate, 1, (long)par.SampleRate * par.ChannelLayout.Channels);
        }
        return bps switch { 2 => AudioFileTags.AuG726Bits2, 3 => 25, 4 => 23, 5 => 26, _ => throw SharpFFException.InvalidArgument($"Unsupported G.726LE bit width {bps}") };
    }

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecType != MediaType.Audio) throw SharpFFException.InvalidArgument("AU needs exactly one audio stream");
        var (io, par) = (IO, Streams[0].Par);
        par.CodecTag = par.CodecId == CodecId.Adpcm_g726le ? G726Tag(par) : RiffTags.GetTag(AudioFileTags.Au, par.CodecId);
        if (par.CodecTag == 0) throw SharpFFException.InvalidArgument("unsupported codec");
        var sb = new StringBuilder();
        foreach (var key in (ReadOnlySpan<string>)["Title", "Artist", "Album", "Track", "Genre"])
            foreach (var (k, v) in Metadata)
                if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(key).Append('=').Append(v);
                    break;
                }
        var text = Encoding.UTF8.GetBytes(sb.Append('\0', 8).ToString()); // zero-terminated, multiple of 8
        int len = text.Length & ~7;
        _headerSize = 24 + len;
        io.WriteTag(".snd");
        io.WriteU32BE((uint)_headerSize);
        io.WriteU32BE(uint.MaxValue);
        io.WriteU32BE(par.CodecTag);
        io.WriteU32BE((uint)par.SampleRate);
        io.WriteU32BE((uint)par.ChannelLayout.Channels);
        io.Write(text.AsSpan(0, len));
    }

    public override void WritePacket(Packet pkt) => IO.Write(pkt.Data);

    public override void WriteTrailer()
    {
        long size = IO.Position;
        if (!IO.CanSeek || size >= int.MaxValue) return;
        IO.Seek(8);
        IO.WriteU32BE((uint)(size - _headerSize));
        IO.Seek(size);
    }
}
