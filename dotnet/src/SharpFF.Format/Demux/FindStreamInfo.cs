// Port of avformat_find_stream_info and its helpers from libavformat/demux.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format;

public abstract partial class Demuxer
{
    private const long AvTimeBase = FFConst.TimeBase;

    /// <summary>rescale_probed_trims: called when probing changed the sample rate the demuxer had set.</summary>
    protected virtual void RescaleProbedTrims(MediaStream st, int oldSampleRate) { }

    /// <summary>Packets read during probing and not returned yet; for RescaleProbedTrims.</summary>
    protected IEnumerable<Packet> BufferedPackets()
    {
        for (int i = 0; i < BufferedCount; i++) yield return Buffered(i);
    }

    private void TryExtractExtradata(MediaStream st, Packet pkt)
    {
        var sti = st.State;
        if (!sti.ExtractInited)
        {
            sti.ExtractSupported = ExtractExtradata.Supports(st.Par.CodecId);
            sti.ExtractInited = true;
        }
        if (sti.ExtractSupported && ExtractExtradata.ExtractStrict(st.Par.CodecId, pkt.Data) is { } e) sti.Ctx.ExtraData = e;
    }

    private SharpFFException? _readError;

    /// <summary>avformat_find_stream_info fails with the last read error, which ffmpeg and ffprobe only care about if there is no stream.</summary>
    internal void ThrowIfNoStreams()
    {
        if (Streams.Count == 0 && _readError is { } e) throw e;
    }

    /// <summary>An error while probing only ends the analysis; the caller sees it again when it reads on.</summary>
    private bool TryReadFrameInternal(Packet pkt)
    {
        try
        {
            if (ReadFrameInternal(pkt)) return true;
            _readError = new(ErrorCode.EndOfFile, $"{Url}: End of file");
            return false;
        }
        catch (SharpFFException e)
        {
            _readError = e;
            Log.Verbose($"probing stopped: {e.Message}");
            pkt.Unref();
            return false;
        }
    }

    // ---------------------------------------------------------------- probing decoders

    private bool OpenDecoder(StreamState sti)
    {
        if (ForcedCodec(sti.Ctx.CodecType) is not CodecId.None and var forced && forced != sti.Ctx.CodecId)
        {
            if (sti.Ctx.CodecId != CodecId.None) return false; // avcodec_open2: codec id mismatch
            sti.Ctx.CodecId = forced;
        }
        bool usable = CodecRegistry.FindDecoder(sti.Ctx.CodecId) is not null && !CodecPolicy.IsBlocked(sti.Ctx.CodecId);
        if (!usable && !HeaderReader.Supports(sti.Ctx.CodecId)) return false;
        var ctx = sti.Ctx; // avcodec_open2 forgets invalid dimensions, also when the decoder then fails
        if (ctx.CodecType == MediaType.Video && (ctx.Width != 0 || ctx.Height != 0) && Codec.CPort.CLib.av_image_check_size2((uint)ctx.Width, (uint)ctx.Height, int.MaxValue, -1, 0, null) < 0) (ctx.Width, ctx.Height) = (0, 0);
        sti.DecoderBaseline = sti.Ctx.Clone();
        try
        {
            // the other decoder options do not matter for the parameters
            CodecOptions? options = null;
            foreach (string name in (ReadOnlySpan<string>)["err_detect", "flags2", "strict", "apply_defdispwin", "strict-displaywin"])
                if (Options.TryGetValue(name, out var value)) (options ??= [])[name] = value;
            sti.Decoder = usable ? CodecRegistry.CreateDecoder(sti.Ctx, options) : HeaderReader.Create(sti.Ctx, options ?? []);
            sti.Decoder.ParametersOnly = true;
        }
        catch (SharpFFException e)
        {
            Log.Warn($"Failed to open codec: {e.Message}");
            sti.Ctx.ChannelLayout = default; // ff_codec_close frees the options, and this is one of them; a second attempt may succeed
            return false;
        }
        SyncFromDecoder(sti);
        var c = sti.Ctx;
        if (c.BitRate == 0 && c.CodecType == MediaType.Audio) c.BitRate = (long)AudioUtil.BitsPerSample(c.CodecId) * c.SampleRate * c.ChannelLayout.Channels; // get_bit_rate
        return true;
    }

    private static void CloseDecoder(StreamState sti)
    {
        sti.Decoder?.Dispose();
        sti.Decoder = null;
        sti.DecoderBaseline = null;
    }

