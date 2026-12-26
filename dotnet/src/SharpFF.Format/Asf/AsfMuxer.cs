// Port of libavformat/asfenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Avi;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Asf;

/// <param name="streamed">The asf_stream muxer: every packet is wrapped in an MMS chunk.</param>
public sealed class AsfMuxer(bool streamed) : Muxer
{
    public override bool TsNegative => false;

    private const int IndexInterval = 10000000, PayloadsPerPacket = 63, PrerollTime = 3100, DataHeaderSize = 50;
    private const int PacketHeaderMin = 1 + 2 + 1 + 1 + 4 + 2, SingleHeader = 1 + 1 + 4 + 1 + 8, MultiHeader = SingleHeader + 2;

    private readonly record struct IndexEntry(uint PacketNumber, ushort PacketCount, long SendTime, long Offset);

    private sealed class Track { public int Num; public byte Seq; public int LanguageIndex; }

    internal override CodecTag[][] TagTables => [s_tags];
    private static readonly CodecTag[] s_tags = FormatUtil.Concat(
        [new(CodecId.Mpeg4, Bytes.Tag("M4S2")), new(CodecId.Mpeg4, Bytes.Tag("MP4S")), new(CodecId.Msmpeg4v3, Bytes.Tag("MP43"))], RiffTags.Video, RiffTags.Audio);

    private Track[] _tracks = [];
    private readonly List<string> _languages = [];
    private readonly List<IndexEntry> _index = [];
    private uint _seqNo;
    private long _creationTime, _duration, _packets, _tsStart = -1, _tsEnd = -1, _dataOffset;
    private bool _multi;
    private int _left, _payloads, _packetSize, _n, _nextStartSec, _endSec;
    private byte[] _buf = [];
    private ushort _maxPacket;
    private (uint Number, ushort Count, long Offset) _next;

    private long PutHeader(Guid g)
    {
        long pos = IO.Position;
        IO.WriteGuid(g);
        IO.WriteU64LE(24);
        return pos;
    }

    private void EndHeader(long pos)
    {
        long end = IO.Position;
        IO.Seek(pos + 16);
        IO.WriteU64LE((ulong)(end - pos));
        IO.Seek(end);
    }

    private void PutChunk(int type, int payload, int flags)
    {
        int length = payload + 8;
        IO.WriteU16LE((ushort)type);
        IO.WriteU16LE((ushort)length);
        IO.WriteU32LE(_seqNo++);
        IO.WriteU16LE((ushort)flags);
        IO.WriteU16LE((ushort)length);
    }

    private void PutStr16(string s)
    {
        IO.WriteU16LE((ushort)(s.Length * 2 + 2));
        IO.WriteStr16LE(s);
    }

    private void WriteMarkers()
    {
        long pos = PutHeader(AsfGuids.MarkerHeader);
        IO.WriteGuid(AsfGuids.Reserved4);
        IO.WriteU32LE((uint)Chapters.Count);
        IO.WriteU32LE(0);
        foreach (var c in Chapters)
        {
            string? title = Meta.Get(c.Metadata, "title");
            long time = MathUtil.RescaleQ(c.Start, c.TimeBase, new(1, 10000000)), send = 0, offset = _dataOffset + DataHeaderSize;
            for (int i = 0; i < _nextStartSec && time > _index[i].SendTime; i++) (send, offset) = (_index[i].SendTime, _index[i].Offset);
            int len = title is null ? 0 : title.Length * 2 + 2;
            IO.WriteU64LE((ulong)offset);
            IO.WriteU64LE((ulong)(time + PrerollTime * 10000));
            IO.WriteU16LE((ushort)(12 + len));
            IO.WriteU32LE((uint)((int)send / 10000));
            IO.WriteU32LE(0);
            IO.WriteU32LE((uint)(len / 2));
            if (title is not null) IO.WriteStr16LE(title);
        }
        EndHeader(pos);
    }

