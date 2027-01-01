// Port of libavformat/wtvdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format.Mpeg;
using SharpFF.Format.Riff;
using SharpFF.Util;

namespace SharpFF.Format.Asf;

public sealed class WtvDemuxer : Demuxer
{
    /// <summary>WtvFile: a file inside the container's file system, described by a list of sectors.</summary>
    private sealed class SectorStream(IOReader fs, uint[] sectors, int bits, long length) : Stream
    {
        private long _pos;
        private bool _error;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => (_pos, _error) = (value, value < 0 || value >= length); }

        public override int Read(Span<byte> buffer)
        {
            if (_error || _pos >= length) return 0;
            int want = (int)Math.Min(buffer.Length, length - _pos), total = 0;
            while (total < want)
            {
                int i = (int)(_pos >> bits), inSector = (int)(_pos & ((1 << bits) - 1));
                if (i >= sectors.Length) { _error = true; break; }
                fs.Seek(((long)sectors[i] << Wtv.SectorBits) + inSector);
                int n = fs.ReadExact(buffer.Slice(total, Math.Min(want - total, (1 << bits) - inSector)));
                if (n <= 0) break;
                total += n;
                _pos += n;
            }
            return total;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => length };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static readonly Guid
        s_evSubtitle = new([0x48, 0xC0, 0xCE, 0x5D, 0xB9, 0xD0, 0x63, 0x41, 0x87, 0x2C, 0x4F, 0x32, 0x22, 0x3B, 0xE8, 0x8A]),
        s_evLanguage = new([0x6D, 0x66, 0x92, 0xE2, 0x02, 0x9C, 0x8D, 0x44, 0xAA, 0x8D, 0x78, 0x1A, 0x93, 0xFD, 0xC3, 0x95]),
        s_evAudioDescriptor = new([0x1C, 0xD4, 0x7B, 0x10, 0xDA, 0xA6, 0x91, 0x46, 0x83, 0x69, 0x11, 0xB2, 0xCD, 0xAA, 0x28, 0x8E]),
        s_evCtxADescriptor = new([0xE6, 0xA2, 0xB4, 0x3A, 0x47, 0x42, 0x34, 0x4B, 0x89, 0x6C, 0x30, 0xAF, 0xA5, 0xD2, 0x1C, 0x24]),
        s_evCsDescriptor = new([0xD9, 0x79, 0xE7, 0xEf, 0xF0, 0x97, 0x86, 0x47, 0x80, 0x0D, 0x95, 0xCF, 0x50, 0x5D, 0xDC, 0x66]),
        s_evScrambling = new([0xC4, 0xE1, 0xD4, 0x4B, 0xA1, 0x90, 0x09, 0x41, 0x82, 0x36, 0x27, 0xF0, 0x0E, 0x7D, 0xCC, 0x5B]),
        s_evStreamId = new([0x68, 0xAB, 0xF1, 0xCA, 0x53, 0xE1, 0x41, 0x4D, 0xA6, 0xB3, 0xA7, 0xC9, 0x98, 0xDB, 0x75, 0xEE]),
        s_evTeletext = new([0x50, 0xD9, 0x99, 0x95, 0x33, 0x5F, 0x17, 0x46, 0xAF, 0x7C, 0x1E, 0x54, 0xB5, 0x10, 0xDA, 0xA3]),
        s_evAudioType = new([0xBE, 0xBF, 0x1C, 0x50, 0x49, 0xB8, 0xCE, 0x42, 0x9B, 0xE9, 0x3D, 0xB8, 0x69, 0xFB, 0x82, 0xB3]),
        s_mpeg1Payload = new([0x81, 0xEB, 0x36, 0xE4, 0x4F, 0x52, 0xCE, 0x11, 0x9F, 0x53, 0x00, 0x20, 0xAF, 0x0B, 0xA7, 0x70]),
        s_mpeg2Pes = new([0x20, 0x80, 0x6D, 0xE0, 0x46, 0xDB, 0xCF, 0x11, 0xB4, 0xD1, 0x00, 0x80, 0x5F, 0x6C, 0xBB, 0xEA]),
        s_msTvCaption = new([0x89, 0x8A, 0x8B, 0xB8, 0x49, 0xB0, 0x80, 0x4C, 0xAD, 0xCF, 0x58, 0x98, 0x98, 0x5E, 0x22, 0xC1]),
        s_dvbSubtitle = new([0xC3, 0xCB, 0xFF, 0x34, 0xB3, 0xD5, 0x71, 0x41, 0x90, 0x02, 0xD4, 0xC6, 0x03, 0x01, 0x69, 0x7F]),
        s_teletext = new([0xE3, 0x76, 0x2A, 0xF7, 0x0A, 0xEB, 0xD0, 0x11, 0xAC, 0xE4, 0x00, 0x00, 0xC0, 0xCC, 0x16, 0xBA]),
        s_dtvCc = new([0xAA, 0xDD, 0x2A, 0xF5, 0xF0, 0x36, 0xF5, 0x43, 0x95, 0xEA, 0x6D, 0x86, 0x64, 0x84, 0x26, 0x2A]);

