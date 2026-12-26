using System.Text;
using SharpFF.Format;
using SharpFF.Codec;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>WAV, W64, RF64, AIFF, AU and CAF against the reference tool.</summary>
public class WavTests
{
    private static string Src(int ch) => PcmTests.Wav("pcm_s16le", ch);

    [Theory]
    [InlineData("wav", "pcm_s16le"), InlineData("wav", "pcm_s24le"), InlineData("wav", "pcm_f32le"), InlineData("wav", "pcm_mulaw"), InlineData("w64", "pcm_s16le"), InlineData("w64", "pcm_f64le")]
    [InlineData("aiff", "pcm_s16be"), InlineData("aiff", "pcm_s24be"), InlineData("aiff", "pcm_f32be"), InlineData("aiff", "pcm_s16le"), InlineData("au", "pcm_s16be"), InlineData("au", "pcm_alaw")]
    [InlineData("caf", "pcm_s16be"), InlineData("caf", "pcm_f32le"), InlineData("caf", "alac")]
    public void WriteAndRead(string format, string codec)
    {
        foreach (int ch in (int[])[1, 2, 6])
        {
            const string Meta = "-metadata title=abc -metadata artist=x -metadata comment=odd";
            string f = Media($"file_{codec}_{ch}.{format}", $"-i {Src(ch)} -c:a {codec} {Meta}");
            AssertSame(f, "-c copy -f framecrc");
            AssertSame(f);
            AssertSame(f, $"-c copy -f {format}");
            if (codec != "alac") AssertSame(Src(ch), $"-c:a {codec} {Meta} -f {format}");
        }
    }

    [Theory]
    [InlineData("-rf64 always"), InlineData("-rf64 auto"), InlineData("-write_peak on"), InlineData("-write_peak only"), InlineData("-write_bext 1 -metadata description=d -metadata originator=o")]
    public void WavOptions(string opts) => AssertSame(Src(2), $"-c:a pcm_s16le {opts} -f wav");

    [Theory]
    [InlineData("wav/200828-005.wav"), InlineData("caf/caf-pcm16.caf"), InlineData("caf/ima4.caf"), InlineData("caf/aac.caf"), InlineData("caf/opus-large-priming.caf"), InlineData("caf/ilbc.caf")]
    public void FateSamples(string sample) => AssertSame(Fate(sample), "-c copy -f framecrc");

    /// <summary>The probe function of this format also takes a file name, which the payload of a stream does not have.</summary>
    [Fact]
    public void FindsDraInPcm()
    {
        string raw = Media("payload.dra", $"-i {Fate("dra/shanghai-522-dra.ts")} -map 0:a -c copy -f data");
        string wav = Media("payload_dra.wav", $"-f s16le -i {raw} -c copy");
        Assert.Contains("codec_id 0: dra", Encoding.ASCII.GetString(Reference.FFmpeg("-i", wav, "-c", "copy", "-f", "framecrc", "-")));
        AssertSame(wav, "-c copy -f framecrc");
    }

    [Theory]
    [InlineData("wav", "pcm_s16le"), InlineData("w64", "pcm_s16le"), InlineData("aiff", "pcm_s16be"), InlineData("au", "pcm_s16be"), InlineData("caf", "pcm_s16be"), InlineData("caf", "alac")]
    public void Seek(string format, string codec)
    {
        string f = Media($"file_{codec}_2.{format}", $"-i {Src(2)} -c:a {codec} -metadata title=abc -metadata artist=x -metadata comment=odd");
        foreach (double t in (double[])[0, 0.1, 0.25, 0.4])
        {
            string text = Encoding.ASCII.GetString(Reference.FFmpeg("-copyts", "-ss", t.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", f, "-c", "copy", "-f", "framecrc", "-"));
            var want = text.Split('\n').First(static l => l.Length > 0 && l[0] != '#').Split(',');
            using var d = FormatRegistry.Open(f);
            long ts = (long)Math.Round(t * d.Streams[0].Par.SampleRate);
            Assert.True(d.SeekFile(0, long.MinValue, ts, ts, SeekFlags.None));
            using var pkt = new Packet();
            Assert.True(d.ReadFrame(pkt));
            Assert.Equal((long.Parse(want[2]), int.Parse(want[4])), (pkt.Pts, pkt.Size));
        }
    }

    [Theory]
    [InlineData("wav", "pcm_s16le"), InlineData("w64", "pcm_s16le"), InlineData("aiff", "pcm_s16be"), InlineData("au", "pcm_s16be"), InlineData("caf", "pcm_s16be"), InlineData("caf", "alac")]
    public void Damaged(string format, string codec)
    {
        string f = Media($"file_{codec}_2.{format}", $"-i {Src(2)} -c:a {codec} -metadata title=abc -metadata artist=x -metadata comment=odd");
        AudioFuzz.Run(f);
        // header bytes one at a time, and truncation inside the header
        var b = File.ReadAllBytes(f);
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + "." + format);
        try
        {
            for (int i = 0; i < 160; i++)
            {
                var c = b[..Math.Min(b.Length, 20000)];
                c[i] ^= (byte)(i % 3 == 0 ? 0xFF : 0x80);
                File.WriteAllBytes(tmp, i % 4 == 0 ? c[..(i + 1)] : c);
                AudioFuzz.DecodeAll(tmp);
            }
        }
        finally { File.Delete(tmp); }
    }
}
