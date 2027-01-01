// Port of the MPEG transport stream demuxer of libavformat/mpegts.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

/// <summary>MPEG-2 transport streams with 188, 192 (M2TS/DVHS) or 204 byte (FEC) packets.</summary>
internal sealed partial class MpegTsDemuxer(bool raw = false) : Demuxer
{
    internal const int PacketSize = 188, DvhsPacketSize = 192, FecPacketSize = 204;
    private const int ProbeBuffer = 8192, ProbeMargin = 5, MaxPid = 8192, MaxSection = 4096, NullPid = 0x1fff;
    private const int SdtPid = 0x11, EitPid = 0x12;
    private const int ClockDivisor = 300;
    private const byte Sync = 0x47;

    private enum FilterType { Pes, Section, Pcr }
    private enum PesState { Header, PesHeader, PesHeaderFill, Payload, Skip }
    private enum Stop { Continue, Packet, Pmt }
    private enum Status { Ok, Again, End, NoStream }
    private bool _noStream;

    private delegate void SectionHandler(Filter f, ReadOnlySpan<byte> section);

    /// <summary>MpegTSFilter.</summary>
    private sealed class Filter(int pid, FilterType type)
    {
        public readonly int Pid = pid;
        public readonly FilterType Type = type;
        public int EsId = -1, LastCc = -1;
        public long LastPcr = -1;
        public bool Discard;
        // sections
        public byte[] Section = [];
        public int SectionIndex, SectionSize, LastVersion = -1, CrcValidity;
        public uint Crc, LastCrc;
        public bool EndReached;
        public SectionHandler? Handler;
        // PES
        public Pes? Pes;
    }

    /// <summary>PESContext.</summary>
    private sealed class Pes(int pid)
    {
        public readonly int Pid = pid;
        public int StreamType, DataIndex, PacketLength, HeaderSize, ExtendedStreamId;
        public byte StreamId;
        public PacketFlags Flags;
        public MediaStream? Stream;
        /// <summary>Stream for the AC-3 part of an HDMV TrueHD PID.</summary>
        public MediaStream? SubStream;
        public PesState State = PesState.Skip;
        public long Pts = FFConst.NoPts, Dts = FFConst.NoPts, Position;
        public readonly byte[] Header = new byte[9 + 255];
        /// <summary>Payload under construction; its size is the capacity until the packet is complete.</summary>
        public readonly Packet Buffer = new();
        public int LastSize;
        public SlConfig Sl;
        /// <summary>One byte side data, reused while the stream id stays the same.</summary>
        public SideData? StreamIdData;
    }

    private readonly Filter?[] _pids = new Filter?[MaxPid];
    private int _rawSize = PacketSize, _currentPid, _transportId;
    public override (string Name, string Value)[] ExportedOptions => [("ts_id", _transportId.ToString()), ("ts_packetsize", _rawSize.ToString())];
    private long _pos47, _lastPos;
    private bool _autoGuess, _noHeader;
    private bool _fixTeletext, _skipChanges, _skipClear, _skipUnknownPmt, _mergePmt, _scanAllPmts;
    private int _resyncSize, _maxPacketSize;
    private Stop _stop;
    /// <summary>The packet to fill; null while reading the header.</summary>
    private Packet? _pkt;

    public override DemuxerFlags Flags => (_noHeader ? DemuxerFlags.NoHeader : 0) | DemuxerFlags.PreferCodecFrameRate | DemuxerFlags.TsDiscont | DemuxerFlags.ShowIds;
    protected override bool HasReadTimestamp => true;

    // ---------------------------------------------------------------- probing

    private static int Analyze(ReadOnlySpan<byte> buf, int packetSize, bool probe)
    {
        Span<int> stat = stackalloc int[FecPacketSize];
        stat.Clear();
        int all = 0, best = 0;
        for (int i = 0; i < buf.Length - 3; i++)
        {
            int n = buf[i..^3].IndexOf(Sync);
            if (n < 0) break;
            i += n;
            if (probe && ((buf[i + 1] << 8 | buf[i + 2]) & 0x1fff) != NullPid && (buf[i + 3] & 0x30) == 0) continue;
            all++;
            best = Math.Max(best, ++stat[i % packetSize]);
        }
        return best - Math.Max(all - 10 * best, 0) / 10;
    }

