// Port of libavformat/wtvenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Asf;

public sealed class WtvMuxer : Muxer
{
    private const int IndexBase = 2, MaxIndex = 10;
    private enum FileIndex { HeaderEvents, Events, Timeline, HeaderAttributes, Attributes, Redirector, HeaderTime, Time, Count }

    private static readonly string[] s_names =
    [
        "timeline.table.0.header.Events", "timeline.table.0.entries.Events", "timeline", "table.0.header.legacy_attrib", "table.0.entries.legacy_attrib",
        "table.0.redirector.legacy_attrib", "table.0.header.time", "table.0.entries.time",
    ];

    private static readonly Guid s_subWtv = new([0x8C, 0xC3, 0xD2, 0xC2, 0x7E, 0x9A, 0xDA, 0x11, 0x8B, 0xF7, 0x00, 0x07, 0xE9, 0x5E, 0xAD, 0x8D]);
    internal override CodecTag[][] TagTables => [s_tags];
    private static readonly CodecTag[] s_tags = FormatUtil.Concat(RiffTags.Video, RiffTags.Audio);

    private readonly (ulong Length, int Depth, uint First)[] _files = new (ulong, int, uint)[(int)FileIndex.Count];
    private readonly (long Pos, long Serial, Guid Guid, int Stream)[] _index = new (long, long, Guid, int)[MaxIndex];
    private int _indexCount;
    private long _timelineStart, _serial = 1, _lastChunk = -1, _lastTimestamp = -1, _firstIndex, _lastPts, _lastSerial;
    private readonly List<(long Serial, long Value)> _st = [], _sp = [];
    private readonly Packet _thumbnail = new();

    public override bool TsNegative => false;

    private void ChunkHeader(Guid g, int length, uint stream)
    {
        _lastChunk = IO.Position - _timelineStart;
        IO.WriteGuid(g);
        IO.WriteU32LE((uint)(32 + length));
        IO.WriteU32LE(stream);
        IO.WriteU64LE((ulong)_serial);
        if ((stream & 0x80000000) != 0 && g != Wtv.Index) _index[_indexCount++] = (_lastChunk, _serial, g, (int)(stream & 0x3FFFFFFF));
    }

    private void ChunkHeader2(Guid g, uint stream)
    {
        long last = _lastChunk;
        ChunkHeader(g, 0, stream);
        IO.WriteU64LE((ulong)last);
    }

    private void FinishChunkNoIndex()
    {
        long start = _lastChunk + _timelineStart;
        int len = (int)(IO.Position - start);
        IO.PatchU32LE(start + 16, (uint)len);
        IO.Fill(0, Wtv.Pad8(len) - len);
        _serial++;
    }

    private void FinishChunk()
    {
        FinishChunkNoIndex();
        if (_indexCount == MaxIndex) WriteIndex();
    }

    private void WriteIndex()
    {
        ChunkHeader2(Wtv.Index, 0x80000000);
        IO.WriteU64LE(0);
        foreach (var (pos, serial, g, stream) in _index.AsSpan(0, _indexCount))
        {
            IO.WriteGuid(g);
            IO.WriteU64LE((ulong)pos);
            IO.WriteU32LE((uint)stream);
            IO.WriteU32LE(0);
            IO.WriteU64LE((ulong)serial);
        }
        _indexCount = 0;
        FinishChunkNoIndex();
        if (_firstIndex == 0) _firstIndex = _lastChunk;
    }

    private void WriteVideoInfo(MediaStream st)
    {
        var par = st.Par;
        var dar = Rational.Reduce((long)st.SampleAspectRatio.Num * par.Width, (long)st.SampleAspectRatio.Den * par.Height);
        IO.Fill(0, 8);
        IO.WriteU32LE((uint)par.Width);
        IO.WriteU32LE((uint)par.Height);
        IO.Fill(0, 16);
        IO.WriteU32LE((uint)par.BitRate);
        IO.WriteU32LE(0);
        var fr = st.AvgFrameRate;
        IO.WriteU64LE(fr.Num != 0 && fr.Den != 0 ? (ulong)(long)(10000000 / (fr.Num / (double)fr.Den)) : 0);
        IO.Fill(0, 8);
        IO.WriteU32LE((uint)dar.Num);
        IO.WriteU32LE((uint)dar.Den);
        IO.Fill(0, 8);
        RiffWriter.WriteBmpHeader(IO, par, ignoreExtraData: true);
        if (par.CodecId != CodecId.Mpeg2video) return;
        int padding = -par.ExtraData.Length & 3;
        IO.WriteU32LE(0);
        IO.WriteU32LE((uint)(par.ExtraData.Length + padding));
        IO.WriteU64LE(ulong.MaxValue);
        IO.WriteU32LE(0);
        IO.Write(par.ExtraData);
        IO.Fill(0, padding);
    }

