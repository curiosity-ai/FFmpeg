using FFmpeg.Fluent.Filters;

namespace FFmpeg.Fluent;

/// <summary>Options for the streams of one kind in an output, or for one of them.</summary>
/// <typeparam name="TSelf">The type that the methods return.</typeparam>
public abstract class StreamOptions<TSelf> : OptionSet<TSelf> where TSelf : StreamOptions<TSelf>
{
    private readonly string _spec;

    private protected StreamOptions(StreamKind kind, int? index) => _spec = index is { } i ? $":{kind.Letter()}:{Text.Of(i)}" : ":" + kind.Letter();

    private protected override string Suffix => _spec;

    private protected TSelf Own(string name, object value) => Set(name + _spec, value);

    /// <summary>Takes the packets over without encoding them again.</summary>
    public TSelf Copy() => Own("c", "copy");

    /// <summary>Average bit rate.</summary>
    /// <param name="bitsPerSecond">Such as 2_000_000.</param>
    public TSelf Bitrate(long bitsPerSecond) => Own("b", bitsPerSecond);

    /// <summary>Constant quality instead of a bit rate.</summary>
    /// <param name="scale">Smaller is better; the range depends on the encoder (2 to 31 for MPEG-4 and JPEG).</param>
    public TSelf Quality(double scale) => Own("q", scale);

    /// <summary>Threads of the encoder.</summary>
    /// <param name="count">1 to encode on one thread.</param>
    public TSelf Threads(int count) => Own("threads", count);

    /// <summary>Four letter code of the codec in the container.</summary>
    /// <param name="fourCC">Such as "hvc1".</param>
    public TSelf Tag(string fourCC) => Own("tag", fourCC);

    /// <summary>A tag of the stream.</summary>
    /// <param name="key">Such as "title".</param>
    /// <param name="value">Empty to remove it.</param>
    public TSelf Metadata(string key, string value) => Set("metadata:s" + _spec, $"{key}={value}");

    /// <summary>Language of the stream.</summary>
    /// <param name="code">Three letters, such as "eng".</param>
    public TSelf Language(string code) => Metadata("language", code);

    /// <summary>What the stream is for.</summary>
    /// <param name="value">Such as "default", "forced" or "default+comment"; "0" for nothing special.</param>
    public TSelf Disposition(string value) => Own("disposition", value);

    /// <summary>Ends the streams after this many packets.</summary>
    /// <param name="count">Pictures of a video, packets of audio.</param>
    public TSelf Frames(long count) => Own("frames", count);

    /// <summary>Applies bitstream filters, such as "h264_mp4toannexb".</summary>
    /// <param name="filters">As in FFmpeg.</param>
    public TSelf BitstreamFilter(string filters) => Own("bsf", filters);
}

/// <summary>Options for the video in an output.</summary>
public sealed class VideoOptions : StreamOptions<VideoOptions>
{
    internal VideoOptions(int? index) : base(StreamKind.Video, index) { }

    /// <summary>The encoder. Without it the container chooses.</summary>
    /// <param name="codec">One of <see cref="VideoCodec"/> or the name of an encoder.</param>
    public VideoOptions Codec(VideoCodec codec) => Own("c", codec.Name);

    /// <summary>Highest bit rate and the buffer in which it is kept.</summary>
    /// <param name="bitsPerSecond">Such as 4_000_000.</param>
    /// <param name="bufferBits">Size of the decoder's buffer.</param>
    public VideoOptions MaxBitrate(long bitsPerSecond, long bufferBits) => Own("maxrate", bitsPerSecond).Own("bufsize", bufferBits);

    /// <summary>Size of the pictures, whatever the aspect ratio of the input is. See also <see cref="VideoNode.Scale"/>.</summary>
    /// <param name="width">In pixels.</param>
    /// <param name="height">In pixels.</param>
    public VideoOptions Size(int width, int height) => Own("s", $"{Text.Of(width)}x{Text.Of(height)}");

    /// <summary>Constant frame rate: pictures are repeated or dropped.</summary>
    /// <param name="fps">Pictures per second.</param>
    public VideoOptions FrameRate(double fps) => Own("r", fps);

