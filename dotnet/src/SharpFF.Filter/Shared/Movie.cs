// Port of libavfilter/src_movie.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <param name="Streams">Stream specifiers separated by '+'; "dv3" and "da3" are the best stream of a type, or stream 3.</param>
/// <param name="Seek">Start in microseconds.</param>
public sealed record MovieRequest(string File, string? Format, string Streams, long Seek, string FormatOptions);

public sealed record MovieStream(MediaType Type, Rational TimeBase, int Format)
{
    public int Width { get; init; }
    public int Height { get; init; }
    public int ColorSpace { get; init; }
    public int ColorRange { get; init; }
    public Rational FrameRate { get; init; }
    public int SampleRate { get; init; }
    public ChannelLayout Layout { get; init; }
}

/// <summary>Demuxes and decodes the chosen streams of a file.</summary>
public interface IMovieReader : IDisposable
{
    IReadOnlyList<MovieStream> Streams { get; }
    /// <summary>Handles one packet and passes on the frames it gives; false at the end, after the last frames.</summary>
    bool Read(Action<int, Frame> output);
    /// <summary>Goes back to where the reader started.</summary>
    void Rewind();
}

/// <summary>movie and amovie.</summary>
public sealed class MovieSource : SourceFilter
{
    private readonly MediaType _type;
    private IMovieReader? _reader;
    private int _loop;
    private long _threshold, _offset;
    private long[] _last = [], _limits = [];
    private bool _any;

    public MovieSource(MediaType t) => (InputTypes, OutputTypes, _type) = ([], [], t);

    protected internal override void Init()
    {
        string file = Options.Str("filename"), streams = Options.Str("streams"), format = Options.Str("format_name");
        if (file.Length == 0) throw SharpFFException.InvalidArgument("No filename provided!");
        if (streams.Length == 0) streams = $"d{(_type == MediaType.Audio ? 'a' : 'v')}{Options.I("stream_index")}";
        _loop = Options.I("loop");
        if (_loop != 1 && streams.Contains('+')) throw SharpFFException.NotSupported("Loop with several streams is currently unsupported");
        _threshold = Options.L("discontinuity");
        if (FilterGraph.MovieOpener is not { } open) throw SharpFFException.NotSupported("the application gives the movie filter no access to files");
        _reader = open(new(file, format.Length > 0 ? format : null, streams, (long)(Options.D("seek_point") * 1000000 + 0.5), Options.Str("format_opts")));
        OutputTypes = [.. _reader.Streams.Select(static s => s.Type)];
        _last = new long[OutputTypes.Length];
        Array.Fill(_last, FFConst.NoPts);
        _limits = [.. _reader.Streams.Select(s => MathUtil.RescaleQ(_threshold, Rational.TimeBaseQ, s.TimeBase))];
    }

    protected internal override void QueryFormats()
    {
        for (int i = 0; i < Outputs.Length; i++)
        {
            var (s, l) = (_reader!.Streams[i], Outputs[i]!.Out);
            l.Formats = ValueSet<int>.Of(s.Format);
            if (s.Type == MediaType.Video)
            {
                l.ColorSpaces = ValueSet<int>.Of(s.ColorSpace);
                l.ColorRanges = ValueSet<int>.Of(s.ColorRange);
                continue;
            }
            l.SampleRates = ValueSet<int>.Of(s.SampleRate);
            l.Layouts = ValueSet<ChannelLayout>.Of(s.Layout);
        }
    }

    protected internal override void ConfigureOutput(Link o)
    {
        var s = _reader!.Streams[o.SrcPad];
        o.TimeBase = s.TimeBase;
        if (s.Type == MediaType.Video) (o.Width, o.Height, o.Sar, o.FrameRate) = (s.Width, s.Height, new(1, 1), s.FrameRate);
    }

    protected override void Produce()
    {
        if (_reader!.Read(Deliver)) return;
        if (_loop != 1 && _any)
        {
            _any = false;
            _reader.Rewind();
            if (_loop > 1) _loop--;
            return;
        }
        for (int i = 0; i < Outputs.Length; i++) SendEof(i, _last[i] == FFConst.NoPts ? 0 : _last[i]);
    }

    private void Deliver(int i, Frame f)
    {
        _any = true;
        var tb = Outputs[i]!.TimeBase;
        if (f.Pts != FFConst.NoPts)
        {
            if (_offset != 0) f.Pts += MathUtil.RescaleQRnd(_offset, Rational.TimeBaseQ, tb, Rounding.Up);
            if (_limits[i] != 0 && _last[i] != FFConst.NoPts && f.Pts - _last[i] is var d && (d < 0 || d > _limits[i]))
            {
                _offset += MathUtil.RescaleQRnd(-d, tb, Rational.TimeBaseQ, Rounding.Up);
                f.Pts -= d;
            }
            _last[i] = f.Pts;
        }
        var o = Graph.NewFrame();
        o.MoveFrom(f);
        Send(i, o);
    }

    public override void Dispose() => _reader?.Dispose();
}
