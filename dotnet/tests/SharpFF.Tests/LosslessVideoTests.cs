using System.Buffers.Binary;
using SharpFF.Codec;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>FFV1, HuffYUV, Ut Video, MagicYUV, Lagarith, ZMBV, ASV and CineForm against the reference: decoded frames and encoded files must be identical.</summary>
public class LosslessVideoTests
{
    private const string Src = "-f lavfi -i testsrc2=s=180x122:r=25:d=0.12,noise=alls=6:allf=t -strict -2 ";

    private static string Clip(string name, string args) => Media("ll-" + name + ".avi", Src + args);

    /// <summary>Encodes a lossless source of the pixel format with both tools and compares the files.</summary>
    private static void SameEncode(string fmt, string args) =>
        AssertSame(Media($"ll-src-{fmt}.avi", Src + $"-pix_fmt {fmt} -c:v " + (fmt.StartsWith("gbr") ? "ffvhuff" : "ffv1")), args + " -f avi");

    [Theory]
    [InlineData("yuv420p", "-level 0 -g 2")]
    [InlineData("yuv420p", "-level 1 -coder 1 -context 1 -g 3")]
    [InlineData("yuv422p10le", "-level 3 -slices 4 -slicecrc 1 -g 1")]
    [InlineData("yuv420p16le", "-level 3 -coder 1 -slices 6 -slicecrc 0")]
    [InlineData("yuva444p", "-level 3 -coder 2 -context 1 -g 2")]
    [InlineData("bgr0", "-level 3 -coder 0")]
    [InlineData("bgra", "-level 3 -coder 1 -slices 9")]
    [InlineData("gray16le", "-level 1 -coder 1")]
    [InlineData("yuv410p", "-level 0 -coder 0")]
    [InlineData("yuv420p", "-strict -2 -level 4 -slices 4 -g 2")]
    public void Ffv1(string fmt, string args)
    {
        AssertSame(Clip($"ffv1-{fmt}{args.Replace(' ', '_')}", $"-pix_fmt {fmt} -c:v ffv1 {args}"));
        SameEncode(fmt, "-c:v ffv1 " + args);
    }

    [Theory]
    [InlineData("gbrp10le")]
    [InlineData("gbrp12le")]
    [InlineData("gbrap16le")]
    public void Ffv1Rgb(string fmt) => AssertSame(Clip("ffv1-" + fmt, $"-pix_fmt {fmt} -c:v ffv1 -level 3 -coder 1"));

    [Theory]
    [InlineData("huffyuv", "yuv422p", "left")]
    [InlineData("huffyuv", "yuv422p", "median")]
    [InlineData("huffyuv", "bgra", "plane")]
    [InlineData("ffvhuff", "yuv420p", "median")]
    [InlineData("ffvhuff", "yuv420p", "plane -flags +ilme -context 1")]
    [InlineData("ffvhuff", "yuv444p10le", "median")]
    [InlineData("ffvhuff", "yuv420p16le", "left")]
    [InlineData("ffvhuff", "gbrp", "median -context 1")]
    public void HuffYuv(string codec, string fmt, string pred)
    {
        string args = $"-c:v {codec} -pred {pred}";
        AssertSame(Clip($"{codec}-{fmt}{pred.Replace(' ', '_')}", $"-pix_fmt {fmt} {args}"));
        SameEncode(fmt, args);
    }

    [Theory]
    [InlineData("huffyuv", "left")]
    [InlineData("huffyuv", "plane")]
    [InlineData("ffvhuff", "plane -context 1")]
    public void HuffYuvRgb24(string codec, string pred) =>
        AssertSame(Media("ll-rgb24.mov", Src.Replace("-strict -2 ", "") + "-pix_fmt rgb24 -c:v rawvideo"), $"-c:v {codec} -pred {pred} -f avi");

    [Theory]
    [InlineData("yuv420p", "left")]
    [InlineData("yuv420p", "median -slices 5")]
    [InlineData("yuv422p", "none -slices 3")]
    [InlineData("yuv444p", "median")]
    [InlineData("gbrp", "median -slices 4")]
    [InlineData("gbrap", "left")]
    public void UtVideo(string fmt, string pred)
    {
        AssertSame(Clip($"ut-{fmt}{pred.Replace(' ', '_')}", $"-pix_fmt {fmt} -c:v utvideo -pred {pred}"));
        SameEncode(fmt, "-c:v utvideo -pred " + pred);
    }

    [Fact]
    public void UtVideoSingleSymbol() =>
        AssertSame(Media("ll-red.avi", "-f lavfi -i color=red:s=64x48:d=0.1 -pix_fmt yuv420p -c:v ffv1"), "-c:v utvideo -f avi");