    /// <summary>Copies everything the decoder changed in its private parameters into the codec context.</summary>
    private static void SyncFromDecoder(StreamState sti)
    {
        CodecParameters c = sti.Ctx, b = sti.DecoderBaseline!, d = sti.Decoder!.Par;
        static void S<T>(ref T dst, ref T old, T now)
        {
            if (EqualityComparer<T>.Default.Equals(old, now)) return;
            old = now;
            dst = now;
        }
        S(ref c.CodecId, ref b.CodecId, d.CodecId);
        S(ref c.CodecTag, ref b.CodecTag, d.CodecTag);
        S(ref c.BitRate, ref b.BitRate, d.BitRate);
        S(ref c.BitsPerCodedSample, ref b.BitsPerCodedSample, d.BitsPerCodedSample);
        S(ref c.BitsPerRawSample, ref b.BitsPerRawSample, d.BitsPerRawSample);
        S(ref c.Profile, ref b.Profile, d.Profile);
        S(ref c.Level, ref b.Level, d.Level);
        S(ref c.PixelFormat, ref b.PixelFormat, d.PixelFormat);
        S(ref c.Width, ref b.Width, d.Width);
        S(ref c.Height, ref b.Height, d.Height);
        S(ref c.SampleAspectRatio, ref b.SampleAspectRatio, d.SampleAspectRatio);
        S(ref c.FrameRate, ref b.FrameRate, d.FrameRate);
        S(ref c.FieldOrder, ref b.FieldOrder, d.FieldOrder);
        S(ref c.ColorRange, ref b.ColorRange, d.ColorRange);
        S(ref c.ColorPrimaries, ref b.ColorPrimaries, d.ColorPrimaries);
        S(ref c.ColorTransfer, ref b.ColorTransfer, d.ColorTransfer);
        S(ref c.ColorSpace, ref b.ColorSpace, d.ColorSpace);
        S(ref c.AlphaMode, ref b.AlphaMode, d.AlphaMode);
        S(ref c.ChromaLocation, ref b.ChromaLocation, d.ChromaLocation);
        S(ref c.VideoDelay, ref b.VideoDelay, d.VideoDelay);
        S(ref c.SampleFormat, ref b.SampleFormat, d.SampleFormat);
        S(ref c.ChannelLayout, ref b.ChannelLayout, d.ChannelLayout);
        S(ref c.SampleRate, ref b.SampleRate, d.SampleRate);
        S(ref c.BlockAlign, ref b.BlockAlign, d.BlockAlign);
        S(ref c.FrameSize, ref b.FrameSize, d.FrameSize);
        S(ref c.InitialPadding, ref b.InitialPadding, d.InitialPadding);
        S(ref c.SeekPreroll, ref b.SeekPreroll, d.SeekPreroll);
        S(ref c.ExtraData, ref b.ExtraData, d.ExtraData); // aac_latm finds it in the stream
        S(ref c.MaxRate, ref b.MaxRate, d.MaxRate);
        S(ref c.RateBufferSize, ref b.RateBufferSize, d.RateBufferSize);
        S(ref c.AudioServiceType, ref b.AudioServiceType, d.AudioServiceType);
    }

    private static string? MissingParameters(MediaStream st)
    {
        var c = st.State.Ctx;
        int found = st.State.Info?.FoundDecoder ?? 0;
        if (c.CodecId == CodecId.None && c.CodecType != MediaType.Data) return "unknown codec";
        switch (c.CodecType)
        {
            case MediaType.Audio:
                if (c.FrameSize == 0 && c.CodecId is CodecId.Mp1 or CodecId.Mp2 or CodecId.Mp3 or CodecId.Codec2 && c.FrameSize == 0) return "unspecified frame size";
                if (found >= 0 && c.SampleFormat == SampleFormat.None) return "unspecified sample format";
                if (c.SampleRate == 0) return "unspecified sample rate";
                if (c.ChannelLayout.Channels == 0) return "unspecified number of channels";
                if (found >= 0 && st.State.NbDecodedFrames == 0 && c.CodecId == CodecId.Dts) return "no decodable DTS frames";
                break;
            case MediaType.Video:
                if (c.Width == 0) return "unspecified size";
                if (c.CodecId is CodecId.Rv30 or CodecId.Rv40 && st.SampleAspectRatio.Num == 0 && st.Par.SampleAspectRatio.Num == 0 && st.State.CodecInfoNbFrames == 0) return "no frame in rv30/40 and no sar";
                if (found >= 0 && c.PixelFormat == PixelFormat.None) return "unspecified pixel format";
                break;
            case MediaType.Subtitle:
                if (c.CodecId == CodecId.Hdmv_pgs_subtitle && c.Width == 0) return "unspecified size";
                break;
        }
        return null;
    }

    /// <summary>AV_CODEC_CAP_CHANNEL_CONF: codecs whose first packet must be decoded even when the container gives all parameters.</summary>
    private static bool ChannelConf(CodecId id) => CodecDescriptors.TryGet(id) is { Type: MediaType.Audio } &&
        AudioUtil.ExactBitsPerSample(id) == 0 && id is CodecId.Aac or CodecId.Aac_latm or CodecId.Ac3 or CodecId.Eac3 or CodecId.Dts or
        CodecId.Mp1 or CodecId.Mp2 or CodecId.Mp3 or CodecId.Flac or CodecId.Alac or CodecId.Vorbis or CodecId.Opus or CodecId.Truehd or CodecId.Mlp or
        CodecId.Wavpack or CodecId.Tta or CodecId.Tak or CodecId.Speex or CodecId.Amr_nb or CodecId.Amr_wb or CodecId.Gsm or CodecId.Gsm_ms or
        CodecId.Adpcm_g726 or CodecId.Adpcm_g726le or CodecId.Adpcm_adx or CodecId.Pcm_dvd or CodecId.Pcm_bluray or CodecId.S302m or CodecId.Shorten or
        CodecId.Ralf or CodecId.Nellymoser or CodecId.Mp4als or CodecId.Dolby_e or CodecId.Ilbc or CodecId.Qdm2 or CodecId.Qdmc or CodecId.Qcelp or
        CodecId.Ra_144 or CodecId.Ra_288 or CodecId.Sipr or CodecId.Evrc or CodecId.G728 or CodecId.Musepack8 or CodecId.Sbc or CodecId.Qoa or
        CodecId.Siren or CodecId.Twinvq or CodecId.Metasound or CodecId.Atrac9 or CodecId.Osq or CodecId.Rka;

