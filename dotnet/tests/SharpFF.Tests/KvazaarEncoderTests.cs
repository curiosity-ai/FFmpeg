using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>The port has to write the same bytes as kvazaar 2.3.2 behind FFmpeg's libkvazaar.</summary>
public class KvazaarEncoderTests
{
    private static string Clip(string kind, int width = 136, int height = 88, int frames = 20)
    {
        string size = $"s={width}x{height}:r=25";
        string source = kind switch
        {
            "motion" => $"testsrc2={size},noise=alls=6:allf=t",
            "calm" => $"color=red:s=24x24:r=25[c];smptebars={size}[b];[b][c]overlay=x=mod(n*3\\,100):y=30,noise=alls=2:allf=t",
            "noise" => $"nullsrc={size},geq=random(1)*255:128+40*random(2):128",
            "black" => $"color=black:{size}",
            "zoom" => $"mandelbrot=s={width}x{height}:r=25:start_scale=1:end_scale=0.1:end_pts=100",
            // Turning pictures need the angular modes and vectors with fractions.
            "turn" => $"testsrc={size},rotate=n/20",
            _ => throw new ArgumentException(kind),
        };
        return Media($"kvazaar-{kind}-{width}x{height}-{frames}.nut", $"-f lavfi -i {source} -frames:v {frames} -c:v rawvideo -pix_fmt yuv420p");
    }

    private static string Cuts() => Media("kvazaar-cuts.nut",
        "-f lavfi -i testsrc2=s=160x96:r=25:d=0.5 -f lavfi -i mandelbrot=s=160x96:r=25,trim=duration=0.3 -f lavfi -i smptebars=s=160x96:r=25:d=0.2 " +
        "-lavfi [0][1][2]concat=n=3 -c:v rawvideo -pix_fmt yuv420p");

    private static void NeedsReference() => Assert.SkipUnless(File.Exists(Path.Combine(EncoderRef, "ffmpeg")), "needs tools/build-reference-encoders.sh");

    private static void Same(string clip, string parameters, string options = "", string output = "-f hevc") =>
        AssertSame(clip, $"-c:v libkvazaar {options} {(parameters == "" ? "" : "-kvazaar-params " + parameters)} {output}", dir: EncoderRef);

    [Theory]
    [InlineData("motion")]
    [InlineData("calm")]
    [InlineData("noise")]
    [InlineData("black")]
    [InlineData("zoom")]
    [InlineData("turn")]
    public void Signals(string kind)
    {
        NeedsReference();
        foreach (string p in (string[])["", "preset=ultrafast", "preset=slow,qp=20", "qp=45,transform-skip=1", "period=1"]) Same(Clip(kind), p);
    }

    [Theory]
    [InlineData("ultrafast")]
    [InlineData("superfast")]
    [InlineData("veryfast")]
    [InlineData("faster")]
    [InlineData("fast")]
    [InlineData("medium")]
    [InlineData("slow")]
    [InlineData("slower")]
    [InlineData("veryslow")]
    [InlineData("placebo")]
    public void Presets(string preset)
    {
        NeedsReference();
        foreach (string clip in (string[])[Clip("motion", frames: 12), Clip("turn", frames: 12)])
            foreach (string p in (string[])["", ",period=1,qp=27", ",gop=lp-g4d3t1,ref=2"]) Same(clip, $"preset={preset}{p}");
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(16, 64)]
    [InlineData(72, 40)]
    [InlineData(136, 200)]
    [InlineData(192, 64)]
    [InlineData(264, 152)]
    public void Sizes(int width, int height)
    {
        NeedsReference();
        string clip = Clip("motion", width, height, 9);
        foreach (string p in (string[])["", "preset=ultrafast", "preset=slower,qp=30"]) Same(clip, p);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(17)]
    public void ShortInputs(int frames)
    {
        NeedsReference();
        foreach (string p in (string[])["", "gop=8", "gop=16", "gop=0", "gop=lp-g8d4t2", "owf=0,threads=0"])
        {
            Same(Clip("motion", frames: frames), p);
            Same(Clip("motion", frames: frames), p, "-b:v 200k");
        }
    }

