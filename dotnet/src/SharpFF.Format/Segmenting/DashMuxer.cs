// Port of libavformat/dashenc.c and ff_dash_fill_tmpl_params of libavformat/dash.c (LGPL-2.1-or-later). Local files only.
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

internal sealed class DashMuxer : Muxer
{
    private enum FragType { Auto = -1, None, EveryFrame, Duration, PFrames }

    private sealed class Segment
    {
        public string File = "";
        public long StartPos, Time, Duration;
        public int Length, IndexLength;
        public double Date;
    }

    private sealed class Adaptation
    {
        public int Id, MaxWidth, MaxHeight, Streams, Trick = -1;
        public string? Descriptor, Language, Role;
        public long SegDuration, FragDuration, MaxFragDuration;
        public FragType Frag = FragType.Auto;
        public MediaType Type = MediaType.Unknown;
        public Rational MinRate, MaxRate, Par;
        public bool Ambiguous;
    }

    private sealed class Output
    {
        public ChildMuxer Mux = null!;
        public DynBuffer? Buffer;
        public Adaptation? Set;
        public Stream? Out;
        public Parser? Parser;
        public bool Webm, CodingDependency, LastKey;
        public string InitFile = "", CodecString = "", FileName = "", FullPath = "", Format = "", Extension = "", InitName = "", MediaName = "", PrftText = "";
        public string? SingleName;
        public int Packets, InitLength, Index = 1, BitRate, FirstBitRate, Written, PacketSize, Overhead;
        public long Pos, SegDuration, FragDuration, LastDuration, FirstPts = NoPts, StartPts, MaxPts = NoPts, LastDts = NoPts, LastPts, PacketDuration, GopSize;
        public double AvailabilityOffset;
        public FragType Frag;
        public Rational Sar;
        public (long Wallclock, int Flags) Prft;
        public readonly List<Segment> Segments = [];
    }

    private const long NoPts = FFConst.NoPts;
    private static readonly Rational s_us = Rational.TimeBaseQ;

    private readonly List<Adaptation> _sets = [];
    private Output[] _out = [];
    private int _window, _extraWindow, _segmentType, _masterRate, _profile, _toFlush, _flushed, _latencyRef = -1, _writePrft;
    private long _segDuration, _fragDuration, _lastDuration, _totalDuration, _startSeconds, _maxGop, _maxSegment, _targetLatency, _updatePeriod, _availabilityMs, _presentationDelay;
    private bool _removeAtExit, _template, _timeline, _singleFile, _hasVideo, _hls, _masterCreated, _streaming, _indexCorrection, _globalSidx, _lhls, _ldash, _ignoreIo;
    private string _availabilityStart = "", _dir = "", _hlsMaster = "master.m3u8";
    private string? _utcUrl;
    private FragType _frag;
    private Rational _minRate, _maxRate;

    public override bool TsNegative => true;

    private static SharpFFException Invalid(string s) => SharpFFException.InvalidArgument(s);

    // ----- names -----

    /// <summary>ff_dash_fill_tmpl_params.</summary>
    internal static string FillTemplate(string template, int id, long number, int bitRate, long time)
    {
        var s = new StringBuilder();
        for (int p = 0; p < template.Length;)
        {
            int next = template.IndexOf('$', p);
            if (next < 0) return s.Append(template, p, template.Length - p).ToString();
            s.Append(template, p, next - p);
            p = next;
            var rest = template.AsSpan(p);
            if (rest.StartsWith("$$"))
            {
                s.Append('$');
                p += 2;
                continue;
            }
            if (rest.StartsWith("$RepresentationID$"))
            {
                s.Append(id);
                p += 18;
                continue;
            }
            var (len, value) = rest.StartsWith("$Number") ? (7, number) : rest.StartsWith("$Bandwidth") ? (10, bitRate) : rest.StartsWith("$Time") ? (5, time) : (0, 0L);
            rest = rest[len..];
            if (len > 0 && rest.StartsWith("$"))
            {
                s.Append(value);
                p += len + 1;
            }
            else if (len > 0 && rest.Length > 4 && rest.StartsWith("%0") && char.IsAsciiDigit(rest[2]) && rest[3..].StartsWith("d$"))
            {
                int width = rest[2] - '0';
                s.Append(value < 0 ? "-" + (-value).ToString().PadLeft(Math.Max(width - 1, 0), '0') : value.ToString().PadLeft(width, '0'));
                p += len + 5;
            }
            else
            {
                s.Append('$');
                p++;
            }
        }
        return s.ToString();
    }

    private static string Time(long t)
    {
        int seconds = (int)(t / 1000000), minutes = seconds / 60, hours = minutes / 60;
        return $"PT{(hours != 0 ? hours + "H" : "")}{(hours != 0 || minutes % 60 != 0 ? minutes % 60 + "M" : "")}{seconds % 60}.{(int)(t % 1000000) / 100000}S";
    }

