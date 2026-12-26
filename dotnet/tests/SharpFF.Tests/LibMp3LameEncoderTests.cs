using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Lame;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// The port has to write the same bytes as LAME compiled without SSE code and fast-math. The usual build of LAME rounds differently
/// in places, against that one the rule for lossy audio encoders applies.
/// </summary>
public class LibMp3LameEncoderTests
{
    private const string Hits = "aevalsrc=(random(0)*2-1)*0.8*exp(-mod(t\\,0.31)*60)+0.05*sin(2*PI*523*t)|(random(1)*2-1)*0.7*exp(-mod(t+0.1\\,0.43)*80)+0.2*sin(2*PI*180*t)";
    private const string Music = "aevalsrc=0.3*sin(2*PI*261.6*t)+0.2*sin(2*PI*(330+3*sin(6*t))*t)+0.04*(random(0)-0.5)+0.05*sin(2*PI*7040*t)|0.3*sin(2*PI*261.6*t+0.4)+0.2*sin(2*PI*523.3*t)*(0.5+0.5*sin(5*t))+0.02*(random(1)-0.5)";
    private const string Sweep = "aevalsrc=0.9*sin(2*PI*(100+4000*t)*t)|0.6*lt(mod(t\\,0.5)\\,0.25)*sin(2*PI*(9000-2500*t)*t)";

    private static string Wav(string kind, int rate, int channels, string format = "s16le")
    {
        string source = kind switch
        {
            "hits" => Hits + $":s={rate}", "music" => Music + $":s={rate}", "sweep" => Sweep + $":s={rate}",
            "noise" => $"anoisesrc=a=1:s=7:r={rate}", "silence" => $"anullsrc=cl=stereo:r={rate}", _ => throw new ArgumentException(kind),
        };
        return Media($"lame-{kind}-{rate}-{channels}-{format}.wav", $"-f lavfi -i {source}:d=2.3 -ac {channels} -c:a pcm_{format}");
    }

    private static void NeedsPlain() => Assert.SkipUnless(File.Exists(Path.Combine(LameRef, "ffmpeg")), "needs tools/build-reference-lame.sh");

    /// <summary>Same packets, timestamps, side data.</summary>
    private static void Same(string wav, string options) => AssertSame(wav, $"-c:a libmp3lame {options} -f framecrc", dir: LameRef);

