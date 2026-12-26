using SharpFF.Codec;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class DcaTests
{
    private const string Copy = "-map 0 -c copy -f framecrc", Suite = "dts/dcadec-suite/";
    private const string Source = "-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)+0.1*random(0)|0.3*sin(2*PI*(200+900*t)*t)|0.2*sin(2*PI*1000*t)|0.2*sin(2*PI*60*t)|0.1*random(1)|0.2*sin(2*PI*3000*t):s=48000:c=5.1(side):d=2 ";

    /// <summary>With -bitexact C uses its fixed-point synthesis, which must match exactly; without it the float one.</summary>
    private static void Check(string f, string inArgs = "")
    {
        AssertSame(f, "-map 0:a:0 -f framemd5", inArgs);
        VorbisTests.Same(f, "-map 0:a:0", inArgs: inArgs);
    }

    [Theory]
    [InlineData("dts/dts.ts")]
    [InlineData("dts/dts_es.dts")]
    [InlineData("dts/dtsx_7.1.4_24bit.dts")]
    [InlineData("dts/master_audio_7.1_24bit.dts")]
    [InlineData(Suite + "core_51_24_48_768_0.dtshd")]
    [InlineData(Suite + "core_51_24_48_768_1.dtshd")]
    [InlineData(Suite + "x96_51_24_96_1509.dtshd")]
    [InlineData(Suite + "x96_xch_61_24_96_3840.dtshd")]
    [InlineData(Suite + "x96_xxch_71_24_96_3840.dtshd")]
    [InlineData(Suite + "xbr_51_24_48_3840.dtshd")]
    [InlineData(Suite + "xbr_xch_61_24_48_3840.dtshd")]
    [InlineData(Suite + "xbr_xxch_71_24_48_3840.dtshd")]
    [InlineData(Suite + "xch_61_24_48_768.dtshd")]
    [InlineData(Suite + "xll_51_16_192_768_0.dtshd")]
    [InlineData(Suite + "xll_51_16_192_768_1.dtshd")]
    [InlineData(Suite + "xll_51_24_48_768.dtshd")]
    [InlineData(Suite + "xll_51_24_48_none.dtshd")]
    [InlineData(Suite + "xll_71_24_48_768_0.dtshd")]
    [InlineData(Suite + "xll_71_24_48_768_1.dtshd")]
    [InlineData(Suite + "xll_71_24_96_768.dtshd")]
    [InlineData(Suite + "xll_x96_51_24_96_1509.dtshd")]
    [InlineData(Suite + "xll_xch_61_24_48_768.dtshd")]
    [InlineData(Suite + "xxch_71_24_48_2046.dtshd")]
    public void Fate(string path)
    {
        string f = Reference.Fate(path);
        AssertSame(f, Copy);
        Check(f);
        AssertFloatPath(f);
    }

    /// <summary>The float synthesis: neither side runs with -bitexact on the decoder.</summary>
    private static void AssertFloatPath(string f)
    {
        string tmp = Path.GetTempFileName();
        try
        {
            string[] args = ["-i", f, "-map", "0:a:0", "-c:a", "pcm_f32le", "-f", "f32le", "-y", tmp];
            Reference.FFmpeg(["-threads", "1", .. args]);
            byte[] r = File.ReadAllBytes(tmp);
            Assert.Equal(0, Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(args)));
            byte[] n = File.ReadAllBytes(tmp);
            Assert.NotEmpty(r);
            Assert.Equal(r.Length, n.Length);
            double max = 0, sig = 0, err = 0;
            for (int i = 0; i < r.Length; i += 4)
            {
                double a = BitConverter.ToSingle(r, i), d = a - BitConverter.ToSingle(n, i);
                max = Math.Max(max, Math.Abs(d));
                sig += a * a;
                err += d * d;
            }
            Assert.True(max <= Math.Pow(2, -14) && (err == 0 || 10 * Math.Log10(sig / err) >= 90), $"max {max}, SNR {10 * Math.Log10(sig / err)}");
        }
        finally { File.Delete(tmp); }
    }

    [Theory]
    [InlineData("-downmix stereo")]
    [InlineData("-downmix 5.1(side)")]
    [InlineData("-downmix 7.1")]
    [InlineData("-channel_order coded")]
    public void Options(string args)
    {
        foreach (var f in (string[])["dts/dtsx_7.1.4_24bit.dts", Suite + "core_51_24_48_768_1.dtshd", Suite + "x96_xxch_71_24_96_3840.dtshd", Suite + "xch_61_24_48_768.dtshd",
            Suite + "xll_51_16_192_768_0.dtshd", Suite + "xll_71_24_48_768_1.dtshd"])
            AssertSame(Reference.Fate(f), "-f framemd5", args);
    }

    [Fact]
    public void CoreOnly()
    {
        AssertSame(Reference.Fate("dts/dts_es.dts"), "-f framemd5", "-core_only 1");
        AssertSame(Reference.Fate(Suite + "xll_71_24_48_768_1.dtshd"), "-f framemd5", "-core_only 1");
    }

    [Theory]
    [InlineData("mono.dts", "-ac 1 -b:a 256k")]
    [InlineData("stereo.dts", "-ac 2 -b:a 512k")]
    [InlineData("51.dts", "-b:a 1509k")]
    [InlineData("44.mkv", "-ac 2 -ar 44100 -b:a 768k")]
    public void Generated(string name, string args)
    {
        string f = Media("dca-" + name, Source + args + " -c:a dca -strict -2");
        AssertSame(f, Copy);
        Check(f);
        AssertFloatPath(f);
    }

    [Fact]
    public void Remux() => AssertSame(Reference.Fate("dts/dts_es.dts"), "-c copy -f dts");

    /// <summary>DTS-CD style streams: little-endian and 14 bit words.</summary>
    [Fact]
    public void PackedFormats()
    {
        var be = File.ReadAllBytes(Media("dca-stereo.dts", Source + "-ac 2 -b:a 512k -c:a dca -strict -2"));
        var le = new byte[be.Length & ~1];
        for (int i = 0; i < le.Length; i += 2) (le[i], le[i + 1]) = (be[i + 1], be[i]);
        Run(le);
        // 14 bits per 16 bit word, in both byte orders; frames stay aligned because their size is a multiple of 7 words after padding
        var h = 0;
        var w = new List<byte>();
        int size = ((be[5] & 3) << 12 | be[6] << 4 | be[7] >> 4) + 1;
        for (; h + size <= be.Length; h += size)
        {
            ulong acc = 0;
            int bits = 0;
            for (int i = 0; i < size; i++)
            {
                acc = acc << 8 | be[h + i];
                bits += 8;
                if (bits >= 14) Word((uint)(acc >> (bits -= 14)) & 0x3fff);
            }
            if (bits > 0) Word((uint)(acc << (14 - bits)) & 0x3fff);
        }
        Run([.. w]);
        for (int i = 0; i < w.Count; i += 2) (w[i], w[i + 1]) = (w[i + 1], w[i]);
        Run([.. w]);

        void Word(uint v)
        {
            v = (v ^ 0x2000) - 0x2000;
            w.Add((byte)(v >> 8));
            w.Add((byte)v);
        }

        static void Run(byte[] d)
        {
            string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dts");
            try
            {
                File.WriteAllBytes(tmp, d);
                AssertSame(tmp, "-f framemd5", "-f dts");
                AssertSame(tmp, Copy, "-f dts");
            }
            finally { File.Delete(tmp); }
        }
    }

    /// <summary>
    /// No DTS Express sample or encoder is available, so LbrWriter makes valid streams with random values. All chunk parsers, the
    /// tonal and residual synthesis, partial stereo, LFE and all band limits get exercised this way.
    /// </summary>
    [Theory]
    [InlineData(12, 0x02, 0x14)]
    [InlineData(12, 0x01, 0x14)]
    [InlineData(12, 0x0f, 0x16)]
    [InlineData(12, 0x07, 0x08)]
    [InlineData(12, 0x06, 0x10)]
    [InlineData(6, 0x03, 0x14)]
    [InlineData(2, 0x02, 0x14)]
    [InlineData(12, 0x07, 0x34)]
    public void ExpressSynthetic(int rate, int channels, int flags)
    {
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dts");
        try
        {
            File.WriteAllBytes(tmp, Express(rate, channels, flags));
            AssertSame(tmp, Copy, "-f dts");
            var (max, snr) = CompareFloat(tmp, inArgs: "-f dts");
            Assert.True(snr >= 90 && max <= Math.Pow(2, -14), $"max {max}, SNR {snr}");
        }
        finally { File.Delete(tmp); }
    }

    internal static byte[] Express(int rate, int channels, int flags)
    {
        var rnd = new Random(rate * 1000 + channels * 100 + flags);
        var stream = new MemoryStream();
        for (int frame = 0; frame < 60; frame++)
        {
            var lbr = new MemoryStream();
            lbr.Write([0x0a, 0x80, 0x19, 0x21, (byte)(frame % 8 == 0 ? 2 : 1)]);
            if (frame % 8 == 0)
            {
                int br = 192000;
                lbr.Write([(byte)rate, (byte)channels, 0, 0, 8, (byte)flags, (byte)(br >> 16 | br >> 16 << 4), (byte)br, (byte)(br >> 8), (byte)br, (byte)(br >> 8)]);
            }
            var chunks = new LbrWriter(rnd, rate, channels, flags).Write();
            lbr.Write([0x86, (byte)(chunks.Length >> 8), (byte)chunks.Length]);
            chunks.WriteTo(lbr);
            while ((lbr.Length & 3) != 0) lbr.WriteByte(0);

            const int Header = 20;
            var h = new byte[Header + 8];
            var w = new BitWriter(h);
            w.Write(32, 0x64582025);
            w.Write(8, 0);
            w.Write(2, 0);
            w.Write(1, 0);
            w.Write(8, Header - 1);
            w.Write(16, (uint)(Header + lbr.Length - 1));
            w.Write(1, 0);
            w.Write(16, (uint)(lbr.Length - 1));
            w.Write(9, 5); // descriptor size - 1
            w.Write(3, 0);
            w.Write(1, 0);
            w.Write(1, 0);
            w.Write(2, 2); // LBR only
            w.Write(14, (uint)(lbr.Length - 1));
            w.Write(1, 0);
            w.Flush();
            stream.Write(h.AsSpan(0, Header));
            lbr.WriteTo(stream);
        }
        return stream.ToArray();
    }

    /// <summary>The encoder is fixed point: identical packets.</summary>
    [Theory]
    [InlineData("mono", 32000, "-b:a 256k -dca_adpcm 1", 1)]
    [InlineData("mono", 8000, "-b:a 64k", 1)]
    [InlineData("stereo", 44100, "", 2)]
    [InlineData("stereo", 48000, "-b:a 384k -dca_adpcm 1", 2)]
    [InlineData("quad(side)", 48000, "-b:a 768k", 4)]
    [InlineData("5.0(side)", 24000, "-b:a 1000k", 5)]
    [InlineData("5.1(side)", 48000, "-b:a 1509k -dca_adpcm 1", 6)]
    [InlineData("5.1(side)", 48000, "-b:a 3840k", 6)]
    public void Encode(string layout, int rate, string options, int channels)
    {
        string[] e = ["0.3*sin(2*PI*440*t)+0.05*random(0)", "0.28*sin(2*PI*440*t)", "0.2*random(2)*sin(3*t)", "0.4*sin(2*PI*50*t)", "0.2*sin(2*PI*(200+900*t)*t)", "0"];
        string f = Media($"dcaenc-{channels}-{rate}.wav", $"-f lavfi -i aevalsrc=exprs={string.Join('|', e.Take(channels))}:s={rate}:c={layout}:d=0.7 -c:a pcm_s32le");
        AssertSame(f, $"-c:a dca -strict -2 {options} -f framecrc");
        AssertSame(f, $"-c:a dca -strict -2 {options} -f dts");
    }

    [Fact]
    public void Fuzz()
    {
        AudioFuzz.Run(Reference.Fate("dts/dts_es.dts"), 8);
        foreach (var s in (string[])["xll_71_24_48_768_1", "xll_51_16_192_768_0", "x96_xxch_71_24_96_3840", "xbr_xxch_71_24_48_3840"]) AudioFuzz.Run(Reference.Fate(Suite + s + ".dtshd"));
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".dts");
        try
        {
            File.WriteAllBytes(tmp, Express(12, 0x0f, 0x16));
            AudioFuzz.Run(tmp);
        }
        finally { File.Delete(tmp); }
    }
}