    public static int Probe(ReadOnlySpan<byte> buf)
    {
        const int CheckCount = 10, CheckBlock = 100;
        int count = buf.Length / FecPacketSize, max = 0, sum = 0;
        if (count == 0) return 0;
        for (int i = 0; i < count; i += CheckBlock)
        {
            int left = Math.Min(count - i, CheckBlock), score = int.MinValue;
            foreach (int size in (ReadOnlySpan<int>)[PacketSize, DvhsPacketSize, FecPacketSize])
                score = Math.Max(score, Analyze(buf.Slice(size * i, size * left), size, true));
            sum += score;
            max = Math.Max(max, score);
        }
        sum = sum * CheckCount / count;
        max = max * CheckCount / CheckBlock;
        if (count > CheckCount && sum > 6) return 100 + sum - CheckCount;
        if (count >= CheckCount && (sum > 6 || max > 6)) return 50 + sum - CheckCount;
        return sum > 6 ? 2 : 0;
    }

    /// <summary>get_packet_size; 0 when undecided. Does not consume input.</summary>
    private int DetectPacketSize()
    {
        Span<byte> buf = stackalloc byte[ProbeBuffer];
        buf.Clear();
        var d = IO.Peek(ProbeBuffer);
        if (d.IsEmpty) return 0;
        d.CopyTo(buf);
        int n = d.Length;
        int score = Analyze(buf[..n], PacketSize, false), dvhs = Analyze(buf[..n], DvhsPacketSize, false), fec = Analyze(buf[..n], FecPacketSize, false);
        int margin = Math.Max(Math.Min(score, fec), Math.Min(Math.Max(score, fec), dvhs));
        if (n < ProbeBuffer) margin += ProbeMargin;
        return score > margin ? PacketSize : dvhs > margin ? DvhsPacketSize : fec > margin ? FecPacketSize : 0;
    }

    // ---------------------------------------------------------------- filters

    private Filter? OpenFilter(int pid, FilterType type) => _pids[pid] is null ? _pids[pid] = new Filter(pid, type) : null;

    private void OpenSection(int pid, SectionHandler handler)
    {
        if (OpenFilter(pid, FilterType.Section) is not { } f) return;
        f.Section = new byte[MaxSection];
        f.Handler = handler;
    }

    private Pes? AddPes(int pid)
    {
        if (OpenFilter(pid, FilterType.Pes) is not { } f) return null;
        return f.Pes = new Pes(pid);
    }

    private void CloseFilter(Filter f)
    {
        f.Pes?.Buffer.Unref();
        _pids[f.Pid] = null;
    }

    private void WriteSection(Filter f, ReadOnlySpan<byte> buf, bool start)
    {
        var s = f.Section;
        if (start)
        {
            buf.CopyTo(s);
            f.SectionIndex = buf.Length;
            f.SectionSize = -1;
            f.EndReached = false;
        }
        else
        {
            if (f.EndReached) return;
            int n = Math.Min(buf.Length, MaxSection - f.SectionIndex);
            buf[..n].CopyTo(s.AsSpan(f.SectionIndex));
            f.SectionIndex += n;
        }
        int offset = 0;
        while (offset < MaxSection && s[offset] != 0xff)
        {
            if (f.SectionSize == -1 && f.SectionIndex - offset >= 3)
            {
                int len = (BinaryPrimitives.ReadUInt16BigEndian(s.AsSpan(offset + 1)) & 0xfff) + 3;
                if (len > MaxSection) return;
                f.SectionSize = len;
            }
            if (f.SectionSize == -1 || f.SectionIndex < offset + f.SectionSize)
            {
                f.SectionSize = -1;
                f.EndReached = false;
                break;
            }
            f.EndReached = true;
            var section = s.AsSpan(offset, f.SectionSize);
            if (section.Length >= 4) f.Crc = BinaryPrimitives.ReadUInt32BigEndian(section[^4..]);
            bool valid = Crc.Crc32Ieee.Update(uint.MaxValue, section) == 0, accept = valid;
            if (valid) f.CrcValidity = 100;
            else if (f.CrcValidity > -10) f.CrcValidity--;
            else accept = true; // the CRC of this PID is always wrong
            if (accept)
            {
                f.Handler!(f, section);
                if (!valid) f.LastVersion = -1;
            }
            offset += f.SectionSize;
            f.SectionSize = -1;
        }
    }

