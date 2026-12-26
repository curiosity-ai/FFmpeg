using System.Text;
using FFmpeg.Fluent.Filters;

namespace FFmpeg.Fluent;

public static partial class Media
{
    /// <summary>Changes the container. Nothing is encoded, so it is fast and loses nothing.</summary>
    /// <param name="input">The file.</param>
    /// <param name="output">The new file.</param>
    public static MediaJob Remux(string input, string output) => From(input).To(output, static o => o.Map(0).CopyStreams());

    /// <summary>Cuts a part out.</summary>
    /// <param name="input">The file.</param>
    /// <param name="output">The new file.</param>
    /// <param name="start">Where the part starts.</param>
    /// <param name="duration">How long it is.</param>
    /// <param name="exact">True: encodes again and starts exactly there. False: copies the packets from the key picture before it.</param>
    public static MediaJob Trim(string input, string output, TimeSpan start, TimeSpan duration, bool exact = false) =>
        From(input, i => i.Seek(start).Take(duration)).To(output, o => { if (!exact) o.CopyStreams(); });

    /// <summary>Writes the sound to a file of its own.</summary>
    /// <param name="input">The file.</param>
    /// <param name="output">The new file; its extension decides the format.</param>
    /// <param name="codec">Null for the one that fits the file; <see cref="AudioCodec.Copy"/> loses nothing.</param>
    public static MediaJob ExtractAudio(string input, string output, AudioCodec? codec = null) =>
        From(input).To(output, o =>
        {
            o.NoVideo().NoSubtitles();
            if (codec is { } c) o.Audio(a => a.Codec(c));
        });

    /// <summary>Copies everything but the sound.</summary>
    /// <param name="input">The file.</param>
    /// <param name="output">The new file.</param>
    public static MediaJob RemoveAudio(string input, string output) => From(input).To(output, static o => o.Map(0).Exclude(0, StreamKind.Audio).CopyStreams());

    /// <summary>Puts another sound track to a video, which is copied.</summary>
    /// <param name="video">The file with the pictures.</param>
    /// <param name="audio">The file with the sound.</param>
    /// <param name="output">The new file.</param>
    public static MediaJob ReplaceAudio(string video, string audio, string output) =>
        From(video).And(audio).To(output, static o => o.Map(0, StreamKind.Video).Map(1, StreamKind.Audio).Video(static v => v.Copy()).Shortest());

    /// <summary>Writes one picture to an image file.</summary>
    /// <param name="input">The video.</param>
    /// <param name="output">Such as "poster.png" or "poster.jpg".</param>
    /// <param name="time">Which picture.</param>
    /// <param name="width">In pixels; null for the size of the video. The height follows.</param>
    public static MediaJob Snapshot(string input, string output, TimeSpan time, int? width = null) =>
        From(input, i => i.Seek(time)).To(output, o => o.NoAudio().Option("update", 1).Video(v =>
        {
            v.Frames(1);
            if (width is { } w) v.Filter(f => f.Scale(w, -1));
        }));

    /// <summary>Makes an animated GIF with a palette of its own.</summary>
    /// <param name="input">The video.</param>
    /// <param name="output">The new file.</param>
    /// <param name="start">Where the part starts.</param>
    /// <param name="duration">How long it is.</param>
    /// <param name="width">In pixels. The height follows.</param>
    /// <param name="frameRate">Pictures per second.</param>
    public static MediaJob Gif(string input, string output, TimeSpan start, TimeSpan duration, int width = 480, double frameRate = 12) =>
        From(input, i => i.Seek(start).Take(duration)).To(output, o => o.NoAudio().Video(v => v.Filter(f => f.FrameRate(frameRate).Scale(width, -1, "lanczos").OptimalPalette())));

    /// <summary>Puts an image on a video.</summary>
    /// <param name="input">The video.</param>
    /// <param name="image">The image; it may be transparent.</param>
    /// <param name="output">The new file.</param>
    /// <param name="corner">Where.</param>
    /// <param name="margin">Distance to the edges in pixels.</param>
    /// <param name="opacity">0 to 1.</param>
    public static MediaJob Watermark(string input, string image, string output, Corner corner = Corner.BottomRight, int margin = 16, double opacity = 1) =>
        From(input).And(image).Graph(g => g.Video(0).Overlay(opacity < 1 ? g.Video(1).Opacity(opacity) : g.Video(1), corner, margin))
            .To(output, static o => o.Map(0, StreamKind.Audio, optional: true));

    /// <summary>Adds subtitles as a stream that the viewer can switch on.</summary>
    /// <param name="input">The video.</param>
    /// <param name="subtitles">Such as "movie.srt".</param>
    /// <param name="output">The new file.</param>
    /// <param name="language">Three letters, such as "eng".</param>
    /// <param name="codec">Null for the one that fits the container.</param>
    public static MediaJob AddSubtitles(string input, string subtitles, string output, string? language = null, SubtitleCodec? codec = null) =>
        From(input).And(subtitles).To(output, o => o.Map(0, StreamKind.Video).Map(0, StreamKind.Audio, optional: true).Map(1, StreamKind.Subtitle)
            .Video(static v => v.Copy()).Audio(static a => a.Copy()).Subtitles(s =>
            {
                if ((codec ?? DefaultSubtitles(output)) is { } c) s.Codec(c);
                if (language is not null) s.Language(language);
            }));

