using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Containers without a codec of their own: demuxing, muxing, seeking and damaged files against the reference.</summary>
public class ContainerTests
{
    private const string Copy = "-map 0 -c copy -f framecrc";

    private static string Mpeg2 => Media("cont-mpeg2.mkv",
        "-f lavfi -i testsrc=s=320x240:r=25:d=3 -f lavfi -i sine=r=48000:d=3 -c:v mpeg2video -g 12 -bf 2 -b:v 600k -c:a mp2 -b:a 128k -metadata title=T -map 0 -map 1");
    private static string H264 => Media("cont-h264.mp4",
        "-f lavfi -i testsrc=s=320x240:r=25:d=4 -f lavfi -i sine=r=44100:d=4 -c:v libx264 -g 25 -preset veryfast -threads 1 -c:a aac -b:a 96k -metadata title=T", true);
    private static string Mpeg4 => Media("cont-mpeg4.avi", "-f lavfi -i testsrc=s=160x120:r=25:d=3 -f lavfi -i sine=r=44100:d=3 -c:v mpeg4 -b:v 300k -c:a mp2 -b:a 128k");
    private static string Dv => Media("cont-dv.mov", "-f lavfi -i testsrc=s=720x576:r=25:d=1 -f lavfi -i sine=r=48000:d=1 -pix_fmt yuv420p -c:v dvvideo -c:a pcm_s16le");
    private static string Broadcast => Media("cont-gxf.mov",
        "-f lavfi -i testsrc=s=720x576:r=25:d=1 -f lavfi -i sine=r=48000:d=1 -pix_fmt yuv420p -c:v mpeg2video -g 12 -b:v 3M -minrate 3M -maxrate 3M -bufsize 1M -c:a pcm_s16le -ac 1");

    private static string Source(string name) => name switch { "mpeg2" => Mpeg2, "h264" => H264, "mpeg4" => Mpeg4, "dv" => Dv, "gxf" => Broadcast, _ => Fate(name) };

    /// <summary>Audio containers: encoding from a stream that is resampled and cut, then demuxing the file of the reference.</summary>
    [Theory]
    [InlineData("voc", "pcm_s16le")]
    [InlineData("voc", "pcm_u8")]
    [InlineData("ircam", "pcm_s16le")]
    [InlineData("sox", "pcm_s32le")]
    [InlineData("ast", "pcm_s16be_planar")]
    [InlineData("rso", "pcm_u8")]
    [InlineData("kvag", "adpcm_ima_ssi")]
    [InlineData("wsaud", "adpcm_ima_ws")]
    [InlineData("mmf", "adpcm_yamaha")]
    [InlineData("smjpeg", "pcm_s16le")]
    [InlineData("apm", "adpcm_ima_apm")]
    [InlineData("alp", "adpcm_ima_alp")]
    [InlineData("argo_asf", "adpcm_argo")]
    public void AudioMux(string format, string codec)
    {
        string wav = Media("cont-s24.wav", "-f lavfi -i aevalsrc=0.4*sin(2*PI*441*t)|0.3*sin(2*PI*1000*t*t):s=48000:d=2 -c:a pcm_s24le");
        string options = $"-t 1.3 -ac 1 -ar 22050 -c:a {codec} -f {format}" + (format == "argo_asf" ? " -name test" : "");
        AssertSame(wav, options);
        string f = Media($"cont-{codec}.{format}", $"-i {wav} {options}");
        AssertSame(f, Copy);
        DemuxFuzz.Run(f, 12);
    }

    /// <summary>The resampler comes before the cut of -t and must not flush at it.</summary>
    [Theory]
    [InlineData("-t 1.1 -ar 44100 -f s16le")]
    [InlineData("-ss 0.3 -t 1.1 -ar 32000 -c:a flac -f flac")]
    public void CutAfterResampling(string options) =>
        AssertSame(Media("cont-s24.wav", "-f lavfi -i aevalsrc=0.4*sin(2*PI*441*t)|0.3*sin(2*PI*1000*t*t):s=48000:d=2 -c:a pcm_s24le"), options);

