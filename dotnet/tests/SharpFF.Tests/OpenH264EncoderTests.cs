using SharpFF.Codec;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>The port has to write the same bytes as OpenH264 with one thread, whichever SIMD code that picks.</summary>
public class OpenH264EncoderTests
{
    /// <summary>Test pictures as raw video, so that both tools encode the same pixels.</summary>
    private static string Clip(string kind, int width = 176, int height = 144, int frames = 40, string format = "yuv420p")
    {
        string size = $"s={width}x{height}:r=25";
        string source = kind switch
        {
            "motion" => $"testsrc2={size},noise=alls=6:allf=t",
            // Flat parts that stay, moving noise on top: background detection and skipped macroblocks.
            "calm" => $"color=red:s=24x24:r=25[c];smptebars={size}[b];[b][c]overlay=x=mod(n*3\\,100):y=30,noise=alls=2:allf=t",
            "noise" => $"nullsrc={size},geq=random(1)*255:128+40*random(2):128",
            "black" => $"color=black:{size}",
            // Zooming with fractional motion.
            "zoom" => $"mandelbrot=s={width}x{height}:r=25:start_scale=1:end_scale=0.1:end_pts=100",
            _ => throw new ArgumentException(kind),
        };
        return Media($"openh264-{kind}-{width}x{height}-{frames}-{format}.nut",
            $"-f lavfi -i {source} -frames:v {frames} -c:v rawvideo -pix_fmt {format}");
    }

    /// <summary>Changes of the scene, some closer together than the encoder allows key frames.</summary>
    private static string Cuts() => Media("openh264-cuts.nut",
        "-f lavfi -i testsrc2=s=176x144:r=25:d=1 -f lavfi -i mandelbrot=s=176x144:r=25,trim=duration=1 -f lavfi -i smptebars=s=176x144:r=25:d=0.4 " +
        "-f lavfi -i testsrc=s=176x144:r=25:d=1 -lavfi [0][1][2][3]concat=n=4 -c:v rawvideo -pix_fmt yuv420p");

    private static void NeedsReference() => Assert.SkipUnless(File.Exists(Path.Combine(EncoderRef, "ffmpeg")), "needs tools/build-reference-encoders.sh");

    private static void Same(string clip, string options, string output = "-f h264") =>
        AssertSame(clip, $"-c:v libopenh264 -threads 1 {options} {output}", dir: EncoderRef);

    [Theory]
    [InlineData("motion")]
    [InlineData("calm")]
    [InlineData("noise")]
    [InlineData("black")]
    [InlineData("zoom")]
    public void Signals(string kind)
    {
        NeedsReference();
        foreach (string coder in (string[])["cavlc", "cabac"])
            foreach (string o in (string[])["", "-rc_mode off", "-g 9 -slices 3", "-b:v 300k -profile:v main", "-loopfilter 0"]) Same(Clip(kind), $"-coder {coder} {o}");
    }

    [Theory]
    [InlineData("off")]
    [InlineData("quality")]
    [InlineData("bitrate")]
    [InlineData("buffer")]
    [InlineData("timestamp")]
    public void RateControl(string mode)
    {
        NeedsReference();
        foreach (string clip in (string[])[Clip("motion", frames: 120), Clip("calm", frames: 120), Cuts()])
            foreach (string o in (string[])["", "-b:v 60k", "-b:v 60k -allow_skip_frames 1", "-b:v 250k -maxrate 300k -allow_skip_frames 1", "-b:v 3M -coder cabac", "-b:v 150k -g 25",
                "-b:v 500k -qmin 24 -qmax 30", "-b:v 100k -slices 2", "-b:v 100k -max_nal_size 700"])
                Same(clip, $"-rc_mode {mode} {o}");
    }

    [Theory]
    [InlineData(16, 16)]
    [InlineData(18, 34)]
    [InlineData(175, 143)]
    [InlineData(33, 97)]
    [InlineData(350, 20)]
    [InlineData(640, 368)]
    public void Sizes(int width, int height)
    {
        NeedsReference();
        string clip = Clip("motion", width, height, 12);
        foreach (string o in (string[])["", "-coder cabac -rc_mode off", "-rc_mode bitrate -b:v 100k", "-max_nal_size 500"]) Same(clip, o);
    }

