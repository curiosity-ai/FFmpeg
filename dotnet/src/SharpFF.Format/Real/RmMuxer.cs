// Port of libavformat/rmenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Real;

public sealed class RmMuxer : Muxer
{
    private const int MaxPacketSize = ushort.MaxValue - (7 + 4 + 12);

    private sealed class StreamInfo
    {
        public int Packets, TotalSize, MaxSize, BitRate, Frames, TotalFrames, Num;
        public Rational FrameRate;
        public CodecParameters Par = null!;
        public int Average => Packets > 0 ? TotalSize / Packets : 0;
        /// <summary>Milliseconds of a number of frames.</summary>
        public int Time(int frames) => (int)MathUtil.RescaleQRnd(frames, new(1000, 1), FrameRate, Rounding.Zero);
    }

    private StreamInfo[] _st = [];
    private int _dataPos;

    internal override CodecTag[][] TagTables => [Rm.Tags];
    public override bool TsNegative => false;

    private void PutStr16(string s)
    {
        var b = Utf8Text.Encode(s);
        IO.WriteU16BE((ushort)b.Length);
        IO.Write(b);
    }

    private void PutStr8(string s)
    {
        IO.WriteByte((byte)s.Length);
        IO.WriteTag(s);
    }

    private void WriteFileHeader(int dataSize)
    {
        IO.WriteTag(".RMF");
        IO.WriteU32BE(18);
        IO.WriteU16BE(0);
        IO.WriteU32BE(0);
        IO.WriteU32BE((uint)(4 + Streams.Count));

        IO.WriteTag("PROP");
        IO.WriteU32BE(50);
        IO.WriteU16BE(0);
        int max = 0, total = 0, packets = 0, bitRate = 0, duration = 0;
        foreach (var s in _st)
        {
            bitRate += s.BitRate;
            max = Math.Max(max, s.MaxSize);
            packets += s.Packets;
            total += s.TotalSize;
            duration = Math.Max(duration, s.Time(s.TotalFrames));
        }
        IO.WriteU32BE((uint)bitRate);
        IO.WriteU32BE((uint)bitRate);
        IO.WriteU32BE((uint)max);
        IO.WriteU32BE((uint)(packets > 0 ? total / packets : 0));
        IO.WriteU32BE((uint)packets);
        IO.WriteU32BE((uint)duration);
        IO.WriteU32BE(0); // preroll
        IO.WriteU32BE(0); // index
        long dataOffset = IO.Position;
        IO.WriteU32BE(0);
        IO.WriteU16BE((ushort)Streams.Count);
        IO.WriteU16BE((ushort)(IO.CanSeek ? 3 : 7));

        IO.WriteTag("CONT");
        int size = 4 * 2 + 10;
        foreach (string key in Rm.MetadataKeys) size += Utf8Text.Encode(Meta.Get(Metadata, key) ?? "").Length;
        IO.WriteU32BE((uint)size);
        IO.WriteU16BE(0);
        foreach (string key in Rm.MetadataKeys) PutStr16(Meta.Get(Metadata, key) ?? "");

        foreach (var s in _st) WriteMediaProperties(s);

        _dataPos = (int)IO.Position;
        if (IO.CanSeek)
        {
            IO.Seek(dataOffset);
            IO.WriteU32BE((uint)_dataPos);
            IO.Seek(_dataPos);
        }
        IO.WriteTag("DATA");
        IO.WriteU32BE((uint)(dataSize + 10 + 8));
        IO.WriteU16BE(0);
        IO.WriteU32BE((uint)packets);
        IO.WriteU32BE(0);
    }

    private void WriteMediaProperties(StreamInfo s)
    {
        bool audio = s.Par.CodecType == MediaType.Audio;
        string desc = audio ? "The Audio Stream" : "The Video Stream", mime = audio ? "audio/x-pn-realaudio" : "video/x-pn-realvideo";
        int codecSize = audio ? 73 : 34;
        IO.WriteTag("MDPR");
        IO.WriteU32BE((uint)(10 + 9 * 4 + desc.Length + mime.Length + codecSize));
        IO.WriteU16BE(0);
        IO.WriteU16BE((ushort)s.Num);
        IO.WriteU32BE((uint)s.BitRate);
        IO.WriteU32BE((uint)s.BitRate);
        IO.WriteU32BE((uint)s.MaxSize);
        IO.WriteU32BE((uint)s.Average);
        IO.WriteU32BE(0); // start time
        IO.WriteU32BE(0); // preroll
        IO.WriteU32BE(!IO.CanSeek || s.TotalFrames == 0 ? 3600 * 1000 : (uint)s.Time(s.TotalFrames));
        PutStr8(desc);
        PutStr8(mime);
        IO.WriteU32BE((uint)codecSize);
        if (audio) WriteAudioInfo(s.Par);
        else WriteVideoInfo(s);
    }