    private static SubtitleCodec? DefaultSubtitles(string output) => Path.GetExtension(output).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" ? SubtitleCodec.MovText : (SubtitleCodec?)null;

    /// <summary>Joins files with the same codecs and sizes without encoding them again.</summary>
    /// <param name="output">The new file.</param>
    /// <param name="inputs">The parts.</param>
    public static MediaJob Join(string output, params string[] inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Length == 0) throw new ArgumentException("There is nothing to join.", nameof(inputs));
        var list = new StringBuilder("ffconcat version 1.0\n");
        foreach (var i in inputs) list.Append("file '").Append(Path.GetFullPath(i).Replace("'", "'\\''")).Append("'\n");
        return From(new MemoryStream(Encoding.UTF8.GetBytes(list.ToString())), static o => o.Format("concat").Option("safe", 0)).To(output, static o => o.CopyStreams());
    }

    /// <summary>
    /// Joins any files: they are encoded again and brought to the size and rates of the first. Parts without sound get silence.
    /// This reads the headers of the files at once.
    /// </summary>
    /// <param name="output">The new file.</param>
    /// <param name="inputs">The parts; each needs a video.</param>
    public static MediaJob Concat(string output, params string[] inputs) => Concat(output, inputs, (Action<OutputOptions>?)null);

    /// <summary>Joins any files, with options for the output.</summary>
    /// <param name="output">The new file.</param>
    /// <param name="inputs">The parts; each needs a video.</param>
    /// <param name="configure">Sets options.</param>
    public static MediaJob Concat(string output, string[] inputs, Action<OutputOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Length == 0) throw new ArgumentException("There is nothing to join.", nameof(inputs));
        var info = Array.ConvertAll(inputs, static f => Probe(f));
        for (int i = 0; i < info.Length; i++) if (info[i].Video is null) throw new ArgumentException($"{inputs[i]} has no video.", nameof(inputs));
        var first = info[0].Video!;
        bool turned = first.Rotation is 90 or 270;
        int width = (turned ? first.Height : first.Width) & ~1, height = (turned ? first.Width : first.Height) & ~1;
        double rate = first.FrameRate > 0 ? first.FrameRate : 25;
        int sampleRate = Array.Find(info, static m => m.Audio is not null)?.Audio!.SampleRate ?? 0;
        var job = From(inputs[0]);
        foreach (var i in inputs.AsSpan(1)) job.And(i);
        return job.Graph(g =>
        {
            var video = new VideoNode[inputs.Length];
            var audio = new AudioNode[inputs.Length];
            for (int i = 0; i < inputs.Length; i++)
            {
                video[i] = g.Video(i).Letterbox(width, height).FrameRate(rate).Format("yuv420p");
                if (sampleRate == 0) continue;
                audio[i] = info[i].Audio is not null ? g.Audio(i).Resample(sampleRate).Channels("stereo")
                    : Sources.Silence(info[i].Duration ?? TimeSpan.Zero, sampleRate);
            }
            if (sampleRate == 0) g.Output(video.Length == 1 ? video[0] : video[0].Then(video[1..]), "v");
            else
            {
                var (v, a) = g.Concat([.. video.Zip(audio)]);
                g.Output(v, "v").Output(a, "a");
            }
        }).To(output, o =>
        {
            o.Map("v");
            if (sampleRate != 0) o.Map("a");
            configure?.Invoke(o);
        });
    }

    /// <summary>Makes a video of images, each shown for the same time.</summary>
    /// <param name="output">The new file.</param>
    /// <param name="each">How long each image is shown.</param>
    /// <param name="width">Of the video in pixels.</param>
    /// <param name="height">Of the video in pixels.</param>
    /// <param name="images">The images; they are fitted into the size.</param>
    public static MediaJob Slideshow(string output, TimeSpan each, int width, int height, params string[] images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Length == 0) throw new ArgumentException("There are no images.", nameof(images));
        var job = new MediaJob();
        foreach (var i in images) job.And(i, o => o.Still(each));
        return job.Graph(g =>
        {
            var v = new VideoNode[images.Length];
            for (int i = 0; i < v.Length; i++) v[i] = g.Video(i).Letterbox(width, height).Format("yuv420p");
            return v.Length == 1 ? v[0] : v[0].Then(v[1..]);
        }).To(output);
    }

    /// <summary>Puts pictures from all over a video on one image. This reads the header of the file at once.</summary>
    /// <param name="input">The video.</param>
    /// <param name="output">Such as "sheet.png".</param>
    /// <param name="columns">Pictures side by side.</param>
    /// <param name="rows">Pictures below each other.</param>
    /// <param name="width">Of one picture in pixels. The height follows.</param>
    public static MediaJob ThumbnailSheet(string input, string output, int columns = 5, int rows = 5, int width = 320)
    {
        double seconds = (Probe(input).Duration ?? throw new ArgumentException($"{input} does not say how long it is.", nameof(input))).TotalSeconds;
        return From(input).To(output, o => o.NoAudio().Option("update", 1).Video(v => v.Frames(1).Filter(f => f.FrameRate(columns * rows / seconds).Scale(width, -1).Tile(columns, rows))));
    }
}
