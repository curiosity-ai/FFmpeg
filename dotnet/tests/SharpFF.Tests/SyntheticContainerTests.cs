using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// Containers without a public sample and without a muxer: small files built after the C demuxer, read by both tools.
/// The data are noise unless the stream has a parser or a decoder that needs more.
/// </summary>
public class SyntheticContainerTests
{
    /// <summary>Builds a file.</summary>
    private sealed class B
    {
        private readonly List<byte> _d = [];
        private readonly Random _r = new(5);
        public int Length => _d.Count;
        public B Raw(params ReadOnlySpan<byte> b) { _d.AddRange(b); return this; }
        public B S(string s) => Raw(Encoding.Latin1.GetBytes(s));
        public B Z(int n) => Raw(new byte[n]);
        /// <summary>Zeros up to a position.</summary>
        public B To(int pos) => Z(pos - _d.Count);
        public B B1(params ReadOnlySpan<int> v) { foreach (int x in v) _d.Add((byte)x); return this; }
        public B L2(params ReadOnlySpan<int> v) { foreach (int x in v) B1(x, x >> 8); return this; }
        public B M2(params ReadOnlySpan<int> v) { foreach (int x in v) B1(x >> 8, x); return this; }
        public B M3(int v) => B1(v >> 16, v >> 8, v);
        public B L3(int v) => B1(v, v >> 8, v >> 16);
        public B L4(params ReadOnlySpan<long> v) { foreach (long x in v) L2((int)x & 0xFFFF, (int)(x >> 16) & 0xFFFF); return this; }
        public B M4(params ReadOnlySpan<long> v) { foreach (long x in v) M2((int)(x >> 16) & 0xFFFF, (int)x & 0xFFFF); return this; }
        public B L8(long v) => L4(v, v >> 32);
        public B M8(long v) => M4(v >> 32, v);
        public B F4(float f) => L4(BitConverter.SingleToInt32Bits(f));
        public B Noise(int n) { var b = new byte[n]; _r.NextBytes(b); return Raw(b); }
        /// <summary>Slowly moving bytes, which predictive codecs do not saturate on.</summary>
        public B Wave(int n) { for (int i = 0; i < n; i++) B1((int)(128 + 100 * Math.Sin(i * 0.02) + _r.Next(8))); return this; }
        /// <summary>16 byte ADPCM blocks of the PSX with valid headers.</summary>
        public B Psx(int blocks)
        {
            for (int i = 0; i < blocks; i++) B1(_r.Next(5) << 4 | _r.Next(4, 13), 0).Noise(14);
            return this;
        }
        /// <summary>18 byte ADX blocks.</summary>
        public B Adx(int blocks)
        {
            for (int i = 0; i < blocks; i++) M2(_r.Next(1, 400)).Noise(16);
            return this;
        }
        public byte this[int i] { get => _d[i]; set => _d[i] = value; }
        public B Set4(int at, long v) { for (int i = 0; i < 4; i++) _d[at + i] = (byte)(v >> (8 * i)); return this; }
        public byte[] Done => [.. _d];
    }

    private static B New => new();

    /// <summary>The packets of a stream of a file.</summary>
    private static List<(byte[] Data, long Pts, bool Key)> Packets(string file, int count, int stream = 0)
    {
        using var d = FormatRegistry.Open(file);
        using var p = new Packet();
        var l = new List<(byte[], long, bool)>();
        while (l.Count < count && d.ReadFrame(p))
        {
            if (p.StreamIndex == stream) l.Add((p.Data.ToArray(), p.Pts, (p.Flags & PacketFlags.Key) != 0));
            p.Unref();
        }
        return l;
    }

    private static List<byte[]> H264 => [.. Packets(Fate("h264-conformance/AUD_MW_E.264"), 12).Select(static p => p.Data)];
    private static List<byte[]> Jpeg => [.. Packets(Media("synth-jpeg.avi", "-f lavfi -i testsrc2=s=96x64:r=25:d=0.4 -c:v mjpeg -pix_fmt yuvj420p"), 10).Select(static p => p.Data)];

    /// <summary>The header of an ADX stream, as CRI containers store it.</summary>
    private static byte[] AdxHeader(int channels, int rate, int samples) =>
        New.M2(0x8000, 0x1C).B1(3, 18, 4, channels).M4(rate, samples).M2(500).B1(4, 0).Z(6).S("(c)CRI").Done;

    /// <summary>A UTF table with one record, as USM files have it. Constants are in the unique area.</summary>
    private static byte[] Utf(params (string Name, int Type, long Value)[] items)
    {
        B strings = New.S("<NULL>\0"), unique = New, list = New;
        foreach (var (name, type, v) in items)
        {
            list.B1(type).M4(strings.Length);
            strings.S(name + "\0");
            var to = type >> 5 == 1 ? list : unique;
            _ = (type & 0x1F) switch { 0x10 or 0x11 => to.B1((int)v), 0x12 or 0x13 => to.M2((int)v), 0x14 or 0x15 => to.M4(v), _ => to.M8(v) };
        }
        int at = 24 + list.Length;
        var t = New.M4(at, at + unique.Length, 0, 0).M2(items.Length, unique.Length).M4(1).Raw(list.Done).Raw(unique.Done).Raw(strings.Done).Done;
        return New.S("@UTF").M4(t.Length).Raw(t).Z(9).Done;
    }

    private static byte[] UsmChunk(string id, int channel, int type, int time, byte[] data, int padding = 0) =>
        New.S(id).M4(24 + data.Length + padding).B1(0, 24).M2(padding).B1(channel, 0, 0, type).M4(time, 2500).Z(8).Raw(data).Z(padding).Done;

