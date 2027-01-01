using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Encoders on the mpegvideo core, the encoders that use parts of it, and the MPEG program stream muxers: packets must equal those of C.</summary>
public class MpegEncodeTests
{
    private const string Sws = " -sws_flags bicubic+accurate_rnd+bitexact";

    // a moving picture with noise
    private static string Source(string size, int frames, string fmt = "yuv420p") => Media($"mpegenc-{size}-{frames}-{fmt}.avi",
        $"-f lavfi -i testsrc2=s={size}:r=25,noise=alls=12:allf=t,format={fmt} -frames:v {frames} -c:v ffv1");

    private static void Same(string input, string options, string format = "framecrc") => AssertSame(input, $"-threads 1 {options} -f {format}");

    // the option matrix of fate-vsynth for MPEG-4
    [Theory]
    [InlineData("-qscale 10")]
    [InlineData("-qscale 9 -flags +mv4+aic -data_partitioning 1 -trellis 1 -mbd bits -ps 200")]
    [InlineData("-qscale 7 -flags +mv4+qpel -mbd 2 -bf 2 -cmp 1 -subcmp 2")]
    [InlineData("-qscale 9 -bf 2 -flags +ildct+ilme -mbd bits -s 352x288")]
    [InlineData("-b:v 400k -bf 2 -trellis 1 -flags +mv4 -mbd rd -mpv_flags +mv0 -cmp 2 -subcmp 2")]
    [InlineData("-b:v 550k -bf 2 -flags +mv4+ilme+ildct -mbd rd -trellis 1 -mpv_flags +qp_rd+cbp_rd")]
    [InlineData("-b:v 198k -bufsize 200k -maxrate 230k -b_strategy 1 -bf 5 -g 6")]
    [InlineData("-qmin 3 -qmax 60 -qmin 3 -b:v 100k -noise_reduction 100 -lumi_mask 0.1")]
    [InlineData("-qscale 5 -dct int -idct simple -flags +bitexact -slices 3")]
    [InlineData("-qscale 5 -dct faan -mpeg_quant 1 -dia_size 3 -me_range 20")]
    [InlineData("-qscale 5 -idct int -cmp nsse -b_strategy 2 -bf 3 -brd_scale 1")]
    public void Mpeg4(string options) => Same(Source("176x144", 8), "-c:v mpeg4 " + options + (options.Contains(" -s ") ? Sws : ""));

    [Theory]
    [InlineData("mpeg2video", "yuv420p", "-qscale 10 -bf 2")]
    [InlineData("mpeg2video", "yuv420p", "-b:v 1000k -bf 2 -trellis 1 -flags +ildct+ilme -mbd rd")]
    [InlineData("mpeg2video", "yuv422p", "-b:v 1000k -bf 2 -trellis 1 -flags +ildct+ilme -mbd rd")]
    [InlineData("mpeg2video", "yuv420p", "-qscale 10 -idct int -dct int -alternate_scan 1 -intra_vlc 1")]
    [InlineData("mpeg2video", "yuv420p", "-b:v 400k -maxrate 400k -minrate 400k -bufsize 800k -bf 2 -seq_end 1 -slices 5")]
    [InlineData("mpeg2video", "yuv420p", "-qscale 5 -flags +ildct+ilme -bf 2 -s 172x100")]
    [InlineData("mpeg2video", "yuv420p", "-qscale 5 -pix_fmt yuv422p")]
    [InlineData("mpeg1video", "yuv420p", "-qscale 10 -bf 3 -ps 200")]
    [InlineData("mpeg1video", "yuv420p", "-b:v 400k -trellis 1 -mbd rd -g 5")]
    [InlineData("h263", "yuv420p", "-qscale 10")]
    [InlineData("h263", "yuv420p", "-b:v 150k -mbd rd -trellis 1")]
    [InlineData("h263", "yuv420p", "-qscale 6 -obmc 1")]
    [InlineData("h263p", "yuv420p", "-qscale 2 -flags +aic -umv 1 -aiv 1 -ps 300")]
    [InlineData("h263p", "yuv420p", "-b:v 200k -flags +loop+mv4 -structured_slices 1")]
    [InlineData("flv", "yuv420p", "-qscale 10")]
    [InlineData("flv", "yuv420p", "-b:v 150k -mbd rd -trellis 1 -cmp satd")]
    [InlineData("msmpeg4v2", "yuv420p", "-qscale 10")]
    [InlineData("msmpeg4", "yuv420p", "-b:v 150k -mbd rd -trellis 1")]
    [InlineData("wmv1", "yuv420p", "-qscale 10")]
    [InlineData("wmv1", "yuv420p", "-b:v 150k -mbd bits")]
    [InlineData("wmv2", "yuv420p", "-qscale 10")]
    [InlineData("wmv2", "yuv420p", "-b:v 150k -mbd rd -trellis 1")]
    [InlineData("h261", "yuv420p", "-qscale 11")]
    [InlineData("h261", "yuv420p", "-qscale 12 -trellis 1 -mbd rd -flags +loop")]
    [InlineData("rv10", "yuv420p", "-qscale 10")]
    [InlineData("rv20", "yuv420p", "-b:v 200k -flags +loop")]
    [InlineData("speedhq", "yuv422p", "-q:v 4")]
    [InlineData("speedhq", "yuv444p", "-q:v 9")]
    [InlineData("mjpeg", "yuvj420p", "-qscale 9")]
    [InlineData("mjpeg", "yuvj422p", "-qscale 9 -trellis 1 -huffman default")]
    [InlineData("mjpeg", "yuvj444p", "-b:v 800k -maxrate 900k -bufsize 200k")]
    [InlineData("ljpeg", "yuvj420p", "-pred median -strict unofficial")]
    [InlineData("ljpeg", "bgra", "-pred plane")]
    [InlineData("amv", "yuvj420p", "-qscale 4")]
    public void MpegVideo(string codec, string format, string options) => Same(Source("176x144", 8, format), $"-c:v {codec} {options}{(options.Contains("-s ") || options.Contains("-pix_fmt") ? Sws : "")}");

