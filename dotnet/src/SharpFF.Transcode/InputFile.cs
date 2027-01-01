// Port of fftools/ffmpeg_demux.c and fftools/ffmpeg_dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>InputFile and Demuxer: opens and seeks an input, corrects packet timestamps and feeds decoders and stream copies.</summary>
internal sealed class InputFile : IDisposable
{
    private readonly ToolOptions _global;
    public readonly FileOptions Options;
    public readonly int Index;
    public readonly Demuxer Demuxer;
    public readonly List<InputStream> Streams = [];
    /// <summary>-ss, or NoPts.</summary>
    public readonly long StartTime = FFConst.NoPts;
    public readonly long RecordingTime = long.MaxValue;
    public readonly long InputTsOffset;
    public long TsOffset, StartTimeEffective;
    private static readonly (string Spec, string Name)[] s_forcedCodecs = [("v", "video_codec"), ("a", "audio_codec"), ("s", "subtitle_codec"), ("d", "data_codec")];
    private readonly bool _accurateSeek;
    // -readrate
    private readonly float _rate, _catchUp;
    private readonly double _burst;
    private long _clock, _lag, _resumeTime, _resumeProgress;
    private int _loop;
    private long _offsetDiscont, _lastTs, _duration; // like C, the first packet is compared with 0
    private Rational _durationTb = new(1, 1);
    private (long Ts, Rational Tb) _maxPts = (FFConst.NoPts, new(1, 1)), _minPts = (FFConst.NoPts, new(1, 1));
    private readonly Packet _pkt = new(), _filtered = new();

    public bool Finished { get; private set; }
    /// <summary>Decoding time reached so far, for choosing the input to read next.</summary>
    public long Progress { get; private set; } = long.MinValue;
    /// <summary>How often the file will be repeated; -1 for ever.</summary>
    public int Loops => _loop;
    public bool CopyTs => _global.CopyTs;
    public bool ExitOnError => _global.ExitOnError;
    public bool NoTimestamps => (Demuxer.Flags & DemuxerFlags.NoTimestamps) != 0;