    private static long Now() => (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10;
    private static string Date(long us) => DateTime.UnixEpoch.AddMilliseconds(us / 1000).ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // ----- set-up -----

    private void ReadOptions()
    {
        var o = Options;
        (_segmentType, _window, _extraWindow) = (o.Enum("dash_segment_type", 0, ("auto", 0), ("mp4", 1), ("webm", 2)), o.Int("window_size", 0, 0), o.Int("extra_window_size", 5, 0));
        (_segDuration, _fragDuration) = (o.Duration("seg_duration", 5000000, 0, int.MaxValue), o.Duration("frag_duration", 0, 0, int.MaxValue));
        _frag = (FragType)o.Enum("frag_type", 0, ("none", 0), ("every_frame", 1), ("duration", 2), ("pframes", 3));
        (_globalSidx, _hlsMaster, _hls, _indexCorrection) = (o.Bool("global_sidx"), o.GetValueOrDefault("hls_master_name", _hlsMaster), o.Bool("hls_playlist"), o.Bool("index_correction"));
        (_ldash, _lhls, _masterRate) = (o.Bool("ldash"), o.Bool("lhls"), o.Int("master_m3u8_publish_rate", 0, 0));
        (_minRate, _maxRate) = (Rate("min_playback_rate"), Rate("max_playback_rate"));
        _profile = o.Flags("mpd_profile", 1, ("dash", 1), ("dvb_dash", 2));
        (_removeAtExit, _singleFile, _streaming) = (o.Bool("remove_at_exit"), o.Bool("single_file") || o.Text("single_file_name") is not null, o.Bool("streaming"));
        (_availabilityMs, _presentationDelay, _targetLatency) = (o.Long("availability_start_time_ms", 0, 0, long.MaxValue / 1000),
            o.Duration("suggested_presentation_delay", 0, 0, int.MaxValue * 1000000L + 999999), o.Duration("target_latency", 0, 0, int.MaxValue));
        (_updatePeriod, _template, _timeline, _utcUrl) = (o.Long("update_period", 0, 0), o.Bool("use_template", true) && !_singleFile, o.Bool("use_timeline", true), o.Text("utc_timing_url"));
        _writePrft = o.Bool("write_prft", false, true) ? 1 : o.ContainsKey("write_prft") && o["write_prft"] is not ("-1" or "auto") ? 0 : -1;
        _ignoreIo = o.Bool("ignore_io_errors");
        if (_profile == 0) throw Invalid("At least one profile must be enabled.");
        if (_lhls && FormatUtil.Strictness(o) > -2) throw new SharpFFException(ErrorCode.Experimental, "LHLS is experimental, Please set -strict experimental in order to enable it.");
        _streaming |= _lhls || _ldash;
        _hls |= _lhls;
        if (!_streaming) _targetLatency = 0;
        if (!_singleFile || _streaming) _globalSidx = false;
        if (_frag == FragType.None && _streaming) _frag = FragType.EveryFrame;
        if (_writePrft < 0) _writePrft = _ldash ? 1 : 0;
        if (_utcUrl is null || !_streaming) _writePrft = 0;
        if (_writePrft == 0) _targetLatency = 0;
        if (_maxRate.CompareTo(_minRate) < 0)
        {
            Log.Warn("Minimum playback rate value is higher than the maximum. Both will be ignored");
            _minRate = _maxRate = new(1, 1);
        }

        Rational Rate(string name) => o.Text(name) is not { } s ? new(1, 1) : ParseUtils.Ratio(s, int.MaxValue) is var r && r.ToDouble() is >= 0.5 and <= 1.5 ? r
            : throw SharpFFException.OutOfRange($"Value {r.ToDouble()} for parameter '{name}' out of range [0.5 - 1.5]");
    }

    private Adaptation AddSet(MediaType type)
    {
        if ((_profile & 2) != 0 && _sets.Count + 1 > 16) throw Invalid("DVB-DASH profile allows a max of 16 Adaptation Sets");
        _sets.Add(new() { Type = type });
        return _sets[^1];
    }

    private void AddToSet(Adaptation set, int i)
    {
        if (set.Type != Streams[i].Par.CodecType) throw Invalid($"Codec type of stream {i} doesn't match AdaptationSet's media type");
        if (_out[i].Set is not null) throw Invalid($"Stream {i} is already assigned to an AdaptationSet");
        if ((_profile & 2) != 0 && set.Streams + 1 > 16) throw Invalid("DVB-DASH profile allows a max of 16 Representations per Adaptation Set");
        _out[i].Set = set;
        set.Streams++;
    }

    /// <summary>parse_adaptation_sets.</summary>
    private void ParseSets(string? text)
    {
        if (text is null)
        {
            for (int i = 0; i < Streams.Count; i++)
            {
                var a = AddSet(Streams[i].Par.CodecType);
                (a.Id, a.Streams, _out[i].Set) = (i, 1, a);
            }
            return;
        }
        var p = text.AsSpan();
        Adaptation? set = null;
        bool streams = false;
        while (!p.IsEmpty)
        {
            if (p[0] == ' ') p = p[1..];
            else if (set is null && Starts(ref p, "id="))
            {
                if (!Number(Token(ref p, ","), 9, out int id) || id < 0 || id > _sets.Count) throw Invalid("Invalid AdaptationSet id");
                set = AddSet(MediaType.Unknown);
                (set.Id, streams) = (id, false);
            }
            else if (set is not null && Starts(ref p, "seg_duration=")) (set.SegDuration, streams) = (ParseUtils.Duration(Token(ref p, ",").ToString()), false);
            else if (set is not null && Starts(ref p, "frag_duration=")) (set.FragDuration, streams) = (ParseUtils.Duration(Token(ref p, ",").ToString()), false);
            else if (set is not null && Starts(ref p, "frag_type="))
            {
                string s = Token(ref p, ",").ToString();
                set.Frag = s switch
                {
                    "duration" => FragType.Duration, "pframes" => FragType.PFrames, "every_frame" => FragType.EveryFrame, "none" => FragType.None,
                    _ => throw Invalid($"Unable to parse option value \"{s}\" as fragment type"),
                };
                streams = false;
            }
            else if (set is not null && Starts(ref p, "descriptor="))
            {
                int n = p.IndexOf('>') + 1;
                if (n <= 0 || n >= p.Length) throw Invalid("Parse error, descriptor string should be a self-closing xml tag");
                set.Descriptor = p[..n].ToString();
                p = p[(n + 1)..];
                streams = false;
            }
            else if (set is not null && Starts(ref p, "trick_id="))
            {
                if (!Number(Token(ref p, ","), 9, out set.Trick) || set.Trick < 0) throw Invalid("Invalid trick_id");
                streams = false;
            }
            else if (set is not null && Starts(ref p, "streams=")) streams = true;
            else if (set is not null && streams)
            {
                int n = p.IndexOfAny(" ,");
                var idx = n < 0 ? p : p[..n];
                bool last = n >= 0 && p[n] == ' ';
                p = n < 0 ? [] : p[(n + 1)..];
                if (set.Type == MediaType.Unknown && idx.Length > 0 && idx[0] is 'v' or 'a')
                {
                    var type = idx[0] == 'v' ? MediaType.Video : MediaType.Audio;
                    for (int i = 0; i < Streams.Count; i++)
                    {
                        if (Streams[i].Par.CodecType != type) continue;
                        set.Type = type;
                        AddToSet(set, i);
                    }
                }
                else
                {
                    if (!Number(idx, 7, out int i) || i < 0 || i >= Streams.Count) throw Invalid($"Selected stream \"{idx}\" not found!");
                    if (set.Type == MediaType.Unknown) set.Type = Streams[i].Par.CodecType;
                    AddToSet(set, i);
                }
                if (last) set = null;
            }
            else throw Invalid("Parse error of the adaptation sets");
        }
        for (int i = 0; i < _out.Length; i++) if (_out[i].Set is null) throw Invalid($"Stream {i} is not mapped to an AdaptationSet");
        foreach (var a in _sets) if (a.Trick >= 0 && !_sets.Exists(x => x.Id == a.Trick)) throw Invalid("reference AdaptationSet id not found");

        static bool Starts(ref ReadOnlySpan<char> p, string s)
        {
            if (!p.StartsWith(s)) return false;
            p = p[s.Length..];
            return true;
        }
        static ReadOnlySpan<char> Token(ref ReadOnlySpan<char> p, string end)
        {
            int n = p.IndexOfAny(end);
            var t = n < 0 ? p : p[..n];
            p = n < 0 ? [] : p[(n + 1)..];
            return t;
        }
        static bool Number(ReadOnlySpan<char> s, int max, out int n)
        {
            s = s[..Math.Min(s.Length, max)];
            int e = s.Length > 0 && s[0] is '-' or '+' ? 1 : 0;
            while (e < s.Length && char.IsAsciiDigit(s[e])) e++;
            return int.TryParse(s[..e], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n);
        }
    }

    public override void WriteHeader()
    {
        ReadOptions();
        int slash = Url.LastIndexOf('/');
        _dir = Url[..(slash + 1)];
        string name = Url[(slash + 1)..];
        if (name.LastIndexOf('.') is >= 0 and var dot) name = name[..dot];
        _out = [.. Streams.Select(static _ => new Output())];
        ParseSets(Options.Text("adaptation_sets"));
        bool mp4 = false;
        for (int i = 0; i < _out.Length; i++)
        {
            var o = _out[i];
            o.Webm = _segmentType == 2 || _segmentType == 0 && Streams[i].Par.CodecId is CodecId.Opus or CodecId.Vorbis or CodecId.Vp8 or CodecId.Vp9;
            (o.Format, o.Extension) = o.Webm ? ("webm", "webm") : ("mp4", _singleFile ? "mp4" : "m4s");
            mp4 |= !o.Webm;
        }
        _hls &= mp4;
        for (int i = 0; i < _out.Length; i++) Create(i, name);
        if (!_hasVideo && _segDuration <= 0) throw Invalid("no video stream and no seg duration set");
    }

    private void Create(int i, string name)
    {
        var (o, s) = (_out[i], Streams[i]);
        var set = o.Set!;
        o.BitRate = (int)s.Par.BitRate;
        if (o.BitRate == 0 && FormatUtil.Strictness(Options) >= 1) throw Invalid($"No bit rate set for stream {i}");
        set.Language ??= Meta.Get(s.Metadata, "language");
        set.Role ??= Meta.Get(s.Metadata, "role");
        string Ext(string t) => t.Replace("$ext$", o.Extension, StringComparison.OrdinalIgnoreCase);
        o.InitName = Ext(Options.GetValueOrDefault("init_seg_name", "init-stream$RepresentationID$.$ext$"));
        o.MediaName = Ext(Options.GetValueOrDefault("media_seg_name", "chunk-stream$RepresentationID$-$Number%05d$.$ext$"));
        o.SingleName = Options.Text("single_file_name") is { } single ? Ext(single) : null;
        if (o.Webm && _streaming)
        {
            Log.Warn("One or more streams in WebM output format. Streaming option will be ignored");
            _streaming = false;
        }
        o.InitFile = !_singleFile ? FillTemplate(o.InitName, i, 0, o.BitRate, 0) : o.SingleName is null ? $"{name}-stream{i}.{o.Format}" : FillTemplate(o.SingleName, i, 0, o.BitRate, 0);

        if (set.SegDuration == 0) set.SegDuration = _segDuration;
        if (set.FragDuration == 0) set.FragDuration = _fragDuration;
        if (set.Frag < 0) set.Frag = _frag;
        (o.SegDuration, o.FragDuration, o.Frag) = (set.SegDuration, set.FragDuration, set.Frag);
        _maxSegment = Math.Max(_maxSegment, set.SegDuration);
        if ((_profile & 2) != 0 && o.SegDuration is > 15000000 or < 960000) throw Invalid("Segment duration is outside the allowed range for DVB-DASH profile");
        bool video = s.Par.CodecType == MediaType.Video;
        o.Parser = ParserRegistry.Create(s.Par.CodecId);
        o.Parser?.Configure(s.Par);
        var fallback = _streaming ? FragType.EveryFrame : FragType.None;
        if (o.Frag == FragType.Duration && o.FragDuration == 0) o.Frag = fallback;
        if (o.Frag == FragType.Duration && o.FragDuration > o.SegDuration) throw Invalid("Fragment duration is longer than Segment duration");
        if (o.Frag == FragType.PFrames && (!video || o.Parser is null)) o.Frag = fallback;
        if (o.Frag != FragType.PFrames && set.Trick < 0) o.CodingDependency = true;

        var options = OptionText.Dictionary(Options.Text("format_options"));
        if (!o.Webm)
        {
            options["movflags"] = options.GetValueOrDefault("movflags", "") + (_streaming ? "+dash+delay_moov+skip_sidx+skip_trailer" : _globalSidx ? "+dash+delay_moov+global_sidx+skip_trailer" : "+dash+delay_moov+skip_trailer") +
                (o.Frag == FragType.EveryFrame ? "+frag_every_frame" : "+frag_custom");
            if (o.Frag == FragType.Duration) options["frag_duration"] = o.FragDuration.ToString();
            if (_writePrft != 0) options["write_prft"] = "wallclock";
        }
        else
        {
            options["cluster_time_limit"] = (_segDuration / 1000).ToString();
            options["cluster_size_limit"] = "5242880";
            (options["dash"], options["live"], options["dash_track_number"]) = ("1", "1", (i + 1).ToString());
        }
        string path = _dir + o.InitFile;
        o.Mux = new(this, FormatRegistry.FindMuxer(o.Format)!, _singleFile ? path : "", options) { Filters = false };
        var mux = o.Mux.Mux;
        mux.Metadata.Clear();
        mux.AvoidNegativeTs = AvoidNegativeTs;
        var st = mux.AddStream(s.Par.Clone(), s.TimeBase);
        (st.SampleAspectRatio, st.AvgFrameRate) = (s.SampleAspectRatio, s.AvgFrameRate);
        o.Mux.DropForeignTags();
        if (_singleFile) o.Mux.OpenFile();
        else
        {
            o.Buffer = new();
            o.Mux.SetOutput(o.Buffer.IO);
            o.Out = Open(path);
        }
        o.Mux.WriteHeader();
        s.SetTimeBase(st.TimeBase.Num, st.TimeBase.Den);
        AvoidNegativeTs = mux.AvoidNegativeTs >= 0 ? mux.AvoidNegativeTs : mux.TsNegative ? 0 : 1;
        o.Sar = new(1, 1);
        if (video) MeasureVideo(set, o, s, st);
        o.CodecString = CodecString.Make(st.Par, st.AvgFrameRate) ?? "";
        if (o.Webm) FlushInit(o);
    }

    private static Stream Open(string path) => new FileStream(path.StartsWith("file:") ? path[5..] : path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);

    private void MeasureVideo(Adaptation set, Output o, MediaStream s, MediaStream st)
    {
        var rate = s.AvgFrameRate;
        if (rate.Num <= 0) set.Ambiguous = true;
        else
        {
            if (set.MinRate.Den == 0 || rate.CompareTo(set.MinRate) < 0) set.MinRate = rate;
            if (set.MaxRate.Den == 0 || set.MaxRate.CompareTo(rate) < 0) set.MaxRate = rate;
        }
        (set.MaxWidth, set.MaxHeight) = (Math.Max(set.MaxWidth, st.Par.Width), Math.Max(set.MaxHeight, st.Par.Height));
        if (st.SampleAspectRatio.Num != 0) o.Sar = st.SampleAspectRatio;
        var par = Rational.Reduce(st.Par.Width * (long)o.Sar.Num, st.Par.Height * (long)o.Sar.Den, 1024 * 1024);
        if (set.Par.Num != 0 && par.CompareTo(set.Par) != 0) throw Invalid("Conflicting stream aspect ratios values in Adaptation Set");
        set.Par = par;
        _hasVideo = true;
        _toFlush++;
    }

    // ----- segments -----

    /// <summary>flush_dynbuf; returns the length of the new data.</summary>
    private int FlushOutput(Output o)
    {
        o.Mux.Flush();
        if (_singleFile)
        {
            o.Mux.Mux.IO.Flush();
            return (int)(o.Mux.Mux.IO.Position - o.Pos);
        }
        var data = o.Buffer!.Data;
        o.Out?.Write(data[o.Written..]);
        o.Written = 0;
        int n = data.Length;
        o.Buffer.Reset();
        return n;
    }

    private void FlushInit(Output o)
    {
        o.Pos = o.InitLength = FlushOutput(o);
        if (_singleFile) return;
        o.Out?.Dispose();
        o.Out = null;
    }

    private void DeleteSegments(Output o, int n)
    {
        foreach (var s in o.Segments[..n]) Delete(_dir + s.File);
        o.Segments.RemoveRange(0, n);
    }

    private static bool IsIo(Exception e) => e is IOException or UnauthorizedAccessException;

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (IsIo(e)) { Log.Error($"failed to delete {path}: {e.Message}"); }
    }

