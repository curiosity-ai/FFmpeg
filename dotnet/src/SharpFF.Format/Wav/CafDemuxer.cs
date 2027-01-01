// Port of libavformat/cafdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format.Mov;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Wav;

public sealed class CafDemuxer : Demuxer
{
    private int _bytesPerPacket, _framesPerPacket, _remainder;
    private long _numBytes, _numPackets, _packetCnt, _frameCnt, _dataStart, _dataSize, _duration = FFConst.NoPts;

    public static int Probe(ReadOnlySpan<byte> b) =>
        b.Length >= 20 && b[..4].SequenceEqual("caff"u8) && BinaryPrimitives.ReadUInt16BigEndian(b[4..]) == 1 && b.Slice(8, 4).SequenceEqual("desc"u8)
            && BinaryPrimitives.ReadUInt64BigEndian(b[12..]) == 32 ? 100 : 0;

    private void ReadDescription()
    {
        var io = IO;
        var par = NewStream().Par;
        par.CodecType = MediaType.Audio;
        double rate = BitConverter.UInt64BitsToDouble(io.ReadU64BE());
        par.SampleRate = rate > 0 ? (int)Math.Min(rate, int.MaxValue) : 0;
        par.CodecTag = io.ReadU32LE();
        uint flags = io.ReadU32BE();
        par.BlockAlign = _bytesPerPacket = (int)io.ReadU32BE();
        _framesPerPacket = (int)io.ReadU32BE();
        par.FrameSize = _framesPerPacket != 1 ? _framesPerPacket : 0;
        int channels = (int)io.ReadU32BE();
        par.BitsPerCodedSample = (int)io.ReadU32BE();
        if (_bytesPerPacket < 0 || _framesPerPacket < 0 || channels < 0) throw SharpFFException.InvalidData("invalid CAF description");
        par.ChannelLayout = ChannelLayout.Unspecified(channels);
        par.BitRate = _framesPerPacket > 0 && _bytesPerPacket > 0 ? (long)((ulong)par.SampleRate * (ulong)_bytesPerPacket * 8 / (ulong)_framesPerPacket) : 0;
        par.CodecId = par.CodecTag == Bytes.Tag("lpcm") ? AudioUtil.PcmCodecId(par.BitsPerCodedSample, (flags & 1) != 0, (flags & 2) == 0, -1) : RiffTags.GetId(AudioFileTags.Caf, par.CodecTag);
    }

    private static void SetOpusPreSkip(CodecParameters par) =>
        BinaryPrimitives.WriteUInt16LittleEndian(par.ExtraData.AsSpan(10), (ushort)Math.Min(par.InitialPadding, ushort.MaxValue));

    /// <summary>The magic cookie. The caller seeks to the end of the chunk.</summary>
    private void ReadCookie(long size)
    {
        var (io, st) = (IO, Streams[0]);
        var par = st.Par;
        if (size is < 0 or > int.MaxValue - 64) throw new SharpFFException(ErrorCode.Failed, "invalid magic cookie size");
        long start = io.Position;
        switch (par.CodecId)
        {
            case CodecId.Aac:
                Isom.ReadEsds(st, io);
                if (io.Position - start > size || par.ExtraData.Length == 0 || par.CodecId != CodecId.Aac) throw SharpFFException.InvalidData("invalid AAC magic cookie");
                break;
            case CodecId.Alac:
                if (size < 24) throw SharpFFException.InvalidData("invalid ALAC magic cookie");
                var preamble = RiffReader.ReadExtraData(io, 12);
                if (preamble.AsSpan(4).SequenceEqual("frmaalac"u8))
                {
                    if (size < 48) throw SharpFFException.InvalidData("invalid ALAC magic cookie");
                    par.ExtraData = RiffReader.ReadExtraData(io, 36);
                }
                else
                {
                    // the new style cookie holds only the last 24 bytes of the old one
                    var e = new byte[36];
                    e[3] = 36;
                    "alac"u8.CopyTo(e.AsSpan(4));
                    preamble.CopyTo(e, 12);
                    RiffReader.ReadExtraData(io, 12).CopyTo(e, 24);
                    par.ExtraData = e;
                }
                break;
            case CodecId.Flac:
                if (size < 16 + 34 || io.ReadByte() != 0) throw SharpFFException.InvalidData("invalid FLAC magic cookie");
                io.ReadU24BE();
                if (io.ReadU32LE() != Bytes.Tag("dfLa") || io.ReadByte() != 0) throw SharpFFException.InvalidData("invalid FLAC magic cookie");
                io.ReadU24BE();
                if ((io.ReadByte() & 0x7F) != 0 || io.ReadU24BE() != 34) throw SharpFFException.InvalidData("STREAMINFO must be first FLACMetadataBlock");
                par.ExtraData = RiffReader.ReadExtraData(io, 34);
                break;
            case CodecId.Opus:
                // the data layout is unknown: use sane values
                if (par.ChannelLayout.Channels > 2) throw SharpFFException.NotSupported("multichannel Opus in CAF");
                par.ExtraData = new byte[19];
                "OpusHead"u8.CopyTo(par.ExtraData);
                par.ExtraData[8] = 1;
                par.ExtraData[9] = (byte)par.ChannelLayout.Channels;
                SetOpusPreSkip(par);
                BinaryPrimitives.WriteInt32LittleEndian(par.ExtraData.AsSpan(12), par.SampleRate);
                break;
            default:
                if (io.Length >= 0 && size > io.Length - start) throw SharpFFException.InvalidData("truncated magic cookie");
                par.ExtraData = RiffReader.ReadExtraData(io, (int)size);
                break;
        }
    }