    private static byte[] Usm()
    {
        var b = New.S("CRID").M4(40).Noise(40)
            .Raw(UsmChunk("@SFV", 0, 1, 0, Utf(("width", 0x34, 96), ("height", 0x54, 64), ("total_frames", 0x33, 12), ("framerate_n", 0x35, 25000), ("framerate_d", 0x54, 1000), ("mpeg_codec", 0x31, 5))))
            .Raw(UsmChunk("@SFA", 0, 1, 0, Utf(("sampling_rate", 0x35, 22050), ("num_channels", 0x31, 2), ("total_samples", 0x57, 4096), ("audio_codec", 0x51, 2))))
            .Raw(UsmChunk("@SFA", 0, 0, 0, AdxHeader(2, 22050, 4096), 5));
        foreach (var f in H264) b.Raw(UsmChunk("@SFV", 0, 0, 4, f, 3)).Raw(UsmChunk("@SFA", 0, 0, 4, New.Adx(20).Done)).Raw(UsmChunk("@SFV", 0, 2, 4, [1, 2, 3, 4]));
        return b.S("@XYZ").M4(6).Z(6).Done;
    }

    private static byte[] Aax()
    {
        // two segments; the table refers to them by offset and size
        byte[] a = New.Raw(AdxHeader(1, 24000, 640)).Adx(20).Z(5).Done, c = New.Raw(AdxHeader(1, 24000, 320)).Adx(10).Z(3).Done;
        var strings = New.S("<NULL>\0AAX\0data\0lpflg\0").Done;
        int rows = 32 + 5 + 5 + 4, text = rows + 2 * 8, data = text + strings.Length;
        return New.S("@UTF").M4(data - 8 + a.Length + c.Length).M2(1, rows - 8).M4(text - 8, data - 8, 7).M2(2, 8).M4(2)
            .B1(0x5B).M4(11).B1(0x34).M4(16).M4(1).M4(0, a.Length, a.Length, c.Length).Raw(strings).Raw(a).Raw(c).Done;
    }

    private static byte[] Aix()
    {
        const int first = 0x800;
        var b = New.S("AIXF").M4(first - 8, 0x01000014, 0x800, 0).Z(4).M2(1).To(0x20).Z(0x10).Z(0x10).B1(2).Z(7).M4(22050).B1(1).Z(3).M4(32000).B1(2).Z(3).To(first);
        foreach (int i in (int[])[0, 1])
        {
            var h = AdxHeader(i + 1, i == 0 ? 22050 : 32000, 3200);
            b.S("AIXP").M4(h.Length + 8).Z(8).Raw(h);
        }
        for (int n = 0; n < 6; n++)
            foreach (int i in (int[])[0, 1]) b.S("AIXP").M4(8 + 18 * 8 * (i + 1)).B1(i, 2).M2(256).M4(n == 3 ? -1 : n).Adx(8 * (i + 1));
        return b.S("AIXE").M4(4).Z(4).S("AIXP").M4(4).Z(4).S("AIXP").M4(4).Z(4).S("AIXP").M4(8 + 36).B1(0, 2).M2(64).M4(9).Adx(2).Done;
    }

    private static byte[] Brp()
    {
        var b = New.S("BRPP").L4(3, 88200)
            .S("BVID").L4(0, 1000, 50000, 16, 10, 64, 48, 8)
            .S("BASF").L4(1, 1000, 11025, 24).S("ASF\0").L2(1, 1).L4(1, 24).Z(8)
            .S("MASK").L4(2, 1000, 100, 12, 10, 64, 48);
        // the header of the audio chunk precedes the first block of audio
        b.L4(1, 0, 20).L4(8, 32, 0).L2(22050, 0).L4(0xD);
        for (int i = 0; i < 8; i++) b.L4(0, i * 40, 100 + i).Noise(100 + i).L4(1, i * 40, 17 * 4).Noise(17 * 4).L4(2, i * 40, 30).Noise(30);
        return b.L4(-1, 0, 0).Done;
    }

    private static B Art(int n) { var b = New; for (int i = 0; i < n; i++) b.B1(32 + i * i % 95, 1 + i * 5 % 127); return b; }
    private static B Palette(int n) { var b = New; for (int i = 0; i < n; i++) b.B1(i * 3 & 63, i * 5 & 63, i * 7 & 63); return b; }
    private static byte[] Sauce(int size) => New.B1(0x1A).S("SAUCE00").S("A title".PadRight(35)).S("An author".PadRight(20)).S("A group".PadRight(20)).S("20200102")
        .L4(size).B1(1, 1).L2(80, 25, 0, 0).B1(0, 0).Z(22).Done;

    private static byte[] Gdv(int flags)
    {
        int rate = 11025, fps = 15, audio = rate / fps * ((flags & 2) != 0 ? 2 : 1) * ((flags & 4) != 0 ? 2 : 1) / ((flags & 8) != 0 ? 2 : 1);
        var b = New.L4(0x29111994).L2(1, 6, fps, flags, rate, 1).Z(4).L2(64, 40).Raw(Palette(256).Done);
        for (int i = 0; i < 6; i++)
        {
            if ((flags & 1) != 0) b.Wave(audio);
            b.L2(0x1305, 64 * 40).L4(3).Noise(64 * 40); // an uncompressed frame
        }
        return b.Done;
    }

    private static byte[] Hnm()
    {
        var b = New.S("HNM4").Z(4).L2(320, 200).L4(0, 5).Z(44);
        for (int i = 0; i < 5; i++)
        {
            const int pl = 8 + 60, sd = 8 + 20;
            int iu = 8 + 30 + i;
            b.L3(4 + pl + sd + iu).B1(0).L3(pl).B1(0).L2(19536, 0).Noise(60).L3(sd).B1(0).L2(17491, 0).Noise(20).L3(iu).B1(0).L2(i == 0 ? 23113 : 21833, 0).Noise(30 + i);
        }
        return b.Done;
    }

    private static byte[] Ifv(bool audio)
    {
        var video = H264;
        var b = New.Raw(0x11, 0xd2, 0xd3, 0xab, 0xba, 0xa9, 0xcf, 0x11, 0x8e, 0xe6, 0x00, 0xc0, 0x0c, 0x20, 0x53, 0x65, 0x44).To(0x34).L4(1500000000).Z(0x24).L2(176, 144).Z(8).S("H264").Z(0x2c)
            .L4(8000).S(audio ? "GRAW" : "PCMU").Z(0x44).L4(video.Count, audio ? 6 : 0).To(0xf8);
        int pos = 0x14918 + 6 * 24 + 100;
        for (int i = 0; i < video.Count; pos += video[i++].Length) b.L4(pos, video[i].Length, 0, 0, 1000 + 40 * i).Z(8);
        if (audio)
        {
            b.To(0x14918);
            for (int i = 0; i < 6; i++, pos += 1280) b.L4(pos, 1280, 0, 0, 1000 + 80 * i).Z(4);
        }
        b.To(0x14918 + 6 * 24 + 100);
        foreach (var f in video) b.Raw(f);
        for (int i = 0; i < 6; i++) b.Wave(1280);
        return b.Done;
    }

