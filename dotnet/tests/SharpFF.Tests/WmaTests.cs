using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>WMA codecs. The ASF samples are remuxed to Matroska by the reference tool, so that only the decoders are compared.</summary>
public class WmaTests
{
    private const string Noise = "-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)+0.1*random(0)|0.28*sin(2*PI*(440+300*t)*t)+0.05*random(1)|0.1*random(2):s={0}:c=2.1:d=3 ";
    private const string Drop = " -bsf:a noise=amount=0:drop='eq(mod(n\\,7)\\,3)'";

    private static string Mkv(string sample, string extra = "") =>
        Media($"wma-{Path.GetFileNameWithoutExtension(sample)}{(extra.Length > 0 ? "-drop" : "")}.mkv", $"-i {Reference.Fate(sample)} -map 0:a:0 -c copy{extra}");

    private static string Source(int rate) => string.Format(System.Globalization.CultureInfo.InvariantCulture, Noise, rate);

    [Theory]
    [InlineData("wav/FLCL_Ending_My-short.wav")] // several superframes per packet
    [InlineData("mss1/screen_codec.wmv")]
    [InlineData("wmav2/wma2-22050-stereo.wma")]
    [InlineData("wmav2/wma2-8000-mono.wma")]
    [InlineData("wmapro/8ch_nolfe.wma")]
    [InlineData("wmapro/Beethovens_9th-1_small.wma")]
    [InlineData("wmapro/Classical_96_24_6_Q75_2_13_cut.wma")]
    [InlineData("wmapro/last_frame.wma")]
    [InlineData("wmapro/latin_192_mulitchannel_cut.wma")]
    [InlineData("wmapro/phantom_center.wma")]
    [InlineData("wmapro/silent_packet.wma")]
    public void Fate(string path)
    {
        VorbisTests.Same(Mkv(path));
        VorbisTests.Same(Mkv(path, Drop));
    }

    [Fact]
    public void EndDiscard() => VorbisTests.Same(Reference.Fate("wmapro/end_discard.mkv"));

    /// <summary>The postfilter truncates angles to integers, so that single rounding differences are amplified for some blocks (C with and
    /// without its assembly agrees to 71.5 dB only for the 19K sample). 98 % of the blocks have to be within the usual tolerance.</summary>
    [Theory]
    [InlineData("wmavoice/streaming_CBR-7K.wma")]
    [InlineData("wmavoice/streaming_CBR-11K.wma")]
    [InlineData("wmavoice/streaming_CBR-19K.wma")]
    public void Voice(string path)
    {
        foreach (string f in (string[])[Mkv(path), Mkv(path, Drop)])
        {
            float[] c = Samples(Ref(f, "-f f32le")), net = Samples(Net(f, "-f f32le"));
            Assert.Equal(c.Length, net.Length);
            const int N = 80;
            int bad = 0;
            double s = 0, e = 0;
            for (int i = 0; i < c.Length; i += N)
            {
                double max = 0;
                for (int j = i; j < Math.Min(i + N, c.Length); j++)
                {
                    double d = Math.Abs((double)c[j] - net[j]);
                    (max, s, e) = (Math.Max(max, d), s + (double)c[j] * c[j], e + d * d);
                }
                if (max > 1.0 / 16384) bad++;
            }
            Assert.True(bad * 50 <= c.Length / N && s >= e * 1e6, $"{f}: {bad} blocks, {10 * Math.Log10(s / e)} dB");
        }

        static float[] Samples(byte[] b)
        {
            var r = new float[b.Length / 4];
            Buffer.BlockCopy(b, 0, r, 0, r.Length * 4);
            return r;
        }
    }

    [Theory]
    [InlineData("lossless-audio/luckynight-partial.wma")]
    [InlineData("lossless-audio/g2_24bit.wma")]
    [InlineData("lossless-audio/master_audio_2.0_24bit.wma")]
    [InlineData("lossless-audio/Mega_Weird_Audio_Test_24bit.wma")]
    public void Lossless(string path)
    {
        AssertSame(Mkv(path), "-f framecrc");
        AssertSame(Mkv(path, Drop), "-f framecrc");
    }

    [Theory]
    [InlineData("wmav1", 44100, 2, "128k")]
    [InlineData("wmav1", 22050, 1, "32k")]
    [InlineData("wmav1", 16000, 2, "24k")]
    [InlineData("wmav2", 48000, 2, "192k")]
    [InlineData("wmav2", 44100, 2, "64k")]
    [InlineData("wmav2", 32000, 1, "48k")]
    [InlineData("wmav2", 22050, 2, "32k")]
    [InlineData("wmav2", 11025, 1, "24k")]
    [InlineData("wmav2", 8000, 1, "24k")]
    public void Generated(string codec, int rate, int channels, string bitrate)
    {
        string f = Media($"wma-{codec}-{rate}-{channels}.mkv", Source(rate) + $"-ac {channels} -c:a {codec} -b:a {bitrate}");
        VorbisTests.Same(f);
        // Quantisation is at the mercy of the last bit of the MDCT: C with and without its assembly differs in single packets as well
        string wav = Media($"wma-{rate}-{channels}.wav", Source(rate) + $"-ac {channels}"), args = $"-c:a {codec} -b:a {bitrate} -f framecrc";
        string[] c = Lines(Ref(wav, args)), net = Lines(Net(wav, args));
        Assert.Equal(c.Select(NoCrc), net.Select(NoCrc));
        Assert.InRange(c.Zip(net).Count(static p => p.First != p.Second), 0, 3);

        static string[] Lines(byte[] b) => System.Text.Encoding.Latin1.GetString(b).Split('\n');
        static string NoCrc(string l) => l.StartsWith('#') ? l : l[..Math.Max(l.LastIndexOf(','), 0)];
    }

    [Fact]
    public void Damaged()
    {
        AudioFuzz.Run(Mkv("wmav2/wma2-22050-stereo.wma"));
        AudioFuzz.Run(Mkv("wmapro/latin_192_mulitchannel_cut.wma"));
        AudioFuzz.Run(Mkv("wmavoice/streaming_CBR-19K.wma"));
        AudioFuzz.Run(Mkv("lossless-audio/luckynight-partial.wma"));
        AudioFuzz.Run(Mkv("lossless-audio/g2_24bit.wma"));
    }
}
