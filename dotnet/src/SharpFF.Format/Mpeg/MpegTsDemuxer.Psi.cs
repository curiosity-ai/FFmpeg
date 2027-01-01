// Port of the PAT/PMT/SDT/EIT and descriptor parsing of libavformat/mpegts.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

internal sealed partial class MpegTsDemuxer
{
    private const int MaxStreams = 128, PrivateData = 0x06;
    private const int StreamRetry = 24; // AVPROBE_SCORE_STREAM_RETRY

    /// <summary>struct Program: what the PAT and PMT say, independent of the public program list.</summary>
    private sealed class TsProgram(int id)
    {
        public readonly int Id = id;
        public readonly List<int> Pids = [];
        public List<(int Stream, int Identifier)> Streams = [];
        public bool PmtFound;
        public List<TsGroup> Groups = [];

        public void AddPid(int pid)
        {
            if (Pids.Count < MaxStreams + 2 && !Pids.Contains(pid)) Pids.Add(pid);
        }

        public void Clear()
        {
            Pids.Clear();
            Streams = [];
            PmtFound = false;
            Groups = [];
        }

        /// <summary>The group with this id, made when it is new; null when there are too many.</summary>
        public TsGroup? Group(StreamGroupType type, int id)
        {
            if (Groups.Find(g => g.Type == type && g.Id == id) is { } old) return old;
            if (Groups.Count == MaxStreams) return null;
            var g = new TsGroup(type, id);
            Groups.Add(g);
            return g;
        }
    }

    /// <summary>struct StreamGroup; DependencyPid is the base layer of a Dolby Vision group that is not known yet.</summary>
    private sealed class TsGroup(StreamGroupType type, int id)
    {
        public readonly StreamGroupType Type = type;
        public readonly int Id = id;
        public readonly List<MediaStream> Streams = [];
        public int DependencyPid;
    }

    private readonly List<TsProgram> _programs = [];
    private MediaStream? _epg;

