// Port of the graph handling of fftools/ffmpeg_filter.c for simple (one input, one output) graphs (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Filter;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>A user filter chain between decoder and encoder, rebuilt when the input parameters change.</summary>
internal sealed class FilterChain : IDisposable
{
    private readonly string _description, _scale, _resample;
    private int[]? _formats, _rates;
    private readonly bool _autoScale, _reinit;
    private int[]? _ranges, _spaces, _locations;
    private ChannelLayout[]? _layouts;
    private readonly Rational _frameRate;
    private int _width, _height;
    private FilterGraph _graph = null!;
    private BufferSource _in = null!;
    private BufferSink _out = null!;

    /// <summary>Output properties.</summary>
    public Link Link => _out.Link;
    public bool IsMetadataOnly => _graph.IsMetadataOnly;
    public Rational TimeBase { get; private set; }
    /// <summary>Time base of the encoder: output frames are converted to it. 0/1 keeps the filter time base.</summary>
    public Rational OutputTimeBase = new(0, 1);
    /// <summary>End of the last input frame.</summary>
    public long InputEnd = FFConst.NoPts;

    private FilterChain(string description, Frame first, Rational timeBase, Rational frameRate, int width, int height, int[]? formats, int[]? rates, ChannelLayout[]? layouts, EncoderInfo enc, CodecOptions options, bool reinit)
    {
        (_description, TimeBase, _frameRate, _width, _height, _formats, _rates, _layouts) = (description, timeBase, frameRate, width, height, formats, rates, layouts);
        _ranges = enc.ColorRanges is { } r ? [.. r.Select(static x => (int)x)] : null;
        _locations = enc.ChromaLocations;
        _scale = "flags=" + (options.TryGetValue("sws_flags", out var f) ? f : "bicubic");
        if (options.TryGetValue("sws_dither", out var d)) _scale += ":sws_dither=" + d;
        _resample = string.Join(':', options.Where(static o => SwResampleOption(o.Key)).Select(static o => $"{o.Key}={o.Value}"));
        (_autoScale, _reinit) = (options.GetInt("autoscale", 1) != 0, reinit);
        Build(first);
    }

    private static bool SwResampleOption(string name) => name != "flags" && FilterRegistry.IsOption("aresample", name);

    public static FilterChain CreateVideo(ToolOptions o, EncoderInfo enc, Frame f, MediaStream st)
    {
        var (w, h) = o.OutputOptions.TryGetValue("s", out var size) ? ParseUtils.VideoSize(size) : (0, 0);
        int[]? formats = o.PixelFormat != PixelFormat.None ? [(int)o.PixelFormat] : enc.PixelFormats is { Length: > 0 } p ? [.. p.Select(static x => (int)x)] : null;
        if (o.PixelFormat != PixelFormat.None && enc.PixelFormats is { Length: > 0 } a && !a.Contains(o.PixelFormat))
            throw FFmpegException.InvalidArgument($"Specified pixel format {PixelFormats.GetName(o.PixelFormat)} is not supported by the {enc.Name} encoder.");
        return new(o.VideoFilter ?? "null", f, st.TimeBase, GuessFrameRate(st), w, h, formats, null, null, enc, o.OutputOptions, o.InputOptions.GetInt("reinit_filter", 1) != 0);
    }

    public static FilterChain CreateAudio(ToolOptions o, EncoderInfo enc, Frame f)
    {
        int[]? formats = o.SampleFormat != SampleFormat.None ? [(int)o.SampleFormat] : enc.SampleFormats is { Length: > 0 } s ? [.. s.Select(static x => (int)x)] : null;
        int[]? rates = o.SampleRate > 0 ? [o.SampleRate] : enc.SampleRates is { Length: > 0 } r ? r : null;
        ChannelLayout[]? layouts = o.ChannelLayout is { } cl ? [ChannelLayout.TryParse(cl, out var l) ? l : throw FFmpegException.InvalidArgument($"invalid channel layout '{cl}'")] :
            o.Channels > 0 ? [enc.ChannelLayouts is { } a && Array.FindIndex(a, x => x.Channels == o.Channels) is >= 0 and var i ? a[i] : ChannelLayout.Default(o.Channels)] : enc.ChannelLayouts is { Length: > 0 } e ? e : null;
        return new(o.AudioFilter!, f, new(1, f.SampleRate), new(0, 0), 0, 0, formats, rates, layouts, enc, o.OutputOptions, o.InputOptions.GetInt("reinit_filter", 1) != 0);
    }