    // ---------------------------------------------------------------- transport packets

    private static bool ParsePcr(ReadOnlySpan<byte> p, out long pcr)
    {
        pcr = 0;
        if ((p[3] & 0x20) == 0 || p[4] < 7 || (p[5] & 0x10) == 0) return false;
        long high = (long)BinaryPrimitives.ReadUInt32BigEndian(p[6..]) << 1 | (uint)p[10] >> 7;
        pcr = high * ClockDivisor + ((p[10] & 1) << 8 | p[11]);
        return true;
    }

    protected override void SetSkipChanges(bool on) => _skipChanges = on;

    /// <summary>discard_pid: true if the pid only belongs to programs that are not wanted.</summary>
    private bool IsDiscarded(int pid)
    {
        if (pid == 0) return false;
        bool any = false;
        foreach (var p in Programs) any |= p.Discard;
        if (!any) return false;
        bool used = false, discarded = false;
        foreach (var t in _programs)
        {
            if (!t.Pids.Contains(pid)) continue;
            foreach (var p in Programs)
                if (p.Id == t.Id)
                {
                    used |= !p.Discard;
                    discarded |= p.Discard;
                }
        }
        return !used && discarded;
    }

    private void HandlePacket(ReadOnlySpan<byte> p, long pos)
    {
        int pid = (p[1] << 8 | p[2]) & 0x1fff;
        bool start = (p[1] & 0x40) != 0;
        var f = _pids[pid];
        if (_autoGuess && f is null && start)
        {
            AddPes(pid);
            f = _pids[pid];
        }
        if (f is null) return;
        if (start) f.Discard = IsDiscarded(pid);
        if (f.Discard) return;
        _currentPid = pid;
        bool adaptation = (p[3] & 0x20) != 0, payload = (p[3] & 0x10) != 0;
        if (!adaptation && !payload) return;
        bool discontinuity = adaptation && p[4] != 0 && (p[5] & 0x80) != 0;
        int cc = p[3] & 15;
        bool ccOk = pid == NullPid || discontinuity || f.LastCc < 0 || (payload ? f.LastCc + 1 & 15 : f.LastCc) == cc;
        f.LastCc = cc;
        if ((!ccOk || (p[1] & 0x80) != 0) && f.Pes is not null) f.Pes.Flags |= PacketFlags.Corrupt;
        int off = 4;
        if (adaptation)
        {
            if (ParsePcr(p, out long pcr)) f.LastPcr = pcr;
            off += p[4] + 1;
        }
        if (off >= PacketSize || !payload) return;
        _pos47 = pos - PacketSize;
        if (f.Type == FilterType.Pes)
        {
            PushData(f.Pes!, p[off..PacketSize], start, pos - _rawSize);
            return;
        }
        if (f.Type != FilterType.Section) return;
        if (start)
        {
            int len = p[off++]; // pointer field
            if (len > PacketSize - off) return;
            if (len != 0 && ccOk)
            {
                WriteSection(f, p.Slice(off, len), false);
                if (_pids[pid] is null) return;
            }
            off += len;
            if (off < PacketSize) WriteSection(f, p[off..PacketSize], true);
        }
        else if (ccOk) WriteSection(f, p[off..PacketSize], false);
        // stop FindStreamInfo from waiting for more streams when all programs have received a PMT
        if (_noHeader && !_scanAllPmts && _programs.Count > 0 && _programs.TrueForAll(static q => q.PmtFound)) _noHeader = false;
    }

