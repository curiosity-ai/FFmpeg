using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Small and raw containers: probing, options, tags and errors, as command lines that run through both tools. The exit status is compared as well.</summary>
public class FormatReviewTests
{
    private static string Source(string a) => a switch
    {
        "PCM" => Media("fr-pcm.nut", "-f lavfi -i sine=440:r=44100:d=0.3 -c:a pcm_s16be -metadata title=Name -bitexact"),
        "MS" => Media("fr-adpcm.nut", "-f lavfi -i sine=440:r=44100:d=0.3 -c:a adpcm_ms -bitexact"),
        "ALAC" => Media("fr-alac.mka", "-f lavfi -i sine=440:r=44100:d=0.3 -c:a alac -bitexact"),
        "AC3" => Media("fr-ac3.mka", "-f lavfi -i sine=440:r=44100:d=0.3 -c:a ac3 -bitexact"),
        "MP3" => Media("fr-mp2.mka", "-f lavfi -i sine=440:r=44100:d=0.3 -c:a mp2 -bitexact"),
        "FLAC" => Media("fr-flac.flac", "-f lavfi -i sine=440:r=44100:d=0.3 -c:a flac -bitexact"),
        "MPEG2" => Media("fr-mpeg2.mkv", "-f lavfi -i testsrc2=s=176x144:r=25:d=0.4 -c:v mpeg2video -bitexact"),
        "GIF" => Media("fr-gif.nut", "-f lavfi -i testsrc2=s=64x48:r=10:d=0.5 -c:v gif -bitexact"),
        "PNG" => Media("fr-png.nut", "-f lavfi -i testsrc2=s=64x48:r=10:d=0.5 -c:v png -bitexact"),
        "MJPEG" => Media("fr-mjpeg.nut", "-f lavfi -i testsrc2=s=64x48:r=10:d=0.5 -c:v mjpeg -bitexact"),
        "AMR" => Cut(Fate("amrnb/4.75k.amr"), 1000),
        "WTV" => Cut(Media("fr-mpeg2.wtv", "-f lavfi -i testsrc2=s=176x144:r=25:d=0.4 -c:v mpeg2video -bitexact"), 4000),
        "AA" => Cut(Fate("aa/bush.aa"), 1000),
        "IPU" => Ipu(),
        "IFV" => Write("noaudio.ifv", Ifv()),
        "RCWT" => Write("cut.rcwt", [0xCC, 0xCC, 0xED, 0xCC, 0, 0x50, 0, 1, 0, 0, 0, 100, 0, 0, 0, 0, 0, 0, 0, 2, 0, 4, 1, 2, 5, 6]),
        "AIFF" => Cut(Media("fr-pcm.aiff", "-f lavfi -i sine=440:r=44100:d=0.3 -bitexact"), 2000),
        "EA" => Changed("ea-wve/networkBackbone-partial.wve", [6, 1, 0x65], 2, 0xFF), // the value of an unknown header element looks like the end of the header
        "IAMF" => Changed("iamf/test_000096.iamf", [0x80, 0, 0xF4, 0xEE], 1, 8),
        "Y4M" => Write("long.y4m", [.. "YUV4MPEG2 W16 H16 X"u8, .. Enumerable.Repeat((byte)'x', 200)]),
        "AU" => Write("cut.au", [.. ".snd"u8, 0, 0, 0, 64, 0, 0, 1, 0, 0, 0, 0, 3, 0, 0, 0x1f, 0x40, 0, 0, 0, 1, .. "title=x"u8]),
        "LXF" => Write("cut.lxf", [.. "LEITCH\0\0"u8, 1, 0, 0, 0, 72, 0, 0, 0, 1, 2, 3]),
        "JSS" => Write("plain.jss", [.. "0:00:01.00 0:00:02.00 D text\n"u8]),
        _ when a.StartsWith("cut:") => a.Split(':') is [_, var size, var name] ? Cut(Fate(name), int.Parse(size)) : a,
        _ => a.StartsWith("fate:") ? Fate(a[5..]) : a,
    };

    private static readonly string s_dir = Directory.CreateTempSubdirectory("fr-src-").FullName;
    static FormatReviewTests() => AppDomain.CurrentDomain.ProcessExit += static (_, _) => Directory.Delete(s_dir, true);

    private static string Cut(string file, int size) => Write($"cut{size}-{Path.GetFileName(file)}", File.ReadAllBytes(file)[..size]);

    /// <summary>A FATE sample with one byte changed, at an offset from the first occurrence of a pattern.</summary>
    private static string Changed(string name, ReadOnlySpan<byte> pattern, int offset, byte value)
    {
        byte[] d = File.ReadAllBytes(Fate(name));
        d[d.AsSpan().IndexOf(pattern) + offset] = value;
        return Write("changed-" + Path.GetFileName(name), d);
    }

