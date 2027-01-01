using System.Text;
using SharpFF.Util;
using static SharpFF.Tests.FilterTests;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Packets through bitstream filters; every line is "sample|stream|filters|muxer". The output files must be equal.</summary>
public class BitstreamFilterTests
{
    private static void Same(string lines) => Run(lines, static l =>
    {
        string[] f = l.Split('|');
        string output = Path.Combine(Path.GetTempPath(), $"bsf-{Guid.NewGuid():N}");
        string[] args = ["-bitexact", "-i", Fate(f[0]), "-map", "0:" + f[1], "-c", "copy", "-bitexact", "-bsf", f[2], "-f", f[3], "-y", output];
        try
        {
            Reference.FFmpeg(args);
            byte[] expected = File.ReadAllBytes(output);
            File.Delete(output);
            Assert.Equal(0, Tool.Program.Main(["-v", "quiet", .. args]));
            byte[] actual = File.ReadAllBytes(output);
            Assert.True(expected.Length > 0, "no output");
            if (f[3] == "framecrc") Assert.Equal(Encoding.Latin1.GetString(expected), Encoding.Latin1.GetString(actual));
            else Assert.True(expected.AsSpan().SequenceEqual(actual), $"{expected.Length} bytes, port {actual.Length}, first difference at {expected.AsSpan().CommonPrefixLength(actual)}");
        }
        finally { File.Delete(output); }
    });

    /// <summary>Command lines of FATE for filters of caption and subtitle packets, and an AHX file made of MPEG audio frames.</summary>
    [Fact]
    public void Subtitles()
    {
        string mcc = Path.GetFullPath(Path.Combine(DotnetDir, "..", "tests", "ref", "fate", "sub-mcc-remux")), ahx = Path.Combine(Path.GetTempPath(), $"bsf-{Guid.NewGuid():N}.adx");
        byte[] header = [0x80, 0, 0, 0x20, 16, 0, 0, 1, 0, 0, 0x56, 0x22, .. new byte[18], .. "(c)CRI"u8];
        File.WriteAllBytes(ahx, [.. header, .. File.ReadAllBytes(Media("bsf-ahx.mp2", "-f lavfi -i sine=r=22050:d=2 -c:a mp2 -b:a 64k"))]);
        string mccOut = "-override_time_code_rate ntsc -creation_time 1970-01-02T00:00:00 -f mcc";
        string pgs = Fate("sub/pgs_sub.sup");
        try
        {
            foreach (string l in new[]
            {
                $"-f mcc -i {mcc} -map 0:s -c copy -bsf eia608_to_smpte436m=cdp_frame_rate=60000/1001:initial_cdp_sequence_cntr=65535:line_number=11 {mccOut}",
                $"-f mcc -i {mcc} -map 0:s -c copy -bsf eia608_to_smpte436m -f framecrc",
                $"-eia608_extract 0 -f mcc -i {mcc} -map 0:d -c copy -bsf smpte436m_to_eia608 {mccOut}",
                $"-eia608_extract 0 -f mcc -i {mcc} -map 0:d -c copy -bsf smpte436m_to_eia608 -f framecrc",
                $"-i {pgs} -copyts -c:s copy -bsf pgs_frame_merge -f framecrc",
                $"-i {pgs} -copyts -c:s copy -bsf pgs_frame_merge,setts=duration=if(gt(DURATION\\,0)\\,DURATION\\,if(eq(PTS\\,NOPTS)\\,0\\,if(eq(NEXT_PTS\\,NOPTS)\\,0\\,NEXT_PTS-PTS))):pts=PTS -f matroska",
                $"-i {ahx} -c copy -f framecrc",
                $"-i {ahx} -c copy -bsf ahx_to_mp2 -f framecrc",
                $"-i {ahx} -c copy -bsf ahx_to_mp2 -f mp2",
            })
            {
                string output = ahx + ".out";
                string[] args = ["-bitexact", .. l.Split(' '), "-bitexact", "-y", output];
                try
                {
                    Reference.FFmpeg(args);
                    byte[] expected = File.ReadAllBytes(output);
                    File.Delete(output);
                    Assert.True(Tool.Program.Main(["-v", "error", .. args]) == 0, l);
                    byte[] actual = File.ReadAllBytes(output);
                    Assert.True(expected.Length > 0, "no output: " + l);
                    Assert.True(expected.AsSpan().SequenceEqual(actual), $"{l}: {expected.Length} bytes, port {actual.Length}, first difference at {expected.AsSpan().CommonPrefixLength(actual)}");
                }
                finally { File.Delete(output); }
            }
        }
        finally { File.Delete(ahx); }
    }

