using System.Buffers.Binary;
using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Differences between C and the translated code that a review of dotnet/tools/c2cs and of its runtime library found.</summary>
public class TranslatorReviewTests
{
    /// <summary>A file of these bytes: the same output as C, or an error in both.</summary>
    private static void Same(string name, byte[] data, string outArgs, string inArgs = "")
    {
        string file = Path.Combine(Path.GetTempPath(), $"c2cs-{Guid.NewGuid():N}-{name}");
        try
        {
            File.WriteAllBytes(file, data);
            string[] args = ["-hide_banner", "-nostdin", "-v", "quiet", .. inArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-i", file, .. outArgs.Split(' ')];
            var (code, output, _) = ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-threads", "1", .. args, "-"]);
            if (code != 0) { Assert.ThrowsAny<Exception>(() => Assert.NotEmpty(Net(file, outArgs, inArgs))); return; }
            Assert.NotEmpty(output);
            AssertSame(file, outArgs, inArgs);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Several files opened at once: the probe functions of a format share its scratch structures.</summary>
    [Fact]
    public void ProbesOnSeveralThreads()
    {
        byte[] data = Encoding.ASCII.GetBytes("-SE\noff: -\nalpha: 200+10/20 pink/40\nts: 150+5/30 300-4/10\nNOW off ->\n+0:00:01 alpha\n+0:00:02 ts ->\n+0:00:03 off\n");
        var (format, score) = SharpFF.Format.FormatRegistry.ProbeData(data);
        Assert.Equal("sbg", format?.Name);
        int wrong = 0;
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            for (int i = 0; i < 300; i++)
            {
                var (f, n) = SharpFF.Format.FormatRegistry.ProbeData(data);
                if (f != format || n != score) Interlocked.Increment(ref wrong);
            }
        })).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        Assert.Equal(0, wrong);
    }

    // ---- structures passed by value ----

    private sealed class BitWriter
    {
        private readonly List<byte> _bits = [];
        public void Put(int value, int n) { while (n-- > 0) _bits.Add((byte)(value >> n & 1)); }
        public void Ue(int v) { int n = 0; while (v + 1 >> n + 1 != 0) n++; Put(0, n); Put(v + 1, n + 1); }
        public void Se(int v) => Ue(v > 0 ? 2 * v - 1 : -2 * v);

        /// <summary>The bits, then ones, which are also golomb codes of 0, as little-endian 16 bit words.</summary>
        public byte[] Words(int padding)
        {
            for (int i = 0; i < padding || _bits.Count % 16 != 0; i++) _bits.Add(1);
            var d = new byte[_bits.Count / 8];
            for (int i = 0; i < _bits.Count; i++) d[i / 8 ^ 1] |= (byte)(_bits[i] << (7 - i % 8));
            return d;
        }
    }

    /// <summary>Intra pictures of the Nintendo DS codec MobiClip without coefficients: the prediction directions of each block, no residue.</summary>
    private static byte[] MobiClip(int width, int height, int frames, int seed, int modes)
    {
        var r = new Random(seed);
        var data = new MemoryStream();
        var offsets = new List<int>();
        for (int f = 0; f < frames; f++)
        {
            var b = new BitWriter();
            b.Put(0b100, 3);
            b.Put(r.Next(12, 50), 6);
            int[] pre = [.. Enumerable.Repeat(9, 24)];
            void Plane(int mode) { if (mode == 2) b.Se(r.Next(-60, 60)); }
            for (int y = 0; y < height; y += 16)
                for (int x = 0; x < width; x += 16)
                {
                    bool parts = r.Next(2) != 0;
                    b.Put(parts ? 1 : 0, 1);
                    b.Ue(0);
                    int m;
                    for (int k = 0; parts && k < 4; k++)
                    {
                        int i = (y + k / 2 * 8 & 12) | (x + k % 2 * 8) / 4 % 4, v = Math.Min(pre[i], i % 4 == 0 ? 9 : pre[i + 3]);
                        if (v == 9) v = 3;
                        m = r.Next(modes);
                        if (m == v) b.Put(1, 1); else { b.Put(0, 1); b.Put(m - (m > v ? 1 : 0), 3); }
                        pre[i + 4] = pre[i + 5] = pre[i + 8] = pre[i + 9] = m;
                        Plane(m);
                    }
                    if (!parts) { b.Put(m = r.Next(modes), 3); Plane(m); }
                    b.Put(m = r.Next(modes), 3);
                    Plane(m); Plane(m);
                }
            offsets.Add(52 + (int)data.Length);
            byte[] w = b.Words(4000);
            data.Write(Le((uint)w.Length << 14));
            data.Write(w);
        }
        return [.. "MODSN3\n\0"u8, .. Le((uint)frames, (uint)width, (uint)height, 25 << 24, 0, 0, 0, 0, 52 + (uint)data.Length, (uint)frames, 0),
            .. data.ToArray(), .. offsets.SelectMany(static (o, i) => Le((uint)i, (uint)o)), .. new byte[8]];
    }

