using System.Buffers.Binary;
using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>USAC (xHE-AAC) decoding of the conformance streams in FATE.</summary>
public class AacUsacTests
{
    [Theory]
    [InlineData("aac/usac/Fd_1_c1_0x03.mp4")]
    [InlineData("aac/usac/Fd_1_c1_0x04.mp4")]
    [InlineData("aac/usac/Fd_2_c1_0x03.mp4")]
    [InlineData("aac/usac/Fd_2_c1_0x05.mp4")]
    [InlineData("aac/usac/Fd_2_c1_Tns_0x04.mp4")]
    [InlineData("aac/usac/Ext_2_c1_Ln_0x03.mp4")]
    [InlineData("aac/usac/xhe_target_level.m4a")]
    [InlineData("aac/Fd_2_c1_Ms_0x01.mp4")]
    [InlineData("aac/Fd_2_c1_Ms_0x04.mp4")]
    public void Conformance(string sample)
    {
        string path = Fate(sample);
        AssertSame(path, "-c copy -f framecrc");
        var (max, snr) = CompareFloat(path, "-map 0:a:0");
        Assert.True(snr >= 90 && max <= 1.0 / (1 << 14), $"{path}: snr {snr:F1} dB, max {max:g3}");
    }

    [Fact]
    public void Corrupted()
    {
        AudioFuzz.Run(Fate("aac/usac/Fd_1_c1_0x03.mp4"));
        AudioFuzz.Run(Fate("aac/usac/Fd_2_c1_Tns_0x04.mp4"));
        AudioFuzz.Run(Fate("aac/usac/xhe_target_level.m4a"));
    }

    [Theory]
    [InlineData("-target_level -16")]
    [InlineData("-target_level -31")]
    public void TargetLevel(string option)
    {
        var (max, snr) = CompareFloat(Fate("aac/usac/xhe_target_level.m4a"), inArgs: option);
        Assert.True(snr >= 90 && max <= 1.0 / (1 << 14), $"{option}: snr {snr:F1} dB, max {max:g3}");
    }

    /// <summary>
    /// No sample in FATE has SBR or complex prediction, therefore frames of random bits: the decoders must reject the same frames.
    /// Random filters are often unstable, so that a frame also passes if the C code itself (scalar vs. SIMD) differs as much.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void RandomFrames(int channels, bool sbr)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".mp4");
        try
        {
            int compared = 0;
            for (int seed = 1; seed <= 3; seed++)
            {
                File.WriteAllBytes(path, RandomMp4(new Random(seed), channels, sbr, 120, 500));
                const string In = "-max_error_rate 1";
                Assert.Equal(Times(Ref(path, "-c:a pcm_f32le -f framecrc", In)), Times(Net(path, "-c:a pcm_f32le -f framecrc", In)));
                byte[] c = Ref(path, "-c:a pcm_f32le -f f32le", In), scalar = Ref(path, "-c:a pcm_f32le -f f32le", In + " -cpuflags 0"), net = Net(path, "-c:a pcm_f32le -f f32le", In);
                Assert.Equal(c.Length, net.Length);
                int size = 4 * channels * (sbr ? 2048 : 1024);
                for (int at = 0; at < c.Length; at += size)
                {
                    double signal = 0, error = 0, own = 0;
                    for (int i = at; i < at + size; i += 4)
                    {
                        double x = BinaryPrimitives.ReadSingleLittleEndian(c.AsSpan(i)), y = BinaryPrimitives.ReadSingleLittleEndian(net.AsSpan(i)), z = BinaryPrimitives.ReadSingleLittleEndian(scalar.AsSpan(i));
                        Assert.Equal(double.IsFinite(x), double.IsFinite(y));
                        if (!double.IsFinite(x) || !double.IsFinite(z)) continue;
                        signal += x * x;
                        error += (x - y) * (x - y);
                        own += (x - z) * (x - z);
                    }
                    if (signal < 1e-6 * size) continue; // nearly silent
                    compared++;
                    Assert.True(error <= Math.Max(signal * 1e-9, own * 100), $"seed {seed} frame {at / size}: {10 * Math.Log10(signal / error):F1} dB, C {10 * Math.Log10(signal / own):F1} dB");
                }
            }
            Assert.True(compared > 5, $"only {compared} frames");
        }
        finally { File.Delete(path); }

