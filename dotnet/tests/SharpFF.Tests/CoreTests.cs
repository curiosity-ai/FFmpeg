using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Tests;

public class CoreTests
{
    [Theory]
    [InlineData("yuv420p")]
    [InlineData("yuv422p10le")]
    [InlineData("gray")]
    public void Y4mRoundTripMatchesReference(string fmt)
    {
        var f = Reference.Media($"core-{fmt}.y4m", $"-f lavfi -i testsrc2=s=351x287:r=25:d=0.4 -pix_fmt {fmt} -strict -1");
        Reference.AssertSame(f);
        Reference.AssertSame(f, "-c copy -f framecrc");
        Reference.AssertSame(f, "-f md5");
    }

    [Fact]
    public void BitReaderMatchesNaiveModel()
    {
        var rnd = new Random(1);
        var data = new byte[1000];
        rnd.NextBytes(data);
        uint Naive(int pos, int n) { ulong v = 0; for (int i = 0; i < n; i++) v = v << 1 | (uint)((pos + i) / 8 < data.Length ? data[(pos + i) / 8] >> (7 - (pos + i) % 8) & 1 : 0); return (uint)v; }
        uint NaiveLE(int pos, int n) { ulong v = 0; for (int i = 0; i < n; i++) v |= (ulong)((pos + i) / 8 < data.Length ? data[(pos + i) / 8] >> ((pos + i) % 8) & 1 : 0) << i; return (uint)v; }
        var br = new BitReader(data);
        var le = new BitReaderLE(data);
        int p = 0;
        while (p < data.Length * 8 + 200)
        {
            int n = rnd.Next(0, 33);
            Assert.Equal(p, br.Position);
            Assert.Equal(p, le.Position);
            if (rnd.Next(10) == 0) { br.Skip(n * 7); le.Skip(n * 7); p += n * 7; continue; }
            if (rnd.Next(20) == 0) { p = rnd.Next(p + 1); br.Seek(p); le.Seek(p); continue; }
            uint e = Naive(p, n);
            if (n > 0) Assert.Equal(e, br.Peek(n));
            if (n > 0 && rnd.Next(2) == 0) Assert.Equal((int)(e << (32 - n)) >> (32 - n), br.ReadSigned(n)); else Assert.Equal(e, br.Read(n));
            Assert.Equal(NaiveLE(p, n), le.Read(n));
            p += n;
            if (p > data.Length * 8 + 100) break;
        }
        Assert.True(br.BitsLeft <= 0);
    }

    [Fact]
    public void BitReaderSkipsBackAndSaturates()
    {
        var rnd = new Random(2);
        var data = new byte[300];
        rnd.NextBytes(data);
        var br = new BitReader(data);
        var le = new BitReaderLE(data);
        int p = 0;
        for (int i = 0; i < 20000; i++)
        {
            int n = rnd.Next(-90, 91);
            br.Skip(n);
            le.Skip(n);
            p = Math.Clamp(p + n, 0, data.Length * 8);
            if (br.Position > p) { br.Seek(p); le.Seek(p); }
            Assert.Equal(p, br.Position);
            Assert.Equal(p, le.Position);
            var a = new BitReader(data);
            var b = new BitReaderLE(data);
            a.Seek(p);
            b.Seek(p);
            Assert.Equal(a.Read(25), br.Read(25));
            Assert.Equal(b.Read(25), le.Read(25));
            p += 25;
        }
        br.Skip(int.MinValue);
        Assert.Equal(0, br.Position);
        Assert.Equal((uint)data[0], br.Read(8));
        br.Skip(int.MaxValue);
        br.Skip(int.MaxValue);
        Assert.True(br.BitsLeft < 0);
        Assert.Equal(0u, br.Read(32));
    }

