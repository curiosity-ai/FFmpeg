using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using SharpFF;
using SharpFF.Filters;

namespace SharpFF.Tests;

/// <summary>
/// The fluent API. A job knows its ffmpeg arguments, so what it writes is compared with what the C program writes for the same
/// arguments: that checks both the engine and that the API says what it means. C rounds differently with and without its SIMD code
/// when it scales and encodes, so the port has to agree with one of the two. Its encoders and filters run on one thread, because
/// slices change what some of them do.
/// </summary>
public sealed class FluentTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fluent").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Temp(string name) => Path.Combine(_dir, name);
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    private static string Clip => Reference.Media("fluent-clip.mkv", "-f lavfi -i testsrc2=s=320x180:r=25:d=2 -f lavfi -i sine=f=440:d=2:r=44100 -c:v ffv1 -pix_fmt yuv420p -c:a pcm_s16le -metadata title=Clip -metadata:s:a:0 language=eng");
    private static string Second => Reference.Media("fluent-second.mkv", "-f lavfi -i testsrc=s=320x180:r=25:d=1 -f lavfi -i sine=f=880:d=1:r=44100 -c:v ffv1 -pix_fmt yuv420p -c:a pcm_s16le");
    private static string Silent => Reference.Media("fluent-silent.mkv", "-f lavfi -i testsrc=s=200x200:r=10:d=1 -c:v ffv1 -pix_fmt yuv420p");
    private static string Logo => Reference.Media("fluent-logo.png", "-f lavfi -i testsrc2=s=64x32 -frames:v 1 -pix_fmt rgba");

    /// <summary>Runs the job and the C program with its arguments. The files must be the same byte for byte.</summary>
    private static void Same(Func<string, MediaJob> job, string port, params string[] files)
    {
        string c = port + "-c";
        Directory.CreateDirectory(port);
        Directory.CreateDirectory(c);
        job(port).Run();
        AssertOneOf(job(c), () =>
        {
            foreach (var f in files)
            {
                var expected = File.ReadAllBytes(Path.Combine(c, f));
                Assert.NotEmpty(expected);
                Assert.True(expected.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(port, f))), $"{f} differs: {string.Join(' ', job(c).ToArguments())}");
            }
        });
    }

    private static void AssertOneOf(MediaJob c, Action compare)
    {
        try
        {
            Reference.FFmpeg(["-y", "-filter_threads", "1", "-filter_complex_threads", "1", .. c.ToArguments()]);
            compare();
        }
        catch (Xunit.Sdk.XunitException)
        {
            Reference.FFmpeg(["-y", "-cpuflags", "0", "-filter_threads", "1", "-filter_complex_threads", "1", .. c.ToArguments()]);
            compare();
        }
    }

    /// <summary>One thread, and arithmetic that C does the same way with and without SIMD.</summary>
    private static void Exact(OutputOptions o) => o.Reproducible().Option("threads", 1).Option("sws_flags", "bicubic+accurate_rnd+bitexact");

    private void Same(string file, Func<string, MediaJob> job) => Same(d => job(Path.Combine(d, file)), Temp("out"), file);

    // ----- jobs -----

    [Fact]
    public void EncodesWithStreamOptions() => Same("a.mkv", f => Media.From(Clip, i => i.Seek(S(0.4)).Take(S(1.2)))
        .To(f, Exact).WithOutput(o => o.Metadata("title", "It's a \"title\"")
            .Video(v => v.Codec(VideoCodec.Mpeg4).Quality(4).KeyFrameInterval(10).BFrames(0).Filter(x => x.Scale(160, -2).FlipHorizontal()))
            .Audio(a => a.Codec(AudioCodec.Flac).SampleRate(22050).Channels(1).Language("deu"))));

    [Fact]
    public void WritesSeveralOutputs() => Same(d => Media.From(Clip)
        .To(Path.Combine(d, "small.avi"), o => o.Reproducible().Option("threads", 1).Option("sws_flags", "bicubic+accurate_rnd+bitexact").Video(v => v.Codec("mjpeg").Quality(5).Size(96, 64)).NoAudio())
        .To(Path.Combine(d, "sound.wav"), o => o.Reproducible().NoVideo().Take(S(0.5))), Temp("two"), "small.avi", "sound.wav");

    /// <summary>The options of a recipe can be read; -bitexact is added to compare the files.</summary>
    [Fact]
    public void Remuxes()
    {
        Assert.Equal(["-i", "a.mkv", "-map", "0", "-c", "copy", "b.mp4"], Media.Remux("a.mkv", "b.mp4").ToArguments());
        Same("a.nut", f => Media.From(Clip).To(f, o => o.Map(0).CopyStreams().Reproducible()));
    }

    [Fact]
    public void MapsStreams() => Same("a.mkv", f => Media.From(Clip).And(Second)
        .To(f, o => o.Reproducible().Map(0, StreamKind.Video, 0).Map(1, StreamKind.Audio).Map(0, StreamKind.Subtitle, optional: true).Video(v => v.Copy()).Audio(a => a.Codec(AudioCodec.Pcm24)).Shortest()));

    [Fact]
    public void GraphWithNamedOutputs() => Same(d => Media.From(Clip).And(Second).Graph(g =>
        {
            var v = g.Video(0).Overlay(g.Video(1).Scale(80, 46), Corner.BottomRight, 8);
            g.Output(v, "big").Output(v.Scale(64, 36), "small").Output(g.Audio(0).Mix(g.Audio(1)), "sound");
        })
        .To(Path.Combine(d, "big.mkv"), o => o.Reproducible().Map("big").Map("sound").Video(v => v.Codec(VideoCodec.Ffv1)).Audio(a => a.Codec(AudioCodec.Pcm16)))
        .To(Path.Combine(d, "small.mkv"), o => o.Reproducible().Map("small").Video(v => v.Codec(VideoCodec.Ffv1))), Temp("graph"), "big.mkv", "small.mkv");

    public static TheoryData<string> Recipes => ["trim.mkv", "trim-exact.mkv", "audio.wav", "mute.mkv", "replace.mkv", "shot.png", "clip.gif", "mark.mkv", "subs.mkv", "subs.mp4", "concat.mkv", "concat1.mkv", "show.avi", "sheet.png"];

    [Theory, MemberData(nameof(Recipes))]
    public void Recipe(string file)
    {
        string subs = Temp("it's.srt");
        File.WriteAllText(subs, "1\n00:00:00,100 --> 00:00:01,000\nHello\n\n2\n00:00:01,200 --> 00:00:01,900\n<i>World</i>\n");
        // Without loss, because that part of C agrees with itself. The encoders have their own tests.
        MediaJob Lossless(string f) => file is "audio.wav" or "mute.mkv" or "trim.mkv" or "subs.mkv" or "subs.mp4" || !file.EndsWith("v") && !file.EndsWith("i") ? Job(f)
            : file == "replace.mkv" ? Job(f).WithOutput(o => o.Audio(a => a.Codec(AudioCodec.Flac))) : Job(f).WithOutput(o => o.Video(v => v.Codec(VideoCodec.Ffv1)).Audio(a => a.Codec(AudioCodec.Flac)));
        MediaJob Job(string f) => file switch
        {
            "trim.mkv" => Media.Trim(Clip, f, S(0.5), S(1)), "trim-exact.mkv" => Media.Trim(Clip, f, S(0.5), S(1), exact: true),
            "audio.wav" => Media.ExtractAudio(Clip, f, AudioCodec.Pcm24), "mute.mkv" => Media.RemoveAudio(Clip, f), "replace.mkv" => Media.ReplaceAudio(Clip, Second, f),
            "shot.png" => Media.Snapshot(Clip, f, S(1), 160), "clip.gif" => Media.Gif(Clip, f, S(0.2), S(1), 120, 10), "mark.mkv" => Media.Watermark(Clip, Logo, f, opacity: 0.5),
            "subs.mkv" or "subs.mp4" => Media.AddSubtitles(Clip, subs, f, "eng"), "concat.mkv" => Media.Concat(f, Clip, Silent, Second),
            "concat1.mkv" => Media.Concat(f, [Silent, Silent], o => o.Video(v => v.Codec(VideoCodec.Ffv1))), "show.avi" => Media.Slideshow(f, S(0.4), 160, 120, Logo, Logo),
            _ => Media.ThumbnailSheet(Clip, f, 3, 2, 80),
        };
        string port = Temp("port-" + file), c = Temp("c-" + file);
        Lossless(port).WithOutput(Exact).Run();
        // .NET compresses PNG to other bytes, so what is in it is compared.
        Func<string, string> hash = file.EndsWith("png") ? f => System.Text.Encoding.ASCII.GetString(Reference.FFmpeg("-i", f, "-f", "framemd5", "-")) : Hash;
        AssertOneOf(Lossless(c).WithOutput(Exact), () => Assert.Equal(hash(c), hash(port)));
    }

    /// <summary>The engine writes the list to a stream, which C cannot be given.</summary>
    [Fact]
    public void JoinsWithoutEncoding()
    {
        string one = Temp("it's one.mkv"), list = Temp("list.txt"), port = Temp("join.nut"), c = Temp("join-c.nut");
        File.Copy(Second, one);
        File.WriteAllText(list, $"file '{one.Replace("'", "'\\''")}'\nfile '{Second}'\n");
        Media.Join(port, one, Second).Run();
        Reference.FFmpeg("-f", "concat", "-safe", "0", "-i", list, "-c", "copy", c);
        Assert.Equal(Hash(c), Hash(port));
    }

    private static string Hash(string file) => System.Text.Encoding.ASCII.GetString(Reference.FFmpeg("-i", file, "-map", "0", "-c", "copy", "-f", "framemd5", "-"));

    // ----- filters -----

    private static readonly Dictionary<string, Func<VideoNode, VideoNode>> s_video = new()
    {
        ["scale"] = f => f.Scale(100, -2, "lanczos"), ["fit"] = f => f.ScaleToFit(101, 77), ["letterbox"] = f => f.Letterbox(128, 128, "#102030"), ["crop"] = f => f.Crop(100, 50, 7, 9),
        ["center"] = f => f.Crop(100, 50), ["pad"] = f => f.Pad(2, 4, 6, 8, "red"), ["sar"] = f => f.PixelAspect(1.5), ["flip"] = f => f.FlipHorizontal().FlipVertical(),
        ["right"] = f => f.RotateRight(), ["left"] = f => f.RotateLeft(), ["rotate"] = f => f.Rotate(12.5, "blue"), ["fps"] = f => f.FrameRate(12.5), ["speed"] = f => f.Speed(1.5).FrameRate(25),
        ["trim"] = f => f.Trim(S(0.2), S(0.9)), ["trimrest"] = f => f.Trim(S(1.5)), ["reverse"] = f => f.Reverse(), ["hold"] = f => f.HoldLast(S(0.5)), ["select"] = f => f.Select("not(mod(n,3))*between(t,0.2,1.5)"),
        ["every"] = f => f.Every(5), ["fade"] = f => f.FadeIn(S(0.3)).FadeOut(S(1.5), S(0.4)), ["format"] = f => f.Format("yuv444p"), ["adjust"] = f => f.Adjust(0.1, 1.2, 1.5, 0.9),
        ["gray"] = f => f.Grayscale(), ["sharpen"] = f => f.Sharpen(1.2), ["denoise"] = f => f.Denoise(6), ["deinterlace"] = f => f.Deinterlace(true), ["box"] = f => f.Box(10, 12, 50, 30, "yellow@0.5"),
        ["frame"] = f => f.Box(10, 12, 50, 30, "yellow", 3).Between(S(0.5), S(1)), ["key"] = f => f.ChromaKey("green", 0.3, 0.1), ["opacity"] = f => f.Opacity(0.4),
        ["overlay"] = f => f.Overlay(f.Scale(80, 44), "W-w-n", "mod(n,40)"), ["beside"] = f => f.Beside(f.FlipVertical(), f), ["above"] = f => f.Above(f.FlipHorizontal()),
        ["crossfade"] = f => f.Trim(S(0), S(1)).CrossFade(f.Trim(S(1)), S(0.5), S(0.4), "wipeleft"), ["then"] = f => f.Trim(S(0), S(0.4)).Then(f.Trim(S(1), S(1.2))), ["tile"] = f => f.Scale(64, 36).Tile(3, 2, 4),
        ["palette"] = f => f.OptimalPalette(32), ["any"] = f => f.Filter("negate", ("components", "y+u")), ["none"] = f => f.Filter("negate", ("components", null)), ["raw"] = f => f.Raw("negate,vflip").FlipVertical(),
        ["when"] = f => f.FlipVertical().When("gte(t,1)*lt(mod(n,4),2)"), ["blend"] = f => f.Filter("blend", [f.FlipVertical()], ("all_mode", "average")), ["file"] = f => f.Overlay(Sources.File(Logo)),
        ["color"] = f => f.Overlay(Sources.Color("red", 30, 20, S(1)), shortest: true),
    };
    private static readonly Dictionary<string, Func<AudioNode, AudioNode>> s_audio = new()
    {
        ["volume"] = f => f.Volume(0.5), ["gain"] = f => f.Gain(-6.5), ["fade"] = f => f.FadeIn(S(0.2)).FadeOut(S(1.5), S(0.5)), ["trim"] = f => f.Trim(S(0.25), S(0.75)),
        ["reverse"] = f => f.Reverse(), ["delay"] = f => f.Delay(S(0.123)), ["format"] = f => f.Channels("stereo"), ["pan"] = f => f.Pan("stereo|c0=0.5*c0|c1=c0"), ["then"] = f => f.Then(f.Volume(0.1), f),
        ["any"] = f => f.Filter("atrim", ("end_sample", 1000)), ["raw"] = f => f.Raw("volume=2,areverse"), ["when"] = f => f.Volume(0).Between(S(0.5), S(1)), ["silence"] = f => f.Then(Sources.Silence(S(0.3), 44100, "mono").Channels("mono")),
    };
    /// <summary>Filters that calculate with floating point: C itself rounds differently with and without SIMD.</summary>
    private static readonly Dictionary<string, Func<AudioNode, AudioNode>> s_float = new()
    {
        ["loudness"] = f => f.NormalizeLoudness(), ["compress"] = f => f.Compress(), ["limit"] = f => f.Limit(0.1), ["highpass"] = f => f.HighPass(300), ["lowpass"] = f => f.LowPass(3000), ["bass"] = f => f.Bass(4), ["treble"] = f => f.Treble(-4),
        ["equalize"] = f => f.Equalize(440, 6), ["denoise"] = f => f.Denoise(20), ["speed"] = f => f.Speed(1.25), ["resample"] = f => f.Resample(48000), ["mix"] = f => f.Mix(f.Reverse()), ["crossfade"] = f => f.CrossFade(f, S(0.5)),
        ["silence"] = f => f.TrimSilence(),
    };

    public static TheoryData<string> VideoFilters => [.. s_video.Keys];
    public static TheoryData<string> AudioFilters => [.. s_audio.Keys];
    public static TheoryData<string> FloatFilters => [.. s_float.Keys];

    [Theory, MemberData(nameof(VideoFilters))]
    public void VideoFilter(string name) => Same("a.txt", f => Media.From(Clip).To(f, o => o.Format("framecrc").Reproducible().NoAudio().Video(v => v.Codec(VideoCodec.Raw).Filter(s_video[name]))));

    [Theory, MemberData(nameof(AudioFilters))]
    public void AudioFilter(string name) => Same("a.txt", f => Media.From(Clip).To(f, o => o.Format("framecrc").Reproducible().NoVideo().Audio(a => a.Codec(AudioCodec.Pcm16).Filter(s_audio[name]))));

    [Theory, MemberData(nameof(FloatFilters))]
    public void FloatFilter(string name)
    {
        MediaJob Job(string f) => Media.From(Clip).To(f, o => o.Format("f32le").NoVideo().Audio(a => a.Codec(AudioCodec.PcmFloat).Filter(s_float[name])));
        string port = Temp("p.raw"), c = Temp("c.raw");
        Job(port).Run();
        Reference.FFmpeg(["-cpuflags", "0", .. Job(c).ToArguments()]);
        byte[] p = File.ReadAllBytes(port), r = File.ReadAllBytes(c);
        Assert.NotEmpty(r);
        Assert.Equal(r.Length, p.Length);
        double signal = 0, noise = 0;
        for (int i = 0; i < r.Length; i += 4)
        {
            double x = BinaryPrimitives.ReadSingleLittleEndian(r.AsSpan(i)), y = BinaryPrimitives.ReadSingleLittleEndian(p.AsSpan(i));
            (signal, noise) = (signal + x * x, noise + (x - y) * (x - y));
        }
        Assert.True(signal > 0);
        Assert.True(noise == 0 || 10 * Math.Log10(signal / noise) >= 90, $"SNR {10 * Math.Log10(signal / noise)} dB");
    }

    [Theory]
    [InlineData("a'b")]
    [InlineData("a:b,c;d[e]=f\\g'h''")]
    [InlineData(" blanks ")]
    [InlineData("\\")]
    [InlineData("%{x} 100%")]
    public void EscapesValues(string value)
    {
        string Output(string[] a) => System.Text.Encoding.UTF8.GetString(Reference.FFmpeg(a)).ReplaceLineEndings("\n");
        string graph = GraphText.Simple(new VideoNode("in").Filter("metadata", ("mode", "add"), ("key", "k"), ("value", value)).Filter("metadata", ("mode", "print"), ("file", "-")))!;
        Assert.Contains($"k={value}\n", Output(["-i", Clip, "-vf", graph, "-frames:v", "1", "-f", "null", "-"]));
        string file = Temp("p.log");
        Media.From(Clip).ToNothing(o => o.NoAudio().Video(v => v.Frames(1).Filter(f => f.Filter("metadata", ("mode", "add"), ("key", "k"), ("value", value)).Filter("metadata", ("mode", "print"), ("file", file))))).Run();
        Assert.Contains($"k={value}\n", File.ReadAllText(file));
    }

    [Fact]
    public void FileNamesNeedNoEscaping()
    {
        string logo = Temp("a 'b',[c];d=e:f.png"), dash = "-fluent dash.mkv";
        File.Copy(Logo, logo);
        Same("a.txt", f => Media.From(Clip).To(f, o => o.Format("framecrc").Reproducible().NoAudio().Video(v => v.Codec(VideoCodec.Raw).Filter(x => x.Overlay(Sources.File(logo))))));
        Assert.Equal("./" + dash, Media.From(Clip).To(dash).ToArguments()[^1]);
    }

    [Fact]
    public void SplitsOnlyWhatIsUsedTwice()
    {
        var v = new VideoNode("in");
        Assert.Null(GraphText.Simple(v));
        Assert.Equal("hflip,scale=w=10:h=-1", GraphText.Simple(v.FlipHorizontal().Scale(10, -1)));
        var f = v.FlipHorizontal();
        Assert.Equal("hflip,split=2[n0][n1];[n1]vflip[n2];[n0][n2]overlay=x=0:y=0", GraphText.Simple(f.Overlay(f.FlipVertical())));
        // two equal filters are not one filter
        Assert.Equal("[in]split=2[n0][n1];[n0]hflip[n2];[n1]hflip[n3];[n2][n3]overlay=x=0:y=0", GraphText.Simple(v.FlipHorizontal().Overlay(v.FlipHorizontal())));
    }

    [Fact]
    public void IgnoresTheCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            CultureInfo.CurrentCulture.NumberFormat = new() { NumberDecimalSeparator = ",", NegativeSign = "~" };
            Assert.Equal(["-ss", "1.5", "-i", "a", "-filter:v", "setsar=sar=1.25,scale=w=5:h=-2", "-r:v", "12.5", "b"],
                Media.From("a", i => i.Seek(S(1.5))).To("b", o => o.Video(v => v.Filter(f => f.PixelAspect(1.25).Scale(5, -2)).FrameRate(12.5))).ToArguments());
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    // ----- data of the program -----

    [Theory]
    [InlineData("nut")]
    [InlineData("mp4")]
    [InlineData("matroska")]
    public void StreamsAreTheSameAsFiles(string format)
    {
        string file = Temp("a.bin");
        MediaJob Options(MediaJob j, Func<MediaJob, Action<OutputOptions>, MediaJob> to) => to(j, o => o.Reproducible().Video(v => v.Codec(VideoCodec.Mpeg4)).Audio(a => a.Codec(AudioCodec.Aac)));
        Options(Media.From(Clip), (j, o) => j.To(file, x => { x.Format(format); o(x); })).Run();
        using var input = File.OpenRead(Clip);
        using var output = new MemoryStream();
        var job = Options(Media.From(input), (j, o) => j.To(output, format, o));
        job.Run();
        Assert.True(input.CanRead && output.CanWrite);
        Assert.Equal(File.ReadAllBytes(file), output.ToArray());
        output.SetLength(0);
        output.Position = 0;
        job.Run(); // the input goes back to its start
        Assert.Equal(File.ReadAllBytes(file), output.ToArray());
    }

    /// <summary>A stream like that of a socket.</summary>
    private sealed class OneWay(Stream s) : Stream
    {
        public override bool CanRead => s.CanRead;
        public override bool CanWrite => s.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => s.Flush();
        public override int Read(byte[] buffer, int offset, int count) => s.Read(buffer, offset, Math.Min(count, 777));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => s.Write(buffer, offset, count);
    }

    [Fact]
    public void WorksWithoutSeeking()
    {
        using var output = new MemoryStream();
        Media.From(new OneWay(File.OpenRead(Clip))).To(new OneWay(output), Container.Mp4, o => o.Fragmented().Video(v => v.Codec(VideoCodec.Mpeg4))).Run();
        output.Position = 0;
        Assert.Equal(["mpeg4", "aac"], Media.Probe(output).Streams.Select(s => s.Codec));
        Assert.Equal(0, output.Position);
        var e = Assert.Throws<MediaException>(() => Media.From(Clip).To(new OneWay(new MemoryStream()), Container.Mp4, o => o.Video(v => v.Codec(VideoCodec.Mpeg4))).Run());
        Assert.NotEmpty(e.Message);
    }

    [Theory]
    [InlineData(null, "yuv420p")]
    [InlineData("bgra", "bgra")]
    public void FramesAreThoseOfC(string? format, string expected)
    {
        var all = new MemoryStream();
        var times = new List<double>();
        VideoFrame? kept = null;
        Media.From(Clip).ToFrames(f =>
        {
            Assert.Equal((expected, 320, 180, (long)times.Count), (f.PixelFormat, f.Width, f.Height, f.Index));
            all.Write(f.ToArray());
            times.Add(f.Time.TotalSeconds);
            kept = f;
        }, format).Run();
        byte[] c = Reference.FFmpeg(["-i", Clip, "-map", "0:v", "-f", "rawvideo", .. format is null ? (string[])[] : ["-pix_fmt", format], "-"]);
        Assert.True(c.AsSpan().SequenceEqual(all.ToArray()));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => i / 25.0), times);
        Assert.Throws<ObjectDisposedException>(() => kept!.Width);
    }

    [Fact]
    public void FramesOfTheProgramAreAnInput()
    {
        const int W = 64, H = 48;
        static IEnumerable<ReadOnlyMemory<byte>> Pictures()
        {
            var b = new byte[W * H * 4];
            for (int n = 0; n < 20; n++)
            {
                for (int i = 0; i < b.Length; i++) b[i] = (byte)(i * 3 + n * 5);
                yield return b;
            }
        }
        string raw = Temp("in.raw"), port = Temp("p.avi"), c = Temp("c.avi");
        using (var f = File.Create(raw)) foreach (var p in Pictures()) f.Write(p.Span);
        Media.FromFrames(W, H, 30000 / 1001.0, "bgra", Pictures()).To(port, o => { Exact(o); o.Video(v => v.Codec(VideoCodec.Mpeg4).Quality(3)); }).Run();
        Reference.FFmpeg("-f", "rawvideo", "-pixel_format", "bgra", "-video_size", "64x48", "-framerate", "30000/1001", "-i", raw, "-c:v", "mpeg4", "-q:v", "3", "-bitexact", "-threads", "1", "-sws_flags", "bicubic+accurate_rnd+bitexact", c);
        Assert.Equal(File.ReadAllBytes(c), File.ReadAllBytes(port));
        Assert.Contains("5 bytes", Assert.Throws<ArgumentException>(() => Media.FromFrames(W, H, 25, "bgra", [new byte[5]]).ToNothing().Run()).Message);
    }

    [Fact]
    public void SamplesGoInAndOut()
    {
        var sent = Enumerable.Range(0, 20000).Select(i => MathF.Sin(i * 0.01f) * 0.5f).ToArray();
        var got = new List<float>();
        double next = 0;
        Media.FromSamples(8000, 2, [sent.AsMemory(0, 4000), default, sent.AsMemory(4000)]).ToSamples(b =>
        {
            Assert.Equal((2, 8000), (b.Channels, b.SampleRate));
            Assert.Equal(next, b.Time.TotalSeconds, 5);
            next += b.Length / 8000.0;
            got.AddRange(b.Samples);
        }).Run();
        Assert.Equal(sent, got);
        int mono = 0;
        Media.From(Clip).ToSamples(b => { Assert.Equal((1, 16000), (b.Channels, b.SampleRate)); mono += b.Length; }, 16000, 1).Run();
        Assert.Equal(Reference.FFmpeg("-i", Clip, "-vn", "-ar", "16000", "-ac", "1", "-f", "f32le", "-").Length / 4, mono);
    }

    // ----- the run -----

    [Fact]
    public void ReportsProgress()
    {
        var all = new List<MediaProgress>();
        var r = Media.From(Clip, i => i.Loop(5)).ToNothing(o => o.Take(S(8))).OnProgress(all.Add).Run();
        Assert.NotEmpty(all);
        Assert.Equal(S(8), all[^1].Expected);
        Assert.Equal(100, all[^1].Percent!.Value, 1);
        Assert.Equal(200, all[^1].VideoFrames);
        Assert.True(all.Zip(all.Skip(1)).All(static p => p.Second.Time >= p.First.Time));
        Assert.Equal((all[^1].Time, 200L), (r.Duration, r.VideoFrames));
    }

    [Fact]
    public async Task CancelsAndStops()
    {
        static MediaJob Endless() => Media.From(Sources.TestPattern(320, 180));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Endless().ToNothing().OnProgress(_ => cancel.Cancel()).RunAsync(cancel.Token));
        using var stop = new CancellationTokenSource();
        string file = Temp("stopped.mp4");
        var r = await Endless().To(file, o => o.Video(v => v.Codec(VideoCodec.Mpeg4).BFrames(2))).OnProgress(_ => stop.Cancel()).StopWhen(stop.Token).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(r.VideoFrames, Media.Probe(file).Video!.FrameCount);
        Reference.FFmpeg("-xerror", "-i", file, "-f", "null", "-");
    }

    [Fact]
    public async Task JobsRunSideBySideWithTheirOwnLogs()
    {
        var before = Util.Log.Level;
        var jobs = Enumerable.Range(1, 6).Select(n => Media.From(Clip).ToNothing(o => o.NoVideo().Audio(a => a.Filter(f => f.Volume(1.0 / n).Filter("volumedetect")))).OnLog(null, MediaLogLevel.Info).RunAsync()).ToArray();
        var results = await Task.WhenAll(jobs);
        var peaks = results.Select(static r => Assert.Single(r.Messages, static m => m.Text.Contains("max_volume"))).ToArray();
        Assert.Equal(6, peaks.Select(static p => p.Text).Distinct().Count());
        Assert.Equal(before, Util.Log.Level);
    }

    [Fact]
    public void ErrorsSayWhatIsWrong()
    {
        string exists = Temp("exists.mkv"), bad = Temp("bad.mkv");
        File.WriteAllText(exists, "keep me");
        File.WriteAllText(bad, "this is no video");
        MediaError Fails(MediaJob j) => Assert.Throws<MediaException>(() => j.Run()).Error;
        Assert.Equal(MediaError.FileExists, Fails(Media.From(Clip).To(exists)));
        Assert.Equal("keep me", File.ReadAllText(exists));
        Assert.Equal(MediaError.FileNotFound, Fails(Media.From(Temp("missing.mkv")).ToNothing()));
        Assert.Equal(MediaError.InvalidData, Fails(Media.From(bad).ToNothing()));
        Assert.Equal(MediaError.UnknownComponent, Fails(Media.From(Clip).To(Temp("a.mkv"), o => o.Video(v => v.Codec("libx264")))));
        Assert.Equal(MediaError.UnknownComponent, Fails(Media.From(Clip).ToNothing(o => o.Video(v => v.Filter(f => f.Filter("nofilter"))))));
        Assert.Equal(MediaError.FileNotFound, Assert.Throws<MediaException>(() => Media.Probe(Temp("missing.mkv"))).Error);
        Assert.Throws<InvalidOperationException>(() => Media.From(Clip).Run());
        Assert.Throws<ArgumentException>(() => Media.From(Clip).GlobalOption("v", "debug"));
        Assert.Throws<InvalidOperationException>(() => new VideoNode("in").When("1"));
        Media.From(Clip).To(exists).Overwrite().Run();
        // the input under another name, which C destroys
        var before = File.ReadAllBytes(exists);
        string other = Path.Combine(Path.GetDirectoryName(exists)!, ".", Path.GetFileName(exists));
        Assert.Throws<MediaException>(() => Media.From(exists).To(other).Overwrite().Run());
        Assert.Equal(before, File.ReadAllBytes(exists));
        Assert.NotNull(Media.Probe(exists).Video);
        // an error of the program's own code comes out as it is
        Assert.Throws<InvalidCastException>(() => Media.From(Clip).ToFrames(_ => throw new InvalidCastException()).Run());
    }

    // ----- probe -----

    [Theory]
    [InlineData("h264/lossless.h264")]
    [InlineData("mov/displaymatrix.mov")]
    [InlineData("mkv/1242-small.mkv")]
    [InlineData("vorbis/vorbis_chapter_extension_demo.ogg")]
    [InlineData("")]
    public void ProbeAgreesWithFfprobe(string sample)
    {
        string file = sample.Length == 0 ? Clip : Reference.Fate(sample);
        byte[] json = Reference.Exec(Path.Combine(Reference.RefDir, "ffprobe"), "-v", "error", "-of", "json", "-show_format", "-show_streams", "-show_chapters", file);
        var c = JsonDocument.Parse(json).RootElement;
        var p = Media.Probe(file);
        static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? v.ToString() : null;
        static double? Num(JsonElement e, string n) => Str(e, n) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : null;
        static void Near(double? a, TimeSpan? b)
        {
            Assert.Equal(a is null, b is null);
            if (a is { } x) Assert.Equal(x, b!.Value.TotalSeconds, 5);
        }
        var f = c.GetProperty("format");
        Assert.Equal(Str(f, "format_name"), p.Format);
        Near(Num(f, "duration"), p.Duration);
        Near(Num(f, "start_time"), p.StartTime);
        Assert.Equal(Num(f, "bit_rate"), p.BitRate);
        Assert.Equal(c.GetProperty("chapters").GetArrayLength(), p.Chapters.Count);
        foreach (var (x, y) in c.GetProperty("chapters").EnumerateArray().Zip(p.Chapters))
        {
            Near(Num(x, "start_time"), y.Start);
            Near(Num(x, "end_time"), y.End);
            Assert.Equal(x.TryGetProperty("tags", out var t) ? Str(t, "title") : null, y.Title);
        }
        Assert.Equal(c.GetProperty("streams").GetArrayLength(), p.Streams.Count);
        foreach (var (x, y) in c.GetProperty("streams").EnumerateArray().Zip(p.Streams))
        {
            Assert.Equal(Str(x, "codec_name"), y.Codec);
            Assert.Equal(Str(x, "codec_type"), y.Kind.ToString()!.ToLowerInvariant());
            Assert.Equal(Str(x, "codec_long_name"), y.CodecDescription);
            Assert.Equal(Str(x, "profile"), y.Profile);
            Assert.Equal(Num(x, "bit_rate"), y.BitRate);
            Near(Num(x, "duration"), y.Duration);
            Assert.Equal(x.TryGetProperty("tags", out var t) ? Str(t, "language") : null, y.Language);
            Assert.True(y.CanDecode);
            if (y is VideoStreamInfo v)
            {
                Assert.Equal((Num(x, "width"), Num(x, "height"), Str(x, "pix_fmt")), (v.Width, v.Height, v.PixelFormat));
                Assert.Equal((Str(x, "color_space"), Str(x, "color_transfer"), Str(x, "color_primaries")), (v.ColorSpace, v.ColorTransfer, v.ColorPrimaries));
                if (Str(x, "avg_frame_rate") is { } r && r != "0/0") Assert.Equal(r, $"{v.FrameRateFraction.Numerator}/{v.FrameRateFraction.Denominator}");
                double turn = x.TryGetProperty("side_data_list", out var sd) ? sd.EnumerateArray().Select(static s => Num(s, "rotation")).FirstOrDefault(static r => r is not null) ?? 0 : 0;
                Assert.Equal((-turn % 360 + 360) % 360, v.Rotation, 0.6);
            }
            else if (y is AudioStreamInfo a)
                Assert.Equal((Num(x, "sample_rate"), Num(x, "channels"), Str(x, "channel_layout"), Str(x, "sample_fmt")), (a.SampleRate, a.Channels, a.ChannelLayout, a.SampleFormat));
        }
    }

    [Fact]
    public void NamedCodecsExist()
    {
        static IEnumerable<string> Names<T>() => typeof(T).GetProperties(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public).Select(static p => p.GetValue(null)!.ToString()!).Where(static n => n != "copy");
        Assert.Empty(Names<VideoCodec>().Except(Media.VideoEncoders));
        Assert.Empty(Names<AudioCodec>().Except(Media.AudioEncoders));
        Assert.Empty(Names<SubtitleCodec>().Except(Media.SubtitleEncoders));
        Assert.Empty(Names<Container>().Except(Media.OutputFormats));
        Assert.Contains("h264", Media.Decoders);
        Assert.Contains("overlay", Media.Filters);
        Assert.Contains("mov", Media.InputFormats);
    }
}