        static string Times(byte[] crc) => string.Join('\n', Encoding.Latin1.GetString(crc).Split('\n').Where(l => !l.StartsWith('#') && l != "").Select(l => string.Join(',', l.Split(',')[1..5])));
    }

    /// <summary>A minimal MP4 file with random USAC frames that start like a valid one.</summary>
    private static byte[] RandomMp4(Random random, int channels, bool sbr, int frames, int size)
    {
        var bits = new StringBuilder();
        void Put(int n, int v) => bits.Append(Convert.ToString(v, 2).PadLeft(n, '0'));
        Put(5, 31); Put(6, 10); Put(4, 3); Put(4, channels);                      // AudioSpecificConfig: USAC, 48 kHz
        Put(5, 3); Put(3, sbr ? 3 : 1); Put(5, channels); Put(4, 0);              // UsacConfig with one element
        Put(2, channels - 1); Put(1, 0); Put(1, 1);                               // SCE or CPE with noise filling
        if (sbr)
        {
            Put(3, 0); Put(4, random.Next(3, 10)); Put(4, random.Next(3, 10)); Put(2, 0); // default header
            if (channels == 2) Put(2, 0);
        }
        Put(1, 0);
        while (bits.Length % 8 != 0) bits.Append('0');
        var asc = new byte[bits.Length / 8];
        for (int i = 0; i < asc.Length; i++) asc[i] = Convert.ToByte(bits.ToString(i * 8, 8), 2);

        var data = new byte[frames * size];
        random.NextBytes(data);
        for (int i = 0; i < frames; i++) // independent every eighth frame; core_mode 0
            data[i * size] = (byte)(data[i * size] & (channels == 2 ? 0x9f : 0xbf) | (i % 8 == 0 ? 0x80 : 0));

        int duration = sbr ? 2048 : 1024;
        byte[] matrix = Ints(65536, 0, 0, 0, 65536, 0, 0, 0, 1 << 30);
        byte[] config = Descriptor(4, [0x40, 0x15, .. new byte[11], .. Descriptor(5, asc)]);
        byte[] esds = Box("esds", new byte[4], Descriptor(3, [0, 1, 0, .. config, .. Descriptor(6, [2])]));
        byte[] entry = Box("mp4a", Ints(0, 1, 0, 0, channels << 16 | 16, 0, 48000 << 16), esds);
        byte[] type = Box("ftyp", "isom\0\0\u0002\0isommp42"u8.ToArray());
        int offset = type.Length + Movie(0).Length + 8;
        return [.. type, .. Movie(offset), .. Box("mdat", data)];

        byte[] Movie(int at) => Box("moov", Box("mvhd", Ints(0, 0, 0, 48000, frames * duration, 65536, 0x1000000, 0, 0), matrix, new byte[24], Ints(2)),
            Box("trak", Box("tkhd", Ints(3, 0, 0, 1, 0, frames * duration, 0, 0, 0, 0x1000000), matrix, new byte[8]),
                Box("mdia", Box("mdhd", Ints(0, 0, 0, 48000, frames * duration, 0x55c40000)), Box("hdlr", new byte[8], "soun"u8.ToArray(), new byte[13]),
                    Box("minf", Box("smhd", new byte[8]), Box("dinf", Box("dref", Ints(0, 1), Box("url ", Ints(1)))),
                        Box("stbl", Box("stsd", Ints(0, 1), entry), Box("stts", Ints(0, 1, frames, duration)), Box("stsc", Ints(0, 1, 1, frames, 1)),
                            Box("stsz", Ints(0, size, frames)), Box("stco", Ints(0, 1, at)))))));
        static byte[] Descriptor(byte tag, byte[] body) => [tag, (byte)body.Length, .. body];
        static byte[] Box(string name, params byte[][] parts) => [.. Ints(8 + parts.Sum(static p => p.Length)), .. Encoding.ASCII.GetBytes(name), .. parts.SelectMany(static p => p)];
        static byte[] Ints(params int[] values)
        {
            var b = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(i * 4), values[i]);
            return b;
        }
    }
}
