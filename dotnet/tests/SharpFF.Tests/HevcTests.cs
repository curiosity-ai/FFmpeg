using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Subset of the comparisons; tools/hevc-conformance.sh runs all JCT-VC streams of tests/fate/hevc.mak.</summary>
public class HevcTests
{
    private const string Decode = "-map 0:v:0 -f framecrc", Copy = "-map 0:v:0 -c copy -f framecrc";

    [Theory]
    [InlineData("CIP_A_Panasonic_3.bit")]           // constrained intra prediction
    [InlineData("TSKIP_A_MS_3.bit")]                // transform skip
    [InlineData("SLIST_A_Sony_4.bit")]              // scaling lists
    [InlineData("MAXBINS_A_TI_4.bit")]
    [InlineData("WPP_B_ericsson_MAIN_2.bit")]       // entry points, one slice per row
    [InlineData("WPP_F_ericsson_MAIN10_2.bit")]     // dependent slices, 10 bit
    [InlineData("ENTP_A_Qualcomm_1.bit")]           // slice header extension, offsets
    [InlineData("LTRPSPS_A_Qualcomm_1.bit")]        // long-term references
    [InlineData("RAP_A_docomo_4.bit")]              // starts with a CRA picture: skipped RASL
    [InlineData("RAP_B_Bossen_1.bit")]              // missing references
    [InlineData("NoOutPrior_A_Qualcomm_1.bit")]
    [InlineData("ipcm_B_NEC_3.bit")]
    [InlineData("CONFWIN_A_Sony_1.bit")]            // cropping
    [InlineData("TSCL_A_VIDYO_5.bit")]              // temporal layers
    [InlineData("TMVP_A_MS_3.bit")]
    [InlineData("WP_B_Toshiba_3.bit")]              // weighted prediction
    [InlineData("INITQP_B_Sony_1.bit")]             // 10 bit, negative QP
    [InlineData("Main_422_10_A_RExt_Sony_1.bin")]
    [InlineData("IPCM_B_RExt_NEC.bit")]
    [InlineData("MVHEVCS_A.bit")]                   // base layer of a multiview stream
    public void Conformance(string file) => AssertSame(Fate("hevc-conformance/" + file), Decode);

    [Theory]
    [InlineData("12bit-444-qp74.hevc")]
    [InlineData("cbf_cr_cb_TUDepth_4_circle.h265")]
    [InlineData("tiles_nodeblock.hevc")]
    [InlineData("tile_row_order_multislice.hevc")]
    [InlineData("tile_row_order_dslice.hevc")]
    [InlineData("flush-reuse.hevc")]
    [InlineData("pir.hevc")]
    [InlineData("paired_fields.hevc")]
    [InlineData("hevc-monochrome.hevc")]
    [InlineData("mv_nuh_layer_id.bit")]
    [InlineData("multiview.mov")]
    public void FateSample(string file) => AssertSame(Fate("hevc/" + file), Decode);

    /// <summary>The file ends in the middle of a slice: CABAC decoding runs on behind the end of the data.</summary>
    [Fact]
    public void TruncatedSlice() => AssertSame(Fate("mpegts/loewe.ts"), "-map 0:v -fps_mode passthrough -f framecrc");

    /// <summary>The alpha plane comes from a second layer.</summary>
    [Fact]
    public void AlphaLayer() => AssertSame(Fate("hevc/alpha.mp4"), Decode);

    /// <summary>MV-HEVC: both views from one decoder output, or the second one alone.</summary>
    [Theory]
    [InlineData("hevc-conformance/MVHEVCS_B.bit", "-1")]
    [InlineData("hevc-conformance/MVHEVCS_E.bit", "1,0")]
    [InlineData("hevc-conformance/MVHEVCS_F.bit", "1")]
    [InlineData("hevc/multiview.mov", "-1")]
    [InlineData("hevc/pico-mv-hevc.mp4", "-1")]
    [InlineData("hevc/mv_nuh_layer_id.bit", "-1")]
    public void ViewIds(string file, string ids) => AssertSame(Fate(file), Decode, "-view_ids " + ids);

    [Theory]
    [InlineData("hevc-conformance/MVHEVCS_A.bit", "-map 0:view:0 -map 0:view:1 -vf setpts=N:strip_fps=1")]
    [InlineData("hevc-conformance/MVHEVCS_A.bit", "-map 0:v:view:all")]
    [InlineData("hevc-conformance/MVHEVCS_A.bit", "-filter_complex [0:v:vidx:0][0:v:vidx:1]overlay=100:100")]
    [InlineData("hevc/multiview.mov", "-map 0:v:vpos:left -map 0:v:vpos:right")]
    public void ViewSpecifiers(string file, string args) => AssertSame(Fate(file), args + " -f framecrc");

