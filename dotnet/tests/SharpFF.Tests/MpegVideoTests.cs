using SharpFF.Codec;
using SharpFF.Codec.Dsp;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class MpegVideoTests
{
    private const string Source = "-f lavfi -i testsrc2=s=352x288:r=25:d=1.2,noise=alls=14:allf=t ";

    private static string Es(string name, string args) => Media("mpv-" + name, Source + args);

    private static void Same(string path)
    {
        AssertSame(path, "-map 0:v:0 -f framemd5");
        AssertSame(path, "-map 0:v:0 -c copy -f framecrc");
    }

    [Theory]
    [InlineData("m1.m1v", "-c:v mpeg1video -bf 2 -b:v 2M")]
    [InlineData("slices.m1v", "-c:v mpeg1video -bf 1 -slices 4 -b:v 2M")]
    [InlineData("m2.m2v", "-c:v mpeg2video -bf 2 -b:v 3M")]
    [InlineData("intra.m2v", "-c:v mpeg2video -g 1 -intra_vlc 1 -qscale 3")]
    [InlineData("inter.m2v", "-c:v mpeg2video -bf 2 -flags +ildct+ilme -vf setfield=tff -b:v 4M")]
    [InlineData("alt.m2v", "-c:v mpeg2video -bf 2 -flags +ildct+ilme -alternate_scan 1 -b:v 4M")]
    [InlineData("422.m2v", "-pix_fmt yuv422p -c:v mpeg2video -bf 2 -flags +ildct+ilme -b:v 6M")]
    [InlineData("nonlinear.m2v", "-c:v mpeg2video -non_linear_quant 1 -qmax 28 -dc 10 -bf 2 -b:v 3M")]
    [InlineData("lowdelay.m2v", "-c:v mpeg2video -flags +low_delay -b:v 3M")]
    [InlineData("odd.m2v", "-vf crop=175:143 -c:v mpeg2video -bf 2")]
    public void Generated(string name, string args) => Same(Es(name, args));

    [Theory]
    [InlineData("mpeg2/sony-ct3.bs")]
    [InlineData("mpeg2/tcela-6.bits")]
    [InlineData("mpeg2/hhi_burst_422_short.bits")]
    [InlineData("mpeg1/full_pel.m1v")]
    [InlineData("sub/Closedcaption_rollup.m2v")]
    public void Fate(string path) => Same(Reference.Fate(path));

    /// <summary>Concealment of missing slices follows C as long as the reference does not read uninitialised memory.</summary>
    [Theory]
    [InlineData("m1.m1v", "-c:v mpeg1video -bf 2 -b:v 2M")]
    [InlineData("m2.m2v", "-c:v mpeg2video -bf 2 -b:v 3M")]
    public void Truncated(string name, string args)
    {
        var d = File.ReadAllBytes(Es(name, args));
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + Path.GetExtension(name));
        try
        {
            File.WriteAllBytes(tmp, d.AsSpan(0, d.Length * 2 / 3));
            AssertSame(tmp);
        }
        finally { File.Delete(tmp); }
    }

    [Theory]
    [InlineData("m1.m1v", "-c:v mpeg1video -bf 2 -b:v 2M")]
    [InlineData("inter.m2v", "-c:v mpeg2video -bf 2 -flags +ildct+ilme -vf setfield=tff -b:v 4M")]
    [InlineData("422.m2v", "-pix_fmt yuv422p -c:v mpeg2video -bf 2 -flags +ildct+ilme -b:v 6M")]
    public void Damaged(string name, string args) => VideoFuzz.Run(Es(name, args));

    [Fact]
    public void IdctSimdMatchesScalar()
    {
        var rnd = new Random(1);
        Span<short> a = stackalloc short[64], b = stackalloc short[64];
        Span<byte> da = stackalloc byte[64], db = stackalloc byte[64];
        for (int n = 0; n < 20000; n++)
        {
            a.Clear();
            int count = rnd.Next(1, n % 3 == 0 ? 64 : 8), range = n % 5 == 0 ? 2048 : 300;
            for (int i = 0; i < count; i++) a[rnd.Next(n % 2 == 0 ? 64 : 16)] = (short)rnd.Next(-range, range);
            a.CopyTo(b);
            rnd.NextBytes(da);
            da.CopyTo(db);
            bool transposed = n % 7 == 0;
            if (transposed) SimpleIdct.AddTransposed(a, da, 8); else SimpleIdct.Add(a, da, 8);
            SimpleIdct.Scalar(b, transposed);
            for (int i = 0; i < 64; i++) db[i] = (byte)Math.Clamp(db[i] + b[i], 0, 255);
            Assert.True(da.SequenceEqual(db), $"block {n}");
        }
    }

    [Fact]
    public void HpelMatchesDefinition()
    {
        var rnd = new Random(2);
        var src = new byte[24 * 20];
        rnd.NextBytes(src);
        var dst = new byte[16 * 16];
        var expected = new byte[16 * 16];
        for (int n = 0; n < 32; n++)
        {
            int dxy = n & 3, w = (n & 4) != 0 ? 16 : 8;
            bool avg = (n & 8) != 0, round = (n & 16) == 0;
            if (avg && !round && w == 8) continue;
            rnd.NextBytes(dst);
            dst.CopyTo(expected, 0);
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < w; x++)
                {
                    int p = y * 24 + x, r = round ? 1 : 0;
                    int v = dxy switch
                    {
                        0 => src[p],
                        1 => src[p] + src[p + 1] + r >> 1,
                        2 => src[p] + src[p + 24] + r >> 1,
                        _ => src[p] + src[p + 1] + src[p + 24] + src[p + 25] + 1 + r >> 2,
                    };
                    ref byte e = ref expected[y * 16 + x];
                    e = (byte)(avg ? e + v + 1 >> 1 : v);
                }
            if (w == 16)
            {
                if (avg && round) HpelDsp.Avg16(dst, 16, src, 24, 16, dxy);
                else if (avg) HpelDsp.AvgNoRnd16(dst, 16, src, 24, 16, dxy);
                else if (round) HpelDsp.Put16(dst, 16, src, 24, 16, dxy);
                else HpelDsp.PutNoRnd16(dst, 16, src, 24, 16, dxy);
            }
            else if (avg) HpelDsp.Avg8(dst, 16, src, 24, 16, dxy);
            else if (round) HpelDsp.Put8(dst, 16, src, 24, 16, dxy);
            else HpelDsp.PutNoRnd8(dst, 16, src, 24, 16, dxy);
            Assert.True(dst.AsSpan().SequenceEqual(expected), $"dxy {dxy} width {w} avg {avg} round {round}");
        }
    }
}

