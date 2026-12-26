using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// Formats for which there is no public sample: the test writes the headers and fills them with structured or pseudo-random payload.
/// The reference has to decode it to something, and the port to the same.
/// </summary>
public class SyntheticTests
{
    private sealed class W
    {
        private readonly MemoryStream _s = new();
        public int Pos => (int)_s.Length;
        public W Raw(params ReadOnlySpan<byte> b) { _s.Write(b); return this; }
        public W Tag(string s) => Raw(Encoding.Latin1.GetBytes(s));
        public W B(params ReadOnlySpan<int> v) { foreach (int x in v) _s.WriteByte((byte)x); return this; }
        public W L16(params ReadOnlySpan<int> v) { foreach (int x in v) B(x, x >> 8); return this; }
        public W B16(params ReadOnlySpan<int> v) { foreach (int x in v) B(x >> 8, x); return this; }
        public W L32(params ReadOnlySpan<int> v) { foreach (int x in v) B(x, x >> 8, x >> 16, x >> 24); return this; }
        public W B32(params ReadOnlySpan<int> v) { foreach (int x in v) B(x >> 24, x >> 16, x >> 8, x); return this; }
        public W Pad(int to) { while (_s.Length < to) _s.WriteByte(0); return this; }
        public W Noise(int n, int seed = 1) { var b = new byte[n]; new Random(seed).NextBytes(b); return Raw(b); }
        public byte[] Done() => _s.ToArray();
    }

    private static byte[] Zlib(byte[] d)
    {
        using var m = new MemoryStream();
        using (var z = new ZLibStream(m, CompressionLevel.Optimal, true)) z.Write(d);
        return m.ToArray();
    }

    internal static byte[] Avi(string tag, int w, int h, int bits, byte[][] frames, byte[]? extra = null)
    {
        extra ??= [];
        byte[] strh = new W().Tag("vids").Tag(tag).L32(0, 0, 0, 1, 10, 0, frames.Length, 1 << 20, -1, 0).L16(0, 0, w, h).Done();
        byte[] strf = new W().L32(40 + extra.Length, w, h).L16(1, bits).Tag(tag).L32(w * h * bits / 8, 0, 0, 0, 0).Raw(extra).Done();
        byte[] strl = Chunk("LIST", new W().Tag("strl").Raw(Chunk("strh", strh)).Raw(Chunk("strf", strf)).Done());
        byte[] avih = new W().L32(100000, 0, 0, 0, frames.Length, 0, 1, 1 << 20, w, h, 0, 0, 0, 0).Done();
        var movi = new W().Tag("movi");
        foreach (var f in frames) movi.Raw(Chunk("00dc", f));
        return Chunk("RIFF", new W().Tag("AVI ").Raw(Chunk("LIST", new W().Tag("hdrl").Raw(Chunk("avih", avih)).Raw(strl).Done())).Raw(Chunk("LIST", movi.Done())).Done());

        static byte[] Chunk(string id, byte[] d) { var c = new W().Tag(id).L32(d.Length).Raw(d); return (d.Length & 1) != 0 ? c.B(0).Done() : c.Done(); }
    }

    private static void Check(string name, byte[] data, string inArgs = "", int minFrames = 1, string outArgs = "-f framecrc")
    {
        string f = Path.Combine(Path.GetTempPath(), $"synthetic-{Environment.ProcessId}-{name}");
        try
        {
            File.WriteAllBytes(f, data); if (Environment.GetEnvironmentVariable("SYN_KEEP") is { } k) File.WriteAllBytes(Path.Combine(k, name), data);
            string c = Encoding.UTF8.GetString(Ref(f, outArgs, inArgs));
            int frames = c.Split('\n').Count(static l => l.Length > 0 && l[0] != '#');
            Assert.True(frames >= minFrames, $"the reference only decodes {frames} frames");
            Assert.Equal(c, Encoding.UTF8.GetString(Net(f, outArgs, inArgs)));
        }
        finally { File.Delete(f); }
    }

    // ---- audio: the header, then noise ----

    /// <summary>Random bytes with valid PSX frame headers.</summary>
    private static byte[] Psx(int frames)
    {
        byte[] d = new W().Noise(frames * 16).Done();
        for (int i = 0; i < d.Length; i += 16) (d[i], d[i + 1]) = ((byte)(d[i] % 5 << 4 | d[i] % 13), 0);
        return d;
    }

    private static byte[] Genh(int codec, int align, int channels, int coefs = 0)
    {
        var w = new W().Tag("GENH").L32(channels, align, 22050, -1, 20000, codec, 0x100, 0x100, 0x60, 0x80, coefs, 0, 0, 0).Pad(0x60);
        for (int i = 0; i < 32; i++) w.B16(i % 2 == 0 ? 1500 - i * 80 : -900 + i * 40);
        w.Pad(0x100);
        return (codec == 0 ? w.Raw(Psx(1024)) : codec is 1 or 11 ? w.Raw(ImaWav(100, channels)) : w.Noise(16384)).Done();
    }