    private sealed class WtvStream { public bool SeenData; }

    private IOReader _pb = null!;
    private MpegTsDemuxer? _descriptors;
    private long _epoch = FFConst.NoPts, _pts = FFConst.NoPts, _lastValidPts = FFConst.NoPts;
    private readonly StreamIndex _index = new();

    public override DemuxerFlags Flags => DemuxerFlags.ShowIds | DemuxerFlags.NoHeader;
    public static int Probe(ReadOnlySpan<byte> d) => d.Length >= 16 && new Guid(d[..16]) == Wtv.File ? 100 : 0;

    // ---------------------------------------------------------------- file system

    private static int ReadInts(IOReader io, Span<uint> dst)
    {
        int n = 0;
        for (int i = 0; i < Wtv.SectorSize / 4; i++) if (io.ReadU32LE() is not 0 and var v) dst[n++] = v;
        return n;
    }

    private IOReader? OpenSector(uint first, ulong length, int depth)
    {
        Span<uint> list = stackalloc uint[Wtv.SectorSize / 4];
        IO.Seek((long)first << Wtv.SectorBits);
        uint[] sectors;
        if (depth == 0) sectors = [first];
        else if (depth == 1) sectors = list[..ReadInts(IO, list)].ToArray();
        else if (depth == 2)
        {
            var level1 = list[..ReadInts(IO, list)].ToArray();
            var all = new List<uint>();
            foreach (uint s in level1)
            {
                long pos = (long)s << Wtv.SectorBits;
                if (pos >= IO.Length) break; // only zeros from here on
                IO.Seek(pos);
                all.AddRange(list[..ReadInts(IO, list)]);
            }
            sectors = [.. all];
        }
        else return null;
        if (sectors.Length == 0) return null;
        int bits = (length & 1UL << 63) != 0 ? Wtv.SectorBits : Wtv.BigSectorBits;
        if (new HashSet<uint>(sectors).Count != sectors.Length) return null;
        long size = (long)Math.Min(length & 0xFFFFFFFFFFFF, (ulong)sectors.Length << bits);
        return new IOReader(new SectorStream(IO, sectors, bits, size), 1 << 16);
    }

    /// <summary>wtvfile_open2.</summary>
    private IOReader? OpenFile(ReadOnlySpan<byte> dir, string name)
    {
        var file = Wtv.FileName(name);
        while (dir.Length >= 48 && new Guid(dir[..16]) == Wtv.DirEntry)
        {
            int entry = BinaryPrimitives.ReadUInt16LittleEndian(dir[16..]);
            ulong length = BinaryPrimitives.ReadUInt64LittleEndian(dir[24..]);
            int nameSize = unchecked(2 * BinaryPrimitives.ReadInt32LittleEndian(dir[32..]));
            if (nameSize < 0 || entry == 0 || 48 + (long)nameSize > dir.Length) break;
            var n = dir.Slice(40, nameSize);
            if (n.StartsWith(file) && (nameSize < file.Length + 2 || BinaryPrimitives.ReadUInt16LittleEndian(n[file.Length..]) == 0))
                return OpenSector(BinaryPrimitives.ReadUInt32LittleEndian(dir[(40 + nameSize)..]), length, BinaryPrimitives.ReadInt32LittleEndian(dir[(44 + nameSize)..]));
            dir = dir[Math.Min(entry, dir.Length)..];
        }
        return null;
    }