    private int IndexLength(Output o)
    {
        Span<byte> b = stackalloc byte[8];
        using var f = new FileStream(_dir + o.InitFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        f.Position = o.Pos;
        return f.ReadAtLeast(b, 8, false) == 8 && b[4..].SequenceEqual("sidx"u8) ? BinaryPrimitives.ReadInt32BigEndian(b) : 0;
    }

    /// <summary>dash_flush.</summary>
    private void FlushSegments(bool final, int stream)
    {
        int current = 0, expected = -1;
        if (stream >= 0)
        {
            var o = _out[stream];
            current = o.Index;
            if (_template && !_timeline && _indexCorrection && o.LastPts != NoPts && o.FirstPts != NoPts)
                expected = (int)(MathUtil.RescaleQ(o.LastPts - o.FirstPts, Streams[stream].TimeBase, s_us) / o.SegDuration) + 1;
        }
        for (int i = 0; i < _out.Length; i++)
        {
            var (o, st) = (_out[i], Streams[i]);
            if (o.Packets == 0) continue;
            if (stream >= 0 && i != stream)
            {
                if (Streams[stream].Par.CodecType != MediaType.Video && st.Par.CodecType != MediaType.Video || st.Par.CodecType != MediaType.Audio) continue;
                if (_hasVideo && o.Index > current) continue;
            }
            int length = FlushOutput(o), index = 0;
            o.Packets = 0;
            if (_singleFile) index = IndexLength(o);
            else
            {
                o.Out?.Dispose();
                o.Out = null;
                File.Move(o.FullPath + ".tmp", o.FullPath, true);
            }
            long duration = MathUtil.RescaleQ(o.MaxPts - o.StartPts, st.TimeBase, s_us);
            o.LastDuration = Math.Max(o.LastDuration, duration);
            if (duration != 0)
            {
                if (o.Overhead == 0 && o.MaxPts > o.StartPts) o.Overhead = (int)((long)(length - o.PacketSize) * 8000000 / duration);
                if (o.BitRate == 0 && o.FirstBitRate == 0) o.FirstBitRate = (int)((long)length * 8000000 / duration);
            }
            (o.PacketSize, o.PacketDuration) = (0, 0);
            var s = new Segment { File = o.FileName, Time = o.StartPts, Duration = o.MaxPts - o.StartPts, StartPos = o.Pos, Length = length, IndexLength = index };
            if (s.Time < 0) (s.Duration, s.Time) = (s.Duration + s.Time, 0);
            o.Segments.Add(s);
            o.Index = Math.Max(o.Index + 1, expected);
            o.Pos += length;
        }
        if (_window != 0)
            foreach (var o in _out)
                if (o.Segments.Count - _window - _extraWindow is > 0 and var n) DeleteSegments(o, n);
        if (final)
            foreach (var o in _out)
            {
                var io = o.Mux.Mux.IO;
                long size = io.Position;
                o.Mux.WriteTrailer();
                if (!_globalSidx) continue;
                int added = (int)(io.Position - size), start = StartIndex(o).Index;
                if (start >= o.Segments.Count || o.Webm) continue;
                o.InitLength += added;
                for (int j = start; j < o.Segments.Count; j++) o.Segments[j].StartPos += added;
            }
        if (_hasVideo && !final)
        {
            if (++_flushed != _toFlush) return;
            _flushed = 0;
        }
        if (!_streaming || final) WriteManifest(final);
    }

    private (int Index, int Number) StartIndex(Output o) => _window == 0 ? (0, 1) : (Math.Max(o.Segments.Count - _window, 0), Math.Max(o.Index - _window, 1));

    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done) => _out[st.Index].Mux.Mux.CheckBitstream(_out[st.Index].Mux.Mux.Streams[0], pkt, out done);

