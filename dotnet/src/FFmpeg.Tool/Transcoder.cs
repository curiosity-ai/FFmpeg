using FFmpeg.Codec;
using FFmpeg.Codec.Pcm;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>demux -> (copy | decode -> convert -> encode) -> mux. Timestamps are passed through in the demuxer time base (like -copyts -fps_mode passthrough -enc_time_base demux).</summary>
internal static class Transcoder
{
    private sealed class Track(MediaStream input) : IDisposable
    {
        public readonly MediaStream In = input;
        public MediaStream? Out;
        public Decoder? Decoder;
        public Encoder? Encoder;
        public FrameConverter? Converter;
        public string? CodecName;
        public long Frames;
        public Rational EncTimeBase;
        /// <summary>av_rescale_delta state of stream copied audio.</summary>
        public long RescaleLast = FFConst.NoPts;
        public readonly Queue<Packet> Pending = new();
        /// <summary>DECODER_FLAG_TS_UNRELIABLE: raw elementary streams, whose packet times are made up.</summary>
        public bool TsUnreliable;
        public InputTimestamps? Times;
        /// <summary>The aspect ratio of the container wins over the one of the bitstream.</summary>
        public InputVideo? Video;
        private long _lastPts = FFConst.NoPts, _lastDuration;

        /// <summary>video_frame_process: best effort timestamps, extrapolated when there are none.</summary>
        public void FixVideoTimestamp(Frame f)
        {
            if (f.BestEffortTimestamp != FFConst.NoPts || TsUnreliable) f.Pts = f.BestEffortTimestamp;
            if (f.Pts == FFConst.NoPts) f.Pts = _lastPts == FFConst.NoPts ? 0 : _lastPts + _lastDuration;
            _lastDuration = EstimateDuration(f);
            _lastPts = f.Pts;
        }

        /// <summary>video_duration_estimate.</summary>
        private long EstimateDuration(Frame f)
        {
            long diff = _lastPts != FFConst.NoPts ? f.Pts - _lastPts : -1, codec = 0;
            if (f.Duration > 0 && !TsUnreliable && !(f.Duration == 1 && diff > 2)) return f.Duration;
            var rate = Decoder!.Par.FrameRate;
            if (rate.Num != 0 && rate.Den != 0) codec = MathUtil.RescaleQ(f.RepeatPict + 2, (rate * new Rational(2, 1)).Invert(), In.TimeBase);
            if (codec > 0 && TsUnreliable) return codec;
            if (diff > 0) return diff;
            if (f.Duration > 0) return f.Duration;
            if (codec > 0) return codec;
            if (In.AvgFrameRate.Num != 0 && In.AvgFrameRate.Den != 0 && MathUtil.RescaleQ(1, In.AvgFrameRate.Invert(), In.TimeBase) is > 0 and var d) return d;
            return Math.Max(_lastDuration, 1);
        }

        public readonly AudioTimestamps Timestamps = new();
        public void Dispose() { Decoder?.Dispose(); Encoder?.Dispose(); Converter?.Dispose(); }
    }