    private static byte[] ImaWav(int blocks, int channels)
    {
        var w = new W();
        for (int i = 0; i < blocks; i++)
        {
            for (int c = 0; c < channels; c++) w.L16(i * 60 - c * 90).B(i % 89, 0);
            w.Noise(32 * channels, i);
        }
        return w.Done();
    }

    [Theory]
    [InlineData(0, 16, 1)] [InlineData(0, 16, 2)]
    [InlineData(1, 36, 2)] [InlineData(11, 36, 1)]
    [InlineData(2, 32, 2)]
    [InlineData(3, 2, 2)] [InlineData(4, 0x100, 2)] [InlineData(5, 0x80, 2)]
    [InlineData(6, 1, 2)] [InlineData(6, 1, 1)]
    [InlineData(7, 0x200, 1)] [InlineData(7, 0x200, 2)]
    [InlineData(10, 0x100, 1)] [InlineData(10, 0x100, 2)]
    [InlineData(12, 8, 1)] [InlineData(12, 8, 2)]
    [InlineData(13, 1, 1)]
    [InlineData(17, 34, 2)]
    public void GenhAudio(int codec, int align, int channels) => Check($"{codec}-{channels}.genh", Genh(codec, align, channels));

    [Fact] public void GenhInterleavedDsp() => Check("dsp.genh", Genh(12, 2, 2, 1));

    public static TheoryData<string> AudioFiles => [.. Audio.Keys];