    [Theory]
    [InlineData("yuv420p", "left")]
    [InlineData("yuv422p", "gradient -slices 3")]
    [InlineData("yuva444p", "median -slices 4")]
    [InlineData("gbrp", "gradient")]
    [InlineData("gray", "median")]
    public void MagicYuv(string fmt, string pred) =>
        AssertSame(Clip($"magic-{fmt}{pred.Replace(' ', '_')}", $"-pix_fmt {fmt} -c:v magicyuv -pred {pred}"));

    [Theory]
    [InlineData("pal8")]
    [InlineData("rgb555le")]
    [InlineData("rgb565le")]
    [InlineData("bgr0")]
    public void Zmbv(string fmt) => AssertSame(Clip("zmbv-" + fmt, $"-pix_fmt {fmt} -c:v zmbv -g 2"));

    [Theory]
    [InlineData("asv1", 1)]
    [InlineData("asv1", 12)]
    [InlineData("asv2", 1)]
    [InlineData("asv2", 12)]
    public void Asv(string codec, int q) => AssertSame(Clip($"{codec}-{q}", $"-c:v {codec} -qscale {q}"));

    [Theory]
    [InlineData("yuv422p10le", "film3+")]
    [InlineData("gbrp12le", "low")]
    [InlineData("gbrap12le", "film1")]
    [InlineData("bayer_rggb16le", "high")]
    public void CineForm(string fmt, string quality)
    {
        string path = Media($"ll-cfhd-{fmt}.avi", "-f lavfi -i testsrc2=s=176x122:r=25:d=0.12,noise=alls=6:allf=t " + $"-pix_fmt {fmt} -c:v cfhd -quality {quality}");
        AssertSame(path);
        // the encoder only writes progressive pictures: clear the flag
        byte[] file = File.ReadAllBytes(path);
        for (int at; (at = file.AsSpan().IndexOf("\0D\0\u0001"u8)) >= 0;) file[at + 3] = 0;
        AssertSameBytes(file);
    }

