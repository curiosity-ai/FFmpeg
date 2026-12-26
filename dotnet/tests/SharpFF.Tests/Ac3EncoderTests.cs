using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// The float encoders are not bit exact by design: rounding of the MDCT flips single mantissas, also between the reference and
/// itself under -cpuflags 0. Given the MDCT output of C, the port writes identical files. The tests require the same packets
/// (count, size, timestamps), SNR against the input within 0.05 dB of C, and, where it holds, a share of byte-identical packets.
/// </summary>
public class Ac3EncoderTests
{
    private const string Source = "-f lavfi -i aevalsrc=exprs=0.4*sin(2*PI*(220+30*sin(2*t))*t)+0.1*random(0)*gt(sin(3*t)\\,0)+0.01*random(9)|0.3*sin(2*PI*(300+400*t)*t)+0.05*random(1)|0.3*sin(2*PI*880*t)+0.02*random(3)|0.3*sin(2*PI*50*t)|0.2*sin(2*PI*440*t)*sin(5*t)+0.03*random(4)|0.15*random(2)*sin(2*t)+0.01*random(5):s=48000:c=5.1:d=2 ";

    private static string Wav(int channels, int rate = 48000) => Media($"ac3enc-{channels}-{rate}.wav", $"{Source}-ac {channels} -ar {rate} -c:a pcm_s16le");

    private static void Same(string input, string args, double identical = 0.9)
    {
        string[] r = Lines(Ref(input, args + " -f framecrc")), n = Lines(Net(input, args + " -f framecrc"));
        Assert.True(r.Length > 20);
        Assert.Equal(r.Select(NoHash), n.Select(NoHash));
        int same = r.Zip(n).Count(static p => p.First == p.Second);
        Assert.True(same >= identical * r.Length, $"{same} of {r.Length} packets identical");

        static string[] Lines(byte[] b) => Encoding.Latin1.GetString(b).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        static string NoHash(string l) => l.StartsWith('#') ? l : string.Join(',', l.Split(',').Where(static (_, i) => i != 5));
    }