    private static readonly Dictionary<string, Func<byte[]>> Audio = new()
    {
        ["mono.vag"] = static () => new W().Tag("VAGp").B32(3, 0, 8192, 22050).Pad(0x30).Raw(Psx(1024)).Done(),
        ["stereo.vag"] = static () => new W().Tag("VAGp").B32(4, 0, 8192, 22050).Pad(0x80).Raw(Psx(1024)).Done(),
        ["a.svag"] = static () => new W().Tag("Svag").L32(16384, 32000, 2, 0x100).Pad(0x800).Raw(Psx(1024)).Done(),
        ["a.svs"] = static () => new W().Tag("SVS\0").Pad(16).L32(2048).Pad(32).Raw(Psx(1024)).Done(),
        ["psx.msf"] = static () => new W().Tag("MSF\x02").B32(3, 2, 16384, 44100).Pad(0x40).Raw(Psx(1024)).Done(),
        ["pcmbe.msf"] = static () => new W().Tag("MSF\x02").B32(0, 2, 16384, 44100).Pad(0x40).Noise(16384).Done(),
        ["pcmle.msf"] = static () => new W().Tag("MSF\x02").B32(1, 1, 16384, 44100).Pad(0x40).Noise(16384).Done(),
        ["psx.ads"] = static () => new W().Tag("SShd").L32(0x18, 0x10, 48000, 2, 0x200, -1, -1).Tag("SSbd").L32(16384).Raw(Psx(1024)).Done(),
        ["pcm.ads"] = static () => new W().Tag("SShd").L32(0x18, 1, 48000, 2, 0x200, -1, -1).Tag("SSbd").L32(16384).Noise(16384).Done(),
        ["le.xvag"] = static () => new W().Tag("XVAG").L32(0x800).Pad(32).Tag("fmat").L32(0x1c, 2, 0, 14336, 0, 0, 32000).Pad(0x800).Raw(Psx(1024)).Done(),
        ["be.xvag"] = static () => new W().Tag("XVAG").B32(0x800).Pad(32).Tag("fmat").B32(0x1c, 1, 0, 14336, 0, 0, 32000).Pad(0x800).Raw(Psx(1024)).Done(),
        ["a.derf"] = static () => new W().Tag("DERF").L32(2, 16384).Noise(16384).Done(),
        ["mono.derf"] = static () => new W().Tag("DERF").L32(1, 16384).Noise(16384).Done(),
        ["a.dcstr"] = static () => new W().L32(1, 32000, 4, 0x200, 0, 16384, 2).Pad(213).Tag("Sega Stream").Pad(0x800).Noise(16384).Done(),
        ["pcm.dcstr"] = static () => new W().L32(1, 32000, 16, 0x200, 0, 16384, 2).Pad(213).Tag("Sega Stream").Pad(0x800).Noise(16384).Done(),
        ["mono.fwse"] = static () => new W().Tag("FWSE").L32(3, 0, 0x100, 1, 20000, 48000).Pad(0x100).Noise(10000).Done(),
        ["stereo.fwse"] = static () => new W().Tag("FWSE").L32(2, 0, 0x100, 2, 20000, 48000).Pad(0x100).Noise(10000).Done(),
        ["a.mtaf"] = static () => Mtaf(),
        ["ps3.musx"] = static () => new W().Tag("MUSX").L32(0, 10, 0).Tag("PS3_").Pad(0x40).Tag("DAT4").L32(0, 2, 32000).Pad(0x800).Raw(Dat4()).Done(),
        ["xe.musx"] = static () => new W().Tag("MUSX").L32(0, 10, 0).Tag("XE__").Pad(0x800).Raw(Dat4()).Done(),
        ["ps2.musx"] = static () => new W().Tag("MUSX").L32(0, 10, 0).Tag("PS2_").Pad(0x800).Raw(Psx(1024)).Done(),
        ["201.musx"] = static () => new W().Tag("MUSX").L32(0, 201, 0, 0, 0, 0x800).Pad(0x800).Raw(Psx(1024)).Done(),
        ["a.xmd"] = static () => new W().Tag("xmd").B(2).L16(22050).L32(21 * 2 * 200).Pad(16).Noise(21 * 2 * 200).Done(),
        ["mono.xmd"] = static () => new W().Tag("xmd").B(1).L16(22050).L32(21 * 200).Pad(16).Noise(21 * 200).Done(),
        ["a.wady"] = static () => new W().Tag("WADY").B(0, 3).L16(2).L32(44100, 0, 8192).Pad(0x30).Noise(16384).Done(),
        ["mono.wady"] = static () => new W().Tag("WADY").B(0, 1).L16(1).L32(44100, 0, 8192).Pad(0x30).Noise(16384).Done(),
        ["a.3dostr"] = static () => new W().Tag("SNDS").B32(56 + 8, 0, 0).Tag("SHDR").Pad(44).B32(22050, 2).Tag("SDX2").B32(0, 8001).Pad(64).Raw(Sdx2()).Done(),
        ["8.sds"] = static () => Sds(8), ["16.sds"] = static () => Sds(16), ["24.sds"] = static () => Sds(24),
        ["8.sdx"] = static () => Sdx(8), ["16.sdx"] = static () => Sdx(16), ["32.sdx"] = static () => Sdx(32),
        ["mono.nsp"] = static () => new W().Tag("FORMDS16").L32(0).Tag("HEDR").L32(32).Pad(12 + 8 + 20).L32(11025).Pad(12 + 8 + 32).Tag("NOTE").L32(5).Tag("hello").B(0).Tag("SDA_").L32(8000).Noise(8000).Done(),
        ["stereo.nsp"] = static () => new W().Tag("FORMDS16").L32(0).Tag("HEDR").L32(32).Pad(12 + 8 + 20).L32(11025).Pad(12 + 8 + 32).Tag("SDAB").L32(8000).Noise(8000).Done(),
        ["le.fap"] = static () => new W().Tag("fap ").L32(0, 1, 22050, 0, 2).Pad(2048).Noise(8000).Done(),
        ["be.paf"] = static () => new W().Tag(" paf").L32(0, 0).B32(22050, 0, 1).Pad(2048).Noise(8000).Done(),
        ["8.paf"] = static () => new W().Tag(" paf").L32(0, 0).B32(22050, 2, 1).Pad(2048).Noise(8000).Done(),
        ["8.pvf"] = static () => new W().Tag("PVF1\n1 8000 8\n").Noise(8000).Done(),
        ["16.pvf"] = static () => new W().Tag("PVF1\n2 44100 16\n").Noise(8000).Done(),
        ["32.pvf"] = static () => new W().Tag("PVF1\n1 44100 32\n").Noise(8000).Done(),
        ["a.wsd"] = static () => new W().Tag("1bit").B32(0).B(0x10).Pad(20).B32(0x80, 0x800).Pad(36).B32(2822400).Pad(44).B(2).Pad(48).B32(1 << 30 | 1 << 26).Pad(0x800).Noise(32768).Done(),
        ["exp.8svx"] = static () => Svx(2), ["fib.8svx"] = static () => Svx(1),
        ["a.hcom"] = static () => Hcom(),
    };

    [Theory, MemberData(nameof(AudioFiles))]
    public void AudioFormats(string name) => Check(name, Audio[name]());

