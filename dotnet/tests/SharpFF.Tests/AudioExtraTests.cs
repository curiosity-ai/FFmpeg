using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Dictation formats, discs, core extraction filters, the Cholesky LPC search and the later audio encoders.</summary>
public class AudioExtraTests
{
    private static string Music => Media("audioextra-48.wav",
        "-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)*(1+sin(2*PI*3*t))+0.1*random(0)|0.28*sin(2*PI*(440+300*t)*t)+0.05*random(1):s=48000:d=3 -c:a pcm_s16le");

    public static TheoryData<string> Dictation()
    {
        var d = new TheoryData<string>();
        foreach (string f in (string[])["ds2/olympus-qp-qp7-format3.ds2", "ds2/olympus-qp-qp7.ds2", "ds2/olympus-qp7-lp-empty109.ds2", "ds2/olympus-qp7-lp.ds2",
            "ds2/olympus-sp-qp-cut.ds2", "ds2/olympus-sp-qp-format3-first.ds2", "ds2/olympus-sp-qp-resync.ds2", "ds2/olympus-sp-qp.ds2", "dss/sp.dss", "dss/lp.dss"]) d.Add(f);
        return d;
    }

    [Theory]
    [MemberData(nameof(Dictation))]
    public void Dss(string path) => AssertSame(Fate(path), "-f framecrc");

    [Theory]
    [InlineData("olympus-qp-aes-mode0", "test1234")]
    [InlineData("olympus-qp-aes128", "1234")]
    [InlineData("olympus-qp-aes256-mode0", "test1234")]
    [InlineData("olympus-qp-aes256", "1234")]
    public void EncryptedDs2(string name, string password) => AssertSame(Fate($"ds2/{name}.ds2"), "-f framecrc", $"-password {password}");

    [Theory]
    [InlineData("", "-map 0")]
    [InlineData("", "-map 0 -c copy")]
    [InlineData("-area stereo", "-c copy")]
    [InlineData("-area multichannel", "-c copy")]
    [InlineData("-ss 0.1", "-map 0 -c copy")]
    public void Sacd(string input, string output) => AssertSame(Fate("sacd/2ch-dsd_5ch-dst.iso"), output + " -f framecrc", input);

    [Theory]
    [InlineData("pcm-dvd/coolitnow-partial.vob", "-map 0:a")]
    [InlineData("pcm-dvda/pcm_dvda-96k24bit.aob", "-map 0:a")]
    [InlineData("dra/shanghai-522-dra.ts", "-map 0:a -c copy")]
    [InlineData("dts/dts_es.dts", "-c copy -bsf:a dca_core")]
    [InlineData("dts/master_audio_7.1_24bit.dts", "-c copy -bsf:a dca_core")]
    [InlineData("dts/dcadec-suite/xll_x96_51_24_96_1509.dtshd", "-c copy -bsf:a dca_core")]
    [InlineData("truehd/atmos.thd", "-c copy -bsf:a truehd_core")]
    [InlineData("truehd/ticket-1726-monocut.thd", "-c copy -bsf:a truehd_core")]
    public void Streams(string path, string output) => AssertSame(Fate(path), output + " -f framecrc");

    [Theory]
    [InlineData("xll_51_24_48_768.dtshd")] // has a downmix matrix
    [InlineData("xll_71_24_48_768_1.dtshd")]
    public void DtsDownmixMatrix(string name) => AssertSame(Fate("dts/dcadec-suite/" + name), "-ac 2 -c:a pcm_s24le -f framecrc");

    [Fact]
    public void DtsCoreDownmixMatrix()
    {
        var (max, snr) = CompareFloat(Fate("dts/dcadec-suite/core_51_24_48_768_1.dtshd"), "-ac 2");
        Assert.True(max <= 1.0 / 16384 && snr >= 90, $"max {max}, snr {snr}");
    }

    [Theory]
    [InlineData("flac", "")]
    [InlineData("flac", "-lpc_passes 1")]
    [InlineData("flac", "-lpc_passes 5 -compression_level 8")]
    [InlineData("flac", "-prediction_order_method search")]
    [InlineData("truehd", "-strict -2 -lpc_passes 4")]
    [InlineData("mlp", "-strict -2")]
    public void Cholesky(string codec, string options) => AssertSame(Music, $"-c:a {codec} -lpc_type cholesky {options} -f framecrc");

