// Port of libavformat/mpegtsenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

/// <summary>
/// MPEG-2 transport stream muxer ("mpegts"), including m2ts and constant rate output. H.264/HEVC/VVC input must be in Annex B format.
/// </summary>
internal sealed partial class MpegTsMuxer : Muxer
{
    public override bool NoDimensions => true;
    private const int PacketSize = 188, PcrTimeBase = 27_000_000, ClockDivisor = 300, FirstPid = 0x20, LastPid = 0x1FFA, NullPid = 0x1FFF;
    private const byte SyncByte = 0x47, Stuffing = 0xFF;
    private const long NoPts = FFConst.NoPts;

    [Flags]
    private enum TsFlags { None = 0, ResendHeaders = 1, Latm = 2, PatPmtAtFrames = 4, SystemB = 8, Discontinuity = 16, Nit = 32, OmitRai = 64 }
    /// <summary>PES_packet_length includes three fixed bytes and up to ten PTS/DTS bytes.</summary>
    private const int MaxDraPayload = 0xFFFF - 3 - 10;

    /// <summary>MpegTSSection.</summary>
    private sealed class Section(int pid, bool discontinuity)
    {
        public readonly int Pid = pid;
        public int Cc = 15;
        public bool Discontinuity = discontinuity;
    }

    /// <summary>MpegTSWriteStream.</summary>
    private sealed class TsStream(MediaStream st)
    {
        public readonly MediaStream St = st;
        public readonly CodecId Codec = st.Par.CodecId;
        public readonly MediaType Type = st.Par.CodecType;
        public int Pid, Cc = 15, PayloadSize, QueuedSamples, PendingTrim;
        public bool Discontinuity, TimestampChecked, PrevKey, PayloadKey, HasPackets;
        public long PayloadPts = NoPts, PayloadDts = NoPts, PcrPeriod, LastPcr;
        public byte[] Payload = [];
        public AdtsHeader? Adts;
        public Aac.LatmPacker? Latm;
        public byte[]? Ac3Descriptor;
        /// <summary>DRA audio descriptor from the current core header, or -1 until known.</summary>
        public int DraConfig = -1;
        public readonly List<StreamGroup> Groups = []; // of type LCEVC
    }

    /// <summary>MpegTSService: a program, or everything if the caller defined none.</summary>
    private sealed class Service(int id, MediaProgram? program, Section pmt, byte[] provider, byte[] name, int version)
    {
        public readonly int Id = id;
        public readonly MediaProgram? Program = program;
        public readonly Section Pmt = pmt;
        public readonly byte[] Provider = provider, Name = name;
        public int PcrPid = NullPid, Version = version;
        public bool Dirty;

        public bool Has(TsStream s) => Program is null || Program.StreamIndexes.Contains(s.St.Index);
    }

    private TsStream[] _streams = [];
    private Service[] _services = [];
    private Section _pat = null!, _sdt = null!, _nit = null!;
    private byte[] _networkName = [], _scratch = [];
    private int _tsId, _networkId, _serviceType, _tablesVersion, _muxRate, _pcrPid = -1, _pcrPeriodMs;
    private bool _m2ts, _copyTs, _omitVideoLength, _firstDtsChecked;
    private TsFlags _flags;
    private long _patPeriod, _sdtPeriod, _nitPeriod, _lastPat = NoPts, _lastSdt = NoPts, _lastNit = NoPts;
    private long _firstPcr, _nextPcr, _totalSize, _delay, _pcrStreamPeriod, _pcrStreamLast;

    /// <summary>Timestamps below zero are moved up by the caller (AVFMT_TS_NEGATIVE is not set in C).</summary>
    public override bool TsNegative => false;

    private bool Bool(string name, bool def) => Options.TryGetValue(name, out var s) ? s is "1" or "true" or "yes" or "on" or "enable" : def;

    private int Range(string name, int def, int min, int max) => Options.GetInt(name, def) is var v && v >= min && v <= max ? v
        : throw SharpFFException.OutOfRange($"Value {v} for parameter '{name}' out of range [{min} - {max}]");

    private long Period(string name, double def)
    {
        double seconds = Options.TryGetValue(name, out var s) ? double.Parse(s, CultureInfo.InvariantCulture) : def;
        return MathUtil.Rescale((long)Math.Round(seconds * 1e6), PcrTimeBase, 1_000_000);
    }

