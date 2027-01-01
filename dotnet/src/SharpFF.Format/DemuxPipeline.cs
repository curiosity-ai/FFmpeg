// Port of the generic demuxing layer of libavformat/demux.c (LGPL-2.1-or-later): ff_read_packet, compute_pkt_fields, parse_packet,
// read_frame_internal, av_read_frame. Stream analysis is in Demux/FindStreamInfo.cs, seeking in Demux/Seek.cs.
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format;

public abstract partial class Demuxer
{
    /// <summary>RELATIVE_TS_BASE: timestamps above it are relative to a not yet known start.</summary>
    internal const long RelativeTsBase = long.MaxValue - (1L << 48);
    internal static bool IsRelative(long ts) => ts > RelativeTsBase - (1L << 48);

    private readonly Stack<Packet> _freePackets = new();
    private PacketQueue? _rawQueue, _parseQueue, _packetBuffer;
    private PacketQueue RawQueue => _rawQueue ??= new(_freePackets);         // raw_packet_buffer
    private PacketQueue ParseQueue => _parseQueue ??= new(_freePackets);     // parse_queue
    private PacketQueue PacketBuffer => _packetBuffer ??= new(_freePackets); // packet_buffer (filled by FindStreamInfo)
    private long _rawQueueBytes;
    private readonly Packet _raw = new();
    /// <summary>data_offset: position of the first packet; the position after ReadHeader unless the demuxer sets it.</summary>
    protected internal long DataOffset;

    /// <summary>probesize: bytes of input FindStreamInfo may consume.</summary>
    protected virtual int ProbeSize => Options.GetInt("probesize", 5_000_000);

    /// <summary>Called by the registry after ReadHeader (tail of avformat_open_input).</summary>
    internal void HeaderDone()
    {
        QueueAttachedPictures();
        if (DataOffset == 0) DataOffset = IO.Position;
        _rawQueueBytes = 0;
        UpdateStreamContexts();
    }

    /// <summary>Must be called when a demuxer changes the parameters of an existing stream after ReadHeader (need_context_update).</summary>
    protected static void ParametersChanged(MediaStream st) => st.State.NeedContextUpdate = true;

    /// <summary>request_probe: the codec is detected from the payload with the registered demuxers' probe functions; score is the minimum.</summary>
    protected static void RequestCodecProbe(MediaStream st, int score = 1) => st.State.RequestProbe = score;

    /// <summary>avformat_queue_attached_pictures.</summary>
    protected internal void QueueAttachedPictures()
    {
        foreach (var st in Streams)
        {
            if ((st.Disposition & Disposition.AttachedPic) == 0 || st.Discard) continue;
            if (st.AttachedPic is not { Size: > 0 } pic)
            {
                Log.Warn($"Attached picture on stream {st.Index} has invalid size, ignoring");
                continue;
            }
            var p = new Packet();
            p.Ref(pic);
            RawQueue.Put(p);
        }
    }

    // ---------------------------------------------------------------- timestamps wrap

    internal static long WrapTimestamp(MediaStream st, long ts)
    {
        var s = st.State;
        if (s.PtsWrapBehavior != 0 && st.PtsWrapBits < 64 && s.PtsWrapReference != FFConst.NoPts && ts != FFConst.NoPts)
        {
            if (s.PtsWrapBehavior > 0 && ts < s.PtsWrapReference) return unchecked(ts + (1L << st.PtsWrapBits));
            if (s.PtsWrapBehavior < 0 && ts >= s.PtsWrapReference) return unchecked(ts - (1L << st.PtsWrapBits));
        }
        return ts;
    }

    /// <summary>The first stream with this id.</summary>
    protected MediaStream? StreamById(int id)
    {
        foreach (var st in Streams) if (st.Id == id) return st;
        return null;
    }

    /// <summary>av_find_program_from_stream.</summary>
    protected MediaProgram? FindProgramFromStream(MediaProgram? last, int stream)
    {
        for (int i = last is null ? 0 : Programs.IndexOf(last) + 1; i < Programs.Count; i++)
            if (Programs[i].StreamIndexes.Contains(stream)) return Programs[i];
        return null;
    }

    private bool UpdateWrapReference(MediaStream st, Packet pkt)
    {
        var sti = st.State;
        long r = pkt.Dts != FFConst.NoPts ? pkt.Dts : pkt.Pts;
        if (sti.PtsWrapReference != FFConst.NoPts || st.PtsWrapBits >= 63 || r == FFConst.NoPts) return false;
        r &= (1L << st.PtsWrapBits) - 1;
        long minute = MathUtil.Rescale(60, st.TimeBase.Den, st.TimeBase.Num), reference = r - minute, range = 1L << st.PtsWrapBits;
        int behavior = r < range - (1L << (st.PtsWrapBits - 3)) || r < range - minute ? 1 : -1;
        var first = FindProgramFromStream(null, st.Index);
        if (first is null)
        {
            var def = Streams[FindDefaultStreamIndex()].State;
            if (def.PtsWrapReference == FFConst.NoPts)
            {
                foreach (var s in Streams)
                    if (FindProgramFromStream(null, s.Index) is null) (s.State.PtsWrapReference, s.State.PtsWrapBehavior) = (reference, behavior);
            }
            else (sti.PtsWrapReference, sti.PtsWrapBehavior) = (def.PtsWrapReference, def.PtsWrapBehavior);
            return true;
        }
        for (var p = first; p is not null; p = FindProgramFromStream(p, st.Index))
            if (p.WrapReference != FFConst.NoPts) { (reference, behavior) = (p.WrapReference, p.WrapBehavior); break; }
        for (var p = first; p is not null; p = FindProgramFromStream(p, st.Index))
        {
            if (p.WrapReference == reference) continue;
            foreach (int i in p.StreamIndexes) (Streams[i].State.PtsWrapReference, Streams[i].State.PtsWrapBehavior) = (reference, behavior);
            (p.WrapReference, p.WrapBehavior) = (reference, behavior);
        }
        return true;
    }

    private void UpdateTimestamps(MediaStream st, Packet pkt)
    {
        var sti = st.State;
        if (UpdateWrapReference(st, pkt) && sti.PtsWrapBehavior < 0)
        {
            if (!IsRelative(sti.FirstDts)) sti.FirstDts = WrapTimestamp(st, sti.FirstDts);
            if (!IsRelative(st.StartTime)) st.StartTime = WrapTimestamp(st, st.StartTime);
            if (!IsRelative(sti.CurDts)) sti.CurDts = WrapTimestamp(st, sti.CurDts);
        }
        pkt.Dts = WrapTimestamp(st, pkt.Dts);
        pkt.Pts = WrapTimestamp(st, pkt.Pts);
    }

