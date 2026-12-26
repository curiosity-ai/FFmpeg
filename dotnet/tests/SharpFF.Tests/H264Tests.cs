using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Subset of the comparisons; tools/h264-conformance.sh runs all JVT streams of tests/fate/h264.mak.</summary>
public class H264Tests
{
    private const string Decode = "-map 0:v:0 -f framecrc";

    [Theory]
    [InlineData("AUD_MW_E.264")]              // CAVLC baseline
    [InlineData("BA1_FT_C.264")]              // multiple slices
    [InlineData("CI1_FT_B.264")]              // CABAC, data partitioning
    [InlineData("MR2_TANDBERG_E.264")]        // reference reordering, MMCO
    [InlineData("MR9_BT_B.h264")]             // MMCO with MBAFF
    [InlineData("CAPCM1_Sand_E.264")]         // PCM macroblocks
    [InlineData("CVWP5_TOSHIBA_E.264")]        // weighted prediction, fields
    [InlineData("camp_mot_mbaff0_full.26l")]  // implicit weights, MBAFF
    [InlineData("CVMANL2_TOSHIBA_B.264")]     // PAFF
    [InlineData("CVSEFDFT3_Sony_E.jsv")]     // field pictures, SEI
    [InlineData("FRext/HPCV_BRCM_A.264")]     // 8x8 transform, CAVLC
    [InlineData("FRext/Freh12_B.264")]        // interlaced High
    [InlineData("FRext/Hi422FR1_SONY_A.jsv")] // 4:2:2 10 bit
    [InlineData("FRext/Hi422FR10_SONY_B.264")]
    [InlineData("FRext/HPCVMOLQ_BRCM_B.264")] // monochrome
    [InlineData("FRext/FRExt4_Panasonic.avc")]
    public void Conformance(string file) => AssertSame(Fate("h264-conformance/" + file), Decode);