    /// <summary>The language list, mutual exclusion and extended stream properties objects.</summary>
    private void WriteLanguages(int[] audioCounts)
    {
        long pos = PutHeader(AsfGuids.LanguageGuid);
        IO.WriteU16LE((ushort)_languages.Count);
        foreach (string l in _languages)
        {
            IO.WriteByte(6);
            IO.WriteStr16LE(l);
        }
        EndHeader(pos);
        int audio = audioCounts.Count(static c => c != 0);
        if (audio > 1)
        {
            pos = PutHeader(AsfGuids.GroupMutualExclusionObject);
            IO.WriteGuid(AsfGuids.MutexLanguage);
            IO.WriteU16LE((ushort)audio);
            for (int i = 0; i < _languages.Count; i++)
            {
                if (audioCounts[i] == 0) continue;
                IO.WriteU16LE((ushort)audioCounts[i]);
                foreach (var st in Streams)
                    if (_tracks[st.Index].LanguageIndex == i && st.Par.CodecType == MediaType.Audio) IO.WriteU16LE((ushort)(st.Index + 1));
            }
            EndHeader(pos);
        }
        foreach (var st in Streams)
        {
            if (_tracks[st.Index].LanguageIndex > 127) continue;
            pos = PutHeader(AsfGuids.ExtStreamHeader);
            IO.Fill(0, 16); // start and end time
            IO.WriteU32LE((uint)st.Par.BitRate);
            IO.WriteU32LE(5000);
            IO.WriteU32LE(0);
            IO.WriteU32LE((uint)st.Par.BitRate);
            IO.WriteU32LE(5000);
            IO.WriteU32LE(0);
            IO.WriteU32LE(0);
            IO.WriteU32LE(!streamed && IO.CanSeek ? 2u : 0);
            IO.WriteU16LE((ushort)(st.Index + 1));
            IO.WriteU16LE((ushort)_tracks[st.Index].LanguageIndex);
            IO.Fill(0, 12);
            EndHeader(pos);
        }
    }

    private static bool HasAspect(MediaStream st) => st.Par is { CodecType: MediaType.Video, SampleAspectRatio: { Num: > 0, Den: > 0 } };

    private void WriteAspectRatios(int count)
    {
        long pos = PutHeader(AsfGuids.MetadataHeader);
        IO.WriteU16LE((ushort)(2 * count));
        foreach (var st in Streams)
        {
            if (!HasAspect(st)) continue;
            var sar = st.Par.SampleAspectRatio;
            foreach (var (name, v) in (ReadOnlySpan<(string, int)>)[("AspectRatioX", sar.Num), ("AspectRatioY", sar.Den)])
            {
                IO.WriteU16LE(0);
                IO.WriteU16LE((ushort)(st.Index + 1));
                IO.WriteU16LE(26); // name length
                IO.WriteU16LE(3);  // DWORD
                IO.WriteU32LE(4);
                IO.WriteStr16LE(name);
                IO.WriteU32LE((uint)v);
            }
        }
        EndHeader(pos);
    }