    /// <summary>Constant frame rate as a fraction, such as 30000/1001.</summary>
    /// <param name="numerator">Pictures.</param>
    /// <param name="denominator">Seconds.</param>
    public VideoOptions FrameRate(int numerator, int denominator) => Own("r", $"{Text.Of(numerator)}/{Text.Of(denominator)}");

    /// <summary>Keeps the timestamps of the pictures, repeating none.</summary>
    public VideoOptions VariableFrameRate() => Own("fps_mode", "vfr");

    /// <summary>Pixel format, such as "yuv420p".</summary>
    /// <param name="name">As in FFmpeg.</param>
    public VideoOptions PixelFormat(string name) => Own("pix_fmt", name);

    /// <summary>Largest distance of two key frames.</summary>
    /// <param name="frames">In pictures.</param>
    public VideoOptions KeyFrameInterval(int frames) => Own("g", frames);

    /// <summary>Makes key frames at these times.</summary>
    /// <param name="times">In the output.</param>
    public VideoOptions KeyFramesAt(params ReadOnlySpan<TimeSpan> times)
    {
        var s = new string[times.Length];
        for (int i = 0; i < s.Length; i++) s[i] = Text.Of(times[i]);
        return Own("force_key_frames", string.Join(',', s));
    }

    /// <summary>B pictures in a row.</summary>
    /// <param name="count">0 for none.</param>
    public VideoOptions BFrames(int count) => Own("bf", count);

    /// <summary>Profile of the codec.</summary>
    /// <param name="name">Its number or name, such as "hq" for ProRes.</param>
    public VideoOptions Profile(string name) => Own("profile", name);

    /// <summary>Shape in which players show the pictures.</summary>
    /// <param name="width">Such as 16.</param>
    /// <param name="height">Such as 9.</param>
    public VideoOptions AspectRatio(int width, int height) => Own("aspect", $"{Text.Of(width)}:{Text.Of(height)}");

    /// <summary>Filters the pictures. Each call replaces the one before.</summary>
    /// <param name="filter">Gets the pictures of the input and returns what is encoded.</param>
    public VideoOptions Filter(Func<VideoNode, VideoNode> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return GraphText.Simple(filter(new VideoNode("in"))) is { } text ? Own("filter", text) : this;
    }
}

/// <summary>Options for the audio in an output.</summary>
public sealed class AudioOptions : StreamOptions<AudioOptions>
{
    internal AudioOptions(int? index) : base(StreamKind.Audio, index) { }

    /// <summary>The encoder. Without it the container chooses.</summary>
    /// <param name="codec">One of <see cref="AudioCodec"/> or the name of an encoder.</param>
    public AudioOptions Codec(AudioCodec codec) => Own("c", codec.Name);

    /// <summary>Samples per second.</summary>
    /// <param name="hertz">Such as 48000.</param>
    public AudioOptions SampleRate(int hertz) => Own("ar", hertz);

    /// <summary>Number of channels; others are mixed.</summary>
    /// <param name="count">2 for stereo.</param>
    public AudioOptions Channels(int count) => Own("ac", count);

    /// <summary>Arrangement of the channels.</summary>
    /// <param name="name">Such as "stereo" or "5.1".</param>
    public AudioOptions ChannelLayout(string name) => Own("ch_layout", name);

    /// <summary>Format of the samples that the encoder gets.</summary>
    /// <param name="name">Such as "s16" or "fltp".</param>
    public AudioOptions SampleFormat(string name) => Own("sample_fmt", name);

    /// <summary>Filters the sound. Each call replaces the one before.</summary>
    /// <param name="filter">Gets the sound of the input and returns what is encoded.</param>
    public AudioOptions Filter(Func<AudioNode, AudioNode> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return GraphText.Simple(filter(new AudioNode("in"))) is { } text ? Own("filter", text) : this;
    }
}

/// <summary>Options for the subtitles in an output.</summary>
public sealed class SubtitleOptions : StreamOptions<SubtitleOptions>
{
    internal SubtitleOptions(int? index) : base(StreamKind.Subtitle, index) { }

    /// <summary>The encoder. Without it the container chooses.</summary>
    /// <param name="codec">One of <see cref="SubtitleCodec"/> or the name of an encoder.</param>
    public SubtitleOptions Codec(SubtitleCodec codec) => Own("c", codec.Name);
}