    [Fact]
    public void Filters() => Same("""
        apv/profile_400-10.apv|v|apv_metadata|apv
        apv/profile_422-10.apv|v|apv_metadata|apv
        av1-test-vectors/av1-1-b8-02-allintra.ivf|v|av1_metadata|rawvideo
        av1-test-vectors/av1-1-b8-03-sizeup.ivf|v|av1_metadata|rawvideo
        av1-test-vectors/av1-1-b8-22-svc-L2T2.ivf|v|av1_metadata|rawvideo
        av1-test-vectors/av1-1-b10-23-film_grain-50.ivf|v|av1_metadata|rawvideo
        av1/non_uniform_tiling.ivf|v|av1_metadata|rawvideo
        av1/seq_hdr_op_param_info.ivf|v|av1_metadata|rawvideo
        h264-conformance/SVA_Base_B.264|v|h264_metadata|h264
        h264-conformance/CVSE2_Sony_B.jsv|v|h264_metadata|h264
        h264-conformance/MR1_BT_A.h264|v|h264_metadata|h264
        h264/interlaced_crop.mp4|v|filter_units=discard=nonref|h264
        h264/interlaced_crop.mp4|v|filter_units=discard=nonkey|h264
        h264-conformance/SVA_Base_B.264|v|h264_metadata=sei_user_data=dc45e9bde2d19e43dc45e9bde2d19e43+hello:aud=insert:display_orientation=insert:rotate=90|h264
        hevc-conformance/HRD_A_Fujitsu_2.bit|v|hevc_metadata|hevc
        hevc-conformance/WPP_F_ericsson_MAIN_2.bit|v|hevc_metadata|hevc
        hevc-conformance/AMP_A_Samsung_4.bit|v|hevc_metadata=colour_primaries=0:transfer_characteristics=0:matrix_coefficients=3|hevc
        vvc-conformance/APSALF_A_2.bit|v|vvc_metadata|vvc
        vvc-conformance/HRD_A_3.bit|v|vvc_metadata|vvc
        vvc-conformance/VPS_A_3.bit|v|vvc_metadata|vvc
        h264/sei-1.h264|v|h264_metadata=aud=insert:delete_filler=1|h264
        h264/interlaced_crop.mp4|v|h264_metadata=level=auto:tick_rate=60:crop_left=2:crop_bottom=4:video_format=5|mov
        h264/interlaced_crop.mp4|v|h264_metadata=sample_aspect_ratio=4/3:colour_primaries=9:fixed_frame_rate_flag=1:display_orientation=extract|framecrc
        h264/interlaced_crop.mp4|v|h264_redundant_pps|framecrc
        hevc-conformance/WPP_F_ericsson_MAIN_2.bit|v|hevc_metadata=level=auto:aud=insert:crop_right=16:tick_rate=25:num_ticks_poc_diff_one=1|hevc
        lcevc/8bit_2D.lcevc|0|lcevc_metadata|lcevc
        lcevc/8bit_2D_vui.lcevc|0|lcevc_metadata|lcevc
        lcevc/8bit_2D_vui.lcevc|0|lcevc_metadata=overscan_appropriate_flag=1:video_format=3|lcevc
        dts/master_audio_7.1_24bit.dts|a|dca_core|dts
        eac3/the_great_wall_7.1.eac3|a|eac3_core|eac3
        dv/dvcprohd_720p50.mov|v|noise=100,dv_error_marker=color=blue|avi
        dv/dvcprohd_720p50.mov|v|dv_error_marker|avi
        dv/dvcprohd_1080p25.mov|v|noise=20,dv_error_marker=sta=notok+b|framecrc
        dv/dvcprohd_1080p25.mov|v|noise=20,dv_error_marker=sta=+b|framecrc
        dv/dvcprohd_1080p25.mov|v|noise=20,dv_error_marker=sta=-b-ok|framecrc
        dv/dvcprohd_1080p25.mov|v|noise=20,dv_error_marker=sta=0x0404|framecrc
        dv/dvcprohd_1080p25.mov|v|noise=20,dv_error_marker=sta=a+0x10-res|framecrc
        dv/dvcprohd_1080p25.mov|v|noise=20,dv_error_marker=sta=default|framecrc
        dv/dvcprohd_1080p25.mov|v|noise=20,dv_error_marker=sta=b*1|framecrc
        mpeg2/sony-ct3.bs|v|mpeg2_metadata=display_aspect_ratio=1.3333|framecrc
        mpeg2/sony-ct3.bs|v|mpeg2_metadata=frame_rate=29.97|framecrc
        mpeg2/sony-ct3.bs|v|mpeg2_metadata=frame_rate=24+1|framecrc
        mpeg2/sony-ct3.bs|v|mpeg2_metadata=frame_rate=max|framecrc
        hap/HAPQA_Snappy_16chunk_127x1.mov|v|hapqa_extract=texture=color|framecrc
        hap/HAPQA_NoSnappy_127x1.mov|v|hapqa_extract=texture=alpha|framecrc
        mjpegb/media100.mov|v|media100_to_mjpegb|framecrc
        mjpeg/mjpeg_field_order.avi|v|mjpegadump|framecrc
        mjpeg/mjpeg_field_order.avi|v|mjpeg2jpeg|framecrc
        sub/MovText_capability_tester.mp4|s|mov2textsub|framecrc
        sub/MovText_capability_tester.mp4|s|mov2textsub,text2movsub|framecrc
        sub/SubRip_capability_tester.srt|s|text2movsub|framecrc
        mpeg4/packed_bframes.avi|v|mpeg4_unpack_bframes|avi
        mpeg4/packed_bframes.avi|v|mpeg4_unpack_bframes|framecrc
        opus/testvector01.mka|a|opus_metadata=gain=300|framecrc
        opus/testvector01.mka|a|opus_metadata=gain=300|ogg
        prores/gray.mov|v|prores_metadata=color_primaries=bt709:color_trc=bt709:colorspace=smpte170m|mov
        mpeg2/matrixbench_mpeg2.lq1.mpg|v|remove_extra=k|avi
        mpeg2/matrixbench_mpeg2.lq1.mpg|v|remove_extra=e|framecrc
        h264-conformance/SVA_Base_B.264|v|remove_extra|framecrc
        hevc-conformance/HRD_A_Fujitsu_2.bit|v|remove_extra=all|framecrc
        av1/non_uniform_tiling.ivf|v|remove_extra=all|framecrc
        mpeg2/matrixbench_mpeg2.lq1.mpg|v|mpeg2_metadata|mpeg2video
        mpeg2/matrixbench_mpeg2.lq1.mpg|v|mpeg2_metadata=display_aspect_ratio=4/3:frame_rate=25:video_format=2:colour_primaries=6|mpeg2video
        mpeg2/sony-ct3.bs|v|mpeg2_metadata|mpeg2video
        mpeg2/xdcam8mp2-1s_small.ts|v|imxdump|framecrc
        mxf/Sony-00001.mxf|v|imxdump|framecrc
        mxf/Sony-00001.mxf|a|pcm_rechunk=n=1001|framecrc
        mxf/Sony-00001.mxf|a|pcm_rechunk=r=25:pad=0|framecrc
        mxf/Sony-00001.mxf|a|chomp|framecrc
        av1-test-vectors/av1-1-b8-22-svc-L2T2.ivf|v|av1_frame_split|framecrc
        av1-test-vectors/av1-1-b8-02-allintra.ivf|v|av1_metadata=td=insert:color_primaries=9:delete_padding=1|framecrc
        av1-test-vectors/av1-1-b8-02-allintra.ivf|v|av1_metadata=td=remove:tick_rate=30:num_ticks_per_picture=1|framecrc
        mkv/hdr10_plus_vp9_sample.webm|v|vp9_metadata=color_space=bt709:color_range=pc|framecrc
        mkv/hdr10_plus_vp9_sample.webm|v|vp9_superframe_split,vp9_raw_reorder|framecrc
        apv/profile_422-10.apv|v|apv_metadata=color_primaries=9:delete_filler=1|apv
        vvc-conformance/VPS_A_3.bit|v|vvc_metadata=aud=insert|vvc
        sub/MovText_capability_tester.mp4|s|noise=20|framecrc
        h264/interlaced_crop.mp4|v|dump_extra=all|framecrc
        audiomatch/tones_afconvert_16000_mono_aac_lc.adts|a|trim=start=1806336:end=18063360|framecrc
        audiomatch/tones_afconvert_16000_mono_aac_lc.adts|a|trim=start=1000:start_type=msec_pt:end=5000:end_type=dur_t_msec|framecrc
        audiomatch/tones_afconvert_16000_mono_aac_lc.adts|a|trim=start=1806336:end=5:end_type=pkt_index:end_rel=1|framecrc
        audiomatch/tones_afconvert_16000_mono_aac_lc.m4a|a|trim=start=512:end=2048:end_type=dur_ts|framecrc
        audiomatch/tones_afconvert_16000_mono_aac_lc.m4a|a|side_data=remove=skip_samples|framecrc
        audiomatch/tones_afconvert_16000_mono_aac_lc.m4a|a|side_data=select=skip_samples|framecrc
        audiomatch/tones_afconvert_16000_mono_aac_lc.m4a|a|side_data=select=palette|framecrc
        h264/interlaced_crop.mp4|v|trim=start=2000:end=9000:preroll=1|framecrc
        h264/interlaced_crop.mp4|v|trim=start=2:start_type=pkt_index:preroll=1|mov
        """);