    private static byte[] Le(params uint[] v)
    {
        var d = new byte[4 * v.Length];
        for (int i = 0; i < v.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4 * i), v[i]);
        return d;
    }

    /// <summary>pick_above() moves its copy of the block position up by one row; the caller's position must stay.</summary>
    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 8)]
    public void StructByValue(int seed, int modes) => Same("a.mods", MobiClip(64, 48, 6, seed, modes), "-f framecrc");

    // ---- lrint outside of the range of the result ----

    /// <summary>A pixel value far away, or an infinity, changes the scale of all others.</summary>
    [Theory]
    [InlineData(-32, double.PositiveInfinity, double.NegativeInfinity)]
    [InlineData(-64, double.PositiveInfinity, 3)]
    [InlineData(-32, double.NaN, 3)]
    [InlineData(-64, 1e300, -1e300)]
    [InlineData(-32, 1e30, 5)]
    public void Fits(int bits, double a, double b)
    {
        string head = string.Concat(new[] { "SIMPLE  =                    T", $"BITPIX  = {bits,20}", "NAXIS   =                    2", "NAXIS1  =                    4", "NAXIS2  =                    2", "END" }.Select(static s => s.PadRight(80)));
        byte[] data = [.. Encoding.ASCII.GetBytes(head.PadRight(2880)), .. new byte[2880]];
        double[] v = [0, 1, 2, a, 4, 5, b, 7];
        for (int i = 0; i < 8; i++)
            if (bits == -32) BinaryPrimitives.WriteSingleBigEndian(data.AsSpan(2880 + 4 * i), (float)v[i]);
            else BinaryPrimitives.WriteDoubleBigEndian(data.AsSpan(2880 + 8 * i), v[i]);
        Same("a.fits", data, "-f framecrc");
    }

    /// <summary>The sample rate of IRCAM files is a float.</summary>
    [Theory]
    [InlineData(44100f)]
    [InlineData(2.2e9f)]
    [InlineData(-3e9f)]
    [InlineData(5e9f)]
    [InlineData(1e20f)]
    [InlineData(float.NaN)]
    public void Ircam(float rate)
    {
        var d = new byte[1424];
        BinaryPrimitives.WriteUInt32LittleEndian(d, 0x64a30100);
        BinaryPrimitives.WriteSingleBigEndian(d.AsSpan(4), rate);
        BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(12), 2);
        for (int i = 1024; i < d.Length; i++) d[i] = (byte)(1 + (i & 1));
        Same("a.sf", d, "-f framecrc");
    }

    // ---- bit fields ----

    /// <summary>The size of an index entry has 30 bits.</summary>
    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(128)]
    public void BitField(int error) => AssertDamagedSame("jv/intro.jv", $"139:{error}", "-t 2 -c copy -f framecrc");

    // ---- sizeof ----

    /// <summary>C refuses a seek table of 2 GB, 16 bytes for each frame.</summary>
    [Theory]
    [InlineData(0x400000u)]
    [InlineData(0x8000000u)]
    [InlineData(0xFFFFFFFu)]
    [InlineData(0x10000000u)]
    [InlineData(0xFFFFFFFFu)]
    public void SizeOfStruct(uint frames)
    {
        byte[] d = File.ReadAllBytes(Fate("musepack/inside-mp7.mpc"))[..100000];
        int at = d.AsSpan().IndexOf("MP+"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(at + 4), frames);
        Same("a.mpc", d, "-t 1 -c copy -f framecrc");
    }

    // ---- number parsing ----

    /// <summary>strtod: hexadecimal numbers.</summary>
    [Theory]
    [InlineData("150+1e1/10")]
    [InlineData("150+0x10/10")]
    [InlineData("150+0x1.8p3/10")]
    public void Strtod(string tone) => Same("a.sbg", Encoding.ASCII.GetBytes($"-SE\na: {tone}\nNOW a\n+00:00:02 a\n"), "-t 1 -c copy -f framecrc", "-f sbg");

    /// <summary>av_strtod: a frame rate with an SI prefix or in hexadecimal digits.</summary>
    [Theory]
    [InlineData("0.02k")]
    [InlineData("0xF")]
    [InlineData(" 12.5")]
    public void AvStrtod(string rate)
    {
        byte[] d = File.ReadAllBytes(Fate("mv/posture.mv"))[..200000];
        var at = d.AsSpan(d.AsSpan().IndexOf("10.000000"u8), 9);
        at.Clear();
        Encoding.ASCII.GetBytes(rate, at);
        Same("a.mv", d, "-t 1 -c copy -f framecrc");
    }

    // ---- printf, ID3 tags of DSDIFF ----

    private static byte[] Chunk(string tag, params byte[][] parts)
    {
        byte[] d = [.. parts.SelectMany(static p => p)], h = new byte[12];
        Encoding.ASCII.GetBytes(tag, h);
        BinaryPrimitives.WriteInt64BigEndian(h.AsSpan(4), d.Length);
        return [.. h, .. d, .. new byte[d.Length & 1]];
    }

    /// <summary>A start time whose last number is above 2^31, and an ID3 tag in the property chunk.</summary>
    [Theory]
    [InlineData("-map_metadata:g 0:s:0 -fflags +bitexact -f ffmetadata")]
    [InlineData("-fflags +bitexact -f ffmetadata")]
    [InlineData("-c copy -f framecrc")]
    public void Dsdiff(string outArgs)
    {
        byte[] title = [.. "TIT2"u8, 0, 0, 0, 6, 0, 0, 0, .. "Title"u8], id3 = [.. "ID3"u8, 3, 0, 0, 0, 0, 0, (byte)title.Length, .. title];
        byte[] data = Chunk("FRM8", [.. "DSD "u8], Chunk("FVER", [1, 5, 0, 0]),
            Chunk("PROP", [.. "SND "u8], Chunk("FS  ", [0, 0x2b, 0x11, 0]), Chunk("CHNL", [0, 2, .. "SLFTSRGT"u8]), Chunk("CMPR", [.. "DSD \x0enot compressed\0"u8]),
                Chunk("ABSS", [0, 1, 2, 3, 0x80, 0, 0, 5]), Chunk("ID3 ", id3)),
            Chunk("DSD ", new byte[40000]));
        Same("a.dff", data, outArgs);
    }
}
