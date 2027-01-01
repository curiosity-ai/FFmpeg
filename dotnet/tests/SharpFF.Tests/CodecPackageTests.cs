using System.Diagnostics;

namespace SharpFF.Tests;

/// <summary>The codecs in packages of their own: found by themselves when they are there, and what still works when they are not.</summary>
public sealed class CodecPackageTests
{
    private static readonly string[] s_packages = ["H264", "Vvc", "Vp9", "Aac", "Ac3", "Dts"];

    /// <summary>A copy of the tool without the packages.</summary>
    private static readonly Lazy<string> s_bare = new(static () =>
    {
        string from = Path.Combine(Reference.DotnetDir, "src/SharpFF.Tool/bin/Release/net11.0"), to = Directory.CreateTempSubdirectory("sharpff-bare").FullName;
        foreach (string f in Directory.EnumerateFiles(from))
            if (!f.EndsWith(".deps.json") && !s_packages.Any(p => Path.GetFileName(f) == $"SharpFF.Codec.{p}.dll")) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(to, true);
        return Path.Combine(to, "sff.dll");
    });

    private static (int Exit, byte[] Output, string Log) Run(bool port, params string[] args)
    {
        var i = new ProcessStartInfo(port ? "dotnet" : Path.Combine(Reference.RefDir, "ffmpeg")) { RedirectStandardOutput = true, RedirectStandardError = true };
        if (port) i.ArgumentList.Add(s_bare.Value);
        foreach (var a in (string[])["-v", "error", "-nostdin", .. args]) i.ArgumentList.Add(a);
        using var p = Process.Start(i)!;
        var error = p.StandardError.ReadToEndAsync();
        var o = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(o);
        p.WaitForExit();
        return (p.ExitCode, o.ToArray(), error.Result);
    }

    [Theory]
    [InlineData("h264-conformance/MR8_BT_B.h264", "mp4")]
    [InlineData("h264/interlaced_crop.mp4", "mpegts")]
    [InlineData("h264/sei-1.h264", "mp4")]
    [InlineData("vvc-conformance/10b422_L_5.bit", "mp4")]
    [InlineData("vp9-test-vectors/vp90-2-02-size-18x34.webm", "matroska")]
    [InlineData("aac/foo.aac", "adts")]
    [InlineData("aac/Fd_2_c1_Ms_0x01.mp4", "matroska")]
    [InlineData("aac/latm_stereo_to_51.ts", "matroska")]
    [InlineData("aac/al22_chCfg0PCE_44.mp4", "matroska")]
    [InlineData("aac/al_sbr_cm_48_5.1.mp4", "matroska")]
    [InlineData("aac/al_sbr_ps_06_new.mp4", "matroska")]
    [InlineData("ac3/millers_crossing_4.0.ac3", "matroska")]
    [InlineData("eac3/csi_miami_5.1_256_spx_small.eac3", "matroska")]
    [InlineData("dts/dts.ts", "matroska")]
    [InlineData("dts/dts_es.dts", "matroska")]
    [InlineData("dts/dcadec-suite/xxch_71_24_48_2046.dtshd", "matroska")]
    [InlineData("dts/master_audio_7.1_24bit.dts", "matroska")]
    [InlineData("dts/dcadec-suite/xll_51_24_48_none.dtshd", "matroska")]
    public void StreamsAreCopiedAsByCWithoutThePackages(string sample, string format)
    {
        string[] args = ["-i", Reference.Fate(sample), "-map", "0", "-c", "copy", "-bitexact", "-movflags", "frag_keyframe+empty_moov", "-f", format, "-"];
        var (c, port) = (Run(false, args), Run(true, args));
        Assert.True(port.Exit == 0, port.Log);
        Assert.True(c.Output.Length > 1000);
        Assert.Equal(c.Output, port.Output);
    }

    /// <summary>A program configuration element in the first ADTS frame.</summary>
    [Theory]
    [InlineData("quad")]
    [InlineData("octagonal")]
    [InlineData("2.1")]
    public void AdtsChannelsWithoutThePackages(string layout)
    {
        string[] args = ["-i", Reference.Media($"review-pce-{layout}.aac", $"-f lavfi -i anoisesrc=d=0.3:r=48000:a=0.1 -af aformat=channel_layouts={layout} -c:a aac"), "-c", "copy", "-bitexact", "-f", "matroska", "-"];
        Assert.Equal(Run(false, args).Output, Run(true, args).Output);
    }

    [Theory]
    [InlineData("h264/sei-1.h264", "libopenh264", "SharpFF.Codec.H264")]
    [InlineData("vvc-conformance/10b422_L_5.bit", null, "SharpFF.Codec.Vvc")]
    [InlineData("vp9-test-vectors/vp90-2-02-size-18x34.webm", "libvpx-vp9", "SharpFF.Codec.Vp9")]
    [InlineData("aac/foo.aac", "aac", "SharpFF.Codec.Aac")]
    [InlineData("ac3/millers_crossing_4.0.ac3", "ac3", "SharpFF.Codec.Ac3")]
    [InlineData("eac3/csi_miami_5.1_256_spx_small.eac3", "eac3", "SharpFF.Codec.Ac3")]
    [InlineData("dts/dts.ts", "dca", "SharpFF.Codec.Dts")]
    public void ErrorNamesThePackage(string sample, string? encoder, string package)
    {
        var decode = Run(true, "-i", Reference.Fate(sample), "-f", "null", "-");
        Assert.NotEqual(0, decode.Exit);
        Assert.Contains(package, decode.Log);
        if (encoder is null) return;
        var encode = Run(true, "-f", "lavfi", "-i", "testsrc2=d=0.1", "-f", "lavfi", "-i", "sine=d=0.1", "-c", encoder, "-f", "null", "-");
        Assert.NotEqual(0, encode.Exit);
        Assert.Contains(package, encode.Log);
    }

    /// <summary>The package SharpFF depends on all of them, and each project can be packed.</summary>
    [Fact]
    public void MainPackageBringsThem()
    {
        string src = Path.Combine(Reference.DotnetDir, "src"), main = File.ReadAllText(Path.Combine(src, "SharpFF/SharpFF.csproj"));
        foreach (string p in s_packages)
        {
            Assert.Contains($"SharpFF.Codec.{p}.csproj", main);
            Assert.DoesNotContain("IsPackable", File.ReadAllText(Path.Combine(src, $"SharpFF.Codec.{p}/SharpFF.Codec.{p}.csproj")));
        }
        Assert.DoesNotContain("SharpFF.Codec.Hevc", main);
    }
}
