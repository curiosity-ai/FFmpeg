namespace FFmpeg.Fluent.Filters;

/// <summary>Sound in a filter graph.</summary>
public sealed class AudioNode : FilterNode
{
    internal AudioNode(string source) : base(source) { }
    internal AudioNode(FilterCall call, int pad) : base(call, pad) { }
    internal override bool IsVideo => false;

    private AudioNode Next(string name, params ReadOnlySpan<(string, object?)> options) => new(MakeCall(name, [this], 1, options), 0);

    /// <summary>Any filter with one input and one output, by name.</summary>
    /// <param name="name">Such as "aecho"; <see cref="Media.Filters"/> lists them.</param>
    /// <param name="options">Names and values. They need no escaping; a null is left out.</param>
    public AudioNode Filter(string name, params ReadOnlySpan<(string Name, object? Value)> options) => Next(name, options);

    /// <summary>Any filter with several audio inputs and one output.</summary>
    /// <param name="name">Such as "amerge".</param>
    /// <param name="others">The other inputs.</param>
    /// <param name="options">Names and values. They need no escaping; a null is left out.</param>
    public AudioNode Filter(string name, AudioNode[] others, params ReadOnlySpan<(string Name, object? Value)> options) => new(MakeCall(name, [this, .. others], 1, options), 0);

    /// <summary>A chain of filters in the syntax of FFmpeg, which is used as it is.</summary>
    /// <param name="text">Such as "highpass=f=200,volume=2".</param>
    public AudioNode Raw(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        return new(new FilterCall(text, [], [this], 1, true), 0);
    }

    /// <summary>Uses the last filter only while an expression is not 0.</summary>
    /// <param name="expression">Such as "gte(t,5)".</param>
    public AudioNode When(string expression) => new(Timed(expression), PadIndex);
    /// <summary>Uses the last filter only between two times.</summary>
    /// <param name="start">First time.</param>
    /// <param name="end">Last time.</param>
    public AudioNode Between(TimeSpan start, TimeSpan end) => When(BetweenText(start, end));

    // ----- loudness -----

    /// <summary>Changes the volume.</summary>
    /// <param name="factor">2 for twice the amplitude.</param>
    public AudioNode Volume(double factor) => Next("volume", ("volume", factor));
    /// <summary>Changes the volume in decibels.</summary>
    /// <param name="decibels">Negative: quieter.</param>
    public AudioNode Gain(double decibels) => Next("volume", ("volume", Text.Of(decibels) + "dB"));
    /// <summary>Brings the loudness to a target (EBU R 128, one pass). The result has 192 kHz; set the sample rate of the output.</summary>
    /// <param name="lufs">Integrated loudness.</param>
    /// <param name="truePeak">Highest peak in dBTP.</param>
    /// <param name="range">Loudness range in LU.</param>
    public AudioNode NormalizeLoudness(double lufs = -16, double truePeak = -1.5, double range = 11) => Next("loudnorm", ("I", lufs), ("TP", truePeak), ("LRA", range));
    /// <summary>From silence.</summary>
    /// <param name="duration">How long.</param>
    /// <param name="start">When; null for the start.</param>
    public AudioNode FadeIn(TimeSpan duration, TimeSpan? start = null) => Next("afade", ("t", "in"), ("st", start), ("d", duration));
    /// <summary>To silence.</summary>
    /// <param name="start">When.</param>
    /// <param name="duration">How long.</param>
    public AudioNode FadeOut(TimeSpan start, TimeSpan duration) => Next("afade", ("t", "out"), ("st", start), ("d", duration));
    /// <summary>Makes loud parts quieter.</summary>
    /// <param name="threshold">Amplitude from which it works, 0 to 1.</param>
    /// <param name="ratio">1 to 20.</param>
    public AudioNode Compress(double threshold = 0.125, double ratio = 2) => Next("acompressor", ("threshold", threshold), ("ratio", ratio));
    /// <summary>Lets no peak pass.</summary>
    /// <param name="limit">Highest amplitude, 0.0625 to 1.</param>
    public AudioNode Limit(double limit = 1) => Next("alimiter", ("limit", limit));

    // ----- sound -----