    /// <summary>SNR against the input of the reference's and the port's stream, both decoded by the reference.</summary>
    private static void SameQuality(string input, string encoder, string args, int channels, string layout = "")
    {
        var original = Samples(Reference.FFmpeg(["-i", input, .. layout.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-f", "f32le", "-"]));
        double r = Quality(Ref(input, $"-c:a {encoder} {args} {layout} -f {encoder}")), n = Quality(Net(input, $"-c:a {encoder} {args} {layout} -f {encoder}"));
        Assert.True(Math.Abs(r - n) < 0.05, $"SNR reference {r}, port {n}");

        double Quality(byte[] stream)
        {
            string tmp = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(tmp, stream);
                var d = Samples(Reference.FFmpeg("-f", encoder, "-i", tmp, "-f", "f32le", "-")).AsSpan(256 * channels); // encoder delay
                double sig = 0, err = 0;
                for (int i = 0; i < Math.Min(d.Length, original.Length); i++)
                {
                    double o = original[i], e = o - d[i];
                    sig += o * o;
                    err += e * e;
                }
                return 10 * Math.Log10(sig / err);
            }
            finally { File.Delete(tmp); }
        }

        static float[] Samples(byte[] b)
        {
            var f = new float[b.Length / 4];
            for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToSingle(b, i * 4);
            return f;
        }
    }

    [Theory]
    [InlineData("ac3", "", 6)]
    [InlineData("ac3", "-b:a 224k", 6)]
    [InlineData("ac3", "", 2)]
    [InlineData("ac3", "-b:a 96k", 2)]
    [InlineData("ac3", "", 1)]
    [InlineData("eac3", "", 6)]
    [InlineData("eac3", "-b:a 64k", 2)]
    [InlineData("eac3", "-b:a 200k", 2)]
    [InlineData("eac3", "", 1)]
    public void Encode(string encoder, string args, int channels)
    {
        Same(Wav(channels), $"-c:a {encoder} {args}");
        SameQuality(Wav(channels), encoder, args, channels);
    }

    /// <summary>Frames of 3, 2 and 1 blocks: 16 bit mantissas everywhere, finer than the float noise.</summary>
    [Theory]
    [InlineData("-b:a 1500k")]
    [InlineData("-b:a 3000k")]
    [InlineData("-b:a 5000k")]
    public void Eac3ShortFrames(string args)
    {
        Same(Wav(2), "-c:a eac3 " + args, 0);
        SameQuality(Wav(2), "eac3", args, 2);
    }

    [Theory]
    [InlineData("44100", "2")]
    [InlineData("44100", "6")]
    [InlineData("32000", "2")]
    [InlineData("32000", "6")]
    public void SampleRates(string rate, string channels)
    {
        string f = Wav(int.Parse(channels), int.Parse(rate));
        Same(f, "-c:a ac3 -b:a 192k");
        Same(f, "-c:a eac3 -b:a 192k");
        SameQuality(f, "ac3", "-b:a 192k", int.Parse(channels));
        SameQuality(f, "eac3", "-b:a 192k", int.Parse(channels));
    }

    [Theory]
    [InlineData("2.1", 3)]
    [InlineData("3.0", 3)]
    [InlineData("3.0(back)", 3)]
    [InlineData("4.0", 4)]
    [InlineData("quad", 4)]
    [InlineData("quad(side)", 4)]
    [InlineData("3.1", 4)]
    [InlineData("4.1", 5)]
    [InlineData("5.0", 5)]
    [InlineData("5.1(side)", 6)]
    public void Layouts(string layout, int channels)
    {
        Same(Wav(6), "-c:a ac3 -channel_layout " + layout);
        Same(Wav(6), "-c:a eac3 -channel_layout " + layout);
        SameQuality(Wav(6), "ac3", "", channels, "-channel_layout " + layout);
        SameQuality(Wav(6), "eac3", "", channels, "-channel_layout " + layout);
    }

    [Theory]
    [InlineData("ac3", 2, "-channel_coupling 1 -cpl_start_band 0")]
    [InlineData("eac3", 2, "-channel_coupling 1 -cpl_start_band 0")]
    [InlineData("ac3", 2, "-channel_coupling 0")]
    [InlineData("ac3", 2, "-stereo_rematrixing 0 -cutoff 8000")]
    [InlineData("ac3", 2, "-dialnorm -20 -mixing_level 90 -room_type small -copyright 1 -original 0")]
    [InlineData("eac3", 2, "-dialnorm -20 -mixing_level 90 -room_type small -copyright 1 -original 0")]
    [InlineData("ac3", 2, "-dsur_mode on -dheadphone_mode on -ad_conv_type hdcd")]
    [InlineData("eac3", 2, "-audio_service_type di")]
    [InlineData("ac3", 6, "-center_mixlev 0.707 -surround_mixlev 0")]
    [InlineData("ac3", 6, "-dmix_mode loro -ltrt_cmixlev 0.707 -ltrt_surmixlev 0.5 -loro_cmixlev 1.0 -loro_surmixlev 0")]
    [InlineData("ac3", 6, "-dsurex_mode on")]
    [InlineData("eac3", 6, "-dmix_mode loro -ltrt_cmixlev 0.707 -dsurex_mode dpliiz -mixing_level 100")]
    public void Options(string encoder, int channels, string args)
    {
        Same(Wav(channels), $"-c:a {encoder} {args}");
        SameQuality(Wav(channels), encoder, args, channels);
    }

    /// <summary>
    /// Pure tones: the center channel repeats exactly every 25 frames, so one coefficient at a rounding threshold differs again and
    /// again. No minimum of identical packets here.
    /// </summary>
    [Theory]
    [InlineData("ac3", "", 6)]
    [InlineData("eac3", "", 6)]
    [InlineData("ac3", "-b:a 224k", 6)]
    [InlineData("ac3", "-b:a 640k", 6)]
    public void Tones(string encoder, string args, int channels)
    {
        string f = Media("ac3enc-tones.wav", "-f lavfi -i aevalsrc=exprs=0.4*sin(2*PI*(220+30*sin(2*t))*t)+0.1*random(0)*gt(sin(3*t)\\,0)|0.3*sin(2*PI*(300+400*t)*t)+0.05*random(1)|0.3*sin(2*PI*880*t)|0.3*sin(2*PI*50*t)|0.2*sin(2*PI*440*t)*sin(5*t)|0.15*random(2)*sin(2*t):s=48000:c=5.1:d=10 -c:a pcm_s16le");
        Same(f, $"-c:a {encoder} {args}", 0);
        SameQuality(f, encoder, args, channels);
    }

    /// <summary>A real 5.1 recording gives byte-identical files, muxing included.</summary>
    [Theory]
    [InlineData("-c:a ac3 -f ac3")]
    [InlineData("-c:a eac3 -f eac3")]
    [InlineData("-c:a ac3 -f matroska")]
    [InlineData("-c:a eac3 -f mpegts")]
    public void RealAudio(string args) => AssertSame(Media("ac3enc-monsters.wav", $"-i {Reference.Fate("ac3/monsters_inc_5.1_448_small.ac3")} -c:a pcm_s16le"), args);
}
