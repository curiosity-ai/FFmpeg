// Port of libavformat/ogg/demuxer.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.LosslessAudio;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

public sealed partial class OggDemuxer : Demuxer
{
    internal const int MaxPageSize = 65307;

    private static readonly OggMapping[] s_mappings =
    [
        new OggSkeleton(), new OggDirac(), new OggSpeex(), new OggVorbis(), new OggTheora(), new OggFlac(), new OggOpus(), new OggVp8(),
        new OggOldDirac(), new OggOldFlac(), new OgmVideo(), new OgmAudio(), new OgmText(), new OgmOld(),
    ];

    private List<OggStream> _st = [];
    private bool _headers;
    private int _cur = -1;
    private long _pagePos;
    private bool _saved;
    /// <summary>Set while a seek reads packets: a page of a new link ends the read.</summary>
    private bool _seekProbe;
    /// <summary>A seek landed here from the page before (earlier packets are dropped); after a failed seek, packets that end before ResumePos are dropped.</summary>
    private long _landPos, _resumePos;
    private SharpFFException? _seekError;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.TsDiscont | DemuxerFlags.NoBinSearch;

    internal static int Probe(ReadOnlySpan<byte> d) => d.Length > 5 && d.StartsWith("OggS\0"u8) && d[5] <= 7 ? 100 : 0;

    // ---------------------------------------------------------------- state

    private readonly record struct Saved(List<OggStream> Streams, long Pos, int Cur);

    private Saved Save()
    {
        _saved = true;
        return new([.. _st.Select(static s => s.Save())], IO.Position, _cur);
    }

    private void Restore(Saved s)
    {
        _saved = false;
        IO.Seek(s.Pos);
        (_pagePos, _cur, _st) = (-1, s.Cur, s.Streams);
    }

    private void Reset()
    {
        long pos = IO.Position;
        foreach (var os in _st) os.Reset(pos <= DataOffset);
        _pagePos = _cur = -1;
        _landPos = _resumePos = 0;
    }

    internal int FindStream(uint serial) => _st.FindIndex(s => s.Serial == serial);
    internal OggStream OggStreamAt(int idx) => _st[idx];
    internal bool IsSeekProbe => _seekProbe;
    private bool DataPacketsSeen => _st.Exists(static s => s.GotData);

    internal static long Subtract(long a, long b) => SatSub(a, b);

    /// <summary>ogg_set_start_time: only the first packet timed since a read from the start of the stream sets the start time.</summary>
    internal bool SetStartTime(int idx, long start)
    {
        if (!_st[idx].AtStart || Streams[idx].StartTime != FFConst.NoPts) return false;
        Streams[idx].StartTime = start;
        return true;
    }

    /// <summary>avpriv_set_pts_info(64, ...), which ignores invalid time bases.</summary>
    internal static void SetPts(MediaStream st, uint num, uint den)
    {
        if (num != 0 && den != 0 && Rational.Reduce(num, den) is { Num: > 0, Den: > 0 }) st.SetTimeBase(num, den);
    }

    internal static new void ParametersChanged(MediaStream st) => Demuxer.ParametersChanged(st);

    /// <summary>ff_vorbis_comment_read_stream.</summary>
    internal bool ReadComments(MediaStream st, ReadOnlySpan<byte> d) =>
        VorbisComment.Read(st.Metadata, d, p => FlacPicture.Parse(p, NewStream, null), ReadChapter);

    /// <summary>ff_vorbis_update_metadata: also attaches the new metadata to the next packet.</summary>
    internal bool UpdateMetadata(MediaStream st, OggStream os, ReadOnlySpan<byte> d)
    {
        st.Metadata.Clear();
        if (!ReadComments(st, d)) return false;
        var ms = new MemoryStream();
        foreach (var (k, v) in st.Metadata)
        {
            ms.Write(System.Text.Encoding.UTF8.GetBytes(k + "\0" + v + "\0"));
        }
        os.NewMetadata = ms.ToArray();
        return true;
    }