    [Theory]
    [InlineData("mp2")]
    [InlineData("mp2", "-b:a 64k -ac 1")]
    [InlineData("mp2fixed")]
    [InlineData("tta")]
    [InlineData("tta", "-sample_fmt s32")]
    [InlineData("wavpack")]
    [InlineData("wavpack", "-compression_level 5")]
    [InlineData("wavpack", "-sample_fmt s32p")]
    [InlineData("wavpack", "-sample_fmt fltp")]
    [InlineData("pcm_bluray")]
    [InlineData("pcm_bluray", "-sample_fmt s32")]
    [InlineData("pcm_dvd")]
    [InlineData("pcm_dvd", "-sample_fmt s32")]
    [InlineData("anull")]
    public void Encoder(string codec, string options = "") => AssertSame(Music, $"-c:a {codec} {options} -f framecrc");

    /// <summary>The profile that the decoder found stays when the parser sees the next frames.</summary>
    [Theory]
    [InlineData("dts_es", 1000)]
    [InlineData("master_audio_7.1_24bit", 70)]
    [InlineData("dtsx_7.1.4_24bit", 1000)]
    [InlineData("master_audio_7.1_24bit", 1)]
    public void ProbeDamagedDts(string name, int amount)
    {
        string f = Media($"audioextra-{name}-{amount}.dts", $"-i {Fate($"dts/{name}.dts")} -c copy -bsf:a noise=amount={amount}");
        string[] args = ["-v", "quiet", "-show_streams", "-of", "csv", f];
        using var w = new MemoryStream();
        Assert.Equal(0, Tool.Probe.Run(args, w));
        Assert.Equal(System.Text.Encoding.UTF8.GetString(Exec(Path.Combine(RefDir, "ffprobe"), args)), System.Text.Encoding.UTF8.GetString(w.ToArray()));
    }

    [Theory]
    [InlineData("dts_es", 100000, "crccheck")]
    [InlineData("dts_es", 100000, "crccheck+explode")]
    [InlineData("master_audio_7.1_24bit", 20000, "")]
    [InlineData("master_audio_7.1_24bit", 20000, "crccheck")]
    [InlineData("master_audio_7.1_24bit", 20000, "careful")]
    [InlineData("master_audio_7.1_24bit", 20000, "crccheck+explode")]
    [InlineData("dcadec-suite/xll_x96_51_24_96_1509", 3000, "crccheck")]
    [InlineData("dcadec-suite/xbr_xxch_71_24_48_3840", 1000, "crccheck")]
    [InlineData("dcadec-suite/x96_xxch_71_24_96_3840", 20000, "crccheck+explode")]
    public void DtsChecksums(string name, int amount, string detect)
    {
        string ext = name.StartsWith("dca") ? "dtshd" : "dts";
        string f = Media($"audioextra-crc-{Path.GetFileName(name)}-{amount}.mkv", $"-i {Fate($"dts/{name}.{ext}")} -c copy -bsf:a noise=amount={amount}");
        var (max, snr) = CompareFloat(f, inArgs: detect.Length > 0 ? "-err_detect " + detect : "");
        Assert.True(max <= 1.0 / 16384 && snr >= 90, $"max {max}, snr {snr}");
    }

