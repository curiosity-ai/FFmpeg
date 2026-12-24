using System.Buffers.Binary;
using System.Text;

namespace FFmpeg.Tests;

/// <summary>
/// RealVideo 1 to 6. The reference cannot write RealVideo 1 to 3 to Matroska, so the RealMedia samples are remuxed as RealVideo 4 and the
/// codec id is patched; the codec private data gets the 26 byte header that the Matroska demuxers skip.
/// </summary>
public class RealVideoTests
{
    private static readonly Lock s_lock = new();

    private static string Matroska(string input, int version)
    {
        string name = Path.GetFileNameWithoutExtension(input), plain = Reference.Media($"real-{name}-plain.mkv", $"-c:v rv40 -i {input} -map 0:v:0 -c copy");
        string path = Path.Combine(Path.GetDirectoryName(plain)!, $"real-{name}-rv{version}.mkv");
        lock (s_lock)
        {
            if (File.Exists(path)) return path;
            var o = new MemoryStream();
            Copy(File.ReadAllBytes(plain), o, version);
            File.WriteAllBytes(path + ".tmp", o.ToArray());
            File.Move(path + ".tmp", path, true);
            return path;
        }
    }

    private static void Copy(ReadOnlySpan<byte> s, MemoryStream o, int version)
    {
        Span<byte> v = stackalloc byte[8];
        while (s.Length > 0)
        {
            int n = System.Numerics.BitOperations.LeadingZeroCount((uint)s[0]) - 23, k = System.Numerics.BitOperations.LeadingZeroCount((uint)s[n]) - 23;
            long size = s[n] & (1 << 8 - k) - 1;
            for (int i = 1; i < k; i++) size = size << 8 | s[n + i];
            string id = Convert.ToHexString(s[..n]);
            var data = s.Slice(n + k, (int)Math.Min(size, s.Length - n - k));
            byte[] body = data.ToArray();
            if (id is "18538067" or "1654AE6B" or "AE")
            {
                var m = new MemoryStream();
                Copy(data, m, version);
                body = m.ToArray();
            }
            else if (id == "63A2") body = [.. new byte[26], .. body];
            else if (id == "86") body = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(body).Replace("RV40", $"RV{version}"));
            if (id is not ("114D9B74" or "1C53BB6B" or "BF" or "EC"))
            {
                BinaryPrimitives.WriteInt64BigEndian(v, (1L << 56) + body.Length);
                o.Write(s[..n]);
                o.Write(v);
                o.Write(body);
            }
            s = s[(n + k + data.Length)..];
        }
    }

    [Theory]
    [InlineData("real/G2_with_SVT_320_240.rm", 20)]
    [InlineData("real/rv20-fragment.rm", 20)]
    [InlineData("real/rv30.rm", 30)]
    [InlineData("real/spygames-2MB.rmvb", 40)]
    public void Samples(string name, int version)
    {
        string f = Matroska(Reference.Fate(name), version);
        Reference.AssertSame(f);
        Reference.AssertSame(f, "-c copy -f framecrc");
        if (!name.Contains("fragment")) VideoFuzz.Run(f, 5);
    }

    [Theory]
    [InlineData("real/rv30.rm", 30, 1, 2, 3, 4, 5, 6)]
    [InlineData("real/spygames-2MB.rmvb", 40, 1, 2, 3)]
    public void Concealed(string name, int version, params int[] seeds) => VideoFuzz.Concealed(Matroska(Reference.Fate(name), version), seeds);

    /// <summary>
    /// Values outside the normal range, where the assembly of C differs from its scalar code: weights from damaged timestamps (seeds 1 and
    /// 19) and coefficients (27 and 29). The filter keeps all pictures, so that C always decodes into new, cleared buffers: some of these
    /// streams show what was in the buffer before.
    /// </summary>
    [Fact]
    public void ConcealedOutOfRange() =>
        VideoFuzz.Concealed(Reference.Media("real-spygames-2MB-plain.mkv", $"-c:v rv40 -i {Reference.Fate("real/spygames-2MB.rmvb")} -map 0:v:0 -c copy"),
            "-map 0:v:0 -vf reverse -f framecrc", [1, 19, 27, 29]);

    [Theory]
    [InlineData("rv60/test512x512.rmhd")]
    [InlineData("rv60/test72x72.rmhd")]
    public void RealMediaHd(string name)
    {
        string f = Reference.Media($"real-{Path.GetFileNameWithoutExtension(name)}.mkv", $"-i {Reference.Fate(name)} -map 0:v -c copy");
        Reference.AssertSame(f);
        VideoFuzz.Run(f, 8);
    }

    [Theory]
    [InlineData(10, "352x288", "-q:v 3")]
    [InlineData(10, "176x144", "-q:v 20 -mbd rd")]
    [InlineData(20, "352x288", "-q:v 3 -mbd rd")]
    [InlineData(20, "704x576", "-q:v 12")]
    public void Encoded(int version, string size, string options)
    {
        string rm = Reference.Media($"real-enc{version}-{size}.rm", $"-f lavfi -i testsrc2=s={size}:d=2,noise=alls=8 -c:v rv{version} {options}"), f = Matroska(rm, version);
        Reference.AssertSame(f);
        VideoFuzz.Run(f, 4);
    }
}