    private bool ReadChapter(string key, string val)
    {
        if (!VorbisComment.ParseChapter(key, val, out int id, out long start, out var title)) return false;
        if (title is null)
        {
            NewChapter(id, new(1, 1000), start, FFConst.NoPts, null);
            return true;
        }
        if (Chapters.Find(c => c.Id == id) is not { } ch) return false;
        Meta.Set(ch.Metadata, "title", title);
        return true;
    }

    /// <summary>ogg_gptopts.</summary>
    private long ToPts(int idx, long granule, ref long dts)
    {
        var os = _st[idx];
        long pts = os.Mapping is { } m ? m.GranuleToPts(os, granule, ref dts) : dts = granule;
        return pts < 0 ? FFConst.NoPts : pts;
    }

    private long ToPts(int idx, long granule)
    {
        long dts = 0;
        return ToPts(idx, granule, ref dts);
    }

    // ---------------------------------------------------------------- pages

    private static OggMapping? FindMapping(ReadOnlySpan<byte> d)
    {
        foreach (var m in s_mappings) if (d.StartsWith(m.Magic)) return m;
        return null;
    }

    /// <summary>ogg_replace_stream: a new link of a chain takes over the only stream.</summary>
    private int ReplaceStream(uint serial, ReadOnlySpan<byte> page, bool probing)
    {
        if (_st.Count != 1) throw SharpFFException.NotSupported("Changing stream parameters in multistream ogg");
        var m = FindMapping(page);
        if (m is null && !probing) throw SharpFFException.InvalidData("Cannot identify new stream");
        var os = _st[0];
        if (os.Mapping != m) throw SharpFFException.InvalidArgument("the codec of the chained stream differs");
        os.Serial = serial;
        os.LastPts = os.LastDts = 0;
        os.AtStart = true;
        os.Flags = os.StartTrimming = os.EndTrimming = 0;
        os.Replace = true;
        return 0;
    }

    private int NewOggStream(uint serial)
    {
        if (_saved) throw SharpFFException.InvalidData("new Ogg stream while looking for the end");
        int idx = _st.Count;
        _st.Add(new() { Serial = serial });
        var st = NewStream();
        st.Id = idx;
        st.SetTimeBase(1, 1000000);
        return idx;
    }

    /// <summary>struct ogg_page.</summary>
    private struct Page
    {
        public long Pos, StartPos, Granule;
        public uint Serial, Crc, Computed;
        public int Version, Flags, SegCount, Size;
    }

    private readonly byte[] _pageHeader = new byte[23], _pageSegments = new byte[255];
    private byte[] _pageBody = [];

    /// <summary>ogg_read_page_header: false at the end of the input. Leaves the input at the page body.</summary>
    private bool ReadPageHeader(out Page page, bool seeking)
    {
        page = default;
        Span<byte> t = stackalloc byte[4];
        if (IO.ReadExact(t) < 4) return false;
        uint sync = BinaryPrimitives.ReadUInt32BigEndian(t);
        int i = 0;
        do
        {
            if (sync == 0x4f676753) break; // OggS
            if (i == 0 && IO.CanSeek && _pagePos > 0)
            {
                sync = 0;
                IO.Seek(_pagePos + 4);
                _pagePos = -1;
            }
            byte c = IO.ReadByte();
            if (IO.Eof) return false;
            sync = sync << 8 | c;
        }
        while (i++ < MaxPageSize);
        if (i >= MaxPageSize) return seeking ? false : throw SharpFFException.InvalidData("cannot find sync word");

        page.StartPos = IO.Position;
        if (!IO.CanSeek) IO.Peek(MaxPageSize); // ffio_ensure_seekback
        var h = _pageHeader.AsSpan();
        h.Clear();
        IO.ReadExact(h);
        page.Version = h[0];
        page.Flags = h[1];
        page.Granule = BinaryPrimitives.ReadInt64LittleEndian(h[2..]);
        page.Serial = BinaryPrimitives.ReadUInt32LittleEndian(h[10..]);
        page.Crc = BinaryPrimitives.ReadUInt32BigEndian(h[18..]);
        page.SegCount = h[22];
        page.Pos = IO.Position - 27;
        var seg = _pageSegments.AsSpan(0, page.SegCount);
        if (IO.ReadExact(seg) < seg.Length) return false;
        foreach (byte s in seg) page.Size += s;
        h[18..22].Clear();
        uint crc = Crc.Crc32Ieee.Update(0, "OggS"u8);
        page.Computed = Crc.Crc32Ieee.Update(Crc.Crc32Ieee.Update(crc, h), seg);
        return true;
    }

