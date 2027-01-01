// Port of fftools/ffmpeg_mux.c and the file level parts of fftools/ffmpeg_mux_init.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Format.Iamf;
using SharpFF.Format.Images;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>OutputFile and Muxer: collects the streams, writes the header when all are known, then interleaves the packets.</summary>
internal sealed class OutputFile : IDisposable
{
    private static readonly HashSet<string> s_variableFrameRate =
    [
        "apng", "flv", "framecrc", "framehash", "framemd5", "gif", "hash", "lrc", "matroska", "md5", "mov", "mp4", "mpegts", "null", "nut", "rcwt", "scc", "srt", "streamhash", "sup", "ttml",
        "uncodedframecrc", "webm", "webp", "webvtt",
    ];

    public readonly ToolOptions Global;
    public readonly FileOptions Options;
    public readonly int Index;
    public readonly MuxerInfo Info;
    public readonly long StartTime, RecordingTime = long.MaxValue;
    private readonly long _limitFileSize = long.MaxValue;
    public readonly List<OutputStream> Streams = [];
    /// <summary>The streams' <see cref="OutputStream.St"/>, for matching specifiers.</summary>
    public readonly List<MediaStream> Descriptions = [];
    private Muxer? _mux;
    private MuxQueue? _queue;
    private FrameSyncQueue? _encoderQueue;
    private PacketSyncQueue? _muxSync;
    private readonly Frame _frame = new();
    private readonly Packet _pkt = new();
    private bool _headerWritten, _opened;
    private readonly List<StreamGroup> _groups = [];

    /// <summary>AVFMT_VARIABLE_FPS.</summary>
    public bool VariableFrameRate => s_variableFrameRate.Contains(Info.Name);
    /// <summary>Number of streams in the output files before this one.</summary>
    public int FirstStream;
    public bool Finished => _done || Streams.TrueForAll(static s => s.MuxDone);
    private bool _done;

    /// <summary>What was written so far; the time is the end of the last packet in microseconds.</summary>
    public long Bytes, VideoPackets, Time;

    /// <summary>First half of of_open: the limits and the format. The caller then adds the streams and calls <see cref="Open"/>.</summary>
    public OutputFile(ToolOptions global, FileOptions o, int index)
    {
        (Global, Options, Index) = (global, o, index);
        StartTime = o.Time("ss");
        long stop = o.Time("to");
        if (o.Get("t") is { } t)
        {
            RecordingTime = ParseUtils.Duration(t);
            if (stop != FFConst.NoPts) Log.Warn("-t and -to cannot be used together; using -t.");
        }
        else if (stop != FFConst.NoPts)
        {
            long s = StartTime == FFConst.NoPts ? 0 : StartTime;
            if (stop <= s) throw SharpFFException.InvalidArgument("-to value smaller than -ss; aborting.");
            RecordingTime = stop - s;
        }
        if (RecordingTime < 0) throw SharpFFException.InvalidArgument("-t value must be non-negative; aborting.");
        if (o.Get("fs") is { } fs) _limitFileSize = ToolOptions.ParseLong(fs);
        string? format = o.Get("f");
        Info = global.Job is { } job && job.Sinks.TryGetValue(o.Url, out var sink) ? sink : (format is null ? FormatRegistry.GuessMuxer(o.Url) : FormatRegistry.FindMuxer(format))
            ?? (format is null ? throw SharpFFException.InvalidArgument($"Unable to choose an output format for '{o.Url}'; use a standard extension for the filename or specify the format manually.")
                : throw SharpFFException.InvalidArgument($"Requested output format '{format}' is not known."));
    }

    /// <summary>av_guess_codec.</summary>
    public CodecId DefaultCodec(MediaType type)
    {
        var info = Info.Name is "segment" or "stream_segment,ssegment" && FormatRegistry.GuessMuxer(Options.Url) is { } inner ? inner : Info;
        return type switch
        {
            MediaType.Video => info.GuessVideoCodec?.Invoke(Options.Url) is { } g and not CodecId.None ? g : info.VideoCodec,
            MediaType.Audio => info.AudioCodec,
            MediaType.Subtitle => info.SubtitleCodec,
            _ => CodecId.None,
        };
    }