    /// <summary>try_decode_frame; pkt null flushes. False on failure.</summary>
    private bool TryDecodeFrame(MediaStream st, Packet? pkt, Frame frame)
    {
        var sti = st.State;
        var info = sti.Info!;
        if (st.Par.CodecType == MediaType.Subtitle)
        {
            if (pkt is not null && MissingParameters(st) is not null) SubtitleProbe.Run(sti.Ctx, pkt);
            return true;
        }
        if (sti.Decoder is null && info.FoundDecoder <= 0 && ((int)st.Par.CodecId != -info.FoundDecoder || st.Par.CodecId == CodecId.None))
        {
            if (!OpenDecoder(sti))
            {
                info.FoundDecoder = -(int)st.Par.CodecId;
                return false;
            }
            info.FoundDecoder = 1;
        }
        else if (info.FoundDecoder == 0) info.FoundDecoder = 1;
        if (info.FoundDecoder < 0 || sti.Decoder is not { } dec) return false;
        dec.PacketTimeBase = st.TimeBase;
        bool toSend = pkt is { Size: > 0 }, gotPicture = true;
        while ((toSend || pkt is null && gotPicture) &&
            (MissingParameters(st) is not null || !HasDecodeDelayBeenGuessed(st) || sti.CodecInfoNbFrames == 0 && ChannelConf(st.Par.CodecId)))
        {
            gotPicture = false;
            try
            {
                if (toSend) dec.Send(pkt!);
                else if (pkt is null && !info.DecoderDrained)
                {
                    info.DecoderDrained = true;
                    dec.SendEof();
                }
            }
            catch (SharpFFException e)
            {
                Log.Verbose($"probing stream {st.Index}: {e.Message}");
                SyncFromDecoder(sti);
                return false;
            }
            toSend = false;
            try
            {
                // Without need for more, the other frames of the packet stay undecoded: a packet may hold the whole file
                while (dec.TryReceive(frame))
                {
                    gotPicture = true;
                    sti.NbDecodedFrames++;
                    frame.Unref();
                    if (pkt is null) break;
                    if (st.Par.CodecType != MediaType.Audio) continue;
                    SyncFromDecoder(sti);
                    if (sti.Ctx.CodecId == CodecId.Dts) sti.Ctx.Profile = dec.Par.Profile; // written for every frame, over that of the parser
                    if (MissingParameters(st) is null) break;
                }
            }
            catch (SharpFFException e) { Log.Verbose($"probing stream {st.Index}: {e.Message}"); }
            SyncFromDecoder(sti);
        }
        return true;
    }

    // ---------------------------------------------------------------- frame rate estimation

    private static int StdFrameRate(int i)
    {
        if (i < 30 * 12) return (i + 1) * 1001;
        i -= 30 * 12;
        if (i < 30) return (i + 31) * 1001 * 12;
        i -= 30;
        if (i < 3) return (i == 0 ? 80 : i == 1 ? 120 : 240) * 1001 * 12;
        ReadOnlySpan<byte> r = [24, 30, 60, 12, 15, 48];
        return r[i - 3] * 1000 * 12;
    }

    private static double ToDouble(Rational r) => r.Num / (double)r.Den;

    private bool TimeBaseUnreliable(MediaStream st)
    {
        var sti = st.State;
        var c = sti.Ctx;
        var tb = c.FrameRate.Num != 0 ? (c.FrameRate * new Rational((sti.CodecProps & CodecProps.Fields) != 0 ? 2 : 1, 1)).Invert()
            : (Flags & DemuxerFlags.NoHeader) != 0 || st.Par.CodecType == MediaType.Audio ? new(0, 1) : st.TimeBase;
        return tb.Den >= 101L * tb.Num || tb.Den < 5L * tb.Num || c.CodecTag == Bytes.Tag("mp4v") ||
            c.CodecId is CodecId.Mpeg2video or CodecId.Gif or CodecId.Hevc or CodecId.H264;
    }

    private protected static void RfpsAddFrame(MediaStream st, long ts)
    {
        var info = st.State.Info ??= new();
        long last = info.LastDts;
        if (ts != FFConst.NoPts && last != FFConst.NoPts && ts > last && unchecked((ulong)ts - (ulong)last) < long.MaxValue)
        {
            double dts = (IsRelative(ts) ? ts - RelativeTsBase : ts) * ToDouble(st.TimeBase);
            long duration = ts - last;
            var e = info.DurationError ??= [new double[ProbeInfo.MaxStdTimebases], new double[ProbeInfo.MaxStdTimebases],
                new double[ProbeInfo.MaxStdTimebases], new double[ProbeInfo.MaxStdTimebases]];
            for (int i = 0; i < ProbeInfo.MaxStdTimebases; i++)
            {
                if (e[1][i] >= 1e10) continue;
                double sdts = dts * StdFrameRate(i) / (1001 * 12);
                for (int j = 0; j < 2; j++)
                {
                    double t = Math.Round(sdts + j * 0.5, MidpointRounding.ToEven);
                    long ticks = Math.Abs(t) < 9.2e18 ? (long)t : long.MinValue;
                    double error = sdts - ticks + j * 0.5;
                    e[j * 2][i] += error;
                    e[j * 2 + 1][i] += error * error;
                }
            }
            if (info.RfpsDurationSum <= long.MaxValue - duration)
            {
                info.DurationCount++;
                info.RfpsDurationSum += duration;
            }
            if (info.DurationCount % 10 == 0)
            {
                int n = info.DurationCount;
                for (int i = 0; i < ProbeInfo.MaxStdTimebases; i++)
                {
                    if (e[1][i] >= 1e10) continue;
                    double a0 = e[0][i] / n, error0 = e[1][i] / n - a0 * a0, a1 = e[2][i] / n, error1 = e[3][i] / n - a1 * a1;
                    if (error0 > 0.04 && error1 > 0.04) e[1][i] = e[3][i] = 2e10;
                }
            }
            if (info.DurationCount > 3 && IsRelative(ts) == IsRelative(last)) info.DurationGcd = MathUtil.Gcd(info.DurationGcd, duration);
        }
        if (ts != FFConst.NoPts) info.LastDts = ts;
    }

