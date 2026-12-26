namespace SharpFF.Tests;

public class MatroskaTests
{
    private const string Copy = "-map 0 -c copy -f framecrc", Mkv = "-map 0 -c copy -f matroska", WebM = "-map 0 -c copy -f webm";
    private const string V = "-f lavfi -i testsrc2=s=176x144:r=25:d=2", A = "-f lavfi -i sine=440:r=48000:d=2";

    [Theory]
    [InlineData("aac")] [InlineData("flac")] [InlineData("alac")] [InlineData("ac3")] [InlineData("mp2")] [InlineData("wavpack")] [InlineData("tta")] [InlineData("pcm_s16le")]
    [InlineData("pcm_s24le")] [InlineData("pcm_f32le")] [InlineData("adpcm_ms")] [InlineData("wmav2")]
    public void Audio(string codec) => Reference.AssertSame(Reference.Media($"mkv-a-{codec}.mka", $"{A} -c:a {codec}"), Copy);

    [Theory]
    [InlineData("ffv1")] [InlineData("mpeg2video")] [InlineData("mjpeg")] [InlineData("huffyuv")] [InlineData("png")] [InlineData("prores_ks")] [InlineData("cinepak")] [InlineData("rawvideo")]
    public void Video(string codec) => Reference.AssertSame(Reference.Media($"mkv-v-{codec}.mkv", $"-f lavfi -i testsrc2=s=176x144:r=25:d=0.6 -c:v {codec}"), Copy);

    private static string X264() => Reference.Media("mkv-x264mp3.mkv", $"{V} {A} -c:v libx264 -bf 3 -c:a libmp3lame -metadata title=Hello -metadata:s:a:0 language=fre -disposition:a:0 +forced", systemFFmpeg: true);
    private static string X264Aac() => Reference.Media("mkv-x264aac.mp4", $"{V} {A} -c:v libx264 -bf 3 -g 12 -c:a aac", systemFFmpeg: true);
    private static string Vp8() => Reference.Media("mkv-vp8vorbis.webm", $"{V} {A} -c:v libvpx -b:v 200k -c:a libvorbis", systemFFmpeg: true);
    private static string Flac() => Reference.Media("mkv-ffv1flac.mkv", $"{V} {A} -c:v ffv1 -c:a flac -cluster_time_limit 500 -cues_to_front 1");

    [Fact]
    public void ProbeAndSeek()
    {
        foreach (string f in new[] { X264(), Flac() })
        {
            ProbeCompare.AssertStreams(f);
            foreach (string t in new[] { "0", "0.33", "1.1", "1.7" }) ProbeCompare.AssertPackets(f, t + "%+#8");
        }
    }

    /// <summary>Whole files, byte for byte.</summary>
    [Theory]
    [InlineData("")] [InlineData("-cues_to_front 1")] [InlineData("-reserve_index_space 2000")] [InlineData("-live 1")] [InlineData("-cluster_size_limit 5000")]
    [InlineData("-cluster_time_limit 300 -cues_to_front 1")] [InlineData("-write_crc32 0 -default_mode infer")] [InlineData("-metadata_header_padding 500")]
    [InlineData("-timestamp_scale 100000")] [InlineData("-avoid_negative_ts make_zero")]
    public void Remux(string options)
    {
        Reference.AssertSame(X264(), Mkv + " " + options);
        Reference.AssertSame(X264Aac(), Mkv + " " + options);
        Reference.AssertSame(Flac(), Mkv + " " + options);
    }

    [Fact]
    public void RemuxOther()
    {
        Reference.AssertSame(Vp8(), WebM);
        Reference.AssertSame(Vp8(), Mkv);
        foreach (string c in new[] { "flac", "alac", "wavpack", "tta", "pcm_s16le", "pcm_f32le" }) Reference.AssertSame(Reference.Media($"mkv-a-{c}.mka", $"{A} -c:a {c}"), Mkv);
        Reference.AssertSame(Reference.Media("mkv-adts.aac", $"{A} -c:a aac"), Mkv); // aac_adtstoasc
        Reference.AssertSame(X264(), "-map 0:v -c copy -dash 1 -dash_track_number 3 -f matroska");
    }

    [Theory]
    [InlineData("mkv/1242-small.mkv")] [InlineData("mkv/codec_delay_opus.mkv")] [InlineData("mkv/flac_channel_layouts.mka")] [InlineData("mkv/lzo.mka")]
    [InlineData("mkv/prores_zlib.mkv")] [InlineData("mkv/spherical.mkv")] [InlineData("mkv/xiph_lacing.mka")] [InlineData("vp8_alpha/vp8_video_with_alpha.webm")]
    [InlineData("wmapro/end_discard.mkv")]
    public void FateSamples(string file) => Reference.AssertSame(Reference.Fate(file), Copy);

    [Fact]
    public void Damaged()
    {
        DemuxFuzz.Run(X264(), 60);
        DemuxFuzz.Run(Flac(), 60);
        DemuxFuzz.Run(Vp8(), 60);
        DemuxFuzz.Run(Reference.Fate("mkv/xiph_lacing.mka"), 40);
        DemuxFuzz.Run(Reference.Fate("mkv/prores_zlib.mkv"), 40);
    }
}
