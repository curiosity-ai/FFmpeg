using FFmpeg.Codec;
using FFmpeg.Codec.Pcm;
using FFmpeg.Format;
using FFmpeg.Format.Mux;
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
        public string? CodecName, EncoderName;
        public long Frames;
        public Rational EncTimeBase;
        /// <summary>av_rescale_delta state of stream copied audio.</summary>
        public long RescaleLast = FFConst.NoPts;
        public readonly Queue<Packet> Pending = new();
        /// <summary>DECODER_FLAG_TS_UNRELIABLE: raw elementary streams, whose packet times are made up.</summary>
        public bool TsUnreliable;
        public InputTimestamps? Times;
        public InputVideo? Video;
        public SubtitleTrack? Subtitles;
        private long _lastPts = FFConst.NoPts, _lastDuration;
        public long LastDuration => _lastDuration;

        /// <summary>video_frame_process: best effort timestamps, extrapolated when there are none.</summary>
        public void FixVideoTimestamp(Frame f)
        {
            if (f.BestEffortTimestamp != FFConst.NoPts || TsUnreliable) f.Pts = f.BestEffortTimestamp;
            if (f.Pts == FFConst.NoPts) f.Pts = _lastPts == FFConst.NoPts ? 0 : _lastPts + _lastDuration;
            _lastDuration = EstimateDuration(f);
            _lastPts = f.Pts;
            // frames that leave a filter graph without duration get the one of its frame rate
            if (f.Duration == 0 && GuessFrameRate(In) is { Num: > 0, Den: > 0 } fr) f.Duration = MathUtil.RescaleQ(1, fr.Invert(), In.TimeBase);
        }

        /// <summary>av_guess_frame_rate, without its case for interlaced codecs.</summary>
        private static Rational GuessFrameRate(MediaStream st)
        {
            Rational fr = st.RealFrameRate, avg = st.AvgFrameRate;
            return avg is { Num: > 0, Den: > 0 } && fr is { Num: > 0, Den: > 0 } && (double)avg.Num / avg.Den < 70 && (double)fr.Num / fr.Den > 210 ? avg : fr;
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
        public void Dispose() { Decoder?.Dispose(); Encoder?.Dispose(); Converter?.Dispose(); Subtitles?.Dispose(); }
    }

    public static int Run(ToolOptions o)
    {
        LavfiDemuxer.Register();
        using var demux = FormatRegistry.Open(o.Input, o.InputFormat, o.InputOptions);
        double muxDelay = o.OutputOptions.GetDouble("muxdelay", 0.7);
        o.OutputOptions.TryAdd("max_delay", ((int)(muxDelay * 1_000_000)).ToString());
        using var mux = FormatRegistry.CreateMuxer(o.Output, o.OutputFormat, o.OutputOptions);
        var muxInfo = o.OutputFormat is null ? FormatRegistry.GuessMuxer(o.Output)! : FormatRegistry.FindMuxer(o.OutputFormat)!;
        var tracks = SelectStreams(o, demux, muxInfo);
        foreach (var t in tracks) // guess_input_channel_layout
            if (t.In.Par is { CodecType: MediaType.Audio, ChannelLayout: { Order: ChannelOrder.Unspecified, Channels: > 0 and var ch } }) t.In.Par.ChannelLayout = ChannelLayout.Default(ch);
        foreach (var s in demux.Streams) s.Discard = !tracks.Exists(t => t.In == s);
        if (tracks.Count == 0 && !muxInfo.NoStreams) throw FFmpegException.InvalidArgument("Output file does not contain any stream");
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
                par = StreamSetup.CopyParameters(t.In.Par);
                tb = t.In.TimeBase;
                if (t.In.SampleAspectRatio.Num != 0) par.SampleAspectRatio = t.In.SampleAspectRatio;
            }
            else
            {
                if (f is null && t.Converter is null) return; // never produced a frame
                CodecId def = t.In.Par.CodecType != MediaType.Video ? muxInfo.AudioCodec : muxInfo.GuessVideoCodec?.Invoke(o.Output) is { } g and not CodecId.None ? g : muxInfo.VideoCodec;
                var enc = (t.CodecName is { } n ? CodecRegistry.FindEncoder(n) : CodecRegistry.FindEncoder(def))
                    ?? throw new FFmpegException(ErrorCode.EncoderNotFound, $"no encoder '{t.CodecName ?? CodecDescriptors.GetName(def)}'");
                t.EncoderName = enc.Name;
                if (t.Converter is null)
                {
                    t.Converter = FrameConverter.Create(o, enc, f!, t.In, t.Decoder!.Par);
                    t.Converter.TimeBase = t.EncTimeBase = t.In.TimeBase;
                    if (f!.IsVideo) return; // opened with the first filtered frame
                }
                else if (f is not null) t.Converter.UpdateVideoParameters(f);
                par = t.Converter.OutputParameters;
                tb = t.EncTimeBase;
                t.Encoder = enc.Create(par, tb, o.OutputOptions);
                t.Converter.FrameSize = t.Encoder.FrameSize;
                par = t.Encoder.Par;
            }
            t.Out = new MediaStream(0) { Par = par, TimeBase = tb, SampleAspectRatio = par.SampleAspectRatio, AvgFrameRate = t.Converter is not null && par.CodecType == MediaType.Video ? t.Converter.OutputParameters.FrameRate : t.In.AvgFrameRate, RealFrameRate = t.In.RealFrameRate, Disposition = t.In.Disposition,
                Duration = t.In.Duration == FFConst.NoPts ? FFConst.NoPts : MathUtil.RescaleQ(t.In.Duration, t.In.TimeBase, tb),
                Metadata = StreamSetup.StreamMetadata(t.In, t.CodecName == "copy" ? null : t.EncoderName) };
        }

        void TryHeader(bool force)
        {
            if (header || !force && tracks.Any(static t => t.Out is null)) return;
            StreamSetup.CopyGlobal(demux, mux, tracks.Exists(static t => t.Encoder is not null && t.In.Par.CodecType == MediaType.Audio), tracks.Exists(static t => t.Encoder is not null && t.In.Par.CodecType == MediaType.Video));
            foreach (var kv in o.Metadata)
            {
                int eq = kv.IndexOf('=');
                if (eq < 0) throw FFmpegException.InvalidArgument($"No '=' character in metadata string {kv}.");
                if (eq + 1 < kv.Length) Meta.Set(mux.Metadata, kv[..eq], kv[(eq + 1)..]);
                else Meta.Remove(mux.Metadata, kv[..eq]);
            }
            StreamSetup.Identify(mux);
            foreach (var t in tracks)
            {
                if (t.Out is not { } src) continue;
                var st = mux.AddStream(src.Par, src.TimeBase);
                (st.SampleAspectRatio, st.AvgFrameRate, st.RealFrameRate, st.Disposition, st.Metadata, st.Duration) =
                    (src.SampleAspectRatio, src.AvgFrameRate, src.RealFrameRate, src.Disposition, src.Metadata, src.Duration);
                t.Out = st;
            }
            StreamSetup.SetDispositions(mux);
            MuxInit.Prepare(mux);
            mux.WriteHeader();
            queue = new MuxQueue(mux, s => tracks.Exists(t => t.Out == s && t.Encoder is null));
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
                if (frame.IsVideo)
                {
                    t.FixVideoTimestamp(frame);
                    t.Video!.Process(frame);
                }
                if (t.Converter is null) EnsureOutput(t, frame);
                if (!frame.IsVideo) t.Timestamps.Process(frame, t.In.TimeBase);
                t.Converter!.Send(frame, t.LastDuration);
                DrainConverter(t);
            }
        }

        void DrainConverter(Track t)
        {
            while (t.Converter!.TryReceive(frame))
            {
                if (frame.IsVideo && t.Frames >= o.MaxVideoFrames) { frame.Unref(); continue; }
                t.Frames++;
                if (t.Encoder is null) EnsureOutput(t, frame);
                t.Encoder!.Send(frame);
                DrainEncoder(t);
            }
            frame.Unref();
        }

        bool AllDone() => tracks.TrueForAll(x => x.In.Par.CodecType == MediaType.Video && x.Frames >= o.MaxVideoFrames);

        int errors = 0;
        foreach (var t in tracks)
        {
            if (t.CodecName == "copy") { EnsureOutput(t, null); continue; }
            if (t.In.Par.CodecType == MediaType.Subtitle)
            {
                t.Subtitles = new SubtitleTrack(o, t.In, muxInfo, t.CodecName);
                t.Out = t.Subtitles.Out;
                continue;
            }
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
            if (t.Subtitles is not null)
            {
                t.Subtitles.Process(pkt, false, p => Write(t, p));
                pkt.Unref();
                continue;
            }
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
            if (t.Subtitles is not null) t.Subtitles.Process(pkt, true, p => Write(t, p));
            if (t.Decoder is null) continue;
            try { t.Decoder.SendEof(); }
            catch (FFmpegException e) { errors++; Log.Error($"Error while flushing stream #{t.In.Index}: {e.Message}"); }
            DrainDecoder(t);
            if (t.Converter is null) // not a single frame: configure everything from the stream parameters
            {
                using var fallback = StreamSetup.FallbackFrame(t.Decoder.Par) ?? throw FFmpegException.InvalidData($"Cannot determine format of input stream #{t.In.Index} after EOF");
                EnsureOutput(t, fallback);
                t.Converter!.TimeBase = t.EncTimeBase = fallback.IsVideo ? new(1, 1_000_000) : new(1, t.Converter.OutputParameters.SampleRate);
            }
            t.Converter!.SendEof();
            DrainConverter(t);
            if (t.Encoder is null) EnsureOutput(t, null); // no filtered frames: initialise anyway
            t.Encoder!.SendEof();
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
    private static List<Track> SelectStreams(ToolOptions o, Demuxer d, MuxerInfo mux)
    {
        var list = new List<Track>();
        void Add(MediaStream s)
        {
            string? codec = s.Par.CodecType switch { MediaType.Video => o.VideoCodec, MediaType.Audio => o.AudioCodec, MediaType.Subtitle => o.SubtitleCodec, _ => "copy" };
            if (s.Par.CodecType == MediaType.Video && o.NoVideo || s.Par.CodecType == MediaType.Audio && o.NoAudio || s.Par.CodecType == MediaType.Subtitle && o.NoSubtitle) return;
            if (codec == "copy" || s.Par.CodecType is MediaType.Video or MediaType.Audio or MediaType.Subtitle) list.Add(new(s) { CodecName = codec });
        }
        if (o.Maps.Count == 0)
        {
            var v = d.Streams.Where(static s => s.Par.CodecType == MediaType.Video).MaxBy(static s => (s.Disposition & Disposition.AttachedPic) != 0 ? 1 : (long)s.Par.Width * s.Par.Height + ((s.Disposition & Disposition.Default) != 0 ? 5000000 : 0));
            var a = d.Streams.Where(static s => s.Par.CodecType == MediaType.Audio).MaxBy(static s => s.Par.ChannelLayout.Channels + ((s.Disposition & Disposition.Default) != 0 ? 5000000 : 0));
            if (mux is { VideoCodec: CodecId.None, AudioCodec: CodecId.None, GuessVideoCodec: null }) (v, a) = (null, null);
            if (v is not null) Add(v);
            if (a is not null) Add(a);
            if (SubtitleTrack.SelectDefault(d, mux, o.SubtitleCodecSet) is { } sub) Add(sub);
            return list;
        }
        foreach (var m in o.Maps)
        {
            var parts = m.TrimEnd('?').Split(':');
            IEnumerable<MediaStream> q = d.Streams;
            int i = int.TryParse(parts[0], out _) ? 1 : 0;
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
