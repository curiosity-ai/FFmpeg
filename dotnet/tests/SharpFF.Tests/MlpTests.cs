using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class MlpTests
{
    private const string Copy = "-c copy -f framecrc", Md5 = "-f framemd5";

    private static void Check(string f, string inArgs = "")
    {
        // C probes with the decoder options, so -downmix would also change the layout of a copied stream; the port has no probing decoder
        if (!inArgs.Contains("downmix")) AssertSame(f, Copy, inArgs);
        AssertSame(f, Md5, inArgs);
    }

    [Theory]
    [InlineData("lossless-audio/luckynight-partial.mlp", "")]
    [InlineData("lossless-audio/truehd_5.1.raw", "-f truehd")]
    [InlineData("lossless-audio/truehd_5.1.raw", "-f truehd -downmix stereo")]
    [InlineData("truehd/atmos.thd", "")]
    [InlineData("truehd/atmos.thd", "-downmix stereo")]
    [InlineData("truehd/atmos.thd", "-downmix 5.1")]
    [InlineData("truehd/spdifenc-branch-padding.thd", "")]
    [InlineData("truehd/ticket-1726-monocut.thd", "")]
    public void Fate(string path, string inArgs) => Check(Reference.Fate(path), inArgs);

    /// <summary>Correlated noise in every channel, so that matrices, filters and all codebooks are used.</summary>
    internal static string Source(string layout, int rate, string exprs, double seconds = 1) =>
        $"-f lavfi -i aevalsrc=exprs={exprs}:s={rate}:c={layout}:d={seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} ";

    internal const string A = "0.3*sin(2*PI*440*t)+0.05*random(0)", B = "0.28*sin(2*PI*440*t)+0.05*random(1)", C = "0.2*random(2)*sin(3*t)", D = "0.4*sin(2*PI*50*t)",
        E = "0.2*sin(2*PI*(200+900*t)*t)", G = "0";

    [Theory]
    [InlineData("m1.mlp", "mono", 44100, "s16p", A)]
    [InlineData("m2.mlp", "stereo", 48000, "s16p", A + "|" + B)]
    [InlineData("m5.mlp", "5.0", 96000, "s32p", A + "|" + B + "|" + C + "|" + D + "|" + E)]
    [InlineData("m6.mlp", "5.1", 192000, "s32p", A + "|" + B + "|" + C + "|" + D + "|" + E + "|" + G)]
    [InlineData("t1.thd", "mono", 88200, "s32p", A)]
    [InlineData("t2.thd", "stereo", 176400, "s32p", A + "|" + B)]
    [InlineData("t4.thd", "4.0", 48000, "s16p", A + "|" + B + "|" + C + "|" + D)]
    [InlineData("t6.thd", "5.1(side)", 48000, "s32p", A + "|" + B + "|" + C + "|" + D + "|" + E + "|" + G)]
    public void Generated(string name, string layout, int rate, string fmt, string exprs) =>
        Check(Media("mlp-" + name, Source(layout, rate, exprs) + $"-c:a {(name[0] == 'm' ? "mlp" : "truehd")} -strict -2 -sample_fmt {fmt}"));

    /// <summary>The encoders are lossless and must write the same bits as C.</summary>
    [Theory]
    [InlineData("mlp", "mono", 44100, "", A)]
    [InlineData("mlp", "stereo", 48000, "", A + "|" + B)]
    [InlineData("mlp", "2.1", 88200, "", A + "|" + B + "|" + C)]
    [InlineData("mlp", "5.1", 192000, "", A + "|" + B + "|" + C + "|" + D + "|" + E + "|" + G)]
    [InlineData("truehd", "stereo", 176400, "-max_interval 8 -rematrix_precision 10", A + "|" + B)]
    [InlineData("truehd", "stereo", 48000, "-max_interval 128 -prediction_order search -codebook_search 20", B + "|" + E)]
    [InlineData("truehd", "stereo", 48000, "-sample_fmt s16p", A + "|" + B)]
    [InlineData("truehd", "5.1(side)", 96000, "-lpc_coeff_precision 9", A + "|" + B + "|" + C + "|" + D + "|" + E + "|" + G)]
    [InlineData("truehd", "mono", 48000, "-lpc_coeff_precision 2 -sample_fmt s16p", "if(lt(mod(n\\,128)\\,64)\\,1000/32768\\,-1000/32768)")]
    [InlineData("truehd", "stereo", 48000, "-sample_fmt s16p", "if(eq(mod(n\\,997)\\,0)\\,1000/32768\\,0)|0")]
    public void Encode(string codec, string layout, int rate, string options, string exprs)
    {
        foreach (string d in (string[])["1", "0.013", "0.0301"])
        {
            string f = Media($"mlpenc-{codec}-{layout}-{rate}-{options.Length}-{exprs.Length}-{d}.wav", Source(layout, rate, exprs, double.Parse(d, System.Globalization.CultureInfo.InvariantCulture)) + "-c:a pcm_s32le");
            AssertSame(f, $"-c:a {codec} -strict -2 {options} -f framecrc");
        }
        AssertSame(Media($"mlpenc-{codec}-{layout}-{rate}-{options.Length}-{exprs.Length}-1.wav", ""), $"-c:a {codec} -strict -2 {options} -f {codec}");
    }

    [Fact]
    public void RawMuxers()
    {
        AssertSame(Reference.Fate("truehd/atmos.thd"), "-c copy -f truehd");
        AssertSame(Reference.Fate("lossless-audio/luckynight-partial.mlp"), "-c copy -f mlp");
    }

    [Fact]
    public void MatroskaTail()
    {
        string f = Media("mlp-tail.mka", "-f lavfi -i sine=r=48000,atrim=end_sample=833 -c:a truehd -strict -2");
        AssertSame(f, Md5);
    }

    [Fact]
    public void CorruptInput()
    {
        AudioFuzz.Run(Reference.Fate("truehd/ticket-1726-monocut.thd"), 60);
        AudioFuzz.Run(Reference.Fate("truehd/atmos.thd"), 60);
        AudioFuzz.Run(Media("mlp-m5.mlp", Source("5.0", 96000, A + "|" + B + "|" + C + "|" + D + "|" + E) + "-c:a mlp -strict -2 -sample_fmt s32p"), 15);
    }
}