    /// <summary>mpegts_resync: the reader is behind the bad packet.</summary>
    private bool Resync(int seekBack, bool shifted)
    {
        long pos = IO.Position;
        if (shifted && pos >= PacketSize)
        {
            IO.Seek(pos + 12 - PacketSize);
            return true;
        }
        IO.Seek(pos - Math.Min(seekBack, pos));
        for (int i = 0; i < _resyncSize; i++)
        {
            byte c = IO.ReadByte();
            if (IO.Eof) return false;
            if (c != Sync) continue;
            IO.Seek(IO.Position - 1);
            int size = DetectPacketSize();
            if (size > 0 && size != _rawSize)
            {
                Log.Warn($"changing packet size to {size}");
                _rawSize = size;
            }
            return true;
        }
        Log.Error("max resync size reached, could not find sync byte");
        return false;
    }

    private Status HandlePackets(long max)
    {
        if (IO.Position != _lastPos)
        {   // a seek: flush the PES buffers
            foreach (var f in _pids)
            {
                if (f is null) continue;
                if (f.Pes is { } pes)
                {
                    pes.Buffer.Unref();
                    pes.DataIndex = 0;
                    pes.State = PesState.Skip;
                }
                f.LastVersion = f.LastCc = -1;
                f.LastPcr = -1;
            }
        }
        _stop = Stop.Continue;
        var status = Status.Ok;
        for (long n = 1; ; n++)
        {
            if (max != 0 && n >= max || _stop == Stop.Pmt) { status = Status.Again; break; }
            if (_stop == Stop.Packet) break;
            if (_rawSize == DvhsPacketSize) IO.Skip(4); // TP_extra_header
            var p = IO.Peek(PacketSize);
            if (p.Length < PacketSize)
            {
                IO.Skip(p.Length);
                status = Status.End;
                break;
            }
            long pos = IO.Position + PacketSize;
            if (p[0] != Sync)
            {
                bool shifted = p[0] == 0x80 && p[12] == Sync;
                bool ok;
                do
                {
                    IO.Seek(pos);
                    ok = Resync(_rawSize, shifted);
                    if (!ok) break;
                    p = IO.Peek(PacketSize);
                    if (p.Length < PacketSize) break;
                    pos = IO.Position + PacketSize;
                    shifted = p[0] == 0x80 && p[12] == Sync;
                } while (p[0] != Sync);
                if (!ok) { status = Status.Again; break; }
                if (p.Length < PacketSize) { IO.Skip(p.Length); status = Status.End; break; }
            }
            HandlePacket(p, pos);
            IO.Skip(_rawSize == DvhsPacketSize ? PacketSize : _rawSize);
            if (!_noStream) continue;
            _noStream = false;
            status = Status.NoStream;
            break;
        }
        _lastPos = IO.Position;
        return status;
    }

    // ---------------------------------------------------------------- PES