    /// <summary>C compares only the names, and destroys an input that is written in another way, such as "./a.mkv" and "a.mkv".</summary>
    private static bool IsSameFile(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        || UrlProtocols.IsFile(a) && Path.GetFullPath(UrlProtocols.Path(a)) == Path.GetFullPath(UrlProtocols.Path(b));

    /// <summary>Second half of of_open.</summary>
    public void Open(IReadOnlyList<InputFile> inputs)
    {
        string url = Options.Url == "-" ? "pipe:" : Options.Url;
        if (Streams.Count == 0 && !Info.NoStreams) throw SharpFFException.InvalidArgument("Output file does not contain any stream");
        var stream = Global.Job?.Streams.GetValueOrDefault(url);
        if (Info.Name == "webm_chunk" && Image2Demuxer.FrameFileName(url, 1, false) is null) throw SharpFFException.InvalidArgument($"Output filename '{url}' does not contain a frame number");
        if (stream is null && UrlProtocols.IsFile(url) && (!Info.NoFile || Info.Name == "image2" && Image2Demuxer.FrameFileName(url, 1, false) is null))
        {   // assert_file_overwrite
            bool exists = Path.Exists(UrlProtocols.Path(url));
            if (exists && Global.Overwrite != true) throw new FileExistsException($"File '{url}' already exists. Exiting.");
            foreach (var i in inputs)
                if (Global.Job?.Streams.ContainsKey(i.Options.Url) != true && !i.Demuxer.NamesFiles && (i.Demuxer.Url == url || exists && IsSameFile(i.Demuxer.Url, url)))
                    throw SharpFFException.InvalidArgument($"Output {url} same as Input #{i.Index} - exiting. FFmpeg cannot edit existing files in-place.");
        }
        foreach (var spec in Options.All("stream_group"))
        {
            var g = StreamGroupSpec.Add(spec.Value, _groups, Streams.Count,
                (file, i) => file < inputs.Count && i < inputs[file].Demuxer.StreamGroups.Count ? inputs[file].Demuxer.StreamGroups[i] : throw SharpFFException.InvalidArgument($"Invalid input stream group: {file}:{i}"),
                static s => StreamSpecifier.ParseDisposition(s, 0));
            if (g.Type is StreamGroupType.IamfAudioElement or StreamGroupType.IamfMixPresentation) foreach (int i in g.StreamIndexes) Streams[i].FixedFrameSize = true;
        }
        var opts = Options.FormatOptions();
        // muxers may read codec options that were given for one stream only (as "strict")
        foreach (var o in Options.Library) if (o.Name != "flags" && o.Name != "fflags") opts.TryAdd(o.Name, o.Value);
        opts.TryAdd("max_delay", ((int)(Options.Number("muxdelay", 0.7) * 1_000_000)).ToString());
        if (Options.Number("muxpreload", 0) is var preload and not 0) opts["preload"] = ((long)(preload * 1_000_000)).ToString(); // only the MPEG program stream muxers have it
        _mux = stream is not null ? FormatRegistry.CreateMuxer(Info, stream, opts)
            : Info.NoFile ? FormatRegistry.CreateMuxer(Info, url, opts)
            : FormatRegistry.CreateMuxer(url, Info.Name.Split(',')[0], opts);
        if (RecordingTime != long.MaxValue) _mux.Duration = RecordingTime;
        AddPrograms(_mux);
        StreamSetup.CopyMetadata(this, _mux, inputs);
        foreach (var s in Streams)
            if (s.EncoderInfo is not null && s.Type == MediaType.Video && Options.ForStream("force_key_frames", Descriptions, s.St) is { } spec) s.KeyFrames = new(spec, _mux.Chapters);
        SetUpQueues();
        _opened = true;
        TryWriteHeader();
    }

    /// <summary>of_add_programs: -program title=a:program_num=1:st=0:st=1.</summary>
    private void AddPrograms(Muxer mux)
    {
        int count = 0;
        foreach (var o in Options.All("program"))
        {
            int id = ++count;
            string? title = null;
            var streams = new List<int>();
            for (int p = 0; p < o.Value.Length; p++)
            {
                var (key, value) = OptionText.KeyValue(o.Value, ref p, "=", ":");
                switch (key)
                {
                    case "program_num": id = Number(value); break;
                    case "title": title ??= value; break;
                    case "st": streams.Add(Number(value)); break;
                    default: throw SharpFFException.InvalidArgument($"Unknown program key {key}.");
                }
            }
            var program = mux.Programs.Find(x => x.Id == id);
            if (program is null) mux.Programs.Add(program = new(id));
            if (title is not null) Meta.Set(program.Metadata, "title", title);
            foreach (int i in streams)
                if ((uint)i >= (uint)Streams.Count) Log.Error($"stream index {i} is not valid");
                else if (!program.StreamIndexes.Contains(i)) program.StreamIndexes.Add(i);
        }

        static int Number(string s) => int.TryParse(s, out int n) ? n : ToolOptions.ParseInt(s);
    }

    /// <summary>setup_sync_queues.</summary>
    private void SetUpQueues()
    {
        bool shortest = Options.Flag("shortest"), limited = false, limitedEncoder = false, fixedSize = false;
        double buffer = Options.Number("shortest_buf_duration", 10);
        int encoded = 0, interleaved = 0;
        if (Streams.Exists(static s => s.Type == MediaType.Video)) foreach (var s in Streams) s.PadAudio();
        foreach (var s in Streams)
        {
            bool enc = s.EncoderInfo is not null; // audio and video
            if (enc) encoded++;
            if (s.Type != MediaType.Attachment) interleaved++;
            limited |= s.MaxFrames < long.MaxValue;
            limitedEncoder |= enc && s.MaxFrames < long.MaxValue;
            fixedSize |= enc && s.Type == MediaType.Audio;
        }
        if (!(interleaved > 1 && shortest || interleaved > 0 && limited || fixedSize)) return;
        if (shortest && encoded > 1 || limitedEncoder || fixedSize)
        {
            _encoderQueue = new(buffer);
            foreach (var s in Streams) if (s.EncoderInfo is not null) s.EncoderQueueIndex = _encoderQueue.Add(shortest || s.MaxFrames < long.MaxValue, s.MaxFrames);
        }
        if (interleaved > encoded && (shortest || limited))
        {
            _muxSync = new(buffer);
            foreach (var s in Streams) if (s.Type != MediaType.Attachment) s.MuxQueueIndex = _muxSync.Add(shortest || s.MaxFrames < long.MaxValue, s.MaxFrames);
        }
    }

    public void SetFrameSize(OutputStream s, int samples) => _encoderQueue?.SetFrameSamples(s.EncoderQueueIndex, samples);
    public void SetCutSampleRate(OutputStream s, int rate)
    {
        if (_muxSync is not null && _encoderQueue is not null && s.Filters is null) _muxSync.SetCutSampleRate(s.MuxQueueIndex, rate);
    }

    // ----- encoder side -----

    /// <summary>send_to_enc: through the sync queue, if there is one. Null is the end of the stream.</summary>
    public void SendToEncoder(OutputStream s, Frame? f)
    {
        if (_encoderQueue is not { } q)
        {
            s.Encode(f);
            return;
        }
        if (f is not null && q.IsTransparent(s.EncoderQueueIndex))
        {
            if (!q.IsFinished(s.EncoderQueueIndex)) s.Encode(f);
            return;
        }
        if (f is null) s.Finished = true;
        q.Send(s.EncoderQueueIndex, f);
        while (true)
        {
            int r = q.Receive(-1, _frame);
            if (r == FrameSyncQueue.Again) break;
            if (r == FrameSyncQueue.Eof)
            {
                foreach (var x in Streams) if (x.EncoderQueueIndex >= 0 && x.Encoder is null) throw SharpFFException.InvalidArgument("Could not open encoder before EOF");
                foreach (var x in Streams) if (x.EncoderQueueIndex >= 0) x.Encode(null);
                break;
            }
            var target = ByQueue(r, true);
            target.Encode(_frame);
            _frame.Unref();
            if (target.Finished) q.Send(r, null); // the encoder has reached the recording time
        }
        foreach (var x in Streams) if (x.EncoderQueueIndex >= 0 && q.IsFinished(x.EncoderQueueIndex)) x.Finished = true;
    }

    private OutputStream ByQueue(int index, bool encoder)
    {
        foreach (var s in Streams) if ((encoder ? s.EncoderQueueIndex : s.MuxQueueIndex) == index) return s;
        throw new InvalidOperationException("no stream has this queue");
    }

    // ----- muxer side -----

    public void StreamReady() => TryWriteHeader();

    private void TryWriteHeader()
    {
        if (_headerWritten || !_opened || !Streams.TrueForAll(static s => s.Ready)) return;
        var mux = _mux!;
        foreach (var s in Streams)
        {
            var d = s.St;
            if (s.CopiesTag) mux.DropForeignTag(d.Par);
            var st = s.St = mux.AddStream(d.Par, d.TimeBase);
            (st.Id, st.SampleAspectRatio, st.AvgFrameRate, st.RealFrameRate, st.Disposition, st.Metadata, st.Duration) =
                (d.Id, d.SampleAspectRatio, d.AvgFrameRate, d.RealFrameRate, d.Disposition, d.Metadata, d.Duration);
            Descriptions[st.Index] = st;
        }
        mux.StreamGroups.AddRange(_groups);
        SharpFF.Format.Mux.MuxInit.Prepare(mux);
        mux.WriteHeader();
        mux.FlushIfNeeded();
        _headerWritten = true;
        _queue = new(mux, i => !Streams[i.Index].Encodes, mux.Options.GetValueOrDefault("output_ts_offset") is { } shift ? ParseUtils.Duration(shift) : 0);
        while (true)
        {   // what arrived before the header, in dts order
            OutputStream? best = null;
            foreach (var s in Streams)
            {
                if (!s.Pending.TryPeek(out var p)) continue;
                if (p.P is null) { best = s; break; }
                if (best is null || MathUtil.CompareTs(p.P.Dts, p.P.TimeBase, best.Pending.Peek().P!.Dts, best.Pending.Peek().P!.TimeBase) < 0) best = s;
            }
            if (best is null) break;
            var (pkt, dts) = best.Pending.Dequeue();
            MuxNow(best, pkt, dts);
            pkt?.Dispose();
        }
    }

    /// <summary>Takes the content of a packet of an encoder or a stream copy; null is the end of the stream.</summary>
    public void Mux(OutputStream s, Packet? p, long dts)
    {
        if (_headerWritten) { MuxNow(s, p, dts); return; }
        Packet? q = null;
        if (p is not null)
        {
            q = new();
            q.MoveFrom(p);
        }
        s.Pending.Enqueue((q, dts));
    }

    /// <summary>mux_packet_filter.</summary>
    private void MuxNow(OutputStream s, Packet? p, long dts)
    {
        if (s.MuxDone || _done) return;
        bool eof = p is null;
        if (p is not null && !s.Encodes)
        {
            var r = s.StreamCopy(p, dts);
            if (r == OutputStream.CopyResult.Skip) return;
            if (r == OutputStream.CopyResult.End) (p, eof) = (null, true);
        }
        if (s.Filters is { } f)
        {
            p?.RescaleTs(p.TimeBase, f.InputTimeBase);
            f.Send(p);
            var q = s.FilteredPacket;
            while (f.TryReceive(q))
            {
                q.TimeBase = f.OutputTimeBase;
                Synchronize(s, q, ref eof);
                q.Unref();
            }
            if (p is null) Synchronize(s, null, ref eof);
        }
        else Synchronize(s, p, ref eof);
        if (eof) s.MuxDone = s.Finished = true;
        if (_done) foreach (var x in Streams) x.MuxDone = x.Finished = true;
    }

    /// <summary>sync_queue_process.</summary>
    private void Synchronize(OutputStream s, Packet? p, ref bool eof)
    {
        if (_muxSync is not { } q || s.MuxQueueIndex < 0)
        {
            if (p is not null) Write(s, p);
            return;
        }
        if (!q.Send(s.MuxQueueIndex, p)) { eof = true; return; }
        while (true)
        {
            int r = q.Receive(-1, _pkt);
            if (r == PacketSyncQueue.Again) break;
            if (r == PacketSyncQueue.Eof) { _done = true; return; }
            Write(ByQueue(r, false), _pkt);
            _pkt.Unref();
            if (_done) return;
        }
        eof |= q.IsFinished(s.MuxQueueIndex);
    }

    /// <summary>write_packet.</summary>
    private void Write(OutputStream s, Packet p)
    {
        if (_limitFileSize != long.MaxValue && _mux!.IO.Position >= _limitFileSize) { _done = true; return; }
        p.StreamIndex = s.St.Index;
        Bytes += p.Size;
        s.Written = true;
        if (s.Type == MediaType.Video) VideoPackets++;
        if (p.Dts != FFConst.NoPts) Time = Math.Max(Time, MathUtil.RescaleQ(p.Dts + p.Duration, p.TimeBase, Rational.TimeBaseQ));
        _queue!.Write(p);
    }

    /// <summary>of_write_trailer.</summary>
    public void Close()
    {
        if (!_headerWritten) throw SharpFFException.InvalidArgument("Nothing was written into output file, because at least one of its streams received no packets.");
        try { _queue!.Flush(); }
        catch (Exception e) when (e is SharpFFException or IOException or UnauthorizedAccessException)
        {
            // as in C the trailer is written also after an error, and the first error counts
            try { _mux!.WriteTrailer(); }
            catch (Exception x) when (x is SharpFFException or IOException or UnauthorizedAccessException) { }
            throw;
        }
        _mux!.WriteTrailer();
        // check_written
        if ((Global.AbortOn & 2) != 0 && Streams.Exists(static s => !s.Written)) throw SharpFFException.InvalidArgument("Empty output stream");
        if ((Global.AbortOn & 1) != 0 && !Streams.Exists(static s => s.Written)) throw SharpFFException.InvalidArgument("Output file is empty, nothing was encoded");
    }

    public void Dispose()
    {
        foreach (var s in Streams) s.Dispose();
        _queue?.Dispose();
        _mux?.Dispose();
        _frame.Dispose();
        _pkt.Dispose();
    }
}

/// <summary>AVERROR_EXIT for an output file that must not be overwritten.</summary>
internal sealed class FileExistsException(string message) : Exception(message);