    /// <summary>
    /// Damaged slice data of tiles: the same blocks are decoded as in C. The other blocks show an old picture; which one depends in C on
    /// when the threads of the tool give frames back, so most damaged streams have no fixed result.
    /// </summary>
    [Theory]
    [InlineData("hevc-conformance/TILES_B_Cisco_1.bit", 1)]
    [InlineData("hevc-conformance/TILES_B_Cisco_1.bit", 2)]
    [InlineData("hevc-conformance/TILES_B_Cisco_1.bit", 3)]
    public void DamagedSameAsC(string file, int seed)
    {
        byte[] d = File.ReadAllBytes(Fate(file));
        int from = d.AsSpan().IndexOf("mdat"u8), to = d.Length;
        if (from >= 0) to = from - 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(from - 4));
        from = Math.Max(from, 0) + 2000;
        var r = new Random(seed);
        for (int i = 0; i < 6; i++) d[r.Next(from, to)] ^= (byte)(1 << r.Next(8));
        string tmp = Path.Combine(Path.GetTempPath(), $"hevc-{Guid.NewGuid():N}{Path.GetExtension(file)}");
        try
        {
            File.WriteAllBytes(tmp, d);
            AssertSame(tmp, "-frames:v 40 " + Decode);
        }
        finally { File.Delete(tmp); }
    }

    /// <summary>The scaling lists of a damaged PPS go on after its end: C reads the bytes that follow, and stops there.</summary>
    [Fact]
    public void DamagedPpsReadsPastTheEnd() => Reference.AssertDamagedSame("hevc-conformance/TILES_B_Cisco_1.bit", "244054:228 266319:210", Decode);

    /// <summary>The last frame carries the discard flag of the edit list.</summary>
    [Fact]
    public void DiscardedFrame() => AssertSame(Fate("mov/elst_ends_betn_b_and_i.mp4"), Decode);

    private static string X265(string name, string args = "info=0", string format = "yuv420p", string size = "400x226", string options = "") => Media("hevc-" + name,
        $"-f lavfi -i testsrc2=s={size}:r=25,noise=alls=10:allf=t:all_seed=1 -frames:v 25 -pix_fmt {format} -c:v libx265 {options} -x265-params log-level=none:pools=2:{args}",
        systemFFmpeg: true);

    [Theory]
    [InlineData("medium.hevc", "info=0", "yuv420p")]
    [InlineData("slow.hevc", "rect=1:amp=1:tskip=1:weightb=1:bframes=5:ref=5:rd=4", "yuv420p")]
    [InlineData("lossless.hevc", "lossless=1", "yuv420p")]
    [InlineData("wpp.hevc", "wpp=1:slices=2:ctu=32", "yuv420p")]
    [InlineData("ctu16.hevc", "ctu=16:min-cu-size=8", "yuv420p")]
    [InlineData("lists.hevc", "scaling-list=default:cu-lossless=1:constrained-intra=1", "yuv420p")]
    [InlineData("strong.hevc", "deblock=6,6:crf=45", "yuv420p")]
    [InlineData("10bit.hevc", "weightb=1", "yuv420p10le")]
    [InlineData("12bit.hevc", "weightb=1", "yuv420p12le")]
    [InlineData("422.hevc", "scaling-list=default", "yuv422p")]
    [InlineData("422-10bit.hevc", "info=0", "yuv422p10le")]
    [InlineData("422-12bit.hevc", "info=0", "yuv422p12le")]
    [InlineData("444.hevc", "info=0", "yuv444p")]
    [InlineData("444-10bit.hevc", "scaling-list=default", "yuv444p10le")]
    [InlineData("444-12bit.hevc", "info=0", "yuv444p12le")]
    [InlineData("gray.hevc", "info=0", "gray")]
    [InlineData("gray10.hevc", "info=0", "gray10le")]
    [InlineData("opengop.mp4", "keyint=8:open-gop=1", "yuv420p")]
    [InlineData("opengop.ts", "keyint=8:open-gop=1", "yuv420p10le")]
    public void Libx265(string name, string args, string format) => AssertSame(X265(name, args, format), Decode);

    [Theory]
    [InlineData("medium.hevc", "info=0", "yuv420p")]
    [InlineData("wpp.hevc", "wpp=1:slices=2:ctu=32", "yuv420p")]
    [InlineData("opengop.mp4", "keyint=8:open-gop=1", "yuv420p")]
    [InlineData("opengop.ts", "keyint=8:open-gop=1", "yuv420p10le")]
    public void ParserAndStreamCopy(string name, string args, string format) => AssertSame(X265(name, args, format), Copy);

    /// <summary>Damaged streams may only raise SharpFFException, and must come to an end.</summary>
    [Theory]
    [InlineData("medium.hevc", "info=0", "yuv420p")]
    [InlineData("slow.hevc", "rect=1:amp=1:tskip=1:weightb=1:bframes=5:ref=5:rd=4", "yuv420p")]
    [InlineData("wpp.hevc", "wpp=1:slices=2:ctu=32", "yuv420p")]
    [InlineData("422-10bit.hevc", "info=0", "yuv422p10le")]
    [InlineData("444-12bit.hevc", "info=0", "yuv444p12le")]
    public void Damaged(string name, string args, string format)
    {
        byte[] good = File.ReadAllBytes(X265(name, args, format));
        string tmp = Path.GetTempFileName();
        try
        {
            for (int seed = 0; seed < 24; seed++)
            {
                var r = new Random(seed);
                byte[] d = [.. good];
                int from = seed % 4 == 3 ? 0 : 120; // every fourth run also damages the parameter sets
                for (int i = r.Next(1, 30); i > 0; i--) d[r.Next(from, from == 0 ? 120 : d.Length)] = (byte)r.Next(256);
                if (seed % 3 == 0) d = d[..r.Next(d.Length / 3, d.Length)];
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
            using var d = FormatRegistry.Open(path, "hevc");
            using var dec = CodecRegistry.CreateDecoder(d.Streams[0].Par);
            using var p = new Packet();
            using var f = new Frame();
            int frames = 0;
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
    }

    /// <summary>Size and depth change in mid-stream: the rebuilt filter graph keeps the properties of the first one, chroma location included.</summary>
    [Fact]
    public void ParameterChange() =>
        AssertSame(Fate("hevc/paramchange_yuv420p_yuv420p10.hevc"), "-fps_mode passthrough -frames:v 20 -sws_flags area+accurate_rnd+bitexact -f framecrc");
}