    [Fact]
    public void Dts2Pts() => Same("""
        h264-conformance/camp_mot_mbaff0_full.26l|v|dts2pts|framecrc
        h264-conformance/BA1_Sony_D.jsv|v|dts2pts|framecrc
        h264-conformance/CAPCM1_Sand_E.264|v|dts2pts|framecrc
        h264-conformance/CAPA1_TOSHIBA_B.264|v|dts2pts|framecrc
        h264-conformance/CAPCMNL1_Sand_E.264|v|dts2pts|framecrc
        h264-conformance/MR6_BT_B.h264|v|dts2pts|framecrc
        h264-conformance/MR9_BT_B.h264|v|dts2pts|framecrc
        hevc-conformance/STRUCT_B_Samsung_4.bit|v|dts2pts|framecrc
        hevc-conformance/RPS_A_docomo_4.bit|v|dts2pts|framecrc
        hevc-conformance/PS_B_VIDYO_3.bit|v|dts2pts|framecrc
        h264/interlaced_crop.mp4|v|dts2pts|framecrc
        """);

    [Fact]
    public void DolbyVision() => Same("""
        mkv/dovi-p7-hvce.mkv|v:0|dovi_split=mode=bl|framecrc
        mkv/dovi-p7-hvce.mkv|v:0|dovi_split=mode=bl_rpu|framecrc
        mkv/dovi-p7-hvce.mkv|v:0|dovi_split=mode=el|framecrc
        mov/dovi-p7-hvce.mp4|v:0|dovi_split=mode=el_rpu|framecrc
        mov/dovi-p7.mp4|v:0|dovi_rpu|framecrc
        mov/dovi-p7.mp4|v:0|dovi_rpu=compression=none|framecrc
        mov/dovi-p7.mp4|v:0|dovi_rpu=strip=1|framecrc
        mov/dovi-p5.mp4|v:0|dovi_rpu=compression=none|framecrc
        mov/dovi-p81.mp4|v:0|dovi_rpu|framecrc
        mov/dovi-p81.mp4|v:0|dovi_rpu=compression=extended|mp4
        hevc/dv84.mov|v:0|dovi_rpu|framecrc
        hevc/dv84.mov|v:0|dovi_rpu=strip=1|framecrc
        """);

