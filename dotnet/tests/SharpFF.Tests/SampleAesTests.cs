using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>HLS playlists with METHOD=SAMPLE-AES: the segments are encrypted here, because the reference cannot write them.</summary>
public sealed class SampleAesTests : IDisposable
{
    private static readonly byte[] s_key = Convert.FromHexString("76a6c65c5ea762046bd749a2e632ccbb"), s_iv = Convert.FromHexString("00112233445566778899aabbccddeeff");
    private static string Ts => Media("cli-x264.ts", "-f lavfi -i testsrc2=s=176x144:r=25:d=1.5 -f lavfi -i sine=440:r=44100:d=1.5 -c:v libx264 -preset fast -g 12 -c:a aac", systemFFmpeg: true);
    private readonly string _dir = Directory.CreateTempSubdirectory("sample-aes").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string At(string name) => Path.Combine(_dir, name);

    private static void Encrypt(byte[] d, IEnumerable<int> blocks)
    {
        using var aes = Aes.Create();
        aes.Key = s_key;
        var iv = s_iv;
        foreach (int at in blocks) (iv = aes.EncryptCbc(d.AsSpan(at, 16), iv, PaddingMode.None)).CopyTo(d, at);
    }

    /// <summary>An Annex B stream: one block of ten in every slice.</summary>
    private static byte[] EncryptH264(byte[] d)
    {
        var r = new MemoryStream();
        var starts = new List<int>();
        for (int i = 0; i + 2 < d.Length; i++) if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) starts.Add(i + 3);
        for (int k = 0; k < starts.Count; k++)
        {
            int end = k + 1 < starts.Count ? starts[k + 1] - 3 : d.Length;
            while (end > starts[k] && d[end - 1] == 0) end--;
            byte[] nal = d[starts[k]..end];
            if ((nal[0] & 31) is 1 or 5 && nal.Length > 48)
            {
                nal = Unescape(nal);
                Encrypt(nal, Blocks(nal.Length));
                nal = Escape(nal);
            }
            r.Write([0, 0, 0, 1]);
            r.Write(nal);
        }
        return r.ToArray();