    private static TsFlags ParseFlags(string s)
    {
        if (int.TryParse(s, out int n)) return (TsFlags)n;
        var flags = TsFlags.None;
        foreach (var f in s.Split('+', StringSplitOptions.RemoveEmptyEntries))
            flags |= f switch
            {
                "resend_headers" => TsFlags.ResendHeaders, "latm" => TsFlags.Latm, "pat_pmt_at_frames" => TsFlags.PatPmtAtFrames, "system_b" => TsFlags.SystemB,
                "initial_discontinuity" => TsFlags.Discontinuity, "nit" => TsFlags.Nit, "omit_rai" => TsFlags.OmitRai,
                _ => throw SharpFFException.InvalidArgument($"unknown mpegts flag '{f}'"),
            };
        return flags;
    }

    private static int ParseServiceType(string s) => s switch
    {
        "digital_tv" => 1, "digital_radio" => 2, "teletext" => 3, "advanced_codec_digital_radio" => 0x0A, "mpeg2_digital_hdtv" => 0x11,
        "advanced_codec_digital_sdtv" => 0x16, "advanced_codec_digital_hdtv" => 0x19, "hevc_digital_hdtv" => 0x1F,
        _ => int.TryParse(s, out int n) && n is >= 1 and <= 0xFF ? n : throw SharpFFException.InvalidArgument($"unknown service type '{s}'"),
    };