    private static byte[] Ingenient()
    {
        var b = New;
        foreach (var f in Jpeg) b.S("MJPG").L4(f.Length).L2(96, 64).Z(10).L2(1, 2).Z(22).Raw(f);
        return b.Done;
    }

    private static byte[] Laf(int quality)
    {
        const int rate = 400;
        int bpp = quality switch { 0 => 1, 1 => 2, 2 => 4, _ => 3 };
        var b = New.S("LIMITLESSHEAD").B1(quality, 1).L4(9);
        foreach (var (v, h, lfe) in ((float, float, int)[])[(0, -30, 0), (0, 30, 0), (0, 0, 0), (0, 0, 1), (0, -110, 0), (0, 110, 0), (45, 20, 0), (0, 90, 0), (10, 0, 0)]) b.F4(v).F4(h).B1(lfe);
        b.L4(rate).L8(rate * 9 * 4);
        foreach (var (lo, hi) in ((int, int)[])[(0xFF, 1), (0x0F, 0), (0x80, 1), (0x55, 1)])
        {
            b.B1(lo, hi);
            for (int i = 0; i < (System.Numerics.BitOperations.PopCount((uint)lo) + hi) * rate; i++)
                if (quality == 2) b.F4(MathF.Sin(i * 0.01f)); else b.Wave(bpp);
        }
        return b.Done;
    }

    private static byte[] Luodat()
    {
        var b = New.S("luo ").To(0x1ffc).S(" oul"); // the first packet starts at 0x2000 with "liu "
        int n = 0;
        foreach (var f in H264)
            foreach (int id in (int[])[1, 7])
            {
                b.S("liu ").L4(id, 176, 144, 25).Z(16).L4(n < 2 ? 1 : 0).Z(4).L4(id == 1 ? 0 : 1).Z(4).L8(n++ / 2).L4(f.Length).Z(60).S(" uil").Raw(f);
            }
        return b.Done;
    }

    private static byte[] Lvf()
    {
        var b = New.S("LVFF").Z(12).L4(2).Z(1012).S("00fm").L4(20).Z(4).L4(176, 144).Z(4).S("H264").Z(0).S("01fm").L4(24).L2(1, 1, 8000).Z(8).B1(16, 0).Z(8).To(2048 + 8);
        int n = 0;
        foreach (var f in H264) b.S("00dc").L4(f.Length + 8, n * 40, n == 0 ? 1 << 12 : 0).Raw(f).S("junk").L4(6).Z(6).S("01wb").L4(648, 40 * n++, 1 << 12).Wave(640);
        return b.S("00dc").L4(-1).Done;
    }

    private static byte[] LxfHeader(int version, int type, params ReadOnlySpan<long> fields)
    {
        var b = New.S("LEITCH\0\0").L4(version, version != 0 ? 72 : 60, type).Z(version != 0 ? 20 : 12).L4(fields);
        b.To(version != 0 ? 72 : 60);
        long sum = 0;
        for (int i = 0; i < b.Length; i += 4) sum += BinaryPrimitives.ReadUInt32LittleEndian(b.Done.AsSpan(i));
        return b.Set4(20 + 4, 0).Set4(b.Length - 4, -sum & 0xFFFFFFFF).Done;
    }

    private static byte[] Lxf(int version, int bits)
    {
        // video tag 0: Motion JPEG; two channels of audio
        var b = New.Raw(LxfHeader(version, 2, 0, 120)).Raw(New.Z(32).L4(6).Z(4).L4(8 << 14).Z(12).L2(0x1234, 0x2345).To(116).L4(0).Done);
        foreach (var f in Jpeg.Take(6))
        {
            b.Raw(LxfHeader(version, 0, 0, f.Length)).Raw(f);
            int track = 1920 * bits / 8;
            b.Raw(version == 0 ? LxfHeader(0, 1, 0, 0, bits << 6 | bits, 3, track) : LxfHeader(1, 1, bits << 6 | bits, 3, track)).Wave(2 * track);
        }
        return b.Raw(LxfHeader(version, 5, 1, 7, 0)).Z(7).Done;
    }

    private static byte[] Mca(int version)
    {
        const int block = 64, blocks = 12, channels = 2, samples = block * 14 / 8 * blocks, data = block * channels * blocks;
        int header = 0x34 + 0x30 * channels + (version == 5 ? 0 : 0);
        var b = New.S("MADP").L2(version, 0).B1(channels, 0).L2(block).L4(samples, 32000, 100, 1000, header, data).Z(4).L2(0, 0).To(version == 5 ? header - 0x30 * channels - 4 : 0x34);
        if (version == 5) b.L4(header);
        for (int c = 0; c < channels; c++) { for (int i = 0; i < 16; i++) b.L2(i % 2 == 0 ? 2000 : -900); b.Z(0x10); }
        for (int i = 0; i < channels * blocks * block / 8; i++) b.B1(i % 7 << 4 | i % 9).Noise(7);
        return b.Done;
    }

    private static byte[] Mgsts()
    {
        var b = New.M4(0x0E, 0x50, 0, 0x34).Z(12).M4(10).M4(BitConverter.SingleToInt32Bits(29.97f)).M4(96, 64).Z(12).S("MJPG").Z(20);
        foreach (var f in Jpeg) b.M4(0x0F, f.Length + 16 + 5, 0, f.Length).Raw(f).Z(5);
        return b.Done;
    }