    /// <summary>An IPU file with one picture of zeros; only the container is looked at.</summary>
    private static string Ipu() => Write("zero.ipu", [.. "ipum"u8, 100, 0, 0, 0, 16, 0, 16, 0, 2, 0, 0, 0, .. new byte[100], 0, 0, 1, 0xB0, .. new byte[100], 0, 0, 1, 0xB0]);

    /// <summary>An IFV header without pictures whose audio index would be beyond the end of the file.</summary>
    private static byte[] Ifv()
    {
        var d = new byte[9000];
        "H264"u8.CopyTo(d.AsSpan(0x68));
        "GRAW"u8.CopyTo(d.AsSpan(0x9c));
        d[0x98 + 1] = 0x1f;
        d.AsSpan(0xe8, 4).Fill(0x2f);
        return d;
    }

    private static string Write(string name, byte[] data)
    {
        string path = Path.Combine(s_dir, name);
        lock (s_dir) if (!File.Exists(path)) File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>"extension|options without the output"; the output has the same name for both tools, because some headers contain it.</summary>
    private static void Run(string lines) => FilterTests.Run(lines, static l =>
    {
        int bar = l.IndexOf('|');
        string dir = Directory.CreateTempSubdirectory("fr-").FullName, output = Path.Combine(dir, "out." + l[..bar]);
        string[] args = [.. l[(bar + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Source), "-bitexact", "-y", output];
        try
        {
            int code = ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", .. args]).Code;
            byte[]? expected = File.Exists(output) ? File.ReadAllBytes(output) : null;
            File.Delete(output);
            int port = Tool.Program.Main(args);
            Assert.True(code == port, $"exit code {code}, port {port}");
            if (code != 0) return;
            byte[] actual = File.ReadAllBytes(output);
            if (l.StartsWith("crc")) Assert.Equal(Encoding.Latin1.GetString(expected!), Encoding.Latin1.GetString(actual));
            else Assert.True(expected.AsSpan().SequenceEqual(actual), $"{expected!.Length} bytes, port {actual.Length}, first difference at {expected.AsSpan().CommonPrefixLength(actual)}");
        }
        finally { Directory.Delete(dir, true); }
    });

    private static void AssertSameProbe(string file, params string[] options) => ProbeCompare.Same([.. options, "-bitexact", "-show_format", "-show_streams", file]);

    /// <summary>The first bytes of a file: what the probes see of it, and how the header parsers stop.</summary>
    [Theory]
    [InlineData("apng/clock.png"), InlineData("lossless-audio/luckynight-partial.ape"), InlineData("lossless-audio/inside.tta"), InlineData("dss/sp.dss"), InlineData("ds2/olympus-lp.ds2")]
    [InlineData("sub/SubViewer1_capability_tester.sub"), InlineData("sub/SubRip_capability_tester.srt"), InlineData("sub/1ededcbd7b.ass"), InlineData("sub/RealText_capability_tester.rt"), InlineData("mxf/Sony-00001.mxf")]
    [InlineData("asf/bug821-2.asf"), InlineData("gif/m4nb.gif"), InlineData("lossless-audio/luckynight-partial.shn"), InlineData("lossless-audio/luckynight-partial.tak"), InlineData("wmapro/phantom_center.wma")]
    public void FirstBytes(string name)
    {
        byte[] all = File.ReadAllBytes(Fate(name));
        string dir = Directory.CreateTempSubdirectory("fr-").FullName;
        try
        {
            foreach (int n in (int[])[300, 3000, 30000])
            {
                string file = Path.Combine(dir, $"{n}{Path.GetExtension(name)}");
                File.WriteAllBytes(file, all.AsSpan(0, Math.Min(n, all.Length)).ToArray());
                AssertSameProbe(file);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A leading ID3v2 tag, small and larger than the probe buffer, in front of formats that read it themselves or leave it to the caller.</summary>
    [Theory]
    [InlineData("FLAC", ".flac"), InlineData("fate:aac/CT_DecoderCheck/File1.aac", ".aac"), InlineData("fate:lossless-audio/luckynight-partial.ape", ".ape"), InlineData("fate:lossless-audio/inside.tta", ".tta"), InlineData("fate:gapless/gapless.mp3", ".mp3")]
    public void LeadingId3(string source, string extension)
    {
        byte[] media = File.ReadAllBytes(Source(source));
        string dir = Directory.CreateTempSubdirectory("fr-").FullName;
        try
        {
            foreach (int padding in (int[])[0, 5000, 90000])
            {
                string file = Path.Combine(dir, $"{padding}{extension}");
                using (var f = File.Create(file))
                {
                    byte[] frames = [.. Frame("TIT2", "\0Title"), .. Frame("TXXX", "\0replaygain_track_gain\0-3.50 dB"), .. Frame("TXXX", "\0replaygain_track_peak\00.75"), .. new byte[padding]];
                    int n = frames.Length;
                    f.Write([.. "ID3\x3\0\0"u8, (byte)(n >> 21 & 127), (byte)(n >> 14 & 127), (byte)(n >> 7 & 127), (byte)(n & 127), .. frames]);
                    f.Write(media);
                }
                AssertSameProbe(file, "-show_packets");
            }
        }
        finally { Directory.Delete(dir, true); }

        static byte[] Frame(string id, string text) => [.. Encoding.Latin1.GetBytes(id), 0, 0, 0, (byte)text.Length, 0, 0, .. Encoding.Latin1.GetBytes(text)];
    }

    [Fact]
    public void RejectedCodecs() => Run("""
        alaw|-i PCM -c copy -f alaw
        mpjpeg|-i PNG -c copy -f mpjpeg
        mjpeg|-i MPEG2 -c copy -f mjpeg
        au|-i MS -c copy
        au|-i ALAC -c copy
        caf|-i AC3 -i PCM -map 0 -map 1 -c copy
        caf|-i MS -c copy
        swf|-i ALAC -c copy
        swf|-i MPEG2 -c copy
        wav|-i ALAC -c copy
        w64|-i ALAC -c copy
        wtv|-i ALAC -c copy
        asf|-i ALAC -c copy
        rm|-i ALAC -c copy
        oma|-i MS -c copy
        ivf|-i MPEG2 -c copy
        gxf|-i MJPEG -c copy
        mxf|-i GIF -c copy
        nut|-i MS -c copy
        """);

    [Fact]
    public void MuxerOptions() => Run("""
        aiff|-i PCM -c copy -write_id3v2 1
        aiff|-i PCM -c copy -write_id3v2 yes -id3v2_version 3 -metadata artist=x
        aiff|-i PCM -c copy -id3v2_version 5
        asf|-i MP3 -c copy -packet_size 50
        asf|-i MP3 -c copy -packet_size 2k
        asf|-i MP3 -c copy -metadata creation_time=2021-02-03T04:05:06Z
        caf|-i PCM -c copy -metadata creation_time=2021-02-03T04:05:06+01:00
        gif|-i GIF -c copy -loop 5 -final_delay 0x10
        gif|-i GIF -c copy -loop 65536
        gif|-i GIF -c copy -frames 1 -f image2
        gif|-i GIF -c copy -f image2pipe
        gif|-i GIF -c copy -f image2 -update 1
        png|-i PNG -c copy -f image2 -update true
        png|-i PNG -c copy -f image2 -update maybe
        gxf|-i MPEG2 -c copy
        mxf|-i MPEG2 -c copy -store_user_comments off
        mxf|-i MPEG2 -c copy -signal_standard 77
        mxf|-i MPEG2 -c copy -f mxf_opatom -mxf_audio_edit_rate 24
        mxf|-i PCM -c copy -f mxf_opatom -mxf_audio_edit_rate abc
        nut|-i MPEG2 -c copy -syncpoints none
        nut|-i MPEG2 -c copy -syncpoints none -strict experimental
        nut|-i MPEG2 -c copy -syncpoints timestamped -write_index 0
        spdif|-i AC3 -c copy -spdif_flags be
        spdif|-i AC3 -c copy -spdif_flags wrong
        """);

    [Fact]
    public void DemuxerOptions() => Run("""
        crc|-usetoc 1 -ss 2.5 -i fate:gapless/gapless.mp3 -c copy -f framecrc
        crc|-fflags +fastseek -ss 1000 -i fate:gapless/gapless.mp3 -c copy -f framecrc
        crc|-ignore_loop 0 -t 3 -i fate:gif/tc217.gif -c copy -f framecrc
        crc|-ignore_loop maybe -i fate:gif/tc217.gif -c copy -f framecrc
        crc|-min_delay -1 -i fate:gif/tc217.gif -c copy -f framecrc
        crc|-raw_packet_size 77 -f shn -i fate:lossless-audio/luckynight-partial.shn -c copy -f framecrc
        crc|-raw_packet_size 0 -f shn -i fate:lossless-audio/luckynight-partial.shn -c copy -f framecrc
        crc|-f s16le -sample_rate 8k -i fate:lossless-audio/luckynight-partial.shn -t 1 -c copy -f framecrc
        crc|-f s16le -sample_rate -1 -i fate:lossless-audio/luckynight-partial.shn -c copy -f framecrc
        crc|-raw_packet_size 1000 -i fate:g722/conf-adminmenu-162.g722 -t 1 -c copy -f framecrc
        crc|-raw_packet_size 16 -i IPU -c copy -f framecrc
        crc|-i IPU -c copy -f framecrc
        crc|-aa_fixed_key abc -i fate:aa/bush.aa -c copy -f framecrc
        """);

    /// <summary>Files that cannot seek, or not to where the option asks: some go on, some end.</summary>
    [Fact]
    public void FailedSeeks() => Run("""
        crc|-ss 2.9 -i fate:g723_1/saturation.tco -c copy -t 1.5 -f framecrc
        crc|-sseof -0.8 -i fate:g723_1/saturation.tco -c copy -f framecrc
        crc|-ss 2.9 -i fate:lossless-audio/luckynight-partial.shn -c copy -t 1.5 -f framecrc
        crc|-copyts -seek_timestamp 1 -noaccurate_seek -ss 1.5 -i fate:lossless-audio/luckynight-partial.shn -c copy -t 1.5 -f framecrc
        crc|-ss 0.37 -f png_pipe -i fate:png1/lena-rgb24.png -c copy -f framecrc
        crc|-ss 1 -i fate:aa/bush.aa -c copy -t 1 -f framecrc
        """);

    [Fact]
    public void CutFiles() => Run("""
        crc|-i AMR -c copy -f framecrc
        crc|-i WTV -c copy -f framecrc
        crc|-i AA -c copy -f framecrc
        crc|-f ifv -i IFV -c copy -f framecrc
        crc|-f rcwt -i RCWT -c copy -f framecrc
        crc|-f aiff -i AIFF -c copy -f framecrc
        crc|-f ape -i cut:77:lossless-audio/sine-24bit-mono-mac1326-c5000.ape -c copy -f framecrc
        crc|-f avs -i cut:10:creatureshock-avs/OUTATIME.AVS -c copy -f framecrc
        crc|-f au -i AU -c copy -f framecrc
        crc|-f ivf -i cut:20:vp8-test-vectors-r1/vp80-00-comprehensive-001.ivf -c copy -f framecrc
        crc|-f jpegxl_anim -i cut:9:jxl/newton.jxl -c copy -f framecrc
        crc|-f jpegxl_anim -i cut:500:jxl/newton.jxl -c copy -f framecrc
        crc|-f lxf -i LXF -c copy -f framecrc
        crc|-f nsv -i cut:37:nsv/witchblade-51kbps.nsv -c copy -f framecrc
        crc|-f sup -i cut:13:sub/pgs_sub.sup -c copy -f framecrc
        crc|-f yuv4mpegpipe -i Y4M -c copy -f framecrc
        """);

    /// <summary>Values where the demuxers do not expect them.</summary>
    [Fact]
    public void ChangedFiles() => Run("""
        crc|-f ea -i EA -c copy -t 1 -f framecrc
        crc|-f iamf -i IAMF -map 0 -c copy -t 1 -f framecrc
        crc|-f jacosub -i JSS -c copy -f framecrc
        """);

    [Fact]
    public void AmrBitRate() => AssertSameProbe(Source("AMR"));

    /// <summary>Output that cannot seek: what the muxers patch is still in the buffer, or stays as it was.</summary>
    [Theory]
    [InlineData("MP3", "asf"), InlineData("AC3", "rm"), InlineData("MPEG2", "wtv"), InlineData("MPEG2", "gxf"), InlineData("MPEG2", "mxf"), InlineData("PCM", "caf"), InlineData("PCM", "aiff"), InlineData("MPEG2", "nut"), InlineData("PCM", "au")]
    public void Pipe(string source, string format)
    {
        string[] args = ["-v", "quiet", "-i", Source(source), "-c", "copy", "-bitexact", "-f", format, "pipe:1"];
        var c = ExecAny(Path.Combine(RefDir, "ffmpeg"), args);
        var port = ExecAny("dotnet", [Path.Combine(AppContext.BaseDirectory, "sff.dll"), .. args]);
        Assert.Equal(c.Code, port.Code);
        Assert.True(c.Output.AsSpan().SequenceEqual(port.Output), $"{c.Output.Length} bytes, port {port.Output.Length}, first difference at {c.Output.AsSpan().CommonPrefixLength(port.Output)}");
    }

    /// <summary>A picture from a pipe that repeats.</summary>
    [Fact]
    public void ImagePipeLoop() => Run("""
        crc|-loop 1 -f png_pipe -i fate:png1/lena-rgb24.png -frames 4 -c copy -f framecrc
        crc|-loop 1 -i fate:png1/lena-rgb24.png -frames 4 -c copy -f framecrc
        """);
}