    private void EmitPacket(Pes pes)
    {
        var pkt = _pkt!;
        pes.LastSize = pes.DataIndex;
        pes.Buffer.Shrink(pes.DataIndex);
        if (pes.PacketLength != 0 && pes.HeaderSize + pes.DataIndex != pes.PacketLength + 6)
        {
            Log.Warn("PES packet size mismatch");
            pes.Flags |= PacketFlags.Corrupt;
        }
        // JPEG XS PES payload
        if (pes.StreamId == 0xbd && pes.StreamType == 0x32 && pes.Buffer.Size >= 8 && pes.Buffer.Data[4..8].SequenceEqual("jxes"u8))
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(pes.Buffer.Data);
            if (size > pes.Buffer.Size) pes.Flags |= PacketFlags.Corrupt;
            else pes.Buffer.TrimStart((int)size);
        }
        pkt.MoveFrom(pes.Buffer);
        pkt.StreamIndex = (pes.SubStream is { } sub && pes.StreamType == 0x83 && pes.ExtendedStreamId == 0x76 ? sub : pes.Stream!).Index;
        (pkt.Pts, pkt.Dts, pkt.Position, pkt.Flags) = (pes.Pts, pes.Dts, pes.Position, pes.Flags);
        if (pes.StreamIdData is null || pes.StreamIdData.Data[0] != pes.StreamId) pes.StreamIdData = new(PacketSideDataType.MpegtsStreamId, [pes.StreamId]);
        pkt.SetSideData(pes.StreamIdData);
        ResetPacket(pes);
        _stop = Stop.Packet;
        if (pes.Stream!.Par.CodecId == CodecId.Timed_id3) UpdateMetadata(pes.Stream, pkt);
    }

    /// <summary>timed_id3_update_metadata: the tags of the latest packet become those of the stream.</summary>
    private static void UpdateMetadata(MediaStream st, Packet pkt)
    {
        using var io = new IOReader(new MemoryStream(pkt.Data.ToArray()));
        Dictionary<string, string> tags = [];
        Id3.AddPrivate(Id3.ReadV2(io, tags), tags);
        foreach (var (k, v) in tags) Meta.Set(st.Metadata, k, v);
    }

    private static void ResetPacket(Pes pes)
    {
        pes.Pts = pes.Dts = FFConst.NoPts;
        pes.DataIndex = 0;
        pes.Flags = PacketFlags.None;
        pes.Buffer.Unref();
    }

    /// <summary>mpegts_push_data.</summary>
    private void PushData(Pes pes, ReadOnlySpan<byte> p, bool start, long pos)
    {
        if (_pkt is null) return;
        if (start)
        {
            if (pes.State == PesState.Payload && pes.DataIndex > 0) EmitPacket(pes);
            else ResetPacket(pes);
            pes.State = PesState.Header;
            pes.Position = pos;
        }
        while (!p.IsEmpty)
        {
            switch (pes.State)
            {
                case PesState.Header:
                    if (CollectHeader(pes, ref p, 6)) StartPes(pes);
                    if (_noStream) return;
                    break;
                case PesState.PesHeader:
                    if (CollectHeader(pes, ref p, 9))
                    {
                        pes.HeaderSize = pes.Header[8] + 9;
                        pes.State = PesState.PesHeaderFill;
                    }
                    break;
                case PesState.PesHeaderFill:
                    if (CollectHeader(pes, ref p, pes.HeaderSize)) ParsePesHeader(pes, ref p);
                    break;
                case PesState.Payload:
                    PushPayload(pes, p);
                    return;
                default:
                    return;
            }
        }
    }

    private static bool CollectHeader(Pes pes, ref ReadOnlySpan<byte> p, int size)
    {
        int n = Math.Min(size - pes.DataIndex, p.Length);
        p[..n].CopyTo(pes.Header.AsSpan(pes.DataIndex));
        pes.DataIndex += n;
        p = p[n..];
        return pes.DataIndex == size;
    }

    private void StartPes(Pes pes)
    {
        var h = pes.Header;
        pes.State = PesState.Skip;
        if (h[0] != 0 || h[1] != 0 || h[2] != 1) return; // a table
        pes.StreamId = h[3];
        if (pes.Stream is { Discard: true } && pes.SubStream is null or { Discard: true } || pes.StreamId == 0xbe) return;
        if (pes.Stream is null)
        {   // not present in the PMT
            if (_skipChanges || _mergePmt) return;
            if ((pes.Stream = TryNewStream()) is null)
            {
                _noStream = true;
                pes.State = PesState.Header; // the next packet tries it again
                return;
            }
            pes.Stream.Id = pes.Pid;
            SetStreamInfo(pes.Stream, pes, 0, 0);
        }
        pes.PacketLength = h[4] << 8 | h[5]; // 0 = unbounded
        if (pes.StreamId is 0xbc or 0xbf or 0xf0 or 0xf1 or 0xff or 0xf2 or 0xf8)
        {
            pes.HeaderSize = 6;
            pes.State = PesState.Payload;
            pes.DataIndex = 0;
            return;
        }
        pes.State = PesState.PesHeader;
        if (pes.Stream.Par.CodecId == CodecId.None && pes.Stream.State.RequestProbe == 0) RequestCodecProbe(pes.Stream);
    }

    private void ParsePesHeader(Pes pes, ref ReadOnlySpan<byte> p)
    {
        var h = pes.Header;
        int flags = h[7], r = 9;
        pes.Pts = pes.Dts = FFConst.NoPts;
        if ((flags & 0x80) != 0)
        {
            pes.Dts = pes.Pts = MpegPsDemuxer.ParsePts(h.AsSpan(r));
            r += 5;
            if ((flags & 0x40) != 0)
            {
                pes.Dts = MpegPsDemuxer.ParsePts(h.AsSpan(r));
                r += 5;
            }
        }
        pes.ExtendedStreamId = -1;
        if ((flags & 1) != 0)
        {
            int ext = h[r++], skip = ext >> 4 & 0xb;
            r += skip + (skip & 9);
            if ((ext & 0x41) == 1 && r + 2 <= pes.HeaderSize && (h[r] & 0x7f) > 0 && (h[r + 1] & 0x80) == 0) pes.ExtendedStreamId = h[r + 1];
        }
        pes.State = PesState.Payload;
        pes.DataIndex = 0;
        var st = pes.Stream!;
        if (pes.StreamType == 0x12 && !p.IsEmpty) SkipHeader(pes, ref p, ReadSlHeader(pes, p));
        // the metadata access unit header, see MISB ST 1402
        if (pes.StreamType == 0x15 && pes.StreamId == 0xfc && st.Par.CodecId == CodecId.Klv && p.Length >= 5) SkipHeader(pes, ref p, 5);
        if (_fixTeletext && st.Par.CodecId is CodecId.Dvb_teletext or CodecId.Dvb_subtitle) FixTeletextPts(pes, st);

        static void SkipHeader(Pes pes, ref ReadOnlySpan<byte> p, int n)
        {
            pes.HeaderSize += n;
            p = p[Math.Min(n, p.Length)..];
        }
    }

    private void FixTeletextPts(Pes pes, MediaStream st)
    {
        for (var prg = FindProgramFromStream(null, st.Index); prg is not null; prg = FindProgramFromStream(prg, st.Index))
        {
            if (prg.PcrPid < 0 || _pids[prg.PcrPid] is not { } f || f.LastPcr == -1) continue;
            var src = f.Pes?.Stream;
            if (f.Type == FilterType.Pcr)
                foreach (int i in prg.StreamIndexes)
                    if (Streams[i].Par.CodecType == MediaType.Video) src = Streams[i];
            // Teletext packets do not always have correct timestamps; the standard says they should be handled after 40.6 ms at most.
            long pcr = f.LastPcr / ClockDivisor;
            if (src is not null) (st.State.PtsWrapReference, st.State.PtsWrapBehavior) = (src.State.PtsWrapReference, src.State.PtsWrapBehavior);
            if (pes.Dts == FFConst.NoPts || pes.Dts < pcr) pes.Pts = pes.Dts = pcr;
            else if (st.Par.CodecId == CodecId.Dvb_teletext ? pes.Dts > pcr + 3654 + 9000 : pes.Dts > pcr + 10 * 90000) pes.Pts = pes.Dts = pcr + 3654 + 9000;
            return;
        }
        // not trustworthy: no PCR has been received yet
        if (st.Par.CodecId == CodecId.Dvb_teletext) pes.Dts = pes.Pts = FFConst.NoPts;
    }

    private void PushPayload(Pes pes, ReadOnlySpan<byte> p)
    {
        int max = _maxPacketSize;
        if (pes.PacketLength != 0 && pes.PacketLength + 6 > pes.HeaderSize)
        {
            int size = pes.PacketLength + 6 - pes.HeaderSize;
            if (size > _maxPacketSize) pes.PacketLength = 0;
            else max = size;
        }
        if (pes.DataIndex > 0 && pes.DataIndex + p.Length > max)
        {
            EmitPacket(pes);
            pes.PacketLength = 0;
            max = _maxPacketSize;
        }
        else if (pes.DataIndex == 0 && p.Length > max) p = p[..max]; // short PES packet padded with stuffing bytes
        var b = pes.Buffer;
        if (b.Size < pes.DataIndex + p.Length)
        {
            if (b.Size == 0) b.Alloc(max < _maxPacketSize ? max : Math.Clamp(pes.LastSize + (pes.LastSize >> 2), Math.Min(4096, max), max));
            else Grow(b, pes.DataIndex, Math.Min(max, Math.Max(b.Size * 2, pes.DataIndex + p.Length)));
        }
        p.CopyTo(b.Data[pes.DataIndex..]);
        pes.DataIndex += p.Length;
        // Emit complete packets of known size immediately: less delay for infrequent packets like subtitles.
        if (_stop == Stop.Continue && pes.PacketLength != 0 && pes.HeaderSize + pes.DataIndex == pes.PacketLength + 6)
        {
            EmitPacket(pes);
            pes.State = PesState.Skip;
        }
    }

    private readonly Packet _grow = new();

    private void Grow(Packet b, int used, int size)
    {
        b.Data[..used].CopyTo(_grow.Alloc(size));
        b.MoveFrom(_grow);
    }

    // ---------------------------------------------------------------- demuxer interface

    public override void ReadHeader()
    {
        bool Option(string name, bool value) => Options.TryGetValue(name, out var v) ? v is "1" or "true" or "yes" or "on" or "y" : value;
        _resyncSize = Options.GetInt("resync_size", 65536);
        _maxPacketSize = Math.Max(Options.GetInt("max_packet_size", 204800), PacketSize - 4);
        _fixTeletext = Option("fix_teletext_pts", true);
        _scanAllPmts = Option("scan_all_pmts", true); // libavformat defaults to auto (off here); the ffmpeg and ffprobe tools set it
        _skipUnknownPmt = Option("skip_unknown_pmt", false);
        _mergePmt = Option("merge_pmt_versions", false);
        _skipChanges = Option("skip_changes", false);
        _skipClear = Option("skip_clear", false);

        long pos = IO.Position;
        IO.Keep((int)Math.Clamp(ProbeSize, _resyncSize, 1 << 28));
        _rawSize = DetectPacketSize();
        if (_rawSize == 0)
        {
            Log.Warn("Could not detect TS packet size, defaulting to non-FEC/DVHS");
            _rawSize = PacketSize;
        }
        if (raw)
        {
            ReadRawHeader(pos);
            return;
        }
        OpenSection(SdtPid, OnSdt);
        OpenSection(0, OnPat);
        OpenSection(EitPid, OnEit);
        // first a scan to get all the services
        HandlePackets(Math.Max(ProbeSize / _rawSize, 1));
        _autoGuess = true;
        _noHeader = true;
        IO.Release();
        try { IO.Seek(pos); }
        catch (SharpFFException) when (!IO.CanSeek) { } // it was too far
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (raw) return ReadRawPacket(pkt);
        _pkt = pkt;
        try
        {
            while (true)
            {
                var status = HandlePackets(0);
                if (status == Status.Ok) return true;
                // flush the PES data left
                foreach (var f in _pids)
                {
                    if (f?.Pes is not { State: PesState.Payload, DataIndex: > 0 } pes) continue;
                    EmitPacket(pes);
                    pes.State = PesState.Skip;
                    return true;
                }
                if (status == Status.NoStream) throw new SharpFFException(ErrorCode.NoMemory, "Cannot allocate memory");
                if (status == Status.End || IO.Eof) return false;
            }
        }
        finally
        {
            _pkt = null;
        }
    }

    /// <summary>mpegts_get_dts.</summary>
    protected override long ReadTimestamp(int streamIndex, ref long result, long limit)
    {
        long pos47 = _pos47 % _rawSize;
        long pos = (result + _rawSize - 1 - pos47) / _rawSize * _rawSize + pos47;
        FlushReader();
        IO.Seek(pos);
        using var pkt = new Packet();
        while (pos < limit)
        {
            if (!ReadFrame(pkt)) return FFConst.NoPts;
            if (pkt.Dts != FFConst.NoPts && pkt.Position >= 0)
            {
                var st = Streams[pkt.StreamIndex];
                st.PacketIndex.Reduce();
                AddIndexEntry(st, pkt.Position, pkt.Dts, 0, 0, IndexFlags.Keyframe);
                if (pkt.StreamIndex == streamIndex && pkt.Position >= result)
                {
                    result = pkt.Position;
                    return pkt.Dts;
                }
            }
            pos = pkt.Position;
            pkt.Unref();
        }
        return FFConst.NoPts;
    }

    public override void Dispose()
    {
        foreach (var f in _pids) f?.Pes?.Buffer.Unref();
        base.Dispose();
    }
}
