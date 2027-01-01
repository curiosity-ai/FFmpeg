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
}
