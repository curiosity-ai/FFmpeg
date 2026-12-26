using System.Diagnostics;

namespace SharpFF.Tests;

/// <summary>The port without the package SharpFF.Codec.Hevc: the tool runs as a process with SHARPFF_NO_HEVC=1.</summary>
public sealed class HevcPackageTests
{
    private static readonly string s_port = Path.Combine(Reference.DotnetDir, "src/SharpFF.Tool/bin/Release/net11.0/sff.dll");

    private static (int Exit, byte[] Output, string Log) Run(bool port, params string[] args)
    {
        var i = new ProcessStartInfo(port ? "dotnet" : Path.Combine(Reference.RefDir, "ffmpeg")) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (port) i.ArgumentList.Add(s_port);
        foreach (var a in (string[])["-v", "error", "-nostdin", .. args]) i.ArgumentList.Add(a);
        i.Environment["SHARPFF_NO_HEVC"] = "1";
        using var p = Process.Start(i)!;
        var error = p.StandardError.ReadToEndAsync();
        var o = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(o);
        p.WaitForExit();
        return (p.ExitCode, o.ToArray(), error.Result);
    }

    [Theory]
    [InlineData("hevc-conformance/AMP_A_Samsung_4.bit", "mp4")]
    [InlineData("hevc/pico-mv-hevc.mp4", "mpegts")]
    [InlineData("hevc-conformance/PERSIST_RPARAM_A_RExt_Sony_3.bit", "mp4")]
    [InlineData("hevc/dv84.mov", "matroska")]
    [InlineData("hevc/alpha.mp4", "mp4")]
    [InlineData("hevc/multiview.mov", "matroska")]
    public void StreamsAreCopiedAsByC(string sample, string format)
    {
        string[] args = ["-i", Reference.Fate(sample), "-map", "0:v:0", "-c", "copy", "-bitexact", "-t", "1", "-f", format, .. format == "mp4" ? (string[])["-movflags", "frag_keyframe+empty_moov"] : [], "-"];
        var (c, port) = (Run(false, args), Run(true, args));
        Assert.True(port.Exit == 0, port.Log);
        Assert.True(c.Output.Length > 1000);
        Assert.Equal(c.Output, port.Output);
    }

    [Theory]
    [InlineData("-c:v", "libkvazaar")]
    [InlineData("-c:v", "hevc")]
    public void ErrorNamesThePackage(params string[] codec)
    {
        var encode = Run(true, ["-f", "lavfi", "-i", "testsrc2=d=0.1", .. codec, "-f", "null", "-"]);
        var decode = Run(true, "-i", Reference.Fate("hevc-conformance/AMP_A_Samsung_4.bit"), "-f", "null", "-");
        Assert.NotEqual(0, encode.Exit);
        Assert.NotEqual(0, decode.Exit);
        Assert.Contains("HevcCodec.Register()", encode.Log);
        Assert.Contains("HevcCodec.Register()", decode.Log);
    }

    /// <summary>-t is known when the header of an output without seeking is written.</summary>
    [Theory]
    [InlineData("matroska")]
    [InlineData("flv")]
    public void PipedHeadersHaveTheDuration(string format)
    {
        string[] args = ["-i", Reference.Media("hevcpkg-aac.mp4", "-f lavfi -i testsrc2=s=160x120:r=25:d=3 -f lavfi -i sine=d=3 -c:v mpeg4 -c:a aac"), "-map", "0:a", "-c", "copy", "-bitexact", "-t", "2", "-f", format, "-"];
        var (c, port) = (Run(false, args), Run(true, args));
        Assert.True(port.Exit == 0, port.Log);
        Assert.Equal(c.Output, port.Output);
    }
}