    /// <summary>ogg_check_page: moves back to after the capture pattern when the page is invalid.</summary>
    private bool CheckPage(in Page page, ReadOnlySpan<byte> body)
    {
        if (Crc.Crc32Ieee.Update(page.Computed, body) != page.Crc)
        {
            Log.Error("CRC mismatch!");
            IO.Seek(page.StartPos);
            return false;
        }
        if (page.Version != 0)
        {
            Log.Error("Invalid Ogg vers!");
            IO.Seek(page.StartPos);
            return false;
        }
        return true;
    }

    private Span<byte> PageBody(int size)
    {
        if (_pageBody.Length < size) _pageBody = new byte[255 * 255];
        return _pageBody.AsSpan(0, size);
    }

    /// <summary>ogg_read_page: false at the end of the input; idx is -1 for an invalid page.</summary>
    private bool ReadPage(out int idx, bool probing)
    {
        idx = -1;
        if (!ReadPageHeader(out var page, _seekProbe)) return false;
        int size = page.Size, i = FindStream(page.Serial);
        OggStream os;
        if (i >= 0)
        {
            os = _st[i];
            if (os.Mapping is null && os.Header == 0)
            {
                os.BufPos = os.PStart = os.PSize = 0;
                os.Incomplete = false;
            }
            os.Reserve(size);
            var body = os.Buf.AsSpan(os.BufPos, size);
            if (IO.ReadExact(body) < size) return false;
            if (!CheckPage(page, body)) return true;
        }
        else
        {
            var body = PageBody(size);
            if (IO.ReadExact(body) < size) return false;
            if (!CheckPage(page, body)) return true;
            // The CRC is correct, so this is a new stream
            if (_seekProbe && DataPacketsSeen) return false;
            i = DataPacketsSeen ? ReplaceStream(page.Serial, body, probing) : NewOggStream(page.Serial);
            os = _st[i];
            os.Reserve(size);
            body.CopyTo(os.Buf.AsSpan(os.BufPos));
        }

        _pagePos = os.PagePos = page.Pos;
        os.SegCount = page.SegCount;
        os.SegPos = 0;
        os.GotData = (page.Flags & OggStream.FlagBos) == 0;
        os.BufPos += size;
        os.Granule = page.Granule;
        os.Flags = page.Flags;
        _pageSegments.AsSpan(0, page.SegCount).CopyTo(os.Segments);
        os.Buf.AsSpan(os.BufPos, FFConst.InputPadding).Clear();
        if ((page.Flags & OggStream.FlagCont) != 0 || os.Incomplete)
        {
            if (os.PSize == 0)
            {   // playback started in the middle of a packet: discard the rest of it
                while (os.SegPos < os.SegCount)
                {
                    int seg = os.Segments[os.SegPos++];
                    os.PStart += seg;
                    if (seg < 255) break;
                }
                os.SyncPos = os.PagePos;
            }
        }
        else
        {
            os.PSize = 0;
            os.SyncPos = os.PagePos;
        }
        os.FirstSeg = os.SegPos;
        // A page that ends no packet times none: the one before is needed, unless it is a header
        if (page.Granule != -1 || os.ReplayPos < DataOffset) os.ReplayPos = os.SyncPos;
        idx = i;
        return true;
    }

    // ---------------------------------------------------------------- packets

    private struct PacketInfo
    {
        public int Stream, Start, Size;
        public long Pos;
    }

