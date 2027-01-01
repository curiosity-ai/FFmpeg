using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Local protocols and file options, alone and inside each other, against the C tool: output and exit status.</summary>
public class ProtocolTests
{
    private const string Key = "-key 00112233445566778899aabbccddeeff -iv 000102030405060708090a0b0c0d0e0f";

    /// <summary>{NAME} is a generated file of <see cref="CliTests"/>.</summary>
    private static string Fill(string lines)
    {
        foreach (string n in (ReadOnlySpan<string>)["WAV", "TS", "MP4", "YUV"]) lines = lines.Replace($"{{{n}}}", CliTests.Input(n));
        return lines;
    }

    private static void Run(string lines) => CliTests.Run(Fill(lines));

    private static string Temp(string name, string text)
    {
        string path = Path.Combine(Path.GetTempPath(), $"proto-{Guid.NewGuid():N}-{name}");
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void Concat()
    {
        string list = Temp("list.txt", CliTests.Input("WAV") + "\r\n" + CliTests.Input("WAV") + "\n"), empty = Temp("empty.txt", "");
        try
        {
            Run($$"""
                crc|-i concat:{WAV} -c copy -bitexact -f framecrc
                crc|-i concat:{TS}|{TS} -c copy -bitexact -f framecrc
                crc|-ss 1 -i concat:{TS}|{TS} -c copy -bitexact -f framecrc
                crc|-i concat:{TS}|nosuch -c copy -bitexact -f framecrc
                crc|-i concat:subfile,,start,0,end,20000,,:{WAV}|{WAV} -c copy -bitexact -f framecrc
                crc|-i concat:async:{WAV} -c copy -bitexact -f framecrc
                crc|-i concatf:{{list}} -c copy -bitexact -f framecrc
                crc|-i concatf:{{empty}} -c copy -bitexact -f framecrc
                crc|-i concatf:nosuch -c copy -bitexact -f framecrc
                ts|-i {MP4} -c copy -f mpegts concat:x.ts
                """);
        }
        finally
        {
            File.Delete(list);
            File.Delete(empty);
        }
    }

    [Fact]
    public void Subfile() => Run("""
        crc|-i subfile,,start,0,end,0,,:{WAV} -c copy -bitexact -f framecrc
        crc|-i subfile,,start,0,end,20000,,:{WAV} -c copy -bitexact -f framecrc
        crc|-i subfile,,start,376,end,90240,,:{TS} -c copy -bitexact -f framecrc
        crc|-ss 0.5 -i subfile,,start,376,end,0,,:{TS} -c copy -bitexact -f framecrc
        crc|-i subfile,,start,500,end,100,,:{WAV} -c copy -bitexact -f framecrc
        crc|-i subfile,,foo,500,,:{WAV} -c copy -bitexact -f framecrc
        crc|-i subfile,,start,1:{WAV} -c copy -bitexact -f framecrc
        crc|-i subfile:{WAV} -c copy -bitexact -f framecrc
        crc|-start 0 -end 20000 -i subfile:{WAV} -c copy -bitexact -f framecrc
        """);

    [Fact]
    public void CacheAndAsync() => Run("""
        crc|-i cache:{MP4} -c copy -bitexact -f framecrc
        crc|-i async:{MP4} -c copy -bitexact -f framecrc
        crc|-i cache:async:{MP4} -c copy -bitexact -f framecrc
        crc|-read_ahead_limit 0 -i cache:{TS} -c copy -bitexact -f framecrc
        crc|-read_ahead_limit -2 -i cache:{TS} -c copy -bitexact -f framecrc
        crc|-ss 0.8 -i async:{TS} -c copy -bitexact -f framecrc
        crc|-ss 0.8 -i cache:{MP4} -c copy -bitexact -f framecrc
        crc|-i async:nosuch -c copy -bitexact -f framecrc
        """);

    [Fact]
    public void Data() => Run("""
        srt|-f srt -i data:text/plain;base64,MQowMDowMDowMSwwMDAgLS0+IDAwOjAwOjAyLDAwMApIZWxsbwo= -f srt
        srt|-f srt -i data:;base64,MQowMDowMDowMSwwMDAgLS0+IDAwOjAwOjAyLDAwMApIZWxsbwo -f srt
        srt|-f srt -i data:;base64,#### -f srt
        srt|-f srt -i data:text/plain;foo,1 -f srt
        srt|-f srt -i data:x/y,1%0A00 -f srt
        srt|-f srt -i data:nocomma -f srt
        """);

    [Fact]
    public void FileOptions() => Run("""
        crc|-seekable 0 -i {WAV} -c copy -bitexact -f framecrc
        crc|-seekable 0 -i {MP4} -c copy -bitexact -f framecrc
        crc|-seekable 2 -i {MP4} -c copy -bitexact -f framecrc
        crc|-blocksize 1000 -i {WAV} -c copy -bitexact -f framecrc
        crc|-pkt_size 1000 -i {WAV} -c copy -bitexact -f framecrc
        mp4|-i {MP4} -c copy -seekable 0 -bitexact
        ts|-i {MP4} -c copy -truncate 0 -bitexact
        ts|-i {MP4} -c copy -blocksize 1000 -bitexact
        ts|-i {MP4} -c copy -blocksize 0 -bitexact
        ts|-i {MP4} -c copy -fd 9999 -bitexact -f mpegts fd:
        ts|-i {MP4} -c copy -bitexact -f mpegts pipe:x
        """);

    [Fact]
    public void Lists() => Run("""
        crc|-protocol_whitelist file -i {WAV} -c copy -bitexact -f framecrc
        crc|-protocol_whitelist data -i {WAV} -c copy -bitexact -f framecrc
        crc|-protocol_blacklist file -i {WAV} -c copy -bitexact -f framecrc
        crc|-protocol_blacklist data -i {WAV} -c copy -bitexact -f framecrc
        crc|-protocol_whitelist file -i concat:{WAV} -c copy -bitexact -f framecrc
        crc|-protocol_whitelist file,concat -i concat:{WAV} -c copy -bitexact -f framecrc
        crc|-protocol_whitelist concat -i concat:{WAV} -c copy -bitexact -f framecrc
        crc|-i nosuch:{WAV} -c copy -bitexact -f framecrc
        crc|-i tee:{WAV} -c copy -bitexact -f framecrc
        ts|-i {MP4} -c copy -f mpegts nosuch:x
        """);

    [Theory]
    [InlineData("")]
    [InlineData("-safe 0")]
    [InlineData("-safe 0 -protocol_whitelist file,subfile,concat,data")]
    public void ConcatScripts(string options)
    {
        string wav = CliTests.Input("WAV"), dir = Path.GetTempPath();
        string[] scripts =
        [
            Temp("a.ffconcat", $"file 'subfile,,start,0,end,20000,,:{wav}'\nfile {wav}\n"), Temp("b.ffconcat", $"file concat:{wav}\n"), Temp("c.ffconcat", $"file file:{wav}\n"),
            Temp("d.ffconcat", "file '../tmp/./nosuch.wav'\n"), Temp("e.ffconcat", "file http://localhost/x.wav\n"),
        ];
        try { Run(string.Join('\n', scripts.Select(s => $"crc|-f concat {options} -i {s} -c copy -bitexact -f framecrc"))); }
        finally { foreach (string s in scripts) File.Delete(s); }
    }

    /// <summary>Commands that write {out}: both tools must write the same file.</summary>
    [Theory]
    [InlineData("-i {MP4} -c copy -f mpegts " + Key + " crypto:{out}")]
    [InlineData("-i {MP4} -c copy -f mpegts -encryption_key 00112233445566778899aabbccddeeff -encryption_iv 000102030405060708090a0b0c0d0e0f crypto:{out}")]
    [InlineData("-i {MP4} -c copy -bitexact -f mp4 " + Key + " crypto:{out}")]
    [InlineData("-i {WAV} -c copy -f s16le -key 0011 -iv 000102030405060708090a0b0c0d0e0f crypto:{out}")]
    [InlineData("-i {WAV} -c copy -f s16le crypto:{out}")]
    [InlineData("-i {MP4} -c copy -f mpegts md5:{out}")]
    [InlineData("-i {MP4} -c copy -f mpegts tee:{out}|{out}.2")]
    [InlineData("-i {MP4} -c copy -f mpegts tee:[truncate=1]{out}|[blocksize=99]{out}.2")]
    [InlineData("-i {MP4} -c copy -f mpegts tee:[foo=1]{out}")]
    [InlineData("-i {MP4} -c copy -f mpegts tee:{out}|nosuchdir/x")]
    [InlineData("-i {MP4} -c copy -f mpegts file:{out}")]
    [InlineData("-i {MP4} -map 0:a -c copy -f segment -segment_time 0.5 -segment_list file:{out} -bitexact file:{out}.%d.ts")]
    [InlineData("-i {MP4} -c copy -f hls -hls_time 1 -hls_segment_filename {out}.%d.ts file:{out}")]
    [InlineData("-i {YUV} -frames:v 1 -c:v pgmyuv -protocol_opts truncate=1 -f image2 -update 1 {out}")]
    [InlineData("-i {YUV} -frames:v 1 -c:v pgmyuv -protocol_opts foo=1 -f image2 -update 1 {out}")]
    [InlineData("-i {YUV} -frames:v 1 -c:v pgmyuv -f image2 -update 1 file:{out}")]
    public void Writing(string command)
    {
        string dir = Directory.CreateTempSubdirectory("proto").FullName, file = Path.Combine(dir, "x");
        string[] args = [.. Fill(command).Replace("{out}", file).Split(' '), "-y"];
        args = [args[^1], .. args[..^1]];
        (string Name, byte[] Data)[] Take()
        {
            var r = Directory.GetFiles(dir).Order().Select(static f => (Path.GetFileName(f), File.ReadAllBytes(f))).ToArray();
            foreach (string f in Directory.GetFiles(dir)) File.Delete(f);
            return r;
        }
        try
        {
            int code = ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", .. args]).Code;
            var expected = Take();
            Assert.Equal(code, Tool.Program.Main(args));
            var actual = Take();
            if (code != 0) return;
            Assert.Equal(expected.Select(static f => f.Name), actual.Select(static f => f.Name));
            for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i].Data, actual[i].Data);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Decryption()
    {
        string file = Path.Combine(Path.GetTempPath(), $"proto-{Guid.NewGuid():N}.bin");
        try
        {
            foreach (string format in (ReadOnlySpan<string>)["mpegts", "matroska"])
            {
                FFmpeg([.. Fill($"-i {{MP4}} -c copy -f {format} -y {Key} crypto:{file}").Split(' ')]);
                Run($$"""
                    crc|{{Key}} -i crypto:{{file}} -c copy -bitexact -f framecrc
                    crc|{{Key}} -i crypto+file:{{file}} -c copy -bitexact -f framecrc
                    crc|-ss 1 {{Key}} -i crypto:{{file}} -c copy -bitexact -f framecrc
                    crc|{{Key}} -i cache:crypto:{{file}} -c copy -bitexact -f framecrc
                    crc|-decryption_key 00112233445566778899aabbccddeeff -decryption_iv 000102030405060708090a0b0c0d0e0f -i crypto:{{file}} -c copy -bitexact -f framecrc
                    crc|-key 00 -iv 000102030405060708090a0b0c0d0e0f -i crypto:{{file}} -c copy -bitexact -f framecrc
                    crc|-key 00112233445566778899aabbccddeeff -i crypto:{{file}} -c copy -bitexact -f framecrc
                    crc|-i crypto:{{file}} -c copy -bitexact -f framecrc
                    """);
            }
        }
        finally { File.Delete(file); }
    }

    /// <summary>Keys and segments named by other protocols in playlists.</summary>
    [Theory]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"data:;base64,ABEiM0RVZneImaq7zN3u/w==\",IV=0x000102030405060708090a0b0c0d0e0f\n#EXTINF:1,\n{enc}")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"data:;base64,ABEi\",IV=0x000102030405060708090a0b0c0d0e0f\n#EXTINF:1,\n{enc}")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"nosuch.key\",IV=0x000102030405060708090a0b0c0d0e0f\n#EXTINF:1,\n{enc}")]
    [InlineData("#EXTINF:1,\nsubfile,,start,0,end,0,,:{ts}")]
    [InlineData("#EXTINF:1,\nconcat:{ts}")]
    [InlineData("#EXTINF:1,\nfile:{ts}")]
    [InlineData("#EXTINF:1,\n./sub/../{name}")]
    public void Playlists(string segments)
    {
        string dir = Directory.CreateTempSubdirectory("proto").FullName;
        try
        {
            File.Copy(CliTests.Input("TS"), Path.Combine(dir, "a.ts"));
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            FFmpeg([.. Fill($"-i {{TS}} -c copy -f mpegts -y {Key} crypto:{dir}/enc.ts").Split(' ')]);
            File.WriteAllText(Path.Combine(dir, "x.m3u8"), "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n"
                + segments.Replace("{enc}", "enc.ts").Replace("{ts}", dir + "/a.ts").Replace("{name}", "a.ts") + "\n#EXT-X-ENDLIST\n");
            Run($"crc|-i {dir}/x.m3u8 -c copy -bitexact -f framecrc\ncrc|-allowed_extensions ALL -i {dir}/x.m3u8 -c copy -bitexact -f framecrc");
        }
        finally { Directory.Delete(dir, true); }
    }
}
