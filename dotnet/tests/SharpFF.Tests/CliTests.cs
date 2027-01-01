using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// Whole command lines run through both tools with their real defaults; every line is "extension|arguments". The output file and
/// the exit code must be equal. MP4, HEVC, TS, MKV, YUV and WAV stand for generated files, fate:NAME for FATE samples.
/// </summary>
public class CliTests
{
    private const string Sources = "-f lavfi -i testsrc2=s=176x144:r=25:d=2 -f lavfi -i sine=440:r=44100:d=2";

    internal static string Input(string a) => a switch
    {
        "MP4" => Media("cli-x264.mp4", $"{Sources} -c:v libx264 -preset fast -g 12 -c:a aac", systemFFmpeg: true),
        "HEVC" => Media("cli-x265.mp4", $"{Sources} -c:v libx265 -preset ultrafast -x265-params log-level=error -g 12 -c:a aac", systemFFmpeg: true),
        "TS" => Media("cli-x264.ts", "-f lavfi -i testsrc2=s=176x144:r=25:d=1.5 -f lavfi -i sine=440:r=44100:d=1.5 -c:v libx264 -preset fast -g 12 -c:a aac", systemFFmpeg: true),
        "VP9" => Media("cli-vp9.webm", "-f lavfi -i testsrc2=s=176x144:r=25:d=1 -c:v libvpx-vp9 -b:v 200k -auto-alt-ref 1 -lag-in-frames 16", systemFFmpeg: true),
        "YUV" => Media("filter_420.y4m", "-f lavfi -i testsrc2=s=160x120:r=10:d=1.2,format=yuv420p -strict -1"),
        "MKV" => Media("cli-multi.mkv", "-f lavfi -i testsrc2=s=176x144:r=25:d=4 -f lavfi -i sine=440:r=44100:d=4 -f lavfi -i sine=880:r=48000:d=4 -map 0 -map 1 -map 2 -c:v mpeg4 -bf 2 -g 12 -c:a:0 ac3 -c:a:1 aac -threads 1 -bitexact"),
        "MPG2" => Media("cli-mpeg2.ts", "-f lavfi -i testsrc2=s=176x144:r=25:d=4 -f lavfi -i sine=440:r=44100:d=4 -c:v mpeg2video -bf 2 -g 12 -c:a mp2 -threads 1 -bitexact"),
        "WAV" => Media("cli-s16.wav", "-f lavfi -i sine=440:r=44100:d=0.7 -c:a pcm_s16le"),
        _ => a.StartsWith("fate:") ? Fate(a[5..]) : a,
    };

