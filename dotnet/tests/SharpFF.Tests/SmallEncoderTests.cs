using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Small video and audio encoders and the game muxers: packets and files identical to the reference.</summary>
public class SmallEncoderTests
{
    // C's SIMD vertical scaler is only exact with these flags
    private const string Sws = "-sws_flags bicubic+accurate_rnd+bitexact ";

    private static string Video(string format = "yuv420p") => Media($"small-enc-{format}.mkv", $"-f lavfi -i testsrc2=s=320x240:r=10:d=1 -pix_fmt {format} -c:v ffv1");
    private static string Audio(int rate = 22050, int channels = 2) => Media($"small-enc-{rate}-{channels}.wav", $"-f lavfi -i sine=f=700:r={rate}:d=1,volume=4 -ac {channels} -c:a pcm_s16le");

    [Theory]
    [InlineData("bitpacked")]
    [InlineData("cinepak")]
    [InlineData("qtrle")]
    [InlineData("qtrle -pix_fmt argb")]
    [InlineData("qtrle -pix_fmt rgb555be")]
    [InlineData("qtrle -pix_fmt gray")]
    [InlineData("r210")]
    [InlineData("r10k")]
    [InlineData("avrp")]
    [InlineData("rpza")]
    [InlineData("smc")]
    [InlineData("v210")]
    [InlineData("vbn -format dxt5 -pix_fmt rgba")]
    [InlineData("vbn -format raw -pix_fmt rgb24")]
    [InlineData("v210 -pix_fmt yuv422p10le")]
    [InlineData("vbn -format dxt1 -pix_fmt rgba")]
    [InlineData("yuv4")]
    [InlineData("dxv")]
    [InlineData("roqvideo")]
    [InlineData("xface -s 48x48")]
    [InlineData("avui -strict -2 -s 720x486")]
    public void VideoPackets(string codec) => AssertSame(Video(), Sws + $"-c:v {codec} -f framecrc");

    [Theory]
    [InlineData("cljr")]
    [InlineData("y41p")]
    public void Yuv411Packets(string codec) => AssertSame(Video("yuv411p"), Sws + $"-c:v {codec} -f framecrc");

    /// <summary>The zlib of .NET makes other (valid) streams than C's: C must decode the port's file to the same pictures.</summary>
    [Theory]
    [InlineData("zlib", "avi")]
    [InlineData("flashsv", "flv")]
    [InlineData("flashsv2", "flv")]
    public void Deflate(string codec, string format)
    {
        string f = Path.Combine(Path.GetTempPath(), $"small-enc-{Environment.ProcessId}-{codec}.{format}");
        try
        {
            string options = Sws + $"-c:v {codec} -f {format}";
            File.WriteAllBytes(f, Ref(Video(), options));
            byte[] c = Ref(f, "-f framecrc");
            File.WriteAllBytes(f, Net(Video(), options));
            Assert.Equal(System.Text.Encoding.ASCII.GetString(c), System.Text.Encoding.ASCII.GetString(Ref(f, "-f framecrc")));
        }
        finally { File.Delete(f); }
    }

    [Theory]
    [InlineData("adpcm_adx", 22050, 2)]
    [InlineData("adpcm_argo", 22050, 1)]
    [InlineData("adpcm_ima_amv", 22050, 1)]
    [InlineData("adpcm_ima_apm", 22050, 2)]
    [InlineData("adpcm_ima_alp", 22050, 2)]
    [InlineData("adpcm_ima_ssi", 22050, 2)]
    [InlineData("adpcm_ima_ws", 22050, 2)]
    [InlineData("roq_dpcm", 22050, 2)]
    public void AudioPackets(string codec, int rate, int channels) => AssertSame(Audio(rate, channels), $"-c:a {codec} -f framecrc");

    [Theory]
    [InlineData("alp", 22050, 2)]
    [InlineData("alp -type pcm", 44100, 2)]
    [InlineData("apm", 22050, 2)]
    [InlineData("argo_asf -name test", 22050, 1)]
    [InlineData("ast", 22050, 2)]
    [InlineData("ast -loopstart 100 -loopend 400", 22050, 2)]
    [InlineData("ircam", 22050, 2)]
    [InlineData("ircam -c:a pcm_mulaw", 22050, 2)]
    [InlineData("kvag", 22050, 1)]
    [InlineData("mmf", 22050, 1)]
    [InlineData("roq", 22050, 2)]
    [InlineData("rso", 8000, 1)]
    [InlineData("smjpeg", 22050, 2)]
    [InlineData("sox -metadata title=hello", 22050, 2)]
    [InlineData("voc", 22050, 2)]
    [InlineData("voc -c:a pcm_s16le", 22050, 2)]
    [InlineData("wsaud", 22050, 2)]
    [InlineData("wsaud -c:a adpcm_ima_ws", 22050, 2)]
    public void AudioFiles(string format, int rate, int channels) => AssertSame(Audio(rate, channels), "-f " + format);

    [Theory]
    [InlineData("film_cpk -c:v cinepak")]
    [InlineData("filmstrip -c:v rawvideo -pix_fmt rgba")]
    [InlineData("roq -vf fps=30")]
    public void VideoFiles(string format) => AssertSame(Video(), Sws + "-f " + format);
}