    /// <summary>asf_write_header1; called again with the final sizes at the end.</summary>
    private void WriteHeader1(long fileSize, long dataChunkSize)
    {
        FormatUtil.Convert(Metadata, AsfCommon.MetadataConv, true);
        string?[] tags = [.. ((string[])["title", "author", "copyright", "comment", "rating"]).Select(t => Meta.Get(Metadata, t))];
        long duration = _duration + PrerollTime * 10000;
        bool hasTitle = Array.Exists(tags, static t => t is not null);
        if (fileSize == 0)
        {
            if (FormatUtil.CreationTime(Metadata) is { } time) _creationTime = time;
            else Meta.Remove(Metadata, "creation_time");
        }
        int bitRate = 0, aspects = 0;
        var audioCounts = new int[128];
        foreach (var st in Streams)
        {
            st.SetTimeBase(1, 1000, 32);
            bitRate = (int)(bitRate + st.Par.BitRate);
            if (HasAspect(st)) aspects++;
            var t = _tracks[st.Index];
            if (Meta.Get(st.Metadata, "language") is not { } lang) t.LanguageIndex = 128;
            else if (TwoLetterLanguages.Convert(lang) is { } two)
            {
                if ((t.LanguageIndex = _languages.IndexOf(two)) < 0)
                {
                    t.LanguageIndex = _languages.Count;
                    _languages.Add(two);
                }
                if (st.Par.CodecType == MediaType.Audio) audioCounts[t.LanguageIndex]++;
            }
        }
        if (streamed) PutChunk(0x4824, 0, 0xc00); // start of stream (length patched later)
        IO.WriteGuid(AsfGuids.Header);
        IO.WriteU64LE(ulong.MaxValue);
        IO.WriteU32LE((uint)(3 + (hasTitle ? 1 : 0) + (Metadata.Count != 0 ? 1 : 0) + Streams.Count));
        IO.WriteByte(1);
        IO.WriteByte(2);
        long headerOffset = IO.Position, pos = PutHeader(AsfGuids.FileHeader);
        IO.WriteGuid(AsfGuids.MyGuid);
        IO.WriteU64LE((ulong)fileSize);
        IO.WriteU64LE((ulong)AsfCommon.ToFileTime(_creationTime));
        IO.WriteU64LE((ulong)_packets);
        IO.WriteU64LE((ulong)duration);
        IO.WriteU64LE((ulong)_duration);
        IO.WriteU64LE(PrerollTime);
        IO.WriteU32LE(streamed || !IO.CanSeek ? 3u : 2u);
        IO.WriteU32LE((uint)_packetSize);
        IO.WriteU32LE((uint)_packetSize);
        IO.WriteU32LE(bitRate != 0 ? (uint)bitRate : uint.MaxValue);
        EndHeader(pos);

        pos = PutHeader(AsfGuids.Head1Guid); // header extension
        IO.WriteGuid(AsfGuids.Head2Guid);
        IO.WriteU16LE(6);
        IO.WriteU32LE(0);
        if (_languages.Count > 0) WriteLanguages(audioCounts);
        if (aspects > 0) WriteAspectRatios(aspects);
        IO.PatchU32LE(pos + 42, (uint)(IO.Position - pos - 46));
        EndHeader(pos);

        if (hasTitle)
        {
            pos = PutHeader(AsfGuids.CommentHeader);
            foreach (var t in tags) IO.WriteU16LE((ushort)(t is null ? 0 : t.Length * 2 + 2));
            foreach (var t in tags) if (t is not null) IO.WriteStr16LE(t);
            EndHeader(pos);
        }
        if (Metadata.Count > 0)
        {
            pos = PutHeader(AsfGuids.ExtendedContentHeader);
            IO.WriteU16LE((ushort)Metadata.Count);
            foreach (var (k, v) in Metadata)
            {
                PutStr16(k);
                IO.WriteU16LE(0);
                PutStr16(v);
            }
            EndHeader(pos);
        }
        if (!streamed && Chapters.Count > 0) WriteMarkers();
        foreach (var st in Streams) WriteStreamProperties(st);
        WriteCodecComments();

        long cur = IO.Position, headerSize = cur - headerOffset;
        if (streamed)
        {
            headerSize += 8 + 30 + DataHeaderSize;
            IO.Seek(headerOffset - 10 - 30);
            IO.WriteU16LE((ushort)headerSize);
            IO.Seek(headerOffset - 2 - 30);
            IO.WriteU16LE((ushort)headerSize);
            headerSize -= 8 + 30 + DataHeaderSize;
        }
        IO.Seek(headerOffset - 14);
        IO.WriteU64LE((ulong)(headerSize + 24 + 6));
        IO.Seek(cur);

        _dataOffset = cur;
        IO.WriteGuid(AsfGuids.DataHeader);
        IO.WriteU64LE((ulong)dataChunkSize);
        IO.WriteGuid(AsfGuids.MyGuid);
        IO.WriteU64LE((ulong)_packets);
        IO.WriteByte(1);
        IO.WriteByte(1);
    }

    private void WriteStreamProperties(MediaStream st)
    {
        var par = st.Par;
        var t = _tracks[st.Index];
        (t.Num, t.Seq) = (st.Index + 1, 1);
        bool audio = par.CodecType == MediaType.Audio;
        long pos = PutHeader(AsfGuids.StreamHeader);
        IO.WriteGuid(audio ? AsfGuids.AudioStream : AsfGuids.VideoStream);
        IO.WriteGuid(audio ? AsfGuids.AudioConcealSpread : AsfGuids.VideoConcealNone);
        IO.WriteU64LE(0);
        long sizePos = IO.Position;
        IO.WriteU32LE((uint)(audio ? 18 : 0x33 + par.ExtraData.Length));
        IO.WriteU32LE(audio ? 8u : 0);
        IO.WriteU16LE((ushort)(st.Index + 1));
        IO.WriteU32LE(0);
        if (audio)
        {
            int wav = RiffWriter.WriteWavHeader(IO, par, WavHeaderFlags.ForceWaveFormatEx);
            if (wav != 18) IO.PatchU32LE(sizePos, (uint)wav);
            IO.WriteByte(1); // number of descrambling units
            int align = par.CodecId == CodecId.Adpcm_g726 || par.BlockAlign == 0 ? 0x0190 : par.BlockAlign;
            IO.WriteU16LE((ushort)align);
            IO.WriteU16LE((ushort)align);
            IO.WriteU16LE(1);
            IO.WriteByte(0);
        }
        else
        {
            IO.WriteU32LE((uint)par.Width);
            IO.WriteU32LE((uint)par.Height);
            IO.WriteByte(2);
            IO.WriteU16LE((ushort)(40 + par.ExtraData.Length));
            RiffWriter.WriteBmpHeader(IO, par, forAsf: true);
        }
        EndHeader(pos);
    }

