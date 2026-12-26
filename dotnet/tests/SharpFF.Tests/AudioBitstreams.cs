using System.Buffers.Binary;
using System.Text;

namespace SharpFF.Tests;

/// <summary>Files of random bits in the containers of codecs that have neither samples nor an encoder. Both decoders get the same garbage.</summary>
internal static class AudioBitstreams
{
    private static readonly string s_dir = Directory.CreateDirectory(Path.Combine(Reference.DotnetDir, "artifacts/test-media/random-audio")).FullName;

    private sealed class Writer : MemoryStream
    {
        public Writer Tag(string s) { Write(Encoding.Latin1.GetBytes(s)); return this; }
        public Writer U8(params byte[] v) { Write(v); return this; }
        public Writer Le16(int v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, (short)v); Write(b); return this; }
        public Writer Le32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); Write(b); return this; }
        public Writer Be16(int v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, (short)v); Write(b); return this; }
        public Writer Be32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); Write(b); return this; }
    }

    private static string Save(string name, byte[] data)
    {
        string path = Path.Combine(s_dir, name), tmp = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId;
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, true);
        return path;
    }

    private static byte[] Random(Random r, int n)
    {
        var b = new byte[n];
        r.NextBytes(b);
        return b;
    }

    public static byte[] Wav(int tag, int channels, int rate, int align, int bits, byte[] extra, byte[] data, int bytesPerSecond = 8000)
    {
        var w = new Writer();
        w.Tag("RIFF").Le32(4 + 8 + 18 + extra.Length + 8 + data.Length).Tag("WAVEfmt ").Le32(18 + extra.Length)
         .Le16(tag).Le16(channels).Le32(rate).Le32(bytesPerSecond).Le16(align).Le16(bits).Le16(extra.Length).U8(extra).Tag("data").Le32(data.Length).U8(data);
        return w.ToArray();
    }

    /// <summary>MetaSound; the tag selects one of the modes.</summary>
    public static string MetaSound(string tag, int kbps, int channels, int rate)
    {
        int align = tag[3] switch { 'q' or 's' or 'v' or 'w' => 350, 'y' or 'z' => 1000, _ => 150 };
        var d = Random(new(tag[3]), align * 60);
        for (int i = 0; i < d.Length; i += align) d[i] &= 0x77; // the window type
        var extra = new byte[24];
        Encoding.Latin1.GetBytes(tag).CopyTo(extra, 12);
        return Save($"meta_{tag}.wav", Wav(0x75, channels, rate, align, 0, extra, d, kbps * 125));
    }

    public static string Iac(int channels)
    {
        var d = Random(new(channels), 64 * channels * 200);
        for (int i = 1; i < d.Length; i += 64) d[i] &= 0xf3;
        return Save($"iac_{channels}.wav", Wav(0x402, channels, 22050, 64 * channels, 0, new byte[2], d));
    }

    public static string Siren() => Save("siren.wav", Wav(0x28e, 1, 16000, 40, 0, [0x40, 1], Random(new(1), 40 * 200)));

    /// <summary>EVRC frames. The C decoder reads before its excitation buffer for some random delays, which has no defined result: the seed has to avoid that.</summary>
    public static string Evrc(int seed)
    {
        var r = new Random(seed);
        var d = new MemoryStream();
        for (int i = 0; i < 100; i++)
        {
            byte mode = (byte)((ReadOnlySpan<byte>)[1, 3, 4, 4, 4, 4])[r.Next(6)];
            d.WriteByte(mode);
            d.Write(Random(r, mode switch { 1 => 2, 3 => 10, _ => 22 }));
        }
        var w = new Writer();
        w.Tag("RIFF").Le32(0).Tag("QLCMfmt ").Le32(150).U8(1, 0, 0x8d, 0xd4, 0x89, 0xe6, 0x76, 0x90, 0xb5, 0x46, 0x91, 0xef, 0x73, 0x6a, 0x51, 0, 0xce, 0xb4, 0, 0).Tag("EVRC").U8(new byte[76]);
        w.Le16(9600).Le16(0).Le16(160).Le16(8000).Le16(16).Le32(4).U8(0x16, 4, 0x0a, 3, 2, 1, 0, 0).U8(new byte[28]);
        w.Tag("vrat").Le32(8).Le32(1).Le32(100).Tag("data").Le32((int)d.Length).U8(d.ToArray());
        return Save($"evrc{seed}.qcp", w.ToArray());
    }

    public static string Hca(string name, int channels, int block, int version, byte total, byte basis, byte stereo, byte hfr, int ath)
    {
        var h = new Writer();
        h.Tag("fmt\0").U8((byte)channels, 0, 44100 >> 8, 44100 & 255).Be32(60).Be32(0).Tag("comp").Be16(block).U8(1, 15, 1, 0, total, basis, stereo, hfr, 0, 0);
        if (ath >= 0) h.Tag("ath\0").Be16(ath);
        h.Tag("pad\0").U8(new byte[10]);
        var w = new Writer();
        w.Tag("HCA\0").Be16(version).Be16((int)(8 + h.Length)).U8(h.ToArray());
        var r = new Random(block);
        for (int i = 0; i < 60; i++) w.U8(255, 255).U8(Random(r, block - 2));
        return Save(name, w.ToArray());
    }

    public static string Bonk(string name, byte lossless, byte midSide, byte channels, int taps, byte down, int samples)
    {
        var w = new Writer();
        w.Tag("\0BONK\0").Le32(100000).Le32(44100).U8(channels, lossless, midSide).Le16(taps).U8(down).Le16(samples).U8(Random(new(taps), 60000));
        return Save(name, w.ToArray());
    }

    public static string WavArc(string type, int bits)
    {
        var body = Random(new(type[0]), 30000);
        var w = new Writer();
        w.Tag("\u0005a.wav\0" + type).Le32(0).Le32(body.Length).Le32(0).Le32(0).Tag("RIFF").Le32(36 + 100000).Tag("WAVEfmt ").Le32(16);
        w.Le16(1).Le16(2).Le32(22050).Le32(22050 * bits / 4).Le16(bits / 4).Le16(bits).Tag("data").Le32(100000).U8(body);
        return Save($"{type}_{bits}.wa", w.ToArray());
    }

    public static string G728() => Save("a.g728", Random(new(7), 4000));

    public static string Gsm()
    {
        var r = new Random(3);
        var d = Random(r, 33 * 300);
        for (int i = 0; i < d.Length; i += 33) d[i] = (byte)(0xd0 | d[i] & 15);
        return Save("a.gsm", d);
    }

    /// <summary>AHX: the frames of a 22050 Hz, 160 kbit/s mono MP2 file, without the zeros at their ends, behind a CRI header.</summary>
    public static string Ahx(string mp2)
    {
        var d = File.ReadAllBytes(mp2);
        var w = new Writer();
        w.Be16(0x8000).Be16(0x20).U8(0x10, 0, 0, 1).Be32(22050).Be32(66150).U8(new byte[14]).Tag("(c)CRI");
        for (int i = 0; i + 1044 <= d.Length; i += 1044 + (d[i + 2] >> 1 & 1))
            w.U8(d[0], d[1], (byte)(d[2] & ~2), d[3]).U8(d.AsSpan(i + 4, 1040).TrimEnd((byte)0).ToArray());
        return Save("a.ahx", w.U8(0, 1).ToArray());
    }

    /// <summary>MP3onMP4 of a channel configuration from CBR files without a bit reservoir.</summary>
    public static string Mp3On4(string stereo, string mono, int config, string name, bool keepHeader = false)
    {
        List<byte[]> f2 = Frames(stereo), f1 = Frames(mono);
        string layout = ((string[])["", "1", "2", "12", "121", "122", "1221", "12221"])[config];
        var packets = new List<byte[]>();
        for (int i = 0; i < Math.Min(f2.Count, f1.Count); i++)
        {
            var p = new Writer();
            foreach (char c in layout)
            {
                var f = (c == '1' ? f1 : f2)[i];
                if (keepHeader) p.U8(f); // as in ADUs of their own
                else p.Be16(f.Length << 4 | f[1] & 15).U8(f[2..]);
            }
            packets.Add(p.ToArray());
        }
        int n = packets.Count, duration = n * 1152;
        byte[] config4 = [31 << 3, (byte)((34 - 32) << 5 | 4 << 1 | config >> 3), (byte)((config & 7) << 5), 0, 0, 0];
        byte[] es = Desc(3, [0, 1, 0, .. Desc(4, [0x40, 0x15, .. new byte[11], .. Desc(5, config4)]), .. Desc(6, [2])]);
        byte[] ftyp = Box("ftyp", Encoding.Latin1.GetBytes("isom\0\0\x02\0isommp42"));
        int offset = ftyp.Length + Moov(0).Length + 8;
        return Save(name, [.. ftyp, .. Moov(offset), .. Box("mdat", [.. packets.SelectMany(static p => p)])]);

        byte[] Moov(int off)
        {
            byte[] matrix = Ints(65536, 0, 0, 0, 65536, 0, 0, 0, 0x40000000);
            byte[] entry = Box("mp4a", [0, 0, 0, 0, 0, 0, 0, 1, .. new byte[8], 0, 2, 0, 16, 0, 0, 0, 0, .. Ints(44100 << 16), .. Box("esds", [0, 0, 0, 0, .. es])]);
            byte[] stbl = Box("stbl", [.. Full("stsd", [.. Ints(1), .. entry]), .. Full("stts", Ints(1, n, 1152)), .. Full("stsc", Ints(1, 1, n, 1)),
                .. Full("stsz", [.. Ints(0, n), .. Ints([.. packets.Select(static p => p.Length)])]), .. Full("stco", Ints(1, off))]);
            byte[] mdia = Box("mdia", [.. Full("mdhd", [.. Ints(0, 0, 44100, duration), 0x55, 0xc4, 0, 0]), .. Full("hdlr", [0, 0, 0, 0, .. "soun"u8, .. new byte[13]]),
                .. Box("minf", [.. Full("smhd", new byte[4]), .. stbl])]);
            byte[] tkhd = Box("tkhd", [0, 0, 0, 7, .. Ints(0, 0, 1, 0, duration), .. new byte[16], .. matrix, .. new byte[8]]);
            return Box("moov", [.. Full("mvhd", [.. Ints(0, 0, 44100, duration), 0, 1, 0, 0, 1, 0, .. new byte[10], .. matrix, .. new byte[24], .. Ints(2)]), .. Box("trak", [.. tkhd, .. mdia])]);
        }

        static byte[] Desc(byte tag, byte[] b) => [tag, (byte)b.Length, .. b];
        static byte[] Box(string type, byte[] b) => [.. Ints(8 + b.Length), .. Encoding.Latin1.GetBytes(type), .. b];
        static byte[] Full(string type, byte[] b) => Box(type, [0, 0, 0, 0, .. b]);
        static byte[] Ints(params int[] v) { var w = new Writer(); foreach (int i in v) w.Be32(i); return w.ToArray(); }

        static List<byte[]> Frames(string path)
        {
            var d = File.ReadAllBytes(path);
            var r = new List<byte[]>();
            for (int i = 0; i < d.Length - 4 && d[i] == 255;)
            {
                int kbps = ((ReadOnlySpan<int>)[0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0])[d[i + 2] >> 4], size = 144000 * kbps / 44100 + (d[i + 2] >> 1 & 1);
                if (i + size > d.Length) break;
                r.Add(d[i..(i + size)]);
                i += size;
            }
            return r;
        }
    }
}
