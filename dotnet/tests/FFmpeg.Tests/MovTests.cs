using System.Text.Json;

namespace FFmpeg.Tests;

public class MovTests
{
    private const string Copy = "-map 0 -c copy -f framecrc";
    private const string V = "-f lavfi -i testsrc2=s=176x144:r=25:d=2", A = "-f lavfi -i sine=440:r=44100:d=2";

    [Theory]
    [InlineData("alac", "")] [InlineData("pcm_s16le", "")] [InlineData("pcm_s24be", "")] [InlineData("pcm_f64be", "")] [InlineData("pcm_u8", "")]
    [InlineData("pcm_mulaw", "")] [InlineData("adpcm_ima_qt", "")] [InlineData("adpcm_ms", "")] [InlineData("ac3", "")]
    public void AudioInMov(string codec, string extra) => Reference.AssertSame(Reference.Media($"mov-a-{codec}.mov", $"{A} -ac 2 -c:a {codec} {extra}"), Copy);

    [Theory]
    [InlineData("alac")] [InlineData("flac")] [InlineData("ac3")] [InlineData("eac3")] [InlineData("mp2")] [InlineData("pcm_s16le")]
    public void AudioInMp4(string codec) => Reference.AssertSame(Reference.Media($"mov-a-{codec}.mp4", $"{A} -c:a {codec}"), Copy);

    [Theory]
    [InlineData("mpeg2video", "")] [InlineData("mjpeg", "")] [InlineData("png", "")] [InlineData("prores_ks", "")] [InlineData("ffv1", "")]
    [InlineData("qtrle", "-pix_fmt pal8")] [InlineData("v210", "")] [InlineData("dvvideo", "-s 720x576 -pix_fmt yuv420p")] [InlineData("smc", "")]
    public void VideoInMov(string codec, string extra) =>
        Reference.AssertSame(Reference.Media($"mov-v-{codec}.mov", $"-f lavfi -i testsrc2=s=176x144:r=25:d=0.6 -c:v {codec} {extra}"), Copy);

    public static TheoryData<string, string> X264 => new()
    {
        { "x264aac.mp4", "-g 12 -c:a aac" }, { "x264mp3.mov", "-bf 3 -c:a libmp3lame" }, { "x264opus.mp4", "-g 12 -c:a libopus" },
        { "x264frag.mp4", "-g 10 -c:a aac -movflags frag_keyframe+empty_moov" },
        { "x264dash.mp4", "-g 10 -c:a libmp3lame -movflags frag_keyframe+empty_moov+default_base_moof+dash" },
        { "x264nego.mp4", "-g 10 -c:a aac -movflags negative_cts_offsets+faststart" },
    };

    private static string X264File(string name, string args) => Reference.Media("mov-" + name, $"{V} {A} -c:v libx264 -preset fast {args}", systemFFmpeg: true);

    [Theory, MemberData(nameof(X264))]
    public void H264(string name, string args) => Reference.AssertSame(X264File(name, args), Copy);

    [Theory]
    [InlineData("x264mp3.mov", "-bf 3 -c:a libmp3lame")]
    [InlineData("x264opus.mp4", "-g 12 -c:a libopus")]
    [InlineData("x264dash.mp4", "-g 10 -c:a libmp3lame -movflags frag_keyframe+empty_moov+default_base_moof+dash")]
    public void ProbeAndSeek(string name, string args)
    {
        string f = X264File(name, args);
        ProbeCompare.AssertStreams(f);
        foreach (string t in new[] { "0", "0.33", "1.1", "1.7" }) ProbeCompare.AssertPackets(f, t + "%+#8");
    }