    public static int Run(ToolOptions o)
    {
        using var demux = FormatRegistry.Open(o.Input, o.InputFormat, o.InputOptions);
        double muxDelay = o.OutputOptions.GetDouble("muxdelay", 0.7);
        o.OutputOptions.TryAdd("max_delay", ((int)(muxDelay * 1_000_000)).ToString());
        using var mux = FormatRegistry.CreateMuxer(o.Output, o.OutputFormat, o.OutputOptions);
        var muxInfo = o.OutputFormat is null ? FormatRegistry.GuessMuxer(o.Output)! : FormatRegistry.FindMuxer(o.OutputFormat)!;
        var tracks = SelectStreams(o, demux);
        foreach (var t in tracks) // guess_input_channel_layout
            if (t.In.Par is { CodecType: MediaType.Audio, ChannelLayout: { Order: ChannelOrder.Unspecified, Channels: > 0 and var ch } }) t.In.Par.ChannelLayout = ChannelLayout.Default(ch);
        foreach (var s in demux.Streams) s.Discard = !tracks.Exists(t => t.In == s);
        if (tracks.Count == 0) throw FFmpegException.InvalidArgument("Output file does not contain any stream");
        bool header = false;
        MuxQueue? queue = null;
        var clock = new InputClock(demux);
        using var pkt = new Packet();
        using var frame = new Frame();

        void EnsureOutput(Track t, Frame? f)
        {
            if (t.Out is not null) return;
            CodecParameters par;
            Rational tb;
            if (t.CodecName == "copy")
            {
                par = t.In.Par.Clone();
                tb = t.In.TimeBase;
                // streamcopy_init
                if (par.CodecId == CodecId.Mp3 && par.BlockAlign is 1 or 1152 or 576 || par.CodecId == CodecId.Ac3) par.BlockAlign = 0;
            }
            else
            {
                if (f is null) return; // never produced a frame
                CodecId def = t.In.Par.CodecType != MediaType.Video ? muxInfo.AudioCodec : muxInfo.GuessVideoCodec?.Invoke(o.Output) is { } g and not CodecId.None ? g : muxInfo.VideoCodec;
                var enc = (t.CodecName is { } n ? CodecRegistry.FindEncoder(n) : CodecRegistry.FindEncoder(def))
                    ?? throw new FFmpegException(ErrorCode.EncoderNotFound, $"no encoder '{t.CodecName ?? CodecDescriptors.GetName(def)}'");
                t.Converter = FrameConverter.Create(o, enc, f, t.In, t.Decoder!.Par);
                par = t.Converter.OutputParameters;
                tb = t.EncTimeBase = t.Converter.TimeBase = t.In.TimeBase;
                t.Encoder = enc.Create(par, tb, o.OutputOptions);
                t.Converter.FrameSize = t.Encoder.FrameSize;
                par = t.Encoder.Par;
            }
            t.Out = new MediaStream(0) { Par = par, TimeBase = tb, SampleAspectRatio = t.CodecName == "copy" && t.In.SampleAspectRatio.Num != 0 ? t.In.SampleAspectRatio : par.SampleAspectRatio, AvgFrameRate = t.In.AvgFrameRate, RealFrameRate = t.In.RealFrameRate, Disposition = t.In.Disposition, Metadata = t.In.Metadata,
                Duration = t.In.Duration > 0 ? MathUtil.RescaleQ(t.In.Duration, t.In.TimeBase, tb) : FFConst.NoPts };
        }

        void TryHeader(bool force)
        {
            if (header || !force && tracks.Any(static t => t.Out is null)) return;
            SetMetadata(mux.Metadata, demux.Metadata, o.Metadata, tracks);
            foreach (var t in tracks)
            {
                if (t.Out is not { } src) continue;
                var st = mux.AddStream(src.Par, src.TimeBase);
                (st.SampleAspectRatio, st.AvgFrameRate, st.RealFrameRate, st.Disposition, st.Metadata, st.Duration) =
                    (src.SampleAspectRatio, src.AvgFrameRate, src.RealFrameRate, src.Disposition, src.Metadata, src.Duration);
                t.Out = st;
            }
            mux.WriteHeader();
            queue = new MuxQueue(mux);
            header = true;
            // flush packets queued while waiting for the other streams, in dts order
            while (true)
            {
                Track? best = null;
                foreach (var t in tracks)
                    if (t.Pending.TryPeek(out var p) && (best is null || MathUtil.CompareTs(p.Dts, p.TimeBase, best.Pending.Peek().Dts, best.Pending.Peek().TimeBase) < 0)) best = t;
                if (best is null) break;
                using var q = best.Pending.Dequeue();
                WriteNow(best, q);
            }
        }

        void WriteNow(Track t, Packet p)
        {
            p.StreamIndex = t.Out!.Index;
            if (t.CodecName == "copy" && t.Out.Par is { CodecType: MediaType.Audio, SampleRate: > 0 } par && p.TimeBase.Num != 0 && p.Dts != FFConst.NoPts)
            {   // keeps the accuracy with coarse input time bases
                int samples = AudioUtil.FrameDuration(par, p.Size);
                p.Pts = p.Dts = MathUtil.RescaleDelta(p.TimeBase, p.Dts, new Rational(1, par.SampleRate), samples != 0 ? samples : par.FrameSize, ref t.RescaleLast, t.Out.TimeBase);
                p.Duration = MathUtil.RescaleQ(p.Duration, p.TimeBase, t.Out.TimeBase);
            }
            else if (p.TimeBase.Num != 0 && p.TimeBase != t.Out.TimeBase) p.RescaleTs(p.TimeBase, t.Out.TimeBase);
            p.TimeBase = t.Out.TimeBase;
            queue!.Write(p);
        }

        void Write(Track t, Packet p)
        {
            if (header) { WriteNow(t, p); return; }
            var q = new Packet();
            q.MoveFrom(p);
            t.Pending.Enqueue(q);
            TryHeader(false);
        }

        void DrainEncoder(Track t)
        {
            while (t.Encoder!.TryReceive(pkt))
            {
                pkt.TimeBase = t.EncTimeBase;
                Write(t, pkt);
                pkt.Unref();
            }
        }

        void DrainDecoder(Track t)
        {
            while (t.Decoder!.TryReceive(frame))
            {
                if (frame.IsVideo && t.Frames >= o.MaxVideoFrames) { frame.Unref(); continue; }
                t.Frames++;
                if (frame.IsVideo)
                {
                    t.FixVideoTimestamp(frame);
                    t.Video!.Process(frame);
                }
                EnsureOutput(t, frame);
                if (!frame.IsVideo) t.Timestamps.Process(frame, t.In.TimeBase);
                t.Converter!.Send(frame);
                while (t.Converter.TryReceive(frame)) t.Encoder!.Send(frame);
                frame.Unref();
                DrainEncoder(t);
            }
        }

        bool AllDone() => tracks.TrueForAll(x => x.In.Par.CodecType == MediaType.Video && x.Frames >= o.MaxVideoFrames);

        int errors = 0;
        foreach (var t in tracks)
        {
            if (t.CodecName == "copy") { EnsureOutput(t, null); continue; }
            if (t.In.Par.CodecType == MediaType.Video) t.Video = new(t.In);
            t.Decoder = CodecRegistry.CreateDecoder(t.In.Par, o.InputOptions);
            t.Decoder.PacketTimeBase = t.In.TimeBase;
            t.TsUnreliable = t.In.Par.CodecType == MediaType.Video && (demux.Flags & DemuxerFlags.NoTimestamps) != 0;
        }
        TryHeader(false);

        while (ReadFrame(demux, pkt))
        {
            var t = tracks.Find(x => x.In.Index == pkt.StreamIndex);
            if (t is null) { pkt.Unref(); continue; }
            (t.Times ??= new(clock, t.In)).Process(pkt);
            if (t.Decoder is null)
            {
                if (t.Times.StreamCopy(pkt, o.CopyInitialNonKeyFrames) && (t.In.Par.CodecType != MediaType.Video || t.Frames++ < o.MaxVideoFrames)) Write(t, pkt);
                pkt.Unref();
                if (AllDone()) break;
                continue;
            }
            if (t.TsUnreliable) pkt.Pts = pkt.Dts = FFConst.NoPts;
            try { t.Decoder.Send(pkt); }
            catch (FFmpegException e) { errors++; Log.Error($"Error while decoding stream #{t.In.Index}: {e.Message}"); }
            pkt.Unref();
            DrainDecoder(t);
            if (AllDone()) break;
        }
        foreach (var t in tracks)
        {
            if (t.Decoder is null) continue;
            try { t.Decoder.SendEof(); }
            catch (FFmpegException e) { errors++; Log.Error($"Error while flushing stream #{t.In.Index}: {e.Message}"); }
            DrainDecoder(t);
            if (t.Encoder is null) continue;
            t.Converter!.SendEof();
            while (t.Converter.TryReceive(frame)) t.Encoder.Send(frame);
            frame.Unref();
            DrainEncoder(t);
            t.Encoder.SendEof();
            DrainEncoder(t);
        }
        TryHeader(true);
        queue?.Flush();
        mux.WriteTrailer();
        queue?.Dispose();
        foreach (var t in tracks) t.Dispose();
        if (errors > 0) Log.Warn($"{errors} decoding errors");
        return 0;
    }

