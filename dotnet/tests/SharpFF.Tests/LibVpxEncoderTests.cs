using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>The port has to write the same bytes as libvpx 1.15.0 behind FFmpeg's libvpx and libvpx-vp9.</summary>
public class LibVpxEncoderTests
{
    private static string Clip(string kind, int width = 176, int height = 144, int frames = 20, string format = "yuv420p")
    {
        string size = $"s={width}x{height}:r=25";
        string source = kind switch
        {
            "motion" => $"testsrc2={size},noise=alls=6:allf=t",
            "calm" => $"color=red:s=24x24:r=25[c];smptebars={size}[b];[b][c]overlay=x=mod(n*3\\,100):y=30,noise=alls=2:allf=t",
            "noise" => $"nullsrc={size},geq=random(1)*255:128+40*random(2):128",
            "black" => $"color=black:{size}",
            "zoom" => $"mandelbrot=s={width}x{height}:r=25:start_scale=1:end_scale=0.1:end_pts=100",
            "turn" => $"testsrc={size},rotate=n/20",
            "cuts" => $"testsrc2={size}:d=0.4[a];mandelbrot={size},trim=duration=0.3[b];smptebars={size}:d=2[c];[a][b][c]concat=n=3",
            _ => throw new ArgumentException(kind),
        };
        return Media($"libvpx-{kind}-{width}x{height}-{frames}-{format}.nut", $"-f lavfi -i {source} -frames:v {frames} -c:v rawvideo -pix_fmt {format}");
    }

    private static void NeedsReference() => Assert.SkipUnless(File.Exists(Path.Combine(EncoderRef, "ffmpeg")), "needs tools/build-reference-encoders.sh");

    private static void Same(string clip, string codec, string options, string output = "-f framecrc")
    {
        if (!options.Contains("-threads")) options += " -threads 1";
        AssertSame(clip, $"-c:v {codec} {options} {output}", dir: EncoderRef);
    }

    private static void Vp8(string clip, string options = "", string output = "-f framecrc") => Same(clip, "libvpx", "-b:v 200k " + options, output);
    private static void Vp9(string clip, string options = "", string output = "-f framecrc") => Same(clip, "libvpx-vp9", "-b:v 200k " + options, output);

