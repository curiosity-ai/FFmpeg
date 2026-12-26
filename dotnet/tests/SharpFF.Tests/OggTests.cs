using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class OggTests
{
    private const string Audio = "-f lavfi -i aevalsrc=0.3*sin(440*t*2*PI)|0.2*sin(t*t*800)+0.05*random(0):s=44100:d=6 ";
    private const string Copy = "-map 0 -c copy -f framecrc";

    private static readonly Dictionary<string, string> s_media = new()
    {
        ["vorbis.ogg"] = Audio + "-metadata title=Töst -metadata artist=A -c:a libvorbis -q 4",
        ["opus.opus"] = Audio + "-metadata title=Töst -c:a libopus -b:a 96k",
        ["flac.ogg"] = Audio + "-c:a flac",
        ["speex.spx"] = Audio + "-ar 16000 -ac 1 -c:a libspeex",
        ["theora.ogv"] = Audio + "-f lavfi -i testsrc=s=128x96:d=4 -map 1 -map 0 -c:v libtheora -g 12 -c:a libvorbis",
        ["vp8.ogv"] = Audio + "-f lavfi -i testsrc=s=128x96:d=4 -map 1 -map 0 -c:v libvpx -g 30 -auto-alt-ref 1 -c:a libopus",
        ["vorbis.mkv"] = Audio + "-c:a libvorbis -q 4",
        ["opus.mkv"] = Audio + "-c:a libopus",
        ["opus.mp4"] = Audio + "-c:a libopus -t 3.0123",
    };

    private static string Get(string name) => Media("ogg-" + name, s_media[name], systemFFmpeg: true);

    /// <summary>Two links with different parameters.</summary>
    private static void WithChain(string name, Action<string> test)
    {
        string first = Get(name), ext = Path.GetExtension(first);
        string second = Media("ogg-link2-" + name, s_media[name].Replace("Töst", "Two").Replace("d=6", "d=2").Replace("96k", "48k").Replace("-q 4", "-q 7"), systemFFmpeg: true);
        WithFile(ext, [.. File.ReadAllBytes(first), .. File.ReadAllBytes(second)], test);
    }

    private static void WithFile(string ext, byte[] data, Action<string> test)
    {
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ext);
        try
        {
            File.WriteAllBytes(tmp, data);
            test(tmp);
        }
        finally { File.Delete(tmp); }
    }

    private static void SameFile(string input, string muxer, string args = "")
    {
        args = $"-map 0 -c copy {args} -f {muxer}";
        byte[] expected = Ref(input, args), actual = Net(input, args);
        Assert.NotEmpty(expected);
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{input} {args}: sizes {expected.Length} {actual.Length}, first difference at {expected.AsSpan().CommonPrefixLength(actual)}");
    }

    [Theory]
    [InlineData("vorbis.ogg", "ogg")]
    [InlineData("opus.opus", "opus")]
    [InlineData("flac.ogg", "oga")]
    [InlineData("speex.spx", "spx")]
    [InlineData("theora.ogv", "ogg")]
    [InlineData("vp8.ogv", "ogv")]
    [InlineData("vorbis.mkv", "ogg")]
    [InlineData("opus.mkv", "ogg")]
    [InlineData("opus.mp4", "ogg")]
    public void Generated(string name, string muxer)
    {
        AssertSame(Get(name), Copy);
        SameFile(Get(name), muxer);
    }

    [Theory]
    [InlineData("-page_duration 0")]
    [InlineData("-page_duration 100000 -serial_offset 7")]
    public void MuxOptions(string args)
    {
        SameFile(Get("vorbis.mkv"), "ogg", args);
        SameFile(Get("theora.ogv"), "ogg", args);
    }

    [Theory]
    [InlineData("vorbis.ogg")]
    [InlineData("opus.opus")]
    [InlineData("flac.ogg")]
    public void Chained(string name) => WithChain(name, static f =>
    {
        AssertSame(f, Copy);
        SameFile(f, "ogg");
    });

    [Theory]
    [InlineData("ogg/bear.ogv")]
    [InlineData("ogg/empty_theora_packets.ogv")]
    [InlineData("ogg/intro-partial.opus")]
    [InlineData("ogg/videotest.ogv")]
    [InlineData("ogg-flac/chained-meta.ogg")]
    [InlineData("ogg-opus/chained-meta.ogg")]
    [InlineData("ogg-vorbis/chained-meta.ogg")]
    [InlineData("ogg-vorbis/tos.ogg")]
    [InlineData("audiomatch/tones_opus_48000_stereo.opus")]
    [InlineData("vorbis/vorbis_chapter_extension_demo.ogg")]
    [InlineData("vorbis/chain-test1_small.ogg")]
    public void Fate(string path)
    {
        AssertSame(Reference.Fate(path), Copy);
        SameFile(Reference.Fate(path), "ogg");
    }

    /// <summary>The size of the cropped picture comes from the Theora decoder, which is not ported: compares without the stream headers.</summary>
    [Fact]
    public void TheoraOffset()
    {
        AssertSame(Reference.Fate("vp3/offset_test.ogv"), Copy, hashOnly: true);
        SameFile(Reference.Fate("vp3/offset_test.ogv"), "ogg");
    }

    /// <summary>Packets after seeks, forward and backward, compared with ffprobe -read_intervals.</summary>
    [Theory]
    [InlineData("vorbis.ogg")]
    [InlineData("opus.opus")]
    [InlineData("flac.ogg")]
    [InlineData("speex.spx")]
    [InlineData("theora.ogv")]
    [InlineData("vp8.ogv")]
    public void Seek(string name)
    {
        string path = Get(name);
        double[] at = [3.3, 1.234, 5.1, 0, 2.5, 100, 0.02, 4];
        string spec = string.Join(',', at.Select(static t => t.ToString(CultureInfo.InvariantCulture) + "%+#6"));
        string expected = Encoding.UTF8.GetString(Exec(Path.Combine(RefDir, "ffprobe"), "-v", "error", "-read_intervals", spec,
            "-show_entries", "packet=stream_index,pts,dts,size,pos", "-of", "csv=p=0", path));
        using var demuxer = FormatRegistry.Open(path);
        using var pkt = new Packet();
        var sb = new StringBuilder();
        foreach (double t in at)
        {
            demuxer.SeekFile(-1, -long.MaxValue, (long)Math.Round(t * 1e6), long.MaxValue, SeekFlags.None);
            for (int i = 0; i < 6 && demuxer.ReadFrame(pkt); i++)
            {
                sb.Append(CultureInfo.InvariantCulture, $"{pkt.StreamIndex},{Time(pkt.Pts)},{Time(pkt.Dts)},{pkt.Size},{pkt.Position}\n");
                pkt.Unref();
            }
        }
        Assert.Equal(expected, sb.ToString());
        static string Time(long v) => v == FFConst.NoPts ? "N/A" : v.ToString(CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Damaged()
    {
        foreach (string name in (string[])["opus.opus", "flac.ogg", "theora.ogv"])
        {
            var d = File.ReadAllBytes(Get(name));
            WithFile(".ogg", d[..(d.Length * 2 / 3)], static f => AssertSame(f, Copy));
            var rnd = new Random(3);
            for (int i = 0; i < 6; i++) d[rnd.Next(10000, d.Length)] ^= 0x10;
            WithFile(".ogg", d, static f => AssertSame(f, Copy));
        }
    }

    [Fact]
    public void Fuzz()
    {
        foreach (string name in (string[])["vorbis.ogg", "opus.opus", "flac.ogg", "speex.spx", "theora.ogv", "vp8.ogv"])
        {
            var original = File.ReadAllBytes(Get(name));
            for (int v = 0; v < 12; v++)
            {
                var rnd = new Random(v);
                var d = original[..Math.Min(original.Length, 60000)];
                for (int i = 0; i < 30; i++) d[rnd.Next(d.Length)] = (byte)rnd.Next(256);
                if (v % 3 != 0) FixCrc(d); // so that the damage gets past the page check
                WithFile(".ogg", d, ReadAll);
            }
        }
    }

    private static void FixCrc(byte[] d)
    {
        for (int p = 0; p + 27 < d.Length;)
        {
            int n = 27 + d[p + 26];
            for (int i = 0; i < d[p + 26] && p + 27 + i < d.Length; i++) n += d[p + 27 + i];
            if (p + n > d.Length) return;
            "OggS\0"u8.CopyTo(d.AsSpan(p));
            d.AsSpan(p + 22, 4).Clear();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(p + 22), Crc.Crc32Ieee.Update(0, d.AsSpan(p, n)));
            p += n;
        }
    }

    private static void ReadAll(string path)
    {
        using var pkt = new Packet();
        try
        {
            using var demuxer = FormatRegistry.Open(path);
            foreach (long seek in (long[])[-1, 2_000_000, 0, 4_000_000])
            {
                if (seek >= 0) demuxer.SeekFile(-1, long.MinValue, seek, long.MaxValue, SeekFlags.None);
                try { while (demuxer.ReadFrame(pkt)) pkt.Unref(); }
                catch (SharpFFException) { }
            }
        }
        catch (SharpFFException) { }
    }
}