/// <summary>Demuxes and decodes the video of damaged copies: only SharpFFException may escape and decoding must end.</summary>
internal static class VideoFuzz
{
    /// <summary>
    /// Flips bits of the file (one in about 20 kB, not in the first bytes) and compares the decoded pictures, with their concealed parts, with C.
    /// Parts that no slice covers show the recycled buffer, and which one that is depends in C on the timing of its output thread (2 of 40 runs
    /// differed for one RealVideo file). The reverse filter holds all pictures, so nothing is recycled on either side.
    /// </summary>
    public static void Concealed(string file, params int[] seeds)
    {
        byte[] data = File.ReadAllBytes(file);
        var failures = new List<string>();
        foreach (int seed in seeds)
        {
            var random = new Random(seed);
            byte[] bad = [.. data];
            for (int i = Math.Max(4, data.Length / 20000); i > 0; i--) bad[random.Next(400, data.Length)] ^= (byte)(1 << random.Next(8));
            string tmp = Path.Combine(Path.GetTempPath(), $"conceal-{Guid.NewGuid():N}{Path.GetExtension(file)}");
            try
            {
                File.WriteAllBytes(tmp, bad);
                Reference.AssertSame(tmp, "-map 0:v:0 -vf reverse -f framecrc");
            }
            catch (Xunit.Sdk.XunitException e) { failures.Add($"seed {seed}: {e.Message}"); }
            finally { File.Delete(tmp); }
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    public static void Run(string input, int variants = 8)
    {
        var original = File.ReadAllBytes(input);
        if (original.Length > 400_000) original = original[..400_000];
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + Path.GetExtension(input));
        try
        {
            variants *= int.Parse(Environment.GetEnvironmentVariable("FUZZ") ?? "1");
            for (int v = 0; v < variants; v++)
            {
                var rnd = new Random(v);
                var d = (byte[])original.Clone();
                if (v % 4 == 3) d = d[..rnd.Next(1, d.Length)];
                else for (int i = d.Length / (v % 4 == 0 ? 20000 : v % 4 == 1 ? 1000 : 60); i > 0; i--) d[rnd.Next(d.Length)] = (byte)rnd.Next(256);
                File.WriteAllBytes(tmp, d);
                DecodeAll(tmp);
            }
        }
        finally { File.Delete(tmp); }
    }

    private static void DecodeAll(string path)
    {
        try
        {
            using var demuxer = FormatRegistry.Open(path);
            var st = demuxer.Streams.Find(static s => s.Par.CodecType == MediaType.Video && CodecRegistry.FindDecoder(s.Par.CodecId) is not null);
            using var decoder = st is null ? null : CodecRegistry.CreateDecoder(st.Par);
            using var pkt = new Packet();
            using var frame = new Frame();
            while (demuxer.ReadFrame(pkt))
            {
                if (decoder is not null && pkt.StreamIndex == st!.Index)
                {
                    try { decoder.Send(pkt); } catch (SharpFFException) { }
                    while (decoder.TryReceive(frame)) { }
                }
                pkt.Unref();
            }
            decoder?.SendEof();
            while (decoder?.TryReceive(frame) == true) { }
        }
        catch (SharpFFException) { }
    }
}