    private protected void RfpsCalculate()
    {
        foreach (var st in Streams)
        {
            var info = st.State.Info!;
            if (st.Par.CodecType != MediaType.Video) continue;
            bool unreliable = TimeBaseUnreliable(st);
            if (unreliable && info.DurationCount > 15 && info.DurationGcd > Math.Max(1, st.TimeBase.Den / (500L * st.TimeBase.Num)) &&
                st.RealFrameRate.Num == 0 && info.DurationGcd < long.MaxValue / st.TimeBase.Num)
                st.RealFrameRate = Rational.Reduce(st.TimeBase.Den, st.TimeBase.Num * info.DurationGcd);
            if (info.DurationCount > 1 && st.RealFrameRate.Num == 0 && unreliable)
            {
                int num = 0;
                double best = 0.01, tb = ToDouble(st.TimeBase);
                var reference = st.TimeBase.Invert();
                for (int j = 0; j < ProbeInfo.MaxStdTimebases; j++)
                {
                    int std = StdFrameRate(j);
                    if (info.CodecInfoDuration != 0 && info.CodecInfoDuration * tb < 1001 * 11.5 / std) continue;
                    if (info.CodecInfoDuration == 0 && std < 1001 * 12) continue;
                    if (tb * info.RfpsDurationSum / info.DurationCount < 1001 * 12.0 * 0.8 / std) continue;
                    for (int k = 0; k < 2; k++)
                    {
                        int n = info.DurationCount;
                        double a = info.DurationError![k * 2][j] / n, error = info.DurationError[k * 2 + 1][j] / n - a * a;
                        if (error < best && best > 0.000000001) (best, num) = (error, std);
                    }
                }
                if (num != 0 && (reference.Num == 0 || (double)num / (12 * 1001) < 1.01 * ToDouble(reference)))
                    st.RealFrameRate = Rational.Reduce(num, 12 * 1001);
            }
            if (st.AvgFrameRate.Num == 0 && st.RealFrameRate.Num != 0 && info.RfpsDurationSum != 0 && info.CodecInfoDuration <= 0 && info.DurationCount > 2 &&
                Math.Abs(1.0 / (ToDouble(st.RealFrameRate) * ToDouble(st.TimeBase)) - info.RfpsDurationSum / (double)info.DurationCount) <= 1.0)
                st.AvgFrameRate = st.RealFrameRate;
            info.DurationError = null;
            info.LastDts = FFConst.NoPts;
            info.DurationCount = 0;
            info.RfpsDurationSum = 0;
        }
    }

    // ---------------------------------------------------------------- avformat_find_stream_info

    private bool AllStreamsKnown()
    {
        long maxTsProbe = Options.GetInt("max_ts_probe", 50);
        foreach (var st in Streams)
        {
            var sti = st.State;
            var info = sti.Info!;
            if (MissingParameters(st) is not null) return false;
            bool attached = (st.Disposition & Disposition.AttachedPic) != 0;
            int fpsFrames = ToDouble(st.TimeBase) > 0.0005 ? 40 : 20;
            if (!TimeBaseUnreliable(st)) fpsFrames = 0;
            int probeSize = Options.GetInt("fpsprobesize", -1);
            if (probeSize >= 0) fpsFrames = probeSize;
            if (attached) fpsFrames = 0;
            long count = (Flags & DemuxerFlags.NoTimestamps) != 0 ? info.CodecInfoDurationFields / 2 : info.DurationCount;
            if (!(st.RealFrameRate.Num != 0 && st.AvgFrameRate.Num != 0) && st.Par.CodecType == MediaType.Video && (int)count < fpsFrames) return false;
            if (info.FrameDelayEvidence && (int)count < 2 && sti.Ctx.VideoDelay == 0) return false;
            if (sti.Ctx.ExtraData.Length == 0 && (!sti.ExtractInited || sti.ExtractSupported) && ExtractExtradata.Supports(st.Par.CodecId)) return false;
            if (sti.FirstDts == FFConst.NoPts && ((Flags & DemuxerFlags.NoTimestamps) == 0 || st.NeedParsing == ParseMode.FullRaw) &&
                sti.CodecInfoNbFrames < (attached ? 1 : maxTsProbe) && st.Par.CodecType is MediaType.Video or MediaType.Audio) return false;
        }
        return true;
    }

    private void InitProbeState(MediaStream st)
    {
        var sti = st.State;
        if (sti.ProbeInited) return;
        sti.ProbeInited = true;
        sti.Info ??= new(); // MOV collects frame rate statistics from its index first
        if (sti.Parser is null && sti.RequestProbe <= 0) CreateParser(st);
        sti.Ctx = st.Par.Clone();
        sti.CodecProps = CodecDescriptors.TryGet(st.Par.CodecId)?.Props ?? 0;
        sti.Parser?.Parser.Configure(sti.Ctx);
        if (sti.RequestProbe <= 0) sti.CtxInited = true;
        if (st.Par.CodecType == MediaType.Subtitle) SubtitleProbe.Run(sti.Ctx);
        if (MissingParameters(st) is not null && sti.RequestProbe <= 0) OpenDecoder(sti);
    }