    [Theory]
    [InlineData("2 channels (FC+LFE)")]
    [InlineData("5.1(side)")]
    [InlineData("3 channels (FR+FL+FC)")]
    public void LayoutNamesCanBeReadBack(string name)
    {
        Assert.True(Util.ChannelLayout.TryParse(name, out var layout));
        Assert.Equal(name, layout.Describe());
        Assert.False(Util.ChannelLayout.TryParse("3 channels (FC+LFE)", out _));
    }

    /// <summary>Muxes with both tools, then demuxes the file of the reference from the start and from the middle.</summary>
    [Theory]
    [InlineData("mpeg2", "asf", "")]
    [InlineData("mpeg4", "asf", "")]
    [InlineData("mpeg2", "wtv", "")]
    [InlineData("mpeg2", "nut", "")]
    [InlineData("mpeg4", "nut", "-syncpoints none -strict -2")]
    [InlineData("h264", "nut", "-write_index 0")]
    [InlineData("mpeg2", "mxf", "-map 0:v")]
    [InlineData("dv", "mxf", "")]
    [InlineData("mpeg2", "mxf_opatom", "-map 0:v")]
    [InlineData("h264", "matroska", "")]
    public void Mux(string source, string format, string options)
    {
        string input = Source(source);
        AssertSame(input, $"{options} -c copy -f {format}");
        string f = Media($"cont-{source}-{format}{(options.Contains("write_index") ? "-noindex" : options.Contains("none") ? "-nosync" : "")}.{format switch { "asf_stream" => "asf", "mxf_opatom" => "mxf", _ => format }}",
            $"-i {input} {options} -c copy -f {format}");
        AssertSame(f, Copy);
        AssertSame(f, "-f ffmetadata -c copy");
        AssertSame(f, Copy, "-ss 1.1");
        DemuxFuzz.Run(f, 12);
    }

    [Theory]
    [InlineData("asf/bug821-2.asf")]
    [InlineData("wtv/law-and-order-partial.wtv")]
    [InlineData("mxf/Sony-00001.mxf")]
    [InlineData("mxf/Avid-00005.mxf")]
    [InlineData("mxf/C0023S01.mxf")]
    [InlineData("mxf/opatom_missing_index.mxf")]
    [InlineData("real/ra3_in_rm_file.rm")]
    [InlineData("real/ra_288.rm")]
    [InlineData("realaudio/ra3.ra")]
    [InlineData("nsv/witchblade-51kbps.nsv")]
    [InlineData("mlv/M19-0333-cut.MLV")]
    [InlineData("fits/x0cj010ct_d0h.fit")]
    [InlineData("apng/clock.png")]
    [InlineData("jxl/newton.jxl")]
    [InlineData("jxl/l.jxl")]
    [InlineData("lcevc/L_HEVC_640x360p_8bit8bit_2D_dd.ts")]
    [InlineData("dirac/vts.profile-main.drc", true)]
    [InlineData("avif/still_image.avif")]
    [InlineData("heif-conformance/C002.heic")]
    [InlineData("mov/mov-tenc-only-encrypted.mp4")]
    [InlineData("mov/mov-frag-encrypted.mp4")]
    [InlineData("mov/mov-piff-cenc-hybrid.mp4")]
    public void Demux(string sample, bool dimensionsNeedDecoder = false)
    {
        string f = Fate(sample);
        if (dimensionsNeedDecoder) Assert.Equal(Hashes(Ref(f, Copy)), Hashes(Net(f, Copy)));
        else AssertSame(f, Copy);
        DemuxFuzz.Run(f, 8);

        static string Hashes(byte[] text) => string.Join('\n', System.Text.Encoding.Latin1.GetString(text).Split('\n').Where(static l => l.Length > 0 && l[0] != '#').Select(static l => l.Split(',')[5]));
    }