    private static byte[] Mods()
    {
        const int frames = 9;
        var body = New;
        var index = New;
        for (int i = 0; i < frames; i++)
        {
            if (i % 4 == 0) index.L4(i, 52 + body.Length);
            body.L4((40 + i) << 14).Noise(40 + i);
        }
        return New.S("MODSN3\n\0").L4(frames, 256, 192, 0x1000000 / 4 * 15).Z(16).L4(52 + body.Length, 3).Z(4).Raw(body.Done).Raw(index.Done).Done;
    }

    private static byte[] Msp(bool compressed)
    {
        var b = New.S(compressed ? "LinS" : "DanM").L2(64, 16, 1, 2, 3, 4, 5, 6, 0, 0);
        int sum = 0;
        for (int i = 0; i < 24; i += 2) sum ^= BinaryPrimitives.ReadUInt16LittleEndian(b.Done.AsSpan(i));
        b.L2(sum).To(32);
        if (!compressed) return b.Noise(8 * 16).Done;
        for (int i = 0; i < 16; i++) b.L2(i % 2 == 0 ? 3 : 9);
        for (int i = 0; i < 16; i++) _ = i % 2 == 0 ? b.B1(0, 8, 17 * i) : b.B1(8).Noise(8);
        return b.Done;
    }

    private static byte[] Musx(int version, string type, bool psx, string coding = "")
    {
        var b = New.S("MUSX").Z(4).L4(version).Z(4);
        if (version == 201) b.Z(8).L4(0x100).To(0x100);
        else if (version == 10)
        {
            b.S(type).Z(44);
            if (coding.Length > 0) b.S(coding).Z(4).L4(2, 24000);
            b.To(0x800);
        }
        else
        {
            b.S(type).Z(20);
            if (type == "GC__") b.M4(0x200); else b.L4(0x200);
            b.To(0x200);
        }
        return (psx ? b.Psx(16 * 12) : b.Noise(64 * 20)).Done;
    }

    private static byte[] Mvr()
    {
        var frames = H264;
        var b = New.L4(4, 176, 144).To(0x28).L8(1600000000123).L4(400, 4 * 8, 4, 3).To(512);
        int pos = 512 + 32;
        var chunks = frames.Chunk(4).Select(static c => c.SelectMany(static x => x).ToArray()).ToArray();
        for (int i = 0; i < 3; pos += 16 + chunks[i++].Length) b.L4(133 * i, pos);
        b.Z(8);
        foreach (var c in chunks) b.Noise(16).Raw(c);
        return b.Done;
    }

    private static byte[] Sdr2()
    {
        // the first frame gets fixed parameter sets
        var b = New.S("SRA\x01").Z(16).L4(1000, 176, 144).To(0xA8);
        int n = 0;
        foreach (var f in H264)
        {
            b.L4(n++ == 0 ? 1 << 12 : 0, 0, 52 + f.Length).Z(6).L4(1).Z(30).Raw(f);
            b.L4(0, 0, 52 + 320).Z(6).L4(0).Z(30).Wave(320);
        }
        return b.Done;
    }

    private static byte[] Sds(int depth)
    {
        var b = New.M4(0xF07E0001).Z(2).B1(depth).M3(0x02_31 << 1).Z(10).B1(0xF7);
        for (int i = 0; i < 12; i++)
        {
            b.M2(0xF07E).B1(0, 2, i);
            for (int k = 0; k < 120; k++) b.B1((k * 5 + i * 7) & 0x7F);
            b.B1(0, 0xF7);
        }
        return b.Done;
    }

    private static byte[] Imx()
    {
        var b = New.S("IMAX").L4(5).L2(12, 0x102).Z(10).L4(768, 0xAA98).Raw(Palette(256).Done);
        for (int i = 0; i < 5; i++)
        {
            if (i == 3) b.L4(30, 0xAA98).Raw(Palette(10).Done);
            b.L4(1837, 0xAA99).Wave(1837).L4(50 + i, 0xAA97).Noise(50 + i);
        }
        return b.L4(0, 0xAAFF).Z(100).Done;
    }

    private static byte[] Sga(bool sectors)
    {
        byte[] audio = New.B1(0xAA, 0).M2(1000).Z(4).M2(0x400).B1(1, 0).Noise(992).Done;
        byte[] video = New.B1(0xC1, 0).M2(8 + 16 + 4 * 4 * 4 * 3 * 4).Z(5).B1(1, 4, 3).Z(16).Noise(800).Done;
        var b = New;
        for (int i = 0; i < 5; i++)
        {
            byte[] a = [.. audio, .. video.AsSpan(0, 4 + BinaryPrimitives.ReadUInt16BigEndian(video.AsSpan(2)))];
            if (sectors) b.Raw(a).Z(2048 - a.Length); else b.Raw(a);
        }
        return b.Done;
    }

    /// <summary>Bits, most significant first.</summary>
    private sealed class Bits
    {
        private readonly List<int> _b = [];
        public Bits Put(int n, long v) { for (int i = n - 1; i >= 0; i--) _b.Add((int)(v >> i & 1)); return this; }
        /// <summary>pop_length and pop_int: n - 1 zeros and a one, then n bits.</summary>
        public Bits Length(int n) => Put(n, 1);
        public byte[] Done()
        {
            while (_b.Count % 8 != 0) _b.Add(0);
            return [.. _b.Chunk(8).Select(static c => (byte)c.Aggregate(0, static (a, x) => a * 2 + x))];
        }
    }

    private static byte[] Moflex()
    {
        var file = New;
        for (int n = 0; n < 6; n++)
        {
            var b = New.M2(0x4C32, 0).M8(n * 33333);
            var head = New;
            if (n == 0) head.B1(1, 12, 0, 0).M2(30, 1, 256, 192).Z(2).B1(2, 6, 1, 2).M3(15999).B1(1);
            head.B1(0, 0, 0); // the end of the header and no flags
            var body = New;
            foreach (int s in (int[])[0, 1])
                for (int part = 0; part < 2; part++)
                {
                    int size = 100 + 20 * n + part * 4;
                    // stream index, end of frame, two ignored numbers, size
                    var bits = new Bits().Length(1).Put(1, s).Put(1, part);
                    if (part == 1) bits.Length(2).Put(2, 1).Put(1, 0).Length(1).Put(28, n);
                    body.Raw(bits.Put(13, size - 1).Done());
                    body.B1(s == 0 && part == 0 ? 0x80 : 1).Noise(size - 1);
                }
            body.B1(0);
            int total = b.Length + 2 + head.Length + body.Length + 10;
            file.Raw(b.Done).M2(total - 1).Raw(head.Done).Raw(body.Done).Z(10);
        }
        return file.Done;
    }