    // ---------------------------------------------------------------- ff_read_packet

    private bool ReadRawPacket(Packet pkt)
    {
        pkt.Unref();
        while (true)
        {
            bool queued = RawQueue.Count > 0;
            if (queued)
            {
                var st = Streams[RawQueue[0].StreamIndex];
                if (_rawQueueBytes >= ProbeSize) ProbeCodec(st, null);
                if (st.State.RequestProbe <= 0)
                {
                    RawQueue.TryGet(pkt);
                    _rawQueueBytes -= pkt.Size;
                    return true;
                }
            }
            bool more;
            try { more = ReadPacket(pkt); }
            catch (SharpFFException e) when (queued)
            {
                Log.Verbose($"error while probing a codec: {e.Message}");
                more = false;
            }
            if (!more)
            {
                pkt.Unref();
                if (!queued) return false;
                foreach (var st in Streams)
                    if (st.State.ProbePackets > 0 || st.State.RequestProbe > 0) ProbeCodec(st, null);
                continue;
            }
            if ((uint)pkt.StreamIndex >= (uint)Streams.Count) throw SharpFFException.InvalidData("invalid stream index");
            var s = Streams[pkt.StreamIndex];
            if ((pkt.Flags & PacketFlags.Corrupt) != 0)
            {
                bool drop = (FormatFlags & FormatFlags.DiscardCorrupt) != 0;
                Log.Warn($"Packet corrupt (stream = {pkt.StreamIndex}, dts = {pkt.Dts}){(drop ? ", dropping it" : "")}.");
                if (drop)
                {
                    pkt.Unref();
                    continue;
                }
            }
            UpdateTimestamps(s, pkt);
            ForceCodecId(s);
            if (s.State.RequestProbe <= 0 && RawQueue.Count == 0) return true;
            int size = pkt.Size;
            var q = RawQueue.Put(pkt);
            _rawQueueBytes += size;
            ProbeCodec(s, q);
        }
    }

    /// <summary>video_codec_id etc.: decoders the user chose with the options video_codec, audio_codec, subtitle_codec, data_codec; None if not.</summary>
    private CodecId _videoCodec, _audioCodec, _subtitleCodec, _dataCodec;

    internal void SetForcedCodecs()
    {
        CodecId Find(string option) => !Options.TryGetValue(option, out var name) ? CodecId.None
            : CodecRegistry.FindDecoder(name)?.Id ?? SubtitleRegistry.FindDecoder(name)?.Id ?? CodecDescriptors.FromName(name)?.Id ?? CodecId.None;
        (_videoCodec, _audioCodec, _subtitleCodec, _dataCodec) = (Find("video_codec"), Find("audio_codec"), Find("subtitle_codec"), Find("data_codec"));
    }

    /// <summary>force_codec_ids.</summary>
    private void ForceCodecId(MediaStream st)
    {
        var id = ForcedCodec(st.Par.CodecType);
        if (id != CodecId.None) st.Par.CodecId = id; // the codec context keeps the old one, as in C
    }

    private CodecId ForcedCodec(MediaType type) => type switch
    {
        MediaType.Video => _videoCodec, MediaType.Audio => _audioCodec, MediaType.Subtitle => _subtitleCodec, MediaType.Data => _dataCodec,
        _ => CodecId.None,
    };

    private void ProbeCodec(MediaStream st, Packet? pkt)
    {
        var sti = st.State;
        if (sti.RequestProbe <= 0) return;
        --sti.ProbePackets;
        int before = sti.ProbeSize;
        if (pkt is not null)
        {
            int need = sti.ProbeSize + pkt.Size;
            if (need > sti.ProbeData.Length) Array.Resize(ref sti.ProbeData, Math.Max(need, sti.ProbeData.Length * 2));
            pkt.Data.CopyTo(sti.ProbeData.AsSpan(sti.ProbeSize));
            sti.ProbeSize = need;
        }
        else
        {
            sti.ProbePackets = 0;
            if (sti.ProbeSize == 0) Log.Warn($"nothing to probe for stream {st.Index}");
        }
        bool end = _rawQueueBytes >= ProbeSize || sti.ProbePackets <= 0;
        if (!end && MathUtil.Log2((uint)sti.ProbeSize | 1) == MathUtil.Log2((uint)before | 1)) return;
        int score = SetCodecFromProbeData(st);
        if (st.Par.CodecId != CodecId.None && score > 24 || end)
        {
            sti.ProbeSize = 0;
            sti.ProbeData = [];
            sti.RequestProbe = -1;
            if (st.Par.CodecId == CodecId.None) Log.Warn($"probed stream {st.Index} failed");
        }
        ForceCodecId(st);
    }

    private static (string, CodecId, MediaType)[] ProbeFormats { get; } =
    [
        ("aac", CodecId.Aac, MediaType.Audio), ("ac3", CodecId.Ac3, MediaType.Audio), ("aptx", CodecId.Aptx, MediaType.Audio),
        ("av1", CodecId.Av1, MediaType.Video), ("dra", CodecId.Dra, MediaType.Audio), ("dts", CodecId.Dts, MediaType.Audio), ("dvbsub", CodecId.Dvb_subtitle, MediaType.Subtitle),
        ("dvbtxt", CodecId.Dvb_teletext, MediaType.Subtitle), ("eac3", CodecId.Eac3, MediaType.Audio), ("evc", CodecId.Evc, MediaType.Video), ("h264", CodecId.H264, MediaType.Video),
        ("hevc", CodecId.Hevc, MediaType.Video), ("loas", CodecId.Aac_latm, MediaType.Audio), ("m4v", CodecId.Mpeg4, MediaType.Video), ("mjpeg_2000", CodecId.Jpeg2000, MediaType.Video),
        ("mp3", CodecId.Mp3, MediaType.Audio), ("mpegvideo", CodecId.Mpeg2video, MediaType.Video), ("truehd", CodecId.Truehd, MediaType.Audio),
        ("vvc", CodecId.Vvc, MediaType.Video),
    ];

