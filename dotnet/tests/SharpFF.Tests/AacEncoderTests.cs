using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class AacEncoderTests
{
    private const string Speech = "aevalsrc=0.35*sin(2*PI*(200+150*sin(2*PI*0.7*t))*t)*(0.5+0.5*sin(2*PI*4*t))+0.1*(random(0)*2-1)*lt(mod(t\\,0.4)\\,0.08)+0.15*sin(2*PI*1900*t)*(0.5+0.5*sin(2*PI*3*t))";
    private const string Hits = "aevalsrc=(random(0)*2-1)*0.8*exp(-mod(t\\,0.31)*60)+0.05*sin(2*PI*523*t)|(random(1)*2-1)*0.7*exp(-mod(t+0.1\\,0.43)*80)+0.2*sin(2*PI*180*t)";
    private const string Chord = "aevalsrc=0.2*sin(2*PI*261.6*t)+0.2*sin(2*PI*329.6*t)+0.15*sin(2*PI*392*t)+0.05*sin(2*PI*7040*t)|0.2*sin(2*PI*261.6*t+1)+0.1*sin(2*PI*523.3*t)+0.1*sin(2*PI*9000*t)";
    private const string Noise = "anoisesrc=a=0.3:s=7:c=pink";

    /// <summary>Test signals by name: kind_rate_layout.</summary>
    private static string Wav(string name)
    {
        string[] p = name.Split('_');
        string src = p[0] switch { "speech" => Speech, "hits" => Hits, "chord" => Chord, "noise" => Noise, "silence" => "anullsrc=cl=stereo", _ => throw new ArgumentException(name) };
        // the multichannel signals mix everything, so that no two channels are alike
        string filter = p[2] is "mono" or "stereo" ? "" :
            $"-f lavfi -i {Speech}:s=48000:d=1.7 -f lavfi -i {Noise}:r=48000:d=1.7 -filter_complex [0:a][1:a][2:a]amerge=3,aformat=channel_layouts=4.0,aresample=ochl={p[2]} ";
        return Media($"aacenc-{name}.wav", $"-f lavfi -i {src}{(p[0] is "noise" or "silence" ? ":r=" : ":s=")}{(p[2] is "mono" or "stereo" ? p[1] : "48000")}:d={(filter == "" ? 3 : 1.7).ToString(CultureInfo.InvariantCulture)} {filter}-ar {p[1]} {(filter == "" ? "-ac " + (p[2] == "mono" ? 1 : 2) + " " : "")}-c:a pcm_s16le");
    }

    /// <summary>Byte-identical packets, timestamps, side data and extradata against the scalar C code.</summary>
    private static void Same(string wav, string options) => AssertSame(wav, $"-c:a aac {options} -f framecrc", "-cpuflags 0");

    [Theory]
    [InlineData("speech")]
    [InlineData("hits")]
    [InlineData("chord")]
    [InlineData("noise")]
    [InlineData("silence")]
    public void Signals(string kind)
    {
        string wav = Wav(kind + "_44100_stereo");
        foreach (string o in (string[])["", "-b:a 48k", "-b:a 256k", "-q:a 1", "-aac_coder twoloop", "-aac_coder fast"]) Same(wav, o);
    }

    [Theory]
    [InlineData(7350)]
    [InlineData(8000)]
    [InlineData(11025)]
    [InlineData(12000)]
    [InlineData(16000)]
    [InlineData(22050)]
    [InlineData(24000)]
    [InlineData(32000)]
    [InlineData(48000)]
    [InlineData(64000)]
    [InlineData(88200)]
    [InlineData(96000)]
    public void SampleRates(int rate)
    {
        Same(Wav($"speech_{rate}_mono"), "");
        Same(Wav($"hits_{rate}_stereo"), "");
        Same(Wav($"hits_{rate}_stereo"), "-aac_coder twoloop");
    }

    [Theory]
    [InlineData("2.1")]
    [InlineData("3.0")]
    [InlineData("4.0")]
    [InlineData("quad")]
    [InlineData("5.0")]
    [InlineData("5.1")]
    [InlineData("5.1(side)")]
    [InlineData("6.0")]
    [InlineData("6.1")]
    [InlineData("7.0")]
    [InlineData("7.1")]
    [InlineData("7.1(wide)")]
    [InlineData("octagonal")]
    [InlineData("5.1.2")]
    [InlineData("7.1.4")]
    public void Layouts(string layout)
    {
        string wav = Wav("hits_48000_" + layout);
        Same(wav, "");
        Same(wav, "-aac_coder twoloop");
        Same(wav, "-aac_pce 1 -q:a 1 -aac_allow_71wide 1");
    }

    [Theory]
    [InlineData("-b:a 24k")]
    [InlineData("-b:a 600k")]
    [InlineData("-q:a 0.1")]
    [InlineData("-q:a 5")]
    [InlineData("-b:a 96k -aac_rc abr")]
    [InlineData("-b:a 96k -aac_nmr_speed 4")]
    [InlineData("-b:a 64k -aac_pns 0 -aac_is 0")]
    [InlineData("-b:a 64k -aac_ms 1 -aac_tns 0")]
    [InlineData("-b:a 64k -aac_ms 0")]
    [InlineData("-b:a 96k -cutoff 9000")]
    [InlineData("-b:a 96k -bt 0")]
    [InlineData("-profile:a mpeg2_aac_low")]
    [InlineData("-aac_coder twoloop -b:a 48k")]
    [InlineData("-aac_coder twoloop -q:a 0.3")]
    [InlineData("-aac_coder twoloop -b:a 96k -bt 0")]
    [InlineData("-aac_coder twoloop -aac_ms 1")]
    [InlineData("-aac_coder fast -b:a 64k")]
    [InlineData("-aac_coder fast -q:a 1")]
    public void Options(string options)
    {
        Same(Wav("hits_44100_stereo"), options);
        Same(Wav("speech_32000_mono"), options);
    }

    /// <summary>
    /// Against the reference with its default (assembly) settings: both decoders accept the stream, the bitrate is within 1 %
    /// and neither the SNR nor the segmental SNR is more than 0.05 dB worse.
    /// </summary>
    [Theory]
    [InlineData("speech_16000_mono", "-b:a 32k")]
    [InlineData("speech_44100_stereo", "")]
    [InlineData("hits_44100_stereo", "-b:a 96k")]
    [InlineData("chord_48000_stereo", "")]
    [InlineData("noise_48000_mono", "-b:a 96k")]
    [InlineData("silence_44100_stereo", "")]
    [InlineData("hits_96000_stereo", "-b:a 192k")]
    [InlineData("speech_8000_mono", "")]
    [InlineData("hits_48000_5.1", "")]
    [InlineData("hits_48000_7.1", "-aac_pce 1")]
    [InlineData("chord_44100_stereo", "-aac_coder twoloop")]
    public void Quality(string name, string options)
    {
        string wav = Wav(name), dir = Directory.CreateTempSubdirectory("aacenc").FullName;
        try
        {
            string c = Path.Combine(dir, "c.aac"), n = Path.Combine(dir, "n.aac");
            File.WriteAllBytes(c, Ref(wav, $"-c:a aac {options} -f adts"));
            File.WriteAllBytes(n, Net(wav, $"-c:a aac {options} -f adts"));
            // The sizes of single packets depend on rounding: C with SIMD differs from its own scalar code, which the other tests match exactly.
            Assert.InRange(new FileInfo(n).Length / (double)new FileInfo(c).Length, 0.99, 1.01);
            Assert.Equal(Times(Ref(wav, $"-c:a aac {options} -f framecrc")), Times(Net(wav, $"-c:a aac {options} -f framecrc")));
            byte[] src = Ref(wav, "-c:a pcm_f32le -f f32le"), a = Decode(c), b = Decode(n);
            Assert.Equal(a.Length, b.Length);
            var (max, snr) = CompareFloat(n);
            Assert.True(snr >= 90 && max <= 1.0 / (1 << 14), $"decoders differ: {snr} dB, {max}");
            int channels = name.EndsWith("7.1") ? 8 : name.EndsWith("5.1") ? 6 : name.EndsWith("mono") ? 1 : 2;
            var (cs, cseg) = Snr(src, a, channels);
            var (ns, nseg) = Snr(src, b, channels);
            Assert.True(ns >= cs - 0.05 && nseg >= cseg - 0.05, $"SNR {ns:F2} vs. {cs:F2}, segmental {nseg:F2} vs. {cseg:F2}");
        }
        finally { Directory.Delete(dir, true); }

        static string[] Times(byte[] crc) => [.. System.Text.Encoding.Latin1.GetString(crc).Split('\n').Where(l => l != "").Select(l => l[0] == '#' ? l : string.Join(',', l.Split(',')[..4]))];
        static byte[] Decode(string path) => Reference.FFmpeg("-xerror", "-err_detect", "explode", "-i", path, "-c:a", "pcm_f32le", "-f", "f32le", "-");
    }

    /// <summary>SNR and the mean of the SNR of 1024 sample blocks limited to -10..60 dB; the decoded signal is 1024 samples late.</summary>
    private static (double Total, double Segmental) Snr(byte[] src, byte[] dec, int channels)
    {
        double sig = 1e-12, err = 1e-12, seg = 0;
        int blocks = 0, frame = 1024 * channels;
        for (int at = 0; at + frame <= src.Length / 4 && at + 2 * frame <= dec.Length / 4; at += frame)
        {
            double s = 1e-9, e = 1e-9;
            for (int i = at; i < at + frame; i++)
            {
                double x = BitConverter.ToSingle(src, i * 4), d = x - BitConverter.ToSingle(dec, (i + frame) * 4);
                s += x * x;
                e += d * d;
            }
            sig += s;
            err += e;
            seg += Math.Clamp(10 * Math.Log10(s / e), -10, 60);
            blocks++;
        }
        Assert.NotEqual(0, blocks);
        return (10 * Math.Log10(sig / err), seg / blocks);
    }

    [Fact]
    public void InputErrors()
    {
        var par = new CodecParameters { CodecType = MediaType.Audio, SampleRate = 44100, ChannelLayout = ChannelLayout.Stereo, SampleFormat = SampleFormat.FltP };
        Assert.Throws<SharpFFException>(() => Create(par, ("profile", "aac_main")));
        Assert.Throws<SharpFFException>(() => Create(par, ("b", "x")));
        Assert.Throws<SharpFFException>(() => Create(par, ("aac_coder", "7")));
        var odd = par.Clone();
        odd.SampleRate = 44000;
        Assert.Throws<SharpFFException>(() => Create(odd));
        odd = par.Clone();
        odd.ChannelLayout = ChannelLayout.FromMask(0x603f | 1 << 20);
        Assert.Throws<SharpFFException>(() => Create(odd));

        // NaN and infinite samples are refused like in C; extreme but finite ones are coded
        foreach (float bad in (float[])[float.NaN, float.PositiveInfinity]) Assert.Throws<SharpFFException>(() => EncodeConstant(par, bad));
        Assert.True(EncodeConstant(par, 1000f) > 0);
        Assert.True(EncodeConstant(par, 1e-30f) > 0);
        // nothing in, nothing out
        using var e = Create(par);
        e.SendEof();
        Assert.False(e.TryReceive(new Packet()));
    }

    private static AacEncoder Create(CodecParameters par, params (string, string)[] options)
    {
        var o = new CodecOptions();
        foreach (var (k, v) in options) o[k] = v;
        return new AacEncoder(par, new(1, par.SampleRate), o);
    }

    private static int EncodeConstant(CodecParameters par, float value)
    {
        using var e = Create(par);
        using var pkt = new Packet();
        int count = 0;
        var samples = new float[1024];
        for (int i = 0; i < 6; i++)
        {
            using var f = new Frame();
            f.AllocAudio(SampleFormat.FltP, par.ChannelLayout, 1024, par.SampleRate);
            for (int k = 0; k < samples.Length; k++) samples[k] = (k * 7919 % 13 - 6) * value;
            for (int ch = 0; ch < 2; ch++) Bytes.Write(samples, f.AudioData(ch));
            f.Pts = i * 1024;
            e.Send(f);
        }
        e.SendEof();
        while (e.TryReceive(pkt)) count++;
        return count;
    }

    // ---------------------------------------------------------------- ADTS

    [Theory]
    [InlineData("-c:a aac")]
    [InlineData("-c:a aac -write_mpeg2 1")]
    [InlineData("-c:a aac -write_id3v2 1 -metadata title=Hé -metadata comment=x -metadata foo=bar")]
    [InlineData("-c:a aac -write_apetag 1 -metadata title=T")]
    public void AdtsMux(string options)
    {
        // identical packets need the scalar encoder; the muxer is compared on top of it
        foreach (string wav in (string[])[Wav("chord_44100_stereo"), Wav("hits_48000_octagonal")])
            Assert.Equal(Convert.ToHexString(Ref(wav, options + " -f adts", "-cpuflags 0")), Convert.ToHexString(Net(wav, options + " -f adts")));
    }

    [Theory]
    [InlineData("aac/ct_faac-adts.aac")]
    [InlineData("aac/foo.aac")]
    [InlineData("aac/id3v2.aac")]
    [InlineData("gen:chord_44100_stereo")]
    [InlineData("gen:hits_48000_octagonal")]
    public void AdtsToAsc(string sample)
    {
        string path = sample.StartsWith("gen:") ? Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".aac") : Fate(sample);
        try
        {
            if (sample.StartsWith("gen:")) File.WriteAllBytes(path, Ref(Wav(sample[4..]), "-c:a aac -f adts"));
            // "0, dts, pts, duration, size, adler[, S=1, type, size, adler]"
            string[] expected = [.. Encoding.ASCII.GetString(Ref(path, "-c copy -bsf:a aac_adtstoasc -f framecrc")).Split('\n').Where(static l => l.Length > 0 && l[0] != '#')];
            Assert.NotEmpty(expected);
            using var demuxer = FormatRegistry.Open(path);
            var filter = new AdtsToAsc(demuxer.Streams[0].Par.ExtraData);
            using var pkt = new Packet();
            int i = 0;
            for (; demuxer.ReadFrame(pkt); pkt.Unref())
            {
                filter.Filter(pkt);
                if (pkt.Size == 0) continue;
                string[] f = expected[i++].Split(',', StringSplitOptions.TrimEntries);
                Assert.Equal(f[4], pkt.Size.ToString());
                Assert.Equal(f[5], $"0x{Adler32.Update(0, pkt.Data):x8}");
                byte[]? extra = pkt.GetSideData(PacketSideDataType.NewExtradata);
                Assert.Equal(f.Length > 6, extra is not null);
                if (extra is null) continue;
                string side = string.Join(',', f[7..]);
                Assert.Contains(extra.Length.ToString(), side);
                Assert.Contains($"0x{Adler32.Update(0, extra):x8}", side);
            }
            Assert.Equal(expected.Length, i);
        }
        finally { if (sample.StartsWith("gen:")) File.Delete(path); }
    }
}