    private void WriteCodecComments()
    {
        long pos = PutHeader(AsfGuids.CodecCommentHeader);
        IO.WriteGuid(AsfGuids.CodecComment1Header);
        IO.WriteU32LE((uint)Streams.Count);
        foreach (var st in Streams)
        {
            var par = st.Par;
            IO.WriteU16LE((ushort)(par.CodecType switch { MediaType.Audio => 2, MediaType.Video => 1, _ => 0xffff }));
            string? desc = par.CodecId == CodecId.Wmav2 ? "Windows Media Audio V8" : CodecDescriptors.TryGet(par.CodecId)?.Name;
            IO.WriteU16LE((ushort)(desc is null ? 0 : desc.Length + 1));
            if (desc is not null) IO.WriteStr16LE(desc);
            IO.WriteU16LE(0); // no parameters
            if (par.CodecType == MediaType.Audio)
            {
                IO.WriteU16LE(2);
                IO.WriteU16LE((ushort)par.CodecTag);
            }
            else
            {
                IO.WriteU16LE(4);
                IO.WriteU32LE(par.CodecTag);
            }
            if (par.CodecTag == 0) throw SharpFFException.InvalidArgument($"no ASF tag for {CodecDescriptors.GetName(par.CodecId)}");
        }
        EndHeader(pos);
    }

    public override void WriteHeader()
    {
        _packetSize = Options.GetInt("packet_size", 3200);
        if (_packetSize is < 100 or > 65536) throw SharpFFException.InvalidArgument("packet_size out of range");
        if (Streams.Count > 127) throw SharpFFException.InvalidArgument("ASF can only handle 127 streams");
        MaxInterleaveDelta = 0;
        _buf = new byte[_packetSize];
        _tracks = [.. Streams.Select(static _ => new Track())];
        foreach (var st in Streams) st.Par.CodecTag = RiffTags.ResolveMuxTag(s_tags, st.Par);
        WriteHeader1(0, DataHeaderSize);
        if (AvoidNegativeTs < 0) AvoidNegativeTs = 1;
    }

    /// <summary>put_payload_parsing_info.</summary>
    private int PutPayloadParsingInfo(uint sendTime, uint duration, int payloads, int pad)
    {
        long start = IO.Position;
        int type = 0;
        pad -= PacketHeaderMin;
        if (_multi)
        {
            pad--;
            type |= 1;
        }
        IO.WriteByte(0x82);
        IO.WriteU16LE(0);
        if (pad > 0) type |= pad < 256 ? 8 : 0x10;
        IO.WriteByte((byte)type);
        IO.WriteByte(0x5D); // property flags: sizes of the payload header fields
        if ((type & 0x10) != 0) IO.WriteU16LE((ushort)(pad - 2));
        if ((type & 8) != 0) IO.WriteByte((byte)(pad - 1));
        IO.WriteU32LE(sendTime);
        IO.WriteU16LE((ushort)duration);
        if (_multi) IO.WriteByte((byte)(payloads | 0x80));
        return (int)(IO.Position - start);
    }

    private void FlushPacket()
    {
        if (streamed) PutChunk(0x4424, _packetSize, 0);
        int header = PutPayloadParsingInfo((uint)_tsStart, (uint)(_tsEnd - _tsStart), _payloads, _left);
        _buf.AsSpan(_packetSize - _left).Clear();
        IO.Write(_buf.AsSpan(0, _packetSize - header));
        _packets++;
        _payloads = _n = 0;
        _tsStart = _tsEnd = -1;
    }