    private static int SetCodecFromProbeData(MediaStream st)
    {
        var (fmt, score) = FormatRegistry.ProbeData(st.State.ProbeData.AsSpan(0, st.State.ProbeSize));
        if (fmt is null) return 0;
        foreach (var (name, id, type) in ProbeFormats)
        {
            if (fmt.Name != name || type != MediaType.Audio && st.Par.SampleRate != 0 || st.State.RequestProbe > score && st.Par.CodecId != id) continue;
            (st.Par.CodecId, st.Par.CodecType) = (id, type);
            ParametersChanged(st);
            return score;
        }
        return 0;
    }

    // ---------------------------------------------------------------- compute_pkt_fields

    private static void ReduceInt(out int num, out int den, long n, long d)
    {
        var r = Rational.Reduce(n, d);
        (num, den) = (r.Num, r.Den);
    }

    private void ComputeFrameDuration(out int num, out int den, MediaStream st, ParserContext? pc, Packet pkt)
    {
        var sti = st.State;
        var codecRate = sti.Ctx.FrameRate;
        num = den = 0;
        switch (st.Par.CodecType)
        {
            case MediaType.Video:
                bool fields = (sti.CodecProps & CodecProps.Fields) != 0;
                if (st.RealFrameRate.Num != 0 && (pc is null || codecRate.Num == 0)) (num, den) = (st.RealFrameRate.Den, st.RealFrameRate.Num);
                else if ((Flags & DemuxerFlags.NoTimestamps) != 0 && codecRate.Num == 0 && st.AvgFrameRate.Num != 0 && st.AvgFrameRate.Den != 0)
                    (num, den) = (st.AvgFrameRate.Den, st.AvgFrameRate.Num);
                else if (st.TimeBase.Num * 1000L > st.TimeBase.Den) (num, den) = (st.TimeBase.Num, st.TimeBase.Den);
                else if (codecRate.Den * 1000L > codecRate.Num)
                {
                    ReduceInt(out num, out den, codecRate.Den, codecRate.Num * (long)(fields ? 2 : 1));
                    if (pc is not null && pc.RepeatPict != 0) ReduceInt(out num, out den, num * (1L + pc.RepeatPict), den);
                    if (fields && pc is null) num = den = 0;
                }
                break;
            case MediaType.Audio:
                var par = sti.CtxInited ? sti.Ctx : st.Par;
                int size = AudioUtil.FrameDuration(par, pkt.Size);
                if (size > 0 && par.SampleRate > 0) (num, den) = (size, par.SampleRate);
                break;
        }
    }

    private static bool HasDecodeDelayBeenGuessed(MediaStream st)
    {
        var sti = st.State;
        if (st.Par.CodecId != CodecId.H264 || sti.Info is null) return true;
        int delay = sti.Ctx.VideoDelay;
        if (delay != 0 && sti.Decoder?.NumReorderFrames == delay) return true;
        return sti.NbDecodedFrames >= (delay < 3 ? 7 : delay < 4 ? 18 : 20);
    }

    private static bool OneInOneOut(CodecId id) => id is not (CodecId.H264 or CodecId.Hevc or CodecId.Vvc or CodecId.Imm6);

    private static long SelectFromPtsBuffer(MediaStream st, ReadOnlySpan<long> buffer, long dts)
    {
        var sti = st.State;
        if (!OneInOneOut(st.Par.CodecId))
        {
            int delay = Math.Min(sti.Ctx.VideoDelay, StreamState.MaxReorderDelay);
            if (dts == FFConst.NoPts)
            {
                long best = long.MaxValue;
                for (int i = 0; i < delay; i++)
                {
                    if (sti.PtsReorderErrorCount[i] == 0) continue;
                    long score = sti.PtsReorderError[i] / sti.PtsReorderErrorCount[i];
                    if (score < best) (best, dts) = (score, buffer[i]);
                }
            }
            else
            {
                for (int i = 0; i < delay; i++)
                {
                    if (buffer[i] == FFConst.NoPts) continue;
                    ulong diff = buffer[i] < dts ? unchecked((ulong)dts - (ulong)buffer[i]) : unchecked((ulong)buffer[i] - (ulong)dts);
                    ref long err = ref sti.PtsReorderError[i];
                    err = diff > (ulong)(long.MaxValue - err) ? long.MaxValue : (long)diff + err;
                    if (++sti.PtsReorderErrorCount[i] > 250)
                    {
                        err >>= 1;
                        sti.PtsReorderErrorCount[i] >>= 1;
                    }
                }
            }
        }
        return dts == FFConst.NoPts ? buffer[0] : dts;
    }

    private static void InsertPts(Span<long> buffer, long pts, int delay)
    {
        buffer[0] = pts;
        for (int i = 0; i < delay && buffer[i] > buffer[i + 1]; i++) (buffer[i], buffer[i + 1]) = (buffer[i + 1], buffer[i]);
    }

    /// <summary>All packets that were read but not returned yet: packet_buffer followed by parse_queue.</summary>
    private int BufferedCount => PacketBuffer.Count + ParseQueue.Count;
    private Packet Buffered(int i) => i < PacketBuffer.Count ? PacketBuffer[i] : ParseQueue[i - PacketBuffer.Count];

    private void UpdateDtsFromPts(MediaStream st, int from)
    {
        int delay = st.State.Ctx.VideoDelay;
        Span<long> buffer = stackalloc long[StreamState.MaxReorderDelay + 1];
        buffer.Fill(FFConst.NoPts);
        for (int i = from; i < BufferedCount; i++)
        {
            var p = Buffered(i);
            if (p.StreamIndex != st.Index || p.Pts == FFConst.NoPts || delay > StreamState.MaxReorderDelay) continue;
            InsertPts(buffer, p.Pts, delay);
            p.Dts = SelectFromPtsBuffer(st, buffer, p.Dts);
        }
    }

    private protected static long SatAdd(long a, long b)
    {
        long r = unchecked(a + b);
        return ((a ^ r) & (b ^ r)) < 0 ? a < 0 ? long.MinValue : long.MaxValue : r;
    }

    private protected static long SatSub(long a, long b)
    {
        long r = unchecked(a - b);
        return ((a ^ b) & (a ^ r)) < 0 ? a < 0 ? long.MinValue : long.MaxValue : r;
    }