    /// <summary>
    /// Every filter for H.264, HEVC and VVC with packets from MP4, which have length prefixes and no start codes. extract_extradata
    /// loses them, except where the bytes look like a start code.
    /// </summary>
    [Fact]
    public void LengthPrefixedPackets()
    {
        string vvc = Media("bsf-vvc-prefix.mp4", $"-i {Fate("vvc-conformance/APSALF_A_2.bit")} -c copy");
        string[] common = ["extract_extradata", "extract_extradata=remove=1", "noise=300,extract_extradata", "filter_units=remove_types=1", "filter_units=pass_types=1-20", "trace_headers", "dump_extra=all", "remove_extra=all"];
        (string File, string Name, string[] Filters)[] inputs =
        [
            ("h264/interlaced_crop.mp4|v", "h264", ["dts2pts", "h264_metadata=aud=insert", "h264_redundant_pps"]),
            ("mov/dovi-p81.mp4|v:0", "hevc", ["dts2pts", "hevc_metadata=aud=insert", "dovi_rpu=strip=1", "dovi_split"]),
            (vvc + "|v", "vvc", ["vvc_metadata=aud=insert"]),
        ];
        Same(string.Join('\n', from i in inputs
                               from f in (string[])[.. common, .. i.Filters, i.Name + "_mp4toannexb", i.Name + "_mp4toannexb,extract_extradata", i.Name + "_mp4toannexb,extract_extradata=remove=1"]
                               select $"{i.File}|{f}|framecrc"));
    }

