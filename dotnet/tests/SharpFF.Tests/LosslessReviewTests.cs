using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Differences between C and port that a side by side review of the lossless, picture and translated codecs found.</summary>
public class LosslessReviewTests
{
    private static string Stereo => Media("review-stereo.wav", "-f lavfi -i aevalsrc=exprs='0.3*sin(n/20)|0.2*sin(n/35)':s=48000:d=0.3 -c:a pcm_s16le");
    private static string Mono => Media("review-mono8.wav", "-f lavfi -i aevalsrc=exprs='0.3*sin(n/20)':s=8000:d=0.3 -c:a pcm_s16le");
    private static string Video => Media("review-testsrc.nut", "-f lavfi -i testsrc2=s=64x48:r=5:d=1 -pix_fmt yuv420p -c:v rawvideo");
    private static string Rgb => Media("review-testsrc-rgb.nut", "-f lavfi -i testsrc2=s=66x45:r=5:d=1 -pix_fmt rgb24 -c:v rawvideo");

    /// <summary>Ranges, names, expressions, suffixes and flag lists of private options: the same output as C, or an error in both.</summary>
    [Theory]
    [InlineData("a", "-c:a alac -min_prediction_order 0")]
    [InlineData("a", "-c:a alac -max_prediction_order max")]
    [InlineData("a", "-c:a flac -lpc_type -2")]
    [InlineData("a", "-c:a flac -lpc_type cholesky -lpc_passes 3/2")]
    [InlineData("a", "-c:a flac -ch_mode 4")]
    [InlineData("a", "-c:a flac -prediction_order_method log -exact_rice_parameters on")]
    [InlineData("a", "-c:a adpcm_ms -block_size 0x80")]
    [InlineData("a", "-c:a adpcm_ms -block_size 16")]
    [InlineData("a", "-c:a sbc -sbc_delay 0.001")]
    [InlineData("a", "-c:a sbc -sbc_delay 5ms -b:a 200k")]
    [InlineData("m", "-c:a g726 -code_size 6")]
    [InlineData("m", "-c:a g726 -code_size 2+1")]
    [InlineData("v", "-c:v ffv1 -level 2 -strict 1")]
    [InlineData("v", "-c:v ffv1 -level 4")]
    [InlineData("v", "-c:v ffv1 -level 3 -slicecrc 3")]
    [InlineData("v", "-c:v ffvhuff -pred 3")]
    [InlineData("v", "-c:v ffvhuff -pred median -flags +ilme+ildct")]
    [InlineData("v", "-c:v utvideo -pred gradient")]
    [InlineData("v", "-c:v utvideo -pred 3 -slices -1")]
    [InlineData("v", "-c:v roqvideo -quake3_compat off")]
    [InlineData("r", "-c:v tiff -compression_algo 8")]
    [InlineData("r", "-c:v tiff -compression_algo 9")]
    [InlineData("r", "-c:v png -pred 6")]
    [InlineData("r", "-c:v zlib -compression_level 3")]
    [InlineData("v", "-c:v gif -pix_fmt gray -gifflags -transdiff")]
    [InlineData("v", "-c:v gif -pix_fmt gray -gifflags +offsetting-transdiff")]
    [InlineData("v", "-c:v gif -pix_fmt gray -gifflags 1")]
    [InlineData("v", "-c:v gif -pix_fmt gray -gifflags nothing")]
    public void EncoderOptions(string input, string options)
    {
        string file = input switch { "a" => Stereo, "m" => Mono, "r" => Rgb, _ => Video };
        // zlib's own compressed data differs, its decoded contents do not
        string[] args = ["-v", "error", "-i", file, .. options.Split(' '), "-f", "null", "-"];
        bool ok = ExecAny(Path.Combine(RefDir, "ffmpeg"), args).Code == 0;
        if (!ok) Assert.Throws<SharpFFException>(() => Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(args)));
        else if (options.Contains("tiff") || options.Contains("zlib")) Assert.Equal(0, Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(args)));
        else AssertSame(file, options + " -f framecrc", options.Contains("roq") ? "-cpuflags 0" : ""); // the vector code of ELBG breaks ties in another order
    }

    [Theory]
    [InlineData("2.1")]
    [InlineData("7.1")]
    public void AlacLayouts(string layout) => AssertSame(Stereo, $"-af aformat=channel_layouts={layout} -c:a alac -f framecrc");

    /// <summary>Generic options reach translated decoders and the ones with a tolerance for missing data.</summary>
    [Theory]
    [InlineData("cvid/laracroft-cinepak-partial.avi", "-discard_damaged_percentage 0")]
    [InlineData("cvid/laracroft-cinepak-partial.avi", "-discard_damaged_percentage 100")]
    [InlineData("qtrle/Animation-Monochrome.mov", "-discard_damaged_percentage 0")]
    [InlineData("rscc/pip.avi", "-discard_damaged_percentage 0")]
    public void DiscardDamaged(string sample, string options) => AssertSame(Fate(sample), "-an -frames:v 30 -f framecrc", options);

    // ---------------------------------------------------------------- PNG

    private static byte[] Png(byte transfer, params (string Type, byte[] Data)[] chunks)
    {
        var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        void Chunk(string type, ReadOnlySpan<byte> data)
        {
            byte[] b = new byte[12 + data.Length];
            BinaryPrimitives.WriteInt32BigEndian(b, data.Length);
            Encoding.ASCII.GetBytes(type, b.AsSpan(4));
            data.CopyTo(b.AsSpan(8));
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8 + data.Length), ~Crc.Crc32IeeeLe.Update(~0u, b.AsSpan(4, 4 + data.Length)));
            ms.Write(b);
        }
        Chunk("IHDR", [0, 0, 0, 3, 0, 0, 0, 2, 8, 2, 0, 0, 0]);
        if (transfer != 0) Chunk("cICP", [9, transfer, 0, 1]);
        foreach (var (type, data) in chunks) Chunk(type, data);
        var z = new MemoryStream();
        using (var c = new ZLibStream(z, CompressionLevel.Optimal, true)) c.Write([0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1]);
        Chunk("IDAT", z.ToArray());
        if (!chunks.Any(static c => c.Type == "noEN")) Chunk("IEND", []);
        return ms.ToArray();
    }

    private static string Temp(string name, byte[] data)
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}-{name}");
        File.WriteAllBytes(path, data);
        return path;
    }

    private static byte[] Be16(params int[] v) { var b = new byte[2 * v.Length]; for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2 * i), (ushort)v[i]); return b; }

    public static TheoryData<string> PngNames => ["sTER0", "sTER1", "cLLI", "mDCV", "eXIf", "vlog"];

    private static byte[] PngCase(string name) => name switch
    {
        "sTER0" => Png(0, ("sTER", [0])),
        "sTER1" => Png(0, ("sTER", [1])),
        "cLLI" => Png(16, ("cLLI", [0, 152, 150, 128, 0, 61, 9, 0])),
        "mDCV" => Png(16, ("mDCV", [.. Be16(34000, 16000, 13250, 34500, 7500, 3000, 15635, 16450), 0, 152, 150, 128, 0, 0, 0, 50])),
        "eXIf" => Png(0, ("eXIf", "II*\0\u0008\0\0\0\u0001\0"u8.ToArray())),
        _ => Png(0, ("gAMA", [0, 0, 177, 143])),
    };

    private static string Probe(string file, string input, params string[] more)
    {
        string[] args = ["-v", "error", .. more, "-show_frames", "-of", "json", input];
        return Encoding.UTF8.GetString(file == "" ? RunProbe(args) : ExecAny(Path.Combine(RefDir, "ffprobe"), args).Output);
    }

    private static byte[] RunProbe(string[] args) => ExecAny("dotnet", [Path.Combine(AppContext.BaseDirectory, "sff.dll"), "probe", .. args]).Output;

    /// <summary>The chunks of stereo pictures, light levels and mastering display become side data, and the encoder writes them back.</summary>
    [Theory, MemberData(nameof(PngNames))]
    public void PngSideData(string name)
    {
        string path = Temp("s.png", PngCase(name)), copy = path + ".copy.png";
        try
        {
            string expected = Strip(Probe("ref", path), path);
            Assert.Equal(expected, Strip(Probe("", path), path));
            string[] args = ["-v", "error", "-i", path, "-c:v", "png", "-y", copy];
            if (ExecAny(Path.Combine(RefDir, "ffmpeg"), args).Code != 0) return;
            var chunks = Chunks(File.ReadAllBytes(copy));
            Assert.Equal(0, Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(args)));
            Assert.Equal(chunks, Chunks(File.ReadAllBytes(copy)));
        }
        finally { File.Delete(path); File.Delete(copy); }
    }

    private static string Strip(string json, string path) => json.Replace(path, "");

    /// <summary>Types and contents of all chunks but the picture data.</summary>
    private static List<string> Chunks(ReadOnlySpan<byte> d)
    {
        var l = new List<string>();
        for (d = d[8..]; d.Length >= 12;)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(d);
            string type = Encoding.ASCII.GetString(d.Slice(4, 4));
            l.Add(type == "IDAT" ? type : type + Convert.ToHexString(d.Slice(8, n)));
            d = d[(12 + n)..];
        }
        return l;
    }

    // ---------------------------------------------------------------- TIFF

    /// <summary>A TIFF writer: tags with their values as bytes of the file, and the strips or tiles.</summary>
    private sealed class Tiff(bool le)
    {
        private readonly SortedDictionary<int, (int Type, int Count, byte[] Data)> _tags = [];

        public Tiff Short(int tag, params int[] v) => Add(tag, 3, v.Length, v.SelectMany(x => Order(BitConverter.GetBytes((ushort)x))));
        public Tiff Long(int tag, params int[] v) => Add(tag, 4, v.Length, v.SelectMany(x => Order(BitConverter.GetBytes(x))));
        public Tiff Byte(int tag, params byte[] v) => Add(tag, 1, v.Length, v);
        public Tiff Text(int tag, string v) => Add(tag, 2, v.Length, Encoding.ASCII.GetBytes(v));
        public Tiff Ratio(int tag, params int[] v) => Add(tag, 5, v.Length / 2, v.SelectMany(x => Order(BitConverter.GetBytes(x))));
        public Tiff SignedRatio(int tag, params int[] v) => Add(tag, 10, v.Length / 2, v.SelectMany(x => Order(BitConverter.GetBytes(x))));
        public Tiff Real(int tag, params double[] v) => Add(tag, 12, v.Length, v.SelectMany(x => Order(BitConverter.GetBytes(x))));

        private Tiff Add(int tag, int type, int count, IEnumerable<byte> data) { _tags[tag] = (type, count, [.. data]); return this; }
        private byte[] Order(byte[] b) { if (!le) Array.Reverse(b); return b; }

        public byte[] Build(params byte[][] parts)
        {
            bool tiled = _tags.ContainsKey(0x142);
            Long(tiled ? 0x144 : 0x111, new int[parts.Length]).Long(tiled ? 0x145 : 0x117, [.. parts.Select(static p => p.Length)]);
            int at = 8 + 2 + 12 * _tags.Count + 4;
            var offsets = new int[parts.Length];
            var extra = new MemoryStream();
            for (int i = 0; i < parts.Length; i++) { offsets[i] = at + (int)extra.Length; extra.Write(parts[i]); }
            Long(tiled ? 0x144 : 0x111, offsets);
            var o = new MemoryStream();
            o.Write(le ? "II*\0"u8 : "MM\0*"u8);
            o.Write(Order(BitConverter.GetBytes(8)));
            o.Write(Order(BitConverter.GetBytes((ushort)_tags.Count)));
            foreach (var (tag, (type, count, data)) in _tags)
            {
                o.Write(Order(BitConverter.GetBytes((ushort)tag)));
                o.Write(Order(BitConverter.GetBytes((ushort)type)));
                o.Write(Order(BitConverter.GetBytes(count)));
                if (data.Length <= 4 && count <= 4) { o.Write(data); o.Write(new byte[4 - data.Length]); continue; }
                o.Write(Order(BitConverter.GetBytes(at + (int)extra.Length)));
                extra.Write(data);
            }
            o.Write(new byte[4]);
            extra.WriteTo(o);
            return o.ToArray();
        }
    }

    private const int W = 18, H = 10;

    private static Tiff Base(int bpp, bool le, bool bayer)
    {
        var t = new Tiff(le).Short(0x100, W).Short(0x101, H).Short(0x102, bpp).Short(0x103, 1).Short(0x106, bayer ? 32803 : 1).Short(0x115, 1).Short(0x116, H);
        return bayer ? t.Short(0x828D, 2, 2).Byte(0x828E, 1, 0, 2, 1) : t;
    }

    private static int Sample(int x, int y, int bpp) => (x / 5 + y) % 3 == 0 ? (x * 7919 + y * 104729) % (1 << bpp) : (x * 77 + y * 133) % (1 << bpp);

    private static byte[] Packed(int bpp, bool le)
    {
        var l = new List<byte>();
        for (int y = 0; y < H; y++)
        {
            if (bpp == 16) { for (int x = 0; x < W; x++) { int v = Sample(x, y, 16); l.AddRange(le ? [(byte)v, (byte)(v >> 8)] : [(byte)(v >> 8), (byte)v]); } continue; }
            ulong acc = 0;
            int n = 0;
            for (int x = 0; x < W; x++)
            {
                acc = acc << bpp | (uint)Sample(x, y, bpp);
                for (n += bpp; n >= 8; n -= 8) l.Add((byte)(acc >> (n - 8)));
            }
            if (n > 0) l.Add((byte)(acc << (8 - n)));
        }
        return [.. l];
    }

    /// <summary>A lossless JPEG of <paramref name="comps"/> interleaved components.</summary>
    private static byte[] LosslessJpeg(int w, int h, int comps, int bits, int predictor, Func<int, int, int> sample)
    {
        var o = new List<byte> { 0xFF, 0xD8 };
        void Segment(byte marker, params byte[] d) { o.AddRange([0xFF, marker, (byte)((d.Length + 2) >> 8), (byte)(d.Length + 2)]); o.AddRange(d); }
        Segment(0xC4, [0, 0, 0, 0, 0, 17, .. new byte[11], .. Enumerable.Range(0, 17).Select(static i => (byte)i)]); // 17 codes of 5 bits
        Segment(0xC3, [(byte)bits, 0, (byte)h, 0, (byte)w, (byte)comps, .. Enumerable.Range(1, comps).SelectMany(static i => new byte[] { (byte)i, 0x11, 0 })]);
        Segment(0xDA, [(byte)comps, .. Enumerable.Range(1, comps).SelectMany(static i => new byte[] { (byte)i, 0 }), (byte)predictor, 0, 0]);
        ulong acc = 0;
        int n = 0;
        void Put(int v, int count)
        {
            acc = acc << count | (uint)v;
            for (n += count; n >= 8; n -= 8) { byte b = (byte)(acc >> (n - 8)); o.Add(b); if (b == 0xFF) o.Add(0); }
        }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < comps; c++)
                {
                    int At(int dx, int dy) => sample((x - dx) * comps + c, y - dy);
                    int p = y == 0 ? x == 0 ? 1 << (bits - 1) : At(1, 0) : x == 0 ? At(0, 1) : predictor switch { 1 => At(1, 0), 4 => At(1, 0) + At(0, 1) - At(1, 1), _ => (At(1, 0) + At(0, 1)) >> 1 };
                    int d = (short)(sample(x * comps + c, y) - p), size = 32 - int.LeadingZeroCount(Math.Abs(d));
                    Put(size, 5);
                    if (size > 0) Put(d > 0 ? d : d + (1 << size) - 1, size);
                }
        if (n > 0) Put((1 << (8 - n)) - 1, 8 - n);
        o.AddRange([0xFF, 0xD9]);
        return [.. o];
    }

    private static Tiff Dng(int bpp, bool le, int levels)
    {
        var t = Base(bpp, le, true).Byte(0xC612, 1, 4, 0, 0);
        if (levels > 0) t.Ratio(0xC61A, 100, 10, 12, 1, 7, 1, 9, 2).Long(0xC61D, (1 << bpp) - 5);
        if (levels > 1) t.SignedRatio(0xC621, 6461, 10000, -907, 10000, -882, 10000, -4300, 10000, 12184, 10000, 2378, 10000, -819, 10000, 1944, 10000, 5931, 10000).Ratio(0xC627, 11, 10, 1, 1, 9, 10).Ratio(0xC629, 3127, 10000, 3290, 10000);
        if (levels > 2) t.Short(0xC618, [.. Enumerable.Range(0, 200).Select(static i => i * i / 2)]);
        return t;
    }

    private static void AssertTiff(byte[] data, string outArgs = "-f framecrc")
    {
        string path = Temp("x.tiff", data);
        try { AssertSame(path, outArgs); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(8, true), InlineData(10, true), InlineData(12, true), InlineData(12, false), InlineData(14, true), InlineData(16, true), InlineData(16, false)]
    public void BayerTiff(int bpp, bool le)
    {
        AssertTiff(Base(bpp, le, true).Build(Packed(bpp, le)));
        AssertTiff(Base(bpp, le, true).Long(0xC61D, (1 << bpp) * 3 / 4).Build(Packed(bpp, le)));
        for (int levels = 0; levels < 4; levels++) AssertTiff(Dng(bpp, le, levels).Build(Packed(bpp, le)));
    }

    /// <summary>JPEG compressed DNG files: two interleaved components, or one with two rows of the picture in a row.</summary>
    [Theory]
    [InlineData(10, 2, 1), InlineData(12, 2, 4), InlineData(14, 1, 7), InlineData(16, 2, 7), InlineData(16, 1, 4)]
    public void JpegDng(int bits, int comps, int predictor)
    {
        byte[] Tile(int tx, int ty, int w, int h) => comps == 2
            ? LosslessJpeg(w / 2, h, 2, bits, predictor, (x, y) => Sample(tx + x, ty + y, bits))
            : LosslessJpeg(w * 2, h / 2, 1, bits, predictor, (x, y) => Sample(tx + x % w, ty + 2 * y + x / w, bits));
        AssertTiff(Dng(bits, true, 1).Short(0x103, 7).Build(Tile(0, 0, W, H)));
        var t = Dng(bits, false, 2).Short(0x103, 7).Short(0x142, 10).Short(0x143, 6);
        AssertTiff(t.Build(Tile(0, 0, 10, 6), Tile(10, 0, comps == 2 ? 10 : 8, 6), Tile(0, 6, 10, comps == 2 ? 6 : 4), Tile(10, 6, comps == 2 ? 10 : 8, comps == 2 ? 6 : 4)));
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public void GeoTiff(bool le)
    {
        int[] keys =
        [
            1, 1, 2, 12, 1024, 0, 1, 1, 1026, 34737, 13, 0, 2048, 0, 1, 4326, 2050, 0, 1, 6326, 2054, 0, 1, 9102, 2057, 34736, 1, 0, 2061, 34736, 2, 1,
            3072, 0, 1, 32611, 3074, 0, 1, 32767, 3080, 0, 1, 7, 4099, 0, 1, 77, 5000, 0, 1, 1,
        ];
        string path = Temp("geo.tiff", Base(8, le, false).Text(0x10E, "text\0").Short(0x131, [.. Enumerable.Range(0, 20)]).Long(0x13B, 5).Byte(0x8773, [.. Enumerable.Range(0, 300).Select(static i => (byte)i)])
            .Real(0x830E, 0.5, 1 / 3.0, 0).Real(0x8482, 0, 0, 1e-7, 1e20, -4e6, 12.5).Short(0x87AF, keys).Real(0x87B0, 6378137, 298.257223563, 1e-9).Text(0x87B1, "WGS 84 / UTM|").Build(Packed(8, le)));
        try { Assert.Equal(Strip(Probe("ref", path), path), Strip(Probe("", path), path)); }
        finally { File.Delete(path); }
    }

    // ---------------------------------------------------------------- decoders

    [Theory]
    [InlineData("gif/m4nb.gif", "-trans_color 0xffffffff")]
    [InlineData("gif/m4nb.gif", "-trans_color max")]
    [InlineData("tiff/lzw_rgbf32le.tif", "-page 1")]
    [InlineData("mjpeg/mjpeg_field_order.avi", "-extern_huff 1")]
    public void DecoderOptions(string sample, string options) => AssertSame(Fate(sample), "-an -frames:v 5 -f framecrc", options);

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("auto")]
    public void RawVideoFieldOrder(string top) => AssertSame(Video, "-vf showinfo -f framecrc", "-top " + top);

    /// <summary>RLE codes of msrledec.c in a BMP file: also whole pixels of 3 or 4 bytes, and depths that C only reports.</summary>
    [Theory]
    [InlineData(1, 1, 5)]
    [InlineData(8, 1, 5)]
    [InlineData(8, 1, -5)]
    [InlineData(24, 1, 5)]
    [InlineData(24, 2, -5)]
    [InlineData(32, 1, 5)]
    [InlineData(32, 1, -5)]
    public void BmpRle(int depth, int compression, int height)
    {
        int bytes = Math.Max(depth / 8, 1), colors = depth <= 8 ? 1 << depth : 0;
        byte next = 1;
        byte[] Pixels(int n) { var b = new byte[n * bytes]; foreach (ref byte v in b.AsSpan()) v = next += 37; return b; }
        List<byte> d = [];
        for (int y = 0; y < 5; y++)
        {
            d.AddRange([(byte)(3 + y), .. Pixels(1), 0, 4, .. Pixels(4)]);
            if (y == 2) d.AddRange([0, 2, 1, 1]); else if (y < 4) d.AddRange([0, 0]);
        }
        d.AddRange([0, 1]);
        int offset = 54 + 4 * colors;
        var f = new byte[offset + d.Count];
        "BM"u8.CopyTo(f);
        int[] header = [f.Length, 0, offset, 40, 13, height, 1 | depth << 16, compression, d.Count];
        for (int i = 0; i < header.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(2 + 4 * i), header[i]);
        for (int i = 54; i < offset; i++) f[i] = (byte)(i * 29);
        d.CopyTo(f, offset);
        string file = Temp($"rle{depth}.bmp", f);
        AssertSame(file, "-f framecrc");
        File.Delete(file);
    }

    /// <summary>A zlib stream that breaks off in an error leaves the rows before it, and an LZW line the pixels before it.</summary>
    [Theory]
    [InlineData("apng/clock.png", 0.3)]
    [InlineData("apng/alogo.png", 0.2)]
    [InlineData("tiff/lzw_rgbaf32le.tif", 0.4)]
    [InlineData("tiff/lzw_rgbf32le.tif", 0.1)]
    public void DamagedPictures(string sample, double at)
    {
        var b = File.ReadAllBytes(Fate(sample));
        for (int i = (int)(b.Length * at), k = 0; k < 4 && i + 3 < b.Length; k++, i += 211) b[i] ^= 0x5A;
        string file = Temp("damaged" + Path.GetExtension(sample), b);
        AssertSame(file, "-f framecrc");
        File.Delete(file);
    }

    /// <summary>Numbers of colours behind the table, which the first version of the port did not survive.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    [InlineData(3)]
    public void DamagedTiertexSeq(int seed)
    {
        var b = File.ReadAllBytes(Fate("tiertex-seq/Gameover.seq"));
        var random = new Random(seed);
        for (int i = 0; i < 400; i++) b[random.Next(6144, b.Length)] = (byte)random.Next(256);
        string file = Temp("damaged.seq", b);
        AssertSame(file, "-max_error_rate 1 -map 0:v -f framecrc");
        File.Delete(file);
    }

    /// <summary>Planes that the subsampling leaves without rows or columns.</summary>
    [Theory]
    [InlineData("yuv440p")]
    [InlineData("yuv422p10le")]
    [InlineData("yuva422p16le")]
    public void HuffYuvOnePixel(string format) =>
        AssertSame(Media("review-testsrc.nut", "-f lavfi -i testsrc2=s=64x48:r=5:d=1 -pix_fmt yuv420p -c:v rawvideo"),
            $"-vf crop=1:1:exact=1,setsar=1,format={format} -sws_flags accurate_rnd+bitexact -c:v ffvhuff -strict -2 -f framecrc");

    /// <summary>The formats, rates and layouts that the C encoders list decide what an encoder is given, in this order.</summary>
    [Fact]
    public void EncoderConfigurations()
    {
        List<string> bad = [];
        foreach (var e in CodecRegistry.Encoders)
        {
            string help = ExecAny(Path.Combine(RefDir, "ffmpeg"), "-hide_banner", "-h", "encoder=" + e.Name).Output is { } o ? Encoding.UTF8.GetString(o) : "";
            if (!help.Contains("Encoder " + e.Name + " ")) continue; // of the second reference build
            string C(string what) => help.Split('\n').FirstOrDefault(l => l.Contains("Supported " + what + ":")) is { } l ? l[(l.IndexOf(':') + 1)..].Trim() : "";
            void Check(string what, IEnumerable<string>? port)
            {
                string p = string.Join(' ', port ?? []), c = C(what);
                if (p != c) bad.Add($"{e.Name} {what}: C '{c}' port '{p}'");
            }
            Check("pixel formats", e.PixelFormats?.Select(static f => PixelFormats.GetName(f)));
            Check("sample formats", e.SampleFormats?.Select(static f => f.Name));
            Check("sample rates", e.SampleRates?.Select(static r => r.ToString()));
            Check("channel layouts", e.ChannelLayouts?.Select(static l => l.ToString()));
            Check("framerates", e.FrameRates?.Select(static r => $"{r.Num}/{r.Den}"));
        }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    /// <summary>An AVI file with a tag that nobody knows and random packets.</summary>
    private static byte[] UnknownAvi(int channels, int width, int height, int block, int bits, int seed)
    {
        var random = new Random(seed);
        using var o = new MemoryStream();
        using var w = new BinaryWriter(o, Encoding.Latin1);
        long Open(string id, string type = "") { w.Write(id.AsSpan()); w.Write(0); w.Write(type.AsSpan()); return o.Position - type.Length; }
        void Close(long at) { int n = (int)(o.Position - at); if ((n & 1) != 0) w.Write((byte)0); long end = o.Position; o.Position = at - 4; w.Write(n); o.Position = end; }
        void Ints(params int[] v) { foreach (int x in v) w.Write(x); }
        void Shorts(params int[] v) { foreach (int x in v) w.Write((short)x); }
        bool audio = channels > 0;
        const int Packets = 16;
        long riff = Open("RIFF", "AVI "), hdrl = Open("LIST", "hdrl"), c = Open("avih");
        Ints(40000, 0, 0, 0x10, Packets, 0, 1, 1 << 20, width, height, 0, 0, 0, 0);
        Close(c);
        long strl = Open("LIST", "strl");
        c = Open("strh", audio ? "auds" : "vids");
        Ints(audio ? 0 : 0x5859, 0, 0, 0, 1, audio ? 8000 : 25, 0, 40, 4096, 0, 0, 0, 0);
        Close(c);
        c = Open("strf");
        if (audio) { Shorts(0x7abc, channels); Ints(8000, 16000); Shorts(block, bits, 0); }
        else { Ints(40, width, height); Shorts(1, 24); Ints(0x58595a51, 0, 0, 0, 0, 0); }
        Close(c);
        Close(strl);
        Close(hdrl);
        long movi = Open("LIST", "movi");
        for (int i = 0; i < Packets; i++)
        {
            c = Open(audio ? "00wb" : "00dc");
            var d = new byte[block];
            random.NextBytes(d);
            if (i % 3 == 1) d.AsSpan().Fill(0xFF);
            w.Write(d);
            Close(c);
        }
        Close(movi);
        Close(riff);
        return o.ToArray();
    }

    /// <summary>
    /// A decoder given with -c for a stream without a codec id; random data takes G.729 to the limits of its sums, which
    /// saturate. Frames that a decoder gives together with an error have no best effort time stamp.
    /// </summary>
    [Theory]
    [InlineData("-c:a g729", 1, 0, 0, 200)]
    [InlineData("-c:a acelp.kelvin", 1, 0, 0, 220)]
    [InlineData("-c:a acelp.kelvin", 2, 0, 0, 440)]
    [InlineData("-c:a g726le", 2, 0, 0, 512)]
    [InlineData("-c:a g726", 1, 0, 0, 256)]
    [InlineData("-c:v clearvideo", 0, 64, 48, 900)]
    [InlineData("-c:v imm4", 0, 64, 48, 900)]
    public void ForcedDecoders(string decoder, int channels, int width, int height, int block)
    {
        for (int seed = 1; seed <= 3; seed++)
        {
            string file = Temp("forced.avi", UnknownAvi(channels, width, height, block, decoder.Contains("g726") ? 4 : 16, seed));
            AssertSame(file, "-f framecrc", decoder + " -max_error_rate 1");
            File.Delete(file);
        }
    }

    /// <summary>A caption line whose first word is damaged gives a packet without data, which is not the end of the stream.</summary>
    [Fact]
    public void EmptyCaptionPacket()
    {
        string file = Temp("empty.scc", Encoding.ASCII.GetBytes("""
            Scenarist_SCC V1.0

            00:00:01:00	9420 9420 9454 9454 c2d5 52ce 20c8 4552 942c 942c 942f 942f

            00:00:02:00	80 1370 1370 d3c8

            00:00:03:00	9420 9420 9452 9452 5745 20c8 c1d6 4520 942c 942c 942f 942f

            """.ReplaceLineEndings("\n")));
        AssertSame(file, "-c:s srt -f framecrc");
        AssertSame(file, "-c:s ass -f framecrc", "-real_time 1");
        File.Delete(file);
    }

    /// <summary>The chunks for side data in the header: the same in PNG and APNG files of C and port.</summary>
    [Theory]
    [InlineData("png", "image2")]
    [InlineData("apng", "apng")]
    public void PngHeaderChunks(string encoder, string format)
    {
        byte[] profile = new byte[132], data;
        profile[3] = 132;
        "acsp"u8.CopyTo(profile.AsSpan(36));
        using (var o = new MemoryStream())
        {
            o.Write("\x89PNG\r\n\x1a\n"u8.ToArray().AsSpan(1)); // the first character is two bytes in UTF-8
            byte[] before = [0x89, .. o.ToArray().AsSpan(1)];
            o.SetLength(0);
            o.Write(before);
            static byte[] Deflate(byte[] d)
            {
                var z = new MemoryStream();
                using (var c = new ZLibStream(z, CompressionLevel.Optimal)) c.Write(d);
                return z.ToArray();
            }
            void Chunk(string type, byte[] d)
            {
                byte[] body = [.. Encoding.ASCII.GetBytes(type), .. d];
                Span<byte> n = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(n, d.Length);
                o.Write(n);
                o.Write(body);
                uint crc = 0xFFFFFFFF;
                foreach (byte b in body) { crc ^= b; for (int k = 0; k < 8; k++) crc = crc >> 1 ^ (crc & 1) * 0xEDB88320; }
                BinaryPrimitives.WriteUInt32BigEndian(n, ~crc);
                o.Write(n);
            }
            Chunk("IHDR", [0, 0, 0, 16, 0, 0, 0, 8, 8, 2, 0, 0, 0]);
            Chunk("sTER", [1]);
            Chunk("cLLI", [0, 0x98, 0x96, 0x80, 0, 0x3D, 9, 0]);
            Chunk("mDCV", [0x8A, 0x48, 0x39, 8, 0x21, 0x34, 0x9B, 0xAA, 0x19, 0x96, 8, 0xFC, 0x3D, 0x13, 0x40, 0x42, 0, 0x98, 0x96, 0x80, 0, 0, 0, 0x32]);
            Chunk("iCCP", [.. "my name\0\0"u8, .. Deflate(profile)]);
            Chunk("eXIf", [.. "II*\0"u8, 8, 0, 0, 0, 1, 0, 15, 1, 2, 0, 4, 0, 0, 0, .. "abc\0"u8, 0, 0, 0, 0]);
            Chunk("IDAT", Deflate(new byte[8 * 49]));
            Chunk("IEND", []);
            data = o.ToArray();
        }
        string file = Temp("chunks.png", data), c = file + ".c.png", port = file + ".port.png";
        string[] Args(string output) => ["-v", "error", "-y", "-i", file, "-bitexact", "-c:v", encoder, "-f", format, output];
        FFmpeg(Args(c));
        Assert.Equal(0, Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(Args(port))));
        static string Chunks(string name)
        {
            var b = File.ReadAllBytes(name);
            var text = new StringBuilder();
            for (int p = 8; p < b.Length;)
            {
                int n = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(p));
                string type = Encoding.ASCII.GetString(b, p + 4, 4);
                // zlib's own compressed data differs
                text.Append(type).Append(type is "IDAT" ? "" : Convert.ToHexString(b.AsSpan(p + 8, type is "iCCP" ? 9 : n))).Append('\n');
                p += 12 + n;
            }
            return text.ToString();
        }
        string expected = Chunks(c);
        Assert.Contains("mDCV", expected);
        Assert.Equal(expected, Chunks(port));
        foreach (string f in (string[])[file, c, port]) File.Delete(f);
    }

    /// <summary>Every codec id for which C has a parser has one here.</summary>
    [Fact]
    public void AllParsers()
    {
        List<string> missing = [];
        foreach (string f in Directory.GetFiles(Path.Combine(DotnetDir, "..", "libavcodec"), "*.c"))
        {
            string text = File.ReadAllText(f);
            for (int at = text.IndexOf("PARSER_CODEC_LIST("); at >= 0; at = text.IndexOf("PARSER_CODEC_LIST(", at + 1))
                foreach (string id in text[(at + 18)..text.IndexOf(')', at)].Split(','))
                {
                    string name = id.Trim()["AV_CODEC_ID_".Length..] switch { "DVD_NAV" => "DVD_NAV_PACKET", "RADIANCE_HDR" => "HDR", var n => n };
                    CodecId codec = Enum.GetValues<CodecId>().First(v => v.ToString().Replace("_", "").Equals(name.Replace("_", ""), StringComparison.OrdinalIgnoreCase));
                    if (ParserRegistry.Create(codec) is null) missing.Add($"{Path.GetFileName(f)}: {codec}");
                }
        }
        Assert.True(missing.Count == 0, string.Join(", ", missing));
    }

    /// <summary>A WAV file in the format 0x0350, whose packets only the parser can find.</summary>
    [Fact]
    public void Misc4InWav()
    {
        var random = new Random(7);
        var f = new byte[46 + 4000];
        "RIFF\0\0\0\0WAVEfmt "u8.CopyTo(f);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(4), f.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(16), 18);
        (f[20], f[21], f[22], f[32], f[34]) = (0x50, 3, 1, 1, 4);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(24), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(28), 8000);
        "data"u8.CopyTo(f.AsSpan(38));
        BinaryPrimitives.WriteInt32LittleEndian(f.AsSpan(42), f.Length - 46);
        random.NextBytes(f.AsSpan(46));
        for (int i = 46; i + 4 < f.Length; i += 100 + random.Next(150)) BinaryPrimitives.WriteInt32BigEndian(f.AsSpan(i), 0x2b2);
        string file = Temp("misc4.wav", f);
        AssertSame(file, "-c copy -f framecrc");
        AssertSame(file, "-max_error_rate 1 -f framecrc");
        File.Delete(file);
    }

    /// <summary>A header of DVD-Audio PCM that is shorter than its fields is an error.</summary>
    [Fact]
    public void ShortDvdAudioHeaders()
    {
        var avi = UnknownAvi(2, 0, 0, 304, 16, 1);
        int packet = 0;
        for (int i = 0; i + 20 < avi.Length; i++)
            if (avi.AsSpan(i).StartsWith("00wb"u8))
            {
                // header length, 16 bits, 48 kHz, type 1, two channels
                ((byte[])[0, 0, (byte)(packet++ * 3), 0, 8, 0, 0x0F, 0x0F, 0, 1, 0x80]).CopyTo(avi, i + 8);
                i += 300;
            }
        string file = Temp("dvda.avi", avi);
        AssertSame(file, "-f framecrc", "-c:a pcm_dvda -max_error_rate 1");
        File.Delete(file);
    }

    /// <summary>A stream of Panasonic pictures is cut by its parser.</summary>
    [Fact]
    public void Rw2Pipe()
    {
        using var o = new MemoryStream();
        var random = new Random(3);
        for (int k = 0; k < 3; k++)
        {
            var f = new byte[62 + 500 + 100 * k];
            random.NextBytes(f.AsSpan(62));
            ((byte[])[(byte)'I', (byte)'I', (byte)'U', 0, 8, 0, 0, 0, 4, 0]).CopyTo(f, 0);
            for (int t = 0; t < 4; t++)
            {
                (f[10 + 12 * t], f[12 + 12 * t], f[14 + 12 * t]) = (((byte[])[2, 3, 9, 10])[t], 3, 1);
                f[18 + 12 * t] = ((byte[])[64, 48, 2, 12])[t];
            }
            o.Write(f);
        }
        string file = Temp("pictures.rw2", o.ToArray());
        AssertSame(file, "-c copy -f framecrc", "-f rw2_pipe");
        File.Delete(file);
    }

    /// <summary>The same decoders as in C accept a stream without a number of channels.</summary>
    [Fact]
    public void ChannelConfiguration()
    {
        List<string> wrong = [];
        foreach (var d in CodecRegistry.Decoders.Where(static d => CodecDescriptors.TryGet(d.Id) is { Type: MediaType.Audio }))
        {
            string help = System.Text.Encoding.UTF8.GetString(FFmpeg("-hide_banner", "-h", "decoder=" + d.Name));
            if (!help.Contains("General capabilities")) continue; // not in this build
            if (help.Contains(" chconf") != d.FindsChannels) wrong.Add(d.Name);
        }
        Assert.True(wrong.Count == 0, string.Join(", ", wrong));
    }

    [Theory]
    [InlineData(6, "on2avc")]
    [InlineData(6, "cook")]
    public void UnsupportedChannels(int channels, string decoder)
    {
        string file = Temp($"{decoder}-channels.avi", UnknownAvi(channels, 0, 0, 304, 16, 1));
        string[] args = ["-v", "error", "-max_error_rate", "1", "-c:a", decoder, "-i", file, "-f", "framecrc", "-"];
        int expected = ExecAny(Path.Combine(RefDir, "ffmpeg"), args).Code;
        Assert.NotEqual(0, expected);
        Assert.Equal(expected, ExecAny("dotnet", [Path.Combine(AppContext.BaseDirectory, "sff.dll"), .. args]).Code);
        File.Delete(file);
    }
}
