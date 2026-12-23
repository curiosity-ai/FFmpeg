using System.Text;

namespace FFmpeg.Tests;

/// <summary>
/// H.274 film grain in H.264, HEVC and VVC. No FATE sample has the message, so it is inserted in front of the pictures of
/// conformance streams.
/// </summary>
public class FilmGrainTests
{
    private const string H264 = "h264-conformance/", Hevc = "hevc-conformance/", Vvc = "vvc-conformance/";

    [Theory]
    [InlineData(H264 + "BA_MW_D.264", false, false)]
    [InlineData(H264 + "CVPA1_TOSHIBA_B.264", false, false)]
    [InlineData(H264 + "camp_mot_fld0_full.26l", true, true)]
    [InlineData(H264 + "src19td.IBP.264", false, true)]
    [InlineData(Hevc + "BUMPING_A_ericsson_1.bit", false, false)]
    [InlineData(Hevc + "AMP_A_Samsung_4.bit", true, false)]
    [InlineData(Hevc + "CONFWIN_A_Sony_1.bit", true, true)]
    [InlineData(Hevc + "DBLK_A_MAIN10_VIXS_3.bit", true, false)] // 10 bit: not supported
    [InlineData(Vvc + "CodingToolsSets_A_2.bit", true, true)]
    [InlineData(Vvc + "CodingToolsSets_A_2.bit", false, false)] // C ignores a message without persistence
    public void Applied(string sample, bool persistent, bool color)
    {
        string f = Insert(sample, persistent, color);
        Reference.AssertSame(f, "-frames:v 60 -f framecrc");
        Assert.Equal(Reference.Net(f, "-frames:v 60 -f framecrc"), Reference.Net(f, "-frames:v 60 -f framecrc", "-threads 3"));
        if (sample.Contains("CONFWIN")) return; // ffprobe leaves the left border of such pictures uncropped
        ProbeCompare.Same("-show_frames", "-read_intervals", "%+#8", f);
        ProbeCompare.Same("-show_frames", "-export_side_data", "film_grain", "-read_intervals", "%+#8", f);
    }

    [Fact]
    public void Exported() => Reference.AssertSame(Insert(Hevc + "AMP_A_Samsung_4.bit", true, false), "-frames:v 10 -f framecrc", "-export_side_data film_grain");

    [Fact]
    public void PictureHash()
    {
        // the hashes of all pictures are right, so nothing may be dropped
        foreach (string s in (string[])["PHSH_B_1", "AUD_A_3", "SAO_A_3"])
        {
            string f = Reference.Fate($"{Vvc}{s}.bit");
            Reference.AssertSame(f, "-frames:v 30 -f framecrc", "-err_detect crccheck+explode");
        }
    }

    private static string Insert(string sample, bool persistent, bool color)
    {
        string name = Path.Combine(Reference.DotnetDir, "artifacts/media", $"grain-{(persistent ? "p" : "")}{(color ? "c" : "")}-{Path.GetFileName(sample)}");
        byte[] d = File.ReadAllBytes(Reference.Fate(sample));
        var rnd = new Random(7);
        using var o = new MemoryStream();
        int pictures = 0;
        for (int at = Next(d, 0); at < d.Length;)
        {
            int end = Next(d, at + 3), type = sample[0] == 'v' ? d[at + 4] >> 3 : sample.StartsWith(H264) ? d[at + 3] & 31 : d[at + 3] >> 1 & 63;
            bool first = sample[0] == 'v' ? type == 19 || type < 12 && (d[at + 5] & 0x80) != 0
                : sample.StartsWith(H264) ? type is 1 or 5 && (d[at + 4] & 0x80) != 0 : type < 32 && (d[at + 5] & 0x80) != 0;
            if (first && (!persistent || pictures++ % 10 == 0))
            {
                byte[] header = sample[0] == 'v' ? [0, 0xB9] : sample.StartsWith(H264) ? [6] : [0x4E, 1];
                WriteNal(o, header, Message(rnd, persistent, color, sample.StartsWith(H264)));
            }
            o.Write(d, at, end - at);
            at = end;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(name)!);
        File.WriteAllBytes(name, o.ToArray());
        return name;
    }

    private static int Next(byte[] d, int from)
    {
        int i = d.AsSpan(Math.Min(from, d.Length)).IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        return i < 0 ? d.Length : from + i;
    }

    private static void WriteNal(MemoryStream o, byte[] header, byte[] payload)
    {
        o.Write([0, 0, 0, 1, .. header]);
        int zeros = 0;
        var size = Enumerable.Repeat((byte)255, payload.Length / 255).Append((byte)(payload.Length % 255));
        foreach (byte b in (byte[])[19, .. size, .. payload, 0x80])
        {
            if (zeros >= 2 && b <= 3)
            {
                o.WriteByte(3);
                zeros = 0;
            }
            o.WriteByte(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
    }

    private static byte[] Message(Random rnd, bool persistent, bool color, bool h264)
    {
        var bits = new StringBuilder();
        void U(int n, int v) => bits.Append(Convert.ToString(v, 2).PadLeft(n, '0'));
        void Ue(int v)
        {
            string s = Convert.ToString(v + 1, 2);
            bits.Append('0', s.Length - 1).Append(s);
        }
        U(3, 0);
        U(1, color ? 1 : 0);
        if (color) U(31, 0b000_000_0_00000001_00000001_00000001);
        U(2, 0);
        U(4, rnd.Next(1, 4));
        bool[] present = [true, rnd.Next(2) == 0, true];
        foreach (bool p in present) U(1, p ? 1 : 0);
        for (int c = 0; c < 3; c++)
        {
            if (!present[c]) continue;
            int n = rnd.Next(1, 9), values = rnd.Next(1, 7), low = 0;
            U(8, n - 1);
            U(3, values - 1);
            for (int i = 0; i < n; i++)
            {
                int high = Math.Min(255, low + rnd.Next(10, 60));
                U(8, low);
                U(8, high);
                low = Math.Min(255, high + rnd.Next(1, 8));
                for (int j = 0; j < values; j++) Ue(2 * (j == 0 ? rnd.Next(20, 256) : j < 3 ? rnd.Next(2, 15) : 0) is var v and > 0 ? v - 1 : 0);
            }
        }
        if (h264) Ue(persistent ? 1 : 0);
        else U(1, persistent ? 1 : 0);
        if (bits.Length % 8 != 0) bits.Append('1').Append('0', (8 - bits.Length % 8) % 8);
        string all = bits.ToString();
        return [.. Enumerable.Range(0, all.Length / 8).Select(i => Convert.ToByte(all.Substring(8 * i, 8), 2))];
    }
}
