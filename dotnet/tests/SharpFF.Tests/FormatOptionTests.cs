namespace SharpFF.Tests;

/// <summary>Options and corner cases of the layer under all demuxers and muxers, as command lines that run through both tools.</summary>
public class FormatOptionTests
{
    private static void Run(string lines) => CliTests.Run(lines);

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
        crc|-framerate 30000/1001 -raw_packet_size 77 -i fate:h264-conformance/aud_mw_e.264 -c copy -bitexact -f framecrc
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
}