    /// <summary>Bounds checked reader over a section; reads past the given end return -1.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        public readonly ReadOnlySpan<byte> Data = data;
        public int Pos;
        public int Get8(int end) => Pos < end ? Data[Pos++] : -1;
        public int Get16(int end)
        {
            if (Pos + 1 >= end) return -1;
            Pos += 2;
            return Data[Pos - 2] << 8 | Data[Pos - 1];
        }
        public uint GetLe32()
        {
            Pos += 4;
            return Pos <= Data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(Data[(Pos - 4)..]) : 0;
        }
    }

    private readonly record struct SectionHeader(int Tid, int Id, int Version, bool Current);

    private static bool ReadSectionHeader(ref Reader r, int end, out SectionHeader h)
    {
        h = default;
        int tid = r.Get8(end);
        r.Pos += 2;
        int id = r.Get16(end), v = r.Get8(end);
        r.Get8(end);
        if (r.Get8(end) < 0) return false;
        h = new(tid, id, v >> 1 & 31, (v & 1) != 0);
        return true;
    }

    private static bool SkipIdentical(in SectionHeader h, Filter f)
    {
        if (h.Version == f.LastVersion && f.LastCrc == f.Crc) return true;
        (f.LastVersion, f.LastCrc) = (h.Version, f.Crc);
        return false;
    }

    // ---------------------------------------------------------------- stream types

    private static uint Tag(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32LittleEndian(s);
    private static uint TagAt(ReadOnlySpan<byte> s, int i) => i + 4 <= s.Length ? Tag(s[i..]) : 0;
    private static readonly uint s_hdmv = Tag("HDMV"u8), s_hdpr = Tag("HDPR"u8), s_cuei = Tag("CUEI"u8);

    private readonly record struct StreamKind(uint Type, MediaType Media, CodecId Id);

    private static readonly StreamKind[] s_iso =
    [
        new(0x01, MediaType.Video, CodecId.Mpeg2video), new(0x02, MediaType.Video, CodecId.Mpeg2video),
        new(0x03, MediaType.Audio, CodecId.Mp3), new(0x04, MediaType.Audio, CodecId.Mp3),
        new(0x0f, MediaType.Audio, CodecId.Aac), new(0x10, MediaType.Video, CodecId.Mpeg4),
        // 0x11 (LATM) is probed because the Makito encoder uses it for ADTS AAC
        new(0x1b, MediaType.Video, CodecId.H264), new(0x1c, MediaType.Audio, CodecId.Aac), new(0x20, MediaType.Video, CodecId.H264),
        new(0x21, MediaType.Video, CodecId.Jpeg2000), new(0x24, MediaType.Video, CodecId.Hevc), new(0x32, MediaType.Video, CodecId.Jpegxs),
        new(0x36, MediaType.Video, CodecId.Lcevc), new(0x33, MediaType.Video, CodecId.Vvc), new(0x42, MediaType.Video, CodecId.Cavs),
        new(0xd1, MediaType.Video, CodecId.Dirac), new(0xd2, MediaType.Video, CodecId.Avs2), new(0xd4, MediaType.Video, CodecId.Avs3),
        new(0xea, MediaType.Video, CodecId.Vc1),
    ];

    private static readonly StreamKind[] s_hdmvTypes =
    [
        new(0x80, MediaType.Audio, CodecId.Pcm_bluray), new(0x81, MediaType.Audio, CodecId.Ac3), new(0x82, MediaType.Audio, CodecId.Dts),
        new(0x83, MediaType.Audio, CodecId.Truehd), new(0x84, MediaType.Audio, CodecId.Eac3), new(0x85, MediaType.Audio, CodecId.Dts),
        new(0x86, MediaType.Audio, CodecId.Dts), new(0xa1, MediaType.Audio, CodecId.Eac3), new(0xa2, MediaType.Audio, CodecId.Dts),
        new(0x90, MediaType.Subtitle, CodecId.Hdmv_pgs_subtitle), new(0x92, MediaType.Subtitle, CodecId.Hdmv_text_subtitle),
    ];

    private static readonly StreamKind[] s_scte = [new(0x86, MediaType.Data, CodecId.Scte_35)];
    private static readonly StreamKind[] s_misc =
        [new(0x81, MediaType.Audio, CodecId.Ac3), new(0x87, MediaType.Audio, CodecId.Eac3), new(0x8a, MediaType.Audio, CodecId.Dts)];
    private static readonly StreamKind[] s_hls =
    [
        new(0xdb, MediaType.Video, CodecId.H264), new(0xcf, MediaType.Audio, CodecId.Aac),
        new(0xc1, MediaType.Audio, CodecId.Ac3), new(0xc2, MediaType.Audio, CodecId.Eac3),
    ];

    private static readonly StreamKind[] s_registration =
    [
        new(Tag("drac"u8), MediaType.Video, CodecId.Dirac), new(Tag("AC-3"u8), MediaType.Audio, CodecId.Ac3),
        new(Tag("AC-4"u8), MediaType.Audio, CodecId.Ac4), new(Tag("BSSD"u8), MediaType.Audio, CodecId.S302m),
        new(Tag("DRA1"u8), MediaType.Audio, CodecId.Dra), new(Tag("DTS1"u8), MediaType.Audio, CodecId.Dts),
        new(Tag("DTS2"u8), MediaType.Audio, CodecId.Dts), new(Tag("DTS3"u8), MediaType.Audio, CodecId.Dts),
        new(Tag("EAC3"u8), MediaType.Audio, CodecId.Eac3), new(Tag("HEVC"u8), MediaType.Video, CodecId.Hevc),
        new(Tag("VVC "u8), MediaType.Video, CodecId.Vvc), new(Tag("KLVA"u8), MediaType.Data, CodecId.Klv),
        new(Tag("VANC"u8), MediaType.Data, CodecId.Smpte_2038), new(Tag("ID3 "u8), MediaType.Data, CodecId.Timed_id3),
        new(Tag("VC-1"u8), MediaType.Video, CodecId.Vc1), new(Tag("Opus"u8), MediaType.Audio, CodecId.Opus),
    ];

    private static readonly StreamKind[] s_metadata =
        [new(Tag("KLVA"u8), MediaType.Data, CodecId.Klv), new(Tag("ID3 "u8), MediaType.Data, CodecId.Timed_id3)];

    private static readonly StreamKind[] s_descriptor =
    [
        new(0x6a, MediaType.Audio, CodecId.Ac3), new(0x7a, MediaType.Audio, CodecId.Eac3), new(0x7b, MediaType.Audio, CodecId.Dts),
        new(0x56, MediaType.Subtitle, CodecId.Dvb_teletext), new(0x59, MediaType.Subtitle, CodecId.Dvb_subtitle),
    ];

    private static void FindType(MediaStream st, uint type, StreamKind[] types)
    {
        foreach (var t in types)
        {
            if (t.Type != type) continue;
            if (st.Par.CodecType != t.Media || st.Par.CodecId != t.Id)
            {
                (st.Par.CodecType, st.Par.CodecId) = (t.Media, t.Id);
                ParametersChanged(st);
            }
            st.State.RequestProbe = 0;
            return;
        }
    }

    /// <summary>mpegts_set_stream_info.</summary>
    private void SetStreamInfo(MediaStream st, Pes pes, int type, uint registration)
    {
        var (oldType, oldId, oldTag, par, sti) = (st.Par.CodecType, st.Par.CodecId, st.Par.CodecTag, st.Par, st.State);
        st.SetTimeBase(1, 90000, 33);
        (par.CodecType, par.CodecId, par.CodecTag) = (MediaType.Data, CodecId.None, (uint)type);
        st.NeedParsing = ParseMode.Full;
        pes.Stream = st;
        pes.StreamType = type;
        uint t = (uint)type;
        FindType(st, t, s_iso);
        if (type is 0x04 or 0x0f) sti.RequestProbe = 50;
        if (type == PrivateData) sti.RequestProbe = StreamRetry;
        if ((registration == s_hdmv || registration == s_hdpr) && par.CodecId == CodecId.None)
        {
            FindType(st, t, s_hdmvTypes);
            if (type == 0x83)
            {   // HDMV TrueHD streams also contain an AC-3 coded version of the audio track
                if (TryNewStream() is not { } sub) return;
                sub.Id = pes.Pid;
                sub.SetTimeBase(1, 90000, 33);
                (sub.Par.CodecType, sub.Par.CodecId) = (MediaType.Audio, CodecId.Ac3);
                sub.NeedParsing = ParseMode.Full;
                pes.SubStream = sub;
            }
        }
        if (par.CodecId == CodecId.None) FindType(st, t, s_misc);
        if (par.CodecId == CodecId.None) FindType(st, t, s_hls);
        if (par.CodecId == CodecId.None) (par.CodecId, par.CodecType) = (oldId, oldType);
        if ((par.CodecId == CodecId.None || sti.RequestProbe is > 0 and < StreamRetry / 5) && sti.ProbePackets > 0 && type == PrivateData)
        {
            (par.CodecType, par.CodecId) = (MediaType.Data, CodecId.Bin_data);
            sti.RequestProbe = StreamRetry / 5;
        }
        if (oldType != par.CodecType || oldId != par.CodecId || oldTag != par.CodecTag) ParametersChanged(st);
    }

    // ---------------------------------------------------------------- tables

    /// <summary>av_new_program.</summary>
    private MediaProgram NewProgram(int id)
    {
        if (Programs.Find(p => p.Id == id) is { } old) return old;
        var prg = new MediaProgram(id);
        Programs.Add(prg);
        return prg;
    }

    private void OnPat(Filter f, ReadOnlySpan<byte> section)
    {
        int end = section.Length - 4;
        var r = new Reader(section);
        if (!ReadSectionHeader(ref r, end, out var h) || h.Tid != 0 || !h.Current || _skipChanges || SkipIdentical(h, f)) return;
        _transportId = h.Id;
        int count = 0;
        bool complete;
        while (true)
        {
            int sid = r.Get16(end), pid = sid < 0 ? -1 : r.Get16(end);
            complete = sid < 0;
            if (pid < 0) break;
            pid &= 0x1fff;
            if (pid <= 15 || pid == NullPid)
            {
                Log.Warn($"Ignoring invalid PAT entry: sid=0x{sid:x} pid=0x{pid:x}");
                continue;
            }
            if (sid == 0) continue; // NIT
            NewProgram(sid).PmtPid = pid;
            if (_pids[pid] is { } old && (old.Type != FilterType.Section || old.Handler != OnPmt)) CloseFilter(old);
            if (_pids[pid] is null) OpenSection(pid, OnPmt);
            int i = _programs.FindIndex(p => p.Id == sid);
            if (i < 0)
            {
                i = _programs.Count;
                _programs.Add(new TsProgram(sid));
            }
            var prg = _programs[i];
            if (prg.Pids.Count > 0 && prg.Pids[0] != pid) prg.Clear();
            prg.AddPid(pid);
            if (i > count) (_programs[count], _programs[i]) = (_programs[i], _programs[count]);
            if (i >= count) count++;
        }
        _programs.RemoveRange(count, _programs.Count - count);
        if (_skipClear || !complete) return;
        foreach (var p in Programs)
            if (!_programs.Exists(q => q.Id == p.Id)) p.StreamIndexes.Clear();
    }

    private static bool IsPes(int type, uint registration) => type switch
    {
        0x05 or 0x13 => false,
        // used by several organizations; SCTE 35 splice_info_section() is a private section
        0x86 => registration != s_cuei,
        _ => true,
    };

    private MediaStream? FindMatchingStream(int identifier, int index, List<(int Stream, int Identifier)> old)
    {
        if (identifier == 0) return index < old.Count ? Streams[old[index].Stream] : null;
        MediaStream? found = null;
        for (int i = 0; i < old.Count; i++)
            if (old[i].Identifier == identifier && (found is null || i == index)) found = Streams[old[i].Stream];
        return found;
    }

    /// <summary>parse_stream_identifier_desc + 1; 0 when absent.</summary>
    private static int FindStreamIdentifier(Reader r, int end)
    {
        int len = r.Get16(end);
        if (len < 0) return 0;
        int listEnd = r.Pos + (len & 0xfff);
        if (listEnd > end) return 0;
        while (true)
        {
            int tag = r.Get8(listEnd), n = r.Get8(listEnd);
            if (n < 0 || r.Pos + n > listEnd) return 0;
            if (tag == 0x52) return r.Get8(r.Pos + n) + 1;
            r.Pos += n;
        }
    }

    private void OnPmt(Filter f, ReadOnlySpan<byte> section)
    {
        int end = section.Length - 4;
        var r = new Reader(section);
        if (!ReadSectionHeader(ref r, end, out var h) || h.Tid != 2 || !h.Current || SkipIdentical(h, f)) return;
        if (!_scanAllPmts && _skipChanges) return;
        var prg = _programs.Find(p => p.Id == h.Id);
        if (_skipUnknownPmt && prg is null) return;
        if (prg is { Pids.Count: > 0 } && prg.Pids[0] != _currentPid) return;
        var old = prg?.Streams ?? [];
        var program = Programs.Find(p => p.Id == h.Id);
        if (!_skipClear) program?.StreamIndexes.Clear();
        prg?.Clear();
        prg?.AddPid(_currentPid);
        ParsePmt(section, r, end, prg, program, old, out uint registration, h.Version);
        if (prg is null) return;
        if (registration == s_hdmv) FindDiscDolbyVision(prg);
        AddStreamGroups(prg);
    }

    /// <summary>detect_bdmv_dovi_group: UHD Blu-ray signals the enhancement layer only with its fixed PID.</summary>
    private void FindDiscDolbyVision(TsProgram prg)
    {
        if (prg.Groups.Count >= MaxStreams || prg.Groups.Exists(static g => g.Type == StreamGroupType.DolbyVision)) return;
        MediaStream? Find(int pid) => prg.Streams.Exists(x => x.Stream < Streams.Count && Streams[x.Stream] is { Par.CodecId: CodecId.Hevc } st && st.Id == pid) ? StreamById(pid) : null;
        if (Find(0x1011) is not { } bl || Find(0x1015) is not { } el) return;
        prg.Groups.Add(new TsGroup(StreamGroupType.DolbyVision, el.Id) { Streams = { bl, el } });
    }

    /// <summary>create_stream_groups.</summary>
    private void AddStreamGroups(TsProgram prg)
    {
        foreach (var g in prg.Groups)
        {
            if (g.Type == StreamGroupType.DolbyVision && g.Streams.Count == 1)
                foreach (var (index, _) in prg.Streams)
                    if (index < Streams.Count && Streams[index] is var b && b != g.Streams[0] && b.Id == g.DependencyPid)
                    {
                        g.Streams.Insert(0, b);
                        break;
                    }
            if (g.Streams.Count < 2 || StreamGroups.Exists(s => s.Id == g.Id)) continue;
            var group = new StreamGroup(g.Type, g.Id);
            foreach (var st in g.Streams)
            {
                if (group.StreamIndexes.Contains(st.Index)) continue;
                if (g.Type == StreamGroupType.DolbyVision && group.StreamIndexes.Count == 0) (group.Width, group.Height) = (st.Par.Width, st.Par.Height);
                if (g.Type == StreamGroupType.DolbyVision || st.Par.CodecId == CodecId.Lcevc) group.EnhancementIndex = group.StreamIndexes.Count;
                group.StreamIndexes.Add(st.Index);
            }
            StreamGroups.Add(group);
        }
    }

    private void ParsePmt(ReadOnlySpan<byte> section, Reader r, int end, TsProgram? prg, MediaProgram? program, List<(int Stream, int Identifier)> old, out uint registration, int version)
    {
        registration = 0;
        int pcrPid = r.Get16(end);
        if (pcrPid < 0) return;
        pcrPid &= 0x1fff;
        prg?.AddPid(pcrPid);
        program?.PcrPid = pcrPid;
        program?.PmtVersion = version;

        int infoLen = r.Get16(end);
        if (infoLen < 0 || (infoLen & 0xfff) > end - r.Pos) return;
        infoLen &= 0xfff;
        List<Mp4Descriptor>? mp4 = null;
        while (infoLen >= 2)
        {
            int tag = r.Get8(end), len = r.Get8(end);
            infoLen -= 2;
            if (len > infoLen) break;
            infoLen -= len;
            int next = r.Pos + len;
            if (tag == 0x1d && len >= 2) new Mp4DescriptorParser(section[(r.Pos + 2)..next], mp4 ??= []).ParseIod();
            else if (tag == 0x05 && len >= 4) registration = r.GetLe32();
            r.Pos = next;
        }
        r.Pos += infoLen;
        if (r.Pos >= end) return;
        if (_pkt is null) _stop = Stop.Pmt; // the header has been found
        prg?.PmtFound = true;

        for (int i = 0; i < MaxStreams; i++)
        {
            int type = r.Get8(end);
            if (type < 0) break;
            int pid = r.Get16(end);
            if (pid < 0) return;
            pid &= 0x1fff;
            if (pid == _currentPid) return;
            int identifier = FindStreamIdentifier(r, end);
            Pes? pes = null;
            MediaStream? st;
            if (_pids[pid]?.Pes is { } existing || IsPes(type, registration))
            {
                if ((pes = _pids[pid]?.Pes) is null)
                {
                    if (_pids[pid] is { } wrong) CloseFilter(wrong); // probably a wrongly added section filter
                    pes = AddPes(pid)!;
                }
                if (_mergePmt && pes.Stream is null && FindMatchingStream(identifier, i, old) is { } match) (pes.Stream, pes.StreamType) = (match, type);
                if (pes.Stream is null)
                {
                    if ((pes.Stream = TryNewStream()) is null) return;
                    pes.Stream.Id = pid;
                }
                st = pes.Stream;
            }
            else
            {
                st = StreamById(pid) ?? (_mergePmt ? FindMatchingStream(identifier, i, old) : null);
                if (st is null)
                {
                    if ((st = TryNewStream()) is null) return;
                    st.Id = pid;
                    st.Par.CodecType = MediaType.Data;
                    if (type == 0x86 && registration == s_cuei)
                    {
                        FindType(st, 0x86, s_scte);
                        OpenSection(pid, OnScte);
                    }
                }
            }
            if (pes is not null && pes.StreamType != type) SetStreamInfo(st, pes, type, registration);
            prg?.AddPid(pid);
            prg?.Streams.Add((st.Index, identifier));
            if (program is not null && !program.StreamIndexes.Contains(st.Index)) program.StreamIndexes.Add(st.Index);

            int listLen = r.Get16(end);
            if (listLen < 0) return;
            int listEnd = r.Pos + (listLen & 0xfff);
            if (listEnd > end) return;
            while (ParseDescriptor(st, type, ref r, listEnd, mp4, pid, prg))
            {
                if (registration != s_hdmv || type != 0x83 || pes?.SubStream is not { } sub) continue;
                if (program is not null && !program.StreamIndexes.Contains(sub.Index)) program.StreamIndexes.Add(sub.Index);
                sub.Par.CodecTag = st.Par.CodecTag;
            }
            r.Pos = listEnd;
        }
        if (_pids[pcrPid] is null) OpenFilter(pcrPid, FilterType.Pcr);
    }

    private void SetSectionPacket(ReadOnlySpan<byte> section, MediaStream st)
    {
        _pkt!.Unref();
        _pkt.CopyFrom(section);
        _pkt.StreamIndex = st.Index;
        _stop = Stop.Packet;
    }

    private void OnScte(Filter f, ReadOnlySpan<byte> section)
    {
        if (_pkt is null || StreamById(f.Pid) is not { } st) return;
        SetSectionPacket(section, st);
        if (FindProgramFromStream(null, st.Index) is { } prg && _pids[prg.PcrPid] is { LastPcr: not -1 } pcr)
            _pkt.Pts = _pkt.Dts = pcr.LastPcr / ClockDivisor;
    }

    private void OnEit(Filter f, ReadOnlySpan<byte> section)
    {
        if (_epg is null)
        {
            if ((_epg = TryNewStream()) is null) return;
            _epg.Id = EitPid;
            (_epg.Par.CodecType, _epg.Par.CodecId) = (MediaType.Data, CodecId.Epg);
        }
        if (_epg.Discard) return;
        var r = new Reader(section);
        if (!ReadSectionHeader(ref r, section.Length - 4, out var h) || h.Tid is < 0x4e or > 0x6f || h.Id == 0xffff) return; // 0xffff: scrambled
        if (_pkt is not null) SetSectionPacket(section, _epg);
    }

    private void OnSdt(Filter f, ReadOnlySpan<byte> section)
    {
        int end = section.Length - 4;
        var r = new Reader(section);
        if (!ReadSectionHeader(ref r, end, out var h) || h.Tid != 0x42 || !h.Current || _skipChanges || SkipIdentical(h, f)) return;
        r.Get16(end);
        if (r.Get8(end) < 0) return;
        while (true)
        {
            int sid = r.Get16(end), flags = r.Get8(end), listLen = r.Get16(end);
            if (sid < 0 || flags < 0 || listLen < 0) return;
            int listEnd = r.Pos + (listLen & 0xfff);
            if (listEnd > end) return;
            while (true)
            {
                int tag = r.Get8(listEnd), len = r.Get8(listEnd), next = r.Pos + len;
                if (len < 0 || next > listEnd) break;
                if (tag == 0x48 && r.Get8(next) >= 0 && ReadString(ref r, next) is { } provider && ReadString(ref r, next) is { } name)
                {
                    var prg = NewProgram(sid);
                    Meta.Set(prg.Metadata, "service_name", name);
                    Meta.Set(prg.Metadata, "service_provider", provider);
                }
                r.Pos = next;
            }
            r.Pos = listEnd;
        }
    }

    // ---------------------------------------------------------------- DVB strings

    private static readonly int[] s_codePages =
        [20269, 28595, 28596, 28597, 28598, 28599, 28600, 28601, 0, 28603, 28604, 28605, 0, 0, 0, 0, 0, 1201, 949, 936, 1201, 65001];

    /// <summary>getstr8.</summary>
    private static string? ReadString(ref Reader r, int end)
    {
        int len = r.Get8(end);
        if (len < 0 || len > end - r.Pos) return null;
        var s = r.Data.Slice(r.Pos, len);
        r.Pos += len;
        if (len == 0) return "";
        int page = s_codePages[0], skip = 0;
        if (len >= 3 && s[0] == 0x10 && s[1] == 0 && s[2] is > 0 and <= 15 and not 12) (page, skip) = (28590 + s[2], 3);
        else if (s[0] < 0x20) (page, skip) = (s[0] < s_codePages.Length ? s_codePages[s[0]] : 0, 1);
        string? text = page == 0 ? null : Decode(page, s[skip..]);
        text ??= Encoding.Latin1.GetString(s);
        int zero = text.IndexOf('\0');
        return zero < 0 ? text : text[..zero];
    }

    private static string? Decode(int page, ReadOnlySpan<byte> s)
    {
        if (page is 20269 or 65001 or >= 28590 and < 28606 && !s.ContainsAnyExceptInRange((byte)0, (byte)127)) return Encoding.ASCII.GetString(s);
        try
        {
            var enc = CodePagesEncodingProvider.Instance.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                ?? Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return enc.GetString(s);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return null; }
    }

    private static string? Language(ReadOnlySpan<byte> s)
    {
        int zero = s.IndexOf((byte)0);
        if (zero >= 0) s = s[..zero];
        return s.IsEmpty ? null : Encoding.Latin1.GetString(s);
    }

    // ---------------------------------------------------------------- descriptors

    /// <summary>ff_parse_mpeg2_descriptor for a descriptor outside of a transport stream (WTV).</summary>
    internal void ParseSingleDescriptor(MediaStream st, ReadOnlySpan<byte> data)
    {
        var r = new Reader(data);
        ParseDescriptor(st, 0, ref r, data.Length, null, 0x1fff, null);
    }

    /// <summary>ff_parse_mpeg2_descriptor; false to stop processing the list.</summary>
    private bool ParseDescriptor(MediaStream st, int streamType, ref Reader r, int listEnd, List<Mp4Descriptor>? mp4, int pid, TsProgram? prg)
    {
        int tag = r.Get8(listEnd), len = r.Get8(listEnd);
        if (len < 0) return false;
        int end = r.Pos + len;
        if (end > listEnd) return false;
        var d = r.Data[r.Pos..end];
        r.Pos = end;
        var (par, sti) = (st.Par, st.State);
        if ((par.CodecId == CodecId.None || sti.RequestProbe > 0) && streamType == PrivateData) FindType(st, (uint)tag, s_descriptor);
        switch (tag)
        {
            case 0x02: // video stream; C reads an empty one as -1, which has the bit set
                if (len == 0 || (d[0] & 1) != 0) st.Disposition |= Disposition.StillImage;
                break;
            case 0x1e when len >= 2: // SL
            {
                int id = d[0] << 8 | d[1];
                _pids[pid]?.EsId = id;
                if (mp4 is null) break;
                foreach (var m in mp4)
                {
                    if (m.DecoderConfig.Length == 0 || m.EsId != id) continue;
                    ReadDecoderConfig(st, m.DecoderConfig);
                    if (par.CodecId == CodecId.Aac && par.ExtraData.Length > 0)
                    {
                        st.NeedParsing = ParseMode.None;
                        ParametersChanged(st);
                    }
                    if (par.CodecId == Mpeg4Systems) OpenSection(pid, OnMpeg4ObjectDescriptors);
                }
                break;
            }
            case 0x1f when len >= 2: // FMC
                if (mp4 is { Count: > 0 } && (par.CodecId == CodecId.Aac_latm || sti.RequestProbe == 0 && par.CodecId == CodecId.None || sti.RequestProbe > 0) &&
                    mp4[0].DecoderConfig.Length > 0 && mp4[0].EsId == pid)
                {
                    ReadDecoderConfig(st, mp4[0].DecoderConfig);
                    if (par.CodecId == CodecId.Aac && par.ExtraData.Length > 0)
                    {
                        sti.RequestProbe = 0;
                        st.NeedParsing = ParseMode.None;
                        par.CodecType = MediaType.Audio;
                        ParametersChanged(st);
                    }
                }
                break;
            case 0x56: return ParseSubtitleLanguages(st, d, 5);
            case 0x59: return ParseSubtitleLanguages(st, d, 8);
            case 0x0a: // ISO 639 language
            {
                Span<byte> language = stackalloc byte[256];
                int i = 0;
                for (; i + 4 <= len; i += 4)
                {
                    d.Slice(i, 3).CopyTo(language[i..]);
                    language[i + 3] = (byte)',';
                    st.Disposition |= d[i + 3] switch
                    {
                        1 => Disposition.CleanEffects,
                        2 => Disposition.HearingImpaired,
                        3 => Disposition.VisualImpaired | Disposition.Descriptions,
                        _ => Disposition.None,
                    };
                }
                // a more specific descriptor may already have set the language
                if (i > 0 && Language(language[..(i - 1)]) is { } text) st.Metadata.TryAdd("language", text);
                break;
            }
            case 0x05: // registration
                par.CodecTag = TagAt(r.Data, end - len); // also behind the end of a short descriptor
                if (par.CodecId == CodecId.None || sti.RequestProbe > 0)
                {
                    FindType(st, par.CodecTag, s_registration);
                    if (par.CodecTag == Tag("BSSD"u8)) sti.RequestProbe = 50;
                }
                break;
            case 0x52: // stream identifier
                _identifiers[st.Index] = len > 0 ? d[0] : -1;
                break;
            case 0x26 when len >= 2: // metadata
            {
                int p = d[0] == 0xff && d[1] == 0xff ? 6 : 2;
                if (p >= len || d[p] != 0xff) break;
                par.CodecTag = TagAt(r.Data, end - len + p + 1);
                if (par.CodecId == CodecId.None) FindType(st, par.CodecTag, s_metadata);
                break;
            }
            case 0x3f: return ParseMpegExtension(st, d, prg);
            case 0x7f: return ParseDvbExtension(st, d, prg);
            case 0x6a or 0x7a: // (E-)AC-3
                if (len >= 2 && (d[0] & 0x80) != 0 && (d[1] >> 3 & 7) == 2) st.Disposition |= Disposition.Descriptions;
                break;
            case 0xfd when streamType == PrivateData: // data component: ARIB captions
            {
                if (len < 2) return false;
                int component = _identifiers.GetValueOrDefault(st.Index, -1);
                int profile = (d[0] << 8 | d[1]) switch
                {
                    0x0008 when component is >= 0x30 and <= 0x37 => 0,
                    0x0012 when component == 0x87 => 1,
                    _ => -1,
                };
                if (profile < 0) break;
                (par.CodecType, par.CodecId, par.Profile) = (MediaType.Subtitle, CodecId.Arib_caption, profile);
                ParametersChanged(st);
                sti.RequestProbe = 0;
                st.NeedParsing = ParseMode.None;
                break;
            }
            case 0xb0: return ParseDolbyVision(st, d, prg);
        }
        return true;
    }

    /// <summary>stream_identifier of each stream (component tag).</summary>
    private readonly Dictionary<int, int> _identifiers = [];

    /// <summary>Teletext (5 bytes per entry) and DVB subtitle (8 bytes per entry) descriptors.</summary>
    private static bool ParseSubtitleLanguages(MediaStream st, ReadOnlySpan<byte> d, int entry)
    {
        if (d.Length % entry != 0) return false;
        int count = d.Length / entry, extra = entry - 3;
        if (count == 0) return true;
        if (st.Par.ExtraData.Length == 0) st.Par.ExtraData = new byte[count * extra];
        else if (st.Par.ExtraData.Length < count * extra) return false;
        var data = st.Par.ExtraData.AsSpan();
        Span<byte> language = stackalloc byte[256];
        for (int i = 0; i < count; i++)
        {
            var e = d.Slice(i * entry, entry);
            e[..3].CopyTo(language[(i * 4)..]);
            language[i * 4 + 3] = (byte)',';
            if (entry == 5) e[3..].CopyTo(data[(i * 2)..]);
            else
            {
                if (e[3] is >= 0x20 and <= 0x25) st.Disposition |= Disposition.HearingImpaired;
                e[4..].CopyTo(data[(i * 5)..]); // composition and ancillary page id
                data[i * 5 + 4] = e[3];         // subtitling type
            }
        }
        Meta.Set(st.Metadata, "language", Language(language[..(count * 4 - 1)]) ?? "");
        ParametersChanged(st);
        return true;
    }

    private static ReadOnlySpan<byte> OpusCoupled => [1, 0, 1, 1, 2, 2, 2, 3, 3];
    private static ReadOnlySpan<byte> OpusStreams => [1, 1, 1, 2, 2, 3, 4, 4, 5];
    private static readonly byte[][] s_opusMap = [[0], [0, 1], [0, 2, 1], [0, 1, 2, 3], [0, 4, 1, 2, 3], [0, 4, 1, 2, 3, 5], [0, 4, 1, 2, 3, 5, 6], [0, 6, 1, 2, 3, 4, 5, 7]];

    private static bool ParseDvbExtension(MediaStream st, ReadOnlySpan<byte> d, TsProgram? prg)
    {
        if (d.IsEmpty) return false;
        var par = st.Par;
        if (par.CodecId == CodecId.Opus && d[0] == 0x80)
        {   // user defined (provisional Opus)
            if (par.ExtraData.Length > 0) return true;
            var x = new byte[30];
            "OpusHead\u0001"u8.CopyTo(x);
            par.ExtraData = x;
            if (d.Length < 2) return false;
            int code = d[1];
            if (code <= 8)
            {
                int channels = code != 0 ? code : 2;
                x[9] = (byte)channels;
                BinaryPrimitives.WriteInt32LittleEndian(x.AsSpan(12), 48000);
                x[18] = (byte)(code == 0 ? 255 : channels > 2 ? 1 : 0); // 255: dual mono
                x[19] = OpusStreams[code];
                x[20] = OpusCoupled[code];
                s_opusMap[channels - 1].CopyTo(x, 21);
                par.ExtraData = x[..(x[18] != 0 ? 21 + channels : 19)];
            }
            st.NeedParsing = ParseMode.Full;
            ParametersChanged(st);
        }
        else if (d[0] == 0x06)
        {   // supplementary audio
            int flags = d.Length > 1 ? d[1] : -1;
            if ((flags & 0x80) == 0) st.Disposition |= Disposition.Dependent;
            st.Disposition |= (flags >> 2 & 0x1f) switch
            {
                1 => Disposition.VisualImpaired | Disposition.Descriptions,
                2 => Disposition.HearingImpaired,
                3 => Disposition.VisualImpaired,
                _ => Disposition.None,
            };
            if ((flags & 1) != 0)
            {
                if (d.Length < 4) return false;
                // always overrides the language of an ISO 639 descriptor
                if (d.Length >= 5 && Language(d.Slice(2, 3)) is { } text) Meta.Set(st.Metadata, "language", text);
            }
        }
        else if (d[0] == 0x15) (par.CodecId, par.CodecType) = (CodecId.Ac4, MediaType.Audio);
        return true;
    }

    /// <summary>parse_mpeg2_extension_descriptor.</summary>
    private static bool ParseMpegExtension(MediaStream st, ReadOnlySpan<byte> d, TsProgram? prg)
    {
        if (d.IsEmpty) return true;
        if (d[0] == 0x14) return ParseJpegXs(st.Par, d[1..]);
        if (d[0] == 0x17 && prg is not null) // LCEVC video: the enhancement stream of a group
        {
            if (st.Par.CodecId != CodecId.Lcevc || prg.Group(StreamGroupType.Lcevc, d.Length > 1 ? d[1] : -1) is not { } g) return false;
            int i = g.Streams.FindIndex(static s => s.Par.CodecId == CodecId.Lcevc);
            if (i >= 0) g.Streams[i] = st;
            else if (g.Streams.Count == MaxStreams) return false;
            else g.Streams.Add(st);
        }
        else if (d[0] == 0x18 && prg is not null) // LCEVC linkage: the groups for which this is a base stream
        {
            if (st.Par.CodecId == CodecId.Lcevc) return false;
            for (int i = 0, n = d.Length > 1 ? d[1] : 0; i < n; i++)
            {
                if (prg.Group(StreamGroupType.Lcevc, i + 2 < d.Length ? d[i + 2] : -1) is not { } g) return false;
                if (g.Streams.Contains(st)) continue;
                if (g.Streams.Count == MaxStreams) return false;
                g.Streams.Add(st);
            }
        }
        return true;
    }

    /// <summary>JPEG XS video descriptor.</summary>
    private static bool ParseJpegXs(CodecParameters par, ReadOnlySpan<byte> d)
    {
        if (d.Length < 29 || d[0] != 0) return false;
        uint rate = BinaryPrimitives.ReadUInt32BigEndian(d[9..]);
        int mode = (int)(rate >> 30);
        if (mode == 3) return false;
        par.FieldOrder = mode == 0 ? FieldOrder.Progressive : mode == 1 ? FieldOrder.TT : FieldOrder.BB;
        par.Width = BinaryPrimitives.ReadUInt16BigEndian(d[1..]);
        par.Height = BinaryPrimitives.ReadUInt16BigEndian(d[3..]) * (mode == 0 ? 1 : 2);
        if (rate != 0)
        {
            int num = (int)(rate & 0xffff), den = (int)(rate >> 24 & 63);
            if (den is not (1 or 2)) return false;
            par.FrameRate = den == 2 ? new(num * 1000, 1001) : new(num, 1);
        }
        int format = d[14] & 15; // the low byte of schar
        if (format < 2) par.PixelFormat = format == 0 ? PixelFormat.Yuv422p10le : PixelFormat.Yuv444p10le;
        (par.ColorPrimaries, par.ColorTransfer, par.ColorSpace) = (d[24], d[25], d[26]);
        par.ColorRange = (d[27] & 0x80) != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
        return true;
    }

    /// <summary>Dolby Vision configuration; the side data is the nine byte AVDOVIDecoderConfigurationRecord.</summary>
    private static bool ParseDolbyVision(MediaStream st, ReadOnlySpan<byte> d, TsProgram? prg)
    {
        if (d.Length < 4) return false;
        int v = d[2] << 8 | d[3];
        int p = (v & 1) == 0 && d.Length >= 6 ? 6 : 4;
        int last = p < d.Length ? d[p] : 0;
        byte[] conf = [d[0], d[1], (byte)(v >> 9 & 0x7f), (byte)(v >> 3 & 0x3f), (byte)(v >> 2 & 1), (byte)(v >> 1 & 1), (byte)(v & 1), (byte)(last >> 4), (byte)(last >> 2 & 3)];
        st.Par.SideData.RemoveAll(static s => s.Type == PacketSideDataType.DoviConf);
        st.Par.SideData.Add(new SideData(PacketSideDataType.DoviConf, conf));
        if (prg is null || conf is not [_, _, 7, _, _, not 0, 0, ..] || d.Length < 6) return true;
        // the enhancement layer names its base layer, which may follow later in the table
        var group = prg.Groups.Find(g => g.Type == StreamGroupType.DolbyVision && g.Streams.Count > 0 && g.Streams[0] == st);
        if (group is null)
        {
            if (prg.Groups.Count == MaxStreams) return false;
            prg.Groups.Add(group = new TsGroup(StreamGroupType.DolbyVision, st.Id) { Streams = { st } });
        }
        group.DependencyPid = (d[4] << 8 | d[5]) >> 3;
        return true;
    }
}