    private static byte[] Mtaf()
    {
        var w = new W().Tag("MTAF").Pad(0x40).Tag("HEAD").Pad(0x5c).L32(256 * 40).B(0, 1).Pad(0x800);
        for (int i = 0; i < 40; i++) w.L32(0, 0).L16(i * 3 % 89, 0, i * 7 % 89, 0).L16(i * 100, 0, -i * 100, 0).Noise(0x100, i);
        return w.Done();
    }
    private static byte[] Dat4()
    {
        var w = new W();
        for (int i = 0; i < 500; i++) w.L16(i * 50).B(i % 89, 0).Noise(28, i);
        return w.Done();
    }
    private static byte[] Sdx2()
    {
        var w = new W();
        for (int i = 0; i < 4; i++) w.Tag("SNDS").B32(8 + 16 + 4000, 0, 0).Tag("SSMP").B32(4000).Noise(4000, i);
        return w.Done();
    }
    private static byte[] Sds(int bits)
    {
        var w = new W().B(0xF0, 0x7E, 0, 1, 0, 0, bits).B(0x15, 0x31, 1).Pad(20).B(0xF7);
        for (int i = 0; i < 40; i++)
        {
            byte[] d = new W().Noise(120, i).Done();
            foreach (ref byte b in d.AsSpan()) b &= 0x7F;
            w.B(0xF0, 0x7E, 0, 2, i).Raw(d).B(0, 0xF7);
        }
        return w.Done();
    }
    private static byte[] Sdx(int bits) => new W().Tag("SDX:synthetic").B(0x1a, 1, 4).Tag("name").L32(0).B(bits).L32(22050).L32(0, 0, 0, 0).Noise(8000).Done();
    private static byte[] Svx(int compression)
    {
        byte[] body = new W().B(0, 128).Noise(5000).Done();
        return new W().Tag("FORM").B32(4 + 8 + 20 + 8 + body.Length).Tag("8SVXVHDR").B32(20, 10000, 0, 0).B16(11025).B(1, compression).B32(0x10000).Tag("BODY").B32(body.Length).Raw(body).Done();
    }
    private static byte[] Hcom()
    {
        // a complete Huffman tree of 16 leaves: inner nodes 0-14, leaves 15-30
        var w = new W().Pad(65).Tag("FSSD").Pad(83).B32(4000, 0).Pad(128).Tag("HCOM").B32(8000, 0, 1, 2).B16(31);
        for (int i = 0; i < 15; i++) w.B16(2 * i + 1, 2 * i + 2);
        for (int i = 0; i < 16; i++) w.B16(-1, i * 5 - 40);
        return w.B(0, 128).Noise(4000).Done();
    }

    // ---- video ----

    [Theory]
    [InlineData(" RGB")] [InlineData(" rGB")] [InlineData("ARGX")] [InlineData("ArGX")] [InlineData("RGBX")] [InlineData("rGBX")] [InlineData("ARGB")] [InlineData("ArGB")] [InlineData("AYBR")] [InlineData("AYbR")] [InlineData("AyBR")] [InlineData("AybR")] [InlineData(" YBR")] [InlineData(" YbR")] [InlineData(" yBR")] [InlineData(" ybR")] [InlineData("YBR\n")] [InlineData("yBR\n")] [InlineData("CA4p")] [InlineData("CA4i")] [InlineData("BYRY")] [InlineData("BYRy")] [InlineData("YbYr")] [InlineData("C82p")] [InlineData("C82i")] [InlineData("\u00a2YRY")] [InlineData("\u00a2YRy")] [InlineData("CA2p")] [InlineData("CA2i")]
    public void SheerVideo(string format)
    {
        byte[][] f = [.. Enumerable.Range(0, 3).Select(i => new W().Tag("Shir").Pad(16).Tag(format).Noise(64 * 48 * 12, i).Done())];
        Check($"sheer-{Convert.ToHexString(Encoding.Latin1.GetBytes(format))}.avi", Avi("SHR0", 64, 48, 24, f), minFrames: 0);
    }

    [Theory] [InlineData(8, 0x57, "MSCC")] [InlineData(16, 1, "MSCC")] [InlineData(24, 0, "MSCC")] [InlineData(32, 9, "MSCC")] [InlineData(8, 0, "SRGC")] [InlineData(16, 0, "SRGC")] [InlineData(24, 0, "SRGC")] [InlineData(32, 0, "SRGC")]
    public void Mscc(int bits, int key, string tag)
    {
        const int width = 64, height = 48;
        int bpp = bits / 8;
        var frames = new byte[4][];
        for (int n = 0; n < frames.Length; n++)
        {
            var w = new W();
            for (int y = 0; y < height; y++)
            {
                if (y == 7 && n > 0) { w.B(0, 2, 10, 2).B(54).Noise(bpp, y).B(0, 0); y += 2; continue; }
                w.B(20).Noise(bpp, y + n).B(0, 25).Noise(25 * bpp, y).Raw(new byte[bpp == 1 ? 1 : 0]).B(19).Noise(bpp, y * 3).B(0, 0);
            }
            byte[] z = Zlib(w.B(0, 1).Done());
            frames[n] = tag == "SRGC" ? z : new W().B(key, 0, z[0] ^ key).Raw(z[1..]).Done();
        }
        Check($"{tag}-{bits}.avi", Avi(tag, width, height, bits, frames, bits == 8 ? new W().Noise(1024).Done() : null), minFrames: 4);
    }