    /// <summary>mpegts_init.</summary>
    public override void WriteHeader()
    {
        _m2ts = Options.TryGetValue("mpegts_m2ts_mode", out var m) && m is not ("-1" or "auto") ? Bool("mpegts_m2ts_mode", false)
            : Path.GetExtension(Url).Equals(".m2ts", StringComparison.OrdinalIgnoreCase);
        _tsId = Range("mpegts_transport_stream_id", 1, 1, 0xFFFF);
        _networkId = Range("mpegts_original_network_id", 0xFF01, 1, 0xFFFF);
        int serviceId = Range("mpegts_service_id", 1, 1, 0xFFFF);
        _serviceType = ParseServiceType(Options.GetValueOrDefault("mpegts_service_type", "1"));
        int pmtPid = _m2ts ? 0x100 : Range("mpegts_pmt_start_pid", 0x1000, FirstPid, LastPid), startPid = Range("mpegts_start_pid", 0x100, FirstPid, LastPid);
        _tablesVersion = Range("tables_version", 0, 0, 31);
        _muxRate = Range("muxrate", 1, 0, int.MaxValue);
        _pcrPid = Range("mpegts_pcr_pid", -1, -1, LastPid);
        _pcrPeriodMs = Range("pcr_period", -1, -1, int.MaxValue);
        if (_pcrPid != -1 && _pcrPid < FirstPid) throw SharpFFException.InvalidArgument($"Invalid PCR PID {_pcrPid}");
        _copyTs = Options.TryGetValue("mpegts_copyts", out var c) && c != "-1" && Bool("mpegts_copyts", false);
        _omitVideoLength = Bool("omit_video_pes_length", true);
        _flags = ParseFlags(Options.GetValueOrDefault("mpegts_flags", "0"));
        (_patPeriod, _sdtPeriod, _nitPeriod) = (Period("pat_period", 0.1), Period("sdt_period", 0.5), Period("nit_period", 0.5));
        int payload = (int)Math.Min((Range("pes_payload_size", 15 * 184 + 170, 0, int.MaxValue) + 14L + 183) / 184 * 184 - 14, Array.MaxLength);
        int maxDelay = Math.Max(Options.GetInt("max_delay", 0), 0);
        _delay = MathUtil.Rescale(maxDelay, 90000, 1_000_000);

        bool discontinuity = (_flags & TsFlags.Discontinuity) != 0;
        (_pat, _nit, _sdt) = (new(0, discontinuity), new(0x10, discontinuity), new(0x11, discontinuity));
        if (_m2ts && Programs.Count > 1) throw SharpFFException.InvalidArgument("Only one program is allowed in m2ts mode!");
        _networkName = EncodeString(Metadata.GetValueOrDefault("service_provider", "FFmpeg"));
        _services = new Service[Math.Max(Programs.Count, 1)];
        int left = SectionLength - 3;
        for (int i = 0; i < _services.Length; i++)
        {
            var program = Programs.Count > 0 ? Programs[i] : null;
            var meta = program?.Metadata ?? Metadata;
            byte[] provider = EncodeString(meta.GetValueOrDefault("service_provider", "FFmpeg"));
            byte[] name = EncodeString(meta.GetValueOrDefault("service_name") ?? meta.GetValueOrDefault("title") ?? $"Service{i + 1:00}");
            left -= 10 + provider[0] + name[0];
            if (left < 0) throw SharpFFException.InvalidArgument("Too long service or provider name");
            _services[i] = new(program?.Id ?? serviceId, program, new(pmtPid + i, discontinuity), provider, name, _tablesVersion);
        }

        int video = 0x1011, audio = 0x1100, pgs = 0x1200, text = 0x1800;
        _streams = new TsStream[Streams.Count];
        for (int i = 0; i < _streams.Length; i++)
        {
            var st = Streams[i];
            var par = st.Par;
            var ts = _streams[i] = new(st) { Discontinuity = discontinuity };
            if (ts.Codec == CodecId.Dra && _m2ts) throw SharpFFException.InvalidArgument("DRA is unsupported in Blu-ray mode");
            st.SetTimeBase(1, 90000, 33);
            if (ts.Type == MediaType.Audio) ts.Payload = new byte[ts.Codec == CodecId.Dra ? Math.Min(payload, MaxDraPayload) : payload];
            if (st.Id >= 16) ts.Pid = st.Id;
            else if (!_m2ts) ts.Pid = startPid + i;
            else
            {
                ts.Pid = ts.Type switch
                {
                    MediaType.Video => video++,
                    MediaType.Audio => audio++,
                    MediaType.Subtitle when ts.Codec == CodecId.Hdmv_pgs_subtitle => pgs++,
                    MediaType.Subtitle when ts.Codec == CodecId.Hdmv_text_subtitle => text++,
                    _ => 0,
                };
                if (video > 0x1012 || audio > 0x1120 || pgs > 0x1220 || text > 0x1801 || ts.Pid < 16)
                    throw SharpFFException.InvalidArgument($"Cannot automatically assign PID for stream {i}");
            }
            if (ts.Pid >= NullPid) throw SharpFFException.InvalidArgument($"Invalid stream id {ts.Pid}, must be less than 8191");
            foreach (var s in _services)
                if (s.Pmt.Pid > LastPid) throw SharpFFException.InvalidArgument($"Invalid PMT PID {s.Pmt.Pid}, must be less than {LastPid + 1}");
                else if (ts.Pid == s.Pmt.Pid) throw SharpFFException.InvalidArgument($"PID {ts.Pid} cannot be both elementary and PMT PID");
            for (int j = 0; j < i; j++) if (_streams[j].Pid == ts.Pid) throw SharpFFException.InvalidArgument($"Duplicate stream id {ts.Pid}");
            if (ts.Codec == CodecId.Aac && par.ExtraData.Length > 0)
            {
                if ((_flags & TsFlags.Latm) != 0) ts.Latm = new(par.Clone());
                else ts.Adts = new(par.ExtraData);
            }
            if (ts.Codec == CodecId.Opus && par.SampleRate > 0) ts.PendingTrim = (int)((long)par.InitialPadding * 48000 / par.SampleRate);
        }
        foreach (var g in StreamGroups)
        {
            if (g.Type != StreamGroupType.Lcevc) continue;
            if (g.StreamIndexes.Count != 2) throw SharpFFException.InvalidArgument($"LCEVC Stream Group #{g.Id} needs exactly two streams");
            foreach (int i in g.StreamIndexes) _streams[i].Groups.Add(g);
        }
        if (!_copyTs) _firstPcr = MathUtil.Rescale(maxDelay, PcrTimeBase, 1_000_000);
        foreach (var s in _services) SelectPcrStream(s);
    }

