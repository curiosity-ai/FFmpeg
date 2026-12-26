using System.Buffers.Binary;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Formats without a sample in FATE: files written by hand with random payloads, compared with C.</summary>
public class CraftedAudioTests
{
    private static byte[] Random(int n, int seed = 5)
    {
        var b = new byte[n];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static byte[] U16(int v) => BitConverter.GetBytes((ushort)v);
    private static byte[] U32(int v) => BitConverter.GetBytes(v);
    private static byte[] Be32(int v) => BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(v));

    private static byte[] Wav(int tag, int channels, int rate, int align, int bits, byte[] data)
    {
        byte[] f = [.. U16(tag), .. U16(channels), .. U32(rate), .. U32(rate * 4), .. U16(align), .. U16(bits), .. U16(0)];
        return [.. "RIFF"u8, .. U32(20 + f.Length + data.Length), .. "WAVEfmt "u8, .. U32(f.Length), .. f, .. "data"u8, .. U32(data.Length), .. data];
    }

    private static void With(byte[] file, Action<string> test)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, file);
            test(path);
        }
        finally { File.Delete(path); }
    }

    private static void Same(byte[] file, string inArgs = "") => With(file, p =>
    {
        AssertSame(p, "-f framecrc", inArgs);
        AssertSame(p, "-c copy -f framecrc", inArgs);
    });

    private sealed class Bits
    {
        private readonly List<byte> _b = [];
        private int _n;
        public void Put(int n, int v)
        {
            for (int k = n - 1; k >= 0; k--, _n++)
            {
                if ((_n & 7) == 0) _b.Add(0);
                _b[^1] |= (byte)((v >> k & 1) << (7 - (_n & 7)));
            }
        }
        public byte[] ToArray() => [.. _b];
    }

    [Theory]
    [InlineData(8, 1)]
    [InlineData(8, 2)]
    [InlineData(12, 2)]
    [InlineData(16, 1)]
    [InlineData(16, 2)]
    public void Apac(int bits, int channels)
    {
        var r = new Random(3);
        var o = new Bits();
        int[] width = [bits, bits], length = [8, 8];
        for (int i = 0; i < 1500; i++)
            for (int c = 0; c < channels; c++)
            {
                int k = r.Next(8);
                if (k == 1)
                {
                    o.Put(3, 7);
                    o.Put(4, length[c] = r.Next(1, 16));
                    k = r.Next(2, 6);
                }
                if (k == 2 && width[c] > 2) { o.Put(3, 4); width[c]--; }
                else if (k == 3 && width[c] < 16) { o.Put(3, 5); width[c]++; }
                else if (k == 4) { o.Put(3, 6); o.Put(5, width[c] = r.Next(2, 17)); }
                else o.Put(1, 0);
                for (int j = 0; j < length[c]; j++) o.Put(width[c], r.Next(1 << width[c]));
            }
        byte[] f = [.. U16(1), .. U16(channels), .. U32(22050), .. U16(0), .. U16(bits)];
        Same([.. "APAC"u8, .. U32(0), .. "PROFNAD "u8, .. U32(4), .. U32(0), .. "PFMT"u8, .. U32(f.Length), .. f, .. "PAD "u8, .. U32(0), .. o.ToArray()]);
    }

    [Theory]
    [InlineData(0x215, 7200, 12)]
    [InlineData(0x215, 7200, 16)]
    [InlineData(0x215, 8640, 16)]
    [InlineData(0x216, 8640, 12)]
    public void DvAudio(int tag, int align, int bits) => Same(Wav(tag, 2, 48000, align, bits, Random(align * 6)));

    /// <summary>ADTS frames, plain and in the scrambled form (marked by the "original" bit).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ftr(bool scrambled)
    {
        byte[] d = File.ReadAllBytes(Media("crafted-ftr.aac", "-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)+0.1*random(0)|0.28*sin(2*PI*300*t):s=48000:d=1 -c:a aac -f adts"));
        for (int i = 0, n; scrambled && i < d.Length; i += n)
        {
            n = (d[i + 3] & 3) << 11 | d[i + 4] << 3 | d[i + 5] >> 5;
            if (n <= 12) continue;
            d[i + 3] |= 0x20;
            foreach (int k in (int[])[9, 11, 12]) d[i + k] ^= 255;
            (d[i + 8], d[i + 10]) = ((byte)~d[i + 10], (byte)~d[i + 8]);
        }
        With(Wav(0x180, 2, 48000, 1, 16, d), static p =>
        {
            AssertSame(p, "-c copy -f framecrc");
            var (max, snr) = CompareFloat(p);
            Assert.True(max <= 1.0 / 16384 && snr >= 90, $"max {max}, snr {snr}");
        });
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Ace(int codec) => With([.. "AAC "u8, .. new byte[0x3c], .. Be32(0x44), .. "ASC "u8, .. new byte[0xec], .. Be32(codec), .. Be32(2), .. Be32(30000), .. Be32(44100), .. new byte[16], .. Random(30000)],
        static p => AssertSame(p, "-c copy -f framecrc"));

    [Theory]
    [InlineData(18)]
    [InlineData(20)]
    public void Lc3(int header)
    {
        byte[] f = [0x1c, 0xcc, .. U16(header), .. U16(480), .. U16(960), .. U16(2), .. U16(1000), .. U16(0), .. U32(48000), .. new byte[header - 18]];
        for (int i = 0; i < 100; i++) f = [.. f, .. U16(240), .. Random(240, i)];
        With(f, static p =>
        {
            AssertSame(p, "-c copy -f framecrc");
            Assert.Equal(Ref(p, "-c copy -f lc3"), Net(p, "-c copy -f lc3"));
        });
    }

    [Theory]
    [InlineData("3200")]
    [InlineData("1300")]
    [InlineData("700C")]
    public void Codec2(string mode) => With(Random(2800), p =>
    {
        string input = "-f codec2raw -mode " + mode;
        AssertSame(p, "-c copy -f framecrc", input);
        byte[] c = Ref(p, "-c copy -f codec2", input);
        Assert.Equal(c, Net(p, "-c copy -f codec2", input));
        With(c, static q => AssertSame(q, "-c copy -f framecrc"));
    });

    [Theory]
    [InlineData("pcm_bluray", "mpegts", 1, "s16")]
    [InlineData("pcm_bluray", "mpegts", 2, "s32")]
    [InlineData("pcm_bluray", "mpegts", 6, "s32")]
    [InlineData("pcm_dvd", "vob", 1, "s32")]
    [InlineData("pcm_dvd", "vob", 2, "s16")]
    [InlineData("pcm_dvd", "vob", 6, "s32")]
    public void DiscPcm(string codec, string format, int channels, string sample) =>
        Same(File.ReadAllBytes(Media($"crafted2-{codec}-{channels}-{sample}.{format}",
            $"-f lavfi -i aevalsrc=exprs=0.3*sin(2*PI*440*t)+0.1*random(0)|0.28*sin(2*PI*300*t):s=48000:d=0.5 -ac {channels} -c:a {codec} -sample_fmt {sample} {(format == "mpegts" ? "-mpegts_m2ts_mode 1 " : "")}-f {format}")), format == "mpegts" ? "-f mpegts" : "");
}