    private void UpdateInitialTimestamps(MediaStream st, long dts, long pts, Packet pkt)
    {
        var sti = st.State;
        if (sti.FirstDts != FFConst.NoPts || dts == FFConst.NoPts || sti.CurDts == FFConst.NoPts || sti.CurDts < int.MinValue + RelativeTsBase ||
            dts < int.MinValue + (sti.CurDts - RelativeTsBase) || IsRelative(dts)) return;
        sti.FirstDts = dts - (sti.CurDts - RelativeTsBase);
        sti.CurDts = dts;
        long shift = unchecked(sti.FirstDts - RelativeTsBase);
        if (IsRelative(pts)) pts = unchecked(pts + shift);
        bool audio = st.Par.CodecType == MediaType.Audio;
        long Skip() => MathUtil.RescaleQ(sti.SkipSamples, new(1, st.Par.SampleRate), st.TimeBase);
        for (int i = 0; i < BufferedCount; i++)
        {
            var p = Buffered(i);
            if (p.StreamIndex != st.Index) continue;
            if (IsRelative(p.Pts)) p.Pts = unchecked(p.Pts + shift);
            if (IsRelative(p.Dts)) p.Dts = unchecked(p.Dts + shift);
            if (st.StartTime == FFConst.NoPts && p.Pts != FFConst.NoPts)
            {
                st.StartTime = p.Pts;
                if (audio && st.Par.SampleRate != 0) st.StartTime = SatAdd(st.StartTime, Skip());
            }
        }
        if (HasDecodeDelayBeenGuessed(st)) UpdateDtsFromPts(st, 0);
        if (st.StartTime == FFConst.NoPts)
        {
            if (audio || (pkt.Flags & PacketFlags.Discard) == 0) st.StartTime = pts;
            if (audio && st.Par.SampleRate != 0) st.StartTime = SatAdd(st.StartTime, Skip());
        }
    }

    private void UpdateInitialDurations(MediaStream st, long duration)
    {
        var sti = st.State;
        long curDts = RelativeTsBase;
        int n = BufferedCount, i = 0;
        if (sti.FirstDts != FFConst.NoPts)
        {
            if (sti.UpdateInitialDurationsDone) return;
            sti.UpdateInitialDurationsDone = true;
            curDts = sti.FirstDts;
            for (; i < n; i++)
            {
                var p = Buffered(i);
                if (p.StreamIndex != st.Index) continue;
                if (p.Pts != p.Dts || p.Dts != FFConst.NoPts || p.Duration != 0) break;
                curDts = unchecked(curDts - duration);
            }
            if (i == n || Buffered(i).Dts != sti.FirstDts) return;
            i = 0;
            sti.FirstDts = curDts;
        }
        else if (sti.CurDts != RelativeTsBase) return;
        for (; i < n; i++)
        {
            var p = Buffered(i);
            if (p.StreamIndex != st.Index) continue;
            if ((p.Pts == p.Dts || p.Pts == FFConst.NoPts) && (p.Dts == FFConst.NoPts || p.Dts == sti.FirstDts || p.Dts == RelativeTsBase) &&
                p.Duration == 0 && SatAdd(curDts, duration) == unchecked(curDts + duration))
            {
                p.Dts = curDts;
                if (sti.Ctx.VideoDelay == 0) p.Pts = curDts;
                p.Duration = duration;
            }
            else break;
            curDts = p.Dts + p.Duration;
        }
        if (i == n) sti.CurDts = curDts;
    }

    /// <summary>av_add_stable with an increment of one inc_tb.</summary>
    private static long AddStable(Rational tsTb, long ts, Rational inc)
    {
        long m = inc.Num * (long)tsTb.Den, d = inc.Den * (long)tsTb.Num;
        if (d == 0) return ts;
        if (m % d == 0 && ts <= long.MaxValue - m / d) return ts + m / d;
        if (m < d) return ts;
        long old = MathUtil.RescaleQ(ts, tsTb, inc), oldTs = MathUtil.RescaleQ(old, inc, tsTb);
        if (old is long.MaxValue or FFConst.NoPts || oldTs == FFConst.NoPts) return ts;
        return SatAdd(MathUtil.RescaleQ(old + 1, inc, tsTb), ts - oldTs);
    }

    private static long DurationInTimeBase(MediaStream st, int num, int den) =>
        MathUtil.RescaleRnd(1, num * (long)st.TimeBase.Den, den * (long)st.TimeBase.Num, Rounding.Down);