    private void ReadPacketTable(long size)
    {
        var (io, st) = (IO, Streams[0]);
        long start = io.Position, packets = (long)io.ReadU64BE(), frames = (long)io.ReadU64BE(), pos;
        if (packets < 0 || int.MaxValue / 24 < packets) throw SharpFFException.InvalidData("invalid packet count");
        int priming = (int)io.ReadU32BE(), lastFrames = _framesPerPacket;
        _remainder = (int)io.ReadU32BE();
        if (priming < 0 || _remainder < 0 || frames < 0 || long.MaxValue - priming - _remainder < frames) throw SharpFFException.InvalidData("invalid packet table");
        _frameCnt = -priming;
        st.Par.InitialPadding = priming;
        frames += (long)priming + _remainder;
        st.FrameCount = frames;
        if (st.Par.CodecId == CodecId.Opus && st.Par.ExtraData.Length > 0) SetOpusPreSkip(st.Par);
        if (_bytesPerPacket > 0 && _framesPerPacket > 0)
        {
            if (packets == 0)
            {
                if (_dataSize < 0) throw SharpFFException.InvalidData("invalid packet table");
                packets = _dataSize != 0 ? _dataSize / _bytesPerPacket : frames / _framesPerPacket + (frames % _framesPerPacket != 0 ? 1 : 0);
                if (packets > long.MaxValue / Math.Max(_bytesPerPacket, _framesPerPacket)) throw SharpFFException.InvalidData("invalid packet table");
            }
            _duration = _framesPerPacket * packets - priming;
            pos = _bytesPerPacket * packets;
        }
        else
        {
            _duration = _frameCnt;
            pos = 0;
            for (long i = 0; i < packets; i++)
            {
                if (io.Eof) throw SharpFFException.InvalidData("truncated packet table");
                st.State.Index.Add(pos, _duration, 0, 0, IndexFlags.Keyframe);
                pos += _bytesPerPacket != 0 ? _bytesPerPacket : Isom.ReadDescriptorLength(io);
                lastFrames = _framesPerPacket != 0 ? _framesPerPacket : Isom.ReadDescriptorLength(io);
                _duration += lastFrames;
            }
        }
        if (_duration < _remainder) throw SharpFFException.InvalidData("invalid packet table");
        if (_remainder > lastFrames)
        {
            Log.Warn("Ignoring remainder larger than the last packet");
            _remainder = 0;
        }
        _duration -= _remainder;
        if (io.Position - start > size || size > long.MaxValue - start) throw SharpFFException.InvalidData("error reading packet table");
        (_numPackets, _numBytes) = (packets, pos);
    }

    private string ReadString(int max)
    {
        Span<byte> buf = stackalloc byte[max];
        int n = 0;
        while (!IO.Eof)
        {
            byte c = IO.ReadByte();
            if (c == 0) break;
            if (n < max - 1) buf[n++] = c;
        }
        return RiffReader.CString(buf[..n]);
    }

    private void ReadInfo(long size)
    {
        uint n = IO.ReadU32BE();
        if (3L * n > size) return;
        for (uint i = 0; i < n && !IO.Eof; i++)
        {
            string key = ReadString(32), value = ReadString(1024);
            if (key.Length > 0) Metadata[key] = value;
        }
    }