    // ---------------------------------------------------------------- metadata

    private void ReadAttachment(IOReader pb, int length)
    {
        long pos = pb.Position;
        pb.ReadStr16LE(int.MaxValue, 1024, out string mime);
        if (mime == "image/jpeg")
        {
            pb.ReadByte();
            pb.ReadStr16LE(int.MaxValue, 1024, out string description);
            int size = (int)pb.ReadU32LE();
            var pkt = new Packet();
            if (size > 0 && pb.ReadPacket(pkt, size))
            {
                var st = NewStream();
                st.Disposition |= Disposition.AttachedPic;
                (st.Par.CodecType, st.Par.CodecId, st.Id) = (MediaType.Video, CodecId.Mjpeg, -1);
                pkt.StreamIndex = st.Index;
                pkt.Flags |= PacketFlags.Key;
                st.AttachedPic = pkt;
                Meta.Set(st.Metadata, "title", description);
            }
        }
        pb.Seek(pos + length);
    }

    private void ReadTag(IOReader pb, string key, int type, int length)
    {
        string value;
        if (key == "WM/MediaThumbType") { pb.Skip(length); return; }
        if (type == 0 && length == 4) value = pb.ReadU32LE().ToString();
        else if (type == 1)
        {
            pb.ReadStr16LE(length, (int)Math.Min(length + length / 2 + 1L, int.MaxValue), out value);
            if (value.Length == 0) return;
        }
        else if (type == 3 && length == 4) value = pb.ReadU32LE() != 0 ? "true" : "false";
        else if (type == 4 && length == 8)
        {
            long num = (long)pb.ReadU64LE();
            switch (key)
            {
                case "WM/EncodingTime" or "WM/MediaOriginalBroadcastDateTime": FormatUtil.SetTimestamp(Metadata, key, AsfCommon.FromFileTime(num)); return;
                case "WM/WMRVEncodeTime" or "WM/WMRVEndTime": FormatUtil.SetTimestamp(Metadata, key, num / 10 - 719162L * 86400000000L); return;
                case "WM/WMRVExpirationDate": FormatUtil.SetTimestamp(Metadata, key, (long)((BitConverter.Int64BitsToDouble(num) - 25569.0) * 86400000000)); return;
                case "WM/WMRVBitrate": value = BitConverter.Int64BitsToDouble(num).ToString("F6", CultureInfo.InvariantCulture); break;
                default: value = num.ToString(); break;
            }
        }
        else if (type == 5 && length == 2) value = pb.ReadU16LE().ToString();
        else if (type == 6 && length == 16) value = pb.ReadGuid().ToString("D").Remove(23, 1); // FF_PRI_GUID has no dash there
        else if (type == 2 && key == "WM/Picture") { ReadAttachment(pb, length); return; }
        else { pb.Skip(length); return; }
        Meta.Set(Metadata, key, value);
    }

    private void ReadLegacyAttributes(IOReader pb)
    {
        while (!pb.Eof)
        {
            var g = pb.ReadGuid();
            int type = (int)pb.ReadU32LE(), length = (int)pb.ReadU32LE();
            if (length <= 0 || g != Wtv.Metadata) break;
            pb.ReadStr16LE(int.MaxValue, 1024, out string key);
            ReadTag(pb, key, type, length);
        }
        FormatUtil.Convert(Metadata, AsfCommon.MetadataConv, false);
    }