    private void WriteCodecInfo(MediaStream st)
    {
        var par = st.Par;
        bool video = par.CodecType == MediaType.Video;
        if (!video && par.CodecType != MediaType.Audio) throw new SharpFFException(ErrorCode.Failed, $"unknown codec_type ({par.CodecType})");
        Guid? subtype = null;
        if (video) subtype = par.CodecId == CodecId.Mpeg2video ? Wtv.Mpeg2Video : null;
        else foreach (var (id, g) in RiffTags.AudioGuids) if (id == par.CodecId) { subtype = new(g); break; }
        Guid format = !video ? Wtv.FormatWaveEx : par.CodecId == CodecId.Mpeg2video ? Wtv.FormatMpeg2Video : Wtv.FormatVideoInfo2;
        IO.WriteGuid(video ? Wtv.MediaVideo : Wtv.MediaAudio);
        IO.WriteGuid(Wtv.SubtypeCpFilters);
        IO.Fill(0, 12);
        IO.WriteGuid(Wtv.FormatCpFilters);
        IO.WriteU32LE(0);
        long start = IO.Position;
        if (video) WriteVideoInfo(st);
        else
        {
            try { RiffWriter.WriteWavHeader(IO, par); }
            catch (SharpFFException) { format = Wtv.FormatNone; }
        }
        IO.PatchU32LE(start - 4, (uint)(IO.Position - start + 32));
        if (subtype is { } sub) IO.WriteGuid(sub);
        else
        {
            uint tag = RiffTags.GetTag(video ? RiffTags.Video : RiffTags.Audio, par.CodecId);
            if (tag == 0) throw new SharpFFException(ErrorCode.Failed, $"unsupported codec_id ({CodecDescriptors.GetName(par.CodecId)})");
            IO.WriteU32LE(tag);
            IO.Write(Wtv.SubtypeBase);
        }
        IO.WriteGuid(format);
    }

    private void WriteSync()
    {
        long last = _lastChunk;
        ChunkHeader(Wtv.Sync, 0x18, 0);
        IO.WriteU64LE((ulong)_firstIndex);
        IO.WriteU64LE((ulong)_lastTimestamp);
        IO.WriteU64LE(0);
        FinishChunk();
        _sp.Add((_serial, _lastChunk));
        _lastChunk = last;
    }

    public override void WriteHeader()
    {
        foreach (var st in Streams) st.Par.CodecTag = RiffTags.ResolveMuxTag(s_tags, st.Par);
        IO.WriteGuid(Wtv.File);
        IO.WriteGuid(s_subWtv);
        IO.WriteU32LE(1);
        IO.WriteU32LE(2);
        IO.WriteU32LE(Wtv.SectorSize);
        IO.WriteU32LE(1 << Wtv.BigSectorBits);
        IO.Fill(0, Wtv.SectorSize - IO.Position); // the root directory is patched in later
        _timelineStart = IO.Position;
        foreach (var st in Streams)
        {
            if (st.Par.CodecId == CodecId.Mjpeg) continue;
            ChunkHeader2(Wtv.Stream1, 0x80000001);
            IO.WriteU32LE(1);
            IO.Fill(0, 8);
            WriteCodecInfo(st);
            FinishChunk();
            if (st.Index == 0) WriteSync();
        }
        foreach (var st in Streams)
        {
            if (st.Par.CodecId == CodecId.Mjpeg) continue;
            ChunkHeader2(Wtv.StreamDescEvent, 0x80000000 | (uint)(st.Index + IndexBase));
            IO.WriteU32LE(1);
            IO.WriteU32LE((uint)(st.Index + IndexBase));
            IO.WriteU32LE(1);
            IO.Fill(0, 8);
            WriteCodecInfo(st);
            FinishChunk();
            st.SetTimeBase(1, 10000000);
        }
        if (_indexCount > 0) WriteIndex();
    }