    [Fact]
    public void Mwsc()
    {
        const int width = 64, height = 48;
        var frames = new byte[4][];
        for (int n = 0; n < frames.Length; n++)
        {
            var w = new W();
            for (int left = width * height, k = 0; left > 0; k++)
            {
                int run = Math.Min(left, 1 + (k * 37 + n * 11) % 250);
                if (n > 0 && k % 5 == 1) w.L16(run).B(0, 255); // from the last frame
                else if (k % 7 == 3) w.Noise(3, k + n).B(0).L32(run = Math.Min(left, 300));
                else w.Noise(3, k + n).B(run);
                left -= run;
            }
            frames[n] = Zlib(w.Done());
        }
        Check("a.mwsc.avi", Avi("MWSC", width, height, 24, frames), minFrames: 4);
    }

    [Theory] [InlineData(16)] [InlineData(24)] [InlineData(32)]
    public void Wcmv(int bits)
    {
        const int width = 64, height = 48;
        int bpp = bits / 8;
        var frames = new byte[5][];
        for (int n = 0; n < frames.Length; n++)
        {
            int blocks = n switch { 0 => 1, 1 => 4, 2 => 0, 3 => 9, _ => 40 }, size = 0;
            var table = new W(); var data = new W();
            for (int b = 0; b < blocks; b++)
            {
                (int x, int y, int bw, int bh) = n == 0 ? (0, 0, width, height) : (b * 5 % 40, b * 7 % 30, 5 + b % 16, 3 + b % 12);
                table.L16(x, y, bw, bh);
                data.Noise(bw * bh * bpp, b + n * 100);
                size += bw * bh * bpp;
            }
            var w = new W().L16(blocks);
            if (blocks > 5) { byte[] t = Zlib(table.Done()); if (blocks * 8 >= 255) w.L16(t.Length); else w.B(t.Length); w.Raw(t); }
            else w.Raw(table.Done());
            if (blocks > 0) w.Raw(new byte[size >= 0xFFFF ? 3 : size >= 0xFF ? 2 : 1]).Raw(Zlib(data.Done()));
            frames[n] = w.Done();
        }
        Check($"wcmv{bits}.avi", Avi("WCMV", width, height, bits, frames), minFrames: 4);
    }

    [Theory] [InlineData(8, 3)] [InlineData(8, 1)] [InlineData(10, 3)] [InlineData(10, 2)]
    public void M101(int bits, int field)
    {
        const int width = 72, height = 48;
        int stride = bits == 8 ? 2 * width + 16 : (width + 15) / 16 * 40;
        byte[][] f = [.. Enumerable.Range(0, 3).Select(i => new W().Noise(stride * height, i).Done())];
        Check($"m101-{bits}-{field}.avi", Avi("M101", width, height, 16, f, new W().L32(0, 0, bits, field, 0, stride).Done()), minFrames: 3);
    }

    [Theory] [InlineData(0)] [InlineData(1)]
    public void Rtv1(int flag)
    {
        const int width = 62, height = 46; // not a multiple of 4
        var frames = new byte[3][];
        for (int n = 0; n < frames.Length; n++)
        {
            var w = new W().Tag("DXT1").L32(flag, width, height);
            for (int b = 0; b < 16 * 12 + 8; b++)
                switch (b % 6)
                {
                    case 0: w.L16(1, 0xFFFF).Noise(48, b + n); break;
                    case 1: w.L16(0, 1 + b % 5); if (flag == 0) break; break;
                    case 2: w.L16(b * 100, b * 100); if (flag == 0) w.Noise(4, b); break;
                    default: w.Noise(8, b + n); break;
                }
            frames[n] = w.Noise(64).Done();
        }
        Check($"rtv1-{flag}.avi", Avi("RTV1", width, height, 32, frames), minFrames: 3);
    }