    // state of the slices other than the first
    [Theory]
    [InlineData("mpeg2video", "-b:v 400k -tcplx_mask 0.5 -bf 2 -slices 3")]
    [InlineData("mpeg4", "-b:v 300k -mpv_flags +qp_rd -mbd 2 -slices 3")]
    [InlineData("mpeg4", "-qscale 5 -error_rate 50 -slices 2")]
    [InlineData("mpeg1video", "-qscale 5 -motion_est zero -mepre 1 -subcmp satd -slices 3")]
    // the quantiser of the H.263 family
    [InlineData("h263", "-qscale 5 -inter_matrix 8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51,52,53,54,55,56,57,58,59,60,61,62,63,64,65,66,67,68,69,70,71")]
    [InlineData("flv", "-qscale 5 -intra_matrix 8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51,52,53,54,55,56,57,58,59,60,61,62,63,64,65,66,67,68,69,70,71 -g 3")]
    // comparison functions that use the scratch buffer of the sub-pel search
    [InlineData("mpeg4", "-qscale 5 -mbcmp rd -flags +mv4")]
    [InlineData("mpeg4", "-qscale 5 -mbcmp nsse+chroma -flags +mv4")]
    [InlineData("mpeg2video", "-qscale 5 -idct faani -mbd rd")]
    [InlineData("mpeg4", "-qscale 5 -idct faani")]
    [InlineData("mpeg1video", "-b:v 200k -maxrate 200k -bf 2 -tcplx_mask 0.1 -mpv_flags +naq")]
    [InlineData("mpeg2video", "-b:v 400k -bf 1 -rc_override 0,2,5/3,7,-50")]
    public void StateOfMacroblocks(string codec, string options) => Same(Source("176x144", 8), $"-c:v {codec} {options}");

    /// <summary>Some macroblocks have no candidate mode. C reaches av_unreachable there, so its packets are no reference; C must decode ours to the same pictures as the port.</summary>
    [Fact]
    public void NoCandidateMode()
    {
        string file = Path.Combine(Path.GetTempPath(), $"nocand-{Guid.NewGuid():N}.nut");
        try
        {
            File.WriteAllBytes(file, Net(Source("176x144", 8), "-threads 1 -c:v mpeg1video -b:v 200k -bf 1 -cmp msad -intra_penalty 2000 -mbd 1 -f nut"));
            AssertSame(file, "-f framecrc", "-threads 1 -err_detect explode");
        }
        finally { File.Delete(file); }
    }

