using System.Diagnostics;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Tests;

/// <summary>Subtitle formats and codecs against the reference (tests/fate/subtitles.mak and more).</summary>
public class SubtitleTests
{
    private const string Palette = "0,1,ff,ffff,ffffff,ff00ff,1234,554433,334455,887766,223344,ee00dd,00ddee,ddee00,112233,abcdef";

    private static readonly string[] s_text =
    [
        "1ededcbd7b.ass", "AQTitle_capability_tester.aqt", "JACOsub_capability_tester.jss", "MPL2_capability_tester.txt", "MPSub_capability_tester.sub",
        "MPSub_capability_tester_frames.sub", "MicroDVD_capability_tester.sub", "MovText_capability_tester.mp4", "PJS_capability_tester.pjs",
        "RealText_capability_tester.rt", "SAMI_capability_tester.smi", "SAMI_multilang_tweak_tester.smi", "STL_capability_tester.stl",
        "SubRip_capability_tester.srt", "SubViewer1_capability_tester.sub", "SubViewer_capability_tester.sub", "VPlayer_capability_tester.txt",
        "WebVTT_capability_tester.vtt", "WebVTT_extended_tester.vtt", "a9-misc.ssa", "badsyntax.srt", "empty-events-2167.srt", "madness.srt",
        "test-lrc-ms.lrc", "test-lrc.lrc", "ticket5032-rrn.srt",
    ];

    private static readonly string[] s_bitmap = ["dvbsubtest_filter.ts", "vobsub.idx", "pgs_sub.sup"];

    private static string Sub(string name)
    {
        if (name == "vobsub.idx") Reference.Fate("sub/vobsub.sub");
        return Reference.Fate("sub/" + name);
    }