    [Theory]
    [InlineData("gop=0")]
    [InlineData("gop=8")]
    [InlineData("gop=16")]
    [InlineData("gop=lp-g4d3t1")]
    [InlineData("gop=lp-g8d4t2,ref=4")]
    [InlineData("gop=lp-g1d1t1")]
    [InlineData("gop=8,open-gop=0,period=16,threads=0")] // with threads C is not repeatable at a bitrate
    [InlineData("gop=16,period=32,bipred=1")]
    [InlineData("period=0")]
    [InlineData("gop=8,period=8,vps-period=1")]
    [InlineData("gop=0,ref=5,tmvp=0")]
    public void Structures(string parameters)
    {
        NeedsReference();
        foreach (string clip in (string[])[Clip("motion", frames: 40), Cuts()])
        {
            Same(clip, parameters);
            Same(clip, "preset=veryfast," + parameters, "-b:v 150k");
        }
    }

    /// <summary>The other algorithm, oba, is only repeatable in C without threads.</summary>
    [Theory]
    [InlineData("rc-algorithm=lambda")]
    [InlineData("rc-algorithm=lambda,intra-bits=1,clip-neighbour=1")]
    [InlineData("rc-algorithm=lambda,owf=0")]
    [InlineData("rc-algorithm=oba,threads=0")]
    [InlineData("rc-algorithm=oba,intra-bits=1,threads=0,gop=lp-g4d3t1")]
    [InlineData("rc-algorithm=oba,clip-neighbour=1,threads=0,gop=0")]
    public void Bitrates(string parameters)
    {
        NeedsReference();
        foreach (string clip in (string[])[Clip("motion", 200, 136, 50), Cuts()])
            foreach (string b in (string[])["30k", "200k", "3M"]) Same(clip, "preset=veryfast," + parameters, $"-b:v {b}");
        Same(Clip("zoom", 200, 136, 30), parameters, "-b:v 100k -g 10");
    }

    [Theory]
    [InlineData("rd=0")]
    [InlineData("rd=1")]
    [InlineData("rd=2")]
    [InlineData("rd=3")]
    [InlineData("me=tz")]
    [InlineData("me=dia,me-steps=5")]
    [InlineData("me=dia,me-steps=0x2")]
    [InlineData("me-steps=08")]
    [InlineData("me=full8")]
    [InlineData("subme=0")]
    [InlineData("subme=3,mv-rdo=1")]
    [InlineData("smp=1,amp=1,preset=slow")]
    [InlineData("sao=edge")]
    [InlineData("sao=band")]
    [InlineData("sao=off,deblock=0")]
    [InlineData("deblock=-3:3")]
    [InlineData("rdoq=0,signhide=0")]
    [InlineData("rdoq=1,signhide=1,rdoq-skip=1")]
    [InlineData("transform-skip=1,rdoq=1")]
    [InlineData("scaling-list=default")]
    [InlineData("scaling-list=default,rdoq=1,qp=18")]
    [InlineData("lossless=1")]
    [InlineData("lossless=1,implicit-rdpcm=1")]
    [InlineData("full-intra-search=1,intra-chroma-search=1,tr-depth-intra=2")]
    [InlineData("pu-depth-intra=0-4,pu-depth-inter=0-3")]
    [InlineData("max-merge=1,early-skip=0,cu-split-termination=off,me-early-termination=off")]
    [InlineData("combine-intra-cus=0,force-inter=1,zero-coeff-rdo=0")]
    [InlineData("mv-constraint=frametilemargin")]
    [InlineData("bipred=0")]
    [InlineData("fast-bipred=0,preset=slower")]
    [InlineData("fast-residual-cost=0,intra-rdo-et=1")]
    [InlineData("vaq=8")]
    [InlineData("erp-aqp=1")]
    [InlineData("set-qp-in-cu=1,intra-qp-offset=-2")]
    [InlineData("qp=0")]
    [InlineData("qp=51")]
    public void Tools(string parameters)
    {
        NeedsReference();
        Same(Clip("motion", frames: 10), parameters);
        Same(Clip("turn", frames: 10), parameters);
    }

    /// <summary>A block with one colour has no variance, and the offset of its QP is infinite.</summary>
    [Theory]
    [InlineData("vaq=15")]
    [InlineData("vaq=200,preset=ultrafast")]
    public void AdaptiveQuantisationOfFlatBlocks(string parameters)
    {
        NeedsReference();
        string clip = Media("kvazaar-flat-corner.nut", "-f lavfi -i testsrc2=s=72x72:r=25 -frames:v 6 -c:v rawvideo -pix_fmt yuv420p");
        Same(clip, parameters);
        Same(clip, parameters + ",threads=0", "-b:v 100k");
        Same(Clip("black", frames: 4), parameters);
    }