        static IEnumerable<int> Blocks(int n) { for (int i = 32; n - i > 16; i += 160) yield return i; }
    }

    private static byte[] Unescape(byte[] d)
    {
        var r = new List<byte>();
        for (int i = 0, zeros = 0; i < d.Length; i++)
        {
            if (zeros >= 2 && d[i] == 3) { zeros = 0; continue; }
            zeros = d[i] == 0 ? zeros + 1 : 0;
            r.Add(d[i]);
        }
        return [.. r];
    }

    private static byte[] Escape(byte[] d)
    {
        var r = new List<byte>();
        int zeros = 0;
        foreach (byte b in d)
        {
            if (zeros >= 2 && b <= 3) { r.Add(3); zeros = 0; }
            zeros = b == 0 ? zeros + 1 : 0;
            r.Add(b);
        }
        return [.. r];
    }

    private static byte[] EncryptAudio(byte[] d, int header, Func<byte[], int, int> length)
    {
        for (int at = 0, n; at < d.Length; at += n)
        {
            n = length(d, at);
            var f = d[at..(at + n)];
            if (n - header > 31) Encrypt(f, Enumerable.Range(0, (n - header - 16) / 16).Select(i => header + 16 + 16 * i));
            f.CopyTo(d, at);
        }
        return d;
    }

    private static int AdtsLength(byte[] d, int at) => (d[at + 3] & 3) << 11 | d[at + 4] << 3 | d[at + 5] >> 5;

    private void Playlist(string name, string segment, string extra = "")
    {
        File.WriteAllBytes(At("key.bin"), s_key);
        File.WriteAllText(At(name), $"#EXTM3U\n#EXT-X-VERSION:5\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"key.bin\",IV=0x{Convert.ToHexString(s_iv)}\n{extra}#EXTINF:2,\n{segment}\n#EXT-X-ENDLIST\n");
    }

    /// <summary>An ID3 tag with the timestamp and the audio setup information.</summary>
    private static byte[] Tag(string codec, ReadOnlySpan<byte> setup)
    {
        var frames = new MemoryStream();
        void Private(string owner, byte[] data)
        {
            var body = (byte[])[.. Encoding.ASCII.GetBytes(owner), 0, .. data];
            frames.Write([.. "PRIV"u8, 0, 0, 0, (byte)body.Length, 0, 0, .. body]);
        }
        var ts = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(ts, 900000);
        Private("com.apple.streaming.transportStreamTimestamp", ts);
        Private("com.apple.streaming.audioDescription", [.. Encoding.ASCII.GetBytes(codec), 0, 0, 1, (byte)setup.Length, .. setup]);
        int n = (int)frames.Length;
        return [.. "ID3"u8, 4, 0, 0, 0, 0, (byte)(n >> 7), (byte)(n & 127), .. frames.ToArray()];
    }

    private void Same(string playlist, string args = "-map 0 -c copy -f framecrc")
    {
        AssertSame(At(playlist), args, "-allowed_extensions ALL -allowed_segment_extensions ALL -extension_picky 0");
    }

    [Fact]
    public void TransportStream()
    {
        Reference.FFmpeg("-i", Ts, "-map", "0:v", "-c", "copy", "-f", "h264", At("v.h264"));
        Reference.FFmpeg("-i", Ts, "-map", "0:a", "-c", "copy", "-f", "adts", At("a.aac"));
        File.WriteAllBytes(At("ev.h264"), EncryptH264(File.ReadAllBytes(At("v.h264"))));
        File.WriteAllBytes(At("ea.aac"), EncryptAudio(File.ReadAllBytes(At("a.aac")), 7, AdtsLength));
        Reference.FFmpeg("-r", "25", "-i", At("ev.h264"), "-i", At("ea.aac"), "-map", "0", "-map", "1", "-c", "copy", "-bsf:v", "setts=ts=N/25/TB", "-f", "mpegts", At("s0.ts"));
        Playlist("ts.m3u8", "s0.ts");
        Same("ts.m3u8");
        Same("ts.m3u8", "-map 0:v -f framemd5");
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("ac3")]
    [InlineData("eac3")]
    public void PackedAudio(string codec)
    {
        string raw = At("a." + codec);
        Reference.FFmpeg("-f", "lavfi", "-i", "sine=440:r=48000:d=1.5", "-ac", "2", "-c:a", codec, "-b:a", "128k", raw);
        byte[] d = File.ReadAllBytes(raw);
        int frame = 0;
        if (codec != "aac") while (++frame < d.Length && !(d[frame] == 0x0b && d[frame + 1] == 0x77 && d.Length % frame == 0)) { }
        byte[] setup = codec switch { "aac" => [0x11, 0x90], "ac3" => d[..10], _ => [0x04, 0x00, 0x20, 0x04, 0x00] };
        d = codec == "aac" ? EncryptAudio(d, 7, AdtsLength) : EncryptAudio(d, 0, (_, _) => frame);
        File.WriteAllBytes(At("s0." + codec), [.. Tag(codec switch { "aac" => "zaac", "ac3" => "zac3", _ => "zec3" }, setup), .. d]);
        Playlist("a.m3u8", "s0." + codec);
        Reference.FFmpeg("-i", Ts, "-map", "0:v", "-c", "copy", "-f", "mpegts", At("v.ts"));
        File.WriteAllText(At("v.m3u8"), "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\nv.ts\n#EXT-X-ENDLIST\n");
        File.WriteAllText(At("master.m3u8"), "#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",NAME=\"x\",DEFAULT=YES,URI=\"a.m3u8\"\n#EXT-X-STREAM-INF:BANDWIDTH=300000,AUDIO=\"a\"\nv.m3u8\n");
        Same("master.m3u8");
        Same("master.m3u8", "-map 0:a -c copy -f framecrc");
    }

    [Fact]
    public void FragmentedMp4()
    {
        Reference.FFmpeg("-i", Ts, "-map", "0:v", "-c", "copy", "-encryption_scheme", "cenc-aes-cbc", "-encryption_key", Convert.ToHexString(s_key), "-encryption_kid", "a7e61c373e219033c21091fa607bf3b8",
            "-encryption_iv", Convert.ToHexString(s_iv), "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", At("s.mp4"));
        byte[] d = File.ReadAllBytes(At("s.mp4"));
        int moof = d.AsSpan().IndexOf("moof"u8) - 4;
        File.WriteAllBytes(At("init.mp4"), d[..moof]);
        File.WriteAllBytes(At("s0.m4s"), d[moof..]);
        Playlist("m.m3u8", "s0.m4s", "#EXT-X-MAP:URI=\"init.mp4\"\n");
        Same("m.m3u8");
        Same("m.m3u8", "-map 0 -f framemd5");
    }
}
