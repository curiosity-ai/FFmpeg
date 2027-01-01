using System.Security.Cryptography;
using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// Whole command lines of the container formats: exit code and every file that they write must be equal. "@/" is a directory that is
/// empty at the start, "%/" one with the prepared inputs; AV is an MPEG-TS file with MPEG-2 video and AAC, MP4 one with MPEG-4 video and AAC.
/// </summary>
public sealed class ContainerCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(DotnetDir, "artifacts/tmp", $"command-{Guid.NewGuid():N}")).FullName;
    private string In => Path.Combine(_root, "in");
    private string Out => Path.Combine(_root, "out");
    private static string Av => Media("command-av.ts", "-f lavfi -i testsrc2=s=160x120:r=25:d=6 -f lavfi -i sine=440:r=44100:d=6 -c:v mpeg2video -g 25 -b:v 300k -c:a aac -b:a 64k -threads 1 -bitexact");
    private static string Mp4 => Media("command-av.mp4", "-f lavfi -i testsrc2=s=160x120:r=25:d=6 -f lavfi -i sine=440:r=44100:d=6 -c:v mpeg4 -g 25 -bf 2 -b:v 300k -c:a aac -b:a 64k -threads 1 -bitexact");

    public ContainerCommandTests() => Directory.CreateDirectory(In);
    public void Dispose() => Directory.Delete(_root, true);

    private string Arg(string a) => a switch { "AV" => Av, "MP4" => Mp4, "WEBM" => CliTests.Input("VP9"), _ => a.StartsWith("fate:") ? Fate(a[5..]) : a.Replace("@/", Out + "/").Replace("%/", In + "/") };

    private string Run(Func<string[], int> tool, string[] args)
    {
        if (Directory.Exists(Out)) Directory.Delete(Out, true);
        Directory.CreateDirectory(Out);
        var r = new StringBuilder($"exit code {tool(args)}\n");
        foreach (string f in Directory.GetFiles(Out, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            r.Append($"{Path.GetRelativePath(Out, f)} {new FileInfo(f).Length} {Convert.ToHexString(MD5.HashData(File.ReadAllBytes(f)))}\n");
        return r.ToString();
    }

    /// <summary>One command line per line. The reference runs with -v quiet.</summary>
    private void Compare(string lines)
    {
        var errors = new StringBuilder();
        foreach (string line in lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] a = [.. line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Arg)];
            a = [.. a[..^1], "-bitexact", "-y", a[^1]];
            string c = Run(static a => ExecAny(Path.Combine(RefDir, "ffmpeg"), ["-v", "quiet", "-nostdin", .. a]).Code, a), port = Run(static a => Tool.Program.Main(a), a);
            if (c != port) errors.Append($"{line}\n C: {c}port: {port}");
        }
        Assert.True(errors.Length == 0, errors.ToString());
    }

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(In, name), text.ReplaceLineEndings("\n"));
    private string Read(string name) => File.ReadAllText(Path.Combine(In, name));
    private void Make(string args) => FFmpeg([.. args.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Arg)]);

    /// <summary>Limits, names and expressions as values of the options of formats.</summary>
    [Fact]
    public void OptionValues() => Compare("""
        -i MP4 -c copy -cluster_size_limit -2 @/a.mkv
        -i MP4 -c copy -timestamp_scale 1000000001 @/a.mkv
        -i MP4 -c copy -default_mode foo @/a.mkv
        -i MP4 -c copy -default_mode 3 @/a.mkv
        -i MP4 -c copy -cluster_time_limit 2*300 @/a.mkv
        -i MP4 -c copy -cluster_time_limit max @/a.mkv
        -i MP4 -c copy -write_crc32 2 @/a.mkv
        -i MP4 -c copy -write_crc32 TRUE @/a.mkv
        -i MP4 -c copy -write_crc32 off @/a.mkv
        -i MP4 -c copy -max_delay -2 @/a.mkv
        -i WEBM -c copy -dash 1 -dash_track_number 0 @/a.webm
        -probesize 10 -i AV -c copy -f framecrc @/a
        -max_packet_size 100 -i AV -c copy -f framecrc @/a
        -max_packet_size 1000 -i AV -c copy -f framecrc @/a
        -scan_all_pmts 5 -i AV -c copy -f framecrc @/a
        -analyzeduration -5 -i AV -c copy -f framecrc @/a
        """);

    [Fact]
    public void HlsPlaylists()
    {
        Write("key.bin", "0123456789abcdef");
        Write("short.bin", "01234");
        Write("keyinfo", $"key.bin\n{In}/key.bin\n");
        Make("-i AV -c copy -hls_time 2 -hls_list_size 0 -hls_key_info_file %/keyinfo -hls_enc_iv 0 %/enc.m3u8");
        string enc = string.Join('\n', Read("enc.m3u8").Split('\n').Select(static l => l.StartsWith("#EXT-X-KEY") ? "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"" : l));
        Write("enc.m3u8", enc);
        Write("nokey.m3u8", enc.Replace("key.bin", "nokey.bin"));
        Write("short.m3u8", enc.Replace("key.bin", "short.bin"));
        Write("ctr.m3u8", enc.Replace("AES-128", "SAMPLE-AES-CTR"));
        byte[] d = File.ReadAllBytes(Path.Combine(In, "enc0.ts"));
        File.WriteAllBytes(Path.Combine(In, "cut0.ts"), d[..30001]);
        File.WriteAllBytes(Path.Combine(In, "cut1.ts"), d[..7]);
        Write("cut.m3u8", enc.Replace("enc0", "cut0").Replace("enc1", "cut1"));
        Make("-i AV -c copy -bsf:a aac_adtstoasc -hls_time 2 -hls_list_size 0 -hls_segment_type fmp4 %/f.m3u8");
        Write("noinit.m3u8", Read("f.m3u8").Replace("init.mp4", "noinit.mp4"));
        Write("hole.m3u8", Read("f.m3u8").Replace("f1.m4s", "none.m4s"));
        Write("empty.m3u8", "");
        Write("only.m3u8", "#EXTM3U\n");
        Write("end.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-ENDLIST\n");
        Write("sub.m3u8", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:3,\ns0.vtt\n#EXTINF:3,\ns1.vtt\n#EXT-X-ENDLIST\n");
        Write("s0.vtt", "WEBVTT\nX-TIMESTAMP-MAP=MPEGTS:126000,LOCAL:00:00:00.000\n\n00:00.000 --> 00:01.000\n\n00:01.000 --> 00:02.000\nhi\n");
        Write("s1.vtt", "WEBVTT\n\n00:03.000 --> 00:04.000\nyo\n");
        Write("master.m3u8", """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="x",LANGUAGE="en",DEFAULT=YES,URI="f.m3u8"
            #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="s",NAME="y",LANGUAGE="de",FORCED=YES,URI="sub.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=100000,CODECS="mp4v",AUDIO="a",SUBTITLES="s"
            enc.m3u8

            """);
        Compare(string.Join('\n', "enc nokey short ctr cut f noinit hole empty only end sub master".Split(' ').Select(static n => $"-allowed_extensions ALL -i %/{n}.m3u8 -map 0 -c copy -f framecrc @/a")));
    }

    [Fact]
    public void HlsMuxer() => Compare("""
        -i AV -c copy -f hls -hls_segment_type 1 @/x.m3u8
        -i MP4 -c copy -hls_time 1 -hls_fmp4_init_resend 1 -hls_segment_type fmp4 @/x.m3u8
        -i MP4 -c copy -hls_time 1 -hls_list_size 2 -hls_flags delete_segments+omit_endlist -hls_delete_threshold 2 @/x.m3u8
        -i MP4 -c copy -hls_segment_options foo=1 @/x.m3u8
        -i MP4 -c copy -hls_segment_options mpegts_flags=+resend_headers @/x.m3u8
        -i MP4 -c copy -hls_segment_filename @/no/x%d.ts @/x.m3u8
        -i MP4 -c copy -ignore_io_errors 1 -hls_segment_filename @/no/x%d.ts @/x.m3u8
        -i MP4 -c copy -program st=0 -program st=1 @/x.m3u8
        -i MP4 -c copy -hls_time 1 -hls_enc 1 -hls_enc_key 0123 @/x.m3u8
        """);

    [Fact]
    public void SegmentsAndTee() => Compare("""
        -i MP4 -c copy -f segment -segment_time -1 @/s%d.ts
        -i MP4 -c copy -f segment -segment_list /no/such/list.csv @/s%d.ts
        -i MP4 -c copy -f segment -segment_format_options foo=1 @/s%d.ts
        -i MP4 -c copy -f segment -program st=0 -program st=1 @/s%d.ts
        -i MP4 -map 0 -c copy -f tee [f=foo]@/a.ts|@/b.ts
        -i MP4 -map 0 -c copy -f tee [f=foo:onfail=ignore]@/a.ts|@/b.ts
        -i MP4 -map 0 -c copy -f tee [foo=1]@/a.ts|@/b.ts
        -i MP4 -map 0 -c copy -f tee /dev/full|@/b.ts
        -i MP4 -map 0 -c copy -program st=0 -program st=1 -f tee @/a.ts|[select=v]@/b.ts
        -i MP4 -map 0 -c copy -f fifo -fifo_format mpegts -format_opts foo=1 @/a.ts
        -i MP4 -map 0 -c copy -f dash -lhls 1 @/x.mpd
        -i MP4 -map 0 -c copy -f dash -window_size -1 @/x.mpd
        -i WEBM -map 0 -c copy -f webm_chunk -header @/h.hdr @/x.chk
        """);

    /// <summary>The filters of a tee output run after the corrections of ffmpeg, so that the muxer itself gets the wrong timestamps.</summary>
    [Fact]
    public void Timestamps() => Compare("""
        -i MP4 -map 0 -c copy -f tee [bsfs/v=setts=dts=5-N]@/a.ts|[f=framecrc]@/b
        -i MP4 -map 0 -c copy -f tee [bsfs/v=setts=dts=5-N:onfail=ignore]@/a.ts|[f=framecrc]@/b
        -i MP4 -map 0 -c copy -f tee [f=mp4:bsfs/v=setts=pts=DTS-5]@/a
        -i MP4 -map 0 -c copy -f tee [f=framecrc:bsfs/v=setts=dts=NOPTS]@/a
        -i MP4 -map 0 -c copy -f tee [f=matroska:bsfs/v=setts=ts=NOPTS]@/a
        -i MP4 -map 0 -c copy -f tee [f=flv:bsfs/v=setts=dts=PREV_OUTDTS]@/a
        -i MP4 -map 0:v -c copy -f tee [f=m4v:bsfs/v=setts=dts=5-N]@/a
        -i MP4 -map 0:v -c copy -bsf:v setts=dts=5-N -f m4v @/a
        -i MP4 -map 0 -c copy -bsf:v setts=pts=NOPTS:dts=NOPTS -f framecrc @/a
        -i MP4 -map 0 -c copy -max_interleave_delta 100000 -bsf:a setts=ts=TS+200000 -f framecrc @/a
        -i MP4 -map 0 -c copy -f tee [bsfs/v=setts=dts=mod(DTS,5120)]@/a.ts|[f=framecrc]@/b
        """);

    /// <summary>Streams beyond the limit are dropped, programs that are not wanted are skipped.</summary>
    [Fact]
    public void ProgramsAndStreamLimit()
    {
        Make("-i AV -map 0:v -map 0:a -map 0:a -c copy -program st=0:st=1 -program program_num=9:st=2 -f mpegts %/p.ts");
        Make("-i AV -map 0:v -map 0:a -map 0:a -c:v copy -c:a:0 mp2 -c:a:1 ac3 -f vob %/a.vob");
        Compare(string.Join('\n', Enumerable.Range(0, 3).SelectMany(static n => (string[])[$"-max_streams {n} -i AV -map 0 -c copy -f framecrc @/a", $"-max_streams {n} -i %/p.ts -map 0 -c copy -f framecrc @/a",
            $"-max_streams {n} -i %/a.vob -map 0 -c copy -f framecrc @/a"])));
        Compare("""
            -i %/p.ts -map 0:2 -c copy -f framecrc @/a
            -i %/p.ts -map 0:0 -c copy -f framecrc @/a
            -ss 3 -i %/a.vob -map 0 -c copy -f framecrc @/a
            -skip_changes 1 -i %/p.ts -c copy -f framecrc @/a
            """);
    }

    [Fact]
    public void Ogg()
    {
        WriteOggDirac(Fate("dirac/vts.profile-main.drc"), Path.Combine(In, "dirac.ogg"));
        Compare("""
            -i %/dirac.ogg -map 0 -c copy -f framecrc @/a
            -i %/dirac.ogg -vframes 3 -f framecrc @/a
            -ss 0.5 -i %/dirac.ogg -c copy -f framecrc @/a
            -f lavfi -i sine=d=3 -c:a flac -f segment -segment_time 1 @/%d.ogg
            -f lavfi -i sine=d=3 -c:a flac -start_preroll 00:00:01 @/a.ogg
            -f lavfi -i sine=d=3 -c:a flac -start_preroll -1us @/a.ogg
            -f lavfi -i sine=d=3 -c:a flac -start_preroll -2us @/a.ogg
            -f lavfi -i sine=d=3 -c:a flac -start_preroll x @/a.ogg
            """);
    }

    /// <summary>The Dirac mapping: one page for the sequence header, then a packet per picture. No muxer writes it.</summary>
    private static void WriteOggDirac(string input, string output)
    {
        byte[] d = File.ReadAllBytes(input);
        using var o = new MemoryStream();
        uint seq = 0;
        void Page(ReadOnlySpan<byte> packet, long granule, byte flags)
        {
            for (bool last = false; !last; flags = 1)
            {
                int n = Math.Min(packet.Length, 255 * 255), laces = Math.Min(n / 255 + 1, 255);
                last = laces <= n / 255 ? packet.Length == n && n % 255 != 0 : true;
                var p = new byte[27 + laces + n];
                "OggS"u8.CopyTo(p);
                p[5] = flags;
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(p.AsSpan(6), last ? granule : -1);
                p[14] = 77;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(18), seq++);
                p[26] = (byte)laces;
                for (int i = 0; i < laces; i++) p[27 + i] = (byte)Math.Min(255, n - 255 * i);
                packet[..n].CopyTo(p.AsSpan(27 + laces));
                packet = packet[n..];
                uint crc = 0;
                foreach (byte b in p)
                {
                    crc ^= (uint)b << 24;
                    for (int k = 0; k < 8; k++) crc = crc << 1 ^ (crc >> 31) * 0x04c11db7;
                }
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(22), crc);
                o.Write(p);
            }
        }
        int units = 0, start = 0;
        for (long pos = 0, n = 0; pos + 13 <= d.Length && units < 40; units++)
        {
            int size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)pos + 5)), code = d[pos + 4];
            if (size == 0) break;
            pos += size;
            if (units == 0) Page(d.AsSpan(0, size), 0, 2);
            else if ((code & 8) != 0)
            {
                long distance = (code & 3) == 0 ? 0 : n;
                Page(d.AsSpan(start, (int)pos - start), 2 * n << 31 | 4 << 9 | distance >> 8 << 22 | distance & 255, 0);
                n++;
            }
            if (units == 0 || (code & 8) != 0) start = (int)pos;
        }
        File.WriteAllBytes(output, o.ToArray());
    }

    [Fact]
    public void AviFlvWav()
    {
        Make("-f lavfi -i testsrc2=s=160x120:r=10:d=6 -f lavfi -i sine=d=6 -vf select='not(between(n,20,39))*not(between(n,48,56))' -fps_mode passthrough -c:v mpeg4 -g 10 -bf 0 -c:a mp2 -bitexact %/gap.avi");
        Compare("""
            -ss 2.5 -i %/gap.avi -c copy -f framecrc @/a
            -ss 5.3 -i %/gap.avi -c copy -f framecrc @/a
            -i %/gap.avi -an -t 0.1 -c copy -bsf:v setts=duration=70000 @/a.avi
            -i MP4 -c copy -strict -1 -flvflags 6 @/a.flv
            -i MP4 -c copy -strict -1 -flvflags +add_keyframe_index-add_keyframe_index @/a.flv
            -i MP4 -c copy -strict -1 -flvflags no_metadata @/a.flv
            -i MP4 -c copy -strict -1 -flvflags xx @/a.flv
            -f lavfi -i sine=d=1 -ar 32000 -c:a pcm_s16le @/a.flv
            -f lavfi -i sine=d=1 -c:a alac @/a.flv
            -f lavfi -i sine=d=1 -c:a alac @/a.wav
            -f lavfi -i sine=d=1 -c:a alac @/a.w64
            -f lavfi -i sine=d=1 -c:a pcm_s24le -write_peak 1 @/a.wav
            -f lavfi -i sine=d=1 -write_peak only -rf64 always @/a.wav
            -itsoffset 3 -f lavfi -i sine=d=1 -c:a adpcm_ms @/a.w64
            -f lavfi -i sine=d=1 -write_bext 1 -metadata time_reference=-5 -metadata umid=0x0123456789abcdefGG @/a.wav
            -f lavfi -i sine=d=1 -write_bext 1 -metadata time_reference=77x -metadata umid=0x1212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212121212 @/a.wav
            -f lavfi -i sine=d=1 -f mpegts -metadata service_name=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa @/a.ts
            """);
    }

    [Fact]
    public void WebmDashManifest()
    {
        Make("-i WEBM -c copy -f webm -live 1 -bitexact %/live.webm");
        File.WriteAllText(Path.Combine(In, "bad.webm"), "no webm file");
        Compare("""
            -f webm_dash_manifest -i WEBM -c copy -f webm_dash_manifest -adaptation_sets id=0,streams=0 @/a.xml
            -f webm_dash_manifest -bandwidth 5 -i WEBM -c copy -f webm_dash_manifest -adaptation_sets id=0,streams=0 @/a.xml
            -f webm_dash_manifest -i %/live.webm -c copy -f webm_dash_manifest -adaptation_sets id=0,streams=0 @/a.xml
            -f webm_dash_manifest -live 1 -i %/live.webm -c copy -f webm_dash_manifest -live 1 -adaptation_sets id=0,streams=0 @/a.xml
            -f webm_dash_manifest -i fate:vp8/RRSF49-short.webm -c copy -f webm_dash_manifest -adaptation_sets id=0,streams=0 @/a.xml
            -f webm_dash_manifest -i %/bad.webm -c copy -f webm_dash_manifest -adaptation_sets id=0,streams=0 @/a.xml
            """);
    }

    [Fact]
    public void ConcatScripts()
    {
        Write("missing.txt", $"ffconcat version 1.0\nfile '{Mp4}'\nfile 'none.mp4'\n");
        Write("chapter.txt", $"ffconcat version 1.0\nfile '{Mp4}'\nchapter 1 2 1\nfile '{Mp4}'\n");
        Compare("""
            -safe 0 -f concat -i %/missing.txt -map 0 -c copy -f framecrc @/a
            -safe 0 -f concat -i %/chapter.txt -map 0 -c copy -f framecrc @/a
            """);
    }
}
