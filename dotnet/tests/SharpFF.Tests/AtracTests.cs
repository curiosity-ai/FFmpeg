using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.MiscAudio;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>ATRAC codecs and their containers. For ATRAC9, the Advanced Lossless variants, MSF and encrypted OMA there are no samples, so the
/// streams are made here and the reference tool decides what they mean.</summary>
public class AtracTests
{
    public static TheoryData<string> Samples => [
        "atrac1/chirp_tone_10-16000.aea", "atrac1/test_tones_small.aea", "aea/chirp.aea", "atrac3/mc_sich_at3_066_small.wav",
        "atrac3/mc_sich_at3_105_small.wav", "atrac3/mc_sich_at3_132_small.wav", "atrac3p/at3p_sample1.oma", "atrac3p/sonateno14op27-2-cut.aa3",
        "oma/01-Untitled-partial.oma"];

    [Theory]
    [MemberData(nameof(Samples))]
    public void Decode(string path) => VorbisTests.Same(Reference.Fate(path));

    [Theory]
    [MemberData(nameof(Samples))]
    public void Remux(string path)
    {
        string f = Reference.Fate(path), fmt = path.EndsWith(".aea") ? "aea" : "oma";
        AssertSame(f, "-c copy -f framecrc");
        AssertSame(f, "-c copy -f framecrc", "-ss 2.3");
        AssertSame(f, $"-c copy -metadata title=Tëst -metadata date=2020-03-04 -metadata comment=plain -metadata foo=bár -f {fmt}");
        AssertSame(f, $"-c copy -metadata date=1999 -metadata track=3/4 -f {fmt}");
    }

    [Fact]
    public void Damaged()
    {
        foreach (string f in (string[])["atrac1/test_tones_small.aea", "atrac3/mc_sich_at3_066_small.wav", "atrac3p/at3p_sample1.oma", "atrac3p/sonateno14op27-2-cut.aa3"])
            AudioFuzz.Run(Reference.Fate(f), 8);
        AudioFuzz.Run(Atrac9(2, 2, 5, 60), 8);
    }

    // ---- Synthetic files ----