    /// <summary>Broken packets are lost or changed exactly like in C.</summary>
    [Fact]
    public void DamagedPackets() => Same("""
        h264-conformance/SVA_Base_B.264|v|noise=300,h264_metadata=aud=insert|framecrc
        h264-conformance/CVSE2_Sony_B.jsv|v|noise=100,h264_metadata=delete_filler=1:display_orientation=extract|framecrc
        h264-conformance/MR1_BT_A.h264|v|noise=2000,filter_units=remove_types=1|framecrc
        h264/sei-1.h264|v|noise=100,h264_metadata=aud=remove|framecrc
        hevc-conformance/HRD_A_Fujitsu_2.bit|v|noise=500,hevc_metadata=aud=insert|framecrc
        hevc-conformance/WPP_F_ericsson_MAIN_2.bit|v|noise=1000,hevc_metadata|framecrc
        hevc-conformance/AMP_A_Samsung_4.bit|v|noise=3000,filter_units=discard=nonref|framecrc
        vvc-conformance/APSALF_A_2.bit|v|noise=1000,vvc_metadata|framecrc
        vvc-conformance/HRD_A_3.bit|v|noise=100,vvc_metadata=aud=insert|framecrc
        av1-test-vectors/av1-1-b8-02-allintra.ivf|v|noise=5000,av1_metadata|framecrc
        av1-test-vectors/av1-1-b8-22-svc-L2T2.ivf|v|noise=300,av1_metadata=td=insert|framecrc
        av1-test-vectors/av1-1-b10-23-film_grain-50.ivf|v|noise=1000,av1_frame_split|framecrc
        vp9-test-vectors/vp90-2-02-size-08x08.webm|v|noise=100,vp9_metadata=color_range=pc|framecrc
        vp9-test-vectors/vp90-2-02-size-08x08.webm|v|noise=1000,vp9_superframe_split,vp9_raw_reorder|framecrc
        mpeg2/sony-ct3.bs|v|noise=1000,mpeg2_metadata=frame_rate=30|framecrc
        apv/profile_422-10.apv|v|noise=10000,apv_metadata|framecrc
        lcevc/8bit_2D.lcevc|0|noise=100,lcevc_metadata|framecrc
        h264/interlaced_crop.mp4|v|noise=300,dts2pts|framecrc
        hevc-conformance/WPP_F_ericsson_MAIN_2.bit|v|noise=1000,dts2pts|framecrc
        mov/dovi-p5.mp4|v:0|noise=10000,dovi_rpu=compression=none|framecrc
        hevc/dv84.mov|v:0|noise=300,dovi_rpu|framecrc
        eac3/the_great_wall_7.1.eac3|a|noise=3000,eac3_core|framecrc
        hap/HAPQA_Snappy_16chunk_127x1.mov|v|noise=10,hapqa_extract=texture=color|framecrc
        mjpegb/media100.mov|v|noise=1000,media100_to_mjpegb|framecrc
        mjpeg/mjpeg_field_order.avi|v|noise=1000,mjpegadump|framecrc
        mjpeg/mjpeg_field_order.avi|v|noise=1000,mjpeg2jpeg|framecrc
        mpeg4/packed_bframes.avi|v|noise=1000,mpeg4_unpack_bframes|framecrc
        opus/testvector01.mka|a|noise=100,opus_metadata=gain=300|framecrc
        prores/gray.mov|v|noise=10,prores_metadata=color_primaries=bt709|framecrc
        sub/MovText_capability_tester.mp4|s|noise=10,mov2textsub|framecrc
        """);

    /// <summary>The filter keeps the B-frame of a packet it has given away; what others do with pooled memory must not change it.</summary>
    [Fact]
    public void KeptPacketsStayOutOfThePool()
    {
        string file = Fate("mpeg4/packed_bframes.avi");
        byte[] expected = Reference.FFmpeg("-i", file, "-map", "0:v", "-c", "copy", "-bsf", "mpeg4_unpack_bframes", "-f", "rawvideo", "-");
        var got = new MemoryStream();
        using var demuxer = Format.FormatRegistry.Open(file);
        var st = demuxer.Streams[0];
        using var chain = SharpFF.Format.BitstreamFilters.Create("mpeg4_unpack_bframes", st.Par, st.TimeBase);
        using Codec.Packet p = new(), o = new();
        while (demuxer.ReadFrame(p))
        {
            if (p.StreamIndex != 0) continue;
            int size = p.Size;
            chain.Send(p);
            p.Unref();
            while (chain.TryReceive(o)) got.Write(o.Data);
            o.Unref();
            RefBuffer[] others = [.. Enumerable.Range(0, 16).Select(i => RefBuffer.Rent(Math.Max(size, 1) << i % 3))];
            foreach (var b in others) { b.Array.AsSpan().Fill(0xEE); b.Release(); }
        }
        chain.Send(null);
        while (chain.TryReceive(o)) got.Write(o.Data);
        Assert.Equal(expected.Length, got.Length);
        Assert.Equal(expected.Length, expected.AsSpan().CommonPrefixLength(got.ToArray()));
    }