    /// <summary>Weakens what is below a frequency.</summary>
    /// <param name="frequency">In hertz.</param>
    public AudioNode HighPass(double frequency) => Next("highpass", ("f", frequency));
    /// <summary>Weakens what is above a frequency.</summary>
    /// <param name="frequency">In hertz.</param>
    public AudioNode LowPass(double frequency) => Next("lowpass", ("f", frequency));
    /// <summary>Raises or lowers the bass.</summary>
    /// <param name="decibels">Negative: less.</param>
    public AudioNode Bass(double decibels) => Next("bass", ("g", decibels));
    /// <summary>Raises or lowers the treble.</summary>
    /// <param name="decibels">Negative: less.</param>
    public AudioNode Treble(double decibels) => Next("treble", ("g", decibels));
    /// <summary>Raises or lowers the range around a frequency.</summary>
    /// <param name="frequency">In hertz.</param>
    /// <param name="decibels">Negative: less.</param>
    /// <param name="octaves">Width.</param>
    public AudioNode Equalize(double frequency, double decibels, double octaves = 1) => Next("equalizer", ("f", frequency), ("t", "o"), ("w", octaves), ("g", decibels));
    /// <summary>Removes noise.</summary>
    /// <param name="decibels">0.01 to 97.</param>
    public AudioNode Denoise(double decibels = 12) => Next("afftdn", ("nr", decibels));

    // ----- time -----

    /// <summary>Plays faster or slower with the same pitch.</summary>
    /// <param name="factor">0.5 to 100.</param>
    public AudioNode Speed(double factor) => Next("atempo", ("tempo", factor));
    /// <summary>Keeps a part; its time starts at 0.</summary>
    /// <param name="start">First time.</param>
    /// <param name="end">Null for the rest.</param>
    public AudioNode Trim(TimeSpan start, TimeSpan? end = null) => Next("atrim", ("start", start), ("end", end)).Next("asetpts", ("expr", "PTS-STARTPTS"));
    /// <summary>Plays backwards. All of it is held in memory.</summary>
    public AudioNode Reverse() => Next("areverse");
    /// <summary>Starts later, with silence before it.</summary>
    /// <param name="duration">How much.</param>
    public AudioNode Delay(TimeSpan duration) => Next("adelay", ("delays", Text.Of(duration.TotalMilliseconds)), ("all", 1));
    /// <summary>Drops silence at the start.</summary>
    /// <param name="thresholdDecibels">What counts as silence.</param>
    public AudioNode TrimSilence(double thresholdDecibels = -50) => Next("silenceremove", ("start_periods", 1), ("start_threshold", Text.Of(thresholdDecibels) + "dB"));

    // ----- format -----

    /// <summary>Changes the sample rate.</summary>
    /// <param name="hertz">Such as 48000.</param>
    public AudioNode Resample(int hertz) => Next("aresample", ("sample_rate", hertz));
    /// <summary>Mixes the channels to another arrangement.</summary>
    /// <param name="layout">Such as "mono" or "stereo".</param>
    public AudioNode Channels(string layout) => Next("aformat", ("channel_layouts", layout));
    /// <summary>Mixes the channels as described.</summary>
    /// <param name="description">Such as "stereo|c0=c1|c1=c0".</param>
    public AudioNode Pan(string description) => Next("pan", ("args", description));

    // ----- several sounds -----

    /// <summary>Plays several sounds at the same time.</summary>
    /// <param name="others">What is added.</param>
    /// <param name="duration">"longest", "shortest" or "first".</param>
    /// <param name="normalize">Makes all of them quieter, so that the sum is not too loud.</param>
    public AudioNode Mix(AudioNode[] others, string duration = "longest", bool normalize = true) =>
        Filter("amix", others, ("inputs", others.Length + 1), ("duration", duration), ("normalize", normalize ? null : 0));
    /// <summary>Plays another sound at the same time.</summary>
    /// <param name="other">What is added.</param>
    public AudioNode Mix(AudioNode other) => Mix([other]);
    /// <summary>Fades into another sound.</summary>
    /// <param name="next">What follows.</param>
    /// <param name="duration">How long both are heard.</param>
    public AudioNode CrossFade(AudioNode next, TimeSpan duration) => Filter("acrossfade", [next], ("d", duration));
    /// <summary>Joins sounds of the same format one after the other.</summary>
    /// <param name="next">What follows.</param>
    public AudioNode Then(params AudioNode[] next) => Filter("concat", next, ("n", next.Length + 1), ("v", 0), ("a", 1));
}