    private static void AssertSameBytes(byte[] file)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".avi");
        try
        {
            File.WriteAllBytes(path, file);
            AssertSame(path);
            VideoFuzz.Run(path, Fuzz);
        }
        finally { File.Delete(path); }
    }

    /// <summary>No encoder or sample writes the two frame (3D) transform: random coefficients.</summary>
    [Theory]
    [InlineData(1, 1, 10)]
    [InlineData(1, 0, 10)]
    [InlineData(3, 1, 12)]
    [InlineData(4, 1, 12)]
    [InlineData(3, 0, 12)]
    public void CineForm3D(int format, int progressive, int bits) =>
            AssertSameBytes(SyntheticVideo.CineForm3D(format, progressive, bits));

    [Theory]
    [InlineData("cfhd/cfhd_422.avi")]
    [InlineData("cfhd/cfhd_444.avi")]
    [InlineData("cfhd/cfhd_odd.mov")]
    [InlineData("utvideo/utvideo_rgb_64x48_int_gradient.avi")]
    [InlineData("utvideo/utvideo_rgb_64x48_int_median.avi")]
    [InlineData("utvideo/utvideo_rgba_gradient.avi")]
    [InlineData("utvideo/utvideo_rgba_single_symbol.avi")]
    [InlineData("utvideo/utvideo_yuv420_709_64x48_gradient.avi")]
    [InlineData("utvideo/utvideo_yuv420_709_64x48_int_gradient.avi")]
    [InlineData("utvideo/utvideo_yuv420_709_64x48_int_median.avi")]
    [InlineData("utvideo/utvideo_yuv422_median.avi")]
    [InlineData("utvideo/utvideo_yuv444_709_64x48_int_median.avi")]
    [InlineData("lagarith/lag-rgb24.avi")]
    [InlineData("lagarith/lag-rgb32.avi")]
    [InlineData("lagarith/lag-yuy2.avi")]
    [InlineData("lagarith/lag-yv12.avi")]
    [InlineData("lagarith/lagarith-red.avi")]
    [InlineData("lagarith/lagarith-1.3.27-black-frames-and-off-by-ones.avi")]
    [InlineData("zmbv/wc2_001-partial.avi")]
    [InlineData("zmbv/zmbv_16bit.avi")]
    public void FateSamples(string sample) => AssertSame(Fate(sample), "-map 0:v:0 -f framemd5");

    /// <summary>
    /// The 10 to 14 bit MagicYUV formats, the interlaced flag and the Ut Video pro and pack families have no encoder in the reference
    /// and no FATE samples: random packets with valid headers must still decode to the same pixels.
    /// </summary>
    [Theory]
    [InlineData("UQY0")]
    [InlineData("UQY2")]
    [InlineData("UQRG")]
    [InlineData("UQRA")]
    [InlineData("UMY2")]
    [InlineData("UMH4")]
    [InlineData("UMRG")]
    [InlineData("UMRA")]
    [InlineData("M8RG")]
    public void SyntheticPackets(string tag)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".avi");
        try
        {
            File.WriteAllBytes(path, SyntheticVideo.Create(tag));
            AssertSame(path);
            VideoFuzz.Run(path, Fuzz);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("ffv1a", "-pix_fmt yuv420p -c:v ffv1 -level 1 -coder 1 -g 2")]
    [InlineData("ffv1b", "-pix_fmt yuv420p10le -c:v ffv1 -level 3 -slices 4 -slicecrc 0 -coder 0")]
    [InlineData("ffv1c", "-pix_fmt bgra -c:v ffv1 -level 4 -slices 4 -slicecrc 0")]
    [InlineData("huffyuv", "-pix_fmt bgra -c:v huffyuv -pred plane")]
    [InlineData("ffvhuff", "-pix_fmt yuv420p10le -c:v ffvhuff -pred median -context 1")]
    [InlineData("utvideo", "-pix_fmt yuv420p -c:v utvideo -pred median -slices 3")]
    [InlineData("magicyuv", "-pix_fmt gbrp -c:v magicyuv -pred gradient -slices 3")]
    [InlineData("zmbv", "-pix_fmt pal8 -c:v zmbv -g 2")]
    [InlineData("zmbvraw", "-pix_fmt bgr0 -c:v zmbv -g 2 -compression_level 0")]
    [InlineData("cfhd422", "-s 64x48 -pix_fmt yuv422p10le -c:v cfhd")]
    [InlineData("cfhdbayer", "-s 64x48 -pix_fmt bayer_rggb16le -c:v cfhd")]
    [InlineData("asv1", "-c:v asv1")]
    [InlineData("asv2", "-c:v asv2")]
    public void Damaged(string name, string args) =>
        VideoFuzz.Run(Media($"ll-fuzz-{name}.avi", "-f lavfi -i testsrc2=s=66x50:r=25:d=0.2 -strict -2 " + args), Fuzz);

    [Theory]
    [InlineData("lagarith/lag-yv12.avi")]
    [InlineData("lagarith/lagarith-red.avi")]
    [InlineData("utvideo/utvideo_rgba_gradient.avi")]
    public void DamagedSamples(string sample) => VideoFuzz.Run(Fate(sample), Fuzz);

    private static readonly int Fuzz = int.TryParse(Environment.GetEnvironmentVariable("FUZZ"), out int n) ? n : 16;
}

/// <summary>Writes AVI files whose packets are random data behind valid headers.</summary>
internal static class SyntheticVideo
{
    private const int W = 70, H = 48;

    public static byte[] Create(string tag)
    {
        var rnd = new Random(tag.GetHashCode(StringComparison.Ordinal) & 0 | tag[2] * 256 + tag[3]);
        var packets = new List<byte[]>();
        byte[] ex = new byte[tag[1] == 'Q' ? 8 : 16];
        bool rgb = tag[2] == 'R';
        int planes = tag == "UMRA" || tag == "UQRA" ? 4 : 3, hs = !rgb && tag[3] != '4' ? 1 : 0, vs = tag[3] == '0' ? 1 : 0;
        if (tag[1] == 'Q')
            foreach (int pred in (int[])[0, 1])
                foreach (int slices in (int[])[1, 3, 7]) packets.Add(UtPro(rnd, planes, hs, vs, pred, slices));
        else if (tag[1] == 'M')
        {
            (ex[8], ex[9]) = (2, 4);
            for (int i = 0; i < 3; i++) packets.Add(UtPack(rnd, planes, hs, 5));
        }
        else
        {   // one format per file: the pixel format must not change
            for (int pred = 1; pred <= 3; pred++)
                foreach (byte flags in (byte[])[0, 2])
                    foreach (int raw in (int[])[0, 1]) packets.Add(Magic(rnd, 0x71, 3, 14, flags, pred, raw));
        }
        return Avi(tag, tag[0] == 'U' ? ex : [], packets);
    }

    private static byte[] Random(Random r, int n)
    {
        var b = new byte[n];
        r.NextBytes(b);
        return b;
    }