    [Fact]
    public void Arbc()
    {
        var frames = new byte[5][];
        for (int n = 0; n < frames.Length; n++)
        {
            var w = new W().Pad(8).L16(n == 3 ? 0 : 3);
            for (int s = 0; s < 3; s++)
            {
                w.Noise(6, s + n).B(n == 0 && s == 0 ? 0x1F : 7);
                foreach (int tile in n == 0 && s == 0 ? [1024, 256, 64, 16, 4] : new[] { 64, 16, 4 })
                {
                    int count = tile == 4 ? 60 : tile == 16 ? 10 : 2;
                    w.L16(count);
                    for (int i = 0; i < count; i++) w.B(tile > 64 ? 0 : i * 7 % (96 / tile + 1), tile > 64 ? i : i * 5 % (128 / tile + 1)).L16(tile > 64 ? 0xFFFF : i * 12345 + n);
                }
            }
            frames[n] = w.Done();
        }
        Check("arbc.avi", Avi("ARBC", 126, 94, 24, frames), minFrames: 4);
    }

    [Fact]
    public void Ylc()
    {
        // The packets are little-endian words. Counts of the symbols, Elias-gamma coded: all 1 except for a few, so that every code is short.
        var frames = new byte[3][];
        for (int n = 0; n < frames.Length; n++)
        {
            var bits = new StringBuilder();
            for (int t = 0; t < 4; t++)
                for (int x = 0; x < 256; x++)
                {
                    int v = 1 + (x * 31 + t + n) % 90, len = 31 - int.LeadingZeroCount(v + 1);
                    bits.Append('1', len).Append('0').Append(len == 0 ? "" : Convert.ToString(v + 1 - (1 << len), 2).PadLeft(len, '0'));
                }
            while (bits.Length % 32 != 0) bits.Append('0');
            var w = new W();
            for (int i = 0; i < bits.Length; i += 32) w.L32((int)Convert.ToUInt32(bits.ToString(i, 32), 2));
            byte[] table = w.Done();
            frames[n] = new W().Tag("YLC0").L32(0, 16, 16 + table.Length).Raw(table).Noise(64 * 48 * 5, n).Done();
        }
        Check("ylc.avi", Avi("YLC0", 64, 48, 16, frames), minFrames: 3);
    }

    [Theory] [InlineData("LZYV")] [InlineData("HUFY")]
    public void Mvha(string kind)
    {
        const int width = 64, height = 48;
        var frames = new byte[3][];
        for (int n = 0; n < frames.Length; n++)
        {
            // AV_RB32 is compared with MKTAG: the letters are stored in reverse order
            string stored = new([.. kind.Reverse()]);
            byte[] body;
            if (kind == "LZYV") body = Zlib(new W().Noise(width * height * 2, n).Done());
            else
            {
                var w = new W().B(0, 0, 0, 100 + n, 31); // first symbol, number of symbols - 1
                for (int i = 0; i < 32; i += 2) w.B((1 + i % 7) << 4 | (1 + i % 5));
                body = w.Noise(width * height * 3, n).Done();
            }
            frames[n] = new W().Tag(stored).L32(body.Length - 1).Raw(body).Done();
        }
        Check($"mvha-{kind}.avi", Avi("MVHA", width, height, 16, frames), minFrames: 3);
    }

    [Theory] [InlineData(8)] [InlineData(16)] [InlineData(32)]
    public void Rasc(int bits)
    {
        const int width = 64, height = 48;
        int bpp = bits / 8, stride = width * bpp;
        var frames = new byte[6][];
        var head = new W().L32(0x65, 0, width, height).Pad(46).L16(bits).Pad(72);
        if (bits == 8) head.Noise(1024);
        frames[0] = new W().Tag("KBND").Raw(Part("KFRM", head.Raw(Zlib(new W().Noise(2 * stride * height).Done())).Done())).Done();
        for (int n = 1; n < frames.Length; n++)
        {
            var d = new W();
            for (int left = 40 * bpp * 30 / 4, k = 0; left > 0; k++) // in units of 4 bytes
            {
                int run = Math.Min(left, 1 + (k * 7 + n) % 50);
                switch (k % 7)
                {
                    case 0: d.B(1, run * 4); break;
                    case 1: d.B(2, run * 4); break;
                    case 2: d.B(3, run * 4).Noise(run * 4, k); break;
                    case 3: d.B(7, run).Noise(4, k); break;
                    case 4: d.B(10, run); break;
                    case 5: d.B(12, run); break;
                    default: d.B(13, run).Noise(run * 4, k); break;
                }
                left -= run;
            }
            byte[] delta = d.Done(), moves = new W().L16(0, 4, 4, 30, 20, 20, 10, 0).L16(2, 0, 0, 10, 10, 0, 0, 0).L16(1, 40, 30, 50, 40, 0, 0, 0).Done();
            byte[] cursor = new W().B(1, 2, 3).Noise(3 * 7 * 9 - 3).Done();
            bool pack = n % 2 == 0;
            var w = new W().Tag("BNDL").Raw(Part("DLTA", new W().L32(0, 0, 0, delta.Length, 8, 5, 40, 30, 0, pack ? 1 : 0).Raw(pack ? Zlib(delta) : delta).Done()));
            w.Raw(Part("MOVE", new W().L32(0, 0, 3, 0, 0, pack ? 1 : 0).Raw(pack ? Zlib(moves) : moves).Done()));
            if (n == 2) w.Raw(Part("MOUS", new W().L32(0, 0, 7, 9, 0, 0, 0, cursor.Length).Raw(Zlib(cursor)).Done()));
            frames[n] = w.Raw(Part("MPOS", new W().L32(0, 0, n * 9, n * 5).Done())).Done();
        }
        Check($"rasc{bits}.avi", Avi("RASC", width, height, bits, frames), minFrames: 6);

        static byte[] Part(string tag, byte[] d) => new W().Tag(tag).L32(d.Length).Raw(d).Done();
    }