    [Theory]
    [InlineData("wpp=0")]
    [InlineData("tiles=2x2,wpp=0")]
    [InlineData("tiles=3x1,wpp=0,slices=tiles")]
    [InlineData("tiles-width-split=u2,tiles-height-split=64,wpp=0")]
    [InlineData("wpp=1,slices=wpp")]
    [InlineData("tiles=2x2,wpp=0,mv-constraint=frametile")]
    public void Partitions(string parameters)
    {
        NeedsReference();
        Same(Clip("motion", 264, 152, 8), parameters);
        Same(Clip("motion", 264, 152, 8), "preset=veryfast," + parameters, "-b:v 300k");
    }

    [Theory]
    [InlineData("aud=1,info=0")]
    [InlineData("hash=md5")]
    [InlineData("hash=none")]
    [InlineData("level=5.1,high-tier=1")]
    [InlineData("sar=4:3,overscan=show,videoformat=pal,range=pc,colorprim=bt709,transfer=bt709,colormatrix=bt709,chromaloc=1")]
    [InlineData("input-fps=50")]
    [InlineData("source-scan-type=progressive")]
    public void Headers(string parameters)
    {
        NeedsReference();
        Same(Clip("motion", frames: 5), parameters);
        Same(Clip("motion", frames: 5), parameters, "-vf setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709:range=pc,setsar=16/11");
    }

    [Theory]
    [InlineData("-f matroska")]
    [InlineData("-f mp4")]
    [InlineData("-f mp4 -tag:v hvc1 -movflags +faststart")]
    [InlineData("-f mpegts")]
    [InlineData("-f framecrc -flags +global_header")]
    [InlineData("-f framecrc")]
    public void Containers(string output)
    {
        NeedsReference();
        foreach (string p in (string[])["", "gop=0", "gop=16"]) Same(Clip("motion"), p, output: output);
    }

    [Fact]
    public void OwfDoesNotMatterWithoutBitrate()
    {
        NeedsReference();
        foreach (string p in (string[])["owf=0,threads=0", "owf=1,threads=2", "owf=3,threads=4", "owf=0,threads=2"])
        {
            Same(Clip("motion"), p);
            Same(Clip("motion"), p, "-b:v 200k");
            Same(Clip("motion"), p, "-threads 1");
        }
    }

    /// <summary>The C decoder has to get the pictures that the encoder hashed.</summary>
    [Fact]
    public void StreamsDecode()
    {
        NeedsReference();
        string file = Path.GetTempFileName();
        try
        {
            foreach (string p in (string[])["preset=slower", "tiles=2x2,wpp=0,gop=16", "lossless=1", "gop=8,smp=1,amp=1,transform-skip=1"])
            {
                File.WriteAllBytes(file, Net(Clip("motion", 264, 152, 10), $"-c:v libkvazaar -kvazaar-params hash=md5,{p} -f hevc"));
                var (code, data, error) = ExecAny(Path.Combine(RefDir, "ffmpeg"), "-v", "error", "-err_detect", "crccheck+explode", "-f", "hevc", "-i", file, "-f", "framecrc", "-");
                Assert.Equal((0, ""), (code, error));
                Assert.Equal(10, Encoding.Latin1.GetString(data).Split('\n').Count(static l => l.StartsWith("0,")));
            }
        }
        finally { File.Delete(file); }
    }

    /// <summary>What C refuses, and what the port does not have.</summary>
    [Theory]
    [InlineData("-vf crop=132:88", "multiple of 8", true)]
    [InlineData("-kvazaar-params tiles=9x9,wpp=0", "", true)]
    [InlineData("-kvazaar-params source-scan-type=tff", "source-scan-type", false)]
    [InlineData("-kvazaar-params ml-pu-depth-intra=1", "ml-pu-depth-intra", false)]
    [InlineData("-kvazaar-params input-format=P400", "input-format", false)]
    public void Errors(string options, string message, bool alsoInC)
    {
        NeedsReference();
        string clip = Clip("motion", frames: 3);
        var e = Assert.ThrowsAny<Exception>(() => Net(clip, $"-c:v libkvazaar {options} -f hevc"));
        Assert.Contains(message, e.ToString());
        if (alsoInC) Assert.NotEqual(0, ExecAny(Path.Combine(EncoderRef, "ffmpeg"), ["-v", "error", "-i", clip, "-c:v", "libkvazaar", .. options.Split(' '), "-f", "hevc", "-y", "/dev/null"]).Code);
    }
}