    /// <summary>ifile_open.</summary>
    public InputFile(ToolOptions global, FileOptions o, int index)
    {
        (_global, Options, Index) = (global, o, index);
        o.Apply();
        long stop = o.Time("to"), start = o.Time("ss"), sseof = o.Time("sseof");
        if (o.Get("t") is { } t)
        {
            RecordingTime = ParseUtils.Duration(t);
            if (stop != FFConst.NoPts) Log.Warn("-t and -to cannot be used together; using -t.");
        }
        else if (stop != FFConst.NoPts)
        {
            long s = start == FFConst.NoPts ? 0 : start;
            if (stop <= s) throw SharpFFException.InvalidArgument("-to value smaller than -ss; aborting.");
            RecordingTime = stop - s;
        }
        if (RecordingTime < 0) throw SharpFFException.InvalidArgument("-t value must be non-negative; aborting.");
        InputTsOffset = o.Get("itsoffset") is { } off ? ParseUtils.Duration(off) : 0;
        _loop = o.Get("stream_loop") is { } l ? ToolOptions.ParseInt(l) : 0;
        _accurateSeek = o.Flag("accurate_seek", true);
        _rate = (float)o.Number("readrate", 0);
        if (_rate < 0) throw SharpFFException.InvalidArgument("Option -readrate must be non-negative.");
        if (_rate == 0 && o.Flag("re")) _rate = 1;
        if (_rate != 0)
        {
            _burst = o.Number("readrate_initial_burst", 0) is var burst and not 0 ? burst : 0.5;
            _catchUp = (float)o.Number("readrate_catchup", 0) is var c and not 0 ? c : (float)(_rate * 1.05);
            if (_burst < 0) throw SharpFFException.InvalidArgument("Option -readrate_initial_burst must be non-negative.");
            if (_catchUp < _rate) throw SharpFFException.InvalidArgument("Option -readrate_catchup must not be less than -readrate.");
        }

        var opts = o.FormatOptions();
        string? format = o.Get("f");
        var forced = format is null ? null : FormatRegistry.FindDemuxer(format) ?? throw SharpFFException.InvalidArgument($"Unknown input format: '{format}'");
        // options some demuxers have
        bool Has(string name) => forced is not null && AvOptions.IsDemuxerOption(forced.Name, name);
        if (o.Get("ar") is { } ar) opts["sample_rate"] = ar;
        if (o.Get("ac") is { } ac && Has("ch_layout")) opts["ch_layout"] = ac + "C";
        if (o.Get("ch_layout") is { } cl && Has("ch_layout")) opts["ch_layout"] = cl;
        if (o.Get("r") is { } rate && Has("framerate")) opts["framerate"] = rate;
        if (o.Get("s") is { } size) opts["video_size"] = size;
        if (o.Get("pix_fmt") is { } pix) opts["pixel_format"] = pix;
        SharpFFException? unknown = null;
        foreach (var (spec, _) in s_forcedCodecs)
            foreach (var c in o.All("c"))
                if (c.Spec == spec)
                {
                    try { InputStream.CheckDecoder(c.Value, spec); }
                    catch (SharpFFException e) { unknown ??= e; }
                    break;
                }
        if (unknown is not null) throw unknown;
        foreach (var c in o.All("c"))
            foreach (var (spec, name) in s_forcedCodecs)
                if (c.Spec.Length == 0 || c.Spec == spec) opts[name] = c.Value;
        Demuxer = global.Job is { } job && job.Sources.TryGetValue(o.Url, out var source) ? FormatRegistry.Open(source, o.Url, opts)
            : global.Job is { } j && j.Streams.TryGetValue(o.Url, out var stream) ? FormatRegistry.Open(stream, format, opts)
            : FormatRegistry.Open(o.Url == "-" ? "fd:" : o.Url, format, opts);
        try
        {
            if (LacksData) throw IndexAtEnd();
            AvOptions.CheckInput(opts.Keys.Where(k => !o.Library.Exists(x => (x.Use & OptionUse.Codec) != 0 && x.Key == k)), Demuxer.Name, UrlProtocols.Nested(o.Url));
            if (start != FFConst.NoPts && sseof != FFConst.NoPts)
            {
                Log.Warn($"Cannot use -ss and -sseof both, using -ss for {o.Url}");
                sseof = FFConst.NoPts;
            }
            if (sseof != FFConst.NoPts)
            {
                if (sseof >= 0) throw SharpFFException.InvalidArgument("-sseof value must be negative; aborting");
                if (Demuxer.Duration > 0)
                {
                    start = sseof + Demuxer.Duration;
                    if (start < 0)
                    {
                        Log.Warn($"-sseof value seeks to before start of file {o.Url}; ignored");
                        start = FFConst.NoPts;
                    }
                }
                else Log.Warn($"Cannot use -sseof, file duration unknown for {o.Url}");
            }
            StartTime = start;
            long timestamp = start == FFConst.NoPts ? 0 : start;
            if (o.Number("seek_timestamp", 0) == 0 && Demuxer.StartTime != FFConst.NoPts) timestamp += Demuxer.StartTime;
            if (start != FFConst.NoPts)
            {
                long seek = timestamp;
                if ((Demuxer.Flags & DemuxerFlags.SeekToPts) == 0 && Demuxer.Streams.Exists(static s => s.Par.VideoDelay != 0)) seek -= 3 * 1000000 / 23;
                if (!Demuxer.SeekFile(-1, long.MinValue, seek, seek, SeekFlags.None)) Log.Warn(FormattableString.Invariant($"{o.Url}: could not seek to position {timestamp / 1e6:F3}"));
            }
            StartTimeEffective = Demuxer.StartTime;
            TsOffset = InputTsOffset - (CopyTs ? global.StartAtZero && Demuxer.StartTime != FFConst.NoPts ? Demuxer.StartTime : 0 : timestamp);
            foreach (var st in Demuxer.Streams) Streams.Add(new(this, st));
            o.CheckUsed();
            for (int i = 0; i < Demuxer.StreamGroups.Count; i++) AddGroup(Demuxer.StreamGroups[i], i);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The graphs that make one picture of the streams of a group.</summary>
    public readonly List<(StreamGroup Group, FilterRunner Graph)> GroupGraphs = [];

    /// <summary>istg_parse_alpha and istg_parse_tile_grid. The labels are stream specifiers.</summary>
    private void AddGroup(StreamGroup g, int index)
    {
        string output = $"[{Index}:g:{index}]", graph;
        FilterOutput o;
        if (g.Type == StreamGroupType.Alpha)
        {
            if (g.StreamIndexes.Count != 2) return;
            string Entry(int i) => g.Children.TryGetValue(i, out var c) ? $"[{Index}:g:{Demuxer.StreamGroups.IndexOf(c)}]" : $"[{Index}:g:{index}:{i}]";
            graph = $"{Entry(1 - g.EnhancementIndex)}{Entry(g.EnhancementIndex)}alphamerge{output}";
            o = Add();
        }
        else if (g is { Type: StreamGroupType.TileGrid, Grid: { Tiles.Length: > 1 } t })
        {
            var sb = new System.Text.StringBuilder();
            foreach (var (i, _, _) in t.Tiles) sb.Append($"[{Index}:g:{index}:{i}]");
            sb.Append($"xstack=inputs={t.Tiles.Length}:layout=").AppendJoin('|', t.Tiles.Select(static x => $"{x.X}_{x.Y}"));
            graph = sb.Append($":fill=0x{t.Background >> 8:X6}@0x{t.Background & 255:X2}{output}").ToString();
            o = Add();
            bool Flag(string name) => Options.ForGroup(name, Demuxer, g, index) is not ("0" or "00" or "0x0");
            o.AutoRotate = Flag("autorotate");
            if (Flag("apply_cropping"))
                o.Crop = t.CodedWidth == t.Width && t.CodedHeight == t.Height ? default((int, int, int, int)) :
                    (t.VerticalOffset, t.CodedHeight - t.Height - t.VerticalOffset, t.HorizontalOffset, t.CodedWidth - t.Width - t.HorizontalOffset);
        }
        else return;
        o.SideData = [];
        foreach (var s in g.SideData)
            foreach (var (packet, frame) in GlobalSideData.FrameTypes) if (packet == s.Type) o.SideData.Add(new(frame, s.Data));

        FilterOutput Add()
        {
            var r = new FilterRunner(graph, false) { IsInternal = true };
            GroupGraphs.Add((g, r));
            return r.Outputs[0];
        }
    }

    /// <summary>correct_input_start_times: with only some of the streams in use, the file may start later.</summary>
    public void CorrectStartTime()
    {
        if (Demuxer.StartTime == FFConst.NoPts || (Demuxer.Flags & DemuxerFlags.TsDiscont) == 0) return;
        long start = long.MaxValue;
        foreach (var s in Streams)
            if (s.Used && s.St.StartTime != FFConst.NoPts) start = Math.Min(start, MathUtil.RescaleQ(s.St.StartTime, s.St.TimeBase, Rational.TimeBaseQ));
        if (start == Demuxer.StartTime) return;
        StartTimeEffective = start;
        if (CopyTs) TsOffset = _global.StartAtZero ? -start : 0;
        else TsOffset = -Math.Max(Demuxer.StartTime + (StartTime == FFConst.NoPts ? 0 : StartTime), start);
        TsOffset += InputTsOffset;
    }

    /// <summary>Start and length of the trim filter behind the decoders (ist_filter_add).</summary>
    public (long Start, long Duration) Trim
    {
        get
        {
            long offset = 0;
            if (CopyTs)
            {
                offset = StartTime == FFConst.NoPts ? 0 : StartTime;
                if (!_global.StartAtZero && Demuxer.StartTime != FFConst.NoPts) offset += Demuxer.StartTime;
            }
            return (StartTime == FFConst.NoPts || !_accurateSeek ? FFConst.NoPts : offset, RecordingTime);
        }
    }

    /// <summary>Marks unused streams, so that the demuxer can skip them.</summary>
    public void Start()
    {
        foreach (var s in Streams) s.St.Discard = !s.Used;
        foreach (var g in Demuxer.StreamGroups)
        {
            // ist_use, istg_parse_lcevc: packets of a separate LCEVC stream become side data of the base stream
            if (g.Type != StreamGroupType.Lcevc || g.StreamIndexes.Count != 2) continue;
            var (b, e) = (Streams[g.StreamIndexes[1 - g.EnhancementIndex]], Streams[g.StreamIndexes[g.EnhancementIndex]]);
            if (!b.Used || b.Merge is not null || e.Merge is not null) continue;
            b.Merge = e.Merge = new(b.St, e.St);
            (e.IsEnhancement, e.St.Discard) = (true, false);
        }
        foreach (var p in Demuxer.Programs) p.Discard = !p.StreamIndexes.Exists(i => !Streams[i].St.Discard); // discard_unused_programs
        Finished = !Streams.Exists(static s => s.Used);
    }

    /// <summary>One iteration of input_thread: reads one packet and passes it on.</summary>
    public void Step()
    {
        if (!Read())
        {
            foreach (var s in Streams) if (s.Used) s.FlushFilters(_filtered);
            if (_loop != 0)
            {
                if (Restart()) return;
                Finish();
                throw new SharpFFException(Demuxer.SeekError, "could not seek to the start of the file");
            }
            Finish();
            return;
        }
        var ist = (uint)_pkt.StreamIndex < (uint)Streams.Count ? Streams[_pkt.StreamIndex] : null;
        if (ist is null || !ist.Used && ist.Merge is null || ist.Finished) { _pkt.Unref(); return; }
        if (ExitOnError && (_pkt.Flags & PacketFlags.Corrupt) != 0) throw SharpFFException.InvalidData($"corrupt input packet in stream {_pkt.StreamIndex}");
        FixTimestamps(ist, _pkt);
        Progress = ist.Dts;
        bool copyEof = RecordingTime != long.MaxValue &&
            ist.Dts >= RecordingTime + (CopyTs ? (StartTime == FFConst.NoPts ? 0 : StartTime) + (_global.StartAtZero ? 0 : StartTimeEffective) : 0);
        if (_rate != 0) LimitRate();
        bool more = ist.Send(_pkt, _filtered, copyEof);
        _pkt.Unref();
        if (!more) Finish();
        if (ist.Finished && Streams.TrueForAll(static s => !s.Used || s.Finished)) Finish();
    }

    /// <summary>readrate_sleep.</summary>
    private void LimitRate()
    {
        long start = CopyTs ? (StartTimeEffective == FFConst.NoPts || _global.StartAtZero ? 0 : StartTimeEffective) + (StartTime == FFConst.NoPts ? 0 : StartTime) : 0;
        long progress = long.MaxValue, burst = (long)(1_000_000 * _burst);
        foreach (var s in Streams) if (!s.St.Discard && !s.Finished && s.FirstDts != FFConst.NoPts) progress = Math.Min(progress, s.Dts - Math.Max(s.FirstDts, start));
        if (_clock == 0) _clock = System.Diagnostics.Stopwatch.GetTimestamp();
        if (progress == long.MaxValue || progress <= burst) return;
        long now = System.Diagnostics.Stopwatch.GetElapsedTime(_clock).Ticks / 10;
        long most = burst + (long)(now * _rate), lag = Math.Max(most - progress, 0), limit = most;
        if (_lag == 0 && lag > 300_000 || lag > _lag + 300_000) (_lag, _resumeTime, _resumeProgress) = (lag, now, progress);
        if (_lag != 0 && lag == 0) _lag = _resumeTime = _resumeProgress = 0;
        if (_resumeTime != 0) limit = _resumeProgress + (long)((now - _resumeTime) * _catchUp);
        if (progress > limit) Cancel.WaitHandle.WaitOne((int)Math.Min((progress - limit + 999) / 1000, int.MaxValue));
    }

    /// <summary>C, and with it the tool, reads such a file as if it ended there. A program must know.</summary>
    private bool LacksData => _global.Job is not null && Demuxer.DataIsBehind;

    internal static SharpFFException IndexAtEnd() => SharpFFException.NotSupported(
        "The index (moov) of this MP4 or MOV comes after pictures or sound, and the input cannot seek back to them. Use a stream that can seek, or buffer the input: InputOptions.Buffered() or Media.Buffer().");

    private bool Read()
    {
        try { return Demuxer.ReadFrame(_pkt); }
        catch (SharpFFException e)
        {
            if (LacksData) throw IndexAtEnd();
            Log.Error($"Error during demuxing: {e.Message}");
            _pkt.Unref();
            if (ExitOnError) throw;
            return false;
        }
    }

    public CancellationToken Cancel => _global.Job?.Cancel ?? default;

    public void Finish()
    {
        if (Finished) return;
        Finished = true;
        foreach (var s in Streams) if (s.Used) s.SendEof();
    }

    /// <summary>seek_to_start: -stream_loop.</summary>
    private bool Restart()
    {
        (long Ts, Rational Tb) end = (FFConst.NoPts, new(1, 1));
        foreach (var s in Streams)
            if (s.Used && s.Reset() is { Ts: not FFConst.NoPts } e && (end.Ts == FFConst.NoPts || MathUtil.CompareTs(end.Ts, end.Tb, e.Ts, e.Tb) < 0)) end = e;
        if (!Demuxer.SeekFile(-1, long.MinValue, Demuxer.StartTime, Demuxer.StartTime, SeekFlags.None)) return false;
        if (end.Ts != FFConst.NoPts && (_maxPts.Ts == FFConst.NoPts || MathUtil.CompareTs(_maxPts.Ts, _maxPts.Tb, end.Ts, end.Tb) < 0)) _maxPts = end;
        if (_maxPts.Ts != FFConst.NoPts) _duration = _maxPts.Ts - MathUtil.RescaleQ(_minPts.Ts == FFConst.NoPts ? 0 : _minPts.Ts, _minPts.Tb, _maxPts.Tb);
        _durationTb = _maxPts.Tb;
        if (_loop > 0) _loop--;
        return true;
    }

    // ----- timestamps -----

    private static void Shift(Packet p, long offset)
    {
        if (p.Dts != FFConst.NoPts) p.Dts += offset;
        if (p.Pts != FFConst.NoPts) p.Pts += offset;
    }

    /// <summary>ts_fixup.</summary>
    private void FixTimestamps(InputStream ist, Packet p)
    {
        var tb = p.TimeBase = ist.St.TimeBase;
        int bits = ist.St.PtsWrapBits;
        if (!ist.WrapDone && StartTimeEffective != FFConst.NoPts && bits < 63)
        {
            long limit = MathUtil.RescaleQ(StartTimeEffective, Rational.TimeBaseQ, tb) + (1L << (bits - 1));
            ist.WrapDone = true;
            if (p.Dts != FFConst.NoPts && p.Dts > limit) { p.Dts -= 1L << bits; ist.WrapDone = false; }
            if (p.Pts != FFConst.NoPts && p.Pts > limit) { p.Pts -= 1L << bits; ist.WrapDone = false; }
        }
        Shift(p, MathUtil.RescaleQ(TsOffset, Rational.TimeBaseQ, tb));
        if (ist.TsScale != 1)
        {
            if (p.Pts != FFConst.NoPts) p.Pts = (long)(p.Pts * ist.TsScale);
            if (p.Dts != FFConst.NoPts) p.Dts = (long)(p.Dts * ist.TsScale);
        }
        long duration = MathUtil.RescaleQ(_duration, _durationTb, tb);
        if (p.Pts != FFConst.NoPts)
        {
            p.Pts += duration;
            if (_loop != 0)
            {   // audio decoders take precedence for estimating the total duration
                long end = p.Pts + (Streams.Exists(static s => s.Decodes && s.Par.CodecType == MediaType.Audio) ? 0 : p.Duration);
                if (_maxPts.Ts == FFConst.NoPts || MathUtil.CompareTs(_maxPts.Ts, _maxPts.Tb, end, tb) < 0) _maxPts = (end, tb);
                if (_minPts.Ts == FFConst.NoPts || MathUtil.CompareTs(_minPts.Ts, _minPts.Tb, p.Pts, tb) > 0) _minPts = (p.Pts, tb);
            }
        }
        if (p.Dts != FFConst.NoPts) p.Dts += duration;

        if (_offsetDiscont != 0) Shift(p, MathUtil.RescaleQ(_offsetDiscont, Rational.TimeBaseQ, tb));
        if (ist.Par.CodecType is MediaType.Video or MediaType.Audio && p.Dts != FFConst.NoPts) DetectDiscontinuity(ist, p, tb, bits);
        ist.UpdateDts(p);
    }

    /// <summary>ts_discontinuity_detect.</summary>
    private void DetectDiscontinuity(InputStream ist, Packet p, Rational tb, int bits)
    {
        bool discont = (Demuxer.Flags & DemuxerFlags.TsDiscont) != 0, disabled = CopyTs;
        long dts = MathUtil.RescaleQ(p.Dts, tb, Rational.TimeBaseQ), next = ist.NextDts;
        if (CopyTs && next != FFConst.NoPts && discont && bits < 60)
        {
            long wrapped = MathUtil.RescaleQ(p.Dts + (1L << bits), tb, Rational.TimeBaseQ);
            if (Math.Abs(wrapped - next) < Math.Abs(dts - next) / 10) disabled = false;
        }
        if (next != FFConst.NoPts && !disabled)
        {
            long delta = dts - next;
            if (discont)
            {
                if (Math.Abs(delta) > _global.DtsDeltaThreshold * 1_000_000 || dts + 100_000 < ist.Dts)
                {
                    _offsetDiscont -= delta;
                    Shift(p, -MathUtil.RescaleQ(delta, Rational.TimeBaseQ, tb));
                    if (Log.IsEnabled(LogLevel.Warning)) Log.Warn($"timestamp discontinuity (stream id={ist.St.Id}): {delta}, new offset= {_offsetDiscont}");
                }
            }
            else
            {
                if (Math.Abs(delta) > _global.DtsErrorThreshold * 1_000_000) p.Dts = FFConst.NoPts;
                if (p.Pts != FFConst.NoPts && Math.Abs(MathUtil.RescaleQ(p.Pts, tb, Rational.TimeBaseQ) - next) > _global.DtsErrorThreshold * 1_000_000) p.Pts = FFConst.NoPts;
            }
        }
        else if (next == FFConst.NoPts && !CopyTs && discont && _lastTs != FFConst.NoPts)
        {
            long delta = dts - _lastTs;
            if (Math.Abs(delta) > _global.DtsDeltaThreshold * 1_000_000)
            {
                _offsetDiscont -= delta;
                Shift(p, -MathUtil.RescaleQ(delta, Rational.TimeBaseQ, tb));
            }
        }
        _lastTs = p.Dts == FFConst.NoPts ? p.Dts : MathUtil.RescaleQ(p.Dts, tb, Rational.TimeBaseQ);
    }

    public void Dispose()
    {
        foreach (var s in Streams) s.Dispose();
        _pkt.Dispose();
        _filtered.Dispose();
        Demuxer.Dispose();
    }
}

/// <summary>InputStream, DemuxStream and DecoderPriv: one stream with its decoder.</summary>
internal sealed class InputStream : IDisposable
{
    public readonly InputFile File;
    public readonly MediaStream St;
    /// <summary>Parameters after the input bitstream filters.</summary>
    public readonly CodecParameters Par;
    /// <summary>-r of the input, or 0/0.</summary>
    public readonly Rational FrameRate = new(0, 0);
    public readonly double TsScale = 1;
    /// <summary>The user does not want this stream (-vn, -discard all).</summary>
    public readonly bool Disabled;
    private readonly bool _autoRotate, _reinit, _dropChanged, _forceMatrix;
    private readonly BitstreamFilterChain? _filters;
    private readonly List<OutputStream> _copies = [];
    private readonly List<IFrameTarget> _targets = [];
    /// <summary>The decoder output (view) that each target gets.</summary>
    private readonly List<int> _targetOutputs = [];
    private readonly ViewSelection _views;
    private readonly CodecOptions _options;
    private readonly SideData? _matrix;
    private readonly bool _isVideo;

    // DemuxStream
    public bool WrapDone;
    public long Dts, NextDts = FFConst.NoPts, FirstDts = FFConst.NoPts;
    private bool _sawFirst;

    // DecoderPriv
    private Decoder? _decoder;
    private readonly DecoderInfo? _decoderInfo;
    private readonly SubtitleDecoderInfo? _subtitleInfo;
    private SubtitleReader? _subtitles;
    private readonly List<OutputStream> _subtitleTargets = [];
    private readonly bool _fixDuration;
    private Packet? _empty;
    private readonly Frame _frame = new(), _ref = new();
    private readonly AudioTimestamps _audio = new();
    private bool _unreliable;
    private long _lastPts = FFConst.NoPts, _lastDuration;
    private Rational _lastTb = new(1, 1);
    private long _frames, _errors;

    public bool Used => _copies.Count + _targets.Count + _subtitleTargets.Count > 0;
    public bool Decodes => _targets.Count > 0;
    public bool Finished { get; private set; }

    /// <summary>find_codec for a decoder that -c:v, -c:a, -c:s or -c:d names, before there are streams.</summary>
    public static void CheckDecoder(string name, string type)
    {
        var expected = type switch { "v" => MediaType.Video, "a" => MediaType.Audio, "s" => MediaType.Subtitle, _ => MediaType.Data };
        CodecId? id = CodecRegistry.FindDecoder(name)?.Id ?? SubtitleRegistry.FindDecoder(name)?.Id;
        if (id is null && CodecDescriptors.FromName(name) is { } d && (CodecRegistry.FindDecoder(d.Id) is not null || SubtitleRegistry.FindDecoder(d.Id) is not null)) id = d.Id;
        if (id is null) throw new SharpFFException(ErrorCode.DecoderNotFound, $"Unknown decoder '{name}'{CodecRegistry.MissingHint(name)}");
        if (CodecDescriptors.TryGet(id.Value)?.Type is { } t && t != expected) throw SharpFFException.InvalidArgument($"Invalid decoder type '{name}'");
    }

    /// <summary>ist_add.</summary>
    public InputStream(InputFile file, MediaStream st)
    {
        (File, St) = (file, st);
        var (o, streams, programs, par) = (file.Options, file.Demuxer.Streams, file.Demuxer, st.Par);
        string? For(string name) => o.ForStream(name, streams, st, programs);
        bool FlagFor(string name, bool def) => For(name) is { } v ? v != "0" : def;
        if (For("itsscale") is { } scale) TsScale = ParseUtils.Number(scale);
        if (For("tag") is { } tag) par.CodecTag = StreamSetup.ParseTag(tag);
        _isVideo = par.CodecType == MediaType.Video;
        _views = new(file.ExitOnError);
        _autoRotate = FlagFor("autorotate", true);
        _reinit = FlagFor("reinit_filter", true);
        _dropChanged = FlagFor("drop_changed", false);
        if (_dropChanged) _reinit = For("reinit_filter") is not { } rv || rv == "0" ? false : throw SharpFFException.InvalidArgument("drop_changed and reinit_filters both enabled. These are mutually exclusive.");
        if (For("apply_cropping") is { } crop && crop is not ("all" or "1")) throw SharpFFException.NotSupported($"-apply_cropping {crop} is not implemented");
        Disabled = _isVideo && o.Flag("vn") || par.CodecType == MediaType.Audio && o.Flag("an") || par.CodecType == MediaType.Subtitle && o.Flag("sn") || par.CodecType == MediaType.Data && o.Flag("dn");
        if (For("discard") is { } discard)
        {
            int level = discard switch
            {
                "none" => -16, "default" => 0, "noref" => 8, "bidir" => 16, "nointra" => 24, "nokey" => 32, "all" => 48,
                _ => ToolOptions.ParseInt(discard),
            };
            st.DiscardLevel = level;
            Disabled |= level == 48;
        }
        if (_isVideo)
        {
            var (rotation, h, v) = (For("display_rotation"), For("display_hflip"), For("display_vflip"));
            if (rotation is not null || h is not null || v is not null)
            {
                _forceMatrix = true;
                par.SideData.RemoveAll(static s => s.Type == PacketSideDataType.Displaymatrix);
                par.SideData.Add(new(PacketSideDataType.Displaymatrix, DisplayMatrix.Create(rotation is null ? -0.0 : -ParseUtils.Number(rotation), h is not (null or "0"), v is not (null or "0"))));
            }
            if (par.SideData.Find(static s => s.Type == PacketSideDataType.Displaymatrix) is { Data.Length: >= 36 } m) _matrix = new(DisplayMatrix.FrameSideDataType, m.Data);
            if (For("r") is { } rate) FrameRate = ParseUtils.VideoRate(rate);
        }
        _fixDuration = FlagFor("fix_sub_duration", false);
        if (par.CodecType == MediaType.Subtitle)
        {
            if (For("c") is { } sub)
            {
                _subtitleInfo = SubtitleRegistry.FindDecoder(sub) ?? (CodecDescriptors.FromName(sub) is { } sd ? SubtitleRegistry.FindDecoder(sd.Id) : null)
                    ?? throw new SharpFFException(ErrorCode.DecoderNotFound, $"Unknown decoder '{sub}'");
                par.CodecId = _subtitleInfo.Id;
            }
            else _subtitleInfo = SubtitleRegistry.FindDecoder(par.CodecId);
        }
        else if (For("c") is { } name)
        {
            _decoderInfo = CodecRegistry.FindDecoder(name) ?? (CodecDescriptors.FromName(name) is { } d ? CodecRegistry.FindDecoder(d.Id) : null)
                ?? throw new SharpFFException(ErrorCode.DecoderNotFound, $"Unknown decoder '{name}'{CodecRegistry.MissingHint(name)}");
            if (CodecDescriptors.TryGet(_decoderInfo.Id)?.Type is { } type && type != par.CodecType) throw SharpFFException.InvalidArgument($"Invalid decoder type '{name}'");
            par.CodecId = _decoderInfo.Id;
        }
        else _decoderInfo = CodecRegistry.FindDecoder(par.CodecId);
        if (par.CodecType == MediaType.Audio)
        {
            if (For("ch_layout") is { } cl)
            {
                if (!ChannelLayout.TryParse(cl, out var l)) throw SharpFFException.InvalidArgument($"Error parsing channel layout {cl}.");
                if (par.ChannelLayout.Channels > 0 && par.ChannelLayout.Channels != l.Channels)
                    throw SharpFFException.InvalidArgument($"Specified channel layout '{cl}' has {l.Channels} channels, but input has {par.ChannelLayout.Channels} channels.");
                par.ChannelLayout = l;
            }
            else if (par.ChannelLayout is { Order: ChannelOrder.Unspecified, Channels: > 0 and var ch } && ch <= (For("guess_layout_max") is { } g ? ToolOptions.ParseInt(g) : int.MaxValue))
                par.ChannelLayout = ChannelLayout.Default(ch);
        }
        string? decoder = _decoderInfo?.Name ?? _subtitleInfo?.Name;
        _options = decoder is null ? [] : o.CodecOptions(streams, st, decoder, programs);
        Par = par.Clone();
        if (st.SampleAspectRatio.Num != 0) Par.SampleAspectRatio = st.SampleAspectRatio;
        if (For("bsf") is { Length: > 0 } bsf)
        {
            _filters = BitstreamFilters.Create(bsf, Par, st.TimeBase);
            Par = _filters.OutputParameters;
        }
    }

    // ----- connections -----

    private void Use(string what)
    {
        if (Disabled) throw SharpFFException.InvalidArgument($"Cannot {what} a disabled input stream");
    }

    public void AddCopy(OutputStream o)
    {
        Use("streamcopy");
        _copies.Add(o);
    }

    /// <summary>ist_use: decodes subtitles for an encoder; returns the ASS header.</summary>
    public byte[] AddSubtitles(OutputStream o)
    {
        Use("decode");
        if (_subtitles is null)
        {
            if (_subtitleInfo is null) throw SharpFFException.InvalidArgument($"Decoding requested, but no decoder found for: {CodecDescriptors.GetName(Par.CodecId)}");
            _subtitles = new(_subtitleInfo, Par, St.TimeBase, _options, _fixDuration, s =>
            {
                foreach (var t in _subtitleTargets) t.SendSubtitle(s);
            });
        }
        _subtitleTargets.Add(o);
        return _subtitles.Header;
    }

    /// <summary>ist_use and ist_filter_add: decodes the stream for a graph.</summary>
    public void AddFilter(FilterInput f, ViewSpecifier view = default)
    {
        Use("decode");
        bool manual = _options.ContainsKey("view_ids");
        if (manual && view.Type != ViewSpecifierType.None)
            throw SharpFFException.InvalidArgument("Manually selecting views with -view_ids cannot be combined with view selection via stream specifiers. It is strongly recommended you always use stream specifiers only.");
        int output = manual || !_isVideo ? 0 : _views.Request(view);
        if (_decoder is null)
        {
            if (_decoderInfo is null) throw SharpFFException.InvalidArgument($"Decoding requested, but no decoder found for: {CodecDescriptors.GetName(Par.CodecId)}{CodecRegistry.MissingHint(Par.CodecId)}");
            _decoder = _decoderInfo.Create(ColorOptions.Apply(Par, _options), _options);
            _decoder.PacketTimeBase = St.TimeBase;
            _unreliable = File.NoTimestamps;
            if (_decoder.HasViews && !manual) _decoder.SelectViews = _views.Select;
        }
        if (_views.NeedsViews && !_decoder.HasViews) throw SharpFFException.NotSupported($"Multiview decoding requested, but decoder '{_decoderInfo!.Name}' does not support it");
        _targets.Add(f);
        _targetOutputs.Add(output);
        (f.Bound, f.Name) = (true, $"{File.Index}:{St.Index}");
        if (_isVideo)
        {
            f.ConstantRate = FrameRate is { Num: > 0, Den: > 0 };
            f.FrameRate = f.ConstantRate ? FrameRate : GuessFrameRate(St);
            if (Par.SideData.Find(static s => s.Type == PacketSideDataType.FrameCropping) is { Data: { Length: >= 16 } d })
            {
                int At(int i) => (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(4 * i)), int.MaxValue);
                f.Crop = (At(0), At(1), At(2), At(3));
            }
            f.BitsPerRawSample = St.Par.BitsPerRawSample;
        }
        (f.TrimStart, f.TrimDuration) = File.Trim;
        (f.AutoRotate, f.Reinit, f.DropChanged) = (_autoRotate, _reinit, _dropChanged);
        f.Fallback = _decoder.Par.Clone(); // as they are before the first packet
        // some decoders here forget the format when they are opened, those of C keep the one that the stream analysis found
        if (_isVideo && f.Fallback.PixelFormat == PixelFormat.None) f.Fallback.PixelFormat = Par.PixelFormat;
        f.DecoderTimeBase = St.TimeBase;
    }

    /// <summary>av_guess_frame_rate.</summary>
    private static Rational GuessFrameRate(MediaStream st)
    {
        Rational fr = st.RealFrameRate, avg = st.AvgFrameRate, codec = st.Par.FrameRate;
        if (avg is { Num: > 0, Den: > 0 } && fr is { Num: > 0, Den: > 0 } && avg.ToDouble() < 70 && fr.ToDouble() > 210) fr = avg;
        if (CodecDescriptors.TryGet(st.Par.CodecId) is { } d && (d.Props & CodecProps.Fields) != 0 && codec is { Num: > 0, Den: > 0 } &&
            (fr.Num == 0 || codec.ToDouble() < fr.ToDouble() * 0.7 && Math.Abs(1.0 - avg.ToDouble() / fr.ToDouble()) > 0.1)) fr = codec;
        return fr;
    }

    // ----- packets -----

    /// <summary>ist_dts_update.</summary>
    public void UpdateDts(Packet p)
    {
        if (!_sawFirst)
        {
            _sawFirst = true;
            Dts = St.AvgFrameRate.Num != 0 ? (long)(-Par.VideoDelay * 1000000 / St.AvgFrameRate.ToDouble()) : 0;
            if (p.Pts != FFConst.NoPts) Dts += MathUtil.RescaleQ(p.Pts, p.TimeBase, Rational.TimeBaseQ);
            FirstDts = Dts;
        }
        if (NextDts == FFConst.NoPts) NextDts = Dts;
        if (p.Dts != FFConst.NoPts) NextDts = MathUtil.RescaleQ(p.Dts, p.TimeBase, Rational.TimeBaseQ);
        Dts = NextDts;
        if (Par.CodecType == MediaType.Audio)
            NextDts += Par.SampleRate != 0 ? 1_000_000L * Par.FrameSize / Par.SampleRate : MathUtil.RescaleQ(p.Duration, p.TimeBase, Rational.TimeBaseQ);
        else if (_isVideo)
        {
            if (FrameRate.Num != 0) NextDts = MathUtil.RescaleQ(MathUtil.RescaleQ(NextDts, Rational.TimeBaseQ, FrameRate.Invert()) + 1, FrameRate.Invert(), Rational.TimeBaseQ);
            else if (p.Duration != 0) NextDts += MathUtil.RescaleQ(p.Duration, p.TimeBase, Rational.TimeBaseQ);
            else if (Par.FrameRate.Num != 0) NextDts += MathUtil.RescaleQ(1, Par.FrameRate.Invert(), Rational.TimeBaseQ);
        }
    }

    /// <summary>The graph of this stream and an LCEVC stream.</summary>
    public LcevcMerge? Merge;
    public bool IsEnhancement;

    /// <summary>demux_send. False when this is the end.</summary>
    public bool Send(Packet p, Packet filtered, bool copyEof)
    {
        if (Merge is not null)
        {
            if (!Merge.Add(p, IsEnhancement)) return false;
            if (!IsEnhancement) SendMerged(filtered, copyEof);
            else if (Used) SendUnfiltered(p, copyEof);
        }
        else if (_filters is null) SendUnfiltered(p, copyEof);
        else
        {
            _filters.Send(p);
            while (_filters.TryReceive(filtered))
            {
                filtered.TimeBase = _filters.OutputTimeBase;
                SendUnfiltered(filtered, copyEof);
                filtered.Unref();
            }
        }
        if (Used) UpdateFinished();
        return true;
    }

    private void SendMerged(Packet filtered, bool copyEof)
    {
        while (Merge!.TryGet(filtered))
        {
            filtered.TimeBase = St.TimeBase;
            SendUnfiltered(filtered, copyEof);
            filtered.Unref();
        }
    }

    /// <summary>demux_bsf_flush.</summary>
    public void FlushFilters(Packet filtered)
    {
        if (Finished) return;
        if (Merge is not null && !IsEnhancement)
        {
            Merge.Add(null, false);
            SendMerged(filtered, false);
            return;
        }
        if (_filters is null) return;
        _filters.Send(null);
        while (_filters.TryReceive(filtered))
        {
            filtered.TimeBase = _filters.OutputTimeBase;
            SendUnfiltered(filtered, false);
            filtered.Unref();
        }
    }

    private void SendUnfiltered(Packet p, bool copyEof)
    {
        foreach (var c in _copies)
        {
            if (c.Finished) continue;
            if (copyEof) c.SendPacketEof(); else c.SendCopy(p, Dts);
        }
        if (_subtitles is not null) _subtitles.Decode(p, false, File.ExitOnError);
        else if (_targets.Count > 0) Decode(p);
    }

    private void UpdateFinished() => Finished = _copies.TrueForAll(static c => c.Finished) && _subtitleTargets.TrueForAll(static t => t.Finished) && _targets.TrueForAll(static t => t.Finished);

    // ----- decoding -----

    /// <summary>packet_decode; null flushes the decoder.</summary>
    private void Decode(Packet? p)
    {
        if (p is { Size: 0 }) return;
        try
        {
            if (p is null) _decoder!.SendEof();
            else
            {
                if (_unreliable) p.Pts = p.Dts = FFConst.NoPts;
                _decoder!.Send(p);
            }
        }
        catch (SharpFFException e)
        {
            _errors++;
            Log.Error($"Error {(p is null ? "flushing" : "decoding")} stream #{File.Index}:{St.Index}: {e.Message}");
            if (File.ExitOnError) throw;
        }
        while (Receive())
        {
            File.Cancel.ThrowIfCancellationRequested();
            if (File.ExitOnError && (_frame.HasDecodeErrors || (_frame.Flags & FrameFlags.Corrupt) != 0)) throw SharpFFException.InvalidData("corrupt decoded frame");
            _frame.TimeBase = St.TimeBase;
            if (_isVideo) ProcessVideo(_frame);
            else _audio.Process(_frame, St.TimeBase);
            if (_frames++ == 0 && !_isVideo) foreach (var t in _targets) if (t is FilterInput f) f.BitsPerRawSample = _decoder!.Par.BitsPerRawSample;
            Deliver(_frame);
            _frame.Unref();
        }
    }

    /// <summary>AV_FRAME_DATA_VIEW_ID.</summary>
    private const int ViewIdSideData = 29;

    private bool Receive()
    {
        try { return _decoder!.TryReceive(_frame); }
        catch (SharpFFException e)
        {
            _errors++;
            Log.Error($"Error decoding stream #{File.Index}:{St.Index}: {e.Message}");
            if (File.ExitOnError) throw;
            return Receive();
        }
    }

    private void Deliver(Frame f)
    {
        ulong outputs = 1;
        if (_views.NeedsViews) outputs = _views.OutputsOf(f.SideData?.Find(static s => s.Type == ViewIdSideData) is { Data: { Length: >= 4 } id } ? BinaryPrimitives.ReadInt32LittleEndian(id) : 0);
        for (int i = 0; i < _targets.Count; i++)
        {
            var t = _targets[i];
            if (t.Finished || (outputs >> _targetOutputs[i] & 1) == 0) continue;
            if (i == _targets.Count - 1) { t.SendFrame(f); break; }
            _ref.Ref(f);
            t.SendFrame(_ref);
            _ref.Unref();
        }
    }

    /// <summary>video_frame_process: best effort timestamps, extrapolated when there are none.</summary>
    private void ProcessVideo(Frame f)
    {
        if (f.BestEffortTimestamp != FFConst.NoPts || _unreliable || _decoder!.SetsBestEffortTimestamps) f.Pts = f.BestEffortTimestamp;
        bool forced = FrameRate.Num != 0;
        if (forced) (f.Pts, f.Duration, f.TimeBase) = (FFConst.NoPts, 1, FrameRate.Invert());
        if (f.Pts == FFConst.NoPts) f.Pts = _lastPts == FFConst.NoPts ? 0 : _lastPts + _lastDuration;
        _lastDuration = forced ? f.Duration : EstimateDuration(f);
        (_lastPts, _lastTb) = (f.Pts, f.TimeBase);
        if (Par.SampleAspectRatio.Num != 0) f.SampleAspectRatio = Par.SampleAspectRatio;
        if (_matrix is null) return;
        if (DisplayMatrix.Of(f) is not null)
        {
            if (!_forceMatrix) return;
            f.SideData!.RemoveAll(static s => s.Type == DisplayMatrix.FrameSideDataType);
        }
        (f.SideData ??= []).Add(_matrix);
    }

    /// <summary>video_duration_estimate.</summary>
    private long EstimateDuration(Frame f)
    {
        long diff = _lastPts != FFConst.NoPts ? f.Pts - _lastPts : -1, codec = 0;
        if (f.Duration > 0 && !_unreliable && !(f.Duration == 1 && diff > 2)) return f.Duration;
        var rate = _decoder!.Par.FrameRate;
        if (rate.Num != 0 && rate.Den != 0) codec = MathUtil.RescaleQ(f.RepeatPict + 2, (rate * new Rational(2, 1)).Invert(), f.TimeBase);
        if (codec > 0 && _unreliable) return codec;
        if (diff > 0) return diff;
        if (f.Duration > 0) return f.Duration;
        if (codec > 0) return codec;
        if (St.AvgFrameRate.Num != 0 && St.AvgFrameRate.Den != 0 && MathUtil.RescaleQ(1, St.AvgFrameRate.Invert(), f.TimeBase) is > 0 and var d) return d;
        return Math.Max(_lastDuration, 1);
    }

    /// <summary>Drains and resets the decoder before the input starts again; returns the end of the audio.</summary>
    public (long Ts, Rational Tb) Reset()
    {
        if (_subtitles is not null && !Finished)
        {
            _subtitles.Decode(_empty ??= new(), true, File.ExitOnError);
            _subtitles.Flush();
        }
        if (_decoder is null || Finished) return (FFConst.NoPts, new(1, 1));
        Decode(null);
        _decoder.Flush();
        return _isVideo ? (FFConst.NoPts, new(1, 1)) : (_audio.End, _audio.TimeBase);
    }

    public void SendEof()
    {
        foreach (var c in _copies) if (!c.Finished) c.SendPacketEof();
        if (_subtitles is not null)
        {
            _subtitles.Decode(_empty ??= new(), true, File.ExitOnError);
            foreach (var t in _subtitleTargets) t.SendPacketEof();
        }
        if (_decoder is not null)
        {
            if (!_targets.TrueForAll(static t => t.Finished)) Decode(null);
            var (end, tb) = _isVideo ? (_lastPts == FFConst.NoPts ? FFConst.NoPts : _lastPts + _lastDuration, _lastTb) : (_audio.End, _audio.TimeBase);
            foreach (var t in _targets) t.SendEof(end, tb);
        }
        Finished = true;
    }

    /// <summary>The share of packets that could not be decoded.</summary>
    public float ErrorRate => (_errors + (_subtitles?.Errors ?? 0), _frames + (_subtitles?.Decoded ?? 0)) is (> 0 and var e, var n) ? (float)e / (n + e) : 0;

    public void Dispose()
    {
        if (!IsEnhancement) Merge?.Dispose();
        _decoder?.Dispose();
        _subtitles?.Dispose();
        _empty?.Dispose();
        _frame.Dispose();
        _ref.Dispose();
        _filters?.Dispose();
    }
}