    [Fact]
    public void Vmix()
    {
        // Every slice: a DC stream and an AC stream of golomb codes that end exactly at the last block.
        const int width = 64, height = 48;
        var frames = new byte[3][];
        for (int n = 0; n < frames.Length; n++)
        {
            var dc = new W(); var ac = new W();
            for (int s = 0; s < 3; s++) { byte[] a = Slice(s + n, false), b = Slice(s + n, true); dc.L32(a.Length).Raw(a); ac.L32(b.Length).Raw(b); }
            frames[n] = new W().B(1, 92 + n * 3, 0).Raw(dc.Done()).Raw(ac.Done()).Done();
        }
        Check("vmix.avi", Avi("VMX1", width, height, 16, frames), minFrames: 0);

        static byte[] Slice(int seed, bool ac)
        {
            var r = new Random(seed); var all = new StringBuilder();
            for (int p = 0; p < 3; p++)
            {
                int n = (p == 0 ? 16 : 8) * (ac ? 64 : 1);
                while (n > 0)
                {
                    int v = r.Next(ac ? 3 : 12);
                    Golomb(all, v == 0 ? 0 : v * 2 - r.Next(2));
                    n--;
                    if (v == 0) { int run = r.Next(Math.Min(n, 40) + 1); Golomb(all, run); n -= run; }
                }
                while (all.Length % 8 != 0) all.Append('0');
            }
            var w = new W();
            for (int i = 0; i < all.Length; i += 8) w.B(Convert.ToInt32(all.ToString(i, 8), 2));
            return w.Done();
        }
        static void Golomb(StringBuilder b, int v) { string s = Convert.ToString(v + 1, 2); b.Append('0', s.Length - 1).Append(s); }
    }

    [Theory] [InlineData("MV30")] [InlineData("IMM4")]
    public void NoiseDecodesAlike(string tag)
    {
        byte[][] f = [.. Enumerable.Range(0, 6).Select(i => tag switch
        {
            "MV30" => new W().B(1 + i % 8, 1).L16(i % 3 == 0 ? 0 : 1, 32).Raw(i % 3 == 0 ? [] : new W().L16(4).Done()).Noise(64 * 48 * 8, i).Done(),
            "IMM4" => new W().L32(0, 0, 0x00000002, 0, 0, 0).L32(i % 2 == 0 ? 0x19781977 : 0x12250926).L32(0x00100010 + i).Noise(200000, i).Done(),
            _ => throw new ArgumentException(tag),
        })];
        Check($"noise-{tag}.avi", Avi(tag, 64, 48, 24, f, new byte[16]), minFrames: 0);
    }

    [Theory] [InlineData("v210x", "-f v210x -video_size 96x32")] [InlineData("bitpacked", "-f bitpacked -video_size 96x32 -pixel_format yuv422p10le")] [InlineData("uyvy", "-f bitpacked -video_size 96x32 -pixel_format uyvy422")]
    public void RawPackedVideo(string name, string args) => Check(name, new W().Noise(96 * 32 * 8).Done(), args, 2);

    [Fact]
    public void TargaY216()
    {
        // The samples have the size of BGRA: relabel a QuickTime file of raw video.
        byte[] mov = File.ReadAllBytes(Media("synthetic-bgra.mov", "-f lavfi -i testsrc2=s=64x48:r=10:d=0.5 -pix_fmt bgra -c:v rawvideo"));
        int at = mov.AsSpan().IndexOf("stsd"u8);
        "Y216"u8.CopyTo(mov.AsSpan(at + 16));
        Check("y216.mov", mov, minFrames: 5);
    }