    private void PrepareReference(Output o, Packet pkt)
    {
        if (pkt.GetSideData(PacketSideDataType.Prft) is not { Length: 16 } d || BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(8)) is not (0 or 24))
        {
            d = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(d, Now());
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(8), 24);
            pkt.SetSideData(PacketSideDataType.Prft, d);
        }
        if (o.FirstPts != NoPts) return;
        o.Prft = (BinaryPrimitives.ReadInt64LittleEndian(d), BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(8)));
        if (_latencyRef < 0) _latencyRef = pkt.StreamIndex;
    }

    public override void WritePacket(Packet pkt)
    {
        int i = pkt.StreamIndex;
        var (o, st) = (_out[i], Streams[i]);
        var (set, tb, inner) = (o.Set!, st.TimeBase, o.Mux.Mux.Streams[0]);
        bool video = st.Par.CodecType == MediaType.Video, key = pkt.IsKey;
        if (inner.Par.ExtraData.Length == 0 && pkt.SideData is not null && pkt.GetSideData(PacketSideDataType.NewExtradata) is { Length: > 0 } extra)
        {
            inner.Par.ExtraData = extra;
            o.CodecString = CodecString.Make(inner.Par, st.AvgFrameRate) ?? "";
        }
        if (pkt.Duration == 0 && o.LastDts != NoPts) pkt.Duration = pkt.Dts - o.LastDts;
        o.LastDts = pkt.Dts;
        if (o.FirstPts == NoPts && AvoidNegativeTs == 2) (pkt.Pts, pkt.Dts) = (pkt.Pts - pkt.Dts, 0);
        if (_writePrft != 0) PrepareReference(o, pkt);
        if (o.FirstPts == NoPts) o.FirstPts = pkt.Pts;
        o.LastPts = pkt.Pts;
        if (_availabilityStart.Length == 0)
        {
            long now = Now();
            (_startSeconds, _availabilityStart) = (now / 1000000, Date(_availabilityMs != 0 ? _availabilityMs * 1000 : now));
        }
        if (o.Packets == 0) o.AvailabilityOffset = 0;
        if (o.AvailabilityOffset == 0 && (o.Frag == FragType.Duration && o.SegDuration != o.FragDuration || o.Frag == FragType.EveryFrame && pkt.Duration != 0))
        {
            long frame = o.Frag == FragType.Duration ? o.FragDuration : MathUtil.RescaleQ(pkt.Duration, tb, s_us);
            o.AvailabilityOffset = ((double)o.SegDuration - frame) / 1000000;
            set.MaxFragDuration = Math.Max(frame, set.MaxFragDuration);
        }
        bool fixedGrid = _template && !_timeline;
        long elapsed = pkt.Pts - (fixedGrid ? o.FirstPts : o.StartPts), end = fixedGrid ? o.Index * o.SegDuration : o.SegDuration;
        if (o.Parser is not null && (o.Frag == FragType.PFrames || set.Trick >= 0))
        {
            o.Parser.ParseComplete(pkt.Data);
            o.CodingDependency |= o.Parser.PictureType != PictureType.I;
        }
        if (key && o.Packets != 0 && MathUtil.CompareTs(elapsed, tb, end, s_us) >= 0)
        {
            if (!_hasVideo || video)
            {
                _lastDuration = MathUtil.RescaleQ(pkt.Pts - o.StartPts, tb, s_us);
                _totalDuration = MathUtil.RescaleQ(pkt.Pts - o.FirstPts, tb, s_us);
                if ((!_timeline || !_template) && o.LastDuration != 0 && (_lastDuration < o.LastDuration * 9 / 10 || _lastDuration > o.LastDuration * 11 / 10))
                    Log.Warn("Segment durations differ too much, enable use_timeline and use_template, or keep a stricter keyframe interval");
            }
            if (_writePrft != 0 && o.Prft.Wallclock != 0 && o.PrftText.Length == 0) o.PrftText = Date(o.Prft.Wallclock);
            FlushSegments(false, i);
        }
        if (o.Packets == 0) o.StartPts = o.MaxPts != NoPts ? o.MaxPts : pkt.Pts;
        o.MaxPts = o.MaxPts == NoPts ? pkt.Pts + pkt.Duration : Math.Max(o.MaxPts, pkt.Pts + pkt.Duration);
        if (video && o.Frag == FragType.PFrames && o.Packets != 0 && (o.Parser!.PictureType == PictureType.P && st.Par.VideoDelay != 0 && !o.LastKey || key))
        {
            o.Mux.Flush();
            if (o.AvailabilityOffset == 0)
            {
                long frag = MathUtil.RescaleQ(o.PacketDuration, tb, s_us);
                o.AvailabilityOffset = ((double)o.SegDuration - frag) / 1000000;
                set.MaxFragDuration = Math.Max(frag, set.MaxFragDuration);
            }
        }
        if (key && (o.Packets != 0 || o.Segments.Count != 0) && o.GopSize == 0 && set.Trick < 0)
        {
            o.GopSize = o.LastDuration + MathUtil.RescaleQ(o.PacketDuration, tb, s_us);
            _maxGop = Math.Max(_maxGop, o.GopSize);
        }
        o.Mux.Writer.WriteChained(0, pkt, tb, false);
        o.Packets++;
        o.PacketSize += pkt.Size;
        o.PacketDuration += pkt.Duration;
        o.LastKey = key;
        if (o.InitLength == 0) FlushInit(o);
        if (_singleFile) return;
        if (o.Packets == 1) StartSegment(o, i);
        if (!_streaming || o.Webm) return;
        var data = o.Buffer!.Data;
        if (o.Out is { } f)
        {
            f.Write(data[o.Written..]);
            f.Flush();
        }
        o.Written = data.Length;
    }

    private void StartSegment(Output o, int i)
    {
        if (!o.Webm) o.Mux.Mux.IO.Write([0, 0, 0, 24, .. "stypmsdh"u8, 0, 0, 0, 0, .. "msdhmsix"u8]);
        o.FileName = FillTemplate(o.MediaName, i, o.Index, o.BitRate, o.StartPts);
        o.FullPath = _dir + o.FileName;
        if (o.FullPath.StartsWith("file:")) o.FullPath = o.FullPath[5..];
        try { o.Out = Open(o.FullPath + ".tmp"); }
        catch (Exception e) when (_ignoreIo && IsIo(e))
        {
            Log.Warn($"Unable to open {o.FullPath}.tmp for writing: {e.Message}");
            return;
        }
        if (_streaming)
            try { WriteManifest(false); }
            catch (Exception e) when (IsIo(e)) { Log.Error(e.Message); } // not checked in C either
        if (_lhls) WriteMedia(o, i, false);
    }

    public override void WriteTrailer()
    {
        if (_out.Length > 0)
        {
            var (o, tb) = (_out[0], Streams[0].TimeBase);
            if (_lastDuration == 0) _lastDuration = MathUtil.RescaleQ(o.MaxPts - o.StartPts, tb, s_us);
            _totalDuration = MathUtil.RescaleQ(o.MaxPts - o.FirstPts, tb, s_us);
        }
        try { FlushSegments(true, -1); }
        catch (Exception e) when (IsIo(e)) { Log.Error(e.Message); } // dash_write_trailer returns 0 whatever happens
        if (!_removeAtExit) return;
        for (int i = 0; i < _out.Length; i++)
        {
            DeleteSegments(_out[i], _out[i].Segments.Count);
            _out[i].Out?.Dispose();
            _out[i].Out = null;
            _out[i].Mux.Close();
            Delete(_dir + _out[i].InitFile);
            if (_hls && !_out[i].Webm) Delete($"{_dir}media_{i}.m3u8");
        }
        Delete(Url);
        if (_hls && _masterCreated) Delete(_dir + _hlsMaster);
    }

    // ----- manifests -----

    private static void WriteText(string path, StringBuilder s)
    {
        if (path.StartsWith("file:")) path = path[5..];
        File.WriteAllBytes(path + ".tmp", Utf8Text.Encode(s.ToString()));
        File.Move(path + ".tmp", path, true);
    }

    /// <summary>write_hls_media_playlist.</summary>
    private void WriteMedia(Output o, int id, bool final)
    {
        var (start, number) = StartIndex(o);
        if (!_hls || start >= o.Segments.Count || o.Webm) return;
        int scale = o.Mux.Mux.Streams[0].TimeBase.Den, target = 0;
        for (int i = start; i < o.Segments.Count; i++)
            if ((double)o.Segments[i].Duration / scale is var d && target <= d) target = (int)HlsPlaylistWriter.Round(d);
        var s = new StringBuilder();
        s.Header(6, -1, target, number, 0, false);
        s.Init(o.InitFile, _singleFile, o.InitLength, 0);
        double date = 0;
        for (int i = start; i < o.Segments.Count; i++)
        {
            var e = o.Segments[i];
            if (Math.Abs(date) < 1e-7) date = o.Segments.Count == 1 ? _startSeconds : e.Date;
            e.Date = date;
            s.Entry(false, _singleFile, (double)e.Duration / scale, false, e.Length, e.StartPos, null, _singleFile ? o.InitFile : e.File, ref date);
        }
        if (final) s.Append("#EXT-X-ENDLIST\n");
        try { WriteText($"{_dir}media_{id}.m3u8", s); }
        catch (Exception e) when (IsIo(e)) { Log.Warn($"Unable to open {_dir}media_{id}.m3u8.tmp for writing: {e.Message}"); }
    }

    /// <summary>output_segment_list.</summary>
    private void WriteSegments(StringBuilder s, Output o, int id, bool final)
    {
        var (start, number) = StartIndex(o);
        if (_template)
        {
            s.Append($"\t\t\t\t<SegmentTemplate timescale=\"{(_timeline ? o.Mux.Mux.Streams[0].TimeBase.Den : 1000000)}\" ");
            if (!_timeline)
            {
                s.Append($"duration=\"{o.SegDuration}\" ");
                if (_streaming && o.AvailabilityOffset != 0) s.Append(CultureInfo.InvariantCulture, $"availabilityTimeOffset=\"{o.AvailabilityOffset:F3}\" ");
            }
            if (_streaming && o.AvailabilityOffset != 0 && !final) s.Append("availabilityTimeComplete=\"false\" ");
            s.Append($"initialization=\"{o.InitName}\" media=\"{o.MediaName}\" startNumber=\"{(_timeline ? number : 1)}\">\n");
            if (_timeline)
            {
                long time = 0;
                s.Append("\t\t\t\t\t<SegmentTimeline>\n");
                for (int i = start; i < o.Segments.Count;)
                {
                    var e = o.Segments[i];
                    int repeat = 0;
                    s.Append("\t\t\t\t\t\t<S ");
                    if (i == start || e.Time != time) s.Append($"t=\"{time = e.Time}\" ");
                    s.Append($"d=\"{e.Duration}\" ");
                    while (i + repeat + 1 < o.Segments.Count && o.Segments[i + repeat + 1].Duration == e.Duration && o.Segments[i + repeat + 1].Time == o.Segments[i + repeat].Time + o.Segments[i + repeat].Duration) repeat++;
                    if (repeat > 0) s.Append($"r=\"{repeat}\" ");
                    s.Append("/>\n");
                    i += 1 + repeat;
                    time += (1 + repeat) * e.Duration;
                }
                s.Append("\t\t\t\t\t</SegmentTimeline>\n");
            }
            s.Append("\t\t\t\t</SegmentTemplate>\n");
        }
        else
        {
            if (_singleFile) s.Append($"\t\t\t\t<BaseURL>{o.InitFile}</BaseURL>\n");
            s.Append($"\t\t\t\t<SegmentList timescale=\"1000000\" duration=\"{Math.Min(o.SegDuration, o.LastDuration)}\" startNumber=\"{number}\">\n");
            s.Append(_singleFile ? $"\t\t\t\t\t<Initialization range=\"0-{o.InitLength - 1}\" />\n" : $"\t\t\t\t\t<Initialization sourceURL=\"{o.InitFile}\" />\n");
            for (int i = start; i < o.Segments.Count; i++)
            {
                var e = o.Segments[i];
                if (!_singleFile) s.Append($"\t\t\t\t\t<SegmentURL media=\"{e.File}\" />\n");
                else s.Append($"\t\t\t\t\t<SegmentURL mediaRange=\"{e.StartPos}-{e.StartPos + e.Length - 1}\" {(e.IndexLength != 0 ? $"indexRange=\"{e.StartPos}-{e.StartPos + e.IndexLength - 1}\" " : "")}/>\n");
            }
            s.Append("\t\t\t\t</SegmentList>\n");
        }
        if (!_lhls || final) WriteMedia(o, id, final);
    }

    /// <summary>write_adaptation_set.</summary>
    private void WriteSet(StringBuilder s, Adaptation a, bool final)
    {
        bool video = a.Type == MediaType.Video, ranged = !a.Ambiguous && a.MaxRate.Num != 0;
        int order = ranged ? a.MinRate.CompareTo(a.MaxRate) : 0;
        s.Append($"\t\t<AdaptationSet id=\"{a.Id}\" contentType=\"{(video ? "video" : "audio")}\" startWithSAP=\"1\" segmentAlignment=\"true\" bitstreamSwitching=\"true\"");
        if (video)
        {
            if (ranged && order <= 0) s.Append($" {(order < 0 ? "maxFrameRate" : "frameRate")}=\"{a.MaxRate.Num}/{a.MaxRate.Den}\"");
            s.Append($" maxWidth=\"{a.MaxWidth}\" maxHeight=\"{a.MaxHeight}\" par=\"{a.Par.Num}:{a.Par.Den}\"");
        }
        if (a.Language is not null) s.Append($" lang=\"{OptionText.EscapeXml(a.Language, true)}\"");
        s.Append(">\n");
        bool resync = !final && _ldash && (_profile & 2) == 0;
        if (resync && a.MaxFragDuration != 0) s.Append($"\t\t\t<Resync dT=\"{a.MaxFragDuration}\" type=\"0\"/>\n");
        if (a.Trick >= 0) s.Append($"\t\t\t<EssentialProperty id=\"{a.Id}\" schemeIdUri=\"http://dashif.org/guidelines/trickmode\" value=\"{a.Trick}\"/>\n");
        if (a.Role is not null) s.Append($"\t\t\t<Role schemeIdUri=\"urn:mpeg:dash:role:2011\" value=\"{OptionText.EscapeXml(a.Role, true)}\"/>\n");
        if (a.Descriptor is not null) s.Append($"\t\t\t{a.Descriptor}\n");
        for (int i = 0; i < _out.Length; i++)
        {
            var (o, st) = (_out[i], Streams[i]);
            if (o.Set != a) continue;
            string bandwidth = o.BitRate > 0 ? $" bandwidth=\"{o.BitRate}\"" : final ? $" bandwidth=\"{(_totalDuration > 0 ? (int)(o.Pos * 8000000 / _totalDuration) : 0)}\""
                : o.FirstBitRate > 0 ? $" bandwidth=\"{o.FirstBitRate}\"" : "";
            s.Append($"\t\t\t<Representation id=\"{i}\" mimeType=\"{(video ? "video" : "audio")}/{o.Format}\" codecs=\"{o.CodecString}\"{bandwidth}");
            if (video)
            {
                s.Append($" width=\"{st.Par.Width}\" height=\"{st.Par.Height}\"");
                if (st.Par.FieldOrder == FieldOrder.Unknown) s.Append(" scanType=\"unknown\"");
                else if (st.Par.FieldOrder != FieldOrder.Progressive) s.Append(" scanType=\"interlaced\"");
                s.Append($" sar=\"{o.Sar.Num}:{o.Sar.Den}\"");
                if (st.AvgFrameRate.Num != 0 && a.MaxRate.Den != 0 && a.MinRate.CompareTo(a.MaxRate) < 0) s.Append($" frameRate=\"{st.AvgFrameRate.Num}/{st.AvgFrameRate.Den}\"");
                if (a.Trick >= 0 && _sets[Math.Min(a.Trick, _sets.Count - 1)] is { Ambiguous: false } t && !a.Ambiguous) s.Append($" maxPlayoutRate=\"{Math.Max((int)(t.MinRate / a.MinRate).ToDouble(), 1)}\"");
                if (!o.CodingDependency) s.Append(" codingDependency=\"false\"");
                s.Append(">\n");
            }
            else
            {
                s.Append($" audioSamplingRate=\"{st.Par.SampleRate}\">\n");
                s.Append($"\t\t\t\t<AudioChannelConfiguration schemeIdUri=\"urn:mpeg:dash:23003:3:audio_channel_configuration:2011\" value=\"{st.Par.ChannelLayout.Channels}\" />\n");
            }
            if (!final && _writePrft != 0 && o.PrftText.Length > 0)
                s.Append($"\t\t\t\t<ProducerReferenceTime id=\"{i}\" inband=\"true\" type=\"{(o.Prft.Flags != 0 ? "captured" : "encoder")}\" wallClockTime=\"{o.PrftText}\" presentationTime=\"0\">\n" +
                    $"\t\t\t\t\t<UTCTiming schemeIdUri=\"urn:mpeg:dash:utc:http-xsdate:2014\" value=\"{_utcUrl}\"/>\n\t\t\t\t</ProducerReferenceTime>\n");
            if (resync && o.GopSize != 0 && o.Frag != FragType.None && (o.Frag != FragType.Duration || o.FragDuration != o.SegDuration)) s.Append($"\t\t\t\t<Resync dT=\"{o.GopSize}\" type=\"1\"/>\n");
            WriteSegments(s, o, i, final);
            s.Append("\t\t\t</Representation>\n");
        }
        s.Append("\t\t</AdaptationSet>\n");
    }

    /// <summary>write_manifest.</summary>
    private void WriteManifest(bool final)
    {
        var s = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\"\n\txmlns:xlink=\"http://www.w3.org/1999/xlink\"\n\tprofiles=\"");
        if ((_profile & 1) != 0) s.Append("urn:mpeg:dash:profile:isoff-live:2011").Append((_profile & 2) != 0 ? "," : "\"\n");
        if ((_profile & 2) != 0) s.Append("urn:dvb:dash:profile:dvb-dash:2014\"\n");
        s.Append($"\ttype=\"{(final ? "static" : "dynamic")}\"\n");
        if (final) s.Append($"\tmediaPresentationDuration=\"{Time(_totalDuration)}\"\n");
        else
        {
            s.Append($"\tminimumUpdatePeriod=\"PT{(_updatePeriod != 0 ? _updatePeriod : _template && !_timeline ? 500 : _lastDuration / 1000000)}S\"\n");
            if (!_ldash) s.Append($"\tsuggestedPresentationDelay=\"{(_presentationDelay != 0 ? Time(_presentationDelay) : $"PT{_lastDuration / 1000000}S")}\"\n");
            if (_availabilityStart.Length > 0) s.Append($"\tavailabilityStartTime=\"{_availabilityStart}\"\n");
            s.Append($"\tpublishTime=\"{Date(Now())}\"\n");
            if (_window != 0 && _template) s.Append($"\ttimeShiftBufferDepth=\"{Time(_lastDuration * _window)}\"\n");
        }
        s.Append($"\tmaxSegmentDuration=\"{Time(_maxSegment)}\"\n\tminBufferTime=\"{Time(_ldash && _maxGop != 0 ? _maxGop : _lastDuration * 2)}\">\n\t<ProgramInformation>\n");
        if (Meta.Get(Metadata, "title") is { } title) s.Append($"\t\t<Title>{OptionText.EscapeXml(title, true)}</Title>\n");
        s.Append("\t</ProgramInformation>\n\t<ServiceDescription id=\"0\">\n");
        if (!final && _targetLatency != 0 && _latencyRef >= 0) s.Append($"\t\t<Latency target=\"{_targetLatency / 1000}\"{(Streams.Count > 1 ? $" referenceId=\"{_latencyRef}\"" : "")}/>\n");
        if (_minRate != new Rational(1, 1) || _maxRate != new Rational(1, 1))
            s.Append(CultureInfo.InvariantCulture, $"\t\t<PlaybackRate min=\"{_minRate.ToDouble():F2}\" max=\"{_maxRate.ToDouble():F2}\"/>\n");
        s.Append("\t</ServiceDescription>\n");
        string start = "PT0.0S";
        if (_window != 0 && _out.Length > 0 && _out[0].Segments.Count > 0 && !_template) start = Time(MathUtil.RescaleQ(_out[0].Segments[StartIndex(_out[0]).Index].Time, Streams[0].TimeBase, s_us));
        s.Append($"\t<Period id=\"0\" start=\"{start}\">\n");
        foreach (var a in _sets) WriteSet(s, a, final);
        s.Append("\t</Period>\n");
        if (_utcUrl is not null) s.Append($"\t<UTCTiming schemeIdUri=\"urn:mpeg:dash:utc:http-xsdate:2014\" value=\"{_utcUrl}\"/>\n");
        s.Append("</MPD>\n");
        try { WriteText(Url, s); }
        catch (Exception e) when (_ignoreIo && IsIo(e))
        {
            Log.Warn($"Unable to open {Url}.tmp for writing: {e.Message}");
            return;
        }
        if (!_hls || _masterCreated && (_masterRate == 0 || _out[0].Index % _masterRate != 0)) return;
        WriteMaster(final);
    }

    private void WriteMaster(bool final)
    {
        var s = new StringBuilder();
        s.Version(7);
        string codecs = "";
        int audio = 0;
        if (_hasVideo)
            for (int i = 0; i < _out.Length; i++)
            {
                var (o, st) = (_out[i], Streams[i]);
                if (st.Par.CodecType != MediaType.Audio || o.Webm) continue;
                s.AudioRendition("A1", $"media_{i}.m3u8", null, i, codecs.Length == 0 && audio == 0, st.Par.ChannelLayout.Channels);
                audio = (int)Math.Max(st.Par.BitRate + o.Overhead, audio);
                if (!codecs.Contains(o.CodecString, StringComparison.Ordinal)) codecs += (codecs.Length > 0 ? "," : "") + o.CodecString;
            }
        for (int i = 0; i < _out.Length; i++)
        {
            var (o, st) = (_out[i], Streams[i]);
            if (st.Par.CodecType != (_hasVideo ? MediaType.Video : MediaType.Audio) || o.Webm) continue;
            int rate = o.Overhead + (o.BitRate > 0 ? o.BitRate : final && _totalDuration != 0 ? (int)(o.Pos * 8000000 / _totalDuration) : o.FirstBitRate > 0 ? o.FirstBitRate : 0);
            s.StreamInfo(st, rate + audio, 0, $"media_{i}.m3u8", audio != 0 ? "A1" : null, audio != 0 ? o.CodecString + "," + codecs : o.CodecString, null, null);
        }
        try { WriteText(_dir + _hlsMaster, s); }
        catch (Exception e) when (_ignoreIo && IsIo(e))
        {
            Log.Warn($"Unable to open {_dir}{_hlsMaster}.tmp for writing: {e.Message}");
            return;
        }
        _masterCreated = true;
    }

    public override void Dispose()
    {
        foreach (var o in _out)
        {
            o.Out?.Dispose();
            o.Mux?.Dispose();
            o.Buffer?.Dispose();
        }
        base.Dispose();
    }
}