    /// <summary>ogg_packet: false at the end of the input. Stream is -1 when there was no data packet.</summary>
    private bool NextPacket(out PacketInfo info)
    {
        info = new() { Stream = -1 };
        bool complete = false;
        int idx, segp, psize;
        OggStream os;
        do
        {
            idx = _cur;
            while (idx < 0) if (!ReadPage(out idx, false)) return false;
            os = _st[idx];
            if (os.Mapping is null)
            {
                if (os.Header >= 0) return true;
                os.Mapping = FindMapping(os.Buf.AsSpan(0, os.BufPos));
                if (os.Mapping is null)
                {
                    Log.Warn("Codec not found");
                    os.Header = 0;
                    return true;
                }
            }
            (segp, psize) = (os.SegPos, os.PSize);
            while (os.SegPos < os.SegCount)
            {
                int ss = os.Segments[os.SegPos++];
                os.PSize += ss;
                if (ss < 255)
                {
                    complete = true;
                    break;
                }
            }
            if (!complete && os.SegPos == os.SegCount)
            {
                _cur = -1;
                os.Incomplete = os.PSize != 0; // empty packets are dropped by ReadPage
            }
        }
        while (!complete);

        if (os.Granule == -1) Log.Warn($"Page at {os.PagePos} is missing granule");
        _cur = idx;
        os.Incomplete = false;
        os.PageStart = segp == os.FirstSeg;

        if (os.Header != 0)
        {
            os.Header = os.Mapping!.Header(this, idx, os) ? 1 : 0;
            if (os.Header == 0)
            {
                (os.SegPos, os.PSize) = (segp, psize);
                // The first packet of this stream that is no header; other streams may still have headers
                _headers = true;
                if (DataOffset == 0) DataOffset = os.SyncPos;
                foreach (var c in _st) if (c.Incomplete) DataOffset = Math.Min(DataOffset, c.SyncPos);
            }
            else
            {
                os.HeaderCount++;
                os.PStart += os.PSize;
                os.PSize = 0;
            }
        }
        else
        {
            os.PFlags = 0;
            os.PDuration = 0;
            bool skip = os.Mapping!.Packet(this, idx, os);
            if (os.LastPts != FFConst.NoPts) os.AtStart = false;
            if (!skip) info = new() { Stream = idx, Start = os.PStart, Size = os.PSize, Pos = os.SyncPos };
            os.PStart += os.PSize;
            os.PSize = 0;
            if (os.PStart == os.BufPos) os.BufPos = os.PStart = 0;
            os.SyncPos = os.PagePos;
        }

        // The granule applies to the last packet that ends on the page
        os.PageEnd = !os.Segments.AsSpan(os.SegPos, os.SegCount - os.SegPos).ContainsAnyExcept((byte)255);
        if (os.SegPos == os.SegCount) _cur = -1;
        return true;
    }

    private static bool Try(Func<bool> f)
    {
        try { return f(); }
        catch (SharpFFException) { return false; }
    }

    private void GetLength()
    {
        if (!IO.CanSeek || Duration != FFConst.NoPts) return;
        long size = IO.Length;
        if (size < 0) return;
        int left = 0, i = 0;
        var saved = Save();
        IO.Seek(Math.Max(0, size - MaxPageSize));
        _pagePos = -1;
        while (Try(() => ReadPage(out i, true)))
        {
            if (i < 0 || _st[i] is not { Granule: not (-1 or 0), Mapping: not null } os) continue;
            var st = Streams[i];
            st.Duration = ToPts(i, os.Granule);
            if (st.Duration == FFConst.NoPts)
            {
                if (os.GotStart == -1) left--;
                os.GotStart = 0;
            }
            else if (st.StartTime != FFConst.NoPts)
            {
                st.Duration = SatSub(st.Duration, st.StartTime);
                if (os.GotStart == -1) left--;
                os.GotStart = 1;
            }
            else if (os.GotStart == 0)
            {
                os.GotStart = -1;
                left++;
            }
        }
        Restore(saved);

        saved = Save();
        IO.Seek(DataOffset);
        Reset();
        PacketInfo p = default;
        while (left > 0 && Try(() => NextPacket(out p)))
        {
            i = p.Stream;
            if (i < 0) continue;
            long dts = 0, pts = CalcPts(i, ref dts);
            var (st, os) = (Streams[i], _st[i]);
            if (st.Duration == FFConst.NoPts || os.GotStart != 0) continue;
            if (pts != FFConst.NoPts && st.StartTime == FFConst.NoPts) st.Duration = SatSub(st.Duration, pts);
            else if (st.StartTime == FFConst.NoPts) continue;
            os.GotStart = 1;
            left--;
        }
        Restore(saved);
    }