    private static readonly string[] s_statisticsKeys = ["BPS", "DURATION", "NUMBER_OF_BYTES", "NUMBER_OF_FRAMES", "_STATISTICS_TAGS", "_STATISTICS_WRITING_APP", "_STATISTICS_WRITING_DATE_UTC"];

    /// <summary>
    /// copy_meta, of_add_metadata and the start of avformat_write_header with av_dict_set semantics, including the resulting order
    /// (a replaced or deleted entry is overwritten by the last one).
    /// </summary>
    private static void SetMetadata(Dictionary<string, string> dst, Dictionary<string, string> input, List<string> assignments, List<Track> tracks)
    {
        var list = input.ToList();
        foreach (var k in (ReadOnlySpan<string>)["creation_time", "company_name", "product_name", "product_version"]) Set(k, "");
        // reenc_delete_stale_metadata: entries that describe the source file or its encoder
        bool any = tracks.Exists(static t => t.CodecName != "copy"), audio = tracks.Exists(static t => t.CodecName != "copy" && t.In.Par.CodecType == MediaType.Audio);
        foreach (var (k, _) in list.ToArray())
        {
            bool stale = k is "major_brand" or "minor_version" or "compatible_brands" ||
                audio && k is "iTunPGAP" or "comment-iTunPGAP-eng" or "iTunSMPB" or "comment-iTunSMPB-eng" or "gapless_playback" or "iTunNORM" or "comment-iTunNORM-eng" ||
                any && (k is "encoded_by" or "encoding_tool" or "vendor_id" ||
                    Array.Exists(s_statisticsKeys, p => k.StartsWith(p, StringComparison.Ordinal)));
            if (stale && !assignments.Exists(m => m.StartsWith(k + "=", StringComparison.Ordinal))) Set(k, "");
        }
        foreach (var m in assignments)
        {
            int eq = m.IndexOf('=');
            if (eq <= 0) throw FFmpegException.InvalidArgument($"no '=' character in metadata string {m}");
            Set(m[..eq], m[(eq + 1)..]);
        }
        Set("encoder", "");
        foreach (var (k, v) in list) dst[k] = v;

        void Set(string key, string value)
        {
            int i = list.FindIndex(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (i >= 0)
            {
                list[i] = list[^1];
                list.RemoveAt(list.Count - 1);
            }
            if (value.Length > 0) list.Add(new(key, value));
        }
    }

    /// <summary>An error while demuxing ends the input like the end of the file (input_thread).</summary>
    private static bool ReadFrame(Demuxer demux, Packet pkt)
    {
        try { return demux.ReadFrame(pkt); }
        catch (FFmpegException e)
        {
            Log.Error($"Error during demuxing: {e.Message}");
            pkt.Unref();
            return false;
        }
    }

    /// <summary>-map file:type:index | file:index, or the default: best video and best audio stream.</summary>
    private static List<Track> SelectStreams(ToolOptions o, Demuxer d)
    {
        var list = new List<Track>();
        void Add(MediaStream s)
        {
            string? codec = s.Par.CodecType switch { MediaType.Video => o.VideoCodec, MediaType.Audio => o.AudioCodec, _ => o.SubtitleCodec ?? "copy" };
            if (s.Par.CodecType == MediaType.Video && o.NoVideo || s.Par.CodecType == MediaType.Audio && o.NoAudio) return;
            if (codec == "copy" || s.Par.CodecType is MediaType.Video or MediaType.Audio) list.Add(new(s) { CodecName = codec });
        }
        if (o.Maps.Count == 0)
        {
            var v = d.Streams.Where(static s => s.Par.CodecType == MediaType.Video).MaxBy(static s => (long)s.Par.Width * s.Par.Height);
            var a = d.Streams.Where(static s => s.Par.CodecType == MediaType.Audio).MaxBy(static s => s.Par.ChannelLayout.Channels);
            if (v is not null) Add(v);
            if (a is not null) Add(a);
            return list;
        }
        foreach (var m in o.Maps)
        {
            var parts = m.TrimEnd('?').Split(':');
            IEnumerable<MediaStream> q = d.Streams;
            int i = 1;
            if (parts.Length > i && parts[i] is "v" or "a" or "s" or "d")
            {
                var type = parts[i] switch { "v" => MediaType.Video, "a" => MediaType.Audio, "s" => MediaType.Subtitle, _ => MediaType.Data };
                q = q.Where(s => s.Par.CodecType == type);
                i++;
            }
            if (parts.Length > i) q = q.Skip(int.Parse(parts[i])).Take(1);
            foreach (var s in q) Add(s);
        }
        return list;
    }
}