    // ---------------------------------------------------------------- media types

    private MediaStream PrepareStream(MediaStream? st, int sid, MediaType type)
    {
        if (st is not null) st.Par.ExtraData = [];
        else
        {
            st = NewStream();
            (st.Id, st.Tag) = (sid, new WtvStream());
        }
        st.Par.CodecType = type;
        st.NeedParsing = ParseMode.Full;
        st.SetTimeBase(1, 10000000);
        return st;
    }

    private static bool HasSubtypeBase(Guid g, out uint tag)
    {
        Span<byte> b = stackalloc byte[16];
        g.TryWriteBytes(b);
        tag = BinaryPrimitives.ReadUInt32LittleEndian(b);
        return b[4..].SequenceEqual(Wtv.SubtypeBase);
    }

    private static void ParseMpeg1WaveFormat(CodecParameters par)
    {
        ReadOnlySpan<byte> e = par.ExtraData;
        par.CodecId = BinaryPrimitives.ReadUInt16LittleEndian(e) switch { 1 => CodecId.Mp1, 2 => CodecId.Mp2, 4 => CodecId.Mp3, _ => par.CodecId };
        par.BitRate = BinaryPrimitives.ReadUInt32LittleEndian(e[2..]);
        par.ChannelLayout = BinaryPrimitives.ReadUInt16LittleEndian(e[6..]) switch { 1 or 2 or 4 => ChannelLayout.Stereo, 8 => ChannelLayout.Mono, _ => par.ChannelLayout };
    }

    private void ParseMediaType(MediaStream? st, int sid, Guid media, Guid subtype, Guid format, long size)
    {
        var pb = _pb;
        if (subtype == Wtv.SubtypeCpFilters && format == Wtv.FormatCpFilters)
        {
            if (size < 32) { pb.Skip(size); return; }
            pb.Skip(size - 32);
            Guid realSubtype = pb.ReadGuid(), realFormat = pb.ReadGuid();
            if (pb.Eof) return;
            pb.Skip(-size);
            if (realSubtype == Wtv.SubtypeCpFilters && realFormat == Wtv.FormatCpFilters && size < 64) { pb.Skip(size); return; }
            ParseMediaType(st, sid, media, realSubtype, realFormat, size - 32);
            pb.Skip(32);
        }
        else if (media == Wtv.MediaAudio)
        {
            st = PrepareStream(st, sid, MediaType.Audio);
            if (format == Wtv.FormatWaveEx)
            {
                try { RiffReader.ReadWavHeader(pb, st.Par, size); }
                catch (SharpFFException e) { Log.Error(e.Message); return; }
            }
            else pb.Skip(size);
            if (HasSubtypeBase(subtype, out uint tag)) st.Par.CodecId = RiffTags.GetWavId(tag, st.Par.BitsPerCodedSample);
            else if (subtype == s_mpeg1Payload)
            {
                if (st.Par.ExtraData.Length >= 22) ParseMpeg1WaveFormat(st.Par);
            }
            else
            {
                Span<byte> b = stackalloc byte[16];
                subtype.TryWriteBytes(b);
                st.Par.CodecId = RiffTags.GetId(b);
            }
        }
        else if (media == Wtv.MediaVideo)
        {
            st = PrepareStream(st, sid, MediaType.Video);
            if (format == Wtv.FormatVideoInfo2 || format == Wtv.FormatMpeg2Video)
            {
                pb.Skip(72);
                st.Par.CodecTag = RiffReader.ReadBmpHeader(pb, st.Par, out _);
                pb.Skip(size - (72 + 40));
            }
            else pb.Skip(size);
            st.Par.CodecId = HasSubtypeBase(subtype, out uint tag) ? RiffTags.GetId(RiffTags.Video, tag) : subtype == Wtv.Mpeg2Video ? CodecId.Mpeg2video : CodecId.None;
        }
        else
        {
            CodecId id = media == s_mpeg2Pes && subtype == s_dvbSubtitle ? CodecId.Dvb_subtitle
                : media == s_msTvCaption && subtype == s_teletext ? CodecId.Dvb_teletext
                : media == s_msTvCaption && subtype == s_dtvCc ? CodecId.Eia_608 : CodecId.None;
            if (id != CodecId.None) PrepareStream(st, sid, MediaType.Subtitle).Par.CodecId = id;
            pb.Skip(size);
        }
    }