    public override void ReadHeader()
    {
        var io = IO;
        io.Skip(8);
        if (io.ReadU32LE() != Bytes.Tag("desc")) throw SharpFFException.InvalidData("desc chunk not present");
        if (io.ReadU64BE() != 32) throw SharpFFException.InvalidData("invalid desc chunk");
        ReadDescription();
        var st = Streams[0];
        var par = st.Par;
        bool found = false;
        while (!io.Eof)
        {
            // stop at the data chunk if seeking is not supported or its size is unknown
            if (found && (_dataSize < 0 || !io.CanSeek)) break;
            uint tag = io.ReadU32LE();
            long size = (long)io.ReadU64BE(), pos = io.Position;
            if (io.Eof) break;
            bool data = tag == Bytes.Tag("data");
            if (data)
            {
                if (size < 4 && size != -1) throw SharpFFException.InvalidData("invalid data chunk");
                io.Skip(4); // edit count
                _dataStart = io.Position;
                _dataSize = size < 0 ? -1 : size - 4;
                if (_dataSize > long.MaxValue - _dataStart) throw SharpFFException.InvalidData("invalid data chunk");
                found = true;
            }
            else if (tag == Bytes.Tag("chan")) MovChannels.ReadChan(io, ref par.ChannelLayout, size, 0);
            else if (tag == Bytes.Tag("kuki")) ReadCookie(size);
            else if (tag == Bytes.Tag("pakt")) ReadPacketTable(size);
            else if (tag == Bytes.Tag("info")) ReadInfo(size);
            else if (size < 0)
            {
                if (found) break;
                throw SharpFFException.InvalidData("invalid chunk size");
            }
            if (size > 0 && (!data || io.CanSeek))
            {
                if (pos > long.MaxValue - size) throw SharpFFException.InvalidData("invalid chunk size");
                io.Seek(pos + size);
            }
        }
        if (!found) throw SharpFFException.InvalidData("no data chunk");
        if (_bytesPerPacket > 0 && _framesPerPacket > 0)
        {
            if (_dataSize > 0 && _dataSize / _bytesPerPacket < long.MaxValue / _framesPerPacket) Streams[0].FrameCount = _dataSize / _bytesPerPacket * _framesPerPacket;
        }
        else
        {
            if (st.State.Index.Count == 0 || _duration <= 0) throw SharpFFException.InvalidData("Missing packet table. It is required when block size or frame size are variable.");
            if (par.SampleRate != 0 && _dataSize / _duration > long.MaxValue / par.SampleRate / 8) throw SharpFFException.InvalidData("Overflow during bit rate calculation");
            par.BitRate = par.SampleRate * 8L * (_dataSize / _duration);
        }
        if (_duration != FFConst.NoPts) st.Duration = _duration;
        st.SetTimeBase(1, par.SampleRate);
        st.StartTime = 0;
        if (_dataSize >= 0) io.Seek(_dataStart);
        if ((CodecDescriptors.TryGet(par.CodecId)?.Props & CodecProps.IntraOnly) is null or 0) st.NeedParsing = ParseMode.Headers;
    }

    public override bool ReadPacket(Packet pkt)
    {
        var (io, st) = (IO, Streams[0]);
        if (io.Eof) return false;
        long left = 4096;
        if (_dataSize >= 0)
        {
            left = _dataStart + _dataSize - io.Position;
            if (left == 0) return false;
            if (left < 0) throw SharpFFException.InvalidData("position after the end of the data chunk");
        }
        long frames = _framesPerPacket, size = _bytesPerPacket;
        int priming = 0, remainder = 0;
        var ix = st.State.Index;
        if (size > 0 && frames == 1)
        {
            size = Math.Min(4096 / size * size, left);
            frames = size / _bytesPerPacket;
        }
        else if (ix.Count > 0)
        {
            if (_packetCnt >= ix.Count) throw SharpFFException.InvalidData("packet table too short");
            var e = ix[(int)_packetCnt];
            bool last = _packetCnt == ix.Count - 1;
            size = (last ? _numBytes : ix[(int)_packetCnt + 1].Pos) - e.Pos;
            frames = (last ? _duration : ix[(int)_packetCnt + 1].Timestamp) - e.Timestamp;
            if (last) remainder = _remainder;
        }
        else if (_packetCnt + 1 == _numPackets)
        {
            frames -= _remainder;
            remainder = _remainder;
        }
        if (size == 0 || frames == 0 || size > left) throw SharpFFException.InvalidData("invalid packet size");
        if (!io.ReadPacket(pkt, (int)size)) return false;
        if (pkt.Size < size) pkt.Flags |= PacketFlags.Corrupt;
        if (_packetCnt == 0) priming = st.Par.InitialPadding;
        if (priming > 0 || remainder > 0)
        {
            var sd = new byte[10];
            BinaryPrimitives.WriteInt32LittleEndian(sd, priming);
            BinaryPrimitives.WriteInt32LittleEndian(sd.AsSpan(4), remainder);
            pkt.SetSideData(PacketSideDataType.SkipSamples, sd);
        }
        pkt.Duration = frames;
        pkt.StreamIndex = 0;
        pkt.Dts = pkt.Pts = _frameCnt;
        _packetCnt++;
        _frameCnt += frames;
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        var st = Streams[0];
        var ix = st.State.Index;
        ts = Math.Max(ts, 0);
        long pos, packet, frame;
        if (_framesPerPacket > 0 && _bytesPerPacket > 0)
        {
            long limit = _dataSize >= 0 ? _dataSize : long.MaxValue;
            packet = ts / _framesPerPacket;
            if (packet > limit / _bytesPerPacket && _dataSize < 0) return false;
            pos = packet > limit / _bytesPerPacket ? limit : packet * _bytesPerPacket;
            packet = pos / _bytesPerPacket;
            frame = _framesPerPacket * packet - st.Par.InitialPadding;
        }
        else if (ix.Count > 0)
        {
            int i = ix.Search(ts, flags);
            if (i < 0) return false;
            (packet, frame, pos) = (i, ix[i].Timestamp, ix[i].Pos);
        }
        else return false;
        if (pos > long.MaxValue - _dataStart) return false;
        IO.Seek(pos + _dataStart);
        (_packetCnt, _frameCnt) = (packet, frame);
        return true;
    }
}