    public override void WritePacket(Packet pkt)
    {
        var par = Streams[pkt.StreamIndex].Par;
        if (par.CodecId == CodecId.Mjpeg && _thumbnail.Size == 0)
        {
            _thumbnail.Ref(pkt);
            return;
        }
        if (par.CodecId == CodecId.H264) FormatUtil.CheckStartCode(Streams[pkt.StreamIndex], pkt);
        if (_serial - (_sp.Count > 0 ? _sp[^1].Serial : 0) >= 50) WriteSync();
        bool timed = pkt.Pts != FFConst.NoPts;
        if (timed && pkt.Pts - (_st.Count > 0 ? _st[^1].Value : 0) >= 5000000) _st.Add((_serial, pkt.Pts));
        if (timed && pkt.Pts > _lastPts) (_lastPts, _lastSerial) = (pkt.Pts, _serial);

        ChunkHeader(Wtv.Timestamp, 56, 0x40000000 | (uint)(IndexBase + pkt.StreamIndex));
        ulong pts = timed ? (ulong)pkt.Pts : ulong.MaxValue;
        IO.WriteU64LE(0);
        IO.WriteU64LE(pts);
        IO.WriteU64LE(pts);
        IO.WriteU64LE(timed ? pts : 0);
        IO.WriteU64LE(0);
        IO.WriteU64LE(par.CodecType == MediaType.Video && pkt.IsKey ? 1u : 0);
        IO.WriteU64LE(0);
        _lastTimestamp = _lastChunk;

        ChunkHeader(Wtv.Data, pkt.Size, (uint)(IndexBase + pkt.StreamIndex));
        IO.Write(pkt.Data);
        IO.Fill(0, Wtv.Pad8(pkt.Size) - pkt.Size);
        _serial++;
    }

    // ---------------------------------------------------------------- the file system

    private int WriteTableHeader(FileIndex i)
    {
        if (i == FileIndex.HeaderAttributes)
        {
            var name = Wtv.FileName("legacy_attrib");
            IO.WriteU32LE(uint.MaxValue);
            IO.Fill(0, 12);
            IO.Write(name);
            IO.Fill(0, Wtv.Pad8(name.Length) - name.Length + 32);
            return 48 + Wtv.Pad8(name.Length);
        }
        bool events = i == FileIndex.HeaderEvents;
        IO.WriteU32LE(0x10);
        IO.Fill(0, events ? 84 : 76);
        IO.WriteU64LE(events ? 0x32u : 0x40u);
        return events ? 96 : 88;
    }

    private int WriteRoot(long sector)
    {
        for (int i = 0; i < s_names.Length; i++)
        {
            var name = Wtv.FileName(s_names[i]);
            int size = Wtv.Pad8(name.Length);
            var (length, depth, first) = _files[i];
            bool table = (FileIndex)i is FileIndex.HeaderEvents or FileIndex.HeaderAttributes or FileIndex.HeaderTime;
            IO.WriteGuid(Wtv.DirEntry);
            long lenPos = IO.Position;
            IO.WriteU16LE((ushort)(40 + size + 8));
            IO.Fill(0, 6);
            IO.WriteU64LE(table ? 0 : length);
            IO.WriteU32LE((uint)size >> 1);
            IO.Fill(0, 4);
            IO.Write(name);
            IO.Fill(0, size - name.Length);
            if (table)
            {
                int len = WriteTableHeader((FileIndex)i);
                long end = IO.Position;
                IO.Seek(lenPos);
                IO.WriteU64LE((ulong)(40 + size + len));
                IO.WriteU64LE((uint)len | 1UL << 62 | 1UL << 60);
                IO.Seek(lenPos + 16 + 8 + size + len);
                if (IO.Position != end) throw SharpFFException.InvalidData("WTV directory entry");
            }
            else
            {
                IO.WriteU32LE(first);
                IO.WriteU32LE((uint)depth);
            }
        }
        int total = (int)(IO.Position - sector);
        IO.Fill(0, Wtv.SectorSize - total);
        return total;
    }

    private void WriteFat(uint start, int count, int shift)
    {
        for (int i = 0; i < count; i++) IO.WriteU32LE(start + (uint)(i << shift));
        IO.Fill(0, Wtv.SectorSize - (count << 2) % Wtv.SectorSize);
    }

