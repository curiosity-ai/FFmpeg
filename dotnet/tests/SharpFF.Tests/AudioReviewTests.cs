using System.Text;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Differences between C and port that a side by side review of the audio codecs found.</summary>
public class AudioReviewTests
{
    /// <summary>A copy of the first audio stream with damaged bytes inside the packets.</summary>
    private static string Damaged(string sample, int amount, string extension = "mkv") =>
        Media($"review-{Path.GetFileName(sample)}-{amount}.{extension}", $"-t 12 -i {Fate(sample)} -map 0:a:0 -c copy -bsf:a noise=amount=-{amount}");

    /// <summary>The lines of a framecrc file without the checksums.</summary>
    private static string[] Timing(byte[] b) =>
        [.. Encoding.Latin1.GetString(b).Split('\n').Select(static l => l.StartsWith('#') ? l : string.Join(',', l.Split(',').Where(static (_, i) => i != 5)))];

    /// <summary>Same frames as C, and no bits of earlier frames decoded as sound after the end of a damaged one.</summary>
    [Theory]
    [InlineData("lossless-audio/luckynight-partial.wma", -10)]
    [InlineData("wmapro/8ch_nolfe.wma", 40)]
    [InlineData("wmapro/latin_192_mulitchannel_cut.wma", 25)]
    public void DamagedWmaReservoir(string sample, double snr)
    {
        string f = Damaged(sample, 4000);
        Assert.Equal(Timing(Ref(f, "-f framecrc")), Timing(Net(f, "-f framecrc")));
        Assert.InRange(CompareFloat(f).Snr, snr, double.PositiveInfinity);
    }

    /// <summary>-flags2 skip_manual leaves encoder delay and padding in the frames and passes them on as side data.</summary>
    [Theory]
    [InlineData("gapless/gapless.mp3")]
    [InlineData("aac/sbr_edit_end.mp4")]
    [InlineData("vorbis/mono_small.ogg")]
    [InlineData("wmav2/wma2-8000-mono.wma")]
    [InlineData("wmapro/end_discard.mkv")]
    public void SkipManual(string sample)
    {
        const string In = "-flags2 skip_manual", Out = "-map 0:a -c:a pcm_f32le -f framecrc";
        Assert.Equal(Timing(Ref(Fate(sample), Out, In)), Timing(Net(Fate(sample), Out, In)));
        Assert.InRange(CompareFloat(Fate(sample), "-map 0:a", inArgs: In).Snr, 90, double.PositiveInfinity);
    }

    [Theory]
    [InlineData("-flags qscale -global_quality 200")]
    [InlineData("-aac_coder twoloop -flags +qscale -global_quality 60")]
    public void AacQualityFlag(string options) =>
        AssertSame(Media("review-pulses.wav", "-f lavfi -i aevalsrc=exprs='if(eq(mod(n\\,3000)\\,0)\\,1\\,0)|sin(n/20)/3':s=48000:d=1 -c:a pcm_f32le"), $"-c:a aac {options} -f framecrc", "-cpuflags 0");

    private static string Tone => Media("review-51.wav", "-f lavfi -i aevalsrc=exprs='0.3*sin(n/20)|0.2*sin(n/35)|0.2*sin(n/9)|0.1*sin(n/400)|0.1*sin(n/50)|0.2*sin(n/77)':c=5.1:s=48000:d=0.5 -c:a pcm_s16le");

    /// <summary>Generic options and boolean names that did not reach the encoder.</summary>
    [Theory]
    [InlineData("-c:a ac3_fixed -cutoff 9000")]
    [InlineData("-c:a ac3 -cutoff 9000 -stereo_rematrixing off")]
    [InlineData("-c:a ac3 -center_mixlev 1/2")]
    [InlineData("-ac 2 -c:a vorbis -strict -2 -q:a -1")]
    [InlineData("-ac 2 -c:a vorbis -strict -2 -flags qscale -global_quality 300")]
    public void EncoderOptions(string options)
    {
        // pure tones: single mantissas of the float AC-3 encoder are at the mercy of the last bit (Ac3EncoderTests.Tones)
        if (options.Contains("-c:a ac3 ")) Assert.Equal(Timing(Ref(Tone, options + " -f framecrc")), Timing(Net(Tone, options + " -f framecrc")));
        else AssertSame(Tone, options + " -f framecrc", "-cpuflags 0");
    }