    /// <summary>select_pcr_streams.</summary>
    private void SelectPcrStream(Service service)
    {
        if (_pcrPid >= FirstPid)
        {
            service.PcrPid = _pcrPid;
            _pcrStreamPeriod = MathUtil.Rescale(_pcrPeriodMs == -1 ? 20 : _pcrPeriodMs, PcrTimeBase, 1000);
            _pcrStreamLast = _firstPcr - _pcrStreamPeriod;
            return;
        }
        var streams = service.Program is { } program ? Array.ConvertAll<int, TsStream>([.. program.StreamIndexes], i => _streams[i]) : _streams;
        var ts = Array.Find(streams, static s => s.Type == MediaType.Video) ?? streams.FirstOrDefault();
        if (ts is null) return;
        service.PcrPid = ts.Pid;
        if (_muxRate > 1 || _pcrPeriodMs >= 0) ts.PcrPeriod = MathUtil.Rescale(_pcrPeriodMs == -1 ? 20 : _pcrPeriodMs, PcrTimeBase, 1000);
        else
        {
            // for a variable rate, the highest multiple of the frame duration below 100 ms
            long period = 0;
            if (ts.Type == MediaType.Audio)
            {
                int size = Codec.Pcm.AudioUtil.FrameDuration(ts.St.Par, 0);
                if (size == 0) size = 512;
                if (ts.St.Par.SampleRate > 0) period = MathUtil.RescaleRnd(size, PcrTimeBase, ts.St.Par.SampleRate, Rounding.Up);
            }
            else if (ts.St.AvgFrameRate is { Num: > 0, Den: > 0 } rate) period = MathUtil.RescaleRnd(rate.Den, PcrTimeBase, rate.Num, Rounding.Up);
            ts.PcrPeriod = period is > 0 and <= PcrTimeBase / 10 ? period * (PcrTimeBase / 10 / period) : 1;
        }
        ts.LastPcr = _firstPcr - ts.PcrPeriod;
    }

    private long GetPcr() => MathUtil.Rescale(_totalSize + 11, 8L * PcrTimeBase, _muxRate) + _firstPcr;

    private void WriteTsPacket(ReadOnlySpan<byte> packet)
    {
        if (_m2ts) IO.WriteU32BE((uint)(GetPcr() % 0x3FFFFFFF));
        IO.Write(packet);
        _totalSize += PacketSize;
    }

    /// <summary>retransmit_si_info.</summary>
    private void WriteTables(bool forcePat, bool forceSdt, bool forceNit, long pcr)
    {
        if (Due(ref _lastSdt, _sdtPeriod, forceSdt, pcr)) WriteSdt();
        if (Due(ref _lastPat, _patPeriod, forcePat, pcr))
        {
            WritePat();
            foreach (var s in _services) WritePmt(s);
        }
        if (Due(ref _lastNit, _nitPeriod, forceNit, pcr) && (_flags & TsFlags.Nit) != 0) WriteNit();

        static bool Due(ref long last, long period, bool force, long pcr)
        {
            if (!force && (pcr == NoPts || last != NoPts && pcr - last < period)) return false;
            if (pcr != NoPts) last = Math.Max(pcr, last);
            return true;
        }
    }

    private static void PutPcr(Span<byte> q, long pcr)
    {
        long low = pcr % ClockDivisor, high = pcr / ClockDivisor;
        BinaryPrimitives.WriteUInt32BigEndian(q, (uint)(high >> 1));
        q[4] = (byte)(high << 7 | low >> 8 | 0x7E);
        q[5] = (byte)low;
    }

    private void InsertNullPacket()
    {
        Span<byte> buf = stackalloc byte[PacketSize];
        buf.Fill(Stuffing);
        BinaryPrimitives.WriteUInt32BigEndian(buf, SyncByte << 24 | NullPid << 8 | 0x10);
        WriteTsPacket(buf);
    }

