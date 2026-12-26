using System.Text;
using static FFmpeg.Tests.Reference;

namespace FFmpeg.Tests;

/// <summary>Compares "ffmpeg-net probe" with ffprobe: the whole output and the exit code.</summary>
internal static class ProbeCompare
{
    public static void AssertStreams(string file) => Same("-bitexact", "-show_streams", "-show_format", "-show_programs", "-show_chapters", file);
    /// <summary>First packets after a seek: interval is START%+#COUNT.</summary>
    public static void AssertPackets(string file, string interval) => Same("-show_packets", "-of", "compact", "-read_intervals", interval, file);

    public static void Same(params string[] args)
    {
        var (code, expected, _) = ExecAny(Path.Combine(RefDir, "ffprobe"), ["-v", "quiet", .. args]);
        using var ms = new MemoryStream();
        int port = Tool.Probe.Run(args, ms);
        string text = string.Join(' ', args);
        Assert.True(code == port, $"{text}: exit code {code}, port {port}");
        string[] r = Encoding.Latin1.GetString(expected).Split('\n'), n = Encoding.Latin1.GetString(ms.ToArray()).Split('\n');
        for (int i = 0; i < Math.Max(r.Length, n.Length); i++)
            if (r.ElementAtOrDefault(i) != n.ElementAtOrDefault(i)) Assert.Fail($"{text}: line {i + 1}: {r.ElementAtOrDefault(i)} | port: {n.ElementAtOrDefault(i)}");
    }
}

public class ProbeTests
{
    private static string Ts => Media("cli-x264.ts", "-f lavfi -i testsrc2=s=176x144:r=25:d=1.5 -f lavfi -i sine=440:r=44100:d=1.5 -c:v libx264 -preset fast -g 12 -c:a aac", systemFFmpeg: true);