    [Fact]
    public void Decryption() => AssertSame(Fate("mov/mov-3elist-encrypted.mov"), "-map 0 -f framecrc", "-decryption_key 12345678901234567890123456789012");

    [Theory]
    [InlineData("rv10", "rm")]
    [InlineData("rv20", "rm")]
    public void Real(string codec, string format)
    {
        string f = Media($"cont-{codec}.rm", $"-f lavfi -i testsrc=s=176x144:r=25:d=2 -f lavfi -i sine=r=44100:d=2 -c:v {codec} -b:v 200k -c:a ac3 -b:a 96k");
        AssertSame(f, Copy);
        AssertSame(f, $"-c copy -f {format}");
        DemuxFuzz.Run(f, 12);
    }

    [Theory]
    [InlineData("tta", "-f lavfi -i sine=d=2 -c:a tta", "tta")]
    [InlineData("wv", "-f lavfi -i sine=d=2 -c:a wavpack", "wv")]
    [InlineData("apng", "-f lavfi -i testsrc=s=64x48:r=5:d=1 -c:v apng -plays 0", "apng")]
    [InlineData("mpjpeg", "-f lavfi -i testsrc=s=64x48:r=5:d=1 -c:v mjpeg -f mpjpeg", "mpjpeg")]
    [InlineData("fits", "-f lavfi -i testsrc=s=64x48:r=5:d=1 -pix_fmt gray -c:v fits", "fits")]
    [InlineData("ico", "-f lavfi -i testsrc=s=64x48:r=1:d=1 -pix_fmt bgra -c:v bmp", "ico")]
    [InlineData("dv", "-f lavfi -i testsrc=s=720x576:r=25:d=0.5 -f lavfi -i sine=r=48000:d=0.5 -pix_fmt yuv420p -ac 2 -c:v dvvideo", "dv")]
    [InlineData("302", "-f lavfi -i sine=r=96000:d=0.5 -ac 6 -c:a pcm_s24daud -f daud", "daud")]
    [InlineData("dfpwm", "-f lavfi -i sine=r=48000:d=1 -ac 1 -c:a dfpwm", null)]
    [InlineData("obu", "", "obu")]
    [InlineData("amv", "-f lavfi -i testsrc=s=160x128:r=25:d=1 -f lavfi -i sine=r=22050:d=1 -pix_fmt yuvj420p -c:v amv -c:a adpcm_ima_amv -block_size 882", "amv")]
    [InlineData("adx", "-f lavfi -i sine=d=1 -c:a adpcm_adx", "adx")]
    public void Small(string extension, string encode, string? muxer)
    {
        string f = Media("cont-small." + extension, extension == "obu" ? $"-i {Fate("av1-test-vectors/av1-1-b8-02-allintra.ivf")} -c copy -frames:v 10" : encode);
        AssertSame(f, Copy);
        if (muxer is not null) AssertSame(f, $"-c copy -f {muxer}");
        DemuxFuzz.Run(f, 12);
    }

    [Theory]
    [InlineData("-c:v flv")]
    [InlineData("-c:v mjpeg -pix_fmt yuvj420p")]
    public void Swf(string video)
    {
        string f = Media($"cont-swf{(video.Contains("mjpeg") ? 1 : 0)}.swf", $"-i {Mpeg4} {video} -c:a copy -an -frames:v 20");
        AssertSame(f, Copy);
        AssertSame(f, "-c copy -f swf");
        DemuxFuzz.Run(f, 12);
    }

    [Theory]
    [InlineData("ac3", "")]
    [InlineData("eac3", "")]
    [InlineData("mp2", "-spdif_flags be")]
    public void SpdifMuxer(string codec, string options) =>
        AssertSame(Media($"cont-{codec}.mka", $"-f lavfi -i sine=d=2:r=48000 -ac 2 -b:a 192k -c:a {codec}"), $"-c copy {options} -f spdif");