    /// <summary>av_guess_frame_rate without the decoder's opinion.</summary>
    private static Rational GuessFrameRate(MediaStream st)
    {
        var (fr, avg) = (st.RealFrameRate, st.AvgFrameRate);
        if (avg is { Num: > 0, Den: > 0 } && (fr.Num <= 0 || fr.Den <= 0 || avg.ToDouble() < 70 && fr.ToDouble() > 210)) return avg;
        return fr;
    }

    private void Build(Frame f)
    {
        _graph?.Dispose();
        var g = _graph = new FilterGraph { ScaleOptions = _scale, ResampleOptions = _resample };
        g.Parse(_description);
        if (g.OpenInputs.Count != 1 || g.OpenOutputs.Count != 1)
            throw FFmpegException.InvalidArgument($"Simple filtergraph '{_description}' was expected to have exactly 1 input and 1 output. However, it had {g.OpenInputs.Count} input(s) and {g.OpenOutputs.Count} output(s).");
        var (dst, pad, _) = g.OpenInputs[0];
        _in = g.AddInput(new(f, TimeBase, _frameRate), dst, pad);
        var (src, outPad, _) = g.OpenOutputs[0];
        if (f.IsVideo && (_width | _height) != 0)
        {
            var s = g.Create("scale", $"{_width}:{_height}", "scaler_out");
            FilterGraph.Connect(src, outPad, s, 0);
            (src, outPad) = (s, 0);
        }
        _out = g.AddOutput(src, outPad);
        (_out.Formats, _out.SampleRates, _out.Layouts) = (_formats, _rates, _layouts);
        (_out.ColorRanges, _out.ColorSpaces, _out.ChromaLocations) = (_ranges, _spaces, _locations);
        g.Configure();
        if (!f.IsVideo)
        {
            (_formats, _rates, _layouts) = ([(int)Link.SampleFormat], [Link.SampleRate], [Link.Layout]);
            return;
        }
        // configure_filtergraph: rebuilt graphs deliver what the first one did
        if (_autoScale) (_width, _height) = (Link.Width, Link.Height);
        _formats = [(int)Link.PixelFormat];
        if (Link.ColorRange != 0) _ranges = [(int)Link.ColorRange];
        if ((int)Link.ColorSpace != 2) _spaces = [(int)Link.ColorSpace]; // 2 = unspecified
        if ((int)Link.ChromaLocation != 0) _locations = [(int)Link.ChromaLocation];
    }

    public void Send(Frame f)
    {
        if (_reinit && !_in.Matches(f)) Build(f);
        _in.Push(f);
    }

    public void SendEof() => _in.Close(InputEnd);

    public bool TryReceive(Frame f)
    {
        if (!_out.Pull(f)) return false;
        var (tb, to) = (Link.TimeBase, OutputTimeBase);
        if (f.IsVideo && f.Duration == 0 && Link.FrameRate is { Num: > 0, Den: > 0 } fr) f.Duration = MathUtil.RescaleQ(1, fr.Invert(), tb);
        if (to.Num == 0 || to == tb) return true;
        if (f.Pts != FFConst.NoPts) f.Pts = MathUtil.RescaleQ(f.Pts, tb, to);
        f.Duration = f.IsVideo ? (long)Math.Round(f.Duration * tb.ToDouble() / to.ToDouble(), MidpointRounding.ToEven) : MathUtil.RescaleQ(f.Duration, tb, to);
        return true;
    }

    public void Dispose() => _graph.Dispose();
}
