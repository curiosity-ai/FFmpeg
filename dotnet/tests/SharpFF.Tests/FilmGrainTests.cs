using System.Text;

namespace SharpFF.Tests;

/// <summary>
/// H.274 and AOM film grain in H.264, HEVC and VVC. No FATE sample has the messages, so they are inserted in front of the pictures of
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
        ProbeCompare.Same("-show_frames", "-read_intervals", "%+#8", f);
        ProbeCompare.Same("-show_frames", "-export_side_data", "film_grain", "-read_intervals", "%+#8", f);
    }

    /// <summary>AFGS1 messages (ITU-T T.35); subX and subY as in the stream, or the parameters do not apply.</summary>
    [Theory]
    [InlineData(Hevc + "AMP_A_Samsung_4.bit", 1, 1, 1)]
    [InlineData(Hevc + "AMP_A_Samsung_4.bit", 1, 1, 2)]
    [InlineData(Hevc + "AMP_A_Samsung_4.bit", 0, 0, 3)]
    [InlineData(Hevc + "CONFWIN_A_Sony_1.bit", 1, 0, 4)]
    [InlineData(Hevc + "DBLK_A_MAIN10_VIXS_3.bit", 1, 1, 5)]
    [InlineData(Hevc + "WPP_HIGH_TP_444_8BIT_RExt_Apple_2.bit", 0, 0, 6)]
    [InlineData(Hevc + "ADJUST_IPRED_ANGLE_A_RExt_Mitsubishi_1.bit", 1, 0, 7)]
    [InlineData(Hevc + "PERSIST_RPARAM_A_RExt_Sony_3.bit", 0, 0, 8)]
    [InlineData(Vvc + "AUD_A_3.bit", 1, 1, 9)]
    [InlineData(H264 + "BA_MW_D.264", 1, 1, 10)] // exported, but never applied
    public void Aom(string sample, int subX, int subY, int seed)
    {
        string f = Insert(sample, $"aom{seed}", 4, seed, rnd => AomMessage(new(rnd.Next()), subX, subY, false));
        Reference.AssertSame(f, "-frames:v 40 -f framecrc");
        Assert.Equal(Reference.Net(f, "-frames:v 40 -f framecrc"), Reference.Net(f, "-frames:v 40 -f framecrc", "-threads 3"));
        if (seed is 1 or 2 or 9)
            Assert.NotEqual(Reference.Net(f, "-frames:v 40 -f framecrc"), Reference.Net(f, "-frames:v 40 -f framecrc", "-export_side_data film_grain"));
        ProbeCompare.Same("-show_frames", "-export_side_data", "film_grain", "-read_intervals", "%+#30", f);
        // C fails with "Cannot allocate memory" if a message has several sets, as the side data cannot be added twice (the type lacks
        // AV_SIDE_DATA_PROP_MULTI). Here the later ones are for larger pictures, so they change nothing.
        string several = Insert(sample, $"aoms{seed}", 4, seed, rnd => AomMessage(new(rnd.Next()), subX, subY, true));
        Assert.Equal(Reference.Net(f, "-frames:v 40 -f framecrc"), Reference.Net(several, "-frames:v 40 -f framecrc"));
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

    private static string Insert(string sample, bool persistent, bool color) =>
        Insert(sample, (persistent ? "p" : "") + (color ? "c" : ""), persistent ? 10 : 1, 7, rnd => (19, Message(rnd, persistent, color, sample.StartsWith(H264))));

    /// <summary>Puts a new message in front of every interval-th picture.</summary>
    private static string Insert(string sample, string tag, int interval, int seed, Func<Random, (int Type, byte[] Payload)> create)
    {
        string name = Path.Combine(Reference.DotnetDir, "artifacts/media", $"grain-{tag}-{Path.GetFileName(sample)}");
        byte[] d = File.ReadAllBytes(Reference.Fate(sample));
        var rnd = new Random(seed);
        using var o = new MemoryStream();
        int pictures = 0;
        for (int at = Next(d, 0); at < d.Length;)
        {
            int end = Next(d, at + 3), type = sample[0] == 'v' ? d[at + 4] >> 3 : sample.StartsWith(H264) ? d[at + 3] & 31 : d[at + 3] >> 1 & 63;
            bool first = sample[0] == 'v' ? type == 19 || type < 12 && (d[at + 5] & 0x80) != 0
                : sample.StartsWith(H264) ? type is 1 or 5 && (d[at + 4] & 0x80) != 0 : type < 32 && (d[at + 5] & 0x80) != 0;
            if (first && pictures++ % interval == 0)
            {
                byte[] header = sample[0] == 'v' ? [0, 0xB9] : sample.StartsWith(H264) ? [6] : [0x4E, 1];
                var (kind, payload) = create(rnd);
                WriteNal(o, header, kind, payload);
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

    private static void WriteNal(MemoryStream o, byte[] header, int type, byte[] payload)
    {
        o.Write([0, 0, 0, 1, .. header]);
        int zeros = 0;
        var size = Enumerable.Repeat((byte)255, payload.Length / 255).Append((byte)(payload.Length % 255));
        foreach (byte b in (byte[])[(byte)type, .. size, .. payload, 0x80])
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
        return Bytes(bits.ToString());
    }

    private static byte[] Bytes(string bits) => [.. Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(8 * i, 8), 2))];

    /// <summary>A user_data_registered_itu_t_t35 message with one parameter set or up to eight, the later ones partly predicted from the first.</summary>
    private static (int, byte[]) AomMessage(Random rnd, int subX, int subY, bool several)
    {
        int first = rnd.Next(8), count = several ? 2 + first % 7 : 1, firstY = 0;
        int[] firstUv = [0, 0];
        var all = new StringBuilder("1" + "0000" + Convert.ToString(count - 1, 2).PadLeft(3, '0'));
        for (int n = 0; n < count; n++)
        {
            var b = new StringBuilder();
            void U(int bits, int v) => b.Append(Convert.ToString(v & (1 << bits) - 1, 2).PadLeft(bits, '0'));
            int R(int bits)
            {
                int v = rnd.Next(1 << bits);
                U(bits, v);
                return v;
            }
            int Points(int max, bool uv)
            {
                int count = rnd.Next(4) == 0 ? 0 : rnd.Next(1, max + 1);
                U(4, count);
                if (count == 0 && !uv) return 0;
                U(3, 4); // 5 bits per step
                U(2, 1);
                if (uv) U(8, rnd.Next(100));
                for (int i = 0; i < count; i++)
                {
                    U(5, rnd.Next(1, 256 / max));
                    R(6);
                }
                return count;
            }
            int Predicted(int count)
            {
                U(9, 256 + rnd.Next(8, 24));
                U(9, 256 + rnd.Next(-9, 9));
                int bits = R(3);
                if (bits == 0) return 0;
                for (int i = 0; i < count; i++) R(bits);
                U(3, rnd.Next(3));
                return count;
            }
            U(3, first + n & 7);
            U(1, 1);
            R(16);
            U(1, 1);
            int log2 = rnd.Next(1, 4), units = n == 0 ? 0 : 4000 + n; // the first set is for all pictures
            U(4, log2);
            U(12, units);
            U(12, units);
            bool lumaOnly = subX == 0 && subY == 0 && rnd.Next(3) == 0;
            U(1, lumaOnly ? 1 : 0);
            if (!lumaOnly) U(2, subX << 1 | subY);
            U(1, 0);
            bool predict = n > 0 && rnd.Next(2) == 0, fromLuma = false;
            U(1, predict ? 1 : 0);
            int y = predict && R(1) != 0 ? Predicted(firstY) : Points(14, false);
            if (n == 0) firstY = y;
            bool[] predicted = [false, false];
            int[] uv = [0, 0];
            if (!lumaOnly)
            {
                fromLuma = R(1) != 0;
                for (int c = 0; c < 2 && !fromLuma; c++)
                {
                    predicted[c] = predict && R(1) != 0;
                    uv[c] = predicted[c] ? Predicted(firstUv[c]) : Points(10, true);
                    if (n == 0) firstUv[c] = uv[c];
                }
            }
            R(2);
            int lag = R(2), coefficients = 2 * lag * (lag + 1);
            void Coefficients(int count)
            {
                U(2, 1);
                for (int i = 0; i < count; i++) U(6, 32 + rnd.Next(-4, 5));
            }
            if (y > 0) Coefficients(coefficients);
            for (int c = 0; c < 2; c++)
                if (fromLuma || uv[c] > 0) Coefficients(coefficients + (y > 0 ? 1 : 0));
            U(2, 1);
            R(2);
            for (int c = 0; c < 2; c++)
                if (uv[c] > 0 && !predicted[c])
                {
                    R(8);
                    R(8);
                    U(9, 256 + rnd.Next(-40, 40));
                }
            R(1);
            R(1);
            b.Append('0', 16 + (8 - (b.Length + 9) % 8) % 8); // the size may be larger than needed
            all.Append('0').Append(Convert.ToString((b.Length + 9) / 8, 2).PadLeft(8, '0')).Append(b);
        }
        return (4, [0xB5, 0x58, 0x90, 1, .. Bytes(all.ToString())]);
    }
}