    [Fact]
    public void Mp3Muxer()
    {
        string f = Media("cont.mp3", "-f lavfi -i sine=d=3:r=44100 -ac 2 -c:a libmp3lame -q:a 4 -metadata title=T -metadata artist=A", true);
        AssertSame(f, "-c copy -f mp3");
        AssertSame(f, "-c copy -id3v2_version 3 -write_id3v1 1 -f mp3");
        AssertSame(f, "-c copy -write_xing 0 -id3v2_version 0 -f mp3");
    }

    [Theory]
    [InlineData("hash", "-hash md5")]
    [InlineData("streamhash", "")]
    [InlineData("framehash", "")]
    [InlineData("framemd5", "")]
    [InlineData("md5", "")]
    [InlineData("crc", "")]
    [InlineData("hash", "-hash murmur3")]
    [InlineData("hash", "-hash sha512/224")]
    [InlineData("hash", "-hash ripemd160")]
    [InlineData("mkvtimestamp_v2", "-map 0:v")]
    [InlineData("ffmetadata", "")]
    public void Hashes(string muxer, string options) => AssertSame(Mpeg2, $"{options} -c copy -f {muxer}");

    [Fact]
    public void MpegTsRaw() => AssertSame(Fate("mpegts/loewe.ts"), Copy, "-f mpegtsraw -compute_pcr 1");

    // --- muxers with several files -------------------------------------------------------------------------------