    /// <summary>No container holds this codec with its parameters, therefore a hand-made Matroska file whose decoder is chosen explicitly.</summary>
    [Fact]
    public void WaveSynth()
    {
        byte[] intervals = [.. I32(4),
            .. I64(0), .. I64(20000), .. "SINE"u8, .. I32(1), .. I32(440 << 16), .. I32(880 << 16), .. I32(8000 << 16), .. I32(20000 << 16), .. I32(0),
            .. I64(5000), .. I64(30000), .. "SINE"u8, .. I32(2), .. I32(1000 << 16), .. I32(1000 << 16), .. I32(6000 << 16), .. I32(6000 << 16), .. I32(unchecked((int)0x80000000)),
            .. I64(10000), .. I64(44100), .. "NOIS"u8, .. I32(3), .. I32(3000 << 16), .. I32(9000 << 16),
            .. I64(25000), .. I64(44100), .. "SINE"u8, .. I32(3), .. I32(200 << 16), .. I32(5000 << 16), .. I32(100 << 16), .. I32(9000 << 16), .. I32(12345)];
        byte[] format = [.. I16(0x7777), .. I16(2), .. I32(44100), .. I32(176400), .. I16(4), .. I16(16), .. I16(intervals.Length), .. intervals];
        byte[] rate = BitConverter.GetBytes(44100f);
        Array.Reverse(rate);
        byte[] blocks = [];
        int[] starts = [0, 1024, 2048, 6000, 9500, 12000, 19000, 24000, 3000, 26000, 29000, 40000];
        for (int i = 0; i < starts.Length; i++)
            blocks = [.. blocks, .. E(0xa3, [0x81, 0, (byte)(i * 20), 0x80, .. I64(starts[i]), .. I32(i % 3 == 0 ? 1024 : 3000)])];
        byte[] file = [.. E(0x1a45dfa3, E(0x4282, "matroska"u8)),
            .. E(0x18538067, [.. E(0x1549a966, E(0x2ad7b1, [0x0f, 0x42, 0x40])),
                .. E(0x1654ae6b, E(0xae, [.. E(0xd7, [1]), .. E(0x73c5, [1]), .. E(0x83, [2]), .. E(0x86, "A_MS/ACM"u8), .. E(0x63a2, format), .. E(0xe1, [.. E(0xb5, rate), .. E(0x9f, [2])])])),
                .. E(0x1f43b675, [.. E(0xe7, [0]), .. blocks])])];
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, file);
            AssertSame(path, "-f framecrc", "-f matroska -c:a wavesynth");
            Assert.True(Ref(path, "-f s16le", "-f matroska -c:a wavesynth").Count(static b => b != 0) > 10000);
        }
        finally { File.Delete(path); }

        static byte[] I16(int v) => BitConverter.GetBytes((short)v);
        static byte[] I32(int v) => BitConverter.GetBytes(v);
        static byte[] I64(long v) => BitConverter.GetBytes(v);
        static byte[] E(uint id, ReadOnlySpan<byte> data)
        {
            byte[] b = [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id];
            return [.. b.SkipWhile(static x => x == 0), 0x08, (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length, .. data];
        }
    }

    /// <summary>Lossy rule: the packets agree in number, size and timestamps, and the SNR against the source is within 0.05 dB of C.</summary>
    [Theory]
    [InlineData("vorbis", "")]
    [InlineData("vorbis", "-b:a 64k")]
    [InlineData("opus", "")]
    [InlineData("opus", "-b:a 32k")]
    [InlineData("opus", "-b:a 160k")]
    [InlineData("opus", "-ac 1 -b:a 48k")]
    public void LossyEncoder(string codec, string options)
    {
        string source = Music, args = $"-c:a {codec} -strict -2 {options}";
        Assert.Equal(Sizes(Ref(source, args + " -f framecrc")), Sizes(Net(source, args + " -f framecrc")));
        byte[] pcm = Ref(source, (options.Contains("-ac 1") ? "-ac 1" : "") + " -f f32le");
        double r = Snr(pcm, Decode(Ref(source, args + " -f matroska"))), n = Snr(pcm, Decode(Net(source, args + " -f matroska")));
        Assert.True(Math.Abs(r - n) < 0.05, $"SNR reference {r}, port {n}");
    }

    private static string Sizes(byte[] framecrc) => string.Join('\n', System.Text.Encoding.ASCII.GetString(framecrc).Split('\n').Where(static l => !l.StartsWith('#')).Select(static l =>
    {
        string[] f = l.Split(',');
        if (f.Length > 5) f[5] = "";
        return string.Join(',', f);
    }));

    private static byte[] Decode(byte[] file)
    {
        string tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmp, file);
            return Ref(tmp, "-f f32le");
        }
        finally { File.Delete(tmp); }
    }

    private static double Snr(byte[] source, byte[] decoded)
    {
        double sig = 0, err = 0;
        for (int i = 0; i + 4 <= Math.Min(source.Length, decoded.Length); i += 4)
        {
            double a = BitConverter.ToSingle(source, i), d = a - BitConverter.ToSingle(decoded, i);
            (sig, err) = (sig + a * a, err + d * d);
        }
        Assert.True(err > 0 && decoded.Length > source.Length * 9 / 10);
        return 10 * Math.Log10(sig / err);
    }
}