    // ---------------------------------------------------------------- chunks

    private bool Recover(long brokenPos)
    {
        for (int i = 0; i < _index.Count; i++)
            if (_index[i].Pos > brokenPos)
            {
                _pb.Seek(_index[i].Pos);
                _pts = _index[i].Timestamp;
                return true;
            }
        return false;
    }

    private MediaStream? FindStream(int sid) => Streams.Find(s => s.Id == sid);

    /// <summary>parse_chunks: up to the next data chunk (seekTs null; returns its stream) or timestamp.</summary>
    private bool ParseChunks(long? seekTs, out MediaStream? stream, out int length)
    {
        var pb = _pb;
        (stream, length) = (null, 0);
        Span<byte> buf = stackalloc byte[258];
        while (!pb.Eof)
        {
            var g = pb.ReadGuid();
            int len = (int)pb.ReadU32LE();
            if (len is < 32 or > int.MaxValue - 7)
            {
                if (pb.Eof) return false;
                if (!Recover(pb.Position - 20)) return Invalid();
                continue;
            }
            int sid = (int)pb.ReadU32LE() & 0x7FFF, consumed = 32;
            pb.Skip(8);
            var st = FindStream(sid);
            if (g == Wtv.StreamDescEvent && st is null || g == Wtv.Stream2 && st?.Tag is WtvStream { SeenData: false })
            {
                int skip = st is null ? 28 : 12;
                pb.Skip(skip);
                Guid media = pb.ReadGuid(), subtype = pb.ReadGuid();
                pb.Skip(12);
                var format = pb.ReadGuid();
                int size = (int)pb.ReadU32LE();
                if (size < 0 || size > int.MaxValue - skip - 64 - consumed) return Invalid();
                ParseMediaType(st, sid, media, subtype, format, size);
                consumed += skip + 64 + size;
            }
            else if (st is null) { }
            else if (g == s_evAudioDescriptor || g == s_evCtxADescriptor || g == s_evCsDescriptor || g == s_evStreamId || g == s_evSubtitle || g == s_evTeletext)
            {
                int skip = g == s_evCtxADescriptor || g == s_evCsDescriptor ? 14 : 8;
                pb.Skip(skip);
                consumed += skip;
                int n = Math.Min(len - consumed, buf.Length);
                buf.Clear();
                if (n < 0 || pb.ReadExact(buf[..n]) != n) return Invalid();
                consumed += n;
                (_descriptors ??= new()).ParseSingleDescriptor(st, buf[..n]);
            }
            else if (g == s_evAudioType)
            {
                pb.Skip(8);
                int type = pb.ReadByte();
                if (type == 2) st.Disposition |= Disposition.HearingImpaired;
                else if (type == 3) st.Disposition |= Disposition.VisualImpaired;
                consumed += 9;
            }
            else if (g == s_evScrambling)
            {
                pb.Skip(12);
                if (pb.ReadU32LE() != 0) Log.Warn($"DVB scrambled stream detected (st:{st.Index}), decoding will likely fail");
                consumed += 16;
            }
            else if (g == s_evLanguage)
            {
                pb.Skip(12);
                if (pb.ReadExact(buf[..3]) != 3) return Invalid();
                if (buf[0] != 0)
                {
                    string language = RiffReader.CString(buf[..3]);
                    Meta.Set(st.Metadata, "language", language);
                    if (language is "nar" or "NAR") st.Disposition |= Disposition.VisualImpaired;
                }
                consumed += 15;
            }
            else if (g == Wtv.Timestamp)
            {
                pb.Skip(8);
                _pts = (long)pb.ReadU64LE();
                consumed += 16;
                if (_pts == -1) _pts = FFConst.NoPts;
                else
                {
                    _lastValidPts = _pts;
                    if (_epoch == FFConst.NoPts || _pts < _epoch) _epoch = _pts;
                    if (seekTs is { } target && _pts >= target)
                    {
                        pb.Skip(Wtv.Pad8(len) - consumed);
                        return true;
                    }
                }
            }
            else if (g == Wtv.Data && seekTs is null && len > 32 && st.Tag is WtvStream w)
            {
                w.SeenData = true;
                (stream, length) = (st, len);
                return true;
            }
            if (pb.Eof) break;
            pb.Skip(Wtv.Pad8(len) - consumed);
        }
        return false;
    }