    // frame threads are the default of the MJPEG encoder: no restart markers
    [Theory]
    [InlineData("-threads 3")]
    [InlineData("-threads 3 -thread_type slice")]
    [InlineData("-threads 3 -slices 2")]
    public void MjpegThreads(string options) =>
        AssertSame(Source("176x144", 4, "yuvj422p"), $"-c:v mjpeg -q:v 5 {options} -f framecrc");

    [Fact]
    public void InterlacedDctComparison() =>
        Assert.Throws<SharpFFException>(() => Net(Source("176x144", 2), "-c:v mpeg4 -flags +ildct -ildctcmp rd -f framecrc"));

    [Theory]
    [InlineData("1280x720", "yuv422p", "-b:v 90M -mbd rd")]
    [InlineData("1920x1080", "yuv422p", "-b:v 120M -flags +ildct")]
    [InlineData("1920x1080", "yuv422p10le", "-b:v 185M")]
    [InlineData("270x135", "yuv422p10le", "-profile:v dnxhr_hqx -trellis 1")] // C has no trellis for 10 bits
    [InlineData("270x135", "yuv422p", "-profile:v dnxhr_lb")]
    [InlineData("270x135", "yuv422p10le", "-profile:v dnxhr_hqx")]
    [InlineData("270x135", "gbrp10le", "-profile:v dnxhr_444")]
    public void Dnxhd(string size, string format, string options) => Same(Source(size, 2, format), "-c:v dnxhd " + options);

    [Theory]
    [InlineData("720x576", "yuv420p", "")]
    [InlineData("720x576", "yuv411p", "-dct int")]
    [InlineData("720x576", "yuv422p", "-flags +ildct")]
    [InlineData("1440x1080", "yuv422p", "-flags +ildct")]
    [InlineData("960x720", "yuv422p", "-fps_mode cfr -r 50 -quant_deadzone 20")]
    [InlineData("720x576", "yuv420p", "-flags +ildct -ildctcmp zero")]
    public void DvVideo(string size, string format, string options) =>
        Same(Media($"mpegenc-dv-{size}-{format}.y4m", $"-f lavfi -i testsrc2=s={size}:r=25,noise=alls=12:allf=t,format={format},setparams=chroma_location=topleft -frames:v 2"), "-c:v dvvideo " + options);

    [Theory]
    [InlineData("yuv420p", "-qscale 2 -flags +qpel -motion_est iter -dia_size 2 -cmp 12 -subcmp 12", 3)]
    [InlineData("yuv420p", "-qscale 2 -motion_est iter -dia_size 2 -cmp 12 -subcmp 12", 3)]
    [InlineData("yuv420p", "-qscale .001 -pred 1 -flags +mv4+qpel", 6)]
    [InlineData("yuv420p", "-qscale 6 -motion_est iter -flags +mv4+qpel -refs 3 -cmp sse", 4)]
    [InlineData("yuv420p", "-b:v 300k -flags +qpel", 8)]
    [InlineData("yuv444p", "-qscale 4 -refs 2 -g 4", 6)]
    [InlineData("yuv410p", "-qscale 4 -flags +mv4", 6)]
    [InlineData("gray", "-qscale 4 -memc_only 1", 4)]
    public void Snow(string format, string options, int frames) => Same(Source("174x142", 8, format), $"-frames:v {frames} -c:v snow {options}");

    [Theory]
    [InlineData("snow-q", "yuv420p", "-qscale 5 -flags +qpel+mv4 -refs 3")]
    [InlineData("snow-53", "yuv420p", "-qscale .001 -pred 1")]
    [InlineData("snow-444", "yuv444p", "-qscale 8")]
    [InlineData("snow-gray", "gray", "-qscale 8 -flags +qpel")]
    public void SnowDecoder(string name, string format, string options)
    {
        string file = Media($"mpegenc-{name}.avi", $"-i {Source("174x142", 8, format)} -c:v snow {options}");
        AssertSame(file);
        VideoFuzz.Run(file);
    }

    [Theory]
    [InlineData("176x144", "-qscale 3")]
    [InlineData("174x142", "-qscale 10 -mbd rd -g 5 -dia_size 2")]
    [InlineData("66x18", "-qscale 31 -motion-est zero")]
    public void Svq1(string size, string options) => Same(Source(size, 8, "yuv410p"), "-c:v svq1 " + options);