    /// <summary>Random code lengths that form a complete prefix code.</summary>
    private static byte[] Lengths(Random r, int count)
    {
        var q = new PriorityQueue<int, double>();
        q.Enqueue(0, 0);
        while (q.Count < count)
        {
            int l = q.Dequeue();
            for (int i = 0; i < 2; i++) q.Enqueue(l + 1, l + 1 - r.NextDouble() * 5);
        }
        var b = new byte[count];
        for (int i = 0; i < count; i++) b[i] = (byte)q.Dequeue();
        r.Shuffle(b);
        return b;
    }

    private static byte[] Le(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    private static byte[] UtPro(Random r, int planes, int hs, int vs, int pred, int slices)
    {
        var o = new List<byte>(Le((uint)((slices - 1) << 16 | pred << 8)));
        for (int p = 0; p < planes; p++)
        {
            bool c = p is 1 or 2;
            int n = (W >> (c ? hs : 0)) * (H >> (c ? vs : 0)) * 14 / 8 / slices + 80 & ~3;
            for (int s = 1; s <= slices; s++) o.AddRange(Le((uint)(n * s)));
            o.AddRange(Random(r, n * slices));
            o.AddRange(Lengths(r, 1024));
        }
        return [.. o];
    }

    private static byte[] UtPack(Random r, int planes, int hs, int slices)
    {
        var pixels = new List<byte[]>();
        var control = new List<byte[]>();
        for (int p = 0; p < planes; p++)
        {
            int w = 128 >> (p is 1 or 2 ? hs : 0); // the line size of the C buffers
            for (int s = 0; s < slices; s++)
            {
                int rows = H * (s + 1) / slices - H * s / slices;
                control.Add(Random(r, (3 * rows * w / 8 + 7) / 8));
                pixels.Add(Random(r, rows * w));
            }
        }
        byte[] a = [.. pixels.SelectMany(static x => x)], b = [.. control.SelectMany(static x => x)];
        return [1, 0, 0, 0, .. Le((uint)(a.Length + b.Length)), .. a, .. b, .. Le((uint)b.Length), .. pixels.Concat(control).SelectMany(static x => Le((uint)x.Length))];
    }

    private static byte[] Magic(Random r, byte format, int planes, int bits, byte flags, int pred, int raw)
    {
        const int SliceHeight = 16, Slices = H / SliceHeight;
        var tables = new List<byte>();
        for (int p = 0; p < planes; p++) tables.AddRange(Lengths(r, 1 << bits));
        var offsets = new List<byte>();
        var data = new List<byte>();
        int start = 36 - 32 + 4 * planes * Slices + 1 + planes * Slices + tables.Count;
        for (int i = 0; i < planes * Slices; i++)
        {
            offsets.AddRange(Le((uint)(start + data.Count)));
            data.AddRange([(byte)raw, (byte)pred, .. Random(r, W * SliceHeight * (bits + 2) / 8 + 64)]);
        }
        return [.. "MAGY"u8, .. Le(32), 7, format, 0, 1, flags, 0, 0, 0, .. Le(W), .. Le(H), .. Le(W), .. Le(SliceHeight), .. Le(0),
            .. offsets, (byte)planes, .. new byte[planes * Slices], .. tables, .. data];
    }

    /// <summary>Run, level, code and length of every code of a CineForm codebook, read from the C source.</summary>
    private static (int Run, int Level, uint Code, int Len)[] CfhdBook(string name)
    {
        string c = File.ReadAllText(Path.Combine(Reference.DotnetDir, "../libavcodec/cfhddata.c"));
        c = c[c.IndexOf(name + "[", StringComparison.Ordinal)..];
        c = c[..c.IndexOf("};", StringComparison.Ordinal)];
        var book = new List<(int, int, uint, int)>();
        uint code = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(c, @"\{\s*(\d+),\s*(\d+),\s*(\d+)\s*\}"))
        {
            int run = int.Parse(m.Groups[1].Value), level = int.Parse(m.Groups[2].Value), len = int.Parse(m.Groups[3].Value);
            bool signed = run != 0 && level != 0;
            if (signed) len++;
            for (int i = 0; i < (signed ? 2 : 1); i++, code += 1U << 32 - len) book.Add((run, i == 0 ? level : -level, code >> 32 - len, len));
        }
        return [.. book];
    }