    /// <summary>A frame of two bytes: no endless loop, the error of C.</summary>
    [Fact]
    public void Eac3BitRateTooLow()
    {
        string[] args = ["-v", "error", "-i", Tone, "-c:a", "eac3", "-b:a", "1k", "-f", "null", "-"];
        Assert.NotEqual(0, ExecAny(Path.Combine(RefDir, "ffmpeg"), args).Code);
        Assert.Throws<SharpFFException>(() => Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(args)));
    }

    /// <summary>The LATM decoder of C has none of the options of the AAC decoder.</summary>
    [Fact]
    public void LatmOptions()
    {
        const string In = "-channel_order coded -dual_mono_mode main", Out = "-map 0:a -t 1 -f framecrc";
        Assert.Equal(Timing(Ref(Fate("aac/latm_stereo_to_51.ts"), Out, In)), Timing(Net(Fate("aac/latm_stereo_to_51.ts"), Out, In)));
    }

    [Theory]
    [InlineData("aac/foo.aac", "-dual_mono_mode 5")]
    [InlineData("aac/foo.aac", "-target_level 1")]
    [InlineData("dts/dts_es.dts", "-channel_order 2")]
    [InlineData("dts/dts_es.dts", "-downmix nothing")]
    [InlineData("truehd/atmos.thd", "-downmix nothing")]
    public void InvalidOptions(string sample, string option)
    {
        string[] args = ["-v", "error", .. option.Split(' '), "-i", Fate(sample), "-f", "null", "-"];
        Assert.NotEqual(0, ExecAny(Path.Combine(RefDir, "ffmpeg"), args).Code);
        Assert.Throws<SharpFFException>(() => Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(args)));
    }

    /// <summary>Lossless encoder: a back center channel in the major sync of TrueHD, the levels and the limits of the options.</summary>
    [Theory]
    [InlineData("-c:a truehd -strict -2 -af aformat=channel_layouts=4.0")]
    [InlineData("-c:a truehd -strict -2 -af aformat=channel_layouts=4.1")]
    [InlineData("-c:a truehd -strict -2 -prediction_order 2")]
    [InlineData("-c:a mlp -strict -2 -prediction_order 1")]
    public void MlpEncoder(string options) => AssertSame(Tone, options + " -f framecrc");

    [Fact]
    public void MlpEncoderLimits()
    {
        string[] args = ["-v", "error", "-i", Tone, "-c:a", "mlp", "-strict", "-2", "-max_interval", "5", "-f", "null", "-"];
        Assert.NotEqual(0, ExecAny(Path.Combine(RefDir, "ffmpeg"), args).Code);
        Assert.Throws<SharpFFException>(() => Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(args)));
    }

    /// <summary>The fixed point decoder returns to the last good configuration after a damaged program configuration element.</summary>
    [Fact]
    public void DamagedAacFixed()
    {
        string good = Media("review-octagonal.aac", "-f lavfi -i anoisesrc=d=1.5:r=48000:a=0.1 -af aformat=channel_layouts=octagonal -c:a aac"),
            f = Media("review-octagonal-damaged.nut", $"-i {good} -c copy -bsf:a noise=amount=-300");
        const string In = "-c:a aac_fixed", Out = "-c:a pcm_s32le -max_error_rate 1 -f framecrc";
        Assert.Equal(Ref(f, Out, In), Net(f, Out, In));
    }

    /// <summary>A damaged block that goes on after the end of its substream leaves the same parameters and filter states as in C.</summary>
    [Theory]
    [InlineData(206)]
    [InlineData(236)]
    [InlineData(378)]
    [InlineData(431)]
    public void DamagedTrueHd(int bit)
    {
        byte[] d = File.ReadAllBytes(Fate("truehd/atmos.thd"));
        for (int pos = 0, unit = 0; pos + 8 < d.Length; unit++)
        {
            int size = ((d[pos] & 15) << 8 | d[pos + 1]) * 2;
            if (size < 8) break;
            if (unit > 2 && pos + bit / 8 < d.Length) d[pos + bit / 8] ^= (byte)(128 >> (bit & 7));
            pos += size;
        }
        string f = Path.Combine(Path.GetTempPath(), $"review-{Environment.ProcessId}-{bit}.thd");
        try
        {
            File.WriteAllBytes(f, d);
            // the rematrixing of C in assembler overflows differently from its C version
            const string Out = "-c:a pcm_s32le -max_error_rate 1 -f framecrc";
            Assert.Equal(Ref(f, Out, "-cpuflags 0"), Net(f, Out));
        }
        finally { File.Delete(f); }
    }

    /// <summary>Two superframes in a packet, both cut in the middle: the coefficients of the first do not go on in the second.</summary>
    [Fact]
    public void WmaPastTheEndOfASuperframe()
    {
        string wma = Media("review-v1.wma", "-f lavfi -i anoisesrc=d=2:r=22050:a=0.3:seed=1 -ac 2 -c:a wmav1 -b:a 48k"),
            good = Media("review-v1.mkv", $"-i {wma} -c copy");
        byte[] d = File.ReadAllBytes(good);
        int at = d.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x60, 0x01, 2, 0, 0x22, 0x56, 0, 0]) + 12; // WAVEFORMATEX.nBlockAlign
        Assert.Equal(278, d[at] | d[at + 1] << 8);
        (d[at], d[at + 1]) = (139, 0);
        string f = Path.Combine(Path.GetTempPath(), $"review-{Environment.ProcessId}-v1.mkv");
        try
        {
            File.WriteAllBytes(f, d);
            const string Out = "-max_error_rate 1 -f framecrc";
            Assert.Equal(Timing(Ref(f, Out)), Timing(Net(f, Out)));
            Assert.InRange(CompareFloat(f, "-max_error_rate 1").Snr, 90, double.PositiveInfinity);
        }
        finally { File.Delete(f); }
    }
}