    [Fact]
    public void GolombAndWriterRoundTrip()
    {
        var buf = new byte[1 << 16];
        uint[] ue = [0, 1, 2, 3, 7, 8, 255, 65534, 65535, 1 << 20, int.MaxValue, uint.MaxValue - 1];
        int[] se = [0, 1, -1, 2, -2, 1000, -1000, int.MaxValue, -int.MaxValue];
        var w = new BitWriter(buf);
        foreach (var v in ue) { w.WriteUe(v); w.Write(3, 5); }
        foreach (var v in se) { w.WriteSe(v); w.WriteSigned(17, -v % 60000); w.Write(32, (uint)v); }
        w.Flush();
        var r = new BitReader(buf);
        foreach (var v in ue) { Assert.Equal(v, r.ReadUe()); Assert.Equal(5u, r.Read(3)); }
        foreach (var v in se) { Assert.Equal(v, r.ReadSe()); Assert.Equal(-v % 60000, r.ReadSigned(17)); Assert.Equal((uint)v, r.Read(32)); }
    }

    [Fact]
    public void VlcMultiLevel()
    {
        // canonical code: lengths 1,2,3,...,19,19
        var lens = new sbyte[20];
        for (int i = 0; i < 20; i++) lens[i] = (sbyte)Math.Min(i + 1, 19);
        foreach (int bits in new[] { 3, 5, 9 })
        {
            var vlc = Vlc.FromLengths(bits, lens);
            var buf = new byte[100];
            var w = new BitWriter(buf);
            for (int i = 0; i < 20; i++) w.Write(lens[i], i == 19 ? (1u << 19) - 1 : (1u << lens[i]) - 2);
            w.Flush();
            var r = new BitReader(buf);
            for (int i = 0; i < 20; i++) Assert.Equal(i, r.ReadVlc(vlc));
        }
    }

    [Fact]
    public void Checksums()
    {
        Assert.Equal(0xCBF43926u, ~Crc.Crc32IeeeLe.Update(uint.MaxValue, "123456789"u8));
        var d = new byte[100_003];
        new Random(2).NextBytes(d);
        d.AsSpan(20000, 40000).Fill(255);
        foreach (int n in new[] { 0, 1, 31, 32, 63, 64, 5553, 100_003 })
        {
            uint a = 1, b = 0;
            foreach (byte x in d.AsSpan(0, n)) { a = (a + x) % 65521; b = (b + a) % 65521; }
            Assert.Equal(b << 16 | a, Adler32.Update(1, d.AsSpan(0, n)));
        }
    }

    [Fact]
    public void Rescale()
    {
        Assert.Equal(-3, MathUtil.RescaleRnd(-5, 1, 2, Rounding.NearInf));
        Assert.Equal(-2, MathUtil.RescaleRnd(-5, 1, 2, Rounding.Up));
        Assert.Equal(-3, MathUtil.RescaleRnd(-5, 1, 2, Rounding.Down));
        Assert.Equal(new Rational(30000, 1001), Rational.FromDouble(29.97002997, 1001000));
        Assert.Equal("5.1(side)", ChannelLayout.FromMask(0x60F).Describe());
    }

    /// <summary>The folding code gives what the tables give, for every polynomial, length and start value.</summary>
    [Fact]
    public void CrcFolding()
    {
        var rnd = new Random(5);
        var data = new byte[1100];
        rnd.NextBytes(data);
        foreach (var (crc, bits) in new[] { (Crc.Crc8Atm, 8), (Crc.Crc8Ebu, 8), (Crc.Crc16Ansi, 16), (Crc.Crc16Ccitt, 16), (Crc.Crc24Ieee, 24), (Crc.Crc32Ieee, 32), (Crc.Crc32IeeeLe, 32), (Crc.Crc16AnsiLe, 16) })
            for (int n = 0; n <= 1000; n++)
            {
                var d = data.AsSpan(n % 67, n);
                uint start = (uint)(rnd.NextInt64() & ((1L << bits) - 1));
                Assert.Equal(crc.UpdateTable(start, d), crc.Update(start, d));
            }
    }
}