    [Theory]
    [InlineData("mov/mov-1elist-1ctts.mov")] [InlineData("mov/mov-3elist.mov")] [InlineData("mov/mov-3elist-1ctts.mov")] [InlineData("mov/mov-1elist-noctts.mov")]
    [InlineData("mov/mov-elist-starts-ctts-2ndsample.mov")] [InlineData("mov/mov-1elist-ends-last-bframe.mov")] [InlineData("mov/mov-2elist-elist1-ends-bframe.mov")]
    [InlineData("mov/mov_ibi_elst_starts_b.mov")] [InlineData("mov/elst_ends_betn_b_and_i.mp4")] [InlineData("mov/frag_overlap.mp4")]
    [InlineData("mov/mov_neg_first_pts_discard.mov")] [InlineData("mov/mov_neg_first_pts_discard_vorbis.mp4")] [InlineData("mov/displaymatrix.mov")]
    [InlineData("mov/white_zombie_scrunch-part.mov")] [InlineData("mov/mp4-init-nonkeyframe.mp4")] [InlineData("mov/vfr-7-12-1-sequence.mp4")]
    [InlineData("mov/fcp_export8-236.mov")] [InlineData("mov/faststart-4gb-overflow.mov")] [InlineData("mov/mpegh_layout16.mp4")]
    [InlineData("h264/thezerotheorem-cut.mp4")] [InlineData("h264/wwwq_cut.mp4")] [InlineData("h264/extradata-reload-multi-stsd.mov")]
    public void FateSamples(string file)
    {
        string f = Reference.Fate(file);
        Reference.AssertSame(f, Copy);
    }

    [Theory]
    [InlineData("mov/mov-3elist.mov", "1.3")] [InlineData("mov/mov-2elist-elist1-ends-bframe.mov", "0.5")] [InlineData("mov/frag_overlap.mp4", "1")]
    [InlineData("mov/displaymatrix.mov", "0.7")] [InlineData("mov/fcp_export8-236.mov", "2")]
    public void FateSeek(string file, string time) => ProbeCompare.AssertPackets(Reference.Fate(file), time + "%+#10");

    [Fact]
    public void Damaged()
    {
        DemuxFuzz.Run(X264File("x264mp3.mov", "-bf 3 -c:a libmp3lame"), 40, "moov");
        DemuxFuzz.Run(X264File("x264dash.mp4", "-g 10 -c:a libmp3lame -movflags frag_keyframe+empty_moov+default_base_moof+dash"), 40, "moov");
        DemuxFuzz.Run(Reference.Fate("mov/mov-3elist.mov"), 40, "moov");
    }
}

/// <summary>Compares "ffmpeg-net probe" with ffprobe for the fields the port prints.</summary>
internal static class ProbeCompare
{
    private static readonly HashSet<string> s_ignored = ["sample_fmt", "pix_fmt", "profile", "tags"];

    public static void AssertStreams(string file) => Compare(file, [], "streams", "format");
    /// <summary>First packets after a seek: interval is START%+#COUNT.</summary>
    public static void AssertPackets(string file, string interval) => Compare(file, ["-show_packets", "-read_intervals", interval], "packets");

    private static void Compare(string file, string[] args, params string[] sections)
    {
        var r = JsonDocument.Parse(Reference.Exec(Path.Combine(Reference.RefDir, "ffprobe"), ["-v", "error", "-bitexact", "-show_streams", "-show_format", "-of", "json", .. args, file]));
        using var ms = new MemoryStream();
        Assert.Equal(0, Tool.Probe.Run([.. args, file], ms));
        var n = JsonDocument.Parse(ms.ToArray());
        foreach (string s in sections) Same(r.RootElement.GetProperty(s), n.RootElement.GetProperty(s), $"{file} {string.Join(' ', args)} {s}");
    }

    private static void Same(JsonElement r, JsonElement n, string path)
    {
        if (n.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in n.EnumerateObject())
            {
                if (s_ignored.Contains(p.Name)) continue;
                Assert.True(r.TryGetProperty(p.Name, out var v), $"{path}.{p.Name}: only in the port");
                Same(v, p.Value, $"{path}.{p.Name}");
            }
            foreach (string name in new[] { "start_pts", "duration_ts", "bit_rate", "nb_frames", "pts", "dts", "duration", "pos", "side_data_list", "extradata_size" })
                Assert.True(!r.TryGetProperty(name, out _) || n.TryGetProperty(name, out _), $"{path}.{name}: missing in the port");
        }
        else if (n.ValueKind == JsonValueKind.Array)
        {
            Assert.True(r.GetArrayLength() == n.GetArrayLength(), $"{path}: {r.GetArrayLength()} entries, port {n.GetArrayLength()}");
            for (int i = 0; i < n.GetArrayLength(); i++) Same(r[i], n[i], $"{path}[{i}]");
        }
        else Assert.True(r.ToString() == n.ToString(), $"{path}: {r}, port {n}");
    }
}