    /// <summary>avformat_find_stream_info: reads ahead (packets are kept for ReadFrame) until parameters, frame rates and delays are known.</summary>
    internal void FindStreamInfo()
    {
        long oldOffset = IO.Position, readSize = 0;
        long probeSize = ProbeSize, maxAnalyze = Options.GetLong("analyzeduration", 0);
        long maxStream = maxAnalyze, maxSubtitle = maxAnalyze;
        if (maxAnalyze == 0)
        {
            maxStream = maxAnalyze = 5 * AvTimeBase;
            maxSubtitle = 30 * AvTimeBase;
            if (Name == "flv") maxStream = 90 * AvTimeBase;
            if (Name is "mpeg" or "mpegts") maxStream = 7 * AvTimeBase;
        }
        bool flushCodecs = probeSize > 0, eof = false, keep = (FormatFlags & FormatFlags.NoBuffer) == 0;
        using var pkt1 = new Packet();
        using var frame = new Frame();
        foreach (var st in Streams) InitProbeState(st);

        var cancel = IOCancellation.Current;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            UpdateStreamContexts();
            foreach (var s in Streams) s.State.Info ??= new(); // streams that appeared while reading
            bool analyzedAll = AllStreamsKnown() && !MissingStreams;
            if (analyzedAll && (Flags & DemuxerFlags.NoHeader) == 0)
            {
                flushCodecs = false;
                break;
            }
            if (readSize >= probeSize) break;
            if (!TryReadFrameInternal(pkt1))
            {
                eof = true;
                break;
            }
            foreach (var s in Streams) s.State.Info ??= new();
            var pkt = keep ? PacketBuffer.Put(pkt1) : pkt1;
            var st = Streams[pkt.StreamIndex];
            var sti = st.State;
            var info = sti.Info!;
            if ((st.Disposition & Disposition.AttachedPic) == 0) readSize += pkt.Size;
            if (!sti.CtxInited)
            {
                var extra = sti.Ctx.ExtraData;
                sti.Ctx = st.Par.Clone();
                if (sti.Ctx.ExtraData.Length == 0) sti.Ctx.ExtraData = extra;
                sti.CtxInited = true;
            }
            if (pkt.Dts != FFConst.NoPts && sti.CodecInfoNbFrames > 1)
            {
                if (info.FpsLastDts != FFConst.NoPts && info.FpsLastDts >= pkt.Dts) info.FpsFirstDts = info.FpsLastDts = FFConst.NoPts;
                if (info.FpsLastDts != FFConst.NoPts && info.FpsLastDtsIdx > info.FpsFirstDtsIdx && unchecked((ulong)pkt.Dts - (ulong)info.FpsLastDts) / 1000 >
                    unchecked((ulong)info.FpsLastDts - (ulong)info.FpsFirstDts) / (ulong)(info.FpsLastDtsIdx - info.FpsFirstDtsIdx))
                {
                    Log.Warn($"DTS discontinuity in stream {st.Index}: packet {info.FpsLastDtsIdx} with DTS {info.FpsLastDts}, packet {sti.CodecInfoNbFrames} with DTS {pkt.Dts}");
                    info.FpsFirstDts = info.FpsLastDts = FFConst.NoPts;
                }
                if (info.FpsFirstDts == FFConst.NoPts) (info.FpsFirstDts, info.FpsFirstDtsIdx) = (pkt.Dts, sti.CodecInfoNbFrames);
                (info.FpsLastDts, info.FpsLastDtsIdx) = (pkt.Dts, sti.CodecInfoNbFrames);
            }
            if (sti.CodecInfoNbFrames > 1)
            {
                long t = 0;
                if (st.TimeBase.Den > 0) t = MathUtil.RescaleQ(info.CodecInfoDuration, st.TimeBase, Rational.TimeBaseQ);
                if (st.AvgFrameRate.Num > 0) t = Math.Max(t, MathUtil.RescaleQ(sti.CodecInfoNbFrames, st.AvgFrameRate.Invert(), Rational.TimeBaseQ));
                if (t == 0 && sti.CodecInfoNbFrames > 30 && info.FpsFirstDts != FFConst.NoPts && info.FpsLastDts != FFConst.NoPts)
                    t = Math.Max(t, MathUtil.RescaleQ(SatSub(info.FpsLastDts, info.FpsFirstDts), st.TimeBase, Rational.TimeBaseQ));
                var type = sti.Ctx.CodecType;
                if (t >= (analyzedAll ? maxAnalyze : type == MediaType.Subtitle ? maxSubtitle : maxStream)) break;
                if (pkt.Duration > 0 && pkt.Duration < long.MaxValue - info.CodecInfoDuration)
                {
                    if (type == MediaType.Subtitle && pkt.Pts != FFConst.NoPts && st.StartTime != FFConst.NoPts && pkt.Pts >= st.StartTime &&
                        unchecked((ulong)pkt.Pts - (ulong)st.StartTime) < long.MaxValue)
                        info.CodecInfoDuration = Math.Min(pkt.Pts - st.StartTime, info.CodecInfoDuration + pkt.Duration);
                    else info.CodecInfoDuration += pkt.Duration;
                    if (type == MediaType.Video && (pkt.Flags & PacketFlags.Corrupt) == 0 && pkt.Duration < long.MaxValue - info.FpsDuration)
                    {
                        info.FpsDuration += pkt.Duration;
                        info.CodecInfoDurationFields += sti.Parser is { } ps && st.NeedParsing != ParseMode.None && (sti.CodecProps & CodecProps.Fields) != 0
                            ? ps.RepeatPict + 1 : 2;
                    }
                }
            }
            if (st.Par.CodecType == MediaType.Video)
            {
                RfpsAddFrame(st, pkt.Dts);
                if (pkt.Dts != pkt.Pts && pkt.Dts != FFConst.NoPts && pkt.Pts != FFConst.NoPts) info.FrameDelayEvidence = true;
            }
            if (sti.Ctx.ExtraData.Length == 0)
                try { TryExtractExtradata(st, pkt); }
                catch (SharpFFException e)
                {   // find_stream_info_err: nothing that was found so far is used
                    _readError = e;
                    Log.Warn($"probing stopped: {e.Message}");
                    foreach (var s in Streams) EndProbe(s.State);
                    return;
                }
            TryDecodeFrame(st, pkt, frame);
            sti.CodecInfoNbFrames++;
        }

