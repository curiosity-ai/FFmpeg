using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>H.264 and HEVC streams that were cut, joined or changed, and decoder options that only matter for them: the same frames as C.</summary>
public sealed class H26xDamageTests
{
    private const string Decode = "-f framecrc";

    /// <summary>The NAL units of a byte stream, each with a start code of three bytes.</summary>
    private static List<byte[]> Nals(string sample)
    {
        var d = File.ReadAllBytes(Fate(sample));
        List<byte[]> list = [];
        for (int i = d.AsSpan().IndexOf("\0\0\x01"u8); i < d.Length;)
        {
            int next = d.AsSpan(i + 3).IndexOf("\0\0\x01"u8), end = next < 0 ? d.Length : i + 3 + next;
            list.Add(d[i..end]);
            i = end;
        }
        return list;
    }

    private static void WithFile(IEnumerable<byte[]> nals, string extension, Action<string> check)
    {
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + extension);
        File.WriteAllBytes(tmp, [.. nals.SelectMany(static n => (byte[])[0, .. n])]);
        try { check(tmp); }
        finally { File.Delete(tmp); }
    }

    private static List<byte[]> Cut(string sample, int nal, int length, int count)
    {
        var n = Nals(sample);
        n[nal] = n[nal][..length];
        return [.. n.Take(count)];
    }

    /// <summary>A parameter set without its end is used as far as it goes. The reader gives zeros there.</summary>
    [Fact]
    public void CutPictureParameterSet() => WithFile(Cut("h264-conformance/CVCANLMA2_Sony_C.jsv", 13, 6, 20), ".264", static f => AssertSame(f, Decode));

    /// <summary>The bypass decoder of C for x86 does not advance at the end of the slice, which changes what the macroblocks behind it read.</summary>
    [Theory]
    [InlineData(5, 590)]
    [InlineData(7, 359)]
    public void CutCabacSlice(int nal, int length) =>
        WithFile(Cut("h264-conformance/FRext/HCAMFF1_HHI.264", nal, length, 30), ".264", static f => AssertSame(f, Decode));

    [Theory]
    [InlineData("-ec 1")]
    [InlineData("-ec 2")]
    [InlineData("-ec favor_inter")]
    [InlineData("-ec guess_mvs+deblock+favor_inter")]
    public void ConcealmentOptions(string options) =>
        WithFile(Cut("h264-conformance/CABA2_Sony_E.jsv", 30, 100, 60), ".264", f => AssertSame(f, Decode, options));

    /// <summary>Coefficients that a damaged slice left behind are in the next stream, which has more bits per sample.</summary>
    [Fact]
    public void BitDepthChange()
    {
        var a = Nals("h264/reinit-small_422_9-to-small_420_9.h264");
        WithFile([.. a.Take(5), .. Nals("h264-conformance/HCBP2_HHI_A.264").Take(105), .. a.Skip(5).Take(30)], ".264",
            static f => AssertSame(f, Decode, "-cpuflags 0")); // the scaler to the first format is not the same with SIMD
    }

    [Theory]
    [InlineData("h264/h264_intra_first-small.ts", "-flags -output_corrupt")]
    [InlineData("h264/h264_intra_first-small.ts", "-flags2 -showall")]
    [InlineData("h264/h264_intra_first-small.ts", "-skip_gray 1")]
    [InlineData("h264/h264_intra_first-small.ts", "-noref_gray 0")]
    [InlineData("h264/interlaced_crop.mp4", "-flags2 ignorecrop")]
    [InlineData("h264/h264_intra_first-small.ts", "-flags2 ignorecrop")]
    [InlineData("h264-conformance/CAMA3_Sand_E.264", "-strict 1")]
    [InlineData("hevc-conformance/CONFWIN_A_Sony_1.bit", "-flags2 ignorecrop")]
    [InlineData("hevc-conformance/RAP_A_docomo_4.bit", "-flags -output_corrupt")]
    [InlineData("hevc-conformance/VPSID_A_VIDYO_2.bit", "-apply_defdispwin 1")]
    public void DecoderOptions(string sample, string options) => AssertSame(Fate(sample), Decode, options);

    /// <summary>-strict takes the number of reordered pictures from the level when the stream does not name it.</summary>
    [Theory]
    [InlineData("MR1_BT_A.h264", "strict")]
    [InlineData("CAMA3_Sand_E.264", "1")]
    [InlineData("CAMA3_Sand_E.264", "normal")]
    public void StrictDelay(string sample, string strict) => ProbeCompare.Same("-strict", strict, "-show_streams", Fate("h264-conformance/" + sample));

    /// <summary>A parameter set that the parser of C rejects and its decoder accepts: the parser reads on in the next unit.</summary>
    [Fact]
    public void ParserReadsBehindParameterSet()
    {
        var n = Nals("h264-conformance/MR2_TANDBERG_E.264");
        n[1][4] ^= 4;
        WithFile(n, ".264", static f => ProbeCompare.Same("-show_streams", "-show_packets", "-f", "h264", f));
    }

    /// <summary>The SEI message behind the first slice still counts for the first picture, which comes out later.</summary>
    [Theory]
    [InlineData("h264/late-sei.mp4")]
    public void PropertiesKnownAtOutput(string sample) => ProbeCompare.Same("-show_frames", Fate(sample));

    /// <summary>SEI messages of the extradata hold for all pictures, also when no packet repeats them.</summary>
    [Fact]
    public void SideDataOfTheExtradata()
    {
        ProbeCompare.Same("-side_data_prefer_packet", "all", "-select_streams", "v", "-show_frames", Fate("hevc/dv84.mov"));
        ProbeCompare.Same("-show_frames", Media("h26x-nosei.mov", $"-i {Fate("hevc/dv84.mov")} -map 0:v:0 -c copy -bsf filter_units=remove_types=39"));
    }

    [Theory]
    [InlineData("-export_side_data", "255")]
    [InlineData("-export_side_data", "mvs+venc_params-mvs")]
    [InlineData("-flags2", "268435456")]
    public void ExportFlags(string option, string value) => ProbeCompare.Same(option, value, "-read_intervals", "%+#10", "-show_frames", Fate("h264-conformance/CAPAMA3_Sand_F.264"));

    /// <summary>A picture hash as prefix message with the number 256, as HM 8.1 wrote it. The hash is wrong, so that the picture is an error.</summary>
    [Theory]
    [InlineData("crccheck")]
    [InlineData("crccheck+explode")]
    public void OldPictureHash(string detect)
    {
        var nals = Nals("hevc-conformance/AMP_A_Samsung_4.bit");
        int third = nals.Select(static (n, i) => (n, i)).Where(static x => (x.n[3] >> 1 & 63) < 32 && x.n[5] >> 7 != 0).ElementAt(2).i;
        nals.Insert(third, [0, 0, 1, 39 << 1, 1, 0xFF, 1, 49, 0, .. Enumerable.Repeat((byte)0x55, 48), 0x80]);
        WithFile(nals, ".hevc", f => AssertSame(f, Decode, "-err_detect " + detect));
    }

    /// <summary>Encrypted streams without a key: no picture can be decoded, and the output still has the size and format that the analysis found.</summary>
    [Fact]
    public void NothingDecoded()
    {
        string output = Path.Combine(Path.GetTempPath(), $"nothing-{Guid.NewGuid():N}.crc");
        string[] args = ["-v", "quiet", "-nostdin", "-bitexact", "-i", Fate("mov/mov-3elist-encrypted.mov"), "-bitexact", "-f", "framecrc", "-y", output];
        try
        {
            int code = ExecTo(output, Path.Combine(RefDir, "ffmpeg"), args).Code;
            string expected = File.ReadAllText(output);
            File.Delete(output);
            Assert.Equal(code, Tool.Program.Main(args));
            Assert.Contains("640x480", expected);
            Assert.Equal(expected, File.ReadAllText(output));
        }
        finally { File.Delete(output); }
    }

    private static byte[] Sei(params (int Type, string Bits)[] messages)
    {
        List<byte> d = [6];
        foreach (var (type, bits) in messages)
        {
            string b = bits + "1";
            b += new string('0', -b.Length & 7);
            d.AddRange([(byte)type, (byte)(b.Length / 8)]);
            for (int i = 0; i < b.Length; i += 8) d.Add(Convert.ToByte(b.Substring(i, 8), 2));
        }
        d.Add(0x80);
        for (int i = 2, zeros = 0; i < d.Count; i++) // emulation prevention
        {
            if (zeros >= 2 && d[i] <= 3) { d.Insert(i, 3); zeros = 0; }
            else zeros = d[i] == 0 ? zeros + 1 : 0;
        }
        return [0, 0, 1, .. d];
    }

    private static string B(int value, int count) => Convert.ToString(value, 2).PadLeft(count, '0');

    /// <summary>Frame packing and display orientation of H.264 hold for one access unit.</summary>
    [Fact]
    public void OrientationEndsWithTheAccessUnit()
    {
        var n = Nals("h264-conformance/CABA2_Sony_E.jsv");
        n.Insert(2, Sei((45, "10" + B(3, 7) + "0" + B(1, 6) + "000" + "000" + B(0, 24) + "10"), (47, "010" + B(0x4000, 16) + "10")));
        WithFile(n.Take(20), ".264", static f => ProbeCompare.Same("-show_frames", f));
    }
}