    [Theory]
    [InlineData("h264/interlaced_crop.mp4", "source", "Operation not supported")]
    [InlineData("h264/interlaced_crop.mp4", "lcevc_merge", "Operation not supported")]
    [InlineData("h264/interlaced_crop.mp4", "hevc_metadata", "Invalid argument")]
    [InlineData("h264/interlaced_crop.mp4", "h264_metadata=nosuch=1", "Option not found")]
    [InlineData("h264/interlaced_crop.mp4", "h264_metadata=level=nosuch", "Invalid argument")]
    [InlineData("h264/interlaced_crop.mp4", "h264_metadata=video_format=9", "Numerical result out of range")]
    public void Errors(string file, string filters, string error)
    {
        string[] a = ["-nostdin", "-i", Fate(file), "-c", "copy", "-bsf", filters, "-f", "null", "-"];
        var (code, _, log) = ExecAny(Path.Combine(RefDir, "ffmpeg"), a);
        Assert.Contains(error, log);
        Assert.Equal(code, Tool.Program.Main(["-v", "quiet", .. a]));
    }
}

/// <summary>The syntax elements that trace_headers writes to the log. The sink is global, so nothing else runs meanwhile.</summary>
[Collection(nameof(FilterLogTests))]
public class TraceHeadersTests
{
    [Theory]
    [InlineData("h264-conformance/SVA_Base_B.264")]
    [InlineData("h264-conformance/CAMA3_Sand_E.264")]
    [InlineData("h264/sei-1.h264")]
    [InlineData("hevc-conformance/HRD_A_Fujitsu_2.bit")]
    [InlineData("hevc-conformance/SLPPLP_A_VIDYO_2.bit")]
    [InlineData("hevc/dv84.mov")]
    [InlineData("vvc-conformance/VPS_A_3.bit")]
    [InlineData("vvc-conformance/SUBPIC_A_3.bit")]
    [InlineData("vvc-conformance/HRD_A_3.bit")]
    [InlineData("av1/non_uniform_tiling.ivf")]
    [InlineData("av1/seq_hdr_op_param_info.ivf")]
    [InlineData("av1-test-vectors/av1-1-b10-23-film_grain-50.ivf")]
    [InlineData("mkv/hdr10_plus_vp9_sample.webm")]
    [InlineData("vp8/RRSF49-short.webm")]
    [InlineData("mpeg2/sony-ct3.bs")]
    [InlineData("apv/profile_422-10.apv")]
    [InlineData("lcevc/8bit_2D_vui.lcevc")]
    public void SameLog(string file)
    {
        string[] a = ["-nostdin", "-v", "info", "-i", Fate(file), "-map", file.EndsWith(".mov") ? "0:v:0" : "0:v:0?", "-map", file.EndsWith(".mov") ? "-0:d" : "0:d:0?", "-c", "copy", "-frames", "20", "-bsf", "trace_headers", "-f", "null", "-"];
        var (code, _, log) = ExecAny(Path.Combine(RefDir, "ffmpeg"), a);
        Assert.Equal(0, code);
        var b = new StringBuilder();
        var (sink, level) = (Log.Sink, Log.Level);
        try
        {
            Log.Sink = (_, s) => { lock (b) b.AppendLine(s); };
            Assert.Equal(0, Tool.Program.Main(a));
        }
        finally { (Log.Sink, Log.Level) = (sink, level); }
        Assert.Equal(Lines(log), Lines(b.ToString()));
    }

    private static string Lines(string log) => string.Join('\n', log.Split('\n').Where(static l => l.StartsWith("[trace_headers @ ")).Select(static l => l[(l.IndexOf(']') + 1)..].TrimEnd()));

    /// <summary>A sequence header that is damaged behind what the parser needs: no packet is a key frame.</summary>
    [Fact]
    public void DamagedAv1() => Reference.AssertDamagedSame("av1/film_grain.ivf", "59:8", "-c copy -f framecrc");
}