    private static byte[] Vivo(int version)
    {
        string text = $"\r\nVersion:Vivo/{version}.00\r\nTitle:A title\r\nFPS:12.5\r\nDuration:800\r\nWidth:176\r\nHeight:144\r\nSamplingFrequency:8000\r\nNominalBitrate:20000\r\nbroken\r\n";
        int skip = 0; // the text starts with a line break
        text = text[skip..];
        var b = New.B1(0, 0x80 | text.Length >> 7, text.Length & 0x7F).S(text);
        for (int n = 0; n < 8; n++)
        {
            int seq = (n + 1) & 15;
            b.B1(0x10 | seq).Noise(128).B1(0x20 | seq, 50).Noise(50).B1((version == 1 ? 0x40 : 0x30) | seq).Noise(version == 1 ? 24 : 40).B1(0x82, 0x40 | seq, 24).Noise(24);
        }
        return b.B1(0x0F, 3).Z(3).Done;
    }

    private static byte[] Dhav(bool signed)
    {
        var b = signed ? New.S("DAHUA").To(0x400) : New;
        int n = 0;
        void Chunk(int type, byte[] ext, byte[] data, int second, int ms)
        {
            int length = 24 + ext.Length + data.Length + 8;
            b.S("DHAV").B1(type, 0, 0, 0).L4(n, length, (long)(20 << 26 | 5 << 22 | 7 << 17 | 10 << 12 | 30 << 6 | second)).L2(ms).B1(ext.Length, 0).Raw(ext).Raw(data).S("dhav").L4(length);
        }
        foreach (var f in H264)
        {
            Chunk(n == 0 ? 0xFD : 0xFC, n % 2 == 0 ? [0x80, 0, 22, 18, 0x81, 0, 4, 25] : [0x82, 0, 0, 0, 176, 0, 144, 0, 0x81, 0, 2, 25, 0x88, 0, 0, 0, 0, 0, 0, 0], f, n / 6, n * 40);
            Chunk(0xF0, [0x83, 1, 0x0C, 2], New.Wave(640).Done, n / 6, n * 40);
            if (n == 4) Chunk(0xF1, [], New.Z(20).Done, 0, 0);
            n++;
        }
        return b.Done;
    }

    private static byte[] Wsd(int version) => New.S("1bit").Z(4).B1(version).Z(11).M4(0x80, 0x800).Z(4).M4(0x00_01_02_05).M4(2822400).Z(4).B1(2).Z(3).M4(1 << 26 | 1 << 30).Z(16).M4(0).To(0x80)
        .S("Title".PadRight(128)).S("Composer".PadRight(128)).S("".PadRight(128)).S("Artist".PadRight(128)).S("Album".PadRight(128)).S("Genre".PadRight(32)).S("2020".PadRight(32)).S("".PadRight(32))
        .S("Comment".PadRight(512)).S("".PadRight(512)).To(0x800).Noise(12000).Done;

    private static byte[] Rec(int type, string key, int value) => New.B1(type).M4(key.Length + 1).S(key + "\0").M4(4).M4(value).Done;

    private static byte[] Ivr()
    {
        // one RealAudio stream (version 3, 14.4), an index and packets
        byte[] codec = New.S(".ra").B1(0xFD).M2(3).M2(0x4A).Z(10).M4(20 * 20).B1(1).S("T").B1(1).S("A").B1(0, 0).To(4 + 2 + 2 + 0x4A).Done;
        var head = New.S(".REC").B1(0).M4(3).Raw(Rec(3, "StreamCount", 1)).B1(5).M4(6).S("Title\0").M4(5).S("Test\0").B1(4).M4(5).S("Blob\0").M4(3).Noise(3)
            .B1(1).M4(3).Raw(Rec(3, "Duration", 4000)).Raw(Rec(3, "MaxBitRate", 8000)).B1(4).M4(11).S("OpaqueData\0").M4(codec.Length).Raw(codec);
        head.B1(6).Z(12);
        head.M8(head.Length + 8).B1(8).Z(8);
        for (int i = 0; i < 10; i++) head.B1(2).M4(i * 200).M2(0).Z(4).M4(200).Z(4).Noise(200);
        return head.B1(7).M8(0).Done;
    }

    private static byte[] Wavarc()
    {
        // method 0CPY: the data are a copy
        byte[] wav = New.S("RIFF").L4(36 + 4000).S("WAVEfmt ").L4(16).L2(1, 1).L4(22050, 44100).L2(2, 16).S("data").L4(4000).Wave(4000).Done;
        return New.B1(5).S("a.wav").B1(0).S("0CPY").L4(wav.Length, wav.Length, 0, 0).Raw(wav).Done;
    }

    private static byte[] Nsp() => New.S("FORMDS16").L4(5000).S("HEDR").L4(32).S("Mon Jan 1 2020 12:00").To(20 + 20).L4(11025).Z(8).S("NOTE").L4(12).S("some comment").S("SDAB").L4(4000).Wave(4000).Done;

    private static string Captions => """
        {"captions":[{"duration":1500,"content":"Hello \u00e9\u4e2d \"you\"","startOfParagraph":true,"startTime":0},
          {"duration":2500,"content":"Second\nline","startOfParagraph":false,"startTime":1500},{"content":"Third","duration":100,"startTime":4100,"startOfParagraph":true}]}
        """;