    /// <summary>Damaged MBAFF macroblocks, whose vectors do not fit their type: the loop filter must go by the type, as in C.</summary>
    [Theory]
    [InlineData(115359, 81)]
    [InlineData(124998, 90)]
    public void DamagedMbaff(int position, byte value)
    {
        var d = File.ReadAllBytes(Fate("h264-conformance/CAMA3_Sand_E.264"));
        d[position] = value;
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".264");
        File.WriteAllBytes(tmp, d);
        try { AssertSame(tmp, Decode); }
        finally { File.Delete(tmp); }
    }

    /// <summary>An invalid total_zeros code of a luma DC block, whose first scan position is outside of the block.
    /// The rest of the field is concealed, and C's pictures differ from run to run (3 results in 23 runs), but it always returns all 300 frames.</summary>
    [Fact]
    public void DamagedLumaDc()
    {
        var d = File.ReadAllBytes(Fate("h264-conformance/FRext/HPCVFLNL_BRCM_A.264"));
        d[61269] = 0x97;
        string tmp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".264");
        File.WriteAllBytes(tmp, d);
        try { Assert.Equal(300, DecodeAll(tmp)); }
        finally { File.Delete(tmp); }
    }

    [Theory]
    [InlineData("data_partitioning.h264")]
    [InlineData("data_partitioning_ab.h264")]
    [InlineData("intra_refresh.h264")]
    [InlineData("lossless.h264")]
    [InlineData("extreme-plane-pred.h264")]
    [InlineData("sps-reorder-transition.h264")]
    [InlineData("mixed-nal-coding.mp4")]
    [InlineData("unescaped_extradata.mp4")]
    [InlineData("twofields_packet.mp4")]
    public void FateSample(string file) => AssertSame(Fate("h264/" + file), Decode);

    private static string X264(string name, string args, string size = "400x226", string format = "yuv420p") => Media("h264-" + name,
        $"-f lavfi -i testsrc2=s={size}:r=25,noise=alls=10:allf=t:all_seed=1 -frames:v 25 -pix_fmt {format} -c:v libx264 {args}", systemFFmpeg: true);

    [Theory]
    [InlineData("medium.h264", "-preset medium", "yuv420p")]
    [InlineData("slow-cavlc.h264", "-preset slow -coder 0", "yuv420p")]
    [InlineData("temporal.h264", "-bf 3 -x264opts direct=temporal:weightp=2", "yuv420p")]
    [InlineData("slices.h264", "-slices 4 -x264opts cqm=jvt", "yuv420p")]
    [InlineData("lossless.h264", "-qp 0", "yuv420p")]
    [InlineData("444.h264", "", "yuv444p")]
    [InlineData("422.h264", "", "yuv422p")]
    [InlineData("10bit.h264", "", "yuv420p10le")]
    [InlineData("422-10bit.h264", "-coder 0", "yuv422p10le")]
    [InlineData("gray.h264", "", "gray")]
    [InlineData("medium.mp4", "", "yuv420p")]
    public void Libx264(string name, string args, string format) => AssertSame(X264(name, args, format: format), Decode);

    [Theory]
    [InlineData("mbaff.h264", "", "yuv420p")]
    [InlineData("mbaff-cavlc.h264", "-coder 0", "yuv420p")]
    [InlineData("mbaff-10bit.h264", "", "yuv420p10le")]
    [InlineData("mbaff-444.h264", "", "yuv444p")]
    [InlineData("mbaff-422-10bit.h264", "-coder 0", "yuv422p10le")]
    [InlineData("mbaff-444-10bit.h264", "", "yuv444p10le")]
    public void Libx264Interlaced(string name, string args, string format) =>
        AssertSame(X264(name, args + " -flags +ildct+ilme -x264opts tff=1", "400x240", format), Decode);

    /// <summary>Pictures without noise: whole rows of macroblocks are still or move by whole samples and are predicted by one copy.</summary>
    [Theory]
    [InlineData("yuv420p", 0)]
    [InlineData("yuv422p", 0)]
    [InlineData("yuv444p", 0)]
    [InlineData("yuv422p10le", 0)]
    [InlineData("yuv444p10le", 0)]
    [InlineData("yuv422p", 1)]
    [InlineData("yuv444p", 1)]
    public void StillMacroblocks(string format, int moving) => AssertSame(Media($"h264-still-{moving}-{format}.h264",
        $"-f lavfi -i testsrc2=s=400x240:r=25{(moving != 0 ? ",scroll=h=0.0125:v=0.0084" : "")} -frames:v 25 -pix_fmt {format} -c:v libx264 -bf 3", systemFFmpeg: true), Decode);

    [Fact]
    public void ParserAndStreamCopy() => AssertSame(X264("medium.h264", "-preset medium"), "-map 0:v:0 -c copy -f framecrc");

    /// <summary>Damaged streams may only raise SharpFFException, and must come to an end.</summary>
    [Theory]
    [InlineData("medium.h264", "-preset medium", "yuv420p", "400x226")]
    [InlineData("slow-cavlc.h264", "-preset slow -coder 0", "yuv420p", "400x226")]
    [InlineData("mbaff.h264", " -flags +ildct+ilme -x264opts tff=1", "yuv420p", "400x240")]
    [InlineData("422-10bit.h264", "-coder 0", "yuv422p10le", "400x226")]
    [InlineData("444.h264", "", "yuv444p", "400x226")]
    public void Damaged(string name, string args, string format, string size)
    {
        byte[] good = File.ReadAllBytes(X264(name, args, size, format));
        string tmp = Path.GetTempFileName();
        try
        {
            for (int seed = 0; seed < 24; seed++)
            {
                var r = new Random(seed);
                byte[] d = [.. good];
                int from = seed % 4 == 3 ? 0 : 200; // every fourth run also damages the parameter sets
                for (int i = r.Next(1, 30); i > 0; i--) d[r.Next(from, from == 0 ? 200 : d.Length)] = (byte)r.Next(256);
                if (seed % 3 == 0) d = d[..r.Next(d.Length / 3, d.Length)];
                File.WriteAllBytes(tmp, d);
                DecodeAll(tmp);
            }
        }
        finally { File.Delete(tmp); }
    }

    private static int DecodeAll(string path)
    {
        int frames = 0;
        try
        {
            using var d = FormatRegistry.Open(path, "h264");
            using var dec = CodecRegistry.CreateDecoder(d.Streams[0].Par);
            using var p = new Packet();
            using var f = new Frame();
            while (d.ReadFrame(p))
            {
                try { dec.Send(p); } catch (SharpFFException) { }
                while (dec.TryReceive(f)) frames++;
                p.Unref();
            }
            dec.SendEof();
            while (dec.TryReceive(f)) frames++;
            Assert.InRange(frames, 0, 1000);
        }
        catch (SharpFFException) { }
        return frames;
    }
}
