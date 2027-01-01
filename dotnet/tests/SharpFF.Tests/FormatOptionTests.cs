namespace SharpFF.Tests;

/// <summary>Options and corner cases of the layer under all demuxers and muxers, as command lines that run through both tools.</summary>
public class FormatOptionTests
{
    private static void Run(string lines) => CliTests.Run(lines);

    [Fact]
    public void MpegMuxerOptions() => Run("""
        mkv|-i MPG2 -map 0 -c copy -bitexact -flush_packets 1
        mkv|-i MPG2 -map 0 -c copy -bitexact -max_interleave_delta 10k
        ts|-i MPG2 -map 0 -c copy -bitexact -max_delay 300000
        ts|-i MPG2 -map 0 -c copy -bitexact -mpegts_service_type 0x20
        ts|-i MPG2 -map 0 -c copy -bitexact -pat_period 200ms -mpegts_flags 0x1+4
        ts|-i MPG2 -map 0 -c copy -bitexact -pat_period -1
        mpg|-i MPG2 -map 0 -c copy -bitexact
        mpeg|-i MPG2 -map 0 -c copy -bitexact
        vob|-i MPG2 -map 0 -c copy -bitexact
        mpg|-i MPG2 -map 0 -c copy -bitexact -max_delay 0
        mpd|-i MP4 -c copy -bitexact -max_playback_rate 2
        mpg|-i MPG2 -map 0 -c copy -bitexact -output_ts_offset 30000 -f dvd
        """);

    /// <summary>C writes padding without end here, so there is nothing to compare with: the port has to stop with an error.</summary>
    [Fact]
    public void PacketSizeWithoutRoom()
    {
        string output = Path.Combine(Path.GetTempPath(), $"vcd-{Guid.NewGuid():N}.mpg");
        try
        {
            Assert.NotEqual(0, Tool.Program.Main(["-i", CliTests.Input("MPG2"), "-map", "0", "-c", "copy", "-packetsize", "20", "-f", "vcd", "-y", output]));
            Assert.InRange(new FileInfo(output).Length, 0, 1 << 20);
        }
        finally { File.Delete(output); }
    }

    [Fact]
    public void CreationTime() => Run("""
        flv|-i MP4 -c copy -bitexact -metadata creation_time=2021-02-03T04:05:06Z
        flv|-i MP4 -c copy -bitexact -metadata creation_time=20210203T040506
        mov|-i MP4 -c copy -bitexact -metadata creation_time=2021-02-03T04:05:06.5-0230
        mkv|-i MP4 -c copy -bitexact -metadata creation_time=2021-02-31T04:05:06+05
        mkv|-i MP4 -c copy -bitexact -metadata creation_time=2021/02/03
        caf|-i WAV -c copy -bitexact -metadata creation_time=2021-02-03T04:05:06Z
        asf|-i MP4 -c copy -bitexact -metadata creation_time=2021-02-03T04:05:06Z
        """);

    [Fact]
    public void DiscardLevels() => Run("""
        crc|-discard:v nokey -i MP4 -map 0 -c copy -bitexact -f framecrc
        crc|-max_streams 1 -i MP4 -map 0 -c copy -bitexact -f framecrc
        crc|-max_streams 2 -i MP4 -map 0 -c copy -bitexact -f framecrc
        crc|-discard:v bidir -i MP4 -map 0 -c copy -bitexact -f framecrc
        """);

    /// <summary>Standard input from a file is searched like the file, and the chunk sizes of a short AVI header reach a pipe.</summary>
    [Fact]
    public void StandardStreams()
    {
        string mp4 = CliTests.Input("MP4"), mpeg = CliTests.Input("MPG2"), mkv = CliTests.Input("MKV");
        foreach (string line in (string[])[$"-i - -c copy -f framecrc - < {mp4}", $"-ss 1 -i - -c copy -f framecrc - < {mpeg}", $"-ss 1 -i pipe: -c copy -f framecrc - < {mkv}", $"-i {mpeg} -map 0 -c copy -f avi - | cat"])
        {
            string args = line.Replace("-c copy", "-c copy -bitexact");
            byte[] c = Shell($"'{Path.Combine(Reference.RefDir, "ffmpeg")}' -v quiet {args}"), port = Shell($"dotnet '{typeof(Tool.Program).Assembly.Location}' -v quiet {args}");
            Assert.True(c.AsSpan().SequenceEqual(port), $"{line}: {c.Length} bytes, port {port.Length}");
        }

        static byte[] Shell(string command) => Reference.ExecAny("/bin/sh", "-c", command).Output;
    }

    [Fact]
    public void FormatFlags() => Run("""
        crc|-fflags +genpts -i MPG2 -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +genpts -i MKV -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +igndts -i MKV -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +igndts -i MPG2 -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +nofillin -i MKV -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +nofillin -i MPG2 -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +noparse+nofillin -i MPG2 -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +nobuffer -i MPG2 -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +nobuffer -i MKV -map 0 -c copy -bitexact -f framecrc
        crc|-fflags +ignidx -ss 1.5 -i MKV -map 0 -c copy -bitexact -f framecrc
        ts|-i MP4 -c copy -bitexact -fflags -autobsf
        mp4|-i MP4 -c copy -fflags bitexact
        """);