    private void ComputePacketFields(MediaStream st, ParserContext? pc, Packet pkt, long nextDts, long nextPts)
    {
        const long none = FFConst.NoPts;
        var sti = st.State;
        var ctx = sti.Ctx;
        bool oneInOneOut = OneInOneOut(st.Par.CodecId);
        if ((FormatFlags & FormatFlags.NoFillIn) != 0) return;
        if (st.Par.CodecType == MediaType.Video && pkt.Dts != none)
        {
            if (pkt.Dts == pkt.Pts && sti.LastDtsForOrderCheck != none)
            {
                if (sti.LastDtsForOrderCheck <= pkt.Dts) sti.DtsOrdered++;
                else
                {
                    if (sti.DtsMisordered == 0) Log.Warn($"DTS {pkt.Dts} < {sti.LastDtsForOrderCheck} out of order");
                    sti.DtsMisordered++;
                }
                if (sti.DtsOrdered + sti.DtsMisordered > 250)
                {
                    sti.DtsOrdered >>= 1;
                    sti.DtsMisordered >>= 1;
                }
            }
            sti.LastDtsForOrderCheck = pkt.Dts;
            if (sti.DtsOrdered < 8 * sti.DtsMisordered && pkt.Dts == pkt.Pts) pkt.Dts = none;
        }
        if ((FormatFlags & FormatFlags.IgnoreDts) != 0 && pkt.Pts != none) pkt.Dts = none;
        if (pc?.Parser.PictureType == PictureType.B && ctx.VideoDelay == 0) ctx.VideoDelay = 1;
        int delay = ctx.VideoDelay;
        bool delayed = delay != 0 && pc is not null && pc.Parser.PictureType != PictureType.B;

        if (pkt.Pts != none && pkt.Dts != none && st.PtsWrapBits < 63 && pkt.Dts > long.MinValue + (1L << st.PtsWrapBits) &&
            pkt.Dts - (1L << (st.PtsWrapBits - 1)) > pkt.Pts)
        {
            if (IsRelative(sti.CurDts) || pkt.Dts - (1L << (st.PtsWrapBits - 1)) > sti.CurDts) pkt.Dts -= 1L << st.PtsWrapBits;
            else pkt.Pts += 1L << st.PtsWrapBits;
        }
        if (delay == 1 && pkt.Dts == pkt.Pts && pkt.Dts != none && delayed && Name is not ("mov,mp4,m4a,3gp,3g2,mj2" or "flv")) pkt.Dts = none;

        var duration = new Rational(unchecked((int)pkt.Duration), 1) * st.TimeBase;
        if (pkt.Duration <= 0)
        {
            ComputeFrameDuration(out int num, out int den, st, pc, pkt);
            if (den != 0 && num != 0)
            {
                duration = new(num, den);
                pkt.Duration = DurationInTimeBase(st, num, den);
            }
        }
        if (pkt.Duration > 0 && BufferedCount > 0) UpdateInitialDurations(st, pkt.Duration);

        if (pc is not null && st.NeedParsing == ParseMode.Timestamps && pkt.Size > 0)
        {
            long offset = MathUtil.Rescale(pc.Offset, pkt.Duration, pkt.Size);
            if (pkt.Pts != none) pkt.Pts += offset;
            if (pkt.Dts != none) pkt.Dts += offset;
        }
        if (pkt.Dts != none && pkt.Pts != none && pkt.Pts > pkt.Dts) delayed = true;

        if ((delay == 0 || delay == 1 && pc is not null) && oneInOneOut)
        {
            if (delayed)
            {
                if (pkt.Dts == none) pkt.Dts = sti.LastIpPts;
                UpdateInitialTimestamps(st, pkt.Dts, pkt.Pts, pkt);
                if (pkt.Dts == none) pkt.Dts = sti.CurDts;
                if (sti.LastIpDuration == 0 && (ulong)pkt.Duration <= int.MaxValue) sti.LastIpDuration = (int)pkt.Duration;
                if (pkt.Dts != none) sti.CurDts = SatAdd(pkt.Dts, sti.LastIpDuration);
                if (pkt.Dts != none && pkt.Pts == none && sti.LastIpDuration > 0 && unchecked((ulong)sti.CurDts - (ulong)nextDts + 1) <= 2 &&
                    nextDts != nextPts && nextPts != none) pkt.Pts = nextDts;
                if ((ulong)pkt.Duration <= int.MaxValue) sti.LastIpDuration = (int)pkt.Duration;
                sti.LastIpPts = pkt.Pts;
            }
            else if (pkt.Pts != none || pkt.Dts != none || pkt.Duration > 0)
            {
                if (pkt.Pts == none) pkt.Pts = pkt.Dts;
                UpdateInitialTimestamps(st, pkt.Pts, pkt.Pts, pkt);
                if (pkt.Pts == none) pkt.Pts = sti.CurDts;
                pkt.Dts = pkt.Pts;
                if (pkt.Pts != none && duration.Num >= 0) sti.CurDts = AddStable(st.TimeBase, pkt.Pts, duration);
            }
        }
        if (pkt.Pts != none && delay <= StreamState.MaxReorderDelay)
        {
            InsertPts(sti.PtsBuffer, pkt.Pts, delay);
            if (HasDecodeDelayBeenGuessed(st)) pkt.Dts = SelectFromPtsBuffer(st, sti.PtsBuffer, pkt.Dts);
        }
        if (!oneInOneOut) UpdateInitialTimestamps(st, pkt.Dts, pkt.Pts, pkt);
        if (pkt.Dts > sti.CurDts) sti.CurDts = pkt.Dts;
        if (st.Par.CodecType == MediaType.Data || CodecDescriptors.TryGet(st.Par.CodecId) is { } d && (d.Type is not (MediaType.Video or MediaType.Audio) || (d.Props & CodecProps.IntraOnly) != 0)) pkt.Flags |= PacketFlags.Key;
    }

    // ---------------------------------------------------------------- parse_packet

    private static long TsToSamples(MediaStream st, long ts) => MathUtil.Rescale(ts, st.TimeBase.Num * (long)st.Par.SampleRate, st.TimeBase.Den);
    private static long SamplesToTs(MediaStream st, long n, Rounding r) => MathUtil.RescaleRnd(n, st.TimeBase.Den, st.TimeBase.Num * (long)st.Par.SampleRate, r);

    private static int EndTrimPadding(MediaStream st, Packet pkt, long minDuration)
    {
        var sti = st.State;
        long pts = pkt.Pts;
        if (sti.FirstDiscardSample == 0 || pts == FFConst.NoPts || st.Par.SampleRate <= 0) return 0;
        long duration = Math.Max(minDuration, TsToSamples(st, pkt.Duration));
        if (duration <= 0) return 0;
        long sample = TsToSamples(st, pts - (IsRelative(pts) ? RelativeTsBase : 0)), end = SatAdd(sample, duration);
        if (end < sti.FirstDiscardSample || sample >= sti.LastDiscardSample) return 0;
        if ((long)st.TimeBase.Num * st.Par.SampleRate > st.TimeBase.Den && sti.FirstDiscardSample > sample)
        {
            long samplesLeft = sti.FirstDiscardSample - sample, ticksLeft = SamplesToTs(st, samplesLeft, Rounding.NearInf);
            if (SamplesToTs(st, duration, Rounding.Down) <= ticksLeft)
                return pkt.Duration > ticksLeft && minDuration > samplesLeft ? (int)(minDuration - samplesLeft) : 0;
        }
        return (int)Math.Min(end - sti.FirstDiscardSample, duration);
    }

