using System.Text;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>AVI demuxer (packets) and muxer (files) against the reference.</summary>
public class AviTests
{
    private const string Copy = "-map 0 -c copy -f framecrc", Remux = "-map 0 -c copy -f avi";
    private const string Av = "-f lavfi -i testsrc2=s=160x120:r=25:d=6 -f lavfi -i sine=d=6 -shortest -metadata title=Test -metadata artist=Somebody -metadata:s:a title=Tone ";

    private static readonly int Fuzz = int.TryParse(Environment.GetEnvironmentVariable("FUZZ"), out int n) ? n : 16;

    private static string Raw(string fmt) => Media($"avi-raw-{fmt}.avi", $"-f lavfi -i testsrc2=s=177x121:d=0.12 -pix_fmt {fmt} -c:v rawvideo");

    [Theory]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le")]
    [InlineData("mp2", "-c:v ffvhuff -c:a mp2")]
    [InlineData("noindex", "-c:v mpeg2video -c:a pcm_s16le -flags +bitexact -reserve_index_space 0 -write_channel_mask 0")]
    [InlineData("reserve", "-c:v mpeg2video -c:a pcm_s16le -reserve_index_space 4000")]
    public void DemuxAndRemux(string name, string args)
    {
        string f = Media($"avi-{name}.avi", Av + args);
        AssertSame(f, Copy);
        AssertSame(f, Remux);
        AssertSame(f, "-map 0:a -map 0:v -c copy -f avi");
    }

    [Theory]
    [InlineData("rgb24")]
    [InlineData("bgr24")]
    [InlineData("bgra")]
    [InlineData("rgb555le")]
    [InlineData("rgb565le")]
    [InlineData("pal8")]
    [InlineData("gray")]
    [InlineData("monob")]
    [InlineData("yuv420p")]
    [InlineData("yuv422p")]
    [InlineData("yuyv422")]
    [InlineData("uyvy422")]
    [InlineData("nv12")]
    public void RawVideo(string fmt)
    {
        AssertSame(Raw(fmt));
        AssertSame(Raw(fmt), Remux);
    }

    [Theory]
    [InlineData("zmbv/wc2_001-partial.avi")]
    [InlineData("utvideo/utvideo_rgba_gradient.avi")]
    [InlineData("lagarith/lag-yv12.avi")]
    public void FateSamples(string sample)
    {
        AssertSame(Fate(sample), Copy);
        AssertSame(Fate(sample), Remux);
    }