    private void WriteAudioInfo(CodecParameters par)
    {
        if (par.SampleRate <= 0) throw SharpFFException.InvalidData("invalid sample rate");
        int size = (int)(par.BitRate * AudioUtil.FrameDuration(par, 0) / (8L * par.SampleRate));
        if (size == 557) size--;
        IO.WriteTag(".ra");
        IO.WriteByte(0xfd);
        IO.WriteU32BE(0x00040000);
        IO.WriteTag(".ra4");
        IO.WriteU32BE(0x01b53530);
        IO.WriteU16BE(4);
        IO.WriteU32BE(0x39);
        IO.WriteU16BE((ushort)(par.SampleRate switch { 48000 or 24000 or 12000 => 1, 32000 or 16000 or 8000 => 3, _ => 2 }));
        IO.WriteU32BE((uint)size);
        IO.WriteU32BE(0x51540);
        IO.WriteU32BE((uint)(par.BitRate / 8 * 60));
        IO.WriteU32BE((uint)(par.BitRate / 8 * 60));
        IO.WriteU16BE(1);
        IO.WriteU16BE((ushort)size);
        IO.WriteU32BE(0);
        IO.WriteU16BE((ushort)par.SampleRate);
        IO.WriteU32BE(0x10);
        IO.WriteU16BE((ushort)par.ChannelLayout.Channels);
        PutStr8("Int0");
        if (par.CodecTag == 0) throw SharpFFException.InvalidData("Invalid codec tag");
        IO.WriteByte(4);
        IO.WriteU32LE(par.CodecTag);
        IO.Fill(0, 7);
    }

    private void WriteVideoInfo(StreamInfo s)
    {
        bool rv10 = s.Par.CodecId == CodecId.Rv10;
        int fps = s.FrameRate.Num / s.FrameRate.Den;
        IO.WriteU32BE(34);
        IO.WriteTag("VIDO");
        IO.WriteTag(rv10 ? "RV10" : "RV20");
        IO.WriteU16BE((ushort)s.Par.Width);
        IO.WriteU16BE((ushort)s.Par.Height);
        if (fps > 65535) throw SharpFFException.InvalidData($"Frame rate {fps} is too high");
        IO.WriteU16BE((ushort)fps);
        IO.WriteU32BE(0);
        IO.WriteU16BE((ushort)fps);
        IO.WriteU32BE(0);
        IO.WriteU16BE(8);
        IO.WriteU32BE(rv10 ? 0x10000000u : 0x20103001);
    }

    public override void WriteHeader()
    {
        if (Streams.Count > 2) throw new SharpFFException(ErrorCode.NotSupported, "At most 2 streams are currently supported for muxing in RM");
        _st = new StreamInfo[Streams.Count];
        for (int n = 0; n < _st.Length; n++)
        {
            var (st, par) = (Streams[n], Streams[n].Par);
            st.Id = n;
            par.CodecTag = RiffTags.ResolveMuxTag(Rm.Tags, par);
            bool audio = par.CodecType == MediaType.Audio;
            if (!audio && par.CodecType != MediaType.Video) throw new SharpFFException(ErrorCode.Failed, "only audio and video streams are supported");
            _st[n] = new() { Num = n, BitRate = (int)par.BitRate, Par = par, FrameRate = audio ? new(par.SampleRate, AudioUtil.FrameDuration(par, 0)) : new(st.TimeBase.Den, st.TimeBase.Num), MaxSize = audio ? 1024 : 4096 };
        }
        WriteFileHeader(0);
    }

    private void PacketHeader(StreamInfo s, int length, bool key)
    {
        s.Packets++;
        s.TotalSize += length;
        s.MaxSize = Math.Max(s.MaxSize, length);
        IO.WriteU16BE(0);
        IO.WriteU16BE((ushort)(length + 12));
        IO.WriteU16BE((ushort)s.Num);
        IO.WriteU32BE((uint)s.Time(s.Frames));
        IO.WriteByte(0);
        IO.WriteByte((byte)(key ? 2 : 0));
    }

    public override void WritePacket(Packet pkt)
    {
        // C keeps one audio and one video stream: the last of each type
        var s = _st[pkt.StreamIndex];
        var type = s.Par.CodecType;
        s = Array.FindLast(_st, x => x.Par.CodecType == type)!;
        ReadOnlySpan<byte> d = pkt.Data;
        if (type == MediaType.Audio)
        {
            PacketHeader(s, d.Length, pkt.IsKey);
            if (s.Par.CodecId == CodecId.Ac3)
            {
                int i = 0;
                for (; i + 1 < d.Length; i += 2)
                {
                    IO.WriteByte(d[i + 1]);
                    IO.WriteByte(d[i]);
                }
                if (i < d.Length) IO.WriteByte(d[i]);
            }
            else IO.Write(d);
        }
        else
        {
            if (d.Length > MaxPacketSize) throw new SharpFFException(ErrorCode.NotSupported, $"Muxing packets larger than 64 kB ({d.Length}) is not supported");
            PacketHeader(s, d.Length + 7 + (d.Length >= 0x4000 ? 4 : 0), pkt.IsKey);
            IO.WriteByte(0x81);
            IO.WriteByte((byte)(pkt.IsKey ? 0x81 : 1));
            for (int i = 0; i < 2; i++)
                if (d.Length >= 0x4000) IO.WriteU32BE((uint)d.Length);
                else IO.WriteU16BE((ushort)(0x4000 | d.Length));
            IO.WriteByte((byte)s.Frames);
            IO.Write(d);
        }
        s.Frames++;
    }

    public override void WriteTrailer()
    {
        long end = IO.Position;
        IO.WriteU64BE(0); // end of the stream
        if (!IO.CanSeek) return;
        int size = (int)(end - _dataPos);
        IO.Seek(0);
        foreach (var s in _st) s.TotalFrames = s.Frames;
        WriteFileHeader(size);
    }
}
