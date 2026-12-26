using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>PCM and ADPCM codecs against the reference tool.</summary>
public class PcmTests
{
    /// <summary>0.5 s of tones and noise.</summary>
    internal static string Wav(string codec, int channels, int rate = 44100) => Media($"pcm_{codec}_{channels}_{rate}.wav",
        $"-f lavfi -i aevalsrc=exprs='{string.Join('|', Enumerable.Range(1, channels).Select(static c => $"0.5*sin(n*0.03*{c})+0.3*sin(n*0.17)+0.1*random({c})"))}':s={rate}:d=0.5:c={channels switch { 1 => "mono", 2 => "stereo", _ => "5.1" }} -c:a {codec}");

    [Theory]
    [InlineData("pcm_alaw"), InlineData("pcm_mulaw"), InlineData("pcm_vidc"), InlineData("pcm_s8"), InlineData("pcm_u8"), InlineData("pcm_s16le"), InlineData("pcm_s16be")]
    [InlineData("pcm_u16le"), InlineData("pcm_u16be"), InlineData("pcm_s24le"), InlineData("pcm_s24be"), InlineData("pcm_u24le"), InlineData("pcm_u24be"), InlineData("pcm_s32le")]
    [InlineData("pcm_s32be"), InlineData("pcm_u32le"), InlineData("pcm_u32be"), InlineData("pcm_f32le"), InlineData("pcm_f32be"), InlineData("pcm_f64le"), InlineData("pcm_f64be")]
    public void EncodeAndDecode(string codec)
    {
        string raw = codec == "pcm_vidc" ? "vidc" : codec[4..];
        foreach (int ch in (int[])[1, 2, 6])
        {
            string src = Wav("pcm_s24le", ch);
            AssertSame(src, $"-c:a {codec} -f framecrc");
            string f = Media($"raw_{raw}_{ch}.{raw}", $"-i {src} -c:a {codec} -f {raw}");
            AssertSame(f, "-f framemd5", $"-f {raw} -ar 44100 -ac {ch}");
        }
    }

    [Theory]
    [InlineData("pcm_s8_planar"), InlineData("pcm_s16le_planar"), InlineData("pcm_s16be_planar"), InlineData("pcm_s24le_planar"), InlineData("pcm_s32le_planar"), InlineData("pcm_s64le"), InlineData("pcm_s64be")]
    public void EncodeOnly(string codec) => AssertSame(Wav("pcm_s24le", 2), $"-c:a {codec} -f framecrc");

    [Theory]
    [InlineData("adpcm_ima_wav", "wav"), InlineData("adpcm_ms", "wav"), InlineData("adpcm_yamaha", "wav"), InlineData("adpcm_swf", "wav"), InlineData("adpcm_ima_qt", "caf"), InlineData("adpcm_ima_qt", "aiff")]
    public void Adpcm(string codec, string format)
    {
        foreach (int ch in (int[])[1, 2])
        {
            string src = Wav("pcm_s16le", ch), f = Media($"{codec}_{ch}.{format}", $"-i {src} -c:a {codec}");
            AssertSame(f);
            foreach (int trellis in (int[])[0, 3]) AssertSame(src, $"-c:a {codec} -trellis {trellis} -f {format}");
        }
        AudioFuzz.Run(Media($"{codec}_2.{format}", ""));
    }

    [Theory]
    [InlineData(2), InlineData(3), InlineData(4), InlineData(5)]
    public void G726(int bits)
    {
        string src = Wav("pcm_s16le", 1, 8000);
        foreach (var (codec, format) in (ReadOnlySpan<(string, string)>)[("g726", "wav"), ("g726le", "au")])
        {
            AssertSame(src, $"-c:a {codec} -code_size {bits} -f {format}");
            AssertSame(Media($"{codec}_{bits}.{format}", $"-i {src} -c:a {codec} -code_size {bits}"));
        }
    }

    [Fact]
    public void G722()
    {
        AssertSame(Wav("pcm_s16le", 1, 16000), "-c:a g722 -f wav");
        AssertSame(Fate("g722/conf-adminmenu-162.g722"), "-f framecrc");
    }

    [Theory]
    [InlineData("wav/IMAADPCM_3bits.wav"), InlineData("qt-surge-suite/surge-2-16-L-ms02.mov"), InlineData("qt-surge-suite/surge-2-16-L-ms11.mov"), InlineData("qt-surge-suite/surge-2-16-B-ima4.mov")]
    public void FateAdpcm(string sample) => AssertSame(Fate(sample), "-f framecrc");
}
