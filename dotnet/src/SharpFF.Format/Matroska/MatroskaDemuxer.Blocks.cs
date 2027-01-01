// Port of the cluster and block parsing of libavformat/matroskadec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.HdrMetadata;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal sealed partial class MatroskaDemuxer
{
    private readonly MkvCluster _cluster = new();
    /// <summary>Packets ready for delivery; their StreamIndex is the index of the track.</summary>
    private readonly PacketQueue _queue = new(new Stack<Packet>());
    private readonly Packet _pkt = new();
    private readonly int[] _laceSize = new int[256], _laceSamples = new int[256];

    public override bool ReadPacket(Packet pkt)
    {
        if (Manifest) return false;
        while (!_queue.TryGet(pkt))
        {
            if (_done) return false;
            if (ParseCluster() < 0 && !_done) Resync(_resyncPos);
        }
        var t = Tracks[pkt.StreamIndex];
        pkt.StreamIndex = t.Stream!.Index;
        if (t.HasPalette)
        {
            pkt.SetSideData(PacketSideDataType.Palette, t.Palette!);
            t.HasPalette = false;
        }
        return true;
    }

    private int ParseCluster()
    {
        int res = 0;
        if (_numLevels == 1)
        {
            res = Parse(MkvSyntax.Segment, null);
            if (res == 1)
            {
                _cluster.Pos = IO.Position - 4; // the id was already read
                res = Parse(MkvSyntax.ClusterEnter, _cluster);
                if (res < 0) return res;
            }
        }
        if (_numLevels == 2)
        {
            res = Parse(MkvSyntax.ClusterParsing, _cluster);
            if (res >= 0 && _cluster.Bin.Size > 0) res = ParseBlock();
            _cluster.ResetBlock();
        }
        else if (_numLevels == 0)
        {
            if (!IO.Eof)
            {
                IO.ReadByte();
                if (!IO.Eof)
                {
                    Log.Warn("File extends beyond end of segment.");
                    return ErrInvalid;
                }
            }
            _done = true;
            return ErrEof;
        }
        return res;
    }

    /// <summary>matroska_parse_laces: fills _laceSize; the frames start at offset. Returns the number of laces or an error.</summary>
    private int ParseLaces(ReadOnlySpan<byte> d, int type, out int offset)
    {
        offset = 0;
        var sizes = _laceSize;
        if (type == 0)
        {
            sizes[0] = d.Length;
            return 1;
        }
        if (d.IsEmpty) return ErrInvalid;
        int laces = d[0] + 1, p = 1, n;
        switch (type)
        {
            case 1: // Xiph lacing
                long total = 0;
                for (n = 0; n < laces - 1; n++)
                {
                    sizes[n] = 0;
                    byte b;
                    do
                    {
                        if (d.Length - p <= total) return ErrInvalid;
                        b = d[p++];
                        total += b;
                        sizes[n] += b;
                    }
                    while (b == 0xff);
                }
                if (d.Length - p < total) return ErrInvalid;
                sizes[n] = (int)(d.Length - p - total);
                break;
            case 2: // fixed-size lacing
                if ((d.Length - 1) % laces != 0) return ErrInvalid;
                sizes.AsSpan(0, laces).Fill((d.Length - 1) / laces);
                break;
            default: // EBML lacing
                n = ReadNum(d[p..], out ulong num);
                if (n < 0) return n;
                if (num > int.MaxValue) return ErrInvalid;
                ulong sum = num;
                sizes[0] = (int)num;
                p += n;
                for (n = 1; n < laces - 1; n++)
                {
                    int r = ReadNum(d[p..], out num);
                    if (r < 0) return r;
                    ulong size = unchecked((ulong)sizes[n - 1] + num - ((1UL << (7 * r - 1)) - 1));
                    if (size > int.MaxValue) return ErrInvalid;
                    sizes[n] = (int)size;
                    sum += size;
                    p += r;
                }
                if ((ulong)(d.Length - p) < sum) return ErrInvalid;
                sizes[laces - 1] = (int)((ulong)(d.Length - p) - sum); // laces == 1 replaces the explicit size, as in C
                break;
        }
        offset = p;
        return laces;
    }

    private int ParseRealAudioBlock(MkvTrack t, int track, ReadOnlySpan<byte> data, long timecode, long pos)
    {
        var par = t.Stream!.Par;
        var au = t.Audio;
        var buf = au.Buf.AsSpan();
        int a = par.BlockAlign, sps = au.SubPacketSize, cfs = au.CodedFrameSize, h = au.SubPacketH, w = au.FrameSize, y = au.SubPacketCnt;
        if (au.PktCnt == 0)
        {
            if (au.SubPacketCnt == 0) au.BufTimecode = (ulong)timecode;
            if (par.CodecId == CodecId.Ra_288)
            {
                if (data.Length < cfs * (long)h / 2) return ErrInvalid;
                for (int x = 0; x < h / 2; x++) data.Slice(x * cfs, cfs).CopyTo(buf[(x * 2 * w + y * cfs)..]);
            }
            else if (data.Length < w) return ErrInvalid;
            else if (par.CodecId == CodecId.Sipr) data[..w].CopyTo(buf[(y * w)..]);
            else for (int x = 0; x < w / sps; x++) data.Slice(x * sps, sps).CopyTo(buf[(sps * (h * x + (h + 1) / 2 * (y & 1) + (y >> 1)))..]);
            if (++au.SubPacketCnt >= h)
            {
                if (par.CodecId == CodecId.Sipr) MkvCompression.ReorderSipr(buf, h, w);
                au.SubPacketCnt = 0;
                au.PktCnt = h * w / a;
            }
        }
        while (au.PktCnt > 0)
        {
            _pkt.CopyFrom(buf.Slice(a * (h * w / a - au.PktCnt--), a));
            _pkt.Pts = (long)au.BufTimecode;
            au.BufTimecode = 1UL << 63;
            (_pkt.Position, _pkt.StreamIndex) = (pos, track);
            _queue.Put(_pkt);
        }
        return 0;
    }

    /// <summary>matroska_parse_wavpack: reconstructs full WavPack blocks.</summary>
    private static bool ParseWavPack(MkvTrack t, ReadOnlySpan<byte> src, Packet dst)
    {
        var extra = t.Stream!.Par.ExtraData;
        if (src.Length < 12 || extra.Length < 2) return false;
        uint samples = BinaryPrimitives.ReadUInt32LittleEndian(src);
        src = src[4..];
        // every block takes at least 8 bytes of the input and gets a 32 byte header
        var d = dst.Alloc(src.Length + (src.Length / 8 + 1) * 24);
        int o = 0;
        while (src.Length >= 8)
        {
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(src), crc = BinaryPrimitives.ReadUInt32LittleEndian(src[4..]), size;
            src = src[8..];
            if ((flags & 0x1800) != 0x1800)
            {
                if (src.Length < 4) return false;
                size = BinaryPrimitives.ReadUInt32LittleEndian(src);
                src = src[4..];
            }
            else size = (uint)src.Length;
            if (size > src.Length) return false;
            var b = d.Slice(o, 32);
            "wvpk"u8.CopyTo(b);
            BinaryPrimitives.WriteUInt32LittleEndian(b[4..], size + 24);
            extra.AsSpan(0, 2).CopyTo(b[8..]);
            b[10..20].Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(b[20..], samples);
            BinaryPrimitives.WriteUInt32LittleEndian(b[24..], flags);
            BinaryPrimitives.WriteUInt32LittleEndian(b[28..], crc);
            src[..(int)size].CopyTo(d[(o + 32)..]);
            src = src[(int)size..];
            o += (int)size + 32;
        }
        dst.Shrink(o);
        return true;
    }

    private int ParseWebVtt(int track, ReadOnlySpan<byte> data, long timecode, long duration, long pos)
    {
        if (!Line(ref data, out var id) || !Line(ref data, out var settings)) return ErrInvalid;
        _pkt.CopyFrom(data.TrimEnd("\r\n"u8));
        if (!id.IsEmpty) _pkt.SetSideData(PacketSideDataType.WebvttIdentifier, id.ToArray());
        if (!settings.IsEmpty) _pkt.SetSideData(PacketSideDataType.WebvttSettings, settings.ToArray());
        (_pkt.StreamIndex, _pkt.Pts, _pkt.Duration, _pkt.Position) = (track, timecode, duration, pos);
        _queue.Put(_pkt);
        return 0;

        static bool Line(ref ReadOnlySpan<byte> d, out ReadOnlySpan<byte> line)
        {
            int p = d.IndexOfAny((byte)'\r', (byte)'\n');
            line = p < 0 ? default : d[..p];
            if (p >= 0 && d[p] == '\r') p++;
            if (p < 0 || p >= d.Length || d[p] != '\n') return false;
            d = d[(p + 1)..];
            return true;
        }
    }

    /// <summary>matroska_parse_block_additional.</summary>
    private int ParseBlockAdditional(MkvTrack t, ReadOnlySpan<byte> d, ulong id)
    {
        if (!_isWebM && t.MaxBlockAdditionalId != 0 && id > t.MaxBlockAdditionalId && _strict) return ErrInvalid;
        MkvBlockAddMapping? mapping = null;
        foreach (var m in t.Mappings)
            if (m.Value == id)
            {
                mapping = m;
                break;
            }
        if (id != 1 && !_isWebM && mapping is null) return 0;
        if (mapping is { Type: not 0 }) id = mapping.Type;
        if (id == 4)
        {   // ITU-T T.35 metadata
            if (d.Length < 6) return 0;
            if (d[0] == 0xB4 && BinaryPrimitives.ReadUInt16BigEndian(d[2..]) == 0x5000) _pkt.SetSideData(PacketSideDataType.Lcevc, d[4..].ToArray());
            else if (d[0] == 0xB5 && BinaryPrimitives.ReadUInt16BigEndian(d[3..]) == 1)
            {
                int provider = BinaryPrimitives.ReadUInt16BigEndian(d[1..]);
                try
                {
                    if (provider == 0x3C && d[5] == 4) _pkt.SetSideData(PacketSideDataType.DynamicHdr10Plus, HdrPlus.Parse(d[6..]));
                    else if (provider == 0x90) _pkt.SetSideData(PacketSideDataType.DynamicHdrSmpte2094App5, HdrApp5.Parse(d[5..]));
                }
                catch (SharpFFException)
                {
                    return ErrInvalid; // the block is dropped, and reading goes on with the next element
                }
            }
            return 0;
        }
        var sd = new byte[d.Length + 8];
        BinaryPrimitives.WriteUInt64BigEndian(sd, id);
        d.CopyTo(sd.AsSpan(8));
        _pkt.SetSideData(PacketSideDataType.MatroskaBlockadditional, sd);
        return 0;
    }

    private static uint PaddingSamples(long ns, int rate)
    {
        long s = MathUtil.Rescale(ns, rate, 1000000000);
        return (uint)Math.Min(s < 0 ? unchecked(0UL - (ulong)s) : (ulong)s, uint.MaxValue);
    }

    /// <summary>matroska_sbr_doubled: HE-AAC whose decoder doubled the core rate.</summary>
    private static bool SbrDoubled(MkvTrack t, CodecParameters par) => t.SbrCoreRate > 0 && par.SampleRate == 2L * t.SbrCoreRate && par.Profile is 4 or 28;

    /// <summary>lace_padding: the share of a lace in the signed sample padding of its block.</summary>
    private static long LacePadding(long count, int frameSamples, int lace, int laces, int initialSkip, int frameIndex)
    {
        if (frameSamples <= 0) return count;
        if (laces > 1)
            count = count < 0 ? Math.Clamp(count + (long)lace * frameSamples, -frameSamples, 0) : Math.Clamp(count - (long)(laces - 1 - lace) * frameSamples, 0, frameSamples);
        // a smaller leading skip would replace the delay still pending in the decoder
        return frameIndex != 0 && count < 0 && count >= (long)frameIndex * frameSamples - initialSkip ? 0 : count;
    }

    private static int SatAdd32(int a, int b) => MathUtil.ClipInt32((long)a + b);

    /// <summary>matroska_parse_frame: queues _pkt, which holds the payload of one lace.</summary>
    private int QueueFrame(MkvTrack t, int track, long timecode, long duration, long pos, PacketFlags flags, int lace, int laces)
    {
        var st = t.Stream!;
        var par = st.Par;
        var more = _cluster.BlockMore;
        if (par.CodecId == CodecId.Wavpack)
        {
            using var p = new Packet();
            if (!ParseWavPack(t, _pkt.Data, p)) return ErrInvalid;
            _pkt.RefTail(p, 0);
        }
        else if (par.CodecId == CodecId.Prores && !(_pkt.Size >= 8 && _pkt.Data.Slice(4, 4).SequenceEqual("icpf"u8)))
        {
            using var p = new Packet();
            var d = p.Alloc(_pkt.Size + 8);
            BinaryPrimitives.WriteInt32BigEndian(d, d.Length);
            "icpf"u8.CopyTo(d[4..]);
            _pkt.Data.CopyTo(d[8..]);
            _pkt.RefTail(p, 0);
        }
        if (_pkt.Size == 0 && more.Count == 0) return 0;
        if (!_isWebM && more.Count != 0 && t.MaxBlockAdditionalId == 0 && _strict) return ErrInvalid;
        (_pkt.Flags, _pkt.StreamIndex) = (flags, track);
        foreach (var m in more)
            if (m.Data is { Length: > 0 } d && ParseBlockAdditional(t, d, m.Id) is not 0 and var error)
            {
                _pkt.Unref();
                return error;
            }

        long discard = _cluster.DiscardPadding;
        if (discard != 0)
        {
            discard = MathUtil.RescaleQ(discard, s_ns, new(1, par.SampleRate));
            if (SbrDoubled(t, par)) discard = LacePadding(discard, par.FrameSize, lace, laces, par.InitialPadding, SatAdd32(t.PrimingFramesRead, lace));
            _pkt.SetSideData(PacketSideDataType.SkipSamples, discard > 0 ? SkipSamplesData(0, unchecked((uint)discard)) : SkipSamplesData(unchecked((uint)-discard), 0));
        }
        if (t.MsCompat) _pkt.Dts = timecode;
        else _pkt.Pts = timecode;
        (_pkt.Position, _pkt.Duration) = (pos, duration);
        _queue.Put(_pkt);
        if (t.SbrCoreRate != 0 && st.State is { Info: not null, CtxInited: true }) (t.Padding ??= []).Add((_cluster.DiscardPadding, lace, laces));
        return 0;
    }

    /// <summary>matroska_block_ticks: the time of a block on the clock of its track.</summary>
    private static ulong BlockTicks(MkvTrack t, ulong clusterTime, int blockTime) => unchecked((ulong)(clusterTime / t.TimeScale) + (ulong)blockTime);

    private int ParseBlock()
    {
        var c = _cluster;
        long pos = c.Bin.Position;
        ReadOnlySpan<byte> data = c.Bin.Data;
        int n = ReadNum(data, out ulong num);
        if (n < 0) return n;
        data = data[n..];
        int trackIndex = 0;
        while (trackIndex < Tracks.Count && Tracks[trackIndex].Num != num) trackIndex++;
        if (trackIndex == Tracks.Count || data.Length < 3) return ErrInvalid;
        var t = Tracks[trackIndex];
        if (t.Stream is not { } st || st.Discard) return 0;
        var sti = st.State;

        long blockDuration = (long)Math.Min(c.Duration, long.MaxValue);
        int blockTime = BinaryPrimitives.ReadInt16BigEndian(data);
        int flags = data[2];
        data = data[3..];
        bool simple = c.NonSimple == 0;
        bool key = simple ? (flags & 0x80) != 0 : c.ReferenceCount == 0;
        bool discardable = simple ? (flags & 1) != 0 : c.ReferenceCount != 0 && c.Reference == 0;

        const ulong noPts = 1UL << 63;
        ulong timecode = noPts;
        bool timed = c.Timecode != ulong.MaxValue && (blockTime >= 0 || c.Timecode >= (ulong)-blockTime);
        if (timed)
        {
            timecode = BlockTicks(t, c.Timecode, blockTime);
            if (t.ExactAudio) timecode = unchecked((ulong)FitTimestamp(t, MathUtil.RescaleQ((long)timecode, t.TickTb, st.TimeBase)));
            timecode = unchecked(timecode - (ulong)t.CodecDelayTb);
            // unsigned comparisons, as in C
            if (t.Type == TypeSubtitle && timecode < unchecked((ulong)t.EndTimecode)) key = false; // overlapping subtitles are not key frames
            if (key)
            {
                st.PacketIndex.Reduce();
                st.PacketIndex.Add(c.Pos, unchecked((long)timecode), 0, 0, IndexFlags.Keyframe);
            }
        }
        if (t.SeekSkip)
        {   // on a best-fit track the landing can be a rounded cue up to the tolerance after the block it names
            if (timecode == noPts || SatAdd(unchecked((long)timecode), t.TsTolerance) < t.SeekSkipTs) return 0;
            t.SeekSkip = false;
        }

        int laces = ParseLaces(data, (flags & 6) >> 1, out int offset);
        if (laces < 0) return laces;
        data = data[offset..];

        if (t.ExactAudio)
        {
            long d = MathUtil.RescaleQ(blockDuration, t.TickTb, st.TimeBase);
            blockDuration = d < 0 ? long.MaxValue : d;
        }
        long explicitDuration = blockDuration;
        if (blockDuration == 0 && TrustDefaultDuration(t, st.Par))
            blockDuration = MathUtil.RescaleQ(unchecked((long)(t.DefaultDuration * (uint)laces)), s_ns, st.TimeBase);
        bool inSamples = t.ExactAudio && MeasureLaces(t, data, laces, timecode == noPts, unchecked((long)timecode), explicitDuration, ref blockDuration);

        ulong duration = unchecked((ulong)blockDuration);
        if (timed) t.EndTimecode = unchecked((long)Math.Max((ulong)t.EndTimecode, timecode + duration));
        if (t.CodecDelay != 0 && t.SbrCoreRate != 0 && sti.SeekDiscard)
            t.PrimingFramesRead = timecode != noPts && unchecked((long)timecode) == sti.FirstDts ? 0 : int.MaxValue;

        var pktFlags = (key ? PacketFlags.Key : 0) | (discardable ? PacketFlags.Disposable : 0);
        int start = 0;
        for (n = 0; n < laces; n++)
        {
            long laceDuration = inSamples ? _laceSamples[n] : unchecked((long)(duration * (uint)(n + 1) / (uint)laces - duration * (uint)n / (uint)laces));
            int size = _laceSize[n], res;
            _pkt.Unref();
            if (t.NeedsDecoding)
            {
                if (!MkvCompression.Decode(t.Encodings[0], data.Slice(start, size), _pkt)) return ErrInvalid;
            }
            // the last lace is followed by the padding of the block and shares its buffer
            else if (start + size == data.Length) _pkt.RefTail(c.Bin, c.Bin.Size - size);
            else _pkt.CopyFrom(data.Slice(start, size));

            long ts = unchecked((long)timecode);
            if (t.Audio.Buf is not null || st.Par.CodecId == CodecId.Webvtt)
            {   // these build new packets out of the payload
                using var payload = new Packet();
                payload.MoveFrom(_pkt);
                res = t.Audio.Buf is not null ? ParseRealAudioBlock(t, trackIndex, payload.Data, ts, pos) : ParseWebVtt(trackIndex, payload.Data, ts, laceDuration, pos);
            }
            else res = QueueFrame(t, trackIndex, ts, laceDuration, pos, pktFlags, n, laces);
            if (res != 0) return res;
            if (timecode != noPts) timecode = laceDuration != 0 ? unchecked(timecode + (ulong)laceDuration) : noPts;
            start += size;
        }
        if (t.CodecDelay != 0 && t.SbrCoreRate != 0) t.PrimingFramesRead = SatAdd32(t.PrimingFramesRead, laces);
        return 0;
    }

    /// <summary>
    /// best_fit_ts: the clock only places the packets after a gap; the others continue the one before, or, after a seek, sit on the grid of
    /// packets that starts at the earliest one read.
    /// </summary>
    private static long FitTimestamp(MkvTrack t, long ts)
    {
        if (t.GridOrigin == FFConst.NoPts || ts < t.GridOrigin) t.GridOrigin = ts;
        if (t.NextPts != FFConst.NoPts && AbsDiff(ts, t.NextPts) <= (ulong)t.TsTolerance) return t.NextPts;
        if (t.GridStep <= 0 || t.GridVaries) return ts;
        long onGrid = unchecked(t.GridOrigin + MathUtil.Rescale(ts - t.GridOrigin, 1, t.GridStep) * t.GridStep);
        return AbsDiff(onGrid, ts) <= (ulong)t.TsTolerance ? onGrid : ts;
    }

    private static ulong AbsDiff(long a, long b) => unchecked(a > b ? (ulong)a - (ulong)b : (ulong)b - (ulong)a);

    private bool MeasureLaces(MkvTrack t, ReadOnlySpan<byte> data, int laces, bool noPts, long timecode, long explicitDuration, ref long blockDuration)
    {
        long total = 0;
        int p = 0;
        for (int n = 0; n < laces; n++)
        {
            int samples = t.PacketSamples;
            if (samples == 0 && t.Stream!.Par.CodecId == CodecId.Opus && !t.NeedsDecoding) samples = OpusPacket.Samples(data.Slice(p, _laceSize[n]));
            if (samples <= 0)
            {
                total = -1;
                break;
            }
            if (t.GridStep != 0 && samples != t.GridStep || n != 0 && samples != _laceSamples[0]) t.GridVaries = true;
            _laceSamples[n] = samples;
            total += samples;
            p += _laceSize[n];
        }
        // a BlockDuration other than the packet lengths trims the block
        if (total > 0 && explicitDuration != 0 && AbsDiff(explicitDuration, total) > (ulong)t.TsTolerance) total = -1;
        if (total > 0 && !noPts)
        {
            blockDuration = total;
            t.NextPts = unchecked(timecode + t.CodecDelayTb + total);
            t.GridStep = _laceSamples[0];
            return true;
        }
        t.NextPts = FFConst.NoPts;
        return false;
    }

    /// <summary>matroska_rescale_probed_trims: converts the trims and padding read while probing to the SBR rate.</summary>
    protected override void RescaleProbedTrims(MediaStream st, int from)
    {
        if (FindTrack(st) is not { } t) return;
        var par = st.Par;
        int to = par.SampleRate, trackIndex = Tracks.IndexOf(t);
        if (from == t.SbrCoreRate && SbrDoubled(t, par))
        {
            long delay = (long)Math.Min(t.CodecDelay, long.MaxValue);
            int initialSkip = (int)Math.Min(PaddingSamples(delay, to), int.MaxValue);
            var padding = t.Padding ?? [];
            // the queued packets are the last ones read while probing
            List<(Packet Pkt, bool Own)> packets = [];
            foreach (var p in BufferedPackets()) if (p.StreamIndex == st.Index) packets.Add((p, false));
            for (int i = 0; i < _queue.Count; i++) if (_queue[i].StreamIndex == trackIndex) packets.Add((_queue[i], true));
            int entry = padding.Count - packets.Count;
            foreach (var (pkt, own) in packets)
            {
                if (entry++ < 0) continue;
                var (ns, lace, laces) = padding[entry - 1];
                long local = LacePadding(MathUtil.Rescale(ns, to, 1000000000), par.FrameSize, lace, laces, initialSkip, entry - 1), initial = own ? 0 : delay;
                if (initial != 0) delay = 0;
                var old = pkt.GetSideData(PacketSideDataType.SkipSamples);
                if (old is null && initial != 0 && PaddingSamples(initial, from) == 0 && PaddingSamples(initial, to) != 0) old = new byte[10];
                if (old is not { Length: >= 8 }) continue;
                var sd = (byte[])old.Clone();
                for (int i = 0; i < 8; i += 4)
                {
                    long count = BinaryPrimitives.ReadUInt32LittleEndian(sd.AsSpan(i));
                    // the leading field takes the larger of CodecDelay and block padding
                    long want = i != 0 ? Math.Max(ns, 0) : Math.Min(ns, -initial);
                    if (want != 0 && count == PaddingSamples(want, from))
                        count = i != 0 ? Math.Max(local, 0) : Math.Max(PaddingSamples(initial, to), -Math.Min(local, 0));
                    else count = MathUtil.Rescale(count, to, from);
                    BinaryPrimitives.WriteUInt32LittleEndian(sd.AsSpan(i), (uint)Math.Min(count, uint.MaxValue));
                }
                pkt.SetSideData(PacketSideDataType.SkipSamples, sd);
            }
            // only CodecDelay sets the initial padding
            par.InitialPadding = initialSkip;
            if (delay != 0 && (st.State.SkipSamples != 0 || st.State.CodecInfoNbFrames == 0)) st.State.SkipSamples = initialSkip;
        }
        t.Padding = null;
    }
}