    [Theory]
    [InlineData("-g 1")]
    [InlineData("-g 2")]
    [InlineData("-g 0")]
    [InlineData("-g 25 -allow_skip_frames 1 -rc_mode bitrate -b:v 40k")]
    [InlineData("-force_key_frames 0.4,0.6")]
    [InlineData("-force_key_frames 0.4,0.6 -rc_mode timestamp -b:v 40k")]
    [InlineData("-slices 2")]
    [InlineData("-slices 9")]
    [InlineData("-slices 40")]
    [InlineData("-max_nal_size 420")]
    [InlineData("-max_nal_size 1400 -coder cabac")]
    [InlineData("-profile:v constrained_baseline -coder cabac")]
    [InlineData("-profile:v high")]
    [InlineData("-profile:v high -coder cavlc")]
    [InlineData("-qmin 0 -qmax 6 -rc_mode quality -b:v 30M")]
    [InlineData("-qmin 51 -qmax 51")]
    [InlineData("-vf fps=7")]
    [InlineData("-aspect 16:9")]
    [InlineData("-b:v 500k -maxrate 100k")]
    [InlineData("-b:v 500k -maxrate 100k -rc_mode bitrate")]
    [InlineData("-vf setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709")]
    [InlineData("-vf setparams=range=pc")]
    public void Options(string options)
    {
        NeedsReference();
        Same(Cuts(), options);
        Same(Clip("motion"), options);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void VeryShort(int frames)
    {
        NeedsReference();
        foreach (string format in (string[])["yuv420p", "yuvj420p"])
            foreach (string o in (string[])["", "-coder cabac -slices 2"]) Same(Clip("motion", frames: frames, format: format), o);
    }

    /// <summary>Motion too fast for the vectors: at levels 1 and 1b they are a little shorter than at the others.</summary>
    [Theory]
    [InlineData("-b:v 60k")]
    [InlineData("-b:v 60k -rc_mode off")]
    [InlineData("-b:v 100k -profile:v high")]
    [InlineData("-b:v 2M")]
    public void LongVectors(string options)
    {
        NeedsReference();
        Same(Media("openh264-pan.nut", "-f lavfi -i testsrc2=s=1600x400:r=10,gblur=8,loop=loop=-1:size=1,crop=128:96:x=1.1*n*n:y=100 -frames:v 36 -c:v rawvideo -pix_fmt yuv420p"), options);
    }

    /// <summary>Errors inside OpenH264 reach the caller as AVERROR_UNKNOWN.</summary>
    [Theory]
    [InlineData(8, 8)]
    [InlineData(64, 12)]
    public void TooSmall(int width, int height)
    {
        NeedsReference();
        string clip = Clip("motion", width, height, 2), output = Path.Combine(Path.GetTempPath(), $"openh264-small-{Guid.NewGuid():N}");
        try
        {
            int code = ExecAny(Path.Combine(EncoderRef, "ffmpeg"), "-v", "error", "-nostdin", "-i", clip, "-c:v", "libopenh264", "-f", "h264", "-y", output).Code;
            int port = Tool.Program.Main(["-i", clip, "-c:v", "libopenh264", "-f", "h264", "-y", output]);
            Assert.Equal(code, port);
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData("matroska")]
    [InlineData("mov")]
    [InlineData("mpegts")]
    [InlineData("flv")]
    [InlineData("framecrc")]
    public void Containers(string format)
    {
        NeedsReference();
        foreach (string o in (string[])["", "-g 12 -coder cabac", "-profile:v high -rc_mode bitrate -b:v 40k -allow_skip_frames 1 -aspect 4:3"]) Same(Cuts(), o, $"-f {format}");
    }

    /// <summary>The C decoder finds no error and the decoder of the port the same pictures.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("-coder cabac -profile:v high -slices 3")]
    [InlineData("-max_nal_size 600 -g 12")]
    [InlineData("-rc_mode off -loopfilter 0")]
    public void Decodes(string options)
    {
        foreach (string clip in (string[])[Clip("motion"), Cuts(), Clip("motion", 175, 143, 12)])
        {
            string file = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(file, Net(clip, $"-c:v libopenh264 {options} -f h264"));
                var (code, output, error) = ExecAny(Path.Combine(RefDir, "ffmpeg"), "-v", "error", "-xerror", "-err_detect", "explode", "-bitexact", "-f", "h264", "-i", file, "-f", "framemd5", "-");
                Assert.Equal(("", 0), (error, code));
                Assert.NotEmpty(output);
                AssertSame(file, inArgs: "-f h264");
            }
            finally { File.Delete(file); }
        }
    }

    /// <summary>The code for machines without wide vectors is a different one in places.</summary>
    [Theory]
    [InlineData("DOTNET_EnableAVX512")]
    [InlineData("DOTNET_EnableAVX2")]
    [InlineData("DOTNET_EnableHWIntrinsic")]
    public void EveryInstructionSet(string variable)
    {
        string clip = Cuts(), file = Path.GetTempFileName();
        try
        {
            foreach (string o in (string[])["-coder cabac", "-g 9 -rc_mode off"])
            {
                var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "dotnet" ? p : "dotnet")
                {
                    RedirectStandardError = true,
                    Environment = { [variable] = "0" },
                };
                foreach (string a in (string[])[Path.Combine(AppContext.BaseDirectory, "sff.dll"), "-v", "error", "-copyts", "-bitexact", "-i", clip, "-fps_mode", "passthrough",
                    "-bitexact", "-c:v", "libopenh264", .. o.Split(' '), "-f", "h264", "-y", file]) start.ArgumentList.Add(a);
                using var process = System.Diagnostics.Process.Start(start)!;
                string error = process.StandardError.ReadToEnd();
                process.WaitForExit();
                Assert.Equal((0, ""), (process.ExitCode, error));
                Assert.Equal(Net(clip, $"-c:v libopenh264 {o} -f h264"), File.ReadAllBytes(file));
            }
        }
        finally { File.Delete(file); }
    }

    /// <summary>What the reference refuses the port refuses as well.</summary>
    [Theory]
    [InlineData("-max_nal_size 419")]
    [InlineData("-b:v 10")]
    [InlineData("-b:v 300M")]
    [InlineData("-vf scale=14:16")]
    [InlineData("-rc_mode 7")]
    public void Refused(string options)
    {
        NeedsReference();
        string clip = Clip("motion");
        Assert.Throws<InvalidOperationException>(() => Ref(clip, $"-c:v libopenh264 -threads 1 {options} -f h264", dir: EncoderRef));
        Assert.ThrowsAny<Exception>(() => Net(clip, $"-c:v libopenh264 -threads 1 {options} -f h264"));
    }

    /// <summary>mp4 and the like keep the encoders they had, as in C.</summary>
    [Fact]
    public void DoesNotBecomeTheDefault()
    {
        NeedsReference();
        Assert.Contains(CodecRegistry.Encoders, static e => e.Name == "libopenh264" && e.Id == CodecId.H264);
        AssertSame(Clip("motion", frames: 5), "-map 0:v -threads 1 -f mp4", dir: EncoderRef);
    }
}