    [Theory] [InlineData("a.bin")] [InlineData("plain.xb")] [InlineData("rle.xb")] [InlineData("font512.xb")] [InlineData("a.adf")] [InlineData("a.idf")]
    public void TextArt(string name)
    {
        byte[] text = new W().Noise(80 * 25 * 2).Done();
        byte[] pal = new W().Noise(48).Done(), font = new W().Noise(4096, 2).Done();
        foreach (ref byte b in pal.AsSpan()) b &= 63;
        byte[] rle = Rle();
        Check(name, name switch
        {
            "a.bin" => new W().Noise(160 * 50 * 2).Done(),
            "plain.xb" => new W().Tag("XBIN\x1A").L16(80, 25).B(16, 1).Raw(pal).Raw(text).Done(),
            "rle.xb" => new W().Tag("XBIN\x1A").L16(80, 25).B(16, 1 | 2 | 4).Raw(pal).Raw(font).Raw(rle).Done(),
            "font512.xb" => new W().Tag("XBIN\x1A").L16(80, 25).B(16, 1 | 2 | 4 | 16).Raw(pal).Raw(font).Raw(font).Raw(rle).Done(),
            "a.adf" => new W().B(1).Raw(new W().Noise(192).Done().Select(static b => (byte)(b & 63)).ToArray()).Raw(font).Raw(text).Done(),
            _ => new W().B(4, 0x31, 0x2e, 0x34, 0, 0, 0, 0, 0x4f, 0, 0x15, 0).Raw(Idf()).Raw(font).Raw(pal).Done(),
        }, name.EndsWith("xb") ? "-f xbin" : "");

        static byte[] Rle()
        {
            var w = new W();
            for (int left = 80 * 25, k = 0; left > 0; k++)
            {
                int n = Math.Min(left, 1 + k * 13 % 64);
                w.B((k & 3) << 6 | n - 1);
                switch (k & 3) { case 0: w.Noise(2 * n, k); break; case 1: case 2: w.Noise(1 + n, k); break; default: w.Noise(2, k); break; }
                left -= n;
            }
            return w.Done();
        }
        static byte[] Idf()
        {
            var w = new W();
            for (int left = 80 * 25, k = 0; left > 0; k++)
                if (k % 3 == 0) { int n = Math.Min(left, 5 + k); w.B(1, 0, n, 0).Noise(2, k); left -= n; }
                else { w.B(33 + k % 90, k); left--; }
            return w.Done();
        }
    }

    [Fact]
    public void MicrosoftPaint()
    {
        const int width = 60, height = 40;
        Check("v1.msp", Header("DanM").Noise(8 * height).Done());
        var rows = new W(); var sizes = new W();
        for (int y = 0; y < height; y++)
        {
            if (y % 9 == 4) { sizes.L16(0); continue; }
            sizes.L16(3 + 1 + 5);
            rows.B(0, 3, y * 6).B(5).Noise(5, y);
        }
        Check("v2.msp", Header("LinS").Raw(sizes.Done()).Raw(rows.Done()).Done());

        static W Header(string tag)
        {
            byte[] h = new W().Tag(tag).L16(width, height, 1, 1, 1, 1, width, height, 0, 0).L16(0, 0, 0).L16(0).Done();
            int sum = 0;
            for (int i = 0; i < 24; i += 2) sum ^= BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(i));
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(24), (ushort)sum);
            return new W().Raw(h);
        }
    }

    [Theory] [InlineData(1, "")] [InlineData(2, "")] [InlineData(3, "")] [InlineData(4, "")] [InlineData(8, "")] [InlineData(16, "")] [InlineData(24, "")] [InlineData(4, "STTT")] [InlineData(15, "TIMG")]
    [InlineData(1, "XIMG")] [InlineData(4, "XIMG")] [InlineData(8, "XIMG")] [InlineData(16, "XIMG")] [InlineData(24, "XIMG")] [InlineData(32, "XIMG")]
    public void Gem(int planes, string tag)
    {
        const int width = 64, height = 40;
        var extra = new W();
        if (tag == "STTT") extra.Tag(tag).B16(16).Noise(32);
        else if (tag == "TIMG") extra.Tag(tag).B16(0);
        else if (tag == "XIMG") { extra.Tag(tag).B16(0); if (planes <= 8) for (int i = 0; i < 3 << planes; i++) extra.B16(i * 317 % 1001); }
        byte[] e = extra.Done();
        var w = new W().B16(1, 8 + e.Length / 2, planes, 2, 1, 1, width, height).Raw(e);
        // literals, solid runs and patterns
        for (int left = width * height * planes / 8 + 64, k = 0; left > 0; k++)
            switch (k % 3)
            {
                case 0: w.B(0x80, 40).Noise(40, k); left -= 40; break;
                case 1: w.B((k & 1) << 7 | 9); left -= 9; break;
                default: w.B(0, 7).Noise(2, k); left -= 14; break;
            }
        Check($"gem{planes}{tag}.img", w.Done(), "-f gem_pipe");
    }
}