    public override void ReadHeader()
    {
        DataOffset = 0;
        do
        {
            if (!NextPacket(out _)) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
        }
        while (!_headers);
        for (int i = 0; i < _st.Count; i++)
        {
            var os = _st[i];
            if (os.Header < 0)
            {
                Log.Error($"Header parsing failed for stream {i}");
                os.Mapping = null;
                os.Header = 0;
                os.Private = null;
            }
            else if (os.Mapping is { } m && os.HeaderCount < m.HeaderCount)
            {
                Log.Warn($"Headers mismatch for stream {i}: expected {m.HeaderCount} received {os.HeaderCount}.");
                if (Explode) throw SharpFFException.InvalidData("headers mismatch");
            }
            if (os.StartGranule != OggStream.NoGranule) os.LastPts = Streams[i].StartTime = ToPts(i, os.StartGranule);
        }
        GetLength();
    }

    /// <summary>ogg_calc_pts.</summary>
    private long CalcPts(int idx, ref long dts)
    {
        var os = _st[idx];
        long pts = os.LastPts;
        os.LastPts = FFConst.NoPts;
        dts = os.LastDts;
        os.LastDts = FFConst.NoPts;
        if (os.PageEnd && os.Granule != -1)
        {
            if (os.Mapping is { GranuleIsStart: true }) pts = ToPts(idx, os.Granule, ref dts);
            else os.LastPts = ToPts(idx, os.Granule, ref os.LastDts);
            os.Granule = -1;
        }
        return pts;
    }

    private void ValidateKeyframe(int idx, int start, int size)
    {
        var os = _st[idx];
        if (size == 0) return;
        bool key = (os.PFlags & PacketFlags.Key) != 0;
        bool invalid = Streams[idx].Par.CodecId switch
        {
            CodecId.Theora => key == ((os.Buf[start] & 0x40) != 0),
            CodecId.Vp8 => key == ((os.Buf[start] & 1) != 0),
            _ => false,
        };
        if (!invalid) return;
        os.PFlags ^= PacketFlags.Key;
        Log.Warn($"Broken file, {(key ? "non-" : "")}keyframe not correctly marked.");
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            if (!NextPacket(out var p)) return false;
            if (p.Stream < 0) continue;
            var os = _st[p.Stream];
            long dts = 0, pts = CalcPts(p.Stream, ref dts); // may set the key flag
            ValidateKeyframe(p.Stream, p.Start, p.Size);
            if (p.Pos < _landPos || os.PagePos < _resumePos || os.KeyframeSeek && (os.PFlags & PacketFlags.Key) == 0)
            {
                os.StartTrimming = os.EndTrimming = 0;
                continue;
            }
            os.KeyframeSeek = false;
            os.LandDts = FFConst.NoPts;

            pkt.CopyFrom(os.Buf.AsSpan(p.Start, p.Size));
            pkt.StreamIndex = p.Stream;
            (pkt.Pts, pkt.Dts, pkt.Flags, pkt.Duration, pkt.Position) = (pts, dts, os.PFlags, os.PDuration, p.Pos);
            if ((os.StartTrimming | os.EndTrimming) != 0)
            {
                var sd = new byte[10];
                BinaryPrimitives.WriteInt32LittleEndian(sd, os.StartTrimming);
                BinaryPrimitives.WriteInt32LittleEndian(sd.AsSpan(4), os.EndTrimming);
                pkt.SetSideData(PacketSideDataType.SkipSamples, sd);
                os.StartTrimming = os.EndTrimming = 0;
            }
            if (os.Replace)
            {
                os.Replace = false;
                pkt.Dts = pkt.Pts = FFConst.NoPts;
            }
            if (os.NewMetadata is not null) pkt.SetSideData(PacketSideDataType.StringsMetadata, os.NewMetadata);
            if (os.NewExtraData is not null) pkt.SetSideData(PacketSideDataType.NewExtradata, os.NewExtraData);
            os.NewMetadata = os.NewExtraData = null;
            return true;
        }
    }
}
