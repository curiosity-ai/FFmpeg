namespace FFmpeg.Fluent.Filters;

/// <summary>A place on a picture.</summary>
public enum Corner
{
    /// <summary>Top left.</summary>
    TopLeft,
    /// <summary>Top right.</summary>
    TopRight,
    /// <summary>Bottom left.</summary>
    BottomLeft,
    /// <summary>Bottom right.</summary>
    BottomRight,
    /// <summary>In the middle.</summary>
    Center,
}

/// <summary>Pictures in a filter graph.</summary>
public sealed class VideoNode : FilterNode
{
    internal VideoNode(string source) : base(source) { }
    internal VideoNode(FilterCall call, int pad) : base(call, pad) { }
    internal override bool IsVideo => true;

    private VideoNode Next(string name, params ReadOnlySpan<(string, object?)> options) => new(MakeCall(name, [this], 1, options), 0);
    private VideoNode With(VideoNode other, string name, params ReadOnlySpan<(string, object?)> options)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(MakeCall(name, [this, other], 1, options), 0);
    }

    // ----- anything -----

    /// <summary>Any filter with one input and one output, by name.</summary>
    /// <param name="name">Such as "unsharp"; <see cref="Media.Filters"/> lists them.</param>
    /// <param name="options">Names and values. They need no escaping; a null is left out.</param>
    public VideoNode Filter(string name, params ReadOnlySpan<(string Name, object? Value)> options) => Next(name, options);

    /// <summary>Any filter with several video inputs and one output.</summary>
    /// <param name="name">Such as "blend".</param>
    /// <param name="others">The other inputs.</param>
    /// <param name="options">Names and values. They need no escaping; a null is left out.</param>
    public VideoNode Filter(string name, VideoNode[] others, params ReadOnlySpan<(string Name, object? Value)> options) => new(MakeCall(name, [this, .. others], 1, options), 0);

    /// <summary>A chain of filters in the syntax of FFmpeg, which is used as it is.</summary>
    /// <param name="text">Such as "yadif,scale=640:-2".</param>
    public VideoNode Raw(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        return new(new FilterCall(text, [], [this], 1, true), 0);
    }

    /// <summary>Uses the last filter only while an expression is not 0.</summary>
    /// <param name="expression">Such as "gte(t,5)".</param>
    public VideoNode When(string expression) => new(Timed(expression), PadIndex);
    /// <summary>Uses the last filter only between two times.</summary>
    /// <param name="start">First time.</param>
    /// <param name="end">Last time.</param>
    public VideoNode Between(TimeSpan start, TimeSpan end) => When(BetweenText(start, end));

    // ----- size -----

    /// <summary>Changes the size. -1 for one side keeps the aspect ratio; -2 also makes that side even, as most codecs need.</summary>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    /// <param name="algorithm">Such as "lanczos"; null for bicubic.</param>
    public VideoNode Scale(int width, int height, string? algorithm = null) => Next("scale", ("w", width), ("h", height), ("flags", algorithm));

    /// <summary>The largest even size inside a box with the same aspect ratio.</summary>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    public VideoNode ScaleToFit(int width, int height) => Next("scale", ("w", width), ("h", height), ("force_original_aspect_ratio", "decrease"), ("force_divisible_by", 2));

    /// <summary>Fits the picture into a box and fills the rest with a colour.</summary>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    /// <param name="color">A name or "#RRGGBB".</param>
    public VideoNode Letterbox(int width, int height, string color = "black") =>
        ScaleToFit(width, height).Next("pad", ("w", width), ("h", height), ("x", "(ow-iw)/2"), ("y", "(oh-ih)/2"), ("color", color)).PixelAspect(1);

    /// <summary>Cuts a part out.</summary>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    /// <param name="x">Left edge; null for the middle.</param>
    /// <param name="y">Top edge; null for the middle.</param>
    public VideoNode Crop(int width, int height, int? x = null, int? y = null) => Next("crop", ("w", width), ("h", height), ("x", x), ("y", y));

    /// <summary>Adds a border.</summary>
    /// <param name="left">In pixels.</param>
    /// <param name="top">In pixels.</param>
    /// <param name="right">In pixels.</param>
    /// <param name="bottom">In pixels.</param>
    /// <param name="color">A name or "#RRGGBB".</param>
    public VideoNode Pad(int left, int top, int right, int bottom, string color = "black") =>
        Next("pad", ("w", $"iw+{Text.Of(left + right)}"), ("h", $"ih+{Text.Of(top + bottom)}"), ("x", left), ("y", top), ("color", color));

    /// <summary>Shape of the pixels; 1 for squares.</summary>
    /// <param name="ratio">Width by height.</param>
    public VideoNode PixelAspect(double ratio) => Next("setsar", ("sar", ratio));

    // ----- orientation -----

    /// <summary>Mirrors left and right.</summary>
    public VideoNode FlipHorizontal() => Next("hflip");
    /// <summary>Mirrors top and bottom.</summary>
    public VideoNode FlipVertical() => Next("vflip");
    /// <summary>Turns a quarter to the right.</summary>
    public VideoNode RotateRight() => Next("transpose", ("dir", "clock"));
    /// <summary>Turns a quarter to the left.</summary>
    public VideoNode RotateLeft() => Next("transpose", ("dir", "cclock"));
    /// <summary>Turns by any angle; the size stays.</summary>
    /// <param name="degrees">Positive: to the right.</param>
    /// <param name="fill">Colour of the corners.</param>
    public VideoNode Rotate(double degrees, string fill = "black") => Next("rotate", ("a", $"{Text.Of(degrees)}*PI/180"), ("c", fill));

    // ----- time -----

    /// <summary>Constant frame rate.</summary>
    /// <param name="fps">Pictures per second.</param>
    public VideoNode FrameRate(double fps) => Next("fps", ("fps", fps));
    /// <summary>Plays faster or slower. Set <see cref="FrameRate"/> after it to drop or repeat pictures.</summary>
    /// <param name="factor">2 for twice as fast.</param>
    public VideoNode Speed(double factor) => Next("setpts", ("expr", $"PTS/{Text.Of(factor)}"));
    /// <summary>Keeps a part; its time starts at 0.</summary>
    /// <param name="start">First time.</param>
    /// <param name="end">Null for the rest.</param>
    public VideoNode Trim(TimeSpan start, TimeSpan? end = null) => Next("trim", ("start", start), ("end", end)).Next("setpts", ("expr", "PTS-STARTPTS"));
    /// <summary>Plays backwards. All pictures are held in memory.</summary>
    public VideoNode Reverse() => Next("reverse");
    /// <summary>Holds the last picture.</summary>
    /// <param name="duration">How long.</param>
    public VideoNode HoldLast(TimeSpan duration) => Next("tpad", ("stop_mode", "clone"), ("stop_duration", duration));
    /// <summary>Keeps the pictures for which an expression is not 0.</summary>
    /// <param name="expression">Such as "eq(pict_type,I)" for key pictures.</param>
    public VideoNode Select(string expression) => Next("select", ("expr", expression));
    /// <summary>Keeps one of several pictures, starting with the first.</summary>
    /// <param name="count">10 for every tenth.</param>
    public VideoNode Every(int count) => Next("framestep", ("step", count));
    /// <summary>From black.</summary>
    /// <param name="duration">How long.</param>
    /// <param name="start">When; null for the start.</param>
    public VideoNode FadeIn(TimeSpan duration, TimeSpan? start = null) => Next("fade", ("t", "in"), ("st", start), ("d", duration));
    /// <summary>To black.</summary>
    /// <param name="start">When.</param>
    /// <param name="duration">How long.</param>
    public VideoNode FadeOut(TimeSpan start, TimeSpan duration) => Next("fade", ("t", "out"), ("st", start), ("d", duration));

    // ----- look -----

    /// <summary>Converts the pixels.</summary>
    /// <param name="pixelFormat">Such as "yuv420p".</param>
    public VideoNode Format(string pixelFormat) => Next("format", ("pix_fmts", pixelFormat));
    /// <summary>Brightness, contrast, saturation and gamma. Needs the package FFmpeg.Filter.Gpl.</summary>
    /// <param name="brightness">-1 to 1; 0 changes nothing.</param>
    /// <param name="contrast">1 changes nothing.</param>
    /// <param name="saturation">0 to 3; 1 changes nothing.</param>
    /// <param name="gamma">0.1 to 10; 1 changes nothing.</param>
    public VideoNode Adjust(double brightness = 0, double contrast = 1, double saturation = 1, double gamma = 1) =>
        Next("eq", ("brightness", brightness), ("contrast", contrast), ("saturation", saturation), ("gamma", gamma));
    /// <summary>Removes the colour.</summary>
    public VideoNode Grayscale() => Next("hue", ("s", 0));
    /// <summary>Applies a 3D lookup table.</summary>
    /// <param name="path">A .cube or another file with a table.</param>
    public VideoNode Lut(string path) => Next("lut3d", ("file", path));
    /// <summary>Gaussian blur.</summary>
    /// <param name="sigma">Strength.</param>
    public VideoNode Blur(double sigma = 2) => Next("gblur", ("sigma", sigma));
    /// <summary>Sharpens the brightness.</summary>
    /// <param name="amount">0 to 5.</param>
    public VideoNode Sharpen(double amount = 1) => Next("unsharp", ("la", amount));
    /// <summary>Removes noise. Needs the package FFmpeg.Filter.Gpl.</summary>
    /// <param name="strength">For the brightness; the others follow.</param>
    public VideoNode Denoise(double strength = 4) => Next("hqdn3d", ("luma_spatial", strength));
    /// <summary>Makes full pictures of interlaced ones.</summary>
    /// <param name="doubleRate">One picture for each field.</param>
    public VideoNode Deinterlace(bool doubleRate = false) => Next("bwdif", ("mode", doubleRate ? "send_field" : "send_frame"));
    /// <summary>Draws a rectangle.</summary>
    /// <param name="x">Left edge.</param>
    /// <param name="y">Top edge.</param>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    /// <param name="color">A name or "#RRGGBB", with "@0.5" for half transparent.</param>
    /// <param name="thickness">Of the lines; null fills it.</param>
    public VideoNode Box(int x, int y, int width, int height, string color, int? thickness = null) =>
        Next("drawbox", ("x", x), ("y", y), ("w", width), ("h", height), ("color", color), ("t", thickness is { } t ? t : "fill"));
    /// <summary>Makes a colour transparent.</summary>
    /// <param name="color">A name or "#RRGGBB".</param>
    /// <param name="similarity">0.01 to 1: how close a colour must be.</param>
    /// <param name="blend">0 to 1: softness of the edge.</param>
    public VideoNode ChromaKey(string color, double similarity = 0.1, double blend = 0) => Next("chromakey", ("color", color), ("similarity", similarity), ("blend", blend));
    /// <summary>Changes the opacity.</summary>
    /// <param name="alpha">0 to 1.</param>
    public VideoNode Opacity(double alpha) => Format("rgba").Next("colorchannelmixer", ("aa", alpha));

    // ----- several pictures -----

    /// <summary>Puts other pictures on top.</summary>
    /// <param name="top">What is put on top.</param>
    /// <param name="x">Left edge as an expression: W and H are the size of this picture, w and h that of the one on top.</param>
    /// <param name="y">Top edge as an expression.</param>
    /// <param name="shortest">Ends with the shorter of the two.</param>
    public VideoNode Overlay(VideoNode top, string x = "0", string y = "0", bool shortest = false) =>
        With(top, "overlay", ("x", x), ("y", y), ("shortest", shortest ? 1 : null));

    /// <summary>Puts other pictures into a corner or the middle.</summary>
    /// <param name="top">What is put on top.</param>
    /// <param name="corner">Where.</param>
    /// <param name="margin">Distance to the edges in pixels.</param>
    public VideoNode Overlay(VideoNode top, Corner corner, int margin = 0)
    {
        string m = Text.Of(margin), right = $"W-w-{m}", bottom = $"H-h-{m}";
        return corner switch
        {
            Corner.TopLeft => Overlay(top, m, m), Corner.TopRight => Overlay(top, right, m), Corner.BottomLeft => Overlay(top, m, bottom),
            Corner.BottomRight => Overlay(top, right, bottom), _ => Overlay(top, "(W-w)/2", "(H-h)/2"),
        };
    }

    /// <summary>Puts pictures of the same height side by side.</summary>
    /// <param name="right">What is right of this one.</param>
    public VideoNode Beside(params VideoNode[] right) => Filter("hstack", right, ("inputs", right.Length + 1));
    /// <summary>Puts pictures of the same width below each other.</summary>
    /// <param name="below">What is below this one.</param>
    public VideoNode Above(params VideoNode[] below) => Filter("vstack", below, ("inputs", below.Length + 1));
    /// <summary>Fades into another video of the same size and frame rate.</summary>
    /// <param name="next">What follows.</param>
    /// <param name="start">When the change starts in this video.</param>
    /// <param name="duration">How long it takes.</param>
    /// <param name="transition">Such as "fade", "wipeleft" or "circleopen".</param>
    public VideoNode CrossFade(VideoNode next, TimeSpan start, TimeSpan duration, string transition = "fade") =>
        With(next, "xfade", ("transition", transition), ("duration", duration), ("offset", start));
    /// <summary>Joins videos of the same size one after the other.</summary>
    /// <param name="next">What follows.</param>
    public VideoNode Then(params VideoNode[] next) => Filter("concat", next, ("n", next.Length + 1), ("v", 1), ("a", 0));
    /// <summary>Puts several pictures of the video on one.</summary>
    /// <param name="columns">Pictures side by side.</param>
    /// <param name="rows">Pictures below each other.</param>
    /// <param name="padding">Space between them in pixels.</param>
    public VideoNode Tile(int columns, int rows, int padding = 0) => Next("tile", ("layout", $"{Text.Of(columns)}x{Text.Of(rows)}"), ("padding", padding));
    /// <summary>Reduces the colours to a palette made for this video, as GIF needs it.</summary>
    /// <param name="colors">2 to 256.</param>
    public VideoNode OptimalPalette(int colors = 256) => With(Next("palettegen", ("max_colors", colors)), "paletteuse");
}
