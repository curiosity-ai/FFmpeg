using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using SharpFF.Format;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Demuxers and muxers that no other test names: raw formats, concatenated pictures, variants of MP4 and small containers.</summary>
public class MoreContainerTests
{
    private const string Copy = "-map 0 -c copy -f framecrc", Decode = "-map 0 -f framecrc";

    private static void InDirectory(Action<string> run)
    {
        string dir = Path.Combine(DotnetDir, "artifacts/tmp", $"more-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try { run(dir); }
        finally { if (Environment.GetEnvironmentVariable("KEEP") is null) Directory.Delete(dir, true); }
    }

    /// <summary>AVFMT_* flags of the demuxers decide how they seek; they are compared with the C sources.</summary>
    [Fact]
    public void Flags()
    {
        (string C, DemuxerFlags Port)[] all = [("AVFMT_NOTIMESTAMPS", DemuxerFlags.NoTimestamps), ("AVFMT_GENERIC_INDEX", DemuxerFlags.GenericIndex), ("AVFMT_NOBINSEARCH", DemuxerFlags.NoBinSearch),
            ("AVFMT_NOGENSEARCH", DemuxerFlags.NoGenSearch), ("AVFMT_NO_BYTE_SEEK", DemuxerFlags.NoByteSeek), ("AVFMT_TS_DISCONT", DemuxerFlags.TsDiscont), ("AVFMT_SEEK_TO_PTS", DemuxerFlags.SeekToPts)];
        // A second registration of a name would tie with the first when probing.
        Assert.Empty(FormatRegistry.Demuxers.GroupBy(static d => d.Name).Where(static g => g.Count() > 1).Select(static g => g.Key));
        DemuxerFlags mask = 0;
        foreach (var (_, f) in all) mask |= f;
        var wrong = new List<string>();
        int found = 0;
        foreach (string file in Directory.GetFiles(Path.Combine(DotnetDir, "../libavformat"), "*.c"))
            foreach (Match m in Regex.Matches(File.ReadAllText(file, Encoding.Latin1), @"const FFInputFormat ff_\w+_demuxer\s*=\s*\{(.*?)\n\};", RegexOptions.Singleline))
            {
                var name = Regex.Match(m.Groups[1].Value, "\\.p\\.name\\s*=\\s*\"([^\"]+)\"");
                if (!name.Success || FormatRegistry.FindDemuxer(name.Groups[1].Value.Split(',')[0]) is not { } info) continue;
                string flags = Regex.Match(m.Groups[1].Value, @"\.p\.flags\s*=\s*([^,]*),").Groups[1].Value;
                DemuxerFlags c = 0;
                foreach (var (text, f) in all) if (flags.Contains(text)) c |= f;
                var d = info.Create(); // never opened, so there is nothing to dispose
                d.Name = info.Name;
                found++;
                if ((d.Flags & mask) != c) wrong.Add($"{name.Groups[1].Value}: {c} | port: {d.Flags & mask}");
            }
        Assert.True(found > 200);
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    /// <summary>Headerless PCM both ways; the muxers write the same bytes.</summary>
    [Fact]
    public void RawPcm() => InDirectory(static dir =>
    {
        string wav = Media("more-pcm.wav", "-f lavfi -i sine=d=0.3:r=22050,volume=3 -ac 2");
        foreach (string f in "alaw mulaw vidc s8 u8 s16be s16le s24be s24le s32be s32le u16be u16le u24be u24le u32be u32le f32be f32le f64be f64le".Split(' '))
        {
            AssertSame(wav, $"-c:a pcm_{f} -f {f}");
            string raw = Path.Combine(dir, "raw." + f);
            Reference.FFmpeg("-i", wav, "-c:a", "pcm_" + f, "-f", f, raw);
            AssertSame(raw, Copy, $"-f {f} -ar 22050 -ac 2");
            AssertSame(raw, Decode, $"-f {f} -ar 22050 -ac 2 -ss 0.1");
        }
    });

    /// <summary>Several pictures in one file, found by probing and by name.</summary>
    [Theory]
    [InlineData("pam", "pam", "rgba")]
    [InlineData("pam", "pam", "gray16be")]
    [InlineData("pbm", "pbm", "monow")]
    [InlineData("pcx", "pcx", "rgb24")]
    [InlineData("pfm", "pfm", "gbrpf32le")]
    [InlineData("pgm", "pgm", "gray")]
    [InlineData("pgmyuv", "pgmyuv", "yuv420p")]
    [InlineData("phm", "phm", "gbrpf16le")]
    [InlineData("ppm", "ppm", "rgb24")]
    [InlineData("qoi", "qoi", "rgba")]
    [InlineData("hdr", "hdr", "gbrpf32le")]
    [InlineData("xwd", "xwd", "rgb24")]
    [InlineData("gif", "gif", "pal8")]
    [InlineData("jpegls", "jls", "gray")]
    [InlineData("jpeg", "jpg", "yuvj420p")]
    [InlineData("xbm", "xbm", "monow")]
    [InlineData("bmp", "bmp", "bgr24")]
    [InlineData("dpx", "dpx", "gbrp10be")]
    [InlineData("exr", "exr", "gbrpf32le")]
    [InlineData("j2k", "j2k", "rgb24")]
    [InlineData("png", "png", "rgb24")]
    [InlineData("sgi", "sgi", "rgb24")]
    [InlineData("sunrast", "sun", "rgb24")]
    [InlineData("tiff", "tiff", "rgb24")]
    [InlineData("vbn", "vbn", "rgba")]
    public void PicturePipe(string name, string ext, string format) => InDirectory(dir =>
    {
        Reference.FFmpeg("-f", "lavfi", "-i", $"testsrc2=s={(name == "vbn" ? "64x48" : "62x46")}:r=5:d=0.8", "-pix_fmt", format, "-f", "image2", Path.Combine(dir, "%d." + ext));
        string all = Path.Combine(dir, "all.bin");
        using (var f = File.Create(all))
            for (int i = 1; i <= 4; i++) f.Write(File.ReadAllBytes(Path.Combine(dir, $"{i}.{ext}")));
        foreach (string input in (string[])["", $"-f {name}_pipe", $"-f {name}_pipe -framerate 7"])
        {
            SyntheticContainerTests.OutcomeSame(all, Copy, input);
            SyntheticContainerTests.OutcomeSame(all, Decode, input);
        }
    });

    private static byte[] Noise(int n, int seed = 1) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }
    private static byte[] Le(params ReadOnlySpan<int> v)
    {
        var b = new byte[4 * v.Length];
        for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4 * i), v[i]);
        return b;
    }
    private static byte[] Le16(params ReadOnlySpan<int> v)
    {
        var b = new byte[2 * v.Length];
        for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2 * i), (ushort)v[i]);
        return b;
    }
    private static byte[] Join(IEnumerable<byte[]> parts) => [.. parts.SelectMany(static p => p)];

    private static byte[] Ktx(int gl, string orientation)
    {
        byte[] kv = Encoding.ASCII.GetBytes("KTXorientation\0" + orientation + "\0"), other = Encoding.ASCII.GetBytes("Some\0thing\0");
        byte[] Entry(byte[] e) => [.. Le(e.Length), .. e, .. new byte[-e.Length & 3]];
        byte[] all = [.. Entry(other), .. Entry(kv)];
        return [0xAB, .. "KTX 11"u8, 0xBB, 13, 10, 26, 10, .. Le(0x04030201, 0, 1, 0, gl, 0x1908, 30, 18, 0, 0, 1, 1, all.Length), .. all, .. Le(5 * 3 * 16), .. Noise(5 * 3 * 16)];
    }

    /// <summary>Start codes as in AVS2 and AVS3 streams, with noise as payload.</summary>
    private static byte[] Avs(byte profile)
    {
        byte[] Unit(int code, int size, int seed) => [0, 0, 1, (byte)code, .. Noise(size, seed).Select(static b => (byte)(b | 0x11))];
        var d = new List<byte>([0, 0, 1, 0xB0, profile, 0x2A, 0x48, 0x20, .. Noise(24).Select(static b => (byte)(b | 0x11))]);
        for (int i = 0; i < 6; i++)
        {
            d.AddRange(Unit(i % 3 == 0 ? 0xB3 : 0xB6, 40, i));
            d.AddRange(Unit(0, 300 + 17 * i, 20 + i));
        }
        return [.. d, 0, 0, 1, 0xB1];
    }

    private static byte[] Msnwc(string start)
    {
        var d = new List<byte>(Encoding.ASCII.GetBytes(start));
        for (int i = 0; i < 8; i++) d.AddRange([.. Le16(24, 320, 240, i % 4 == 0 ? 1 : 0), .. Le(200 + i), .. "ML20"u8, .. Le(0, 1000 + 66 * i), .. Noise(200 + i, i)]);
        return [.. d];
    }

    private static byte[] Teletext(int packets) =>
        Join(Enumerable.Range(0, packets).Select(static i => (byte[])[0x10, .. Join(Enumerable.Range(0, 3).Select(k => (byte[])[2, 0x2C, .. Noise(44, 3 * i + k)]))]));

    private static byte[] Shift(byte[] flv) => [.. "KDK\0\0"u8, .. new byte[0xe40000 - 5], .. flv];

    private static byte[] Sbg(string s) => Encoding.ASCII.GetBytes(s.ReplaceLineEndings("\n"));

    private static byte[] Flv => File.ReadAllBytes(Media("more-flv.flv", "-f lavfi -i testsrc2=s=64x48:r=10:d=1 -f lavfi -i sine=d=1 -c:v flv -c:a pcm_s16le -ar 22050"));

    /// <summary>File name, input options and content. Names without options are probed.</summary>
    private static readonly Dictionary<string, (string Name, string Options, Func<byte[]> Make)> Files = new()
    {
        ["ktx"] = ("a.ktx", "", static () => Ktx(0x93B4, "S=l,T=u")),
        ["ktx-srgb"] = ("a.ktx", "-f ktx", static () => Ktx(0x93D4, "S=r,T=d,R=i")),
        ["astc"] = ("a.astc", "", static () => [0x13, 0xAB, 0xA1, 0x5C, 6, 6, 1, 30, 0, 0, 18, 0, 0, 1, 0, 0, .. Noise(5 * 3 * 16)]),
        ["avs2"] = ("a.avs2", "", static () => Avs(0x20)),
        ["avs2-forced"] = ("a.bin", "-f avs2 -framerate 30", static () => Avs(0x20)),
        ["avs3"] = ("a.avs3", "", static () => Avs(0x20)),
        ["avs3-forced"] = ("a.bin", "-f avs3", static () => Avs(0x22)),
        ["msnwctcp"] = ("a.cam", "", static () => Msnwc("")),
        ["msnwctcp-start"] = ("a.cam", "", static () => Msnwc("connected\r\n\r\n")),
        ["v210x"] = ("a.bin", "-f v210x -video_size 48x8", static () => Noise(48 * 8 * 8 / 3 * 3, 3)),
        ["v210x-rate"] = ("a.bin", "-f v210x -video_size 48x8 -framerate 30000/1001", static () => Noise(48 * 8 * 8 / 3 * 2 + 50)),
        ["bitpacked"] = ("a.bitpacked", "-video_size 32x6 -pixel_format yuv422p10", static () => Noise(32 * 6 * 5 / 2 * 4)),
        ["bitpacked-8"] = ("a.bin", "-f bitpacked -video_size 32x6 -pixel_format uyvy422", static () => Noise(32 * 6 * 2 * 3)),
        ["g729"] = ("a.g729", "", static () => Noise(200)),
        ["g729-6400"] = ("a.bin", "-f g729 -bit_rate 6400", static () => Noise(200)),
        ["dvbtxt"] = ("a.bin", "-f dvbtxt", static () => Teletext(8)),
        ["kux"] = ("a.kux", "", static () => Shift(Flv)),
        ["live_flv"] = ("a.flv", "-f live_flv", static () => Flv),
        ["mjpeg_2000"] = ("a.mj2k", "-f mjpeg_2000", static () => File.ReadAllBytes(Media("more-j2k.j2c", "-f lavfi -i testsrc2=s=64x48:r=5:d=1 -c:v jpeg2000 -format j2k -f image2pipe"))),
        ["tty"] = ("a.vt", "-video_size 160x64 -framerate 10 -chars_per_frame 40", static () => Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Hello \x1b[1;31mworld\x1b[0m\r\n", 20)))),
        ["bintext"] = ("a.bin", "-f bin -video_size 320x64 -linespeed 9600 -framerate 10", static () => Noise(4000)),
        ["sbg"] = ("a.sbg", "", static () => Sbg("""
            -SE
            # comment
            off: -
            alpha: 200+10/20 pink/40
            ts: 150+5/30 300-4/10
            NOW off ->
            +0:00:01 alpha
            +0:00:02 ts ->
            +0:00:03 off

            """)),
        ["sbg-bell"] = ("a.sbg", "", static () => Sbg("-SE\noff: -\nts: 150+5/30 bell400/5\nNOW ts\n+0:00:01 off\n")),
        ["sbg-block"] = ("a.bin", "-f sbg -sample_rate 22050 -frame_size 512 -max_file_size 100000", static () => Sbg("""
            -SE
            a: 100/50 spin:300+2/20
            b: 200+3/50
            blk: {
            +0:00:00 a
            +0:00:01 b
            }
            00:00:00 blk
            00:00:02 blk

            """)),
        ["svg"] = ("a.svg", "", static () => Encoding.ASCII.GetBytes("<?xml version=\"1.0\"?>\n<svg width=\"10\" height=\"10\"></svg>\n")),
        ["pgx"] = ("a.pgx", "-f pgx_pipe", static () => [.. "PG ML + 8 24 16\n"u8, .. Noise(24 * 16)]),
        ["xpm"] = ("a.xpm", "", static () => Encoding.ASCII.GetBytes("/* XPM */\nstatic char *a[] = {\n\"4 3 2 1\",\n\"a c #ff0000\",\n\"b c #00ff80\",\n\"abab\",\n\"bbaa\",\n\"abba\"\n};\n")),
        ["photocd"] = ("a.pcd", "", static () => [.. new byte[0x800], .. "PCD_IPI"u8, .. new byte[0x2F9], .. Noise(790000)]),
        ["rw2"] = ("a.rw2", "", static () => [.. "IIU\0"u8, .. Le(8), .. Noise(300)]),
        ["jpegxs"] = ("a.bin", "-f jpegxs_pipe", static () => [0xFF, 0x10, 0xFF, 0x50, .. Noise(300)]),
        ["cri"] = ("a.cri", "", static () => [.. Le(1, 4), .. "DVCC"u8, .. Noise(300)]),
    };

    public static IEnumerable<TheoryDataRow<string>> Names => Files.Keys.Select(static k => new TheoryDataRow<string>(k));

    /// <summary>image2 and v210x claim the extension yuv10 with the same score, so that neither is taken.</summary>
    [Fact]
    public void ProbeTie() => InDirectory(static dir =>
    {
        string path = Path.Combine(dir, "a.yuv10");
        File.WriteAllBytes(path, Noise(3072));
        Assert.NotEqual(0, ExecAny(Path.Combine(RefDir, "ffmpeg"), "-v", "error", "-video_size", "48x8", "-i", path, "-c", "copy", "-f", "null", "-").Code);
        Assert.Throws<SharpFF.Util.SharpFFException>(() => FormatRegistry.Open(path, null, new() { ["video_size"] = "48x8" }));
    });

    [Theory]
    [MemberData(nameof(Names))]
    public void Demux(string name) => InDirectory(dir =>
    {
        var (file, options, make) = Files[name];
        string path = Path.Combine(dir, file), cut = Path.Combine(dir, "cut" + Path.GetExtension(file));
        byte[] data = make();
        File.WriteAllBytes(path, data);
        AssertSame(path, Copy, options);
        SyntheticContainerTests.OutcomeSame(path, Decode, options);
        SyntheticContainerTests.OutcomeSame(path, Copy, options + " -ss 0.4");
        if (options.Length == 0) ProbeCompare.AssertStreams(path);
        foreach (int size in (int[])[data.Length * 2 / 3, 60, 5])
        {
            File.WriteAllBytes(cut, data.AsSpan(0, Math.Min(size, data.Length)));
            SyntheticContainerTests.OutcomeSame(cut, Copy, options);
        }
    });

    private const string Mp4 = "-f lavfi -i testsrc2=s=64x48:r=10:d=2 -f lavfi -i sine=d=2:r=48000 -c:v mpeg4 -g 5 -c:a aac -b:a 64k";

    /// <summary>Muxers that write one or more files.</summary>
    [Theory]
    [InlineData("@mp4", "-c copy -f ismv o.ismv")]
    [InlineData("@mp4", "-c copy -f 3gp o.3gp")]
    [InlineData("@mp4", "-c copy -f 3g2 o.3g2")]
    [InlineData("@h264", "-c copy -f f4v o.f4v")]
    [InlineData("@h264", "-c copy -f ipod o.m4a")]
    [InlineData("@mp4", "-c copy -f psp o.psp")]
    [InlineData("@h264", "-c copy -f smoothstreaming d")]
    [InlineData("@h264", "-c copy -f stream_segment o%d.ts")]
    [InlineData("@mp4", "-c copy -f ssegment -segment_time 0.5 -segment_list o.csv o%d.ts")]
    [InlineData("-f lavfi -i testsrc2=s=320x200:d=1:r=25", "-c:v a64multi -f a64 o.a64")]
    [InlineData("-f lavfi -i testsrc2=s=320x200:d=1:r=25", "-c:v a64multi5 -f a64 o.a64")]
    [InlineData("-f lavfi -i testsrc2=s=64x48:d=1:r=25", "-c:v flv -f avm2 o.swf")]
    [InlineData("-f lavfi -i testsrc2=s=64x48:d=1:r=5", "-f iterm2 o.txt")]
    [InlineData("@pdv", "-c copy -max_frames 100 -f pdv o.pdv")]
    [InlineData("@vp8", "-c copy -f webm_chunk -header h.hdr -chunk_start_index 1 c_%d.chk")]
    [InlineData("@latm", "-c copy -f latm o.latm")]
    [InlineData("@mp4", "-f uncodedframecrc o.txt")]
    [InlineData("-f lavfi -i testsrc2=s=720x576:r=25:d=0.2,format=yuv422p -f lavfi -i sine=r=48000:d=0.2", "-vf pad=720:608:0:32,setfield=tff -c:v mpeg2video -g 0 -flags +ildct+low_delay -dc 10 " +
        "-non_linear_quant 1 -intra_vlc 1 -qscale 1 -ps 1 -qmin 1 -rc_max_vbv_use 1 -rc_min_vbv_use 1 -pix_fmt yuv422p -minrate 30000k -maxrate 30000k -b:v 30000k -bufsize 1200000 " +
        "-rc_init_occupancy 1200000 -qmax 12 -ar 48000 -ac 2 -f mxf_d10 o.mxf")]
    public void Mux(string input, string output) => InDirectory(dir =>
    {
        input = input switch
        {
            "@mp4" => "-i " + Media("more.mp4", Mp4),
            "@h264" => "-r 25 -i " + Fate("h264-conformance/AUD_MW_E.264") + " -t 1.6",
            "@vp8" => "-i " + Fate("vp8-test-vectors-r1/vp80-00-comprehensive-015.ivf"),
            "@pdv" => "-i " + Media("more.pdv", "-f lavfi -i testsrc2=s=64x48:d=1:r=25,format=monob -c:v pdv -strict -2 -max_frames 60"),
            "@latm" => "-i " + Media("more.mp4", Mp4) + " -map 0:a",
            _ => input,
        };
        Both(dir, $"{input} {output}");
        foreach (string f in Directory.GetFiles(Path.Combine(dir, "ref")))
            if (Path.GetExtension(f) is ".pdv" or ".latm" or ".ismv" or ".mxf")
            {
                AssertSame(f, Copy);
                if (Path.GetExtension(f) != ".latm") AssertSame(f, "-map 0:v -f framecrc");
                AssertSame(f, Copy, "-ss 0.6");
            }
    });

    [Theory]
    [InlineData("xwma/ergon.xwma"), InlineData("brenderpix/gears.pix"), InlineData("brenderpix/sbwheel.pix"), InlineData("brenderpix/testtex.pix"), InlineData("jxl/icos4d.jxl")]
    public void Samples(string file)
    {
        string path = Fate(file);
        AssertSame(path, Copy);
        AssertSame(path, Copy, "-ss 1");
        if (file.EndsWith(".pix", StringComparison.Ordinal)) AssertSame(path, Decode);
        ProbeCompare.AssertStreams(path);
    }

    [Fact]
    public void WebmDashManifest() => InDirectory(static dir =>
    {
        string webm = Path.Combine(dir, "v.webm");
        Reference.FFmpeg("-i", Fate("vp8-test-vectors-r1/vp80-00-comprehensive-015.ivf"), "-c", "copy", "-dash", "1", webm);
        Both(dir, $"-f webm_dash_manifest -i {webm} -c copy -map 0 -f webm_dash_manifest -adaptation_sets id=0,streams=0 o.xml");
        Both(dir, $"-f webm_dash_manifest -i {webm} -f webm_dash_manifest -i {webm} -c copy -map 0 -map 1 -f webm_dash_manifest -adaptation_sets id=0,streams=0\\,1 o.xml");
        string l1 = Path.Combine(dir, "v_1.webm"), l2 = Path.Combine(dir, "v_2.webm");
        File.Copy(webm, l1);
        File.Copy(webm, l2);
        Both(dir, $"-f webm_dash_manifest -live 1 -i {l1} -f webm_dash_manifest -live 1 -i {l2} -c copy -map 0 -map 1 -f webm_dash_manifest -live 1 -adaptation_sets id=0,streams=0,1 " +
            "-chunk_start_index 1 -chunk_duration_ms 1000 -time_shift_buffer_depth 7200 -minimum_update_period 60 o.xml");
    });

    /// <summary>A live manifest says when it was written.</summary>
    private static byte[] WithoutClock(byte[] xml) =>
        Encoding.UTF8.GetBytes(Regex.Replace(Encoding.UTF8.GetString(xml), "availabilityStartTime=\"\\d{4}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\dZ\"", "availabilityStartTime"));

    /// <summary>Runs a command in two directories, where both tools leave the same files.</summary>
    private static void Both(string dir, string command)
    {
        string a = Path.Combine(dir, "ref"), b = Path.Combine(dir, "port");
        foreach (string d in (string[])[a, b])
        {
            if (Directory.Exists(d)) Directory.Delete(d, true);
            Directory.CreateDirectory(d);
        }
        string[] args = ["-bitexact", .. command.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        string[] Args(string d) => [.. args[..^1], "-bitexact", "-fflags", "+bitexact", "-y", Path.Combine(d, args[^1])];
        args = [.. args.Select(x => x is "h.hdr" or "o.csv" ? "\0" + x : x)];
        string[] Fill(string d) => [.. Args(d).Select(x => x.StartsWith('\0') ? Path.Combine(d, x[1..]) : x)];
        var (code, _, error) = ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "error", "-nostdin", "-threads", "1", .. Fill(a)]);
        int port;
        string message = "";
        try { port = Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(Fill(b))); }
        catch (SharpFF.Util.SharpFFException e) { (port, message) = (1, e.Message); }
        Assert.True(code == 0 == (port == 0), $"C: {code} {error}\nport: {port} {message}");
        var names = Directory.GetFiles(a, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(a, f)).Order().ToArray();
        Assert.Equal(names, Directory.GetFiles(b, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(b, f)).Order());
        if (code != 0) return;
        foreach (string n in names)
        {
            byte[] x = File.ReadAllBytes(Path.Combine(a, n)), y = File.ReadAllBytes(Path.Combine(b, n));
            if (n.EndsWith(".xml", StringComparison.Ordinal)) (x, y) = (WithoutClock(x), WithoutClock(y));
            Assert.True(x.AsSpan().SequenceEqual(y), n);
        }
        Assert.True(names.Length > 0);
    }
}