    public static TheoryData<string> Text => [.. s_text];
    public static TheoryData<string> Bitmap => [.. s_bitmap];
    public static TheoryData<string> Captions => [.. Directory.GetFiles(Path.Combine(Reference.DotnetDir, "../tests"), "sub-scc-*.scc").Select(static f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    [Theory, MemberData(nameof(Text))]
    public void ReadsText(string name)
    {
        // Two samples are in windows-1250; the reference refuses them without it.
        string options = name.StartsWith("AQTitle", StringComparison.Ordinal) || name.StartsWith("SubViewer1", StringComparison.Ordinal) ? "-sub_charenc windows-1250" : "";
        Reference.AssertSame(Sub(name), "-f ass", options);
        Reference.AssertSame(Sub(name), "-map 0 -c copy -f framecrc");
    }

    [Theory]
    [InlineData("SubRip_capability_tester.srt")]
    [InlineData("WebVTT_extended_tester.vtt")]
    [InlineData("1ededcbd7b.ass")]
    [InlineData("MovText_capability_tester.mp4")]
    [InlineData("madness.srt")]
    public void WritesText(string name)
    {
        string file = Sub(name);
        foreach (string args in (string[])["-f webvtt", "-f srt", "-c:s text -f srt", "-f ttml", "-c:s mov_text -f mp4",
            "-c:s mov_text -f mp4 -movflags +frag_keyframe+empty_moov", "-f matroska", "-f webm"])
            Reference.AssertSame(file, args);
    }

    [Theory]
    [InlineData("MicroDVD_capability_tester.sub", "microdvd")]
    [InlineData("JACOsub_capability_tester.jss", "jacosub")]
    [InlineData("test-lrc.lrc", "lrc")]
    [InlineData("test-lrc-ms.lrc", "lrc -precision 3")]
    [InlineData("a9-misc.ssa", "ass")]
    [InlineData("1ededcbd7b.ass", "matroska")]
    [InlineData("ticket5032-rrn.srt", "srt")]
    [InlineData("empty-events-2167.srt", "srt")]
    [InlineData("witch.scc", "scc")]
    [InlineData("witch.scc", "rcwt")]
    [InlineData("pgs_sub.sup", "sup")]
    [InlineData("pgs_sub.sup", "matroska")]
    public void Remuxes(string name, string format) => Reference.AssertSame(Sub(name), "-map 0 -c copy -f " + format);

    [Theory]
    [InlineData("windows-1250")]
    [InlineData("cp1251")]
    public void ConvertsCharset(string charset) => Reference.AssertSame(Sub("cp1251-subtitles.sub"), "-f ass", "-sub_charenc " + charset);

    [Theory]
    [InlineData("WebVTT_timestamp_map.vtt")]
    [InlineData("WebVTT_timestamp_map_block.vtt")]
    [InlineData("WebVTT_timestamp_map_invalid.vtt")]
    [InlineData("WebVTT_timestamp_map_nolocal.vtt")]
    [InlineData("WebVTT_timestamp_map_range.vtt")]
    public void MapsWebVttTimestamps(string name) => Reference.AssertSame(Sub(name), "-map 0 -c copy -f framecrc", "-timestamp_map 1");

    [Fact]
    public void WritesKaraoke() => Reference.AssertSame(Path.Combine(Reference.DotnetDir, "../tests/sub-karaoke.ass"), "-f webvtt");

    /// <summary>The readers recognise UTF-8, UTF-16LE and UTF-16BE by their byte order mark.</summary>
    [Theory]
    [InlineData("SubRip_capability_tester.srt")]
    [InlineData("1ededcbd7b.ass")]
    [InlineData("SAMI_capability_tester.smi")]
    [InlineData("WebVTT_capability_tester.vtt")]
    [InlineData("RealText_capability_tester.rt")]
    public void DetectsByteOrderMark(string name)
    {
        string text = Encoding.UTF8.GetString(File.ReadAllBytes(Sub(name))).TrimStart('\ufeff');
        foreach (var encoding in (Encoding[])[new UTF8Encoding(true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true)])
        {
            string tmp = Path.Combine(Path.GetTempPath(), $"bom-{Environment.ProcessId}-{encoding.CodePage}-{name}");
            try
            {
                File.WriteAllText(tmp, text, encoding);
                Reference.AssertSame(tmp, "-f ass");
                Reference.AssertSame(tmp, "-map 0 -c copy -f framecrc");
            }
            finally { File.Delete(tmp); }
        }
    }

    [Theory, MemberData(nameof(Captions))]
    public void DecodesClosedCaptions(string name)
    {
        string file = Path.Combine(Reference.DotnetDir, "../tests", name);
        Reference.AssertSame(file, "-f ass");
        Reference.AssertSame(file, "-f ass", "-real_time 1 -real_time_latency_msec 0");
    }

    [Fact]
    public void DecodesSecondCaptionChannel() =>
        Reference.AssertSame(Path.Combine(Reference.DotnetDir, "../tests/sub-scc-channel.scc"), "-f ass", "-data_channel 2");

    [Theory, MemberData(nameof(Bitmap))]
    public void TranscodesBitmaps(string name)
    {
        string file = Sub(name);
        Reference.AssertSame(file, "-map s:0 -c copy -f framecrc");
        foreach (string args in (string[])["-c:s dvbsub -f framecrc", "-c:s dvbsub -min_bpp 8 -f framecrc", "-c:s dvdsub -f framecrc", "-c:s xsub -f framecrc",
            $"-c:s dvdsub -even_rows_fix 1 -palette {Palette} -f framecrc", "-c:s dvbsub -f matroska", "-c:s dvdsub -f matroska", "-c:s dvbsub -f mpegts"])
            if (name != "pgs_sub.sup" || !args.Contains("xsub", StringComparison.Ordinal)) // its last subtitle has no end, which XSUB cannot store
                Reference.AssertSame(file, "-map s:0 " + args);
        foreach (string options in (string[])["-compute_edt 1", "-compute_clut 1", "-fix_sub_duration"])
            if (options == "-fix_sub_duration" || name == "dvbsubtest_filter.ts")
                Reference.AssertSame(file, "-map s:0 -c:s dvbsub -f framecrc", options);
    }

    /// <summary>Bitmap and text tracks made by the reference, read back from every container.</summary>
    [Theory]
    [InlineData("dvbsubtest_filter.ts", "xsub", "avi")]
    [InlineData("dvbsubtest_filter.ts", "dvbsub", "mkv")]
    [InlineData("dvbsubtest_filter.ts", "dvbsub", "ts")]
    [InlineData("vobsub.idx", "dvdsub", "mkv")]
    [InlineData("vobsub.idx", "dvdsub", "mp4")]
    [InlineData("vobsub.idx", "dvdsub", "mpg")]
    [InlineData("pgs_sub.sup", "copy", "mkv")]
    [InlineData("pgs_sub.sup", "copy", "m2ts")]
    [InlineData("SubRip_capability_tester.srt", "mov_text", "mov")]
    [InlineData("SubRip_capability_tester.srt", "mov_text", "mp4")]
    [InlineData("SubRip_capability_tester.srt", "ass", "mkv")]
    [InlineData("SubRip_capability_tester.srt", "srt", "mkv")]
    [InlineData("WebVTT_capability_tester.vtt", "webvtt", "webm")]
    public void ReadsTracks(string name, string codec, string container)
    {
        string file = Reference.Media($"sub-{codec}-{Path.GetFileNameWithoutExtension(name)}.{container}", $"-i {Sub(name)} -map s:0 -c:s {codec}");
        Reference.AssertSame(file, "-map 0 -c copy -f framecrc");
        if (codec == "mov_text") Reference.AssertSame(file, "-map 0 -c copy -f mp4");
        else if (codec != "xsub") Reference.AssertSame(file, "-map 0 -c copy -f matroska"); // which has no mapping for these two
        Reference.AssertSame(file, Array.IndexOf(s_bitmap, name) >= 0 ? "-map 0 -c:s dvbsub -f framecrc" : "-map 0 -c:s ass -f framecrc");
    }

    /// <summary>Only SharpFFException may escape from the demuxers, decoders and encoders.</summary>
    [Fact]
    public void SurvivesDamage()
    {
        foreach (string name in (string[])[.. s_text, .. s_bitmap, "witch.scc"]) Damage(Sub(name), 24);
        foreach (string name in (string[])["sub-scc-rollup.scc", "sub-scc-extended.scc"]) Damage(Path.Combine(Reference.DotnetDir, "../tests", name), 24);
        Damage(Reference.Media("sub-xsub-dvbsubtest_filter.avi", $"-i {Sub("dvbsubtest_filter.ts")} -map s:0 -c:s xsub"), 24);
    }

    private static void Damage(string file, int iterations)
    {
        iterations *= int.TryParse(Environment.GetEnvironmentVariable("FUZZ_FACTOR"), out int f) ? f : 1;
        byte[] data = File.ReadAllBytes(file);
        if (data.Length > 400_000) data = data[..400_000];
        string tmp = Path.Combine(Path.GetTempPath(), $"subfuzz-{Environment.ProcessId}{Path.GetExtension(file)}"), pair = Path.ChangeExtension(tmp, ".sub");
        bool vobsub = file.EndsWith(".idx", StringComparison.Ordinal);
        byte[] second = vobsub ? File.ReadAllBytes(Path.ChangeExtension(file, ".sub")) : [];
        try
        {
            for (int i = 0; i < iterations; i++)
            {
                var rnd = new Random(i);
                bool other = vobsub && i % 2 == 0;
                File.WriteAllBytes(tmp, other ? data : Break(data, rnd, i));
                if (vobsub) File.WriteAllBytes(pair, other ? Break(second, rnd, i) : second);
                var time = Stopwatch.StartNew();
                try { DecodeAll(tmp); }
                catch (SharpFFException) { }
                catch (Exception e) { throw new InvalidOperationException($"{file}, iteration {i}: {e.Message}", e); }
                Assert.True(time.ElapsedMilliseconds < 10_000, $"{file}, iteration {i}: {time.ElapsedMilliseconds} ms");
            }
        }
        finally
        {
            File.Delete(tmp);
            File.Delete(pair);
        }
    }

    private static byte[] Break(byte[] data, Random rnd, int i)
    {
        if (i % 4 == 3) return data[..rnd.Next(data.Length)];
        byte[] d = (byte[])data.Clone();
        for (int n = (i % 4) switch { 0 => 3, 1 => 30, _ => 1 + d.Length / 50 }; n > 0; n--)
            d[rnd.Next(d.Length)] = rnd.Next(3) switch { 0 => (byte)"\n<>{}\\:,&;-0 9"[rnd.Next(14)], 1 => (byte)rnd.Next(256), _ => d[rnd.Next(d.Length)] };
        return d;
    }

    private static void DecodeAll(string file)
    {
        using var demux = FormatRegistry.Open(file);
        using var pkt = new Packet();
        var decoders = new Dictionary<int, (SubtitleDecoder, SubtitleEncoder[])>();
        var sub = new Subtitle();
        for (int n = 0; n < 5000 && demux.ReadFrame(pkt); n++)
        {
            var st = demux.Streams[pkt.StreamIndex];
            if (SubtitleRegistry.FindDecoder(st.Par.CodecId) is { } info)
            {
                if (!decoders.TryGetValue(st.Index, out var d))
                {
                    var dec = info.Create(st.Par, []);
                    dec.PacketTimeBase = st.TimeBase;
                    decoders[st.Index] = d = (dec, Encoders(dec));
                }
                try
                {
                    if (d.Item1.TryDecode(pkt, sub))
                        foreach (var e in d.Item2)
                            try { e.Encode(sub); } catch (SharpFFException) { }
                }
                catch (SharpFFException) { }
            }
            pkt.Unref();
        }
        foreach (var (dec, enc) in decoders.Values)
        {
            foreach (var e in enc) e.Dispose();
            dec.Dispose();
        }
    }

    private static SubtitleEncoder[] Encoders(SubtitleDecoder dec)
    {
        bool text = (CodecDescriptors.TryGet(dec.Par.CodecId)!.Props & CodecProps.TextSub) != 0;
        var list = new List<SubtitleEncoder>();
        foreach (string name in text ? (string[])["ass", "srt", "webvtt", "ttml", "mov_text", "text"] : ["dvbsub", "dvdsub", "xsub"])
        {
            var info = SubtitleRegistry.FindEncoder(name)!;
            try { list.Add(info.Create(new CodecParameters { CodecType = MediaType.Subtitle, CodecId = info.Id, Width = 720, Height = 576 }, dec.Header, [])); }
            catch (SharpFFException) { }
        }
        return [.. list];
    }

    /// <summary>CPU time of this thread, which other load on the machine does not change (Linux; elapsed time elsewhere).</summary>
    private static double ThreadCpuMs() => File.Exists("/proc/thread-self/schedstat")
        ? long.Parse(File.ReadAllText("/proc/thread-self/schedstat").Split(' ')[0]) / 1e6
        : Stopwatch.GetElapsedTime(0).TotalMilliseconds;

    /// <summary>Eight times the input must not take much more than eight times the time.</summary>
    [Theory]
    [InlineData("srt", "1\n00:00:01,000 --> 00:00:02,000\n", "<")]
    [InlineData("srt", "1\n00:00:01,000 --> 00:00:02,000\n", "<b>")]
    [InlineData("srt", "1\n00:00:01,000 --> 00:00:02,000\n", "<font color=")]
    [InlineData("srt", "1\n00:00:01,000 --> 00:00:02,000\n", "{")]
    [InlineData("srt", "", "1\n00:00:01,000 --> 00:00:02,000\nx\n\n")]
    [InlineData("vtt", "WEBVTT\n\n00:01.000 --> 00:02.000\n", "<")]
    [InlineData("vtt", "WEBVTT\n\n00:01.000 --> 00:02.000\n", "&")]
    [InlineData("smi", "<SAMI>\n<SYNC Start=1><P>", "<")]
    [InlineData("smi", "<SAMI>\n", "<SYNC Start=1><P>a")]
    [InlineData("rt", "<window>\n", "<time begin=\"1\"/>a<")]
    [InlineData("ass", "[Script Info]\nScriptType: v4.00+\n[Events]\n", "Dialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,a\n")]
    [InlineData("ass", "[Script Info]\nScriptType: v4.00+\n[Events]\nDialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,", "{\\b1")]
    [InlineData("sub", "{0}{10}", "{y:b}")]
    [InlineData("jss", "#T100\n0:00:01.00 0:00:02.00 D ", "\\")]
    [InlineData("lrc", "[ti:a]\n", "[00:01.00]")]
    [InlineData("scc", "Scenarist_SCC V1.0\n\n", "00:00:01:00\t9420 9420 94ad 94ad c8e5\n\n")]
    public void ParsesInLinearTime(string extension, string head, string unit)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"sublin-{Environment.ProcessId}.{extension}");
        try
        {
            double small = 0, large = 0;
            for (int pass = 0; pass < 2; pass++)
                foreach (int size in (int[])[100_000, 800_000])
                {
                    File.WriteAllText(tmp, head + string.Concat(Enumerable.Repeat(unit, size / unit.Length)));
                    double start = ThreadCpuMs();
                    try { DecodeAll(tmp); } catch (SharpFFException) { }
                    double ms = ThreadCpuMs() - start;
                    if (size == 100_000) small = ms; else large = ms;
                }
            Assert.True(large < 500 || large < small * 24, $"{small:0} ms, then {large:0} ms for eight times the size");
        }
        finally { File.Delete(tmp); }
    }
}
