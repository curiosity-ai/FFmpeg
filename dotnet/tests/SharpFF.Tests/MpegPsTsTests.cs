using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class MpegPsTsTests
{
    private const string Source = "-f lavfi -i testsrc2=s=352x288:r=25:d=3 -f lavfi -i sine=440:r=48000:d=3 ";
    private const string Copy = "-map 0 -c copy -f framecrc";

    private static string Mux(string name, string args) => Media("mpg-" + name, Source + args, systemFFmpeg: true);
    private static string Ts => Mux("a.ts", "-c:v mpeg2video -bf 2 -b:v 3M -c:a mp2 -metadata service_name=Test");
    private static string Vob => Mux("a.vob", "-c:v mpeg2video -bf 2 -b:v 3M -c:a mp2 -f vob");

    [Theory]
    [InlineData("a.mpg", "-c:v mpeg1video -bf 2 -b:v 1M -c:a mp2 -f mpeg")]
    [InlineData("svcd.mpg", "-c:v mpeg2video -bf 2 -b:v 2M -c:a mp2 -f svcd")]
    [InlineData("m2ts.m2ts", "-c:v mpeg2video -bf 2 -b:v 3M -c:a mp2 -mpegts_m2ts_mode 1")]
    [InlineData("multi.ts", "-map 0 -map 1 -map 0 -map 1 -c:v mpeg2video -c:a mp2 -program title=A:st=0:st=1 -program title=B:st=2:st=3")]
    [InlineData("wrap.ts", "-c:v mpeg2video -bf 2 -c:a mp2 -output_ts_offset 95441")]
    public void Generated(string name, string args) => AssertSame(Mux(name, args), Copy);

    [Fact]
    public void ProgramStream() => AssertSame(Vob, Copy);

    [Fact]
    public void TransportStream()
    {
        AssertSame(Ts, Copy);
        AssertSame(Ts, "-map 0:v:0 -f framemd5");
    }

    [Theory]
    [InlineData("mpeg2/t.mpg")]
    [InlineData("mpeg2/xdcam8mp2-1s_small.ts")]
    [InlineData("mpeg2/mpeg2_field_encoding.ts")]
    [InlineData("mpeg2/dvd_single_frame.vob")]
    [InlineData("mpeg2/matrixbench_mpeg2.lq1.mpg")]
    [InlineData("mpegts/id3.ts")]
    public void Fate(string path) => AssertSame(Reference.Fate(path), Copy);

    /// <summary>Parsers of AC-4 (sync frames, checksums, durations) and DRA, on whole and damaged streams.</summary>
    [Theory]
    [InlineData("ac4/sync-frames.ts", 6)]
    [InlineData("ac4/audio_id_ims_25fps.ts", 4)]
    [InlineData("ac4/crc-bad-first-frame.ts", 6)]
    [InlineData("ac4/crc-bad-first-frame-one-pes.ts", 6)]
    [InlineData("dra/shanghai-522-dra.ts", 4)]
    public void AudioParsers(string path, int damaged)
    {
        string input = Reference.Fate(path), file = Path.GetTempFileName();
        ProbeCompare.Same("-show_packets", "-show_streams", "-show_data_hash", "crc32", input);
        try
        {
            for (int seed = 1; seed <= damaged; seed++)
            {
                byte[] data = File.ReadAllBytes(input);
                var random = new Random(seed);
                int whole = Math.Min(188 * 8, data.Length / 2); // the tables at the start
                for (int i = 0; i < 4 * seed; i++) data[random.Next(whole, data.Length)] = (byte)random.Next(256);
                File.WriteAllBytes(file, data);
                ProbeCompare.Same("-f", "mpegts", "-show_packets", "-show_streams", "-show_data_hash", "crc32", file);
            }
        }
        finally { File.Delete(file); }
    }

    /// <summary>DRA has a descriptor that is known only after the first frame.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(" -strict strict")]
    [InlineData(" -muxrate 4M")]
    [InlineData(" -pes_payload_size 100000")]
    [InlineData(" -map -0:v")]
    public void MuxDra(string options) => AssertSame(Reference.Fate("dra/shanghai-522-dra.ts"), "-map 0 -c copy" + options + " -f mpegts");

    /// <summary>Containers whose codecs need other parsers: compares the PES payloads.</summary>
    [Theory]
    [InlineData("mpegts/h264small.ts", "-map 0")]
    [InlineData("mpegts/loewe.ts", "-map 0:0 -map 0:2")]
    [InlineData("mpegts/mpegts_sdt_data_stream.ts", "-map 0:0")]
    [InlineData("mpegts/pmtchange.ts", "-map 0:v")]
    public void Payloads(string path, string map)
    {
        string args = map + " -c copy -copyinkf -f framecrc", input = Reference.Fate(path);
        Assert.Equal(Packets(Ref(input, args, "-fflags +noparse")), Packets(Net(input, args, "-fflags +noparse")));
        static string Packets(byte[] b) => string.Join('\n', Encoding.Latin1.GetString(b).Split('\n').Where(static l => !l.StartsWith('#')));
    }

    [Theory]
    [InlineData("fec")]
    [InlineData("junk")]
    [InlineData("truncated")]
    public void Damaged(string kind)
    {
        var d = File.ReadAllBytes(Ts);
        var o = new MemoryStream();
        for (int i = 0; i + 188 <= d.Length; i += 188)
        {
            if (kind == "junk" && i / 188 % 100 == 50) o.Write(d, i, 77); // lost bytes: resync
            else o.Write(d, i, 188);
            if (kind == "fec") o.Write(new byte[16]);
        }
        if (kind == "truncated") o.SetLength(o.Length / 2 + 50);
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ts");
        try
        {
            File.WriteAllBytes(tmp, o.ToArray());
            AssertSame(tmp, Copy);
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>The transport stream muxer writes the same file as C.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("-mpegts_m2ts_mode 1")]
    [InlineData("-mpegts_m2ts_mode 1 -muxrate 8000000")]
    [InlineData("-muxrate 6000000 -mpegts_pcr_pid 500 -pcr_period 30")]
    [InlineData("-muxrate 6000000 -mpegts_flags +system_b+nit+initial_discontinuity")]
    [InlineData("-mpegts_flags +pat_pmt_at_frames+omit_rai+resend_headers -muxdelay 0")]
    [InlineData("-mpegts_copyts 1 -omit_video_pes_length 0 -pes_payload_size 500 -pat_period 1 -sdt_period 2 -tables_version 5")]
    [InlineData("-mpegts_service_type hevc_digital_hdtv -mpegts_service_id 77 -mpegts_start_pid 300 -mpegts_pmt_start_pid 600")]
    public void MuxOptions(string args) => SameFile(Vob, args);

    [Theory]
    [InlineData("aac.mp4", "-c:v mpeg4 -bf 2 -c:a aac -metadata:s:a:0 language=eng", "")]
    [InlineData("opus.mp4", "-c:v mpeg4 -c:a libopus -ac 2", "")]
    [InlineData("ac3.mp4", "-c:v mpeg4 -c:a ac3", "")]
    [InlineData("ac3.mp4", "-c:v mpeg4 -c:a ac3", "-mpegts_flags system_b")]
    [InlineData("ac3.mp4", "-c:v mpeg4 -c:a ac3", "-mpegts_m2ts_mode 1")]
    public void MuxCodecs(string name, string encoder, string args) => SameFile(Mux(name, encoder), args);

    [Fact]
    public void MuxH264() => SameFile(Reference.Fate("mpegts/h264small.ts"), "");

    private static void SameFile(string input, string args)
    {
        args = "-map 0 -c copy " + args + " -f mpegts";
        byte[] expected = Ref(input, args), actual = Net(input, args);
        Assert.NotEmpty(expected);
        Assert.True(expected.AsSpan().SequenceEqual(actual), $"{input} {args}: sizes {expected.Length} {actual.Length}, first difference at {expected.AsSpan().CommonPrefixLength(actual)}");
    }

    [Fact]
    public void Fuzz()
    {
        VideoFuzz.Run(Ts);
        VideoFuzz.Run(Vob);
    }

    /// <summary>Packets after a seek, compared with ffprobe -read_intervals.</summary>
    [Theory]
    [InlineData(false, 1.0)]
    [InlineData(false, 2.4)]
    [InlineData(true, 1.0)]
    [InlineData(true, 2.4)]
    public void Seek(bool ps, double offset)
    {
        string path = ps ? Vob : Ts;
        using var demuxer = FormatRegistry.Open(path);
        long target = demuxer.StartTime + (long)(offset * 1_000_000);
        string at = (target / 1e6).ToString("F6", CultureInfo.InvariantCulture);
        string expected = Encoding.UTF8.GetString(Exec(Path.Combine(RefDir, "ffprobe"), "-v", "error", "-read_intervals", at + "%+#12",
            "-show_entries", "packet=stream_index,pts,dts,size,pos", "-of", "csv=p=0", path));
        Assert.True(demuxer.SeekFile(-1, -long.MaxValue, target, long.MaxValue, SeekFlags.None));
        using var pkt = new Packet();
        var sb = new StringBuilder();
        for (int i = 0; i < 12 && demuxer.ReadFrame(pkt); i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{pkt.StreamIndex},{Time(pkt.Pts)},{Time(pkt.Dts)},{pkt.Size},{(pkt.Position < 0 ? "N/A" : pkt.Position.ToString(CultureInfo.InvariantCulture))}\n");
            pkt.Unref();
        }
        Assert.Equal(expected, sb.ToString());
        static string Time(long v) => v == FFConst.NoPts ? "N/A" : v.ToString(CultureInfo.InvariantCulture);
    }
}