    [Fact]
    public void Mp3Seeking() => Run("""
        crc|-fflags +fastseek -ss 5 -i fate:gapless/gapless.mp3 -c copy -bitexact -f framecrc
        crc|-usetoc 1 -ss 2.5 -i fate:gapless/gapless.mp3 -c copy -bitexact -f framecrc
        crc|-usetoc 1 -ss 2.5 -i fate:mp3-conformance/compl.bit -c copy -bitexact -f framecrc
        crc|-fflags +fastseek -ss 2.5 -i fate:mp3-conformance/compl.bit -c copy -bitexact -f framecrc
        """);

    /// <summary>TS_DISCONT of m4v; rates by name and as fractions; raw_packet_size.</summary>
    [Fact]
    public void RawVideoOptions() => Run("""
        crc|-i fate:mpeg4/demo.m4v -c copy -bitexact -f framecrc
        crc|-framerate ntsc -i fate:mpeg4/demo.m4v -c copy -bitexact -f framecrc
        crc|-framerate 30000/1001 -raw_packet_size 77 -i fate:h264-conformance/AUD_MW_E.264 -c copy -bitexact -f framecrc
        crc|-framerate pal -i fate:av1/still_picture_rgb.obu -c copy -bitexact -f framecrc
        """);

    /// <summary>alpha_mode of decoders and encoders, the graphics mode of QuickTime files, and the conversion between the two kinds of alpha.</summary>
    [Fact]
    public void AlphaMode() => Run("""
        mov|-i fate:png1/lena-rgba64.png -c copy -bitexact
        mov|-i fate:exr/rgba_multiscanline_half_b44.exr -c copy -bitexact
        mp4|-i fate:exr/rgba_multiscanline_half_b44.exr -c copy -bitexact
        mov|-i fate:png1/lena-rgba.png -c:v qtrle -bitexact
        mov|-alpha_mode premultiplied -i fate:png1/lena-rgba.png -c:v qtrle -bitexact
        exr|-i fate:png1/lena-rgba.png -bitexact
        crc|-alpha_mode premultiplied -i fate:png1/lena-rgba.png -vf format=alpha_modes=straight -bitexact -f framecrc
        """);

    /// <summary>Files where the C muxer goes on although a part of the header cannot be written.</summary>
    [Fact]
    public void IncompleteHeaders() => Run("""
        flv|-i fate:av1/switch_frame.ivf -c copy -bitexact
        flv|-i fate:av1/still_picture_rgb.obu -c copy -bitexact
        mov|-i fate:wav/IMAADPCM_3bits.wav -c copy -bitexact
        mov|-i fate:duck/vf2end-partial.avi -map 0 -c copy -t 2 -bitexact
        mkv|-i fate:flv/multitrack.flv -map 0 -c copy -bitexact
        nut|-i fate:svq3/Vertical400kbit.sorenson3.mov -c copy -bitexact
        ffmeta|-i fate:ds2/olympus-lp.ds2 -bitexact -f ffmetadata
        ffmeta|-i fate:dss/sp.dss -bitexact -f ffmetadata
        """);

    /// <summary>Formats with discontinuous timestamps: a first packet that is far from 0 is moved to 0.</summary>
    [Fact]
    public void FirstTimestamp() => Run("""
        crc|-seek_timestamp 1 -ss 1.2 -i fate:aac/latm_000000001180bc60.mpg -c copy -bitexact -f framecrc
        crc|-itsoffset 20 -i TS -map 0 -c copy -bitexact -f framecrc
        crc|-itsoffset 5 -i TS -map 0 -c copy -bitexact -f framecrc
        """);

    /// <summary>avio_seek fails shortly behind the end of a file and succeeds far behind it.</summary>
    [Fact]
    public void SeekBehindTheEnd() => Run("""
        crc|-ss 0.7 -i fate:wav/wrong-avg-byterate.wav -c copy -bitexact -f framecrc
        crc|-ss 1.7 -copyts -i fate:wav/wrong-avg-byterate.wav -c copy -bitexact -f framecrc
        crc|-ss 30 -i fate:wav/wrong-avg-byterate.wav -c copy -bitexact -f framecrc
        """);

    /// <summary>Timed ID3 has no track in MP4: its packets become emsg boxes.</summary>
    [Fact]
    public void EventMessages() => Run("""
        mp4|-i fate:mpegts/id3.ts -map 0 -c copy -bitexact
        mov|-i fate:mpegts/id3.ts -map 0 -c copy -bitexact
        mp4|-i fate:mpegts/id3.ts -map 0 -c copy -movflags frag_keyframe+empty_moov -bitexact
        """);

    /// <summary>The names of metadata are not case-sensitive.</summary>
    [Fact]
    public void MetadataCase() => Run("""
        ts|-i fate:musepack/inside-mp7.mpc -t 1 -c copy -bitexact
        ts|-i fate:musepack/inside-mp7.mpc -t 1 -c copy -metadata SERVICE_name=x -metadata Service_Provider=y -bitexact
        wav|-i fate:musepack/inside-mp7.mpc -t 1 -metadata Umid=0x0102 -metadata Coding_History=y -metadata Time_Reference=33 -write_bext 1 -bitexact
        avi|-i fate:musepack/inside-mp7.mpc -t 1 -metadata:s:a TITLE=x -metadata:s:a Language=ger -c:a pcm_s16le -bitexact
        """);
}