    /// <summary>The first packets after a seek are the ones ffprobe reads there (avformat_seek_file with the full range).</summary>
    [Theory]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le", 3.3)]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le", 0)]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le", 5.9)]
    [InlineData("mp2", "-c:v ffvhuff -c:a mp2", 2.02)]
    public void Seek(string name, string args, double seconds)
    {
        string f = Media($"avi-{name}.avi", Av + args);
        string t = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] expected = Encoding.ASCII.GetString(Exec(Path.Combine(RefDir, "ffprobe"), "-v", "error", "-read_intervals", t + "%+#12", "-show_entries",
            "packet=stream_index,pts,size,pos", "-of", "csv=p=0", f)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var d = FormatRegistry.Open(f);
        long ts = (long)(seconds * 1_000_000);
        Assert.True(d.SeekFile(-1, long.MinValue, ts, long.MaxValue, SeekFlags.None));
        using var p = new Packet();
        var got = new List<string>();
        while (got.Count < expected.Length && d.ReadFrame(p))
        {
            got.Add($"{p.StreamIndex},{(p.Pts == FFConst.NoPts ? "N/A" : p.Pts.ToString())},{p.Data.Length},{p.Position}");
            p.Unref();
        }
        Assert.Equal(expected.Select(static s => s.TrimEnd(',', '\r')), got);
    }

    [Theory]
    [InlineData("pcm", "-c:v mpeg2video -c:a pcm_s16le")]
    [InlineData("mp2", "-c:v ffvhuff -c:a mp2")]
    public void Damaged(string name, string args) => VideoFuzz.Run(Media($"avi-{name}.avi", Av + args), Fuzz);

    [Theory]
    [InlineData("pal8")]
    [InlineData("yuv420p")]
    public void DamagedRaw(string fmt) => VideoFuzz.Run(Raw(fmt), Fuzz);

    private static byte[] Chunk(string tag, params ReadOnlySpan<byte> data)
    {
        var b = new byte[8 + data.Length + (data.Length & 1)];
        Encoding.ASCII.GetBytes(tag, b);
        BitConverter.TryWriteBytes(b.AsSpan(4), data.Length);
        data.CopyTo(b.AsSpan(8));
        return b;
    }

    private static byte[] List(string type, params byte[][] parts) => Chunk("LIST", [.. Encoding.ASCII.GetBytes(type), .. parts.SelectMany(static p => p)]);

    private static byte[] Le(params int[] v) => [.. v.SelectMany(BitConverter.GetBytes)];

    private static byte[] Stream(string type, string handler, int scale, int rate, int length, byte[] format) =>
        List("strl", Chunk("strh", [.. Encoding.ASCII.GetBytes(type + handler), .. Le(0, 0, 0, scale, rate, 0, length, 200000, -1, 0, 0, 0)]), Chunk("strf", format));

    /// <summary>An AVI file of the given streams, and packets of (chunk name, data), with or without an index.</summary>
    private static byte[] Build(int width, int height, int frames, byte[][] streams, List<(string Tag, byte[] Data)> packets, bool index)
    {
        byte[] header = List("hdrl", [Chunk("avih", Le(40000, 0, 0, index ? 0x10 : 0, frames, 0, streams.Length, 200000, width, height, 0, 0, 0, 0)), .. streams]);
        var idx = new List<byte>();
        int pos = 4;
        foreach (var (tag, data) in packets)
        {
            idx.AddRange([.. Encoding.ASCII.GetBytes(tag), .. Le(0x10, pos, data.Length)]);
            pos += 8 + data.Length + (data.Length & 1);
        }
        byte[] movi = List("movi", [.. packets.Select(static p => Chunk(p.Tag, p.Data))]);
        byte[] body = [.. "AVI "u8, .. header, .. movi, .. index ? Chunk("idx1", [.. idx]) : []];
        return Chunk("RIFF", body);
    }

    private static void SameFor(byte[] file, params string[] outArgs)
    {
        string path = Path.Combine(Path.GetTempPath(), $"avi-{Guid.NewGuid():N}.avi");
        File.WriteAllBytes(path, file);
        try
        {
            ProbeCompare.AssertStreams(path);
            foreach (string a in outArgs)
            {
                int bar = a.IndexOf('|');
                AssertSame(path, a[(bar + 1)..], bar < 0 ? "" : a[..bar]);
            }
        }
        finally { File.Delete(path); }
    }

    /// <summary>Type 1 files keep picture and sound of DV frames in one stream "iavs".</summary>
    [Theory]
    [InlineData("s=720x576:r=25", "yuv420p", 144000, 1, 25, true)]
    [InlineData("s=720x480:r=30000/1001", "yuv411p", 120000, 1001, 30000, true)]
    [InlineData("s=720x576:r=25", "yuv420p", 144000, 1, 25, false)]
    public void DvType1(string size, string format, int frame, int scale, int rate, bool index)
    {
        byte[] dv = File.ReadAllBytes(Media($"avi-type1-{frame}.dv", $"-f lavfi -i testsrc2={size}:d=0.8 -f lavfi -i sine=r=48000:d=0.8 -ac 2 -pix_fmt {format} -c:v dvvideo -c:a pcm_s16le -f dv"));
        List<(string, byte[])> packets = [];
        for (int i = 0; i + frame <= dv.Length; i += frame) packets.Add(("00__", dv[i..(i + frame)]));
        Assert.True(packets.Count > 10);
        SameFor(Build(720, frame == 144000 ? 576 : 480, packets.Count, [Stream("iavs", "dvsd", scale, rate, packets.Count, new byte[32])], packets, index),
            Copy, "-map 0 -f framecrc", "-ss 0.4|" + Copy, "-ss 0.3|-map 0:a -c copy -f framecrc");
    }

    /// <summary>GAB2 chunks hold a whole subtitle file.</summary>
    [Theory]
    [InlineData("srt", false)]
    [InlineData("srt", true)]
    [InlineData("ass", true)]
    public void Gab2(string kind, bool index)
    {
        byte[] text = Encoding.UTF8.GetBytes(kind == "srt"
            ? "1\n00:00:00,100 --> 00:00:00,500\nFirst\n\n2\n00:00:00,600 --> 00:00:01,200\nSecond <i>line</i>\n\n3\n00:00:01,400 --> 00:00:01,900\nThird\n\n"
            : "[Script Info]\nScriptType: v4.00+\n\n[V4+ Styles]\nFormat: Name, Fontname, Fontsize\nStyle: Default,Arial,20\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
              + "Dialogue: 0,0:00:00.10,0:00:00.50,Default,,0,0,0,,First\nDialogue: 0,0:00:00.60,0:00:01.20,Default,,0,0,0,,Second\nDialogue: 0,0:00:01.40,0:00:01.90,Default,,0,0,0,,Third\n");
        byte[] title = Encoding.Unicode.GetBytes("English\0");
        byte[] gab = [.. "GAB2\0"u8, 2, 0, .. Le(title.Length), .. title, 4, 0, .. Le(text.Length), .. text];
        byte[] pic = File.ReadAllBytes(Media("avi-gab2.jpg", "-f lavfi -i testsrc2=s=64x48 -frames:v 1 -c:v mjpeg -f image2 -update 1"));
        List<(string, byte[])> packets = [("01tx", gab)];
        for (int i = 0; i < 50; i++) packets.Add(("00dc", pic));
        byte[] bmp = [.. Le(40, 64, 48, 1 | 24 << 16), .. "MJPG"u8, .. Le(64 * 48 * 3, 0, 0, 0, 0)];
        SameFor(Build(64, 48, 50, [Stream("vids", "MJPG", 1, 25, 50, bmp), Stream("txts", "\0\0\0\0", 1, 25, 1, [])], packets, index),
            Copy, "-ss 1|" + Copy, "-map 0:s -c:s srt -f srt");
    }
}