    [Theory]
    [InlineData("hits")]
    [InlineData("music")]
    [InlineData("sweep")]
    [InlineData("noise")]
    [InlineData("silence")]
    public void Signals(string kind)
    {
        NeedsPlain();
        string wav = Wav(kind, 44100, 2);
        foreach (string o in (string[])["", "-b:a 48k", "-b:a 128k", "-b:a 320k", "-abr 1 -b:a 90k", "-abr 1 -b:a 224k", "-q:a 0", "-q:a 2", "-q:a 4.5", "-q:a 7", "-q:a 9"]) Same(wav, o);
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(11025)]
    [InlineData(12000)]
    [InlineData(16000)]
    [InlineData(22050)]
    [InlineData(24000)]
    [InlineData(32000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void SampleRates(int rate)
    {
        NeedsPlain();
        for (int ch = 1; ch <= 2; ch++)
            foreach (string o in (string[])["", "-b:a 32k", "-b:a 160k", "-abr 1 -b:a 56k", "-q:a 1", "-q:a 6"])
            {
                Same(Wav("hits", rate, ch), o);
                Same(Wav("music", rate, ch), o);
            }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void CompressionLevels(int level)
    {
        NeedsPlain();
        foreach (string o in (string[])["-b:a 128k", "-abr 1 -b:a 80k", "-q:a 3"])
        {
            Same(Wav("hits", 44100, 2), $"-compression_level {level} {o}");
            Same(Wav("music", 22050, 1), $"-compression_level {level} {o}");
        }
    }

    [Theory]
    [InlineData("-reservoir 0")]
    [InlineData("-reservoir 0 -q:a 1")]
    [InlineData("-reservoir 0 -abr 1 -b:a 130k")]
    [InlineData("-joint_stereo 0")]
    [InlineData("-joint_stereo 0 -q:a 4")]
    [InlineData("-copyright 1 -original 0")]
    [InlineData("-cutoff 5000 -q:a 0")]
    [InlineData("-cutoff 9000")]
    [InlineData("-cutoff 22000")]
    [InlineData("-cutoff 40000")]
    [InlineData("-strict 1 -b:a 320k")]
    [InlineData("-strict 1 -q:a 0")]
    [InlineData("-b:a 127999")]
    [InlineData("-b:a 8k")]
    [InlineData("-b:a 500k")]
    public void Options(string options)
    {
        NeedsPlain();
        foreach (string kind in (string[])["hits", "music", "noise"]) Same(Wav(kind, 44100, 2), options);
    }

    [Theory]
    [InlineData("s16le", "s16p")]
    [InlineData("s32le", "s32p")]
    [InlineData("f32le", "fltp")]
    public void SampleFormats(string wav, string format)
    {
        NeedsPlain();
        Same(Wav("music", 44100, 2, wav), $"-sample_fmt {format}");
        Same(Wav("music", 44100, 1, wav), $"-sample_fmt {format} -q:a 3");
    }

    [Fact]
    public void ShortInputs()
    {
        NeedsPlain();
        foreach (int n in (int[])[1, 100, 575, 576, 577, 1151, 1152, 1153, 1728, 2000, 2304, 5000])
        {
            Same(Wav("music", 44100, 2), $"-af atrim=end_sample={n}");
            Same(Wav("music", 44100, 2), $"-af atrim=end_sample={n} -q:a 2");
            Same(Wav("music", 16000, 1), $"-af atrim=end_sample={n}");
        }
    }

    /// <summary>Containers with the encoder delay and the end in the Xing header, in an edit list or in CodecDelay.</summary>
    [Theory]
    [InlineData("mp3", "")]
    [InlineData("mp3", "-q:a 4")]
    [InlineData("mp3", "-write_xing 0")]
    [InlineData("mp4", "")]
    [InlineData("matroska", "-q:a 4")]
    public void Containers(string format, string options)
    {
        NeedsPlain();
        foreach (int rate in (int[])[44100, 24000])
        {
            string outArgs = $"-c:a libmp3lame {options} -f {format}";
            Assert.Equal(Ref(Wav("music", rate, 2), outArgs, dir: LameRef), Net(Wav("music", rate, 2), outArgs));
        }
    }

    /// <summary>The gapless information gives back exactly the samples that went in, in both decoders.</summary>
    [Fact]
    public void Gapless()
    {
        string wav = Wav("music", 44100, 2), file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, Net(wav, "-c:a libmp3lame -f mp3"));
            int bytes = Net(wav, "-f f32le -c:a pcm_f32le").Length;
            Assert.Equal(bytes, Ref(file, "-f f32le -c:a pcm_f32le").Length);
            Assert.Equal(bytes, Net(file, "-f f32le -c:a pcm_f32le").Length);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Against the usual build of LAME: same packets and timestamps, sizes of CBR, and signal-to-noise ratio within 0.05 dB.</summary>
    [Theory]
    [InlineData("-b:a 128k")]
    [InlineData("-b:a 320k")]
    [InlineData("-abr 1 -b:a 150k")]
    [InlineData("-q:a 2")]
    [InlineData("-q:a 6")]
    public void UsualBuild(string options)
    {
        Assert.SkipUnless(File.Exists(Path.Combine(EncoderRef, "ffmpeg")), "needs tools/build-reference-encoders.sh");
        foreach (string kind in (string[])["hits", "music", "sweep"])
        {
            string wav = Wav(kind, 44100, 2), args = $"-c:a libmp3lame {options} -f ";
            string[] c = Lines(Ref(wav, args + "framecrc", dir: EncoderRef)), n = Lines(Net(wav, args + "framecrc"));
            int columns = options.StartsWith("-b") ? 5 : 4;
            Assert.Equal(c.Select(l => Columns(l, columns)), n.Select(l => Columns(l, columns)));
            double a = Snr(wav, Ref(wav, args + "mp3", dir: EncoderRef)), b = Snr(wav, Net(wav, args + "mp3"));
            Assert.InRange(b, a - 0.05, a + 0.05);
        }

        static string[] Lines(byte[] text) => [.. Encoding.Latin1.GetString(text).Split('\n').Where(static l => l.Length > 0 && l[0] != '#')];
        static string Columns(string line, int n) => string.Join(',', line.Split(',').Take(n));
    }

    private static double Snr(string wav, byte[] mp3)
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, mp3);
            byte[] x = Ref(wav, "-f f32le -c:a pcm_f32le"), y = Ref(file, "-f f32le -c:a pcm_f32le");
            Assert.Equal(x.Length, y.Length);
            double signal = 0, noise = 0;
            for (int i = 0; i < x.Length; i += 4)
            {
                double s = BitConverter.ToSingle(x, i), d = s - BitConverter.ToSingle(y, i);
                signal += s * s;
                noise += d * d;
            }
            return 10 * Math.Log10(signal / noise);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Loud and very quiet floats; C stops with an assertion where the port reports an error.</summary>
    [Theory]
    [InlineData("10")]
    [InlineData("100")]
    [InlineData("0.00001")]
    [InlineData("0.0000001")]
    public void Volume(string volume)
    {
        NeedsPlain();
        foreach (string o in (string[])["-b:a 128k", "-q:a 0", "-abr 1 -b:a 64k"]) Same(Wav("hits", 48000, 2), $"-af aformat=fltp,volume={volume}:precision=float -sample_fmt fltp {o}");
    }

    [Theory]
    [InlineData(float.NaN, false)]
    [InlineData(float.PositiveInfinity, true)]
    [InlineData(1e9f, false)]
    [InlineData(1e9f, true)]
    public void ImpossibleSamples(float value, bool vbr)
    {
        var par = new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Mp3, SampleRate = 44100, SampleFormat = SampleFormat.FltP, ChannelLayout = ChannelLayout.Mono };
        using var encoder = CodecRegistry.FindEncoder("libmp3lame")!.Create(par, new Rational(1, 44100), vbr ? new CodecOptions { ["q"] = "2" } : new CodecOptions { ["b"] = "128000" });
        using var frame = new Frame();
        frame.AllocAudio(SampleFormat.FltP, ChannelLayout.Mono, 1152, 44100);
        var random = new Random(1);
        Assert.Throws<SharpFFException>(() =>
        {
            for (int n = 0; n < 8; n++)
            {
                var samples = new float[1152];
                foreach (ref float x in samples.AsSpan()) x = value * (random.Next(2) * 2 - 1);
                Bytes.Write(samples, frame.AudioData(0));
                frame.Pts = n * 1152;
                encoder.Send(frame);
            }
        });
    }

    [Theory]
    [InlineData(LameRateMode.Cbr, 3)]
    [InlineData(LameRateMode.Cbr, 0)]
    [InlineData(LameRateMode.Abr, 3)]
    [InlineData(LameRateMode.Vbr, 3)]
    public void NoGarbage(object mode, int quality)
    {
        var lame = new LameEncoder(new LameSettings { SampleRate = 44100, Channels = 2, Mode = (LameRateMode)mode, BitRateKbps = 160, Quality = quality });
        float[] left = new float[1152], right = new float[1152];
        var output = new byte[1 << 16];
        var random = new Random(1);
        long before = 0;
        int bytes = 0;
        for (int n = 0; n < 60; n++)
        {
            if (n == 20) before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1152; i++)
            {
                left[i] = (float)(8000 * Math.Sin(i * (n + 1) * 0.001) + random.Next(-3000, 3000) * (n % 7 == 0 ? 5 : 1));
                right[i] = left[i] * 0.3f + random.Next(-500, 500);
            }
            bytes += lame.Encode(left, right, output);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(bytes > 10000);
    }

    [Theory]
    [InlineData("reservoir", "2")]
    [InlineData("b", "many")]
    [InlineData("cutoff", "x")]
    public void BadOptions(string name, string value)
    {
        var par = new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Mp3, SampleRate = 44100, SampleFormat = SampleFormat.S16P, ChannelLayout = ChannelLayout.Stereo };
        Assert.Throws<SharpFFException>(() => CodecRegistry.FindEncoder("libmp3lame")!.Create(par, new Rational(1, 44100), new CodecOptions { [name] = value }));
    }

    [Theory]
    [InlineData(96000, 2)]
    [InlineData(44100, 6)]
    public void BadFormats(int rate, int channels)
    {
        var par = new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Mp3, SampleRate = rate, SampleFormat = SampleFormat.S16P, ChannelLayout = ChannelLayout.Default(channels) };
        Assert.Throws<SharpFFException>(() => CodecRegistry.FindEncoder("libmp3lame")!.Create(par, new Rational(1, rate), new CodecOptions()));
    }
}
