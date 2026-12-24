using static FFmpeg.Tests.Reference;

namespace FFmpeg.Tests;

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
