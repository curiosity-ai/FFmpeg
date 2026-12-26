namespace SharpFF.Tests;

/// <summary>VP4 to VP6, SVQ1, SVQ3, H.261, IPU and CAVS against the reference decoders.</summary>
public class LegacyVideoTests
{
    private static void Check(string file, int variants)
    {
        Reference.AssertSame(file, "-map 0:v:0 -f framecrc");
        VideoFuzz.Run(file, variants);
    }

    [Theory]
    [InlineData("vp4/KTkvw8dg1J8.avi")]
    [InlineData("vp5/potter512-400-partial.avi")]
    [InlineData("vp6/interlaced32x32.avi")]
    [InlineData("vp6/interlaced32x64.avi")]
    [InlineData("flash-vp6/300x180-Scr-f8-056alpha.flv")]
    [InlineData("flash-vp6/300x180-Scr-f8-056alpha.mov")]
    public void On2(string name) => Check(Reference.Fate(name), 8);

    [Theory]
    [InlineData("THX_logo")]
    [InlineData("SmallRing")]
    public void ElectronicArtsVp6(string name) =>
        Check(Reference.Media($"legacy-{name}.avi", $"-i {Reference.Fate($"ea-vp6/{name}.vp6")} -map 0:v:0 -c copy"), 4);

    [Theory]
    [InlineData("svq1/ct_ending_cut.mov")]
    [InlineData("svq1/marymary-shackles.mov")]
    [InlineData("svq3/svq3_watermark.mov")]
    [InlineData("svq3/Vertical400kbit.sorenson3.mov")]
    public void Sorenson(string name) => Check(Reference.Fate(name), 8);

    [Fact]
    public void Svq3MissingReferences() => Reference.AssertSame(Reference.Fate("svq3/svq3_decoding_regression.mov"), "-map 0:v:0 -f framecrc", "-ignore_editlist 1");

    [Theory]
    [InlineData("352x288", 3)]
    [InlineData("352x288", 20)]
    [InlineData("176x144", 3)]
    [InlineData("176x144", 12)]
    public void H261(string size, int q)
    {
        string f = Reference.Media($"legacy-{size}-{q}.h261", $"-f lavfi -i testsrc2=s={size}:r=30000/1001,noise=alls=12:allf=t -t 2 -c:v h261 -qscale {q}");
        Check(f, 8);
        Reference.AssertSame(f, "-c copy -f framecrc");
        Reference.AssertSame(f, "-c copy -f h261");
    }

    [Theory]
    [InlineData("bunny.mp4")]
    [InlineData("avsplus-1080i-testcard.ts")]
    [InlineData("avsplus-awq-qp-clip.ts")]
    [InlineData("avsplus-user-data.ts")]
    [InlineData("guangdian-aec-cif.avs")]
    [InlineData("guangdian-aec-field.avs")]
    [InlineData("jizhun-field-cesi.avs")]
    [InlineData("jizhun-lowdelay-broadcom.avs")]
    public void Cavs(string name) => Check(Reference.Fate("cavs/" + name), 4);

    [Fact]
    public void CavsProgramStream() => Reference.AssertSame(Reference.Fate("cavs/cavs.mpg"), "-map 0:v:0 -f framecrc");

    [Fact]
    public void Svq1Encoded() =>
        Check(Reference.Media("legacy-svq1.mov", "-f lavfi -i testsrc2=s=324x244:r=25,noise=alls=8:allf=t -t 2 -c:v svq1 -g 12"), 8);

    /// <summary>There is neither a sample nor an encoder: random pictures for every combination of the header flags.</summary>
    [Fact]
    public void Ipu()
    {
        string f = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ipu");
        try
        {
            File.WriteAllBytes(f, WriteIpu(48, 40));
            Reference.AssertSame(f);
            Reference.AssertSame(f, "-c copy -f framecrc");
            VideoFuzz.Run(f);
        }
        finally { File.Delete(f); }
    }

    private static byte[] WriteIpu(int width, int height)
    {
        ReadOnlySpan<(int Code, int Bits)> lum = [(4, 3), (0, 2), (1, 2), (5, 3), (6, 3), (14, 4), (30, 5), (62, 6)], chroma = [(0, 2), (1, 2), (2, 2), (6, 3), (14, 4), (30, 5), (62, 6), (126, 7)];
        var flags = new List<int>();
        for (int i = 0; i < 256; i += 4)
            for (int dc = 0; dc < 4; dc++)
                if ((i & 8) == 0) flags.Add(i | dc);
        var o = new List<byte>();
        o.AddRange("ipum"u8);
        o.AddRange(BitConverter.GetBytes(1000));
        o.AddRange(BitConverter.GetBytes((ushort)width));
        o.AddRange(BitConverter.GetBytes((ushort)height));
        o.AddRange(BitConverter.GetBytes(flags.Count));
        var rnd = new Random(1);
        ulong acc = 0;
        int n = 0;
        void Put(int v, int bits)
        {
            acc = acc << bits | (uint)v & (1u << bits) - 1;
            n += bits;
            for (; n >= 8; n -= 8) o.Add((byte)(acc >> n - 8));
        }
        foreach (int flag in flags)
        {
            Put(flag, 8);
            int[] dc = [0, 0, 0];
            int range = 60 << (flag & 3);
            for (int mb = 0; mb < (width + 15 >> 4) * (height + 15 >> 4); mb++)
            {
                if (mb > 0) Put(1, 1);
                if (rnd.Next(3) == 0)
                {
                    Put(1, 2);
                    if ((flag & 4) != 0) Put(0, 1);
                    Put(rnd.Next(1, 32), 5);
                }
                else
                {
                    Put(1, 1);
                    if ((flag & 4) != 0) Put(1, 1);
                }
                for (int b = 0; b < 6; b++)
                {
                    int c = Math.Max(b - 3, 0), d = rnd.Next(-60, 61), size = 0;
                    if (Math.Abs(dc[c] + d) > range) d = 0;
                    dc[c] += d;
                    while (1 << size <= Math.Abs(d)) size++;
                    var (code, bits) = c == 0 ? lum[size] : chroma[size];
                    Put(code, bits);
                    if (size > 0) Put(d > 0 ? d : d - 1 & (1 << size) - 1, size);
                    for (int k = rnd.Next(8); k > 0; k--)
                    {
                        Put(1, 6);
                        Put(rnd.Next(8), 6);
                        int level = rnd.Next(1, 100) * (rnd.Next(2) * 2 - 1);
                        Put(level, (flag & 0x80) != 0 ? 8 : 12);
                    }
                    if ((flag & 0x20) != 0 && (flag & 0x80) == 0) Put(6, 4);
                    else Put(2, 2);
                }
            }
            if (n > 0) Put(0, 8 - n);
            o.AddRange([0, 0, 1, 0xB0]);
        }
        return [.. o];
    }
}