    /// <summary>Name, extension of the file, contents. A second name part tells variants of a format apart.</summary>
    private static readonly Dictionary<string, (string Ext, Func<byte[]> Make)> Files = new()
    {
        ["3dostr"] = ("str", static () => New.S("CTRL").M4(20).Z(12).S("SNDS").M4(64).Z(8).S("SHDR").Z(24).M4(22050, 2).S("SDX2").Z(4).M4(2001).Z(0).S("FILL").M4(12).Z(4).S("SNDS").M4(24 + 1000).Z(8).S("SSMP").Z(4).Noise(1000)
            .S("SNDS").M4(24 + 1000).Z(8).S("SSMP").Z(4).Noise(1000).Done),
        ["aax"] = ("aax", Aax),
        ["ace"] = ("bin", static () => New.S("AAC ").To(0x40).M4(0x50).To(0x50).S("ASC ").Z(0xec).M4(4, 2, 0xC0 * 6, 44100).Z(16).Noise(0xC0 * 6).Done),
        ["ac4"] = ("ac4", static () => { var b = New; for (int i = 0; i < 16; i++) _ = i % 3 == 0 ? b.M2(0xAC41, 0xFFFF).M3(200 + i).Noise(200 + i).M2(7) : b.M2(0xAC40, 100 + i).Noise(100 + i); return b.Done; }),
        ["adf"] = ("adf", static () => New.B1(1).Raw(Palette(64).Done).Noise(4096).Raw(Art(80 * 12).Done).Done),
        ["adf-sauce"] = ("adf", static () => New.B1(1).Raw(Palette(64).Done).Noise(4096).Raw(Art(80 * 12).Done).Raw(Sauce(80 * 24)).Done),
        ["ads"] = ("ads", static () => New.S("SShd").L4(24, 16, 32000, 2, 0x100, 0, 0).S("SSbd").L4(0x40 + 0x200 * 6).Psx(0x20 * 6).Done),
        ["ads-pcm"] = ("ss2", static () => New.S("SShd").L4(24, 1, 32000, 2, 0x100, 0, 0).S("SSbd").L4(0x200 * 6).Wave(0x200 * 6).Done),
        ["afc"] = ("afc", static () => New.M4(18 * 300, 16 * 300).M2(32000).Z(22).Noise(18 * 300).Z(30).Done),
        ["aix"] = ("aix", Aix),
        ["apac"] = ("apc", static () => New.S("APAC").Z(4).S("PROFNAD ").L4(6).Z(6).S("PFMT").L4(18).L2(1, 1).L4(22050).L2(0, 16).Z(6).S("PAD ").Z(4).Noise(3000).Done),
        ["argo_brp"] = ("brp", Brp),
        ["argo_cvg"] = ("cvg", static () => New.L4(8 + 16 * 70, 1, 0).Psx(70).L4(12345).Done),
        ["avr"] = ("avr", static () => New.S("2BIT").Z(8).M2(0xFFFF, 16, 0xFFFF, 0, 0).B1(0).M3(22050).Z(12 + 6 + 84).Wave(6000).Done),
        ["avr-u8"] = ("avr", static () => New.S("2BIT").Z(8).M2(0, 8, 0, 0, 0).B1(0).M3(11025).Z(12 + 6 + 84).Wave(5000).Done),
        ["bin"] = ("bin", static () => Art(80 * 25).Done),
        ["bin-sauce"] = ("bin", static () => Art(80 * 25).Raw(Sauce(4000)).Done),
        ["boa"] = ("bin", static () =>
        {
            var b = New.L4(1, 0, 22050, 2, 2096).B1(0).L4(256).L2(2096).To(48).L4(256 * 12).To(2096);
            for (int i = 0; i < 12; i++) b.B1(i % 7, (i + 3) % 7).L2(16, 40, 100, -100, 90, -90).Noise(256 * 2 - 14);
            return b.Done;
        }),
        ["dcstr"] = ("str", static () => New.L4(2, 22050, 4, 0x400, 0, 9000, 1).To(213).S("Sega Stream").To(0x800).Noise(0x800 * 5 + 100).Done),
        ["dcstr-pcm"] = ("str", static () => New.L4(1, 22050, 16, 0x400, 0, 9000, 2).To(213).S("Sega Stream").To(0x800).Wave(0x800 * 5).Done),
        ["derf"] = ("adp", static () => New.S("DERF").L4(2, 5000).Noise(5000).Done),
        ["dhav"] = ("dav", static () => Dhav(false)),
        ["dhav-signed"] = ("dav", static () => Dhav(true)),
        ["epaf"] = ("paf", static () => New.S("fap ").L4(0, 1, 22050, 0, 2, 1).To(2048).Wave(6000).Done),
        ["epaf-be"] = ("paf", static () => New.S(" paf").M4(0, 0, 22050, 0, 2, 1).To(2048).Wave(6000).Done),
        ["epaf-s8"] = ("paf", static () => New.S("fap ").L4(0, 1, 11025, 2, 1, 1).To(2048).Wave(6000).Done),
        ["frm-555"] = ("frm", static () => New.S("FRM").B1(1).L2(32, 20).Noise(32 * 20 * 2).Done),
        ["frm-bgra"] = ("frm", static () => New.S("FRM").B1(5).L2(32, 20).Noise(32 * 20 * 4).Done),
        ["fwse"] = ("fwse", static () => New.S("FWSE").L4(2, 0, 64, 2, 5000, 22050).To(64).Noise(5000).Done),
        ["gdv-u8"] = ("gdv", static () => Gdv(1)),
        ["gdv-s16"] = ("gdv", static () => Gdv(7)),
        ["gdv-dpcm"] = ("gdv", static () => Gdv(15)),
        ["gdv-silent"] = ("gdv", static () => Gdv(0)),
        ["genh-psx"] = ("genh", static () => New.S("GENH").L4(2, 0x20, 32000, 0, 5600, 0, 0x40, 0x40).To(0x40).Psx(400).Done),
        ["genh-pcm"] = ("genh", static () => New.S("GENH").L4(2, 0x80, 32000, 0, 1500, 4, 0x40, 0x40).To(0x40).Wave(6000).Done),
        ["genh-ima"] = ("genh", static () =>
        {
            var b = New.S("GENH").L4(2, 0, 32000, 0, 1500, 1, 0x40, 0x40).To(0x40);
            for (int i = 0; i < 40; i++) b.L2(100 * i).B1(i % 60, 0).L2(-100 * i).B1(i % 50, 0).Noise(64);
            return b.Done;
        }),
        ["genh-thp"] = ("genh", static () =>
        {
            var b = New.S("GENH").L4(2, 2, 32000, 0, 1400, 12, 0x80, 0x80, 0x40, 0x60, 1, 0).To(0x40);
            for (int i = 0; i < 32; i++) b.M2(i % 2 == 0 ? 2000 : -900);
            return b.Noise(3200).Done;
        }),
        ["genh-aica"] = ("genh", static () => New.S("GENH").L4(2, 0x20, 32000, 0, 1500, 10, 0, 0).To(0x800).Noise(3000).Done),
        ["hcom"] = ("bin", static () =>
        {
            // a complete tree with four leaves
            var b = New.Z(65).S("FSSD").To(83).M4(2000, 0).To(128).S("HCOM").M4(2000).Z(4).M4(1, 2).M2(7);
            foreach (var (l, r) in ((int, int)[])[(1, 2), (3, 4), (5, 6), (-1, 1), (-1, 255), (-1, 3), (-1, 250)]) b.M2(l, r);
            return b.B1(0, 0x80).Noise(400).Done;
        }),
        ["hnm"] = ("hnm", Hnm),
        ["idf"] = ("idf", static () => New.Raw(4, 0x31, 0x2e, 0x34, 0, 0, 0, 0, 0x4f, 0, 0x15, 0).Raw(Art(80 * 22).Done).Noise(4096).Raw(Palette(16).Done).Done),
        ["ifv"] = ("ifv", static () => Ifv(true)),
        ["ifv-video"] = ("ifv", static () => Ifv(false)),
        ["ingenient"] = ("cgi", Ingenient),
        ["ivr"] = ("ivr", Ivr),
        ["laf-u8"] = ("laf", static () => Laf(0)),
        ["laf-s16"] = ("laf", static () => Laf(1)),
        ["laf-f32"] = ("laf", static () => Laf(2)),
        ["laf-s24"] = ("laf", static () => Laf(3)),
        ["luodat"] = ("dat", Luodat),
        ["lvf"] = ("lvf", Lvf),
        ["lxf-16"] = ("lxf", static () => Lxf(0, 16)),
        ["lxf-20"] = ("lxf", static () => Lxf(1, 20)),
        ["lxf-24"] = ("lxf", static () => Lxf(1, 24)),
        ["mca-3"] = ("mca", static () => Mca(3)),
        ["mca-5"] = ("mca", static () => Mca(5)),
        ["mgsts"] = ("bin", Mgsts),
        ["mods"] = ("mods", Mods),
        ["moflex"] = ("moflex", Moflex),
        ["msp"] = ("msp", static () => Msp(false)),
        ["msp-rle"] = ("msp", static () => Msp(true)),
        ["mtaf"] = ("mtaf", static () =>
        {
            var b = New.S("MTAF").To(0x40).S("HEAD").To(0x5c).L4(256 * 20).B1(0, 1).To(0x800);
            for (int i = 0; i < 20; i++) b.Z(4).L2(i, 0, i % 20, 0, (i + 3) % 20, 0, 100 * i, 0, -90 * i, 0).Z(0).Noise(0x110 - 24);
            return b.Done;
        }),
        ["musx-201"] = ("musx", static () => Musx(201, "", true)),
        ["musx-ps3"] = ("musx", static () => Musx(10, "PS3_", false, "DAT4")),
        ["musx-ps3b"] = ("musx", static () => Musx(10, "PS3_", false)),
        ["musx-wii"] = ("musx", static () => Musx(10, "WII_", false, "DAT8")),
        ["musx-xe"] = ("musx", static () => Musx(10, "XE__", false)),
        ["musx-psp"] = ("musx", static () => Musx(10, "PSP_", true)),
        ["musx-ps2"] = ("musx", static () => Musx(10, "PS2_", true)),
        ["musx-gc"] = ("musx", static () => Musx(6, "GC__", false)),
        ["musx-ps2b"] = ("musx", static () => Musx(5, "PS2_", true)),
        ["musx-xb"] = ("musx", static () => Musx(4, "XB__", false)),
        ["mvr"] = ("mvr", Mvr),
        ["nsp"] = ("nsp", Nsp),
        ["pvf-16"] = ("pvf", static () => New.S("PVF1\n2 22050 16\n").Wave(6000).Done),
        ["pvf-32"] = ("pvf", static () => New.S("PVF1\n1 8000 32\n").Wave(6000).Done),
        ["sdns"] = ("sdns", static () => New.S("SDNS").Z(4).M4(44100, 2).To(0x1000).Noise(2048 * 3).Done),
        ["sdr2"] = ("sdr2", Sdr2),
        ["sds-8"] = ("sds", static () => Sds(8)),
        ["sds-16"] = ("sds", static () => Sds(16)),
        ["sds-24"] = ("sds", static () => Sds(24)),
        ["sdx-8"] = ("sdx", static () => New.S("SDX:description\x1a").B1(1, 4).S("name").Z(4).B1(8).L4(11025).Z(16).Wave(5000).Done),
        ["sdx-16"] = ("sdx", static () => New.S("SDX:description\x1a").B1(1, 4).S("name").Z(4).B1(16).L4(22050).Z(16).Wave(5000).Done),
        ["sdx-24"] = ("sdx", static () => New.S("SDX:description\x1a").B1(1, 4).S("name").Z(4).B1(24).L4(22050).Z(16).Wave(6000).Done),
        ["sdx-32"] = ("sdx", static () => New.S("SDX:description\x1a").B1(1, 4).S("name").Z(4).B1(32).L4(22050).Z(16).Wave(8000).Done),
        ["ser-gray"] = ("ser", static () => Ser(0, 8, 1)),
        ["ser-gray16"] = ("ser", static () => Ser(0, 12, 2)),
        ["ser-bayer"] = ("ser", static () => Ser(8, 8, 1)),
        ["ser-rgb"] = ("ser", static () => Ser(100, 8, 3)),
        ["ser-bgr48"] = ("ser", static () => Ser(101, 16, 6)),
        ["sga"] = ("sga", static () => Sga(true)),
        ["sga-raw"] = ("sga", static () => Sga(false)),
        ["simbiosis_imx"] = ("imx", Imx),
        ["sln"] = ("sln", static () => New.Wave(6000).Done),
        ["svag"] = ("svag", static () => New.S("Svag").L4(16 * 2 * 100, 32000, 2, 0x100).To(0x800).Psx(200).Done),
        ["svs"] = ("svs", static () => New.S("SVS\0").Z(12).L4(3000).Z(12).Psx(700).Done),
        ["tedcaptions"] = ("json", static () => Encoding.UTF8.GetBytes(Captions)),
        ["usm"] = ("usm", Usm),
        ["vivo-1"] = ("viv", static () => Vivo(1)),
        ["vivo-2"] = ("viv", static () => Vivo(2)),
        ["vpk"] = ("vpk", static () => New.S(" KPV").L4(16 * 100, 0x800, 0x200, 32000, 2).To(0x800).Psx(230).Done),
        ["wady"] = ("way", static () => New.S("WADY").B1(0, 4).L2(2).L4(22050, 0, 2500).To(0x30).Noise(5000).Done),
        ["wavarc"] = ("wa", Wavarc),
        ["wsd"] = ("wsd", static () => Wsd(0x11)),
        ["wsd-old"] = ("wsd", static () => Wsd(0x01)),
        ["xbin"] = ("xb", static () => New.S("XBIN").B1(0x1A).L2(40, 20).B1(16, 0).Raw(Art(40 * 20).Done).Done),
        ["xbin-font"] = ("xb", static () => New.S("XBIN").B1(0x1A).L2(40, 20).B1(8, 3).Raw(Palette(16).Done).Noise(2048).Raw(Art(40 * 20).Done).Raw(Sauce(1600)).Done),
        ["xbin-rle"] = ("xb", static () =>
        {
            var b = New.S("XBIN").B1(0x1A).L2(40, 20).B1(16, 4);
            for (int i = 0; i < 20; i++) b.B1(9).Raw(Art(10).Done).B1(0x40 | 9, 65).Noise(10).B1(0x80 | 9, 7).Noise(10).B1(0xC0 | 9, 66 + i, 14);
            return b.Done;
        }),
        ["xmd"] = ("xmd", static () => New.S("xmd").B1(2).L2(22050).L4(42 * 100).Z(7).Noise(42 * 100).Done),
        ["xvag-le"] = ("xvag", static () => New.S("XVAG").L4(0x60).To(32).S("fmat").L4(0x1c, 2, 0, 2800).Z(8).L4(32000).To(0x60).Psx(200).Done),
        ["xvag-be"] = ("xvag", static () => New.S("XVAG").M4(0x60).To(32).S("fmat").M4(0x1c, 2, 0, 2800).Z(8).M4(32000).To(0x60).Psx(200).Done),
        ["codec2"] = ("c2", static () => New.M3(0xC0DEC2).B1(0, 8, 0, 0).Noise(800).Done),
    };