    internal static void Run(string lines) => FilterTests.Run(lines, static l =>
    {
        int bar = l.IndexOf('|');
        string output = Path.Combine(Path.GetTempPath(), $"cli-{Guid.NewGuid():N}.{l[..bar]}");
        string[] args = [.. l[(bar + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Input), "-y", output];
        try
        {
            int code = ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", .. args]).Code;
            byte[]? expected = File.Exists(output) ? File.ReadAllBytes(output) : null;
            File.Delete(output);
            int port = Tool.Program.Main(args);
            Assert.True(code == port, $"exit code {code}, port {port}");
            if (code != 0) return;
            byte[] actual = File.ReadAllBytes(output);
            if (l.StartsWith("crc")) Assert.Equal(Encoding.Latin1.GetString(expected!), Encoding.Latin1.GetString(actual));
            else Assert.True(expected.AsSpan().SequenceEqual(actual), $"{expected!.Length} bytes, port {actual.Length}, first difference at {expected.AsSpan().CommonPrefixLength(actual)}");
        }
        finally { File.Delete(output); }
    });

    [Fact]
    public void Targets() => Run("""
        mpg|-i YUV -i WAV -target pal-vcd -sws_flags bicubic+accurate_rnd+bitexact -threads 1 -bitexact
        mpg|-i YUV -i WAV -target ntsc-svcd -sws_flags bicubic+accurate_rnd+bitexact -threads 1 -bitexact
        mpg|-i YUV -target film-dvd -sws_flags bicubic+accurate_rnd+bitexact -threads 1 -bitexact
        mpg|-i YUV -target pal-dvd -s 352x288 -b:v 3M -g 5 -sws_flags bicubic+accurate_rnd+bitexact -threads 1 -bitexact
        dv|-i YUV -i WAV -target ntsc-dv -sws_flags bicubic+accurate_rnd+bitexact -threads 1 -bitexact
        dv|-i YUV -target pal-dv50 -sws_flags bicubic+accurate_rnd+bitexact -threads 1 -bitexact
        mpg|-i YUV -target dvd -threads 1
        mpg|-i YUV -target pal-foo
        """);

    [Fact]
    public void Programs() => Run("""
        ts|-i MP4 -map 0 -c copy -program title=a:st=0 -program title=b:st=1 -bitexact
        ts|-i MP4 -map 0 -c copy -program program_num=7:title=a:st=0:st=1 -program program_num=9:st=1 -mpegts_flags nit -bitexact
        ts|-i MP4 -map 0 -c copy -program st=1 -muxrate 8M -bitexact
        ts|-i MP4 -map 0 -c copy -program st=0 -program st=1 -mpegts_pcr_pid 0x300 -bitexact
        ts|-i MP4 -map 0 -c copy -program st=0 -program st=1 -mpegts_pmt_start_pid 0x1ffa
        ts|-i MP4 -map 0 -c copy -program foo=1
        m2ts|-i MP4 -map 0 -c copy -program st=0 -program st=1
        """);

    [Fact]
    public void SmallOptions() => Run("""
        crc|-copytb 1 -i MP4 -max_muxing_queue_size 100 -muxing_queue_data_threshold 1M -thread_queue_size 32 -c copy -bitexact -f framecrc
        crc|-i YUV -pix_fmt +yuv420p -c:v rawvideo -bitexact -f framecrc
        crc|-i YUV -pix_fmt +rgb24 -c:v rawvideo -bitexact -f framecrc
        crc|-noauto_conversion_filters -i YUV -pix_fmt rgb24 -c:v rawvideo -bitexact -f framecrc
        crc|-discard nokey -i fate:flv/streamloop.flv -c copy -bitexact -f framecrc
        crc|-discard bidir -i fate:flv/streamloop.flv -c copy -bitexact -f framecrc
        crc|-discard nonref -i fate:flv/streamloop.flv -c copy -bitexact -f framecrc
        crc|-i fate:wavpack/special/cue_sheet.wv -t 2 -af volume=replaygain=track -bitexact -f framecrc
        crc|-i fate:wavpack/special/cue_sheet.wv -t 2 -af volume=replaygain=album:replaygain_noclip=0:replaygain_preamp=2.5 -bitexact -f framecrc
        crc|-i fate:wavpack/special/cue_sheet.wv -t 2 -af volume=replaygain=track:precision=fixed -bitexact -f framecrc
        """);

    [Theory]
    [InlineData(1, 320)]
    [InlineData(4, 101)]
    [InlineData(3, 256)]
    [InlineData(2, 2048)]
    public void G722Trellis(int trellis, int frameSize) => Run($"wav|-i WAV -ar 16000 -ac 1 -c:a g722 -trellis {trellis} -frame_size {frameSize} -bitexact");

    /// <summary>Codec and container options take expressions, constants and SI postfixes.</summary>
    [Fact]
    public void OptionExpressions() => Run("""
        ts|-i YUV -c:v mpeg2video -threads 1 -g 3*4 -b:v 1M -bitexact -f mpegts -muxrate 4M
        ts|-i YUV -c:v mpeg2video -threads 1 -bitexact -f mpegts -muxrate 4000k -pes_payload_size 2Ki
        ts|-i YUV -c:v mpeg2video -threads 1 -bitexact -f mpegts -muxrate default -mpegts_start_pid 0x200
        crc|-i YUV -c:v mpeg4 -threads 1 -bf 1+1 -qmin max(2,3) -bitexact -f framecrc
        crc|-i YUV -c:v mpeg4 -threads 1 -bf 1+1 -qmin 1+2 -g default -bitexact -f framecrc
        crc|-i YUV -c:v mpeg4 -threads 1 -qmin default -bf max-14 -bitexact -f framecrc
        crc|-i YUV -c:v mpeg4 -threads 1 -qmin 2.5 -qmax 2e1 -bitexact -f framecrc
        ts|-i YUV -c:v mpeg2video -bitexact -f mpegts -muxrate 4Q
        ts|-i YUV -c:v mpeg2video -bitexact -f mpegts -muxrate 9G
        ts|-i YUV -c:v mpeg2video -bitexact -f mpegts -muxrate foo
        """);

    /// <summary>Colour options of encoders (tags in the stream and container, conversion by the scaler) and of decoders.</summary>
    [Fact]
    public void ColorOptions() => Run("""
        m2v|-i YUV -c:v mpeg2video -threads 1 -color_primaries bt709 -color_trc smpte170m -bitexact -f mpeg2video
        m2v|-i YUV -c:v mpeg2video -threads 1 -color_primaries 9 -color_trc bt2020_10bit -colorspace unspecified -bitexact -f mpeg2video
        mov|-i YUV -c:v mpeg4 -threads 1 -color_primaries smpte432 -color_trc arib-std-b67 -movflags write_colr -bitexact
        mkv|-i YUV -c:v ffv1 -color_primaries bt2020 -color_trc smpte2084 -chroma_sample_location topleft -sws_flags bicubic+accurate_rnd+bitexact -bitexact
        mkv|-color_range tv -colorspace bt709 -color_primaries bt709 -color_trc gamma28 -i YUV -c:v rawvideo -bitexact
        mkv|-colorspace smpte170m -i YUV -colorspace smpte170m -color_range mpeg -c:v ffv1 -bitexact
        crc|-color_range tv -i YUV -color_range pc -c:v rawvideo -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        crc|-colorspace bt709 -color_range tv -i YUV -colorspace bt470bg -c:v rawvideo -sws_flags bicubic+accurate_rnd+bitexact -bitexact -f framecrc
        mkv|-i YUV -c:v ffv1 -color_trc 0 -bitexact
        mkv|-i YUV -c:v ffv1 -colorspace nothing -bitexact
        """);

    /// <summary>Options of translated codecs outside their range are errors, the limits are not.</summary>
    [Fact]
    public void OptionRanges() => Run("""
        crc|-i YUV -c:v vc2 -strict -1 -slice_width 16 -b:v 20M -bitexact -f framecrc
        crc|-i YUV -c:v vc2 -strict -1 -wavelet_depth 6 -b:v 20M -bitexact -f framecrc
        crc|-i YUV -c:v cinepak -max_strips 33 -bitexact -f framecrc
        crc|-i YUV -c:v cinepak -max_strips 32 -bitexact -f framecrc
        crc|-i YUV -c:v png -pred 6 -bitexact -f framecrc
        crc|-i YUV -c:v exr -gamma 0 -bitexact -f framecrc
        crc|-i WAV -c:a adpcm_ima_wav -block_size 16 -bitexact -f framecrc
        crc|-i WAV -c:a adpcm_ima_wav -block_size 32 -bitexact -f framecrc
        """);

    /// <summary>A pixel format that the encoder does not support is replaced by the nearest one.</summary>
    [Fact]
    public void PixelFormatIsReplaced() => Run("""
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v sunrast -pix_fmt rgb24 -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v sunrast -pix_fmt yuva420p -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v xwd -pix_fmt bgr0 -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v ffv1 -pix_fmt nv12 -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v huffyuv -pix_fmt gbrp10le -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v mpeg2video -pix_fmt yuv444p -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v mpeg4 -pix_fmt rgb24 -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v utvideo -pix_fmt rgba -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v dnxhd -profile:v dnxhr_sq -pix_fmt yuv420p -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v sgi -pix_fmt yuv420p10le -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v pcx -pix_fmt ya8 -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v dvvideo -s 720x576 -r 25 -pix_fmt rgb24 -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v jpegls -pix_fmt gray10le -bitexact -f framecrc
        crc|-i YUV -sws_flags accurate_rnd+bitexact -strict -1 -threads 1 -c:v qtrle -pix_fmt bgra -bitexact -f framecrc
        """);

    /// <summary>Without -flags bitexact, C interpolates 8x8 blocks with approximations.</summary>
    [Fact]
    public void ApproximateInterpolation() => Run("""
        crc|-i fate:mpeg4/xvid_vlc_trac7411.h263 -frames:v 60 -bitexact -f framecrc
        crc|-flags bitexact -i fate:mpeg4/xvid_vlc_trac7411.h263 -frames:v 60 -bitexact -f framecrc
        """);

    /// <summary>Frames without timestamps through the filters and the frame rate modes.</summary>
    [Fact]
    public void NoTimestamps() => Run("""
        crc|-i YUV -vf setpts=NAN -bitexact -f framecrc
        crc|-i YUV -vf setpts=NAN -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=NAN -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=NAN -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=NAN -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS) -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS) -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS) -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS) -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS) -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(lt(N\,3)\,NAN\,PTS) -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(lt(N\,3)\,NAN\,PTS) -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(lt(N\,3)\,NAN\,PTS) -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(lt(N\,3)\,NAN\,PTS) -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(lt(N\,3)\,NAN\,PTS) -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(gt(N\,8)\,NAN\,PTS) -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(gt(N\,8)\,NAN\,PTS) -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(gt(N\,8)\,NAN\,PTS) -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(gt(N\,8)\,NAN\,PTS) -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(gt(N\,8)\,NAN\,PTS) -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(mod(N\,2)\,NAN\,PTS) -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(mod(N\,2)\,NAN\,PTS) -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(mod(N\,2)\,NAN\,PTS) -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(mod(N\,2)\,NAN\,PTS) -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(mod(N\,2)\,NAN\,PTS) -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),negate,framestep=2 -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),negate,framestep=2 -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),negate,framestep=2 -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),negate,framestep=2 -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),negate,framestep=2 -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),fps=20 -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),fps=20 -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),fps=20 -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),fps=20 -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),fps=20 -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),telecine -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),telecine -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),telecine -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),telecine -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),telecine -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),separatefields -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),separatefields -fps_mode passthrough -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),separatefields -fps_mode cfr -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),separatefields -fps_mode passthrough -enc_time_base filter -bitexact -f framecrc
        crc|-i YUV -vf setpts=if(eq(N\,3)\,NAN\,PTS),separatefields -enc_time_base filter -bitexact -f framecrc
        """);

    [Fact]
    public void SeekAndTrim() => Run("""
        crc|-ss 1 -i MP4 -an -bitexact -f framecrc
        crc|-ss 0.7 -t 0.5 -i MP4 -an -bitexact -f framecrc
        crc|-ss 0.7 -noaccurate_seek -t 0.5 -i MP4 -an -bitexact -f framecrc
        crc|-ss 0.7 -to 1.3 -i MP4 -c copy -bitexact -f framecrc
        crc|-copyts -ss 0.7 -to 1.3 -i MP4 -an -bitexact -f framecrc
        crc|-copyts -ss 0.7 -to 1.3 -i MP4 -c copy -bitexact -f framecrc
        crc|-i MP4 -ss 0.7 -t 0.6 -an -bitexact -f framecrc
        crc|-i MP4 -ss 0.7 -t 0.6 -c copy -bitexact -f framecrc
        crc|-sseof -1 -i MP4 -an -bitexact -f framecrc
        crc|-ss 0.5 -i TS -c copy -bitexact -f framecrc
        crc|-ss 0.5 -i TS -an -bitexact -f framecrc
        crc|-i WAV -ss 0.2 -t 0.4 -c:a pcm_s16le -bitexact -f framecrc
        crc|-i WAV -frames:a 3 -c:a pcm_s16le -bitexact -f framecrc
        crc|-itsoffset 0.5 -i MP4 -c copy -bitexact -f framecrc
        crc|-stream_loop 2 -i YUV -bitexact -f framecrc
        crc|-itsscale 2 -i YUV -bitexact -f framecrc
        crc|-i YUV -r 7 -bitexact -f framecrc
        crc|-r 5 -i YUV -r 10 -bitexact -f framecrc
        crc|-i YUV -frames:v 5 -bitexact -f framecrc
        mkv|-ss 1 -i MP4 -c copy -bitexact
        mp4|-ss 1 -t 0.5 -i MP4 -c copy -bitexact
        mp4|-i MP4 -c copy -output_ts_offset 3 -bitexact
        mkv|-i MP4 -c copy -output_ts_offset 1.5 -bitexact
        ts|-i MP4 -c copy -output_ts_offset 1.5 -muxdelay 0.1 -muxpreload 0.2 -bitexact
        crc|-ss 100 -i MP4 -bitexact -f framecrc
        """);

    [Fact]
    public void BitstreamFilters() => Run("""
        crc|-i MP4 -c copy -bsf:v null -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v noise=amount=3 -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v noise=amount=100:dropamount=5 -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v h264_mp4toannexb -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v h264_mp4toannexb,dump_extra=freq=all -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v h264_mp4toannexb,extract_extradata=remove=1 -bitexact -f framecrc
        crc|-i HEVC -c copy -bsf:v hevc_mp4toannexb,extract_extradata=remove=1 -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v setts=pts=PTS+100:dts=DTS-5 -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v setts=ts=N*2:duration=3:time_base=1/50 -bitexact -f framecrc
        crc|-i TS -c copy -bsf:v extract_extradata -bsf:a aac_adtstoasc -bitexact -f framecrc
        crc|-i VP9 -c copy -bsf:v vp9_superframe_split -bitexact -f framecrc
        crc|-i VP9 -c copy -bsf:v vp9_superframe_split,vp9_superframe -bitexact -f framecrc
        crc|-i MP4 -c copy -bsf:v nosuch -bitexact -f framecrc
        ts|-i MP4 -c copy -bitexact
        ts|-i HEVC -c copy -bitexact
        ts|-i fate:h264/dts_5frames.mkv -c copy -bitexact
        h264|-i MP4 -c copy -bitexact
        hevc|-i HEVC -c copy -bitexact
        hevc|-i fate:hevc/extradata-reload-multi-stsd.mov -c copy -bitexact
        flv|-i TS -c copy -bitexact
        mp4|-i TS -c copy -bitexact
        mkv|-i TS -c copy -bitexact
        """);

    [Fact]
    public void Rotation() => Run("""
        crc|-i fate:mov/displaymatrix.mov -frames:v 5 -bitexact -f framecrc
        crc|-noautorotate -i fate:mov/displaymatrix.mov -frames:v 5 -bitexact -f framecrc
        crc|-i fate:hevc/atc-sei-reset.hevc -frames:v 4 -bitexact -f framecrc
        crc|-display_rotation 90 -i YUV -bitexact -f framecrc
        crc|-display_rotation -90 -i YUV -bitexact -f framecrc
        crc|-display_rotation 180 -i YUV -bitexact -f framecrc
        crc|-display_rotation 90 -display_hflip -i YUV -bitexact -f framecrc
        crc|-display_vflip -i YUV -bitexact -f framecrc
        crc|-i fate:exif/image_small.jpg -bitexact -f framecrc
        crc|-i fate:jpg/Landscape_5.jpg -bitexact -f framecrc
        mov|-display_rotation 90 -i YUV -c copy -bitexact
        """);

    [Fact]
    public void FilesAndMaps() => Run("""
        mkv|-i MP4 -i WAV -map 0:v -map 1:a -c:v copy -c:a flac -t 0.6 -bitexact
        mkv|-i MP4 -i WAV -c copy -shortest -bitexact
        mkv|-i MP4 -i WAV -map 0 -map 1 -c copy -metadata title=foo -metadata:s:a:0 language=fre -disposition:a:0 forced -bitexact
        mkv|-i TS -map 0 -map -0:a -c copy -bitexact
        mkv|-i TS -map 0:v:0 -map 0:a:0 -map 0:v:0 -c copy -bitexact
        mkv|-i TS -map 0:i:0x100 -c copy -bitexact
        mkv|-i TS -map 0:p:1:a -c copy -bitexact
        mkv|-i TS -i WAV -map 0:v -map 1:m:nosuch? -c copy -bitexact
        crc|-i YUV -i YUV -filter_complex [0:v]hflip[a];[1:v]vflip[b];[a][b]overlay=x=30:y=20[o] -map [o] -frames:v 5 -bitexact -f framecrc
        crc|-i YUV -filter_complex split[a][b] -map [a] -r:v:0 5 -map [b] -bitexact -f framecrc
        crc|-i YUV -i WAV -map 0 -map 1 -vf hflip -af volume=0.5 -c:a pcm_s16le -bitexact -f framecrc
        crc|-i MP4 -map 0:s? -an -bitexact -f framecrc
        """);

    [Fact]
    public void Subtitles()
    {
        Fate("sub/vobsub.sub");
        Run("""
            srt|-ss 10 -i fate:sub/SubRip_capability_tester.srt -t 20 -bitexact
            srt|-i fate:sub/SubRip_capability_tester.srt -ss 10 -t 20 -bitexact
            mkv|-i fate:sub/SubRip_capability_tester.srt -bitexact
            mp4|-i MP4 -i fate:sub/SubRip_capability_tester.srt -c:v copy -c:a copy -bitexact
            mkv|-i fate:sub/vobsub.idx -c:s dvbsub -bitexact
            mkv|-i fate:sub/vobsub.idx -c:s srt -bitexact
            mkv|-i fate:sub/SubRip_capability_tester.srt -map 0 -map 0 -c:s:0 ass -c:s:1 srt -bitexact
            vtt|-itsoffset 3 -i fate:sub/SubRip_capability_tester.srt -bitexact
            mkv|-fix_sub_duration -i fate:sub/dvbsubtest_filter.ts -map 0:s -c:s dvbsub -bitexact
            """);
    }

    /// <summary>The exit code is the last byte of the error code.</summary>
    [Fact]
    public void ExitCodes() => Run("""
        crc|-i /nonexistent -f framecrc
        crc|-i /etc/hostname -f framecrc
        crc|-nosuchopt 3 -i MP4 -f framecrc
        crc|-i MP4 -c:v nosuch -f framecrc
        crc|-i MP4 -map 0:5 -f framecrc
        crc|-i MP4 -map 0:s -f framecrc
        crc|-i MP4 -vn -an -f framecrc
        crc|-i MP4 -f nosuch
        crc|-f nosuch -i MP4 -f framecrc
        crc|-i MP4 -vf nosuch -f framecrc
        crc|-i MP4 -vf scale=nosuch=1 -f framecrc
        crc|-i MP4 -t foo -f framecrc
        crc|-i MP4 -an -filter_complex [0:v]null[a] -bitexact -f framecrc
        crc|-i MP4 -map [x] -bitexact -f framecrc
        crc|-an -c:v mjpeg -i MP4 -bitexact -f framecrc
        crc|-stream_loop 1 -i fate:sub/SubRip_capability_tester.srt -bitexact -f framecrc
        flv|-i YUV -c:v rawvideo -bitexact
        crc|-err_detect explode -i fate:lossless-audio/inside.tta -bitexact -f framecrc
        crc|-i /nonexistent.obu -f framecrc
        crc|-i /tmp -f framecrc
        crc|-i nosuch:x -f framecrc
        crc|-i /dev/null -f framecrc
        crc|-f h264 -i /dev/null -f framecrc
        crc|-f flac -i MP4 -f framecrc
        crc|-c:v nosuch -i MP4 -f framecrc
        crc|-i MP4 -c:v 5x -f framecrc
        crc|-i MP4 -r foo -f framecrc
        crc|-i MP4 -an -s foo -f framecrc
        crc|-i MP4 -an -pix_fmt foo -f framecrc
        crc|-i MP4 -an -threads foo -f framecrc
        crc|-threads foo -i MP4 -an -f framecrc
        crc|-ec foo -i MP4 -an -f framecrc
        crc|-ec guess_mvs+deblock -i MP4 -an -bitexact -f framecrc
        crc|-flags foo -i MP4 -an -f framecrc
        crc|-fflags foo -i MP4 -an -f framecrc
        crc|-probesize 1 -i MP4 -an -f framecrc
        crc|-i MP4 -c:v copy -bsf:v nosuch -f framecrc
        crc|-i MP4 -an -c:v ffv1 -level 77 -bitexact -f framecrc
        crc|-i MP4 -an -c:v ffv1 -level foo -f framecrc
        xyz|-i MP4 -an
        avi|-i MP4 -an -c:v ffv1 -tag:v toolongtag
        avi|-i MP4 -an -c:v ffv1 -tag:v H264
        mp4|-i MP4 -an -c:v copy -tag:v abcd
        crc|-i MP4 -an -vf movie=/nonexistent,null -f framecrc
        crc|-i MP4 -an -f framecrc -n
        crc|-i fate:av1/annexb.obu -bitexact -f framecrc
        crc|-i fate:av1/switch_frame.ivf -bitexact -f framecrc
        crc|-i fate:avif/still_image.avif -bitexact -f framecrc
        """);

    /// <summary>What the encoders support makes the graph convert between limited and full range, and tags files that did not say.</summary>
    [Fact]
    public void ColorRanges() => Run("""
        mkv|-i YUV -c:v utvideo -bitexact
        mkv|-i YUV -c:v mjpeg -q:v 4 -sws_flags bitexact -flags bitexact -bitexact
        mkv|-i YUV -c:v mjpeg -q:v 4 -strict unofficial -flags bitexact -bitexact
        avi|-i fate:exif/image_small.jpg -c:v ffvhuff -sws_flags bitexact -bitexact
        """);

    [Fact]
    public void KeyFramesAndAttachments() => Run("""
        mkv|-i YUV -c:v ffv1 -force_key_frames 0.3,0.7 -bitexact
        mkv|-i YUV -c:v ffv1 -force_key_frames expr:gte(t,n_forced*0.4) -bitexact
        mkv|-i YUV -c:v ffv1 -force_key_frames source -bitexact
        mkv|-i YUV -c:v ffv1 -attach fate:sub/SubRip_capability_tester.srt -metadata:s:t mimetype=text/plain -bitexact
        crc|-i fate:ac3/millers_crossing_4.0.ac3 -c copy -bitexact -f framecrc
        crc|-i fate:dv/dvcprohd_1080p25.mov -map 0:g:0 -c copy -bitexact -f framecrc
        """);
}