    /// <summary>Applies what the parser learned to the codec context, as C parsers write to avctx directly.</summary>
    private static void ApplyParserParameters(StreamState sti)
    {
        if (sti.Parser!.Parser.Par is not { } p) return;
        var c = sti.Ctx;
        if (p.CodecId != CodecId.None) c.CodecId = p.CodecId;
        // the ADTS parser leaves the profile alone once it is known; the decoder may have found HE-AAC
        if (p.Profile != -99 && (c.CodecId != CodecId.Aac || c.Profile == -99)) c.Profile = p.Profile;
        if (p.Level != -99) c.Level = p.Level;
        if (p.BitRate > 0) c.BitRate = p.BitRate;
        if (c.CodecType == MediaType.Audio)
        {
            if (p.SampleRate > 0) c.SampleRate = p.SampleRate;
            // an unspecified layout of the same size is what the parser was configured with, before the decoder found a better one
            if (p.ChannelLayout.Channels > 0 && (p.ChannelLayout.Order != ChannelOrder.Unspecified || p.ChannelLayout.Channels != c.ChannelLayout.Channels)) c.ChannelLayout = p.ChannelLayout;
            if (p.FrameSize > 0) c.FrameSize = p.FrameSize;
            c.AudioServiceType = p.AudioServiceType;
            if (p.SampleFormat != SampleFormat.None && c.SampleFormat == SampleFormat.None) c.SampleFormat = p.SampleFormat;
            if (p.BitsPerRawSample > 0 && c.BitsPerRawSample == 0) c.BitsPerRawSample = p.BitsPerRawSample;
            return;
        }
        if (p.Width > 0 && c.Width <= 0) c.Width = p.Width;
        if (p.Height > 0 && c.Height <= 0) c.Height = p.Height;
        if (p.FieldOrder != FieldOrder.Unknown && c.FieldOrder == FieldOrder.Unknown) c.FieldOrder = p.FieldOrder;
        if (p.FrameRate.Num > 0) c.FrameRate = p.FrameRate;
        if (p.PixelFormat != PixelFormat.None && c.CodecId is CodecId.Av1 or CodecId.Lcevc) c.PixelFormat = p.PixelFormat; // of the decoder in C
        if (p.VideoDelay > 0 || c.CodecId == CodecId.Mpeg4 && sti.Parser.Parser.PictureType != PictureType.None) c.VideoDelay = p.VideoDelay;
        bool vvc = c.CodecId == CodecId.Vvc && p.ColorRange != ColorRange.Unspecified;
        if (vvc || p.CodecId is CodecId.Av1 or CodecId.Apv or CodecId.Jpegxl or CodecId.Jpegxl_anim) // the only parsers that set these
        {
            if (!vvc && p.CodecId != CodecId.Av1) c.ChromaLocation = p.ChromaLocation;
            if (!vvc && p.SampleAspectRatio.Den != 0) c.SampleAspectRatio = p.SampleAspectRatio;
            (c.ColorSpace, c.ColorPrimaries, c.ColorTransfer, c.ColorRange) = (p.ColorSpace, p.ColorPrimaries, p.ColorTransfer, p.ColorRange);
        }
    }

    private enum ParseInput { Packet, Eof, Extradata }

    private void ParsePacket(Packet pkt, MediaStream st, ParseInput mode)
    {
        var sti = st.State;
        var parser = sti.Parser!;
        var o = sti.ParsePkt;
        bool flush = mode != ParseInput.Packet, gotOutput = flush, consumedSideData = false;
        var data = (ReadOnlySpan<byte>)pkt.Data;
        bool audio = st.Par.CodecType == MediaType.Audio;

        if (data.IsEmpty && !flush && parser.CompleteFrames)
        {
            ComputePacketFields(st, parser, pkt, pkt.Dts, pkt.Pts);
            if (st.Par.CodecId == CodecId.Theora) ParseQueue.Put(pkt);
        }
        if (pkt.GetSideData(PacketSideDataType.NewExtradata) is { } newExtra)
        {
            var par = sti.Ctx.Clone();
            par.ExtraData = newExtra;
            parser.Parser.Configure(par);
        }
        byte[]? trim = pkt.Duration > 0 && audio ? pkt.GetSideData(PacketSideDataType.SkipSamples) : null;
        if (trim is { Length: < 10 }) trim = null;
        uint trimStart = trim is null ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(trim), trimEnd = trim is null ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(trim.AsSpan(4));
        bool split = false;
        long first = 0, end = 0, samples = 0, pos = 0;
        int stalls = 0;

        while (!data.IsEmpty || flush && gotOutput)
        {
            long nextPts = pkt.Pts, nextDts = pkt.Dts;
            var flags = pkt.Flags & (PacketFlags.Discard | PacketFlags.Corrupt);
            int len = parser.Parse(data, pkt.Pts, pkt.Dts, pkt.Position, flags, out var frameFlags, out var frame);
            ApplyParserParameters(sti);
            long packetOffset = parser.PacketOffset;
            pkt.Pts = pkt.Dts = FFConst.NoPts;
            pkt.Position = -1;
            data = data[len..];
            gotOutput = !frame.IsEmpty;
            if (len == 0 && !gotOutput && ++stalls > 16 && !data.IsEmpty) throw SharpFFException.InvalidData("parser made no progress");

            if (pkt.SideData is not null && o.SideData is null && !sti.ParseSkipFiltered &&
                (trim is null || !gotOutput || parser.FrameOffset >= packetOffset))
            {
                if (trim is not null && gotOutput && !data.IsEmpty && parser.FrameOffset == packetOffset &&
                    sti.Ctx.SampleRate > 0 && parser.Parser.Duration > 0 && trimEnd != 0)
                {
                    first = trimStart;
                    samples = MathUtil.RescaleQ(pkt.Duration, st.TimeBase, new(1, sti.Ctx.SampleRate));
                    if (samples > first)
                    {
                        split = true;
                        end = samples - trimEnd;
                    }
                }
                if (!consumedSideData && !split)
                {
                    consumedSideData = true;
                    o.SideData = pkt.SideData;
                }
                else foreach (var sd in pkt.SideData)
                {
                    bool skip = sd.Type == PacketSideDataType.SkipSamples && sd.Data.Length >= 10;
                    if (skip && split) continue;
                    if (skip && BinaryPrimitives.ReadUInt32LittleEndian(sd.Data.AsSpan(4)) == 0)
                    {
                        sti.ParseSkipFiltered = !gotOutput;
                        continue;
                    }
                    if (!skip)
                    {
                        o.SetSideData(sd); // shared, side data is never modified in place
                        continue;
                    }
                    var copy = (byte[])sd.Data.Clone();
                    copy.AsSpan(0, 4).Clear();
                    copy[8] = 0;
                    o.SetSideData(sd.Type, copy);
                }
            }
            if (split)
            {
                long start = pos;
                pos = gotOutput ? pos + parser.Parser.Duration : samples;
                if (pos <= first || start >= end) o.Flags |= PacketFlags.Discard;
                else if (start < first || pos > end)
                    o.SetSideData(PacketSideDataType.SkipSamples, SkipSamplesData((uint)Math.Max(first - start, 0), (uint)Math.Max(pos - end, 0),
                        start < first ? trim![8] : (byte)0, pos > end ? trim![9] : (byte)0));
                sti.ParseSkipFiltered = !gotOutput;
            }
            if (!gotOutput) continue;
            sti.ParseSkipFiltered = false;

            if (((ReadOnlySpan<byte>)pkt.Data).Overlaps(frame, out int at) && at + frame.Length == pkt.Size) o.RefTail(pkt, at);
            else o.CopyFrom(frame);

            o.Duration = parser.CompleteFrames ? pkt.Duration : 0;
            if (audio)
            {
                if (sti.Ctx.SampleRate > 0 && o.Duration == 0 && parser.Parser.Duration > 0)
                    o.Duration = MathUtil.RescaleQRnd(parser.Parser.Duration, new(1, sti.Ctx.SampleRate), st.TimeBase, Rounding.Down);
                flags = flags & ~PacketFlags.Discard | frameFlags & PacketFlags.Discard;
            }
            else if (st.Par.CodecId == CodecId.Gif && parser.Parser.Duration != 0) o.Duration = parser.Parser.Duration;

            (o.StreamIndex, o.Pts, o.Dts, o.Position) = (st.Index, parser.Pts, parser.Dts, parser.Pos);
            o.Flags |= mode == ParseInput.Extradata ? frameFlags : flags;
            if (parser.CompleteFrames) o.Flags |= pkt.Flags & PacketFlags.Disposable;
            if (st.NeedParsing == ParseMode.FullRaw) o.Position = parser.FrameOffset;
            var (key, type) = (parser.Parser.IsKey, parser.Parser.PictureType);
            if (key == true || key is null && (type == PictureType.I || type == PictureType.None && pkt.IsKey)) o.Flags |= PacketFlags.Key;

            ComputePacketFields(st, parser, o, nextDts, nextPts);
            ParseQueue.Put(o);
        }
        if (flush) sti.CloseParser();
        if (consumedSideData) pkt.SideData = null;
        pkt.Unref();
    }