    /// <summary>Both tools write into a directory of their own; names and contents of all files must be equal.</summary>
    private static string AssertSameFiles(string input, string options, string name, string inArgs = "")
    {
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), r = Path.Combine(root, "r"), n = Path.Combine(root, "n");
        Directory.CreateDirectory(r);
        Directory.CreateDirectory(n);
        string[] Args(string dir) => [.. inArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-i", input, .. options.Replace("DIR", dir).Split(' ', StringSplitOptions.RemoveEmptyEntries), "-bitexact", "-y",
            name.Contains('|') ? name.Replace("DIR", dir) : Path.Combine(dir, name)];
        Reference.FFmpeg(["-bitexact", .. Args(r)]);
        Assert.Equal(0, Transcode.Transcoder.Run(Transcode.ToolOptions.Parse(["-bitexact", .. Args(n)])));
        var files = Directory.GetFiles(r, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(r, f)).Order().ToArray();
        Assert.NotEmpty(files);
        Assert.Equal(files, Directory.GetFiles(n, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(n, f)).Order().ToArray());
        foreach (string? f in files)
            Assert.True(File.ReadAllBytes(Path.Combine(r, f!)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(n, f!))), $"{f} differs for {options}");
        Directory.Delete(n, true);
        return r;
    }

    [Theory]
    [InlineData("-c copy -hls_time 1 -hls_list_size 0 -f hls")]
    [InlineData("-c copy -hls_time 1 -hls_list_size 0 -hls_segment_type fmp4 -f hls")]
    [InlineData("-c copy -hls_time 1 -hls_flags single_file -f hls")]
    public void Hls(string options)
    {
        string dir = AssertSameFiles(H264, options, "out.m3u8");
        try
        {
            string list = Path.Combine(dir, "out.m3u8");
            AssertSame(list, Copy);
            AssertSame(list, Copy, "-ss 1.5");
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, true); }
    }

    [Theory]
    [InlineData("-map 0 -c copy -encryption_scheme cenc-aes-ctr -f mp4")]
    [InlineData("-map 0 -c copy -encryption_scheme cenc-aes-ctr -movflags faststart -f mp4")]
    [InlineData("-map 0 -c copy -encryption_scheme cenc-aes-ctr -movflags frag_keyframe+empty_moov -f mp4")]
    [InlineData("-map 0 -c copy -encryption_scheme cenc-aes-ctr -movflags hybrid_fragmented -f mp4")]
    [InlineData("-map 0:a -c copy -encryption_scheme cenc-aes-cbc -encryption_iv 00112233445566778899aabbccddeeff -f mp4")]
    public void MovEncryption(string args) => AssertSame(H264, args + " -encryption_key 76a6c65c5ea762046bd749a2e632ccbb -encryption_kid a7e61c373e219033c21091fa607bf3b8 -fflags +bitexact");

    /// <summary>"sample|mapped streams|muxer options": CENC with counter mode and with the 1:9 pattern, and the decrypted packets again.</summary>
    [Fact]
    public void Encryption() => FilterTests.Run(string.Join('\n', from l in new[]
        {
            "h264-conformance/SVA_Base_B.264|v|", "h264-conformance/CVSE2_Sony_B.jsv|v|", "h264-conformance/CI1_FT_B.264|v|", "h264-conformance/CVMP_MOT_FRM_L31_B.26l|v|",
            "hevc-conformance/WPP_F_ericsson_MAIN_2.bit|v|", "hevc-conformance/SLPPLP_A_VIDYO_2.bit|v|-tag:v hvc1", "hevc-conformance/DSLICE_A_HHI_5.bit|v|",
            "av1-test-vectors/av1-1-b8-03-sizeup.ivf|v|", "av1-test-vectors/av1-1-b8-22-svc-L2T2.ivf|v|", "vp9-test-vectors/vp90-2-10-show-existing-frame2.webm|v|", "vp9-test-vectors/vp91-2-04-yuv444.webm|v|",
        }
        from s in new[] { "cenc-aes-ctr", "cenc-aes-cbc", "cenc-aes-cbc -movflags frag_keyframe+empty_moov", "cenc-aes-ctr -movflags frag_keyframe+empty_moov" } select $"{l}|{s}"), static l =>
    {
        string[] f = l.Split('|');
        const string Keys = "-encryption_key 76a6c65c5ea762046bd749a2e632ccbb -encryption_kid a7e61c373e219033c21091fa607bf3b8 -encryption_iv 00112233445566778899aabbccddeeff";
        string args = $"-map 0:{f[1]} -c copy {f[2]} -encryption_scheme {f[3]} {Keys} -fflags +bitexact -f mp4";
        byte[] expected = Ref(Fate(f[0]), args);
        Assert.True(expected.Length > 0, "no output");
        Assert.True(expected.AsSpan().SequenceEqual(Net(Fate(f[0]), args)), "files differ");
        string file = Path.Combine(Path.GetTempPath(), $"enc-{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(file, expected);
            AssertSame(file, "-map 0 -c copy -f framecrc", "-decryption_key 76a6c65c5ea762046bd749a2e632ccbb");
        }
        finally { File.Delete(file); }
    });

    [Fact]
    public void Lcevc()
    {
        string dir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), f = Path.Combine(dir, "a.lcevc");
        Directory.CreateDirectory(dir);
        try
        {
            Reference.FFmpeg("-v", "error", "-i", Fate("lcevc/L_H264_640x360p_8bit8bit_2D_dd_dualTrack.ts"), "-map", "0:1", "-c", "copy", f);
            AssertSame(f, Copy);
            AssertSame(f, "-c copy -f lcevc");
            DemuxFuzz.Run(f, 20);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A JPEG picture with a gain map, as in FATE.</summary>
    [Fact]
    public void JpegMultiPicture()
    {
        string f = Media("cont-gainmap.jpg", "-f lavfi -i testsrc2=s=64x48:r=1:d=1 -filter_complex " +
            "setparams=color_trc=smpte2084:color_primaries=bt2020,scale,split[a][hdr];[a]setparams=color_trc=iec61966-2-1:color_primaries=bt709,split[b][sdr];[b]scale[base];[sdr][hdr]gainmap=mode=maxrgb,scale[gain] " +
            "-map [base] -map [gain] -stream_group type=gain_map:st=0:st=1:el_index=1 -pix_fmt yuvj444p -c:v mjpeg -f jpeg_mpf");
        AssertSame(f, "-map 0 -c copy -f framecrc");
        AssertSame(f, "-map 0 -c copy -t 1 -f framecrc", "-f jpeg_mpf -loop 1");
        AssertSame(f, "-map 0:1 -c copy -f jpeg_mpf");
        DemuxFuzz.Run(f, 40);
    }

    /// <summary>Damaged playlists. The end marker stays: without it the playlist is live, and the reader waits for more, as in C.</summary>
    [Fact]
    public void HlsDamage()
    {
        string dir = AssertSameFiles(H264, "-c copy -hls_time 1 -hls_list_size 0 -hls_segment_type fmp4 -f hls", "out.m3u8"), list = Path.Combine(dir, "out.m3u8"), bad = Path.Combine(dir, "bad.m3u8");
        byte[] data = File.ReadAllBytes(list);
        try
        {
            for (int i = 0; i < 100; i++)
            {
                var rnd = new Random(i);
                byte[] d = i % 5 == 4 ? data[..rnd.Next(data.Length)] : [.. data];
                for (int n = i % 5 * 2; n > 0 && i % 5 != 4; n--) d[rnd.Next(d.Length)] = (byte)rnd.Next(32, 127);
                File.WriteAllBytes(bad, [.. d, .. "\n#EXT-X-ENDLIST\n"u8]);
                try
                {
                    using var demux = Format.FormatRegistry.Open(bad);
                    using var pkt = new Codec.Packet();
                    for (int n = 0; n < 10_000 && demux.ReadFrame(pkt); n++) pkt.Unref();
                }
                catch (Util.SharpFFException) { }
            }
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, true); }
    }

    [Theory]
    [InlineData("-c copy -f segment -segment_time 1 -reset_timestamps 1 -segment_list DIR/list.csv", "s%03d.ts")]
    [InlineData("-c copy -f segment -segment_time 1 -segment_format mp4", "s%03d.mp4")]
    [InlineData("-c copy -f dash -seg_duration 1", "out.mpd")]
    [InlineData("-c copy -f hds -min_frag_duration 1000000", "out")]
    [InlineData("-c copy -f dash -seg_duration 1 -use_template 0 -single_file 1", "out.mpd")]
    [InlineData("-c copy -map 0 -f tee", "[f=mpegts]DIR/a.ts|[f=framecrc:select=v]DIR/b.crc")]
    [InlineData("-map 0 -c copy -f fifo -fifo_format mpegts", "a.ts")]
    public void Segments(string options, string name) => Directory.Delete(Path.GetDirectoryName(AssertSameFiles(H264, options, name))!, true);

    [Fact]
    public void Concat()
    {
        string f = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".ffconcat");
        File.WriteAllText(f, $"ffconcat version 1.0\nfile '{Mpeg2}'\ninpoint 0.5\noutpoint 2\nfile '{Mpeg2}'\nduration 3\n");
        try
        {
            AssertSame(f, Copy, "-safe 0");
            AssertSame(f, Copy, "-safe 0 -ss 2");
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void AsfStreamMuxer() => AssertSame(Mpeg2, "-map 0 -c copy -f asf_stream");

    /// <summary>The file name is part of a GXF file.</summary>
    [Fact]
    public void Gxf()
    {
        string dir = AssertSameFiles(Broadcast, "-map 0 -c copy", "a.gxf"), f = Path.Combine(dir, "a.gxf");
        try
        {
            AssertSame(f, Copy);
            AssertSame(f, Copy, "-ss 0.5");
            DemuxFuzz.Run(f, 12);
        }
        finally { Directory.Delete(Path.GetDirectoryName(dir)!, true); }
    }

    [Theory]
    [InlineData("heif-conformance/C002.heic", "-c copy -f mp4")]
    [InlineData("avif/still_image.avif", "-c copy -f avif")]
    [InlineData("av1-test-vectors/av1-1-b8-02-allintra.ivf", "-c copy -frames:v 5 -f avif")]
    [InlineData("mov/mov-tenc-only-encrypted.mp4", "-c copy -f mp4")]
    [InlineData("av1-test-vectors/av1-1-b8-03-sizeup.ivf", "-c copy -f obu")]
    public void Remux(string sample, string options) => AssertSame(Fate(sample), options);
}