    private void InsertPcrOnly(int pid, int cc, bool discontinuity)
    {
        Span<byte> buf = stackalloc byte[PacketSize];
        buf.Fill(Stuffing);
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)(SyncByte << 24 | (pid & NullPid) << 8 | 0x20 | cc & 15));
        buf[4] = PacketSize - 5;
        buf[5] = (byte)(discontinuity ? 0x90 : 0x10);
        PutPcr(buf[6..], GetPcr());
        WriteTsPacket(buf);
    }

    private void InsertPcrOnly(TsStream ts)
    {
        InsertPcrOnly(ts.Pid, ts.Cc, ts.Discontinuity);
        ts.Discontinuity = false;
    }

    private void InsertDedicatedPcr(long pcr)
    {
        _pcrStreamLast = Math.Max(pcr - _pcrStreamPeriod, _pcrStreamLast + _pcrStreamPeriod);
        InsertPcrOnly(_pcrPid, 0, false);
    }

    private static void PutPts(Span<byte> q, int fourBits, long pts)
    {
        q[0] = (byte)(fourBits << 4 | (int)(pts >> 30 & 7) << 1 | 1);
        BinaryPrimitives.WriteUInt16BigEndian(q[1..], (ushort)((pts >> 15 & 0x7FFF) << 1 | 1));
        BinaryPrimitives.WriteUInt16BigEndian(q[3..], (ushort)((pts & 0x7FFF) << 1 | 1));
    }

    private static void SetAdaptationFlag(Span<byte> pkt, int flag)
    {
        if ((pkt[3] & 0x20) == 0)
        {
            pkt[3] |= 0x20;
            pkt[4] = 1;
            pkt[5] = 0;
        }
        pkt[5] |= (byte)flag;
    }

    private static int PayloadStart(ReadOnlySpan<byte> pkt) => (pkt[3] & 0x20) != 0 ? 5 + pkt[4] : 4;

    /// <summary>get_pes_stream_id.</summary>
    private int PesStreamId(TsStream ts, int streamId, out bool async)
    {
        async = false;
        switch (ts.Type)
        {
            case MediaType.Video: return ts.Codec == CodecId.Dirac ? 0xFD : 0xE0;
            case MediaType.Audio when ts.Codec is CodecId.Mp2 or CodecId.Mp3 or CodecId.Aac: return 0xC0;
            case MediaType.Audio when ts.Codec == CodecId.Ac3 && _m2ts: return 0xFD;
            case MediaType.Data when ts.Codec != CodecId.Timed_id3:
                async = ts.Codec == CodecId.Klv && streamId == 0xBD;
                return streamId != -1 ? streamId : 0xFC;
            default: return 0xBD;
        }
    }

    /// <summary>Constant rate output: schedules PCRs and null packets. True when a packet was inserted instead of payload.</summary>
    private bool KeepRate(TsStream ts, long dts, ref long pcr, ref bool writePcr)
    {
        pcr = GetPcr();
        if (_pcrPid >= FirstPid)
        {
            if (pcr - _pcrStreamLast >= _pcrStreamPeriod)
            {
                InsertDedicatedPcr(pcr);
                pcr = GetPcr();
            }
            _nextPcr = _pcrStreamLast + _pcrStreamPeriod;
        }
        else if (pcr >= _nextPcr)
        {
            long next = long.MaxValue;
            int index = ts.St.Index, n = _streams.Length;
            for (int i = 0; i < n; i++)
            {
                // the current stream comes last: its PCR can go into the payload packet
                var s = _streams[i < index ? i : i + 1 == n ? index : i + 1];
                if (s.PcrPeriod == 0) continue;
                if (pcr - s.LastPcr >= s.PcrPeriod)
                {
                    s.LastPcr = Math.Max(pcr - s.PcrPeriod, s.LastPcr + s.PcrPeriod);
                    if (s != ts)
                    {
                        InsertPcrOnly(s);
                        pcr = GetPcr();
                    }
                    else writePcr = true;
                }
                next = Math.Min(next, s.LastPcr + s.PcrPeriod);
            }
            _nextPcr = next;
        }
        if (dts == NoPts || dts - pcr / ClockDivisor <= _delay) return false;
        if (_pcrPid >= FirstPid && GetPcr() is var cur && cur - _pcrStreamLast >= _pcrStreamPeriod) InsertDedicatedPcr(cur);
        else if (_pcrPid < FirstPid && writePcr) InsertPcrOnly(ts);
        else InsertNullPacket();
        return true;
    }

    /// <summary>mpegts_write_pes: one PES packet, split into transport packets; the last one is filled with adaptation field stuffing.</summary>
    private void WritePes(TsStream ts, ReadOnlySpan<byte> payload, long pts, long dts, bool key, int streamId)
    {
        Span<byte> buf = stackalloc byte[PacketSize];
        bool video = ts.Type == MediaType.Video, dvbSub = ts.Codec == CodecId.Dvb_subtitle, teletext = ts.Codec == CodecId.Dvb_teletext;
        bool forcePat = video && (key && !ts.PrevKey || (_flags & TsFlags.PatPmtAtFrames) != 0), force = false, start = true;
        int left = payload.Length;
        if (left > 0 && (_flags & TsFlags.ResendHeaders) != 0)
        {
            forcePat = force = true;
            _flags &= ~TsFlags.ResendHeaders;
        }
        while (left > 0)
        {
            long pcr = _muxRate > 1 ? GetPcr() : dts != NoPts ? (dts - _delay) * ClockDivisor : NoPts;
            WriteTables(forcePat, force, force, pcr);
            forcePat = force = false;

            bool writePcr = false;
            if (_muxRate > 1)
            {
                if (KeepRate(ts, dts, ref pcr, ref writePcr)) continue;
            }
            else if (_pcrPid >= FirstPid && pcr != NoPts)
            {
                if (start && pcr - _pcrStreamLast >= _pcrStreamPeriod) InsertDedicatedPcr(pcr);
            }
            else if (ts.PcrPeriod != 0 && pcr != NoPts && start && pcr - ts.LastPcr >= ts.PcrPeriod)
            {
                ts.LastPcr = Math.Max(pcr - ts.PcrPeriod, ts.LastPcr + ts.PcrPeriod);
                writePcr = true;
            }

            buf[0] = SyncByte;
            buf[1] = (byte)(ts.Pid >> 8 | (_m2ts && ts.Codec == CodecId.Ac3 ? 0x20 : 0) | (start ? 0x40 : 0));
            buf[2] = (byte)ts.Pid;
            ts.Cc = ts.Cc + 1 & 15;
            buf[3] = (byte)(0x10 | ts.Cc);
            if (ts.Discontinuity)
            {
                SetAdaptationFlag(buf, 0x80);
                ts.Discontinuity = false;
            }
            if ((_flags & TsFlags.OmitRai) == 0 && key && start && pts != NoPts && !teletext)
            {
                if (ts.PcrPeriod != 0 && _pcrPid < FirstPid) writePcr = true;
                SetAdaptationFlag(buf, 0x40);
            }
            if (writePcr)
            {
                SetAdaptationFlag(buf, 0x10);
                if (dts != NoPts && dts < pcr / ClockDivisor) Log.Warn("dts < pcr, TS is invalid");
                PutPcr(buf[PayloadStart(buf)..], pcr);
                buf[4] += 6;
            }
            int q = PayloadStart(buf);
            if (start)
            {
                q = PutPesHeader(ts, buf, q, ref left, ref pts, ref dts, ref streamId);
                start = false;
            }
            int len = Math.Min(PacketSize - q, left), stuffing = PacketSize - q - len;
            if (stuffing > 0)
            {
                if ((buf[3] & 0x20) != 0)
                {
                    int af = buf[4] + 5;
                    buf[af..q].CopyTo(buf[(af + stuffing)..]);
                    buf[4] += (byte)stuffing;
                    buf.Slice(af, stuffing).Fill(Stuffing);
                }
                else
                {
                    buf[4..q].CopyTo(buf[(4 + stuffing)..]);
                    buf[3] |= 0x20;
                    buf[4] = (byte)(stuffing - 1);
                    if (stuffing >= 2)
                    {
                        buf[5] = 0;
                        buf.Slice(6, stuffing - 2).Fill(Stuffing);
                    }
                }
            }
            int take = len;
            if (dvbSub && left == len)
            {
                take--;
                buf[PacketSize - 1] = 0xFF; // end_of_PES_data_field_marker
            }
            payload[..take].CopyTo(buf[(PacketSize - len)..]);
            payload = payload[take..];
            left -= len;
            WriteTsPacket(buf);
        }
        ts.PrevKey = key;
    }

    private int PutPesHeader(TsStream ts, Span<byte> buf, int q, ref int left, ref long pts, ref long dts, ref int streamId)
    {
        streamId = PesStreamId(ts, streamId, out bool async);
        if (async) pts = dts = NoPts;
        BinaryPrimitives.WriteUInt32BigEndian(buf[q..], 0x100u | (uint)streamId);
        q += 4;
        if (streamId is 0xBC or 0xBE or 0xBF or 0xF0 or 0xF1 or 0xFF or 0xF2 or 0xF8)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buf[q..], (ushort)left);
            return q + 2;
        }
        bool hasPts = pts != NoPts, hasDts = hasPts && dts != NoPts && dts != pts;
        bool dirac = ts.Codec == CodecId.Dirac && ts.Type == MediaType.Video, blurayAc3 = _m2ts && ts.Codec == CodecId.Ac3 && ts.Type == MediaType.Audio;
        bool dvbSub = ts.Codec == CodecId.Dvb_subtitle;
        int flags = (hasPts ? 0x80 : 0) | (hasDts ? 0x40 : 0) | (dirac || blurayAc3 ? 1 : 0);
        int headerLen = (hasPts ? 5 : 0) + (hasDts ? 5 : 0) + (dirac || blurayAc3 ? 3 : 0), pad = 0;
        if (ts.Codec == CodecId.Dvb_teletext)
        {
            pad = 0x24 - headerLen;
            headerLen = 0x24;
        }
        int len = left + headerLen + 3;
        if (dvbSub)
        {
            len += 3;
            left++;
        }
        if (len > 0xFFFF || _omitVideoLength && ts.Type == MediaType.Video) len = 0;
        BinaryPrimitives.WriteUInt16BigEndian(buf[q..], (ushort)len);
        buf[q + 2] = (byte)(ts.Type is MediaType.Subtitle or MediaType.Data ? 0x84 : 0x80);
        buf[q + 3] = (byte)flags;
        buf[q + 4] = (byte)headerLen;
        q += 5;
        if (hasPts)
        {
            PutPts(buf[q..], flags >> 6, pts);
            q += 5;
        }
        if (hasDts)
        {
            PutPts(buf[q..], 1, dts);
            q += 5;
        }
        if (dirac || blurayAc3)
        {
            // PES_extension_flag_2, marker + length, stream id extension
            buf[q++] = 0x01;
            buf[q++] = 0x81;
            buf[q++] = (byte)(dirac ? 0x60 : 0x71);
        }
        if (dvbSub)
        {
            buf[q++] = 0x20;
            buf[q++] = 0x00;
        }
        buf.Slice(q, pad).Fill(Stuffing);
        return q + pad;
    }

    private void FlushAudio(TsStream ts, int streamId)
    {
        if (ts.PayloadSize == 0) return;
        WritePes(ts, ts.Payload.AsSpan(0, ts.PayloadSize), ts.PayloadPts, ts.PayloadDts, ts.PayloadKey, streamId);
        ts.PayloadSize = ts.QueuedSamples = 0;
    }

    /// <summary>mpegts_write_packet_internal.</summary>
    public override void WritePacket(Packet pkt)
    {
        var ts = _streams[pkt.StreamIndex];
        long dts = pkt.Dts, pts = pkt.Pts;
        bool key = (pkt.Flags & PacketFlags.Key) != 0;
        int streamId = pkt.GetSideData(PacketSideDataType.MpegtsStreamId) is { Length: > 0 } id ? id[0] : -1;
        if (!_firstDtsChecked && dts != NoPts)
        {
            _firstPcr += dts * ClockDivisor;
            _firstDtsChecked = true;
        }
        if (!_copyTs)
        {
            if (pts != NoPts) pts += _delay * 2;
            if (dts != NoPts) dts += _delay * 2;
        }
        if (!ts.TimestampChecked && (pts == NoPts || dts == NoPts)) throw SharpFFException.InvalidData("first pts and dts value must be set");
        ts.TimestampChecked = true;

        int samples = 0;
        ReadOnlySpan<byte> buf = pkt.Data;
        switch (ts.Codec)
        {
            case CodecId.H264: buf = PrepareH264(ts, buf, key); break;
            case CodecId.Hevc: buf = PrepareHevc(ts, buf, key); break;
            case CodecId.Vvc: buf = PrepareVvc(ts, buf, key); break;
            case CodecId.Aac:
                if (buf.Length < 2) throw SharpFFException.InvalidData("AAC packet too short");
                if ((BinaryPrimitives.ReadUInt16BigEndian(buf) & 0xFFF0) != 0xFFF0)
                {
                    if (ts.Latm is not null) buf = ts.Latm.Pack(pkt);
                    else if (ts.Adts is null) Log.Error("AAC bitstream not in ADTS format and extradata missing");
                    else
                    {
                        var dst = Scratch(ts.Adts.MaxSize + buf.Length);
                        int n = ts.Adts.Write(dst, buf.Length);
                        buf.CopyTo(dst[n..]);
                        buf = dst[..(n + buf.Length)];
                    }
                }
                break;
            case CodecId.Opus: buf = PrepareOpus(ts, pkt, out samples); break;
            case CodecId.Ac3 when ts.Ac3Descriptor is null: ts.Ac3Descriptor = ParseAc3(buf); break;
            case CodecId.Dra: UpdateDra(ts, buf); break;
            case CodecId.Pcm_bluray when _m2ts:
                WritePes(ts, buf, pts, dts, key, streamId);
                return;
        }
        ts.HasPackets = true;

        if (ts.PayloadSize > 0 && (buf.Length > ts.Payload.Length - ts.PayloadSize || dts != NoPts && ts.PayloadDts != NoPts && dts - ts.PayloadDts >= _delay / 2
            || ts.QueuedSamples + samples >= 5760)) FlushAudio(ts, streamId);
        if (ts.Type != MediaType.Audio || buf.Length > ts.Payload.Length)
        {
            // only the PES that starts the frame carries its timestamp; dts stays for the PCR of the others
            for (; ts.Codec == CodecId.Dra && buf.Length > MaxDraPayload; buf = buf[MaxDraPayload..], pts = NoPts, key = false)
                WritePes(ts, buf[..MaxDraPayload], pts, dts, key, streamId);
            WritePes(ts, buf, pts, dts, key, streamId);
            ts.QueuedSamples = 0;
            return;
        }
        if (ts.PayloadSize == 0) (ts.PayloadPts, ts.PayloadDts, ts.PayloadKey) = (pts, dts, key);
        buf.CopyTo(ts.Payload.AsSpan(ts.PayloadSize));
        ts.PayloadSize += buf.Length;
        ts.QueuedSamples += samples;
    }

    /// <summary>The check of the core header and update_dra_config.</summary>
    private void UpdateDra(TsStream ts, ReadOnlySpan<byte> buf)
    {
        if (!Codec.Speech.DraParser.ReadHeader(buf, out var h) || h.CoreSize > buf.Length) throw SharpFFException.InvalidData($"Missing DRA core header on stream {ts.St.Index}");
        bool strict = FormatUtil.Strictness(Options) >= 1;
        if (h.Normal > 63 && !strict)
            throw SharpFFException.InvalidArgument($"DRA normal channel count {h.Normal} exceeds the broadcast PMT field; use -strict strict to signal the count per GB/T 22726-2008");
        // broadcast PMTs carry the count directly; GB/T 22726-2008 C.4 specifies the count minus one
        int config = h.RateIndex << 12 | h.Normal - (strict ? 1 : 0) << 6 | h.Lfe << 4;
        if (ts.DraConfig == config) return;
        // write all audio described by the old PMT before publishing the change
        FlushAudio(ts, -1);
        ts.DraConfig = config;
        if (_lastPat == NoPts) return;
        foreach (var s in _services)
        {
            if (!s.Has(ts)) continue;
            s.Dirty = true;
            _flags |= TsFlags.ResendHeaders;
        }
    }

    private Span<byte> Scratch(int size)
    {
        if (_scratch.Length < size) _scratch = new byte[Math.Max(size, _scratch.Length * 2)];
        return _scratch.AsSpan(0, size);
    }

    /// <summary>mpegts_write_flush.</summary>
    internal override void ResendHeaders() => _flags |= TsFlags.ResendHeaders;
    /// <summary>mpegts_flags is set to resend_headers, without the flags from the options.</summary>
    internal void OnlyResendHeaders() => _flags = TsFlags.ResendHeaders;
    internal override bool FlushPackets()
    {
        WriteTrailer();
        return true;
    }

    public override void WriteTrailer()
    {
        foreach (var ts in _streams) FlushAudio(ts, -1);
        if (_m2ts)
            for (long n = IO.Position / (PacketSize + 4) % 32; n < 32; n++) InsertNullPacket();
    }
}