    /// <summary>AV_PKT_DATA_SKIP_SAMPLES payload.</summary>
    internal static byte[] SkipSamplesData(uint start, uint end, byte startReason = 0, byte endReason = 0)
    {
        var d = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(d, start);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), end);
        (d[8], d[9]) = (startReason, endReason);
        return d;
    }

    // ---------------------------------------------------------------- read_frame_internal

    private void UpdateContext(MediaStream st, bool closeParser)
    {
        var sti = st.State;
        if (sti.Decoder is not null)
        {
            CloseDecoder(sti);
            if (sti.Info is not null) sti.Info.FoundDecoder = 0;
        }
        if (sti.Parser is not null && (closeParser || sti.Ctx.CodecId != st.Par.CodecId)) sti.CloseParser();
        sti.Ctx = st.Par.Clone();
        sti.CodecProps = CodecDescriptors.TryGet(st.Par.CodecId)?.Props ?? 0;
        sti.NeedContextUpdate = false;
        sti.Parser?.Parser.Configure(sti.Ctx);
    }

    private void UpdateStreamContexts()
    {
        foreach (var st in Streams) if (st.State.NeedContextUpdate) UpdateContext(st, false);
    }

    private void CreateParser(MediaStream st)
    {
        if ((FormatFlags & FormatFlags.NoParse) != 0) return;
        var sti = st.State;
        sti.ParseSkipFiltered = false;
        if (ParserRegistry.Create(st.Par.CodecId) is { } p)
        {
            p.Configure(sti.Ctx);
            sti.Parser = new(p) { CompleteFrames = st.NeedParsing == ParseMode.Headers, UseCodecTimestamps = st.NeedParsing == ParseMode.FullRaw };
        }
        else if (st.NeedParsing != ParseMode.None && !sti.ParserMissingLogged)
        {
            sti.ParserMissingLogged = true;
            Log.Verbose($"parser not found for codec {CodecDescriptors.GetName(st.Par.CodecId)}, packets or times may be invalid.");
        }
    }

    private bool ReadFrameInternal(Packet pkt)
    {
        bool got = false, ok = true;
        SharpFFException? error = null;
        while (!got && ParseQueue.Count == 0)
        {
            try { ok = ReadRawPacket(pkt); }
            catch (SharpFFException e)
            {
                pkt.Unref();
                (ok, error) = (false, e); // reported after the packets that the parsers still hold
            }
            if (!ok)
            {
                UpdateStreamContexts();
                for (int i = 0; i < Streams.Count; i++)
                    if (Streams[i] is { NeedParsing: not ParseMode.None, State.Parser: not null } s) ParsePacket(pkt, s, ParseInput.Eof);
                break;
            }
            var st = Streams[pkt.StreamIndex];
            var sti = st.State;
            st.NewPackets = true;
            bool newExtradata = pkt.GetSideData(PacketSideDataType.NewExtradata) is not null;
            if (newExtradata)
            {
                sti.NeedContextUpdate = true;
                if (sti.Parser is { CompleteFrames: false } && st.NeedParsing != ParseMode.None && sti.Ctx.CodecId == st.Par.CodecId)
                {
                    using var empty = new Packet();
                    ParsePacket(empty, st, ParseInput.Extradata);
                }
            }
            if (sti.NeedContextUpdate)
            {
                UpdateContext(st, newExtradata);
                if (sti.Ctx.ExtraData.Length == 0)
                {
                    sti.ExtractInited = false;
                    TryExtractExtradata(st, pkt);
                }
            }
            if (pkt.Pts != FFConst.NoPts && pkt.Dts != FFConst.NoPts && pkt.Pts < pkt.Dts)
                Log.Warn($"Invalid timestamps stream={pkt.StreamIndex}, pts={pkt.Pts}, dts={pkt.Dts}, size={pkt.Size}");
            if (st.NeedParsing != ParseMode.None && sti.Parser is null)
            {
                CreateParser(st);
                if (sti.Parser is null && (FormatFlags & FormatFlags.NoParse) == 0) st.NeedParsing = ParseMode.None;
            }
            bool key = pkt.IsKey;
            if (st.NeedParsing == ParseMode.None || sti.Parser is null)
            {
                ComputePacketFields(st, null, pkt, FFConst.NoPts, FFConst.NoPts);
                key = pkt.IsKey;
                AddGenericIndex(st, pkt);
                got = true;
            }
            else if (!st.Discard)
            {
                ParsePacket(pkt, st, ParseInput.Packet);
                key = false; // the packet has been emptied, as in C
                (st.Par.SampleRate, st.Par.BitRate, st.Par.ChannelLayout, st.Par.CodecId) = (sti.Ctx.SampleRate, sti.Ctx.BitRate, sti.Ctx.ChannelLayout, sti.Ctx.CodecId);
            }
            else pkt.Unref();
            if (key) sti.SkipToKeyframe = false;
            if (sti.SkipToKeyframe)
            {
                pkt.Unref();
                got = false;
            }
        }
        if (got && ParseQueue.Count > 0)
        {
            ParseQueue.Put(pkt);
            got = false;
        }
        if (!got && ParseQueue.TryGet(pkt)) ok = true;
        if (ok) InjectSkipSamples(pkt);
        else if (error is not null) throw error;
        return ok;
    }

    private void InjectSkipSamples(Packet pkt)
    {
        var st = Streams[pkt.StreamIndex];
        var sti = st.State;
        var par = st.Par;
        int discard = EndTrimPadding(st, pkt, par.FrameSize);
        if (sti.SeekDiscard)
        {
            if (par.CodecType == MediaType.Audio && par.SampleRate > 0)
            {
                bool first = pkt.Dts != FFConst.NoPts && sti.FirstDts != FFConst.NoPts && pkt.Dts <= sti.FirstDts;
                bool priming = pkt.Pts != FFConst.NoPts && st.StartTime != FFConst.NoPts && pkt.Pts < st.StartTime;
                long skip = priming ? TsToSamples(st, st.StartTime - pkt.Pts) : 0;
                if (first)
                {
                    if (par.InitialPadding > 0) skip = par.InitialPadding;
                }
                else if (sti.SeekPreroll && !(sti.SeekToStart && pkt.Pts != FFConst.NoPts && !priming)) skip = Math.Max(skip, par.SeekPreroll);
                sti.SkipSamples = Math.Max(sti.SkipSamples, (int)Math.Min(skip, int.MaxValue));
            }
            sti.SeekDiscard = false;
        }
        if (sti.StartSkipSamples != 0 && pkt.Pts is 0 or RelativeTsBase) sti.SkipSamples = (int)sti.StartSkipSamples;
        sti.SkipSamples = Math.Max(0, sti.SkipSamples);
        if (sti.SkipSamples == 0 && discard == 0) return;
        byte r8 = 0, r9 = 0;
        if (pkt.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } p)
        {
            sti.SkipSamples = Math.Max(sti.SkipSamples, BinaryPrimitives.ReadInt32LittleEndian(p));
            discard = (int)Math.Max((uint)discard, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(4)));
            (r8, r9) = (p[8], p[9]);
        }
        pkt.SetSideData(PacketSideDataType.SkipSamples, SkipSamplesData((uint)sti.SkipSamples, (uint)discard, r8, r9));
        sti.SkipSamples = 0;
    }

    private void AddGenericIndex(MediaStream st, Packet pkt)
    {
        if ((Flags & DemuxerFlags.GenericIndex) == 0 || !pkt.IsKey || pkt.Dts == FFConst.NoPts) return;
        AddIndexEntry(st, pkt.Position, pkt.Dts, 0, 0, IndexFlags.Keyframe);
    }

    /// <summary>ff_reduce_index + av_add_index_entry.</summary>
    protected static int AddIndexEntry(MediaStream st, long pos, long ts, int size, int distance, IndexFlags flags)
    {
        st.State.Index.Reduce();
        return st.State.Index.Add(pos, WrapTimestamp(st, ts), size, distance, flags);
    }

    /// <summary>av_compare_mod.</summary>
    private static long CompareMod(long a, long b, ulong mod)
    {
        long c = unchecked((long)((ulong)a - (ulong)b & mod - 1));
        return c > (long)(mod >> 1) ? unchecked(c - (long)mod) : c;
    }

    /// <summary>The part of av_read_frame for AVFMT_FLAG_GENPTS: reads ahead until the next dts of the stream gives a missing pts.</summary>
    private bool ReadWithPts(Packet pkt)
    {
        const long none = FFConst.NoPts;
        for (bool eof = false; ;)
        {
            if (PacketBuffer.Count > 0)
            {
                var next = PacketBuffer[0];
                var st = Streams[next.StreamIndex];
                if (next.Dts != none)
                {
                    ulong mod = 2UL << (st.PtsWrapBits - 1);
                    long lastDts = next.Dts;
                    for (int i = 0; i < PacketBuffer.Count && next.Pts == none; i++)
                    {
                        var p = PacketBuffer[i];
                        if (p.StreamIndex != next.StreamIndex || CompareMod(next.Dts, p.Dts, mod) >= 0) continue;
                        if (CompareMod(p.Pts, p.Dts, mod) != 0) next.Pts = p.Dts; // not a B-frame
                        if (lastDts != none) lastDts = p.Dts;
                    }
                    if (eof && next.Pts == none && lastDts != none) next.Pts = lastDts + next.Duration;
                }
                if (!(next.Pts == none && !st.Discard && next.Dts != none && !eof)) return PacketBuffer.TryGet(pkt);
            }
            if (ReadFrameInternal(pkt)) PacketBuffer.Put(pkt);
            else if (PacketBuffer.Count > 0) eof = true;
            else return false;
        }
    }

    /// <summary>av_read_frame: next complete frame with completed timestamps; false at end of file.</summary>
    public bool ReadFrame(Packet pkt)
    {
        if ((FormatFlags & FormatFlags.GenPts) != 0 ? !ReadWithPts(pkt) : !PacketBuffer.TryGet(pkt) && !ReadFrameInternal(pkt)) return false;
        AddGenericIndex(Streams[pkt.StreamIndex], pkt);
        if (IsRelative(pkt.Dts)) pkt.Dts -= RelativeTsBase;
        if (IsRelative(pkt.Pts)) pkt.Pts -= RelativeTsBase;
        return true;
    }
}

/// <summary>ff_raw_*_read_header + ff_raw_read_partial_packet: reads an elementary stream in chunks and relies on the codec parser.</summary>
public class RawEsDemuxer(MediaType type, CodecId id, int chunk = 1024) : Demuxer
{
    public override DemuxerFlags Flags => DemuxerFlags.NoTimestamps | DemuxerFlags.GenericIndex | (Name == "m4v" ? DemuxerFlags.TsDiscont : 0);
    private int _size;

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (type, id, ParseMode.FullRaw);
        if (type == MediaType.Audio) st.StartTime = 0;
        else if (type == MediaType.Video)
        {
            st.AvgFrameRate = Options.TryGetValue("framerate", out var s) ? ParseUtils.VideoRate(s) : new Rational(25, 1);
            st.SetTimeBase(1, 1200000);
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_size == 0) _size = Options.Int("raw_packet_size", chunk, 1);
        if (!IO.ReadPacket(pkt, _size)) return false;
        pkt.Flags &= ~PacketFlags.Corrupt; // ff_raw_read_partial_packet does not mark short reads
        pkt.StreamIndex = 0;
        return true;
    }
}