    private static byte[] Ser(int color, int depth, int bytes)
    {
        var b = New.S("LUCAM-RECORDER").L4(0, color, bytes == 6 ? 1 : 0, 32, 20, depth, 4).S("Observer".PadRight(40)).S("Camera".PadRight(40)).S("Telescope".PadRight(40)).Z(16);
        return b.Noise(32 * 20 * bytes * 4).Z(32).Done;
    }

    public static IEnumerable<TheoryDataRow<string>> Names => Files.Keys.Select(static k => new TheoryDataRow<string>(k));

    private static readonly bool Keep = Environment.GetEnvironmentVariable("KEEP") is not null;

    /// <summary>Same output, or failure of both.</summary>
    internal static void OutcomeSame(string input, string output, string options)
    {
        string a = Path.GetTempFileName(), b = Path.GetTempFileName();
        try
        {
            string[] Args(string f) => ["-copyts", "-bitexact", .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-i", input, "-fps_mode", "passthrough", "-enc_time_base", "demux", "-bitexact",
                .. output.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-y", f];
            var (code, _, error) = ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "error", "-nostdin", "-filter_threads", "1", "-threads", "1", .. Args(a)]);
            string port = "";
            int portCode;
            try { portCode = Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(Args(b))); }
            catch (SharpFFException e) { (portCode, port) = (1, e.Message); }
            Assert.True(code == 0 == (portCode == 0), $"C: {code} {error}\nport: {portCode} {port}");
            Assert.Equal(File.ReadAllText(a), File.ReadAllText(b));
        }
        finally
        {
            File.Delete(a);
            File.Delete(b);
        }
    }

    /// <summary>Probing, packets, decoded data and metadata; also of a file that ends too early, and with the demuxer forced.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void Demux(string name)
    {
        var (ext, make) = Files[name];
        string dir = Path.Combine(DotnetDir, "artifacts/tmp", $"synth-{Environment.ProcessId}-{name}"), file = Path.Combine(dir, $"{name}.{ext}");
        Directory.CreateDirectory(dir);
        try
        {
            string demuxer = name.Split('-')[0];
            Assert.SkipUnless(FormatRegistry.FindDemuxer(demuxer) is not null, "part of another branch");
            var data = make();
            File.WriteAllBytes(file, data);
            string format = "-f " + name.Split('-')[0];
            if (name != "ac4") // the framecrc muxer rejects it
            {
                AssertSame(file, "-map 0 -c copy -f framecrc");
                AssertSame(file, "-map 0 -c copy -f framecrc", format);
            }
            OutcomeSame(file, "-map 0 -f framecrc", format);
            ProbeCompare.AssertStreams(file);
            string cut = Path.Combine(dir, $"cut.{ext}");
            foreach (int size in (int[])[data.Length * 2 / 3, data.Length / 7, 30])
            {
                File.WriteAllBytes(cut, data.AsSpan(0, Math.Min(size, data.Length)));
                OutcomeSame(cut, "-map 0 -c copy -f framecrc", format);
            }
        }
        finally
        {
            if (!Keep) Directory.Delete(dir, true);
        }
    }
}