        foreach (var s in Streams) s.State.Info ??= new(); // a stream that appeared in the last, failed read
        if (eof)
        {
            UpdateStreamContexts();
            foreach (var st in Streams)
            {
                if (MissingParameters(st) is not null && st.State.Decoder is null) OpenDecoder(st.State);
                if (PacketBuffer.Count > 0 && !HasDecodeDelayBeenGuessed(st)) UpdateDtsFromPts(st, 0);
            }
        }
        if (flushCodecs)
            foreach (var st in Streams)
                if (st.State.Info!.FoundDecoder == 1) TryDecodeFrame(st, null, frame);
        RfpsCalculate();
        foreach (var st in Streams) FinishRates(st);
        if (probeSize > 0) EstimateTimings(oldOffset);

        foreach (var st in Streams)
        {
            var sti = st.State;
            if (!sti.CtxInited)
            {
                if (st.Par.CodecType == MediaType.Audio && st.Par.SampleFormat == SampleFormat.None) st.Par.SampleFormat = sti.Ctx.SampleFormat;
                sti.Ctx = st.Par.Clone();
            }
            if (MissingParameters(st) is { } msg)
                Log.Warn($"Could not find codec parameters for stream {st.Index} ({CodecDescriptors.GetName(st.Par.CodecId)}): {msg}");
        }
        ComputeChaptersEnd();
        foreach (var st in Streams)
        {
            var sti = st.State;
            if (sti.CtxInited)
            {
                int oldRate = st.Par.SampleRate;
                ParametersFromContext(st);
                if (oldRate > 0 && st.Par.SampleRate > 0) RescaleProbedTrims(st, oldRate);
                AddCpbProperties(st.Par);
            }
            sti.CtxInited = false;
            EndProbe(sti);
        }
    }

    private static void EndProbe(StreamState sti)
    {
        sti.Info = null;
        sti.ProbeInited = false;
        CloseDecoder(sti);
    }

    /// <summary>The rates a decoder or parser found, as AVCPBProperties.</summary>
    private static void AddCpbProperties(CodecParameters p)
    {
        if (p.MaxRate <= 0 && p.RateBufferSize <= 0) return;
        var d = new byte[40];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(d, Math.Max(p.MaxRate, 0));
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(d.AsSpan(24), Math.Max(p.RateBufferSize, 0));
        d.AsSpan(32).Fill(255); // vbv_delay is unknown
        p.SideData.RemoveAll(static s => s.Type == PacketSideDataType.CpbProperties);
        p.SideData.Add(new(PacketSideDataType.CpbProperties, d));
    }

    private void ParametersFromContext(MediaStream st)
    {
        // no decoder ran, and C parsers do not set the format
        if (ForcedCodec(st.State.Ctx.CodecType) is not CodecId.None and var forced && forced != st.State.Ctx.CodecId) st.State.Ctx.PixelFormat = PixelFormat.None;
        var old = st.Par;
        var p = st.State.Ctx.Clone();
        p.SideData = old.SideData;
        if (old.ColorRange != 0) p.ColorRange = old.ColorRange;
        if (old.ColorPrimaries != 2) p.ColorPrimaries = old.ColorPrimaries;
        if (old.ColorTransfer != 2) p.ColorTransfer = old.ColorTransfer;
        if (old.ColorSpace != 2) p.ColorSpace = old.ColorSpace;
        if (old.ChromaLocation != 0) p.ChromaLocation = old.ChromaLocation;
        if (old.ChannelLayout.Channels > 0 && p.ChannelLayout.Channels == 0) p.ChannelLayout = old.ChannelLayout;
        st.Par = p;
    }

    private void FinishRates(MediaStream st)
    {
        var sti = st.State;
        var info = sti.Info!;
        var c = sti.Ctx;
        if (c.CodecType == MediaType.Audio)
        {
            if (c.BitsPerCodedSample == 0) c.BitsPerCodedSample = AudioUtil.BitsPerSample(c.CodecId);
            int service = c.AudioServiceType;
            foreach (var sd in st.Par.SideData)
                if (service == 0 && sd.Type == PacketSideDataType.AudioServiceType && sd.Data.Length > 0) service = sd.Data[0];
            st.Disposition = service switch
            {
                1 => Disposition.CleanEffects, 2 => Disposition.VisualImpaired, 3 => Disposition.HearingImpaired,
                5 => Disposition.Comment, 8 => Disposition.Karaoke, _ => st.Disposition,
            };
            return;
        }
        if (c.CodecType != MediaType.Video) return;
        if (c.CodecId == CodecId.Rawvideo && c.CodecTag == 0 && c.BitsPerCodedSample == 0 && RawVideoTag is { } tagOf && SharpFF.Codec.Raw.RawPixelTags.Find(tagOf(c.PixelFormat)) == c.PixelFormat)
            c.CodecTag = tagOf(c.PixelFormat); // a tag that means another format (yuvj) is not used
        if (info.CodecInfoDurationFields != 0 && st.AvgFrameRate.Num == 0 && info.FpsDuration != 0)
        {
            if (info.FpsDuration >= long.MaxValue / st.TimeBase.Num / 2 || info.CodecInfoDurationFields >= long.MaxValue / st.TimeBase.Den || info.FpsDuration < 0) return;
            st.AvgFrameRate = Rational.Reduce(info.CodecInfoDurationFields * st.TimeBase.Den, info.FpsDuration * 2 * st.TimeBase.Num, 60000);
            int bestFps = 0;
            double bestError = 0.01;
            for (int j = 0; j < ProbeInfo.MaxStdTimebases; j++)
            {
                var std = new Rational(StdFrameRate(j), 12 * 1001);
                double error = Math.Abs(ToDouble(st.AvgFrameRate) / ToDouble(std) - 1);
                if (error < bestError) (bestError, bestFps) = (error, std.Num);
                if ((Flags & DemuxerFlags.PreferCodecFrameRate) != 0 && c.FrameRate.Num > 0 && c.FrameRate.Den > 0)
                {
                    error = Math.Abs(ToDouble(c.FrameRate) / ToDouble(std) - 1);
                    if (error < bestError) (bestError, bestFps) = (error, std.Num);
                }
            }
            if (bestFps != 0) st.AvgFrameRate = Rational.Reduce(bestFps, 12 * 1001);
        }
        if (st.RealFrameRate.Num == 0)
        {
            var fr = c.FrameRate * new Rational((sti.CodecProps & CodecProps.Fields) != 0 ? 2 : 1, 1);
            st.RealFrameRate = fr.Num != 0 && fr.Den != 0 && Rational.Compare(st.TimeBase, fr.Invert()) <= 0 ? fr : new(st.TimeBase.Den, st.TimeBase.Num);
        }
        st.Par.FrameRate = c.FrameRate;
        if (sti.DisplayAspectRatio.Num != 0 && sti.DisplayAspectRatio.Den != 0)
            st.SampleAspectRatio = sti.DisplayAspectRatio * new Rational(c.Height, c.Width);
    }

    /// <summary>avcodec_pix_fmt_to_codec_tag; set by the code that owns the raw video tag table.</summary>
    internal static Func<PixelFormat, uint>? RawVideoTag { get; set; } = SharpFF.Codec.Raw.RawPixelTags.Tag;

    // ---------------------------------------------------------------- start time, duration, bit rate

    private long FileSize => IO.Length;

    private void EstimateTimings(long oldOffset)
    {
        if (Name is "mpeg" or "mpegts" && FileSize > 0 && IO.CanSeek) EstimateTimingsFromPts(oldOffset);
        else if (Duration != FFConst.NoPts || Streams.Exists(static s => s.Duration != FFConst.NoPts)) FillAllStreamTimings();
        else EstimateTimingsFromBitRate();
        UpdateStreamTimings();
    }

    private void UpdateStreamTimings()
    {
        long start = long.MaxValue, startText = long.MaxValue, end = long.MinValue, endText = long.MinValue, duration = long.MinValue, durationText = long.MinValue;
        foreach (var st in Streams)
        {
            bool text = st.Par.CodecType is MediaType.Subtitle or MediaType.Data;
            if (st.StartTime != FFConst.NoPts && st.TimeBase.Den != 0)
            {
                long start1 = MathUtil.RescaleQ(st.StartTime, st.TimeBase, Rational.TimeBaseQ);
                if (text) startText = Math.Min(startText, start1); else start = Math.Min(start, start1);
                long end1 = MathUtil.RescaleQRnd(st.Duration, st.TimeBase, Rational.TimeBaseQ, Rounding.NearInf | Rounding.PassMinMax);
                if (end1 != FFConst.NoPts && (end1 > 0 ? start1 <= long.MaxValue - end1 : start1 >= long.MinValue - end1))
                {
                    end1 += start1;
                    if (text) endText = Math.Max(endText, end1); else end = Math.Max(end, end1);
                }
                for (var p = FindProgramFromStream(null, st.Index); p is not null; p = FindProgramFromStream(p, st.Index))
                {
                    if (p.StartTime == FFConst.NoPts || p.StartTime > start1) p.StartTime = start1;
                    if (p.EndTime < end1) p.EndTime = end1;
                }
            }
            if (st.Duration != FFConst.NoPts)
            {
                long d = MathUtil.RescaleQ(st.Duration, st.TimeBase, Rational.TimeBaseQ);
                if (text) durationText = Math.Max(durationText, d); else duration = Math.Max(duration, d);
            }
        }
        if (start == long.MaxValue || start > startText && unchecked((ulong)start - (ulong)startText) < AvTimeBase) start = startText;
        if (end == long.MinValue || end < endText && unchecked((ulong)endText - (ulong)end) < AvTimeBase) end = endText;
        if (duration == long.MinValue || duration < durationText && unchecked((ulong)durationText - (ulong)duration) < AvTimeBase) duration = durationText;
        if (start != long.MaxValue)
        {
            StartTime = start;
            if (end != long.MinValue)
            {
                if (Programs.Count > 1)
                {
                    foreach (var p in Programs)
                        if (p.StartTime != FFConst.NoPts && p.EndTime > p.StartTime && unchecked((ulong)p.EndTime - (ulong)p.StartTime) <= long.MaxValue)
                            duration = Math.Max(duration, p.EndTime - p.StartTime);
                }
                else if (end >= start && unchecked((ulong)end - (ulong)start) <= long.MaxValue) duration = Math.Max(duration, end - start);
            }
        }
        if (duration > 0 && Duration == FFConst.NoPts) Duration = duration;
        if (FileSize > 0 && Duration > 0)
        {
            double rate = FileSize * 8.0 * AvTimeBase / Duration;
            if (rate is >= 0 and <= long.MaxValue) BitRate = (long)rate;
        }
    }

    private void FillAllStreamTimings()
    {
        UpdateStreamTimings();
        foreach (var st in Streams)
        {
            if (st.StartTime != FFConst.NoPts) continue;
            if (StartTime != FFConst.NoPts) st.StartTime = MathUtil.RescaleQ(StartTime, Rational.TimeBaseQ, st.TimeBase);
            if (Duration != FFConst.NoPts) st.Duration = MathUtil.RescaleQ(Duration, Rational.TimeBaseQ, st.TimeBase);
        }
    }

    private void EstimateTimingsFromBitRate()
    {
        if (BitRate <= 0)
        {
            long total = 0;
            foreach (var st in Streams)
            {
                if (st.Par.BitRate <= 0 && st.State.Ctx.BitRate > 0) st.Par.BitRate = st.State.Ctx.BitRate;
                if (st.Par.BitRate > 0)
                {
                    if (long.MaxValue - st.Par.BitRate < total) { total = 0; break; }
                    total += st.Par.BitRate;
                }
                else if (st.Par.CodecType == MediaType.Video && st.State.CodecInfoNbFrames > 1) { total = 0; break; }
            }
            BitRate = total;
        }
        if (Duration != FFConst.NoPts || BitRate == 0) return;
        long size = FileSize;
        if (size <= DataOffset) return;
        size -= DataOffset;
        foreach (var st in Streams)
            if (st.TimeBase.Num <= long.MaxValue / BitRate && st.Duration == FFConst.NoPts)
                st.Duration = MathUtil.Rescale(size, 8L * st.TimeBase.Den, BitRate * st.TimeBase.Num);
    }

    /// <summary>Hooks for MPEG-PS/TS: "skip_changes" while the end of the file is scanned.</summary>
    protected virtual void SetSkipChanges(bool on) { }

    private bool ReadAtEnd(Packet pkt)
    {
        try { return ReadRawPacket(pkt); }
        catch (SharpFFException e)
        {
            Log.Verbose($"looking for the duration: {e.Message}");
            pkt.Unref();
            return false;
        }
    }

    private void EstimateTimingsFromPts(long oldOffset)
    {
        const long maxRead = 250000;
        const int maxRetry = 6;
        FlushPacketQueues();
        foreach (var st in Streams) st.State.CloseParser();
        using var pkt = new Packet();
        SetSkipChanges(true);
        long size = Math.Max(0, FileSize), offset;
        bool found = false, isEnd;
        int retry = 0;
        do
        {
            isEnd = found;
            offset = Math.Max(0, size - (maxRead << retry));
            IO.Seek(offset);
            long read = 0;
            while (read < maxRead << Math.Max(retry - 1, 0) && ReadAtEnd(pkt))
            {
                read += pkt.Size;
                var st = Streams[pkt.StreamIndex];
                var sti = st.State;
                if (pkt.Pts != FFConst.NoPts && (st.StartTime != FFConst.NoPts || sti.FirstDts != FFConst.NoPts))
                {
                    if (pkt.Duration == 0)
                    {
                        ComputeFrameDuration(out int num, out int den, st, sti.Parser, pkt);
                        if (den != 0 && num != 0) pkt.Duration = DurationInTimeBase(st, num, den);
                    }
                    long duration = pkt.Pts + pkt.Duration;
                    found = true;
                    duration -= st.StartTime != FFConst.NoPts ? st.StartTime : sti.FirstDts;
                    if (duration > 0)
                    {
                        var info = sti.Info ??= new();
                        if (st.Duration == FFConst.NoPts || info.LastDuration <= 0 ||
                            st.Duration < duration && Math.Abs(duration - info.LastDuration) < 60L * st.TimeBase.Den / st.TimeBase.Num) st.Duration = duration;
                        info.LastDuration = duration;
                    }
                }
                pkt.Unref();
            }
            if (!isEnd) isEnd = !Streams.Exists(static s => s.Par.CodecType is MediaType.Video or MediaType.Audio && s.Duration == FFConst.NoPts);
        }
        while (!isEnd && offset != 0 && ++retry <= maxRetry);
        SetSkipChanges(false);
        FillAllStreamTimings();
        IO.Seek(oldOffset);
        foreach (var st in Streams)
        {
            var sti = st.State;
            sti.CurDts = sti.FirstDts;
            sti.LastIpPts = sti.LastDtsForOrderCheck = FFConst.NoPts;
            Array.Fill(sti.PtsBuffer, FFConst.NoPts);
        }
    }

    /// <summary>avpriv_new_chapter.</summary>
    protected Chapter? NewChapter(long id, Rational timeBase, long start, long end, string? title)
    {
        if (end != FFConst.NoPts && start > end) return null;
        var c = Chapters.Find(x => x.Id == id);
        if (c is null) Chapters.Add(c = new());
        if (title is not null) Meta.Set(c.Metadata, "title", title);
        (c.Id, c.TimeBase, c.Start, c.End) = (id, timeBase, start, end);
        return c;
    }

    private void ComputeChaptersEnd()
    {
        if (Chapters.Count == 0) return;
        long max = Duration > 0 && StartTime < long.MaxValue - Duration ? Duration + (StartTime == FFConst.NoPts ? 0 : StartTime) : 0;
        var t = Chapters.ToArray();
        Array.Sort(t, static (a, b) => MathUtil.CompareTs(a.Start, a.TimeBase, b.Start, b.TimeBase) is var c && c != 0 ? c : a.Id.CompareTo(b.Id));
        for (int i = 0; i < t.Length; i++)
        {
            var ch = t[i];
            if (ch.End != FFConst.NoPts) continue;
            long end = max != 0 ? MathUtil.RescaleQ(max, Rational.TimeBaseQ, ch.TimeBase) : long.MaxValue;
            if (i + 1 < t.Length)
            {
                long next = MathUtil.RescaleQ(t[i + 1].Start, t[i + 1].TimeBase, ch.TimeBase);
                if (next > ch.Start && next < end) end = next;
            }
            ch.End = end == long.MaxValue || end < ch.Start ? ch.Start : end;
        }
    }
}