    private void PutPayloadHeader(Track t, long time, int objSize, int objOffset, int len, bool key)
    {
        var w = _buf.AsSpan(_n);
        w[0] = (byte)(t.Num | (key ? 0x80 : 0));
        w[1] = t.Seq;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(w[2..], objOffset);
        w[6] = 8;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(w[7..], objSize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(w[11..], (uint)time);
        _n += SingleHeader;
        if (!_multi) return;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(w[15..], (ushort)len);
        _n += 2;
    }

    private void PutFrame(Track t, bool audio, long timestamp, ReadOnlySpan<byte> data, bool key)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int len = data.Length - offset, frag;
            if (_tsStart == -1)
            {
                const int multiHeaders = PacketHeaderMin + 1 + 2 * MultiHeader;
                _multi = len < _packetSize - multiHeaders;
                _left = _packetSize;
                frag = _multi ? _packetSize - multiHeaders - 1 : _packetSize - PacketHeaderMin - SingleHeader;
                _tsStart = timestamp;
            }
            else
            {
                frag = _left - MultiHeader - PacketHeaderMin - 1;
                if (frag < len && audio || _tsStart > long.MaxValue - ushort.MaxValue || timestamp > _tsStart + ushort.MaxValue)
                {
                    FlushPacket();
                    continue;
                }
            }
            if (frag > 0)
            {
                if (len > frag) len = frag;
                else if (len == frag - 1) len = frag - 2; // additional byte needed to put the padding length
                PutPayloadHeader(t, timestamp + PrerollTime, data.Length, offset, len, key);
                data.Slice(offset, len).CopyTo(_buf.AsSpan(_n));
                _n += len;
                _left -= len + (_multi ? MultiHeader : SingleHeader);
                _tsEnd = timestamp;
                _payloads++;
            }
            else len = 0;
            offset += len;
            if (!_multi || _left <= MultiHeader + PacketHeaderMin + 1 || _payloads == PayloadsPerPacket) FlushPacket();
        }
        t.Seq++;
    }

    private void UpdateIndex(int startSec, uint number, ushort count, long offset)
    {
        if (startSec > _nextStartSec)
        {
            if (_nextStartSec == 0) _next = (number, count, offset);
            for (int i = _nextStartSec; i < startSec; i++) _index.Add(new(_next.Number, _next.Count, _nextStartSec * 10000000L, _next.Offset));
        }
        else if (startSec < _nextStartSec) _index.RemoveRange(startSec, _nextStartSec - startSec);
        _maxPacket = Math.Max(_maxPacket, count);
        _next = (number, count, offset);
        _nextStartSec = startSec;
    }

    public override void WritePacket(Packet pkt)
    {
        long offset = IO.Position, pts = pkt.Pts != FFConst.NoPts ? pkt.Pts : pkt.Dts;
        bool audio = Streams[pkt.StreamIndex].Par.CodecType == MediaType.Audio, key = pkt.IsKey && !audio;
        if (pts < -PrerollTime || pts > (int.MaxValue - 3) / 10000L * IndexInterval - PrerollTime) throw SharpFFException.InvalidArgument($"input pts {pts} is invalid");
        pts *= 10000;
        _duration = Math.Max(_duration, pts + pkt.Duration * 10000);
        uint number = (uint)_packets;
        PutFrame(_tracks[pkt.StreamIndex], audio, pkt.Dts, pkt.Data, key);
        int startSec = (int)((PrerollTime * 10000 + pts + IndexInterval - 1) / IndexInterval);
        if (!streamed && key) UpdateIndex(startSec, number, (ushort)(_packets - number), offset);
        _endSec = startSec;
    }

    public override void WriteTrailer()
    {
        if (_n > 0) FlushPacket();
        long dataSize = IO.Position;
        if (!streamed && _nextStartSec != 0)
        {
            UpdateIndex(_endSec + 1, 0, 0, 0);
            IO.WriteGuid(AsfGuids.SimpleIndexHeader);
            IO.WriteU64LE((ulong)(24 + 16 + 8 + 4 + 4 + 6L * _nextStartSec));
            IO.WriteGuid(AsfGuids.MyGuid);
            IO.WriteU64LE(IndexInterval);
            IO.WriteU32LE(_maxPacket);
            IO.WriteU32LE((uint)_nextStartSec);
            for (int i = 0; i < _nextStartSec; i++)
            {
                IO.WriteU32LE(_index[i].PacketNumber);
                IO.WriteU16LE(_index[i].PacketCount);
            }
        }
        if (streamed || !IO.CanSeek)
        {
            PutChunk(0x4524, 0, 0); // end of stream
            return;
        }
        long fileSize = IO.Position;
        IO.Seek(0);
        WriteHeader1(fileSize, dataSize - _dataOffset);
    }
}
