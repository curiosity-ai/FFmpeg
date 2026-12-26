using SharpFF.Codec;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>MPEG-4 part 2, H.263, H.263+, Sorenson H.263 (FLV1), MS MPEG-4 v1-v3, WMV1 and WMV2 against the C decoders.</summary>
public class Mpeg4Tests
{
    private const string Source = "-f lavfi -i testsrc2=s=352x288:r=25:d=1,noise=alls=10:allf=t ";
    private const string Moving = "-f lavfi -i testsrc2=s=480x360:r=25:d=1,rotate=0.02*n,scale=352x288 ";

    private static void Same(string path, string inArgs = "")
    {
        AssertSame(path, "-map 0:v:0 -f framemd5", inArgs);
        AssertSame(path, "-map 0:v:0 -c copy -f framecrc", inArgs);
    }

    private static string Damage(string path, int seed, int errors, string extension)
    {
        var d = File.ReadAllBytes(path);
        var rnd = new Random(seed);
        for (int i = 0; i < errors; i++) d[rnd.Next(400, d.Length)] = (byte)rnd.Next(256);
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + extension);
        File.WriteAllBytes(tmp, d);
        return tmp;
    }

    [Fact]
    public void Studio()
    {
        string f = Reference.Fate("mpeg4/mpeg4_sstp_dpcm.m4v");
        Same(f);
        AssertSame(f, "-pix_fmt yuv422p10le -vf scale=flags=accurate_rnd+bitexact -f framecrc", "-idct simple");
    }

    [Theory]
    [InlineData("simple.m4v", "-c:v mpeg4 -b:v 900k")]
    [InlineData("asp.m4v", "-c:v mpeg4 -bf 2 -flags +mv4+qpel+aic -mbd rd -b:v 900k")]
    [InlineData("interlaced.m4v", "-c:v mpeg4 -bf 2 -flags +ildct+ilme -mpeg_quant 1 -b:v 1500k")]
    [InlineData("partitioned.m4v", "-c:v mpeg4 -data_partitioning 1 -ps 600 -b:v 900k")]
    [InlineData("resync.m4v", "-c:v mpeg4 -ps 400 -bf 1 -alternate_scan 1 -flags +ildct -b:v 900k")]
    [InlineData("odd.m4v", "-vf crop=175:143 -c:v mpeg4 -bf 2 -flags +qpel")]
    public void Mpeg4Generated(string name, string args) => Same(Media("mpeg4-" + name, Source + args));

    [Theory]
    [InlineData("gmc.m4v", "-c:v libxvid -gmc 1 -flags +qpel+mv4 -bf 2 -b:v 900k")]
    [InlineData("packed.avi", "-c:v libxvid -bf 2 -b:v 900k")]
    [InlineData("quant.m4v", "-c:v libxvid -mpeg_quant 1 -trellis 1 -b:v 900k")]
    public void Xvid(string name, string args) => Same(Media("xvid-" + name, Moving + args, systemFFmpeg: true));

    [Theory]
    [InlineData("h263.h263", "-c:v h263 -b:v 500k")]
    [InlineData("h263-gob.h263", "-c:v h263 -ps 300 -b:v 500k")]
    [InlineData("h263p.h263", "-c:v h263p -flags +loop -obmc 1 -umv 1 -b:v 500k -map 0:v -f data")]
    [InlineData("h263p-aic.h263", "-c:v h263p -flags +aic+loop -aiv 1 -structured_slices 1 -ps 500 -b:v 500k -map 0:v -f data")]
    [InlineData("h263p-odd.h263", "-vf scale=396:300 -c:v h263p -flags +mv4 -b:v 500k -map 0:v -f data")]
    public void H263(string name, string args) => Same(Media("mpeg4-" + name, Source + args), "-f h263");

    [Theory]
    [InlineData("flv1.flv", "-c:v flv -b:v 500k")]
    [InlineData("msmpeg4v2.avi", "-c:v msmpeg4v2 -b:v 500k")]
    [InlineData("msmpeg4v3.avi", "-c:v msmpeg4 -b:v 500k")]
    [InlineData("msmpeg4v3-q2.avi", "-c:v msmpeg4 -q:v 2")]
    [InlineData("wmv1.avi", "-c:v wmv1 -b:v 500k")]
    [InlineData("wmv1-low.avi", "-c:v wmv1 -b:v 50k")]
    [InlineData("wmv1-q2.avi", "-c:v wmv1 -q:v 2")]
    [InlineData("wmv2.avi", "-c:v wmv2 -b:v 500k")]
    [InlineData("wmv2-q3.avi", "-vf crop=350:270 -c:v wmv2 -q:v 3")]
    public void Relatives(string name, string args) => Same(Media("mpeg4-" + name, Source + args));

    [Theory]
    [InlineData("mpeg4/demo.m4v")]
    [InlineData("mpeg4/reserved-color-tags.m4v")]
    [InlineData("mpeg4/packed_bframes.avi")]
    [InlineData("mpeg4/xvid_vlc_trac7411.h263")]
    [InlineData("lmlm4/LMLM4_CIFat30fps.divx")]
    [InlineData("msmpeg4v1/mpg4.avi")]
    public void Fate(string path) => Same(Reference.Fate(path));

    /// <summary>The FATE sample has all optional tools of WMV2 (J-frames, ABT, mspel, loop filter). It is remuxed at a constant rate, as the port has no ASF demuxer.</summary>
    private static string Wmv8() => Media("mpeg4-wmv8.avi", $"-bitexact -i {Reference.Fate("wmv8/wmv8_x8intra.wmv")} -an -c copy -bsf:v setts=pts=N:dts=N:duration=1:time_base=1/15");

    [Fact]
    public void Wmv8Fate() => Same(Wmv8());

    [Fact]
    public void Wmv8Damaged() => VideoFuzz.Run(Wmv8(), 4);

    /// <summary>The encoder does not use the optional tools: other header flags send both decoders through them with arbitrary data.</summary>
    [Theory]
    [InlineData(0x8080)]
    [InlineData(0x2080)]
    [InlineData(0xa880)]
    [InlineData(0xfc80)]
    [InlineData(0x5480)]
    [InlineData(0x1080)]
    public void Wmv2Flags(int flags)
    {
        var d = File.ReadAllBytes(Media("mpeg4-wmv2.avi", Source + "-c:v wmv2 -b:v 500k"));
        int extra = d.AsSpan().IndexOf("strf"u8) + 8 + 40;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(extra + 2), (ushort)flags);
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".avi");
        File.WriteAllBytes(tmp, d);
        try { AssertSame(tmp, "-f framemd5"); }
        finally { File.Delete(tmp); }
    }

    /// <summary>Later frames are scaled to the size of the first one, or keep their own with -noautoscale.</summary>
    [Theory]
    [InlineData("mpeg4/resize_down-up.h263")]
    [InlineData("mpeg4/resize_up-down.h263")]
    public void ResolutionChange(string path)
    {
        string p = Reference.Fate(path), tmp = Path.GetTempFileName();
        try
        {
            Reference.FFmpeg("-copyts", "-threads", "1", "-bitexact", "-i", p, "-fps_mode", "passthrough", "-enc_time_base", "demux", "-bitexact", "-noautoscale", "-f", "framemd5", "-y", tmp);
            static IEnumerable<string> Frames(byte[] d) => System.Text.Encoding.Latin1.GetString(d).Split('\n').Where(static l => l.Length > 0 && l[0] != '#');
            Assert.Equal(Frames(File.ReadAllBytes(tmp)), Frames(Net(p, "-noautoscale -f framemd5")));
        }
        finally { File.Delete(tmp); }
        AssertSame(p, "-flags bitexact -sws_flags +accurate_rnd+bitexact -f framemd5");
    }

    /// <summary>Error concealment is part of the output: damaged streams decode to the same pixels.</summary>
    [Theory]
    [InlineData("asp.m4v", 1, 12)]
    [InlineData("partitioned.m4v", 2, 12)]
    [InlineData("interlaced.m4v", 3, 8)]
    [InlineData("h263.h263", 4, 10)]
    public void Concealment(string name, int seed, int errors)
    {
        string source = name switch
        {
            "asp.m4v" => Media("mpeg4-" + name, Source + "-c:v mpeg4 -bf 2 -flags +mv4+qpel+aic -mbd rd -b:v 900k"),
            "partitioned.m4v" => Media("mpeg4-" + name, Source + "-c:v mpeg4 -data_partitioning 1 -ps 600 -b:v 900k"),
            "interlaced.m4v" => Media("mpeg4-" + name, Source + "-c:v mpeg4 -bf 2 -flags +ildct+ilme -mpeg_quant 1 -b:v 1500k"),
            _ => Media("mpeg4-" + name, Source + "-c:v h263 -b:v 500k"),
        };
        string tmp = Damage(source, seed, errors, Path.GetExtension(name));
        try { AssertSame(tmp, "-f framemd5"); }
        finally { File.Delete(tmp); }
    }

    [Theory]
    [InlineData("asp.m4v", "-c:v mpeg4 -bf 2 -flags +mv4+qpel+aic -mbd rd -b:v 900k")]
    [InlineData("partitioned.m4v", "-c:v mpeg4 -data_partitioning 1 -ps 600 -b:v 900k")]
    [InlineData("h263.h263", "-c:v h263 -b:v 500k")]
    [InlineData("msmpeg4v2.avi", "-c:v msmpeg4v2 -b:v 500k")]
    [InlineData("msmpeg4v3.avi", "-c:v msmpeg4 -b:v 500k")]
    [InlineData("wmv1.avi", "-c:v wmv1 -b:v 500k")]
    [InlineData("wmv2.avi", "-c:v wmv2 -b:v 500k")]
    [InlineData("flv1.flv", "-c:v flv -b:v 500k")]
    public void Damaged(string name, string args) => VideoFuzz.Run(Media("mpeg4-" + name, Source + args));

    [Fact]
    public void DamagedGmc() => VideoFuzz.Run(Media("xvid-gmc.m4v", Moving + "-c:v libxvid -gmc 1 -flags +qpel+mv4 -bf 2 -b:v 900k", systemFFmpeg: true), 12);
}