    private static string Write(string name, Action<BinaryWriter> write)
    {
        string dir = Path.Combine(DotnetDir, "artifacts/media");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name), tmp = $"{path}.{Environment.ProcessId}.tmp";
        using (var w = new BinaryWriter(File.Create(tmp))) write(w);
        File.Move(tmp, path, true);
        return path;
    }

    private static byte[] Be32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    private static byte[] OmaHeader(int codec, uint parameters, short eid = -1)
    {
        var h = new byte[96];
        "EA3"u8.CopyTo(h);
        h[5] = 96;
        BinaryPrimitives.WriteInt16BigEndian(h.AsSpan(6), eid);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(32), (uint)codec << 24 | parameters);
        return h;
    }

    private static string Lossless(string sample, int codec) => Write($"atrac-al{codec}.oma", w =>
    {
        byte[] raw = Ref(Reference.Fate(sample), "-map 0:a:0 -c copy -f data");
        string line = System.Text.Encoding.ASCII.GetString(Ref(Reference.Fate(sample), "-c copy -frames:a 1 -f framecrc")).Split('\n').First(static l => l.StartsWith("0,"));
        int size = int.Parse(line.Split(',')[4]);
        w.Write(OmaHeader(codec, 0));
        for (int i = 0, n = 0; i + size <= raw.Length; i += size, n++)
        {
            w.Write("BLK\0"u8);
            w.Write([(byte)(size >> 8), (byte)size, 0, 0]);
            w.Write(Be32((uint)n));
            w.Write(new byte[12]);
            w.Write(raw, i, size);
        }
        w.Write(new byte[3]);
    });

    [Fact]
    public void AdvancedLossless()
    {
        foreach (string f in (string[])[Lossless("atrac3/mc_sich_at3_132_small.wav", 34), Lossless("atrac3p/sonateno14op27-2-cut.aa3", 33)])
        {
            VorbisTests.Same(f);
            AssertSame(f, "-c copy -f framecrc");
        }
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(4, 2)]
    [InlineData(6, 2)]
    public void Msf(int codec, int channels)
    {
        byte[] raw = Ref(Reference.Fate($"atrac3/mc_sich_at3_{(codec == 4 ? "066" : "132")}_small.wav"), "-map 0:a:0 -c copy -f data");
        string f = Write($"msf{codec}.msf", w =>
        {
            w.Write("MSF"u8);
            w.Write((byte)0x30);
            foreach (uint v in (uint[])[(uint)codec, (uint)channels, (uint)raw.Length, 44100, 0, 0, 0]) w.Write(Be32(v));
            w.Write(new byte[32]);
            w.Write(raw);
        });
        AssertSame(f, "-c copy -f framecrc");
        if (codec >= 4) VorbisTests.Same(f);
    }

    /// <summary>The key schedule and the data are encrypted with the port's DES; the reference has to find the same key and packets.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Encrypted(bool custom, bool ring)
    {
        ulong[] leaf = [0x354d60a60b8c79f1, 0x584e1cde00b07aee];
        var key = new byte[24];
        if (custom) new Random(5).NextBytes(key);
        else for (int i = 0; i < 2; i++) BinaryPrimitives.WriteUInt64LittleEndian(key.AsSpan(8 * i), leaf[i]);
        key.AsSpan(0, 8).CopyTo(key.AsSpan(16));
        const int K = 32 + 44 + 8 + 48, I = 24;
        string f = Write($"oma-crypt{custom}{ring}.oma", w =>
        {
            var rnd = new Random(7);
            var g = new byte[16 + K + I + 8 + 5];
            rnd.NextBytes(g);
            BinaryPrimitives.WriteUInt16BigEndian(g.AsSpan(2), K - 128);
            BinaryPrimitives.WriteUInt16BigEndian(g.AsSpan(4), 128);
            BinaryPrimitives.WriteUInt16BigEndian(g.AsSpan(6), I);
            "KEYRING     "u8.CopyTo(g.AsSpan(16));
            var r = key;
            if (ring)
            {
                r = new byte[24];
                rnd.NextBytes(r);
                r.AsSpan(0, 8).CopyTo(r.AsSpan(16));
                int pos = 16 + K - 128;
                BinaryPrimitives.WriteUInt32BigEndian(g.AsSpan(pos + 32), 8);
                BinaryPrimitives.WriteUInt32BigEndian(g.AsSpan(pos + 36), 3 << 4);
                new Des(key).Crypt(g.AsSpan(pos + 52 + 16), r, 2, null, false);
            }
            byte[] m = new byte[8], s = new byte[8], e = new byte[8], iv = new byte[8];
            new Des(r).Crypt(m, g.AsSpan(48, 8), 1, null, true);
            new Des(m).Crypt(s, default, 1, null, false);
            new Des(s).Mac(g.AsSpan(16 + K + I), g.AsSpan(16 + K), I / 8);
            new Des(m).Crypt(e, g.AsSpan(16 + 40, 8), 1, null, false);
            byte[] body = [0, .. "binary\0\0OMG_LSI\0"u8, .. g], tag = [.. "GEOB"u8, .. Be32((uint)body.Length), 0, 0, .. body];
            w.Write("ea3"u8);
            w.Write([3, 0, 0, 0, 0, (byte)(tag.Length >> 7), (byte)(tag.Length & 127)]);
            w.Write(tag);
            var h = OmaHeader(0, 1 << 13 | 0x30, 1);
            rnd.NextBytes(h.AsSpan(0x58, 8));
            w.Write(h);
            h.AsSpan(0x58, 8).CopyTo(iv);
            byte[] raw = Ref(Reference.Fate("atrac3/mc_sich_at3_132_small.wav"), "-map 0:a:0 -c copy -f data"), enc = new byte[raw.Length & ~7];
            new Des(e).Crypt(enc, raw, enc.Length / 8, iv, false);
            w.Write(enc);
        });
        string opt = custom ? "-cryptokey " + Convert.ToHexString(key[..16]) : "";
        AssertSame(f, "-c copy -f framecrc", opt);
        AssertSame(f, "-c copy -f framecrc", opt + " -ss 1");
    }

    /// <summary>One coded block: a valid header, then random bits for everything whose position depends on Huffman codes.</summary>
    private static byte[] Atrac9Block(Random rnd, char type, int rate, bool reuse, bool single)
    {
        ReadOnlySpan<byte> units = [0, 4, 8, 10, 12, 13, 14, 15, 16, 18, 20, 21, 22, 23, 24, 25, 26, 28, 30], maxBands = [8, 8, 12, 12, 12, 18, 18, 18, 8, 8, 12, 12, 12, 16, 16, 16];
        var b = new byte[400];
        rnd.NextBytes(b);
        var tail = b.ToArray();
        var w = new BitWriter(b);
        w.WriteBit(reuse);
        w.WriteBit(reuse);
        if (type != 'L')
        {
            int min = rate > 7 ? 1 : 3, max = Math.Min((int)maxBands[rate], min + 15), bands = rnd.Next(min, max + 1), n = units[bands];
            bool ext = !reuse && n is >= 13 and <= 20 && rnd.Next(3) != 0;
            if (!reuse)
            {
                w.Write(4, (uint)(bands - min));
                if (type == 'P') w.Write(4, (uint)rnd.Next(bands - min + 1));
                w.WriteBit(ext);
                if (ext) w.Write(4, (uint)rnd.Next(bands - min, max - min + 1));
            }
            int mode = rnd.Next(4), from = rnd.Next(31);
            w.Write(2, (uint)mode);
            if (mode != 0) w.Write(10, (uint)(from << 5 | rnd.Next(32)));
            else
            {
                w.Write(12, (uint)(from << 6 | rnd.Next(from, 31)));
                w.Write(10, (uint)rnd.Next(1024));
            }
            w.Write(4, (uint)rnd.Next(Math.Min(n + 1, 16)));
            if (type == 'P')
            {
                w.Write(1, (uint)rnd.Next(2));
                w.WriteBit(false);
            }
            if (!reuse)
            {
                if (ext) w.Write(type == 'P' ? 2 : 1, (uint)rnd.Next(2));
                w.WriteBit(false);
                if (rnd.Next(3) == 0)
                {
                    w.Write(2, 1); // plain scale factors, in half of the cases with an offset
                    int len = rnd.Next(2, 6);
                    w.Write(2, (uint)(len - 2));
                    if (len < 5) w.Write(5, (uint)rnd.Next(33 - (1 << len)));
                }
                else if (!single) w.Write(2, 0); // mode 2 depends on the previous block
            }
        }
        int pos = w.Position;
        while (pos < b.Length * 8 && (pos & 31) != 0)
        {
            w.Write(1, (uint)(tail[pos >> 3] >> (7 - (pos & 7)) & 1));
            pos++;
        }
        w.Flush();
        return b;
    }

    /// <summary>Valid blocks of one type, cut to their length; the port finds the length, the comparison with C proves it right.</summary>
    private static List<byte[]> Atrac9Blocks(Random rnd, char type, int rate, int count, bool single)
    {
        var list = new List<byte[]>();
        if (type == 'L')
        {
            for (int i = 0; i < count; i++) list.Add(Atrac9Block(rnd, 'L', rate, (i & 1) != 0, single)[..((12 + 4 * ((i & 1) != 0 ? 9 : 5) + 7) / 8)]);
            return list;
        }
        var par = new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Atrac9, BlockAlign = 400, SampleRate = 48000, ExtraData = Atrac9Extra(type == 'S' ? 0 : 2, 0, rate, 400) };
        using var dec = (SharpFF.Codec.Atrac.Atrac9Decoder)CodecRegistry.CreateDecoder(par);
        using var frame = new Frame();
        for (int tries = 0; list.Count < count && tries < 200000; tries++)
        {
            var b = Atrac9Block(rnd, type, rate, false, single);
            using var pkt = new Packet();
            pkt.Alloc(b.Length);
            b.CopyTo(pkt.Data);
            try { dec.Send(pkt); } catch (SharpFFException) { continue; }
            while (dec.TryReceive(frame)) { }
            if (dec.BytesRead < 400) list.Add(b[..dec.BytesRead]);
        }
        Assert.Equal(count, list.Count);
        return list;
    }

    private static readonly int[] s_rates = [11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 44100, 48000, 64000, 88200, 96000, 128000, 176400, 192000];
    private static readonly int[] s_sizes = [64, 64, 128, 128, 128, 256, 256, 256, 64, 64, 128, 128, 128, 256, 256, 256];

    private static byte[] Atrac9Extra(int config, int super, int rate, int size) =>
        [1, 0, 0, 0, .. Be32(0xFEu << 24 | (uint)rate << 20 | (uint)config << 17 | (uint)(size - 1) << 5 | (uint)super << 3), 0, 0, 0, 0];

    private static string Atrac9(int config, int super, int rate, int packets)
    {
        string types = ((string[])["S", "SS", "P", "PSLP", "PSLPP", "PP"])[config];
        var rnd = new Random(config * 100 + super * 10 + rate);
        var blocks = types.Distinct().ToDictionary(static t => t, t => Atrac9Blocks(rnd, t, rate, 150, types.Length == 1));
        int size = types.Sum(t => blocks[t].Max(static b => b.Length)), align = size << super, bytes = align * packets;
        return Write($"at9-{config}-{super}-{rate}.wav", w =>
        {
            w.Write("RIFF"u8);
            w.Write(4 + 8 + 52 + 8 + bytes);
            w.Write("WAVEfmt "u8);
            w.Write(52);
            w.Write((ushort)0xFFFE);
            w.Write((ushort)types.Sum(static t => t == 'P' ? 2 : 1));
            w.Write(s_rates[rate]);
            w.Write((int)((long)size * s_rates[rate] / s_sizes[rate]));
            w.Write((ushort)align);
            w.Write((ushort)0);
            w.Write((ushort)34);
            w.Write((ushort)256);
            w.Write(0);
            w.Write([0xD2, 0x42, 0xE1, 0x47, 0xBA, 0x36, 0x8D, 0x4D, 0x88, 0xFC, 0x61, 0x65, 0x4F, 0x8C, 0x83, 0x6C]);
            w.Write(Atrac9Extra(config, super, rate, size));
            w.Write("data"u8);
            w.Write(bytes);
            for (int i = 0; i < packets; i++)
            {
                var p = new MemoryStream();
                                for (int f = 0; f < 1 << super; f++)
                    foreach (char t in types)
                        // now and then a block that reuses the parameters and depends on the previous scale factors; many of them are invalid
                        p.Write(t != 'L' && rnd.Next(40 * types.Length) == 0 ? Atrac9Block(rnd, t, rate, true, types.Length == 1)[..Math.Min(size / types.Length, 400)] : blocks[t][rnd.Next(150)]);
                p.SetLength(align);
                w.Write(p.ToArray());
            }
        });
    }

    [Theory]
    [InlineData(0, 0, 7)]
    [InlineData(1, 0, 4)]
    [InlineData(2, 0, 6)]
    [InlineData(2, 2, 7)]
    [InlineData(0, 2, 3)]
    [InlineData(5, 0, 1)]
    [InlineData(3, 0, 7)]
    [InlineData(4, 0, 6)]
    [InlineData(2, 0, 12)]
    [InlineData(0, 0, 9)]
    public void Atrac9Synthetic(int config, int super, int rate)
    {
        VorbisTests.Same(Atrac9(config, super, rate, 500));
    }
}