    private void FinishFile(FileIndex index, long start)
    {
        const long perSector = Wtv.SectorSize / 4, small = Wtv.SectorSize, big = 1 << Wtv.BigSectorBits;
        long length = IO.Position - start;
        var (depth, bits) = length <= small ? (0, Wtv.SectorBits) : length <= perSector * small ? (1, Wtv.SectorBits) : length <= perSector * big ? (1, Wtv.BigSectorBits)
            : length <= perSector * perSector * small ? (2, Wtv.SectorBits) : length <= perSector * perSector * big ? (2, Wtv.BigSectorBits)
            : throw new SharpFFException(ErrorCode.Failed, $"unsupported file allocation table depth ({length} bytes)");
        int sectors = (int)(length >> bits) + 1;
        IO.Fill(0, (1 << bits) - length % (1 << bits));
        uint first = (uint)(start >> Wtv.SectorBits);
        if (depth > 0)
        {
            uint fat = (uint)(IO.Position >> Wtv.SectorBits);
            WriteFat(first, sectors, bits - Wtv.SectorBits);
            first = fat;
            if (depth == 2)
            {
                first = (uint)(IO.Position >> Wtv.SectorBits);
                WriteFat(fat, ((sectors << 2) + Wtv.SectorSize - 1) / Wtv.SectorSize, 0);
            }
        }
        _files[(int)index] = ((ulong)length | 1UL << 60 | (bits == Wtv.SectorBits ? 1UL << 63 : 0), depth, first);
    }

    // sizes count the bytes of the UTF-8 text twice, as in C
    private static int TextSize(string s) => Encoding.UTF8.GetByteCount(s) * 2;

    private void MetadataHeader(int type, string key, int size)
    {
        IO.WriteGuid(Wtv.Metadata);
        IO.WriteU32LE((uint)type);
        IO.WriteU32LE((uint)size);
        IO.WriteStr16LE(key);
    }

    private string? ThumbnailTitle => Meta.Get(Streams[_thumbnail.StreamIndex].Metadata, "title");
    private int AttachmentSize => 20 + 2 + 1 + TextSize(ThumbnailTitle ?? "") + 2 + 4 + _thumbnail.Size;

    private void WriteAttributes()
    {
        if (FormatUtil.CreationTime(Metadata) is { } time) FormatUtil.SetTimestamp(Metadata, "creation_time", time);
        FormatUtil.Convert(Metadata, AsfCommon.MetadataConv, true);
        foreach (var (k, v) in Metadata)
        {
            MetadataHeader(1, k, TextSize(v) + 2);
            IO.WriteStr16LE(v);
        }
        if (_thumbnail.Size == 0) return;
        MetadataHeader(2, "WM/Picture", AttachmentSize);
        IO.WriteStr16LE("image/jpeg");
        IO.WriteByte(0x10);
        IO.WriteStr16LE(ThumbnailTitle ?? "");
        IO.WriteU32LE((uint)_thumbnail.Size);
        IO.Write(_thumbnail.Data);
        MetadataHeader(0, "WM/MediaThumbType", 4);
        IO.WriteU32LE(2);
    }

    private void WriteRedirector()
    {
        long pos = 0;
        void Entry(string key, int value)
        {
            IO.WriteU64LE((ulong)pos);
            pos += 24 + TextSize(key) + 2 + value;
        }
        foreach (var (k, v) in Metadata) Entry(k, TextSize(v) + 2);
        if (_thumbnail.Size == 0) return;
        Entry("WM/Picture", AttachmentSize);
        Entry("WM/MediaThumbType", 4);
    }

    public override void WriteTrailer()
    {
        FinishFile(FileIndex.Timeline, _timelineStart);
        long start = IO.Position;
        foreach (var (serial, value) in _sp)
        {
            IO.WriteU64LE((ulong)serial);
            IO.WriteU64LE((ulong)value);
        }
        FinishFile(FileIndex.Events, start);
        start = IO.Position;
        WriteAttributes();
        FinishFile(FileIndex.Attributes, start);
        start = IO.Position;
        WriteRedirector();
        FinishFile(FileIndex.Redirector, start);
        start = IO.Position;
        foreach (var (serial, value) in _st)
        {
            IO.WriteU64LE((ulong)value);
            IO.WriteU64LE((ulong)serial);
        }
        IO.WriteU64LE((ulong)_lastPts);
        IO.WriteU64LE((ulong)_lastSerial);
        FinishFile(FileIndex.Time, start);
        long sector = IO.Position;
        int root = WriteRoot(sector);
        long end = IO.Position;
        // as in C, the values land at the end when the output cannot seek
        IO.TrySeek(0x30);
        IO.WriteU32LE((uint)root);
        IO.TrySeek(IO.Position + 4);
        IO.WriteU32LE((uint)(sector >> Wtv.SectorBits));
        IO.TrySeek(0x5c);
        IO.WriteU32LE((uint)(end >> Wtv.SectorBits));
        if (IO.CanSeek) IO.Seek(end);
    }

    public override void Dispose()
    {
        _thumbnail.Dispose();
        base.Dispose();
    }
}
