using System.Text;
using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Muxing of stream groups: IAMF, LCEVC, track references and gain maps. Files must be equal, errors must be errors in both.</summary>
public class StreamGroupTests
{
    private static readonly string Specs = Path.Combine(DotnetDir, "../tests");

    /// <summary>"name.ext|arguments": ! in front expects an error. {S} is the FATE test folder, {F} the samples.</summary>
    private static void Same(string lines) => Run(lines, static l =>
    {
        bool fails = l[0] == '!';
        string[] f = l.TrimStart('!').Split('|', 2);
        string output = Path.Combine(Path.GetTempPath(), $"grp-{Guid.NewGuid():N}.{f[0]}");
        string[] args = ["-bitexact", .. f[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static a => a.StartsWith("{F}", StringComparison.Ordinal) ? Fate(a[4..]) : a.Replace("{S}", Specs, StringComparison.Ordinal)), "-bitexact", "-y", output];
        try
        {
            if (fails)
            {
                Assert.NotEqual(0, ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", .. args]).Code);
                Assert.NotEqual(0, Tool.Program.Main(["-v", "quiet", .. args]));
                return;
            }
            Reference.FFmpeg(args);
            byte[] expected = File.ReadAllBytes(output);
            File.Delete(output);
            Assert.Equal(0, Tool.Program.Main(["-v", "quiet", .. args]));
            byte[] actual = File.ReadAllBytes(output);
            Assert.True(expected.Length > 0, "no output");
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{expected.Length} bytes, port {actual.Length}, first difference at {expected.AsSpan().CommonPrefixLength(actual)}");
        }
        finally { File.Delete(output); }
    });

    private static string Iamf(string codec, string layout, int streams, string maps, string graph, int channels, string presentation = "", string second = "")
    {
        var b = new StringBuilder("-f lavfi -i aevalsrc=exprs=").AppendJoin('|', Enumerable.Range(1, channels).Select(static c => $"sin({c}00*2*PI*t)*0.4")).Append(":s=48000:d=0.5");
        if (graph != "") b.Append($" -auto_conversion_filters -/filter_complex {{S}}/filtergraphs/{graph}");
        b.Append($" -/stream_group {{S}}/streamgroups/audio_element-{layout}");
        if (second != "") b.Append($" -/stream_group {{S}}/streamgroups/audio_element-{second}");
        b.Append($" -/stream_group {{S}}/streamgroups/mix_presentation-{(presentation == "" ? layout : presentation)}");
        for (int i = 0; i < streams; i++) b.Append($" -streamid {i}:{i}");
        foreach (string m in maps.Split(' ', StringSplitOptions.RemoveEmptyEntries)) b.Append($" -map [{m}]");
        return b.Append($" -c:a {codec} -strict -2").ToString();
    }

    [Theory]
    [InlineData("iamf", "flac")]
    [InlineData("iamf", "pcm_s16le")]
    [InlineData("mp4", "flac")]
    [InlineData("mp4", "pcm_s16le")]
    public void IamfMuxers(string ext, string codec)
    {
        string[] lines =
        [
            Iamf(codec, "stereo", 1, "", "", 2),
            Iamf(codec, "5_1_4", 6, "FRONT SIDE CENTER LFE TOP_FRONT TOP_BACK", "iamf_5_1_4", 10),
            Iamf(codec, "7_1_4", 7, "FRONT TOP_FRONT CENTER LFE SIDE BACK TOP_BACK", "iamf_7_1_4", 12),
            Iamf(codec, "9_1_6", 10, "FRONT FRONT_CENTER SIDE BACK TOP_FRONT TOP_SIDE TOP_BACK CENTER LFE STEREO", "iamf_9_1_6", 12, second: "9_1_6-stereo"),
            Iamf(codec, "ambisonic_1", 4, "MONO0 MONO1 MONO2 MONO3", "iamf_ambisonic_1", 4),
            Iamf(codec, "ambisonic_1-projection", 4, "MONO0 MONO1 MONO2 MONO3", "iamf_ambisonic_1", 4, "ambisonic_1"),
        ];
        Same(string.Join('\n', lines.Select(l => $"{ext}|{l}")));
    }

    private const string Four = "-map 0 -c copy -streamid 0:0 -streamid 1:1 -streamid 2:2 -streamid 3:3 -stream_group map=0=0:st=0:st=1:st=2:st=3 -stream_group map=0=1:stg=0";

    [Fact]
    public void IamfCopies() => Same($"""
        iamf|-i {"{F}"}/iamf/test_000059.iamf {Four}
        mp4|-i {"{F}"}/iamf/test_000059.iamf {Four}
        mp4|-i {"{F}"}/iamf/test_000113.iamf {Four}
        mp4|-i {"{F}"}/iamf/test_000113.iamf {Four} -movflags empty_moov+default_base_moof -frag_duration 300000
        !mp4|-i {"{F}"}/iamf/test_000113.iamf -map 0 -c copy -stream_group map=0=0:st=0:st=1:st=2:st=3 -stream_group map=0=1:stg=0
        !mp4|-i {"{F}"}/iamf/test_000113.iamf -map 0 -c copy -streamid 1:1 -streamid 2:2 -streamid 3:3 -stream_group map=0=1:st=0:st=1:st=2:st=3
        """);

    /// <summary>The substreams of one MP4 track: packets, a seek, the groups and a remux to IAMF.</summary>
    [Fact]
    public void IamfInMp4()
    {
        string args = $"-i {Fate("iamf/test_000113.iamf")} {Four}";
        foreach (string f in new[] { Media("grp-iamf.mp4", args), Media("grp-iamf-frag.mp4", args + " -movflags empty_moov+default_base_moof -frag_duration 300000") })
        {
            AssertSame(f, "-map 0 -c copy -f framecrc");
            AssertSame(f, "-map 0 -c copy -f framecrc", "-ss 1");
            ProbeCompare.Same("-show_format", "-show_streams", "-show_stream_groups", "-show_packets", f);
            DemuxFuzz.Run(f, 40);
        }
        DemuxFuzz.Run(Fate("iamf/test_000113.iamf"), 40);
    }

    [Fact]
    public void Lcevc()
    {
        var b = new StringBuilder();
        foreach (string file in new[] { "H264_480x200p_8bit8bit_1D_dd_dualTrack.mp4", "H264_640x360p_8bit8bit_2D_dd_dualTrack.ts", "HEVC_640x360p_8bit8bit_2D_dd_dualTrack.ts", "VVC_640x360p_8bit8bit_2D_dd_dualTrack.ts" })
            foreach (string ext in new[] { "mp4", "mov", "ts", "mkv" })
            {
                string source = $"{ext}|-i {{F}}/lcevc/L_{file} -map 0 -c copy";
                b.Append(source).Append('\n').Append(source).Append(" -stream_group map=0=0:st=0:st=1\n");
            }
        Same(b.ToString() + "!mp4|-i {F}/lcevc/L_H264_480x200p_8bit8bit_1D_dd_dualTrack.mp4 -map 0:0 -map 0:0 -c copy -stream_group type=lcevc:st=0:st=1:el_index=1");
    }

    [Fact]
    public void GainMaps()
    {
        string graph = "-f lavfi -i testsrc2=s=64x48:r=1:d=1 -filter_complex setparams=color_trc=smpte2084:color_primaries=bt2020,scale,split[a][hdr];[a]setparams=color_trc=iec61966-2-1:color_primaries=bt709,split[b][sdr];[b]scale[base];[sdr][hdr]gainmap=mode=MODE,scale[gain] " +
            "-map [base] -map [gain] -stream_group type=gain_map:st=0:st=1:el_index=1 -pix_fmt yuvj444p -c:v mjpeg -bitexact -f jpeg_mpf";
        const string group = "-map 0:0 -map 0:1 -stream_group type=gain_map:st=0:st=1:el_index=1";
        foreach (string mode in new[] { "maxrgb", "rgb" })
        {
            string f = Media($"grp-gain-{mode}.jpg", graph.Replace("MODE", mode, StringComparison.Ordinal));
            ProbeCompare.Same("-show_frames", "-show_streams", "-show_stream_groups", f);
            string incompatible = mode == "rgb" ? "!" : "";
            Same($"""
                jpg|-i {f} {group} -c:v mjpeg -f jpeg_mpf
                jpg|-i {f} {group} -c copy -f jpeg_mpf
                jpg|-i {f} {group} -c:v mjpeg -xmp_gain_map 0 -f jpeg_mpf
                {incompatible}jpg|-i {f} {group} -c:v mjpeg -xmp_gain_map 1 -f jpeg_mpf
                jpg|-i {f} {group} -c:v mjpeg -huffman default -f jpeg_mpf
                jpg|-i {f} {group.Replace("0:0", "0:1", StringComparison.Ordinal)} -c copy -f jpeg_mpf
                !jpg|-i {f} -map 0 -c copy -f jpeg_mpf
                !jpg|-i {f} -map 0:0 -map 0:1 -stream_group type=gain_map:st=0:st=1:el_index=0 -c copy -f jpeg_mpf
                """);
        }
    }
}
