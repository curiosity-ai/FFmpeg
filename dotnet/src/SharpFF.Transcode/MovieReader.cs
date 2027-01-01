// Port of the file access of libavfilter/src_movie.c and of ff_load_image from libavfilter/lavfutils.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Filter;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>Demuxer and decoders behind the movie filters.</summary>
internal sealed class MovieReader : IMovieReader
{
    private readonly Demuxer _file;
    private readonly List<MediaStream> _streams = [];
    private readonly List<Decoder> _decoders = [];
    private readonly Queue<(int Stream, Frame Frame)> _early = new();
    private readonly Packet _packet = new();
    private readonly Frame _frame = new();
    private readonly long _seek;
    private bool _eof;

    public IReadOnlyList<MovieStream> Streams { get; }

    /// <summary>Gives the filters access to files (once).</summary>
    public static void Register() => (FilterGraph.MovieOpener, FilterGraph.ImageLoader) = (static r => new MovieReader(r), LoadImage);

    private MovieReader(MovieRequest r)
    {
        var o = new CodecOptions();
        foreach (var kv in r.FormatOptions.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            if (eq <= 0) throw SharpFFException.InvalidArgument($"Error setting option format_opts to value {r.FormatOptions}.");
            o[kv[..eq]] = kv[(eq + 1)..];
        }
        try { _file = FormatRegistry.Open(r.File, r.Format is { } format && FormatRegistry.FindDemuxer(format) is null ? null : r.Format, o); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SharpFFException(ErrorCode.IO, $"Failed to avformat_open_input '{r.File}'", e); }
        try
        {
            _seek = r.Seek;
            if (_seek > 0) Rewind();
            foreach (var s in r.Streams.Split('+'))
            {
                var st = Find(s);
                if (_streams.Contains(st)) throw SharpFFException.InvalidArgument($"Stream specifier \"{s}\" did not match any stream");
                _streams.Add(st);
                _decoders.Add(CodecRegistry.CreateDecoder(st.Par));
                _decoders[^1].PacketTimeBase = st.TimeBase;
            }
            foreach (var st in _file.Streams) st.Discard = !_streams.Contains(st);
            var info = new MovieStream?[_streams.Count];
            for (int i = 0; i < info.Length; i++) info[i] = Describe(i, _streams[i].Par) ?? Describe(i, _decoders[i].Par);
            while (Array.IndexOf(info, null) >= 0)
                if (!Step((i, f) =>
                {
                    info[i] ??= f.IsVideo
                        ? new(MediaType.Video, _streams[i].TimeBase, (int)f.PixelFormat) { Width = f.Width, Height = f.Height, ColorSpace = f.ColorSpace, ColorRange = (int)f.ColorRange, FrameRate = _streams[i].RealFrameRate }
                        : new(MediaType.Audio, _streams[i].TimeBase, (int)f.SampleFormat) { SampleRate = f.SampleRate, Layout = f.ChannelLayout };
                    var c = new Frame();
                    c.MoveFrom(f);
                    _early.Enqueue((i, c));
                })) throw SharpFFException.InvalidData($"{r.File}: cannot find the parameters of all streams");
            Streams = info!;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private MovieStream? Describe(int i, CodecParameters p)
    {
        var st = _streams[i];
        if (p.CodecType == MediaType.Video)
            return p.PixelFormat == PixelFormat.None || p.Width <= 0 ? null
                : new(MediaType.Video, st.TimeBase, (int)p.PixelFormat) { Width = p.Width, Height = p.Height, ColorSpace = p.ColorSpace, ColorRange = (int)p.ColorRange, FrameRate = st.RealFrameRate };
        var l = p.ChannelLayout;
        if (p.SampleFormat == SampleFormat.None || p.SampleRate <= 0 || l.Channels <= 0) return null;
        return new(MediaType.Audio, st.TimeBase, (int)p.SampleFormat) { SampleRate = p.SampleRate, Layout = l.Order == ChannelOrder.Unspecified ? ChannelLayout.Default(l.Channels) : l };
    }

    /// <summary>find_stream.</summary>
    private MediaStream Find(string spec)
    {
        if (spec.Length >= 2 && spec[0] == 'd' && spec[1] is 'a' or 'v' && (spec.Length == 2 || int.TryParse(spec.AsSpan(2), out _)))
        {
            var type = spec[1] == 'v' ? MediaType.Video : MediaType.Audio;
            int wanted = spec.Length == 2 ? -1 : int.Parse(spec.AsSpan(2));
            // av_find_best_stream
            static long Score(MediaStream s) => ((s.Disposition & (Disposition.HearingImpaired | Disposition.VisualImpaired)) == 0 ? 1L << 40 : 0) + ((s.Disposition & Disposition.Default) != 0 ? 1L << 40 : 0) +
                Math.Clamp(s.Par.BitRate, 0, (1L << 40) - 1);
            return _file.Streams.Where(s => s.Par.CodecType == type && (wanted < 0 || s.Index == wanted)).MaxBy(Score)
                ?? throw SharpFFException.InvalidArgument($"No {(type == MediaType.Video ? "video" : "audio")} stream with index '{wanted}' found");
        }
        var p = StreamSpecifier.Parse(spec);
        var st = _file.Streams.Find(s => !_streams.Contains(s) && p.Matches(_file.Streams, s, _file)) ?? throw SharpFFException.InvalidArgument($"Stream specifier \"{spec}\" did not match any stream");
        return st.Par.CodecType is MediaType.Video or MediaType.Audio ? st
            : throw SharpFFException.InvalidArgument($"Stream specifier \"{spec}\" matched a {st.Par.CodecType.ToString().ToLowerInvariant()} stream, currently unsupported by libavfilter");
    }

    public bool Read(Action<int, Frame> output)
    {
        if (!_early.TryDequeue(out var e)) return Step(output);
        output(e.Stream, e.Frame);
        e.Frame.Dispose();
        return true;
    }

    private bool Step(Action<int, Frame> output)
    {
        if (_eof) return false;
        bool more = false;
        try { more = _file.ReadFrame(_packet); }
        catch (SharpFFException x) { Log.Error($"movie: {x.Message}"); }
        if (!more)
        {
            _eof = true;
            for (int i = 0; i < _decoders.Count; i++) Decode(i, null, output);
            return true;
        }
        int at = _streams.FindIndex(s => s.Index == _packet.StreamIndex);
        if (at >= 0) Decode(at, _packet, output);
        _packet.Unref();
        return true;
    }

    private bool Receive(Decoder d)
    {
        try { return d.TryReceive(_frame); }
        catch (SharpFFException x) { Log.Error($"movie: {x.Message}"); return Receive(d); }
    }

    private void Decode(int i, Packet? p, Action<int, Frame> output)
    {
        var d = _decoders[i];
        try
        {
            if (p is null) d.SendEof();
            else if (p.Size > 0 || p.WrappedFrame is not null) d.Send(p);
        }
        catch (SharpFFException x) { Log.Error($"movie: {x.Message}"); }
        while (Receive(d))
        {
            if (_frame.BestEffortTimestamp != FFConst.NoPts) _frame.Pts = _frame.BestEffortTimestamp;
            output(i, _frame);
            _frame.Unref();
        }
    }

    public void Rewind()
    {
        long t = _seek + (_file.StartTime == FFConst.NoPts ? 0 : _file.StartTime);
        if (!_file.SeekFrame(-1, t, SeekFlags.Backward)) throw SharpFFException.InvalidArgument($"movie: could not seek to position {t}");
        foreach (var d in _decoders) d.Flush();
        _eof = false;
    }

    public void Dispose()
    {
        while (_early.TryDequeue(out var e)) e.Frame.Dispose();
        _frame.Dispose();
        _packet.Unref();
        foreach (var d in _decoders) d.Dispose();
        _file.Dispose();
    }

    private static Frame LoadImage(string file)
    {
        using var m = new MovieReader(new(file, null, "dv", 0, ""));
        Frame? r = null;
        while (r is null && m.Read((_, f) =>
        {
            if (r is null) (r = new()).MoveFrom(f);
        })) { }
        return r ?? throw SharpFFException.InvalidData($"no picture in {file}");
    }
}