    private bool _invalid;
    /// <summary>The chunks end because of damaged data, not because of the end of the file.</summary>
    private bool Invalid()
    {
        _invalid = true;
        return false;
    }

    public override void ReadHeader()
    {
        IO.Skip(0x30);
        uint rootSize = IO.ReadU32LE();
        if (rootSize > Wtv.SectorSize) throw SharpFFException.InvalidData($"root directory size exceeds sector size ({rootSize})");
        IO.Skip(4);
        IO.Seek((long)IO.ReadU32LE() << Wtv.SectorBits);
        var root = new byte[rootSize];
        root = root[..IO.ReadExact(root)];
        _pb = OpenFile(root, "timeline") ?? throw SharpFFException.InvalidData("timeline data missing");
        if (!ParseChunks(null, out _, out _)) throw new SharpFFException(_invalid ? ErrorCode.InvalidData : ErrorCode.EndOfFile, "no data in the timeline");
        _pb.Skip(-32);
        if (OpenFile(root, "table.0.entries.legacy_attrib") is { } attributes) ReadLegacyAttributes(attributes);
        if (Streams.Count == 0 || OpenFile(root, "table.0.entries.time") is not { } times) return;
        while (true)
        {
            long timestamp = (long)times.ReadU64LE(), frame = (long)times.ReadU64LE();
            if (times.Eof) break;
            _index.Add(0, timestamp, (int)frame, 0, IndexFlags.Keyframe);
        }
        if (_index.Count == 0 || OpenFile(root, "timeline.table.0.entries.Events") is not { } events) return;
        int e = 0;
        long last = 0;
        while (true)
        {
            ulong frame = events.ReadU64LE();
            long position = (long)events.ReadU64LE();
            for (; e < _index.Count && frame > (ulong)_index[e].Size; e++) _index[e].Pos = last;
            if (events.Eof) break;
            last = position;
        }
        _index[_index.Count - 1].Pos = last;
        Streams[0].Duration = _index[_index.Count - 1].Timestamp;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (!ParseChunks(null, out var st, out int len) || !_pb.ReadPacket(pkt, len - 32)) return false;
        pkt.StreamIndex = st!.Index;
        pkt.Pts = _pts;
        _pb.Skip(Wtv.Pad8(len) - len);
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if ((flags & (SeekFlags.Frame | SeekFlags.Byte)) != 0) return false;
        long relative = _epoch != FFConst.NoPts ? ts - _epoch : ts;
        int i = _index.Search(relative, flags);
        if (i < 0)
        {
            if (_lastValidPts == FFConst.NoPts || ts < _lastValidPts) _pb.Seek(0);
            else if (Streams[0].Duration != FFConst.NoPts && relative > Streams[0].Duration && _index.Count > 0) _pb.Seek(Math.Max(_index[_index.Count - 1].Pos, 0));
            return ParseChunks(ts, out _, out _);
        }
        if (_index[i].Pos < 0) return false;
        _pb.Seek(_index[i].Pos);
        _pts = _index[i].Timestamp;
        if (_epoch != FFConst.NoPts) _pts += _epoch;
        _lastValidPts = _pts;
        return true;
    }
}