    /// <summary>Groups of two frames in the 17 subband transform, every subband with random runs and levels.</summary>
    public static byte[] CineForm3D(int format, int progressive, int bits)
    {
        const int Width = 128, Height = 64;
        var r = new Random(format * 100 + progressive * 10 + bits);
        (int Run, int Level, uint Code, int Len)[][] books = [CfhdBook("table_9_vlc"), CfhdBook("table_18_vlc")];
        var packets = new List<byte[]>();
        for (int group = 0; group < 3; group++)
        {
            var o = new List<byte>();
            Tag(o, 1, 2, 10, 2, 12, 3, 14, 17, 20, Width, 21, Height, 84, format, 70, bits, 68, progressive);
            for (int c = 0; c < (format == 4 ? 4 : 3); c++)
            {
                int w = (format == 1 && c > 0 ? Width / 2 : Width) / 8, h = Height / 8;
                if (c > 0) Tag(o, 62, c);
                Tag(o, 51, 0, 27, w, 28, h, 4, 0x0f0f);
                for (int i = 0; i < w * h; i++) Be16(o, r.Next(100, 3500));
                ReadOnlySpan<byte> number = [1, 2, 3, 1, 2, 3, 1, 1, 2, 3, 1, 2, 3, 1, 2, 3];
                for (int band = 1; band <= 16; band++)
                {
                    int scale = band < 4 ? 1 : band < 11 ? 2 : 4, book = band == 7 ? 1 : r.Next(2);
                    Tag(o, 48, number[band - 1], 51, band, 41, w * scale, 42, h * scale, 53, r.Next(1, 13), 72, (band == 7 ? 0 : book) | r.Next(5) / 4 << 4, 52, r.Next(3) == 0 ? 5 : 3, 55, 0);
                    CfhdBand(o, r, books[book], h * scale * (w * scale + 7 & ~7));
                }
            }
            packets.Add([.. o]);
            var second = new List<byte>();
            Tag(second, 1, 1, 19, 2, 23, 1, 51, 0);
            packets.Add([.. second]);
        }
        return Avi("CFHD", [], packets, Width, Height);

        static void Tag(List<byte> o, params ReadOnlySpan<int> values)
        {
            foreach (int v in values) Be16(o, v);
        }
        static void Be16(List<byte> o, int v)
        {
            o.Add((byte)(v >> 8));
            o.Add((byte)v);
        }
    }

    private static void CfhdBand(List<byte> o, Random r, (int Run, int Level, uint Code, int Len)[] book, int left)
    {
        ulong acc = 0;
        int n = 0, start = o.Count;
        while (left > 0)
        {
            var e = book[r.Next(book.Length)];
            if (e.Run == 0 || e.Run > left || e.Run > 1 && r.Next(3) > 0 || Math.Abs(e.Level) > 12 && r.Next(20) > 0) continue;
            Put(e.Code, e.Len);
            left -= e.Run;
        }
        var end = Array.Find(book, static e => e.Run == 0);
        Put(end.Code, end.Len);
        Put(0, 7);
        while ((o.Count - start & 3) != 0) o.Add(0);

        void Put(uint code, int len)
        {
            acc = acc << len | code;
            for (n += len; n >= 8; n -= 8) o.Add((byte)(acc >> n - 8));
        }
    }

    private static byte[] Chunk(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> data) => [.. tag, .. Le((uint)data.Length), .. data, .. new byte[data.Length & 1]];

    private static byte[] Avi(string tag, byte[] extra, List<byte[]> packets, int width = W, int height = H)
    {
        byte[] four = [.. tag.Select(static c => (byte)c)];
        byte[] avih = [.. new uint[] { 40000, 0, 0, 0, (uint)packets.Count, 0, 1, 0, (uint)width, (uint)height, 0, 0, 0, 0 }.SelectMany(Le)];
        byte[] strh = [.. "vids"u8, .. four, .. new uint[] { 0, 0, 0, 1, 25, 0, (uint)packets.Count, 0, 0, 0, 0, (uint)(width | height << 16) }.SelectMany(Le)];
        byte[] strf = [.. Le((uint)(40 + extra.Length)), .. Le((uint)width), .. Le((uint)height), 1, 0, 24, 0, .. four, .. new byte[20], .. extra];
        byte[] strl = Chunk("LIST"u8, [.. "strl"u8, .. Chunk("strh"u8, strh), .. Chunk("strf"u8, strf)]);
        byte[] hdrl = Chunk("LIST"u8, [.. "hdrl"u8, .. Chunk("avih"u8, avih), .. strl]);
        byte[] movi = Chunk("LIST"u8, [.. "movi"u8, .. packets.SelectMany(static p => Chunk("00dc"u8, p))]);
        return Chunk("RIFF"u8, [.. "AVI "u8, .. hdrl, .. movi]);
    }
}