    /// <summary>TS and MOV are files made by a test; other names are FATE samples.</summary>
    private static string[] Arguments(string line) =>
        [.. line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static a => a == "TS" ? Ts : a == "MOV" ? Fate("mov/displaymatrix.mov") : a.StartsWith("fate:") ? Fate(a[5..]) : a)];

    private static void Run(string lines) => FilterTests.Run(lines, static l => ProbeCompare.Same(Arguments(l)));

    [Fact]
    public void Writers() => Run("""
        -show_streams -show_format -show_programs -show_chapters -show_packets -show_frames -of default TS
        -show_streams -show_format -show_programs -show_chapters -show_packets -show_frames -of json TS
        -show_streams -show_format -show_programs -show_chapters -show_packets -show_frames -of xml TS
        -show_streams -show_format -show_programs -show_chapters -show_packets -show_frames -of flat TS
        -show_streams -show_format -show_programs -show_chapters -show_packets -show_frames -of ini TS
        -show_streams -show_format -show_programs -show_chapters -show_packets -show_frames -of csv TS
        -show_streams -show_format -show_programs -show_chapters -show_packets -show_frames -of compact TS
        -show_streams -show_format -of default=nw=1:nk=1 MOV
        -show_streams -show_format -of json=c=1 MOV
        -show_streams -show_format -of xml=q=1 MOV
        -show_streams -show_format -of flat=s=_:h=0 MOV
        -show_streams -show_format -of ini=h=0 MOV
        -show_streams -show_format -of csv=p=0:s=x:e=c MOV
        -show_streams -show_format -of compact=nk=1 MOV
        -show_format -of nosuch MOV
        """);

    /// <summary>Dynamic metadata: HDR10+, HDR Vivid, Dolby Vision, ambient viewing environment, timecodes, LCEVC; and which of packet and stream wins.</summary>
    [Fact]
    public void DynamicMetadata() => Run("""
        -show_streams -show_frames fate:hevc/hdr10_plus_h265_sample.hevc
        -show_streams -show_frames fate:hevc/hdr10plus-padded-1f.mp4
        -show_streams -show_frames -of json fate:hevc/hdr_vivid_h265_sample.hevc
        -show_streams -show_frames -show_packets fate:hevc/dv84.mov
        -show_streams -show_frames fate:mov/dovi-p7.mp4
        -show_streams -show_frames fate:mov/dovi-p7-hvce.mp4
        -show_streams -show_frames fate:mkv/dovi-p7-hvce.mkv
        -show_streams -show_frames -show_packets -of xml fate:mkv/hdr10_plus_vp9_sample.webm
        -show_streams -show_frames fate:mkv/hdr10tags-both.mkv
        -show_streams -show_frames -side_data_prefer_packet mastering_display_metadata,content_light_level fate:mkv/hdr10tags-both.mkv
        """);

    /// <summary>View IDs, 3D reference displays and the exported options of a multiview decoder.</summary>
    [Fact]
    public void Multiview() => Run("""
        -show_streams -show_frames -select_streams v:0 -read_intervals %+#3 fate:hevc/multiview.mov
        -show_streams -show_frames -read_intervals %+#3 fate:hevc/mv_nuh_layer_id.bit
        -show_streams -show_frames -read_intervals %+#3 fate:hevc/alpha.mp4
        """);

    [Fact]
    public void Options() => Run("""
        -pretty -show_streams -show_format -show_packets TS
        -unit -prefix -show_streams -show_format TS
        -sexagesimal -show_format -show_entries packet=pts_time TS
        -show_entries stream=codec_name,width:format=duration TS
        -show_entries stream=codec_name:stream_tags=language -of csv=p=0 TS
        -show_entries frame=pts,pict_type -select_streams v:0 -of csv TS
        -show_entries packet -select_streams a -of csv TS
        -show_entries tags MOV
        -show_entries stream_side_data MOV
        -show_entries nosuch=1 MOV
        -show_data -show_data_hash md5 -show_packets -show_streams TS
        -show_data -data_dump_format base64 -show_data_hash CRC32 -show_streams TS
        -count_frames -count_packets -show_streams TS
        -analyze_frames -show_streams TS
        -read_intervals 0.3%+0.2 -show_packets TS
        -read_intervals %+#5,0.5%+#3 -show_packets TS
        -read_intervals 0.1%0.2,+0.3%+#3 -show_entries frame=pts_time TS
        -show_optional_fields never -show_streams TS
        -show_optional_fields always -show_streams -of json TS
        -noprivate -show_streams TS
        -print_filename foo -show_format TS
        -f h264 -show_format TS
        -show_pixel_formats -of json
        -sections
        -show_library_versions
        -show_error /nonexistent
        -show_error -of json /nonexistent
        -show_format /nonexistent
        -show_nosuch TS
        """);

    [Fact]
    public void Samples() => Run("""
        -show_format -show_streams -show_packets -show_frames -of compact MOV
        -show_format -show_streams -show_packets -show_frames -of compact fate:hevc/frame-packing-changed.hevc
        -show_format -show_streams -show_packets -show_frames -of compact fate:hevc/atc-sei-reset.hevc
        -show_format -show_streams -show_packets -show_frames -of compact fate:mov/spherical.mov
        -show_format -show_streams -show_packets -show_frames -of compact fate:mkv/spherical.mkv
        -show_format -show_streams -show_packets -show_frames -of compact fate:ac3/millers_crossing_4.0.ac3
        -show_format -show_streams -show_packets -show_frames -of compact fate:sub/Closedcaption_rollup.m2v
        -show_format -show_streams -show_packets -show_frames -of compact fate:ogg-opus/chained-meta.ogg
        -show_format -show_streams -show_packets -show_frames -of compact fate:apng/015.png
        -show_format -show_streams -show_packets -show_frames -of compact fate:h264/interlaced_crop.mp4
        -show_format -show_streams -show_chapters -of json fate:mkv/multiple_editions.mkv
        -show_format -show_streams fate:id3v2/id3v2_priv.mp3
        -show_format -show_streams fate:gapless/gapless-itunes.mp3
        """);

    [Fact]
    public void ImageTags() => Run("""
        -show_streams -show_packets -show_frames fate:exif/image_small.jpg
        -show_streams -show_packets -show_frames fate:exif/image_small.tiff
        -show_streams -show_packets -show_frames fate:jpg/Landscape_5.jpg
        -show_streams -show_packets -show_frames fate:CCITT_fax/G31D.TIF
        -show_streams -show_packets -show_frames fate:cover_art/luckynight_cover.wv
        -show_streams -show_packets -show_frames fate:png1/lena-int_rgb24.png
        """);

    [Fact]
    public void GroupsAndSubtitles() => Run("""
        -show_format -show_streams -show_stream_groups -of json fate:dv/dvcprohd_1080p25.mov
        -show_format -show_streams -show_stream_groups fate:mpegts/dovi-p7.ts
        -show_streams -show_packets -show_frames -of compact fate:sub/SubRip_capability_tester.srt
        -show_streams -show_packets -show_frames -of compact fate:sub/pgs_sub.sup
        """);

    /// <summary>The EXIF data goes into PNG files too. The compressed picture depends on the zlib in use and is left out.</summary>
    [Theory]
    [InlineData("exif/image_small.jpg")]
    [InlineData("exif/image_small.tiff")]
    [InlineData("jpg/Landscape_5.jpg")]
    public void ExifInPng(string sample)
    {
        string input = Fate(sample), output = Path.Combine(Path.GetTempPath(), $"exif-{Guid.NewGuid():N}.png");
        try
        {
            string[] args = ["-i", input, "-frames:v", "1", "-pix_fmt", "rgb24", "-sws_flags", "bitexact", "-y", output];
            Assert.Equal(0, ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", .. args]).Code);
            string expected = Chunks(File.ReadAllBytes(output));
            Assert.Contains("eXIf", expected);
            Assert.Equal(0, Tool.Program.Main(args));
            Assert.Equal(expected, Chunks(File.ReadAllBytes(output)));
        }
        finally { File.Delete(output); }
    }

    private static string Chunks(byte[] png)
    {
        var sb = new StringBuilder();
        for (int p = 8; p < png.Length;)
        {
            int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(p));
            string type = Encoding.ASCII.GetString(png, p + 4, 4);
            if (type != "IDAT") sb.Append(type).Append(' ').AppendLine(Convert.ToHexString(png, p + 8, size));
            p += size + 12;
        }
        return sb.ToString();
    }
}