    [Fact]
    public void Svq1InMov() => Same(Source("176x144", 8, "yuv410p"), "-c:v svq1 -qscale 3", "mov");

    [Theory]
    [InlineData("mpeg", "")]
    [InlineData("vob", "")]
    [InlineData("dvd", "-muxrate 10080000 -packetsize 2048")]
    [InlineData("svcd", "-packetsize 2324")]
    [InlineData("vcd", "-packetsize 2324 -muxrate 1411200 -muxpreload 0.44")]
    [InlineData("vob", "-an -packetsize 1024")]
    [InlineData("mpeg", "-vn")]
    public void ProgramStream(string format, string options)
    {
        string file = Media("mpegenc-ps.mkv", $"-i {Source("352x288", 30)} -f lavfi -i sine=440:r=48000:d=1.2 -map 0 -map 1 -c:v mpeg2video -b:v 1M -bf 2 -g 9 -c:a mp2 -b:a 128k");
        Same(file, "-map 0 -c copy " + options, format);
    }

    [Theory]
    [InlineData("mpeg4", "-b:v 700k -bf 2 -mbd rd")]
    [InlineData("mpeg2video", "-b:v 900k -bf 2 -g 5")]
    [InlineData("snow", "-b:v 1500k")]
    public void TwoPass(string codec, string options)
    {
        string input = Source("176x144", 8), log = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        byte[][] logs = new byte[2][];
        try
        {
            for (int pass = 1; pass <= 2; pass++)
            {
                string o = $"-threads 1 -c:v {codec} {options} -pass {pass} -f framecrc -passlogfile {log}";
                byte[] r = Ref(input, o + "r"), n = Net(input, o + "n");
                Assert.Equal(r, n);
                (logs[0], logs[1]) = (File.ReadAllBytes(log + "r-0.log"), File.ReadAllBytes(log + "n-0.log"));
                Assert.Equal(logs[0], logs[1]);
            }
        }
        finally
        {
            File.Delete(log + "r-0.log");
            File.Delete(log + "n-0.log");
        }
    }

    /// <summary>Unusual sizes and options may be refused, but only with an SharpFFException.</summary>
    [Fact]
    public void OddInput()
    {
        List<string> errors = [];
        foreach (string codec in (string[])["mpeg4", "mpeg2video", "mpeg1video", "h263", "h263p", "flv", "msmpeg4v2", "msmpeg4", "wmv1", "wmv2", "h261", "rv10", "rv20", "mjpeg", "ljpeg", "snow", "dvvideo", "dnxhd", "svq1", "speedhq"])
            foreach (var (w, h) in ((int, int)[])[(1, 1), (2, 2), (16, 16), (17, 33), (200, 8)])
                foreach (string rate in (string[])["", "+qpel+mv4+ildct+ilme"])
                {
                    var info = CodecRegistry.FindEncoder(codec)!;
                    var fmt = info.PixelFormats is { Length: > 0 } f ? f[0] : PixelFormat.Yuv420p;
                    var par = new CodecParameters { CodecType = MediaType.Video, CodecId = info.Id, Width = w, Height = h, PixelFormat = fmt };
                    var o = new CodecOptions { ["b"] = "100000" };
                    if (rate.Length != 0) o["flags"] = rate;
                    try
                    {
                        using var enc = info.Create(par, new(1, 25), o);
                        using var pkt = new Packet();
                        for (int i = 0; i < 4; i++)
                        {
                            using var frame = new Frame();
                            frame.AllocVideo(fmt, w, h);
                            for (int p = 0; p < frame.Planes.Length; p++) frame.Planes[p].Buffer?.Array.AsSpan().Fill((byte)(i * 60 + p));
                            frame.Pts = i;
                            enc.Send(frame);
                            while (enc.TryReceive(pkt)) pkt.Unref();
                        }
                        enc.SendEof();
                        while (enc.TryReceive(pkt)) pkt.Unref();
                    }
                    catch (SharpFFException) { }
                    catch (Exception e) { errors.Add($"{codec} {w}x{h} {rate}: {e}"); }
                }
        Assert.Empty(errors);
    }
}