    /// <summary>Both passes: the statistics file and the packets.</summary>
    private static void SameTwoPasses(string clip, string codec, string options)
    {
        string dir = Directory.CreateTempSubdirectory("vpx").FullName, c = Path.Combine(dir, "c"), net = Path.Combine(dir, "net");
        try
        {
            options = $"-c:v {codec} -b:v 200k -threads 1 {options}";
            for (int pass = 1; pass <= 2; pass++)
            {
                byte[] r = Ref(clip, $"{options} -pass {pass} -passlogfile {c} -f framecrc", dir: EncoderRef), n = Net(clip, $"{options} -pass {pass} -passlogfile {net} -f framecrc");
                if (pass == 1) Assert.Equal(File.ReadAllBytes(c + "-0.log"), File.ReadAllBytes(net + "-0.log"));
                else Assert.Equal(System.Text.Encoding.Latin1.GetString(r), System.Text.Encoding.Latin1.GetString(n));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("motion")]
    [InlineData("calm")]
    [InlineData("noise")]
    [InlineData("black")]
    [InlineData("zoom")]
    [InlineData("turn")]
    [InlineData("cuts")]
    public void Signals(string kind)
    {
        NeedsReference();
        string clip = Clip(kind);
        foreach (string o in (string[])["-deadline realtime -cpu-used -8", "-cpu-used 5", "-cpu-used 1", "-deadline best"]) Vp8(clip, o);
        foreach (string o in (string[])["-deadline realtime -cpu-used 8", "-cpu-used 5", "-cpu-used 1"]) Vp9(clip, o);
        SameTwoPasses(clip, "libvpx", "-cpu-used 1 -auto-alt-ref 1 -lag-in-frames 10 -arnr-maxframes 5 -arnr-strength 4");
        SameTwoPasses(clip, "libvpx-vp9", "-cpu-used 4 -lag-in-frames 16");
    }

    [Theory]
    [InlineData(-16)]
    [InlineData(-12)]
    [InlineData(-10)]
    [InlineData(-7)]
    [InlineData(-6)]
    [InlineData(-5)]
    [InlineData(-4)]
    [InlineData(-3)]
    [InlineData(-2)]
    [InlineData(-1)]
    public void Vp8RealtimeSpeeds(int speed)
    {
        NeedsReference();
        foreach (string kind in (string[])["motion", "cuts"]) Vp8(Clip(kind), $"-deadline realtime -cpu-used {speed}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Vp8GoodSpeeds(int speed)
    {
        NeedsReference();
        Vp8(Clip("cuts"), $"-deadline good -cpu-used {speed}");
        Vp8(Clip("turn"), $"-crf 20 -cpu-used {speed}");
        SameTwoPasses(Clip("motion"), "libvpx", $"-cpu-used {speed}");
    }

    [Theory]
    [InlineData("realtime", 9)]
    [InlineData("realtime", 7)]
    [InlineData("realtime", 6)]
    [InlineData("realtime", 5)]
    [InlineData("realtime", 3)]
    [InlineData("realtime", 1)]
    [InlineData("good", 6)]
    [InlineData("good", 4)]
    [InlineData("good", 3)]
    [InlineData("good", 2)]
    [InlineData("good", 0)]
    [InlineData("best", 0)]
    public void Vp9Speeds(string deadline, int speed)
    {
        NeedsReference();
        Vp9(Clip("turn", frames: speed == 0 ? 8 : 20), $"-deadline {deadline} -cpu-used {Math.Min(speed, 8)}");
        if (deadline != "realtime") SameTwoPasses(Clip("cuts", frames: speed == 0 ? 10 : 20), "libvpx-vp9", $"-deadline {deadline} -cpu-used {speed}");
    }

    [Theory]
    [InlineData("-b:v 100k -minrate 100k -maxrate 100k -bufsize 100k")]
    [InlineData("-b:v 60k -minrate 60k -maxrate 60k -bufsize 60k -drop-threshold 60")]
    [InlineData("-b:v 100k -maxrate 150k -minrate 50k -bufsize 100k -rc_init_occupancy 50k")]
    [InlineData("-crf 30")]
    [InlineData("-crf 10 -qmin 4 -qmax 40")]
    [InlineData("-qmin 20 -qmax 30")]
    [InlineData("-undershoot-pct 50 -overshoot-pct 50 -max-intra-rate 100")]
    [InlineData("-g 5")]
    [InlineData("-g 5 -keyint_min 5")]
    [InlineData("-force_key_frames 0.2,0.32")]
    [InlineData("-error-resilient default")]
    [InlineData("-error-resilient partitions -deadline realtime -cpu-used 8")]
    [InlineData("-static-thresh 500 -sharpness 4")]
    [InlineData("-noise-sensitivity 1")]
    public void RateControlAndPictures(string options)
    {
        NeedsReference();
        // positive speeds of the real time mode of VP8 depend on the clock
        Vp8(Clip("cuts"), options.Replace("-cpu-used 8", "-cpu-used -8"));
        Vp9(Clip("cuts"), "-cpu-used 5 " + options);
    }

    [Theory]
    [InlineData("-tune ssim")]
    [InlineData("-tune ssim -deadline realtime -cpu-used -5")]
    [InlineData("-slices 4")]
    [InlineData("-slices 8 -deadline realtime -cpu-used -8")]
    [InlineData("-profile:v 1")]
    [InlineData("-profile:v 2")]
    [InlineData("-profile:v 3")]
    [InlineData("-profile:v 3 -deadline realtime -cpu-used -8")]
    [InlineData("-noise-sensitivity 2 -deadline realtime -cpu-used -6")]
    [InlineData("-noise-sensitivity 3 -deadline realtime -cpu-used -6")]
    [InlineData("-noise-sensitivity 4 -deadline realtime -cpu-used -8")]
    [InlineData("-screen-content-mode 1 -deadline realtime -cpu-used -8")]
    [InlineData("-screen-content-mode 2 -deadline realtime -cpu-used -8")]
    [InlineData("-threads 2")]
    [InlineData("-threads 4 -deadline realtime -cpu-used -6")]
    public void Vp8Options(string options)
    {
        NeedsReference();
        foreach (string kind in (string[])["motion", "calm"]) Vp8(Clip(kind), options);
    }

    [Theory]
    [InlineData("-crf 30 -b:v 0")]
    [InlineData("-lossless 1")]
    [InlineData("-lossless 1 -deadline realtime -cpu-used 7")]
    [InlineData("-aq-mode 1")]
    [InlineData("-aq-mode 2")]
    [InlineData("-aq-mode 3 -deadline realtime -cpu-used 7 -minrate 200k -maxrate 200k")]
    [InlineData("-aq-mode 4")]
    [InlineData("-lag-in-frames 0")]
    [InlineData("-auto-alt-ref 0")]
    [InlineData("-auto-alt-ref 6 -lag-in-frames 25")]
    [InlineData("-lag-in-frames 16 -arnr-maxframes 15 -arnr-strength 6")]
    [InlineData("-tile-columns 2 -tile-rows 1 -frame-parallel 1 -row-mt 1")]
    [InlineData("-threads 4 -tile-columns 1 -row-mt 1")]
    [InlineData("-tune-content screen")]
    [InlineData("-tune-content screen -deadline realtime -cpu-used 7")]
    [InlineData("-enable-tpl 0")]
    [InlineData("-corpus-complexity 500 -b:v 100k")]
    [InlineData("-level 2")]
    [InlineData("-min-gf-interval 6")]
    [InlineData("-tune ssim")]
    public void Vp9Options(string options)
    {
        NeedsReference();
        foreach (string clip in (string[])[Clip("motion", 512, 72, 12), Clip("cuts")])
        {
            Vp9(clip, "-cpu-used 5 " + options);
            if (!options.Contains("realtime")) SameTwoPasses(clip, "libvpx-vp9", "-cpu-used 5 " + options);
        }
    }

    /// <summary>For blocks across the edge of the picture C reads memory it never wrote in this mode, so the size is a multiple of 64.</summary>
    [Fact]
    public void Vp9Film()
    {
        NeedsReference();
        foreach (string kind in (string[])["motion", "zoom"])
        {
            Vp9(Clip(kind, 192, 128, 12), "-cpu-used 5 -tune-content film");
            SameTwoPasses(Clip(kind, 192, 128, 12), "libvpx-vp9", "-cpu-used 2 -tune-content film");
        }
    }

    [Theory]
    [InlineData("yuv422p")]
    [InlineData("yuv440p")]
    [InlineData("yuv444p")]
    [InlineData("yuv420p10le")]
    [InlineData("yuv422p10le")]
    [InlineData("yuv444p10le")]
    [InlineData("yuv440p10le")]
    [InlineData("yuv420p12le")]
    [InlineData("yuv422p12le")]
    [InlineData("yuv444p12le")]
    [InlineData("gbrp")]
    [InlineData("gbrp10le")]
    [InlineData("gbrp12le")]
    public void Vp9PixelFormats(string format)
    {
        NeedsReference();
        string clip = Clip("motion", 130, 94, 10, format);
        foreach (string o in (string[])["-cpu-used 5", "-cpu-used 2 -crf 25", "-deadline realtime -cpu-used 7", "-lossless 1 -cpu-used 5"]) Vp9(clip, o);
        SameTwoPasses(clip, "libvpx-vp9", "-cpu-used 4 -crf 35 -b:v 0");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(8, 8)]
    [InlineData(17, 33)]
    [InlineData(66, 10)]
    [InlineData(130, 98)]
    [InlineData(192, 64)]
    [InlineData(641, 23)]
    public void Sizes(int width, int height)
    {
        NeedsReference();
        string clip = Clip("noise", width, height, 9);
        foreach (string o in (string[])["-deadline realtime -cpu-used -6", "-cpu-used 1", "-cpu-used 5"]) Vp8(clip, o);
        foreach (string o in (string[])["-deadline realtime -cpu-used 7", "-cpu-used 3", "-cpu-used 5"]) Vp9(clip, o);
        SameTwoPasses(clip, "libvpx", "-auto-alt-ref 1 -lag-in-frames 8");
        SameTwoPasses(clip, "libvpx-vp9", "-cpu-used 4");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(40)]
    public void Lengths(int frames)
    {
        NeedsReference();
        string clip = Clip("turn", 96, 80, frames);
        Vp8(clip);
        Vp9(clip, "-cpu-used 4");
        SameTwoPasses(clip, "libvpx", "-auto-alt-ref 1 -lag-in-frames 16");
        SameTwoPasses(clip, "libvpx-vp9", "-cpu-used 4");
    }

    [Theory]
    [InlineData("webm")]
    [InlineData("matroska")]
    [InlineData("ivf")]
    [InlineData("mp4")]
    public void Files(string format)
    {
        NeedsReference();
        string clip = Clip("cuts");
        if (format != "mp4") Vp8(clip, "", "-f " + format);
        Vp9(clip, "-cpu-used 5", "-f " + format);
        Vp9(Clip("motion", 130, 94, 10, "yuv422p10le"), "-cpu-used 5", "-f " + format);
        if (format is "mp4" or "ivf") return;
        string alpha = Clip("motion", 130, 94, 10, "yuva420p");
        Vp8(alpha, "-auto-alt-ref 0", "-f " + format);
        Vp9(alpha, "-auto-alt-ref 0 -cpu-used 5", "-f " + format);
    }

    /// <summary>Without a choice of the encoder, C takes the one for VP9.</summary>
    [Fact]
    public void DefaultOfWebm()
    {
        NeedsReference();
        AssertSame(Clip("motion", 96, 80, 5), "-threads 1 -f webm", dir: EncoderRef);
    }

    [Theory]
    [InlineData("-vf addroi=0:0:100:100:-0.5")]
    [InlineData("-vf addroi=30:20:64:64:0.7,addroi=0:0:64:64:-1/3")]
    public void RegionsOfInterest(string options)
    {
        NeedsReference();
        Vp8(Clip("motion"), options);
        Vp8(Clip("motion"), "-deadline realtime -cpu-used -6 " + options);
        Vp9(Clip("motion"), "-deadline realtime -cpu-used 6 -aq-mode 0 " + options);
    }

    [Theory]
    [InlineData("ts_number_layers=2:ts_target_bitrate=120,200:ts_rate_decimator=2,1:ts_periodicity=2:ts_layer_id=0,1:ts_layering_mode=2")]
    [InlineData("ts_number_layers=3:ts_target_bitrate=80,140,200:ts_rate_decimator=4,2,1:ts_periodicity=4:ts_layer_id=0,2,1,2:ts_layering_mode=3")]
    public void TemporalLayers(string parameters)
    {
        NeedsReference();
        string options = $"-minrate 200k -maxrate 200k -error-resilient 1 -deadline realtime -ts-parameters {parameters}";
        Vp8(Clip("motion"), "-cpu-used -6 " + options);
        Vp9(Clip("motion"), "-cpu-used 6 " + options);
    }

    /// <summary>The application chooses what each picture refers to and replaces; what it leaves out is 0.</summary>
    [Theory]
    [InlineData("rfc_update_buffer_slot=3:rfc_lst_fb_idx=0:rfc_gld_fb_idx=1:rfc_alt_fb_idx=2:rfc_reference_last=1:rfc_reference_golden=1")]
    [InlineData("rfc_update_buffer_slot=40:rfc_lst_fb_idx=3:rfc_gld_fb_idx=5:rfc_alt_fb_idx=2:rfc_reference_last=1:rfc_reference_alt_ref=1")]
    [InlineData("rfc_update_buffer_slot=1:rfc_reference_last=1:rfc_reference_golden=1")]
    public void ReferencesOfFrame(string config)
    {
        NeedsReference();
        string options = $"-vf metadata=add:key=ref-frame-config:value={config.Replace(":", "\\\\:")} " +
            "-ts-parameters ts_number_layers=2:ts_target_bitrate=120,200:ts_rate_decimator=2,1:ts_periodicity=2:ts_layer_id=0,1";
        Vp9(Clip("motion"), "-deadline realtime -cpu-used 7 -minrate 200k -maxrate 200k " + options);
        Vp9(Clip("motion"), options);
    }

    /// <summary>A layer that does not exist is only a warning in C, and VP9 keeps it all the same.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(9)]
    public void LayerOfFrameWithoutLayers(int layer)
    {
        NeedsReference();
        string options = $"-vf metadata=add:key=temporal_id:value={layer}";
        Vp8(Clip("motion"), options);
        // there are 5 layers at most, and C reads settings of others that do not exist
        if (layer < 5) Vp9(Clip("motion"), "-deadline realtime -cpu-used 7 " + options);
    }

    /// <summary>A key frame or golden frame at the end of the clip leaves no statistics for the frames after it.</summary>
    [Theory]
    [InlineData(1, 300)]
    [InlineData(1, 800)]
    [InlineData(2, 600)]
    [InlineData(5, 400)]
    public void SectionsAtTheEndOfTheClip(int frames, int kbps)
    {
        NeedsReference();
        SameTwoPasses(Clip("zoom", 320, 240, frames), "libvpx", $"-b:v {kbps}k -force_key_frames expr:eq(n,{frames - 1})");
    }

    /// <summary>In two passes a distance of 0 makes C divide by the sum over no frames.</summary>
    [Theory]
    [InlineData("-g 0")]
    [InlineData("-g 0 -crf 20 -b:v 2M")]
    [InlineData("-g 0 -lag-in-frames 0 -keyint_min 0")]
    [InlineData("-g 1")]
    public void KeyFramesOnly(string options)
    {
        NeedsReference();
        string clip = Clip("motion", 96, 80, 8);
        SameTwoPasses(clip, "libvpx", options);
        SameTwoPasses(clip, "libvpx-vp9", "-cpu-used 4 " + options);
        Vp8(clip, options);
        Vp9(clip, "-cpu-used 4 " + options);
    }

    [Theory]
    [InlineData(131200)]
    [InlineData(200000)]
    [InlineData(1000000)]
    public void Vp8LargeStaticThreshold(int threshold)
    {
        NeedsReference();
        Vp8(Clip("calm"), $"-deadline realtime -cpu-used -5 -static-thresh {threshold}");
        // with higher speeds C reads behind a table, so there is nothing to compare with
        Assert.NotEmpty(Net(Clip("calm"), $"-c:v libvpx -b:v 200k -deadline realtime -cpu-used -8 -static-thresh {threshold} -f framecrc"));
    }

    [Theory]
    [InlineData("libvpx", "-profile:v unknown", "yuv420p")]
    [InlineData("libvpx-vp9", "-profile:v unknown", "yuv420p")]
    [InlineData("libvpx-vp9", "-profile:v main10", "yuv420p10le")]
    public void NamesOfProfiles(string codec, string options, string format)
    {
        NeedsReference();
        Same(Clip("motion", 96, 80, 3, format), codec, $"-deadline good -cpu-used 4 {options}");
    }

    /// <summary>Large flat areas make the sums of the 16x16 Hadamard transform wrap in all of C's SIMD versions.</summary>
    [Theory]
    [InlineData("yuv420p10le", 5)]
    [InlineData("yuv420p10le", 8)]
    [InlineData("yuv444p12le", 6)]
    public void HighBitDepthRealtimeOfFlatAreas(string format, int speed)
    {
        NeedsReference();
        string clip = Media($"libvpx-corners-{format}.nut", $"-f lavfi -i testsrc=s=200x32:r=5,rotate=n/15 -frames:v 6 -c:v rawvideo -pix_fmt {format}");
        Vp9(clip, $"-deadline realtime -cpu-used {speed}");
    }

    /// <summary>Strong 12 bit noise has coefficients of -32768, whose absolute value does not fit into the 16 bits of C's SIMD versions.</summary>
    [Theory]
    [InlineData("130x66", 5)]
    [InlineData("176x2", 7)]
    public void HighBitDepthRealtimeOfNoise(string size, int speed)
    {
        NeedsReference();
        string clip = Media($"libvpx-noise12-{size}.nut", $"-f lavfi -i nullsrc=s={size}:r=30,geq=random(1)*255:128+random(2)*40:128 -frames:v 45 -c:v rawvideo -pix_fmt yuv420p12le");
        Vp9(clip, $"-deadline realtime -cpu-used {speed} -crf 32");
    }

    /// <summary>With more than one layer of alternate references the buffer for packets is larger: a small one lost pictures at the end of the clip.</summary>
    [Theory]
    [InlineData("yuv420p", "-auto-alt-ref 6")]
    [InlineData("yuv420p", "-auto-alt-ref 1")]
    [InlineData("yuv420p12le", "-auto-alt-ref 2")]
    public void LargePacketsAtTheEnd(string format, string options)
    {
        NeedsReference();
        string clip = Media($"libvpx-static-{format}.nut", $"-f lavfi -i nullsrc=s=66x48:r=30,geq=random(1)*255:128+random(2)*40:128 -frames:v 5 -c:v rawvideo -pix_fmt {format}");
        SameTwoPasses(clip, "libvpx-vp9", "-cpu-used 4 -b:v 20M " + options);
    }

    [Theory]
    [InlineData("libvpx", "-noise-sensitivity 9", "yuv420p")]
    [InlineData("libvpx-vp9", "-noise-sensitivity 9", "yuv420p")]
    [InlineData("libvpx-vp9", "-profile:v 1", "yuv420p")]
    [InlineData("libvpx-vp9", "-profile:v 0", "yuv422p")]
    public void ExitCodesOfInvalidSettings(string codec, string options, string format)
    {
        NeedsReference();
        string output = Path.Combine(Path.GetTempPath(), $"libvpx-invalid-{Guid.NewGuid():N}");
        string[] args = ["-i", Clip("motion", 96, 80, 3, format), "-c:v", codec, "-threads", "1", .. options.Split(' '), "-f", "framecrc", "-y", output];
        try
        {
            int expected = ExecAny(Path.Combine(EncoderRef, "ffmpeg"), ["-v", "error", "-nostdin", .. args]).Code;
            Assert.NotEqual(0, expected);
            Assert.Equal(expected, Tool.Program.Main(args));
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Theory]
    [InlineData("libvpx", "-ts-parameters ts_number_layers=2:ts_target_bitrate=120,200:ts_rate_decimator=2,1:ts_periodicity=2:ts_layer_id=0,1 -auto-alt-ref 0", "yuva420p")]
    [InlineData("libvpx-vp9", "-flags +psnr", "yuv420p")]
    [InlineData("libvpx", "-flags +psnr", "yuv420p")]
    public void UnsupportedOptionsStop(string codec, string options, string format) =>
        Assert.ThrowsAny<Exception>(() => Net(Clip("motion", 96, 80, 3, format), $"-c:v {codec} -b:v 200k -threads 1 {options} -f framecrc"));

    /// <summary>Residuals of 8 bit range go through the transforms with 16 bit lanes also in video with more bits, which has to give the same as those with 32 bit lanes.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    public void ForwardTransformsAgreeForSmallResiduals(int n)
    {
        var random = new Random(n);
        var transform = new Codec.LibVpx.Vp9ForwardTransform();
        var residual = new short[n * n + 16];
        int[] narrow = new int[n * n], wide = new int[n * n];
        for (int round = 0; round < 3000; round++)
        {
            int kind = round % 4, fx = random.Next(1, n + 1), fy = random.Next(1, n + 1), phase = random.Next(n);
            for (int i = 0; i < n * n; i++)
                residual[i] = (short)(kind switch
                {
                    0 => random.Next(-255, 256),
                    1 => random.Next(2) * 510 - 255,
                    // the signs of one basis function, which gives the largest coefficients
                    2 => Math.Cos((2 * (i % n) + 1) * (fx - 1) * Math.PI / (2 * n)) * Math.Cos((2 * (i / n) + 1) * (fy - 1) * Math.PI / (2 * n)) >= 0 ? 255 : -255,
                    _ => (i % n + phase) / fx % 2 == i / n / fy % 2 ? 255 : -255,
                });
            for (int type = 0; type < (n == 32 ? 2 : 4); type++)
            {
                int tx = System.Numerics.BitOperations.Log2((uint)n) - 2;
                if (n == 4) transform.Forward4x4(residual, n, narrow, type, false);
                else if (n == 8) transform.Forward8x8(residual, n, narrow, type, false);
                else if (n == 16) transform.Forward16x16(residual, n, narrow, type, false);
                else transform.Forward32x32(residual, n, narrow, type == 1, false);
                transform.High(residual, n, wide, tx, n == 32 ? 0 : type, n == 32 && type == 1);
                Assert.Equal(wide, narrow);
            }
        }
    }
}
