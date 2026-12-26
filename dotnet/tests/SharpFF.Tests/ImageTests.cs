using System.Buffers.Binary;
using System.IO.Compression;
using SharpFF.Codec;
using SharpFF.Format;
using SharpFF.Util;

namespace SharpFF.Tests;

/// <summary>Still image codecs, GIF, APNG, image2 and the pipe demuxers against the reference.</summary>
public class ImageTests
{
    private const string Lavfi = "-bitexact -f lavfi -i testsrc2=s=128x96:r=10";

    private static string Make(string name, string fmt, string options = "", int width = 93)
    {
        if (name.EndsWith(".pgmyuv")) width = 94;
        return Reference.Media($"img-{width}-{name}", $"{Lavfi} -frames:v 1 -vf scale={width}:68,format=yuva444p,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='X*2+Y',scale,format={fmt} {options}");
    }

    public static readonly (string File, string Format, string Options)[] Files =
    [
        .. from f in (string[])["rgb24", "rgba", "rgb48be", "rgba64be", "gray", "gray16be", "ya8", "ya16be", "monob", "pal8"]
           from i in (string[])["", "-flags ildct"]
           select ($"{f}{(i.Length > 0 ? "-i" : "")}.png", f, i),
        .. from p in (string[])["none", "sub", "up", "avg", "paeth", "mixed"] select ($"{p}.png", "rgb24", $"-pred {p}"),
        .. from f in (string[])["bgra", "bgr24", "rgb565le", "rgb555le", "rgb444le", "rgb8", "bgr8", "rgb4_byte", "bgr4_byte", "gray", "pal8", "monob"] select ($"{f}.bmp", f, ""),
        ("a.pbm", "monow", ""), ("a.pgm", "gray", ""), ("b.pgm", "gray16be", ""), ("a.ppm", "rgb24", ""), ("b.ppm", "rgb48be", ""),
        ("a.pfm", "gbrpf32le", ""), ("b.pfm", "gbrpf32be", ""), ("c.pfm", "grayf32le", ""), ("a.phm", "gbrpf32le", ""), ("c.phm", "grayf32le", ""),
        ("a.pgmyuv", "yuv420p", ""), ("b.pgmyuv", "yuv420p16be", ""),
        .. from f in (string[])["monob", "gray", "gray16be", "ya8", "ya16be", "rgb24", "rgba", "rgb48be", "rgba64be"] select ($"{f}.pam", f, ""),
        .. from f in (string[])["bgr24", "bgra", "rgb555le", "gray", "pal8"] from r in (int[])[0, 1] select ($"{f}{r}.tga", f, $"-c:v targa -rle {r}"),
        ("a.qoi", "rgb24", ""), ("b.qoi", "rgba", ""),
        .. from f in (string[])["monob", "monow", "pal8", "gray", "ya8", "gray16le", "rgb24", "rgba", "rgb48le", "rgba64le", "yuv444p", "yuv422p", "yuv411p", "yuv420p"]
           from c in (string[])["raw", "packbits", "lzw", "deflate"]
           select ($"{f}-{c}.tif", f, $"-compression_algo {c}"),
    ];

    [Theory, InlineData("png"), InlineData("bmp"), InlineData("p?m*"), InlineData("tga"), InlineData("qoi"), InlineData("tif")]
    public void Decode(string kind)
    {
        foreach (var (file, fmt, opt) in Files)
        {
            if (!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression("*." + kind, file)) continue;
            foreach (int w in (int[])[93, 7])
                if (w == 93 || !file.EndsWith(".pgmyuv") && !file.StartsWith("yuv")) Reference.AssertSame(Make(file, fmt, opt, w)); // the reference rejects odd strips
        }
    }

    [Fact]
    public void DecodeFate()
    {
        string[] files =
        [
            .. from f in (string[])["test1", "test4", "test4os2v2", "test8", "test8os2", "test16", "test16bf555", "test16bf565", "test24", "test32", "test32bf", "test32bfv4", "test32v5", "testcompress4", "testcompress8", "numbers"] select $"bmp/{f}.bmp",
            .. from f in (string[])["gray8", "gray16", "rgb24", "rgb48", "rgba", "rgba64", "ya8", "ya16", "int_rgb24"] select $"png1/lena-{f}.png",
            "png1/feed_4x_concat.png", "png1/55c99e750a5fd6_50314226.png",
            .. from f in (string[])["CBW8", "CCM8", "CTC16", "CTC24", "CTC32", "UBW8", "UCM8", "UTC16", "UTC24", "UTC32"] select $"targa-conformance/{f}.TGA",
            "targa/lena-top-to-bottom.tga",
            .. from f in (string[])["rgb_lossless", "rgb_lena_lossless", "rgba_lossless", "dual_transform"] select $"webp/{f}.webp",
            .. from c in (string[])["uncompressed", "lzw", "zip"] from f in (string[])["rgbf32le", "rgbaf32le"] select $"tiff/{c}_{f}.tif",
            .. from f in (string[])["G31D", "G31DS", "G4", "G4S"] select $"CCITT_fax/{f}.TIF",
        ];
        foreach (string f in files) Reference.AssertSame(Reference.Fate(f));
    }

    [Theory]
    [InlineData("apng/clock.png"), InlineData("apng/o_sample.png"), InlineData("apng/apng_out_of_order_frames.png"), InlineData("apng/015.png"), InlineData("apng/alogo.png")]
    [InlineData("gif/tc217.gif"), InlineData("gif/m4nb.gif"), InlineData("gif/banner2.gif"), InlineData("gif/Newtons_cradle_animation_book_2.gif"), InlineData("gif/deal.gif")]
    public void Animations(string f)
    {
        f = Reference.Fate(f);
        Reference.AssertSame(f);
        Reference.AssertSame(f, "-c copy -f framecrc");
        if (f.EndsWith(".gif")) Reference.AssertSame(f, "-c copy -f gif");
    }

    [Fact]
    public void AnimationOptions()
    {
        string gif = Reference.Fate("gif/m4nb.gif"), png = Reference.Fate("apng/clock.png");
        foreach (string o in (string[])["-trans_color 0", "-ignore_loop 0", "-default_delay 3"]) Reference.AssertSame(gif, "-frames:v 40 -f framemd5", o);
        foreach (string o in (string[])["-ignore_loop 0", "-max_fps 5"]) Reference.AssertSame(png, "-frames:v 100 -f framemd5", o);
    }

    [Fact]
    public void EncodeBitExact()
    {
        foreach (int w in (int[])[93, 1])
        {
            foreach (var (file, fmt, opt) in Files)
                if (file.EndsWith(".bmp")) Reference.AssertSame(Make(file, fmt, opt, w), "-c:v bmp -f framemd5");
            foreach (var (src, fmt, enc) in ((string, string, string)[])
                [("rgb24.png", "rgb24", "ppm"), ("rgb48be.png", "rgb48be", "ppm"), ("gray.png", "gray", "pgm"), ("gray16be.png", "gray16be", "pgm"), ("a.pbm", "monow", "pbm"),
                 ("a.pfm", "gbrpf32le", "pfm"), ("c.pfm", "grayf32le", "pfm"), ("a.pfm", "gbrpf32le", "phm"), ("c.pfm", "grayf32le", "phm"),
                 ("rgb24.png", "rgb24", "qoi"), ("rgba.png", "rgba", "qoi"), ("pal8.png", "pal8", "gif"), ("rgb8.bmp", "rgb8", "gif"), ("bgr4_byte.bmp", "bgr4_byte", "gif"),
                 ("bgr24.bmp", "bgr24", "targa"), ("bgra.bmp", "bgra", "targa -rle 0"), ("bgra.bmp", "bgra", "targa"), ("pal8.bmp", "pal8", "targa"), ("gray.png", "gray", "targa"),
                 .. from f in (string[])["monob", "gray", "gray16be", "ya8", "ya16be", "rgb24", "rgba", "rgb48be", "rgba64be"] select ($"{f}.png", f, "pam")])
                Reference.AssertSame(Make(src, fmt, "", w), $"-c:v {enc} -f framemd5");
        }
        Reference.AssertSame(Make("a.pgmyuv", "yuv420p"), "-c:v pgmyuv -f framemd5");
    }

    [Fact]
    public void GifMuxing()
    {
        string s = Reference.Media("gifsrc.gif", $"{Lavfi} -frames:v 20 -vf format=pal8 -c:v gif");
        string dir = Path.Combine(Path.GetDirectoryName(s)!, "gifseq");
        Directory.CreateDirectory(dir);
        string seq = Path.Combine(dir, "f%02d.bmp");
        if (!File.Exists(Path.Combine(dir, "f20.bmp"))) Reference.FFmpeg([.. $"{Lavfi} -frames:v 20 -vf format=pal8 -c:v bmp -y".Split(' '), seq]);
        foreach (string o in (string[])["", "-gifflags 0", "-gifflags transdiff", "-gifflags offsetting", "-loop -1 -final_delay 50"])
            Reference.AssertSame(seq, o + " -c:v gif -f gif");
        Reference.AssertSame(seq, "-f framemd5", "-framerate 30000/1001 -start_number 4");
        Reference.AssertSame(Path.Combine(dir, "f*.bmp"), "-c copy -f framecrc", "-pattern_type glob -framerate 7");
        Reference.AssertSame(seq, "-c:v bmp -f image2pipe");
    }

    [Fact]
    public void Pipes()
    {
        foreach (var (codec, fmt) in ((string, string)[])[("png", "rgb24"), ("ppm", "rgb24"), ("bmp", "bgr24"), ("qoi", "rgb24"), ("pgm", "gray"), ("pam", "rgb24"), ("gif", "pal8")])
        {
            string f = Reference.Media($"img.{codec}s", $"{Lavfi} -frames:v 6 -vf format={fmt} -c:v {codec} -f image2pipe");
            Reference.AssertSame(f, "-f framecrc", $"-f {codec}_pipe");
            Reference.AssertSame(f, "-c copy -f framecrc", $"-f {codec}_pipe");
        }
    }

    /// <summary>The zlib implementations differ, so the inflated (filtered) image and all other chunks are compared.</summary>
    [Fact]
    public void PngEncoder()
    {
        foreach (int w in (int[])[93, 1])
        {
            foreach (string f in (string[])["rgb24", "rgba", "rgb48be", "rgba64be", "gray", "gray16be", "ya8", "ya16be", "monob", "pal8"])
                foreach (string o in (string[])["", "-pred mixed", "-pred paeth -flags +ildct"]) Check(f, o);
            foreach (string p in (string[])["none", "sub", "up", "avg", "paeth"]) Check("rgb24", $"-pred {p}");
            void Check(string f, string o)
            {
                string src = Make(f + ".png", f, "", w), args = $"-c:v png {o} -f image2pipe";
                byte[] r = Reference.Ref(src, args), n = Reference.Net(src, args);
                Assert.Equal(Inflate(r), Inflate(n));
                Assert.Equal(RefDecode(r), RefDecode(n));
            }
        }
    }

    private static string RefDecode(byte[] png)
    {
        string tmp = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmp, png);
            return System.Text.Encoding.Latin1.GetString(Reference.FFmpeg("-bitexact", "-f", "png_pipe", "-i", tmp, "-bitexact", "-f", "framemd5", "-"));
        }
        finally { File.Delete(tmp); }
    }

    private static byte[] Inflate(byte[] png)
    {
        MemoryStream other = new(), idat = new();
        for (int i = 8; i < png.Length;)
        {
            int n = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(i));
            Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(i + 8 + n)), ~Crc.Crc32IeeeLe.Update(uint.MaxValue, png.AsSpan(i + 4, n + 4)));
            if (png.AsSpan(i + 4, 4).SequenceEqual("IDAT"u8)) idat.Write(png, i + 8, n);
            else if (png.AsSpan(i + 4, 4).SequenceEqual("iCCP"u8))
            {
                int name = png.AsSpan(i + 8, n).IndexOf((byte)0) + 2;
                using var icc = new ZLibStream(new MemoryStream(png, i + 8 + name, n - name), CompressionMode.Decompress);
                other.Write(png, i + 4, 4 + name);
                icc.CopyTo(other);
            }
            else other.Write(png, i, n + 12);
            i += n + 12;
        }
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        z.CopyTo(other);
        return other.ToArray();
    }

    /// <summary>Damaged input: only SharpFFException may escape, and decoding must terminate.</summary>
    [Fact]
    public void Corrupt()
    {
        string[] files =
        [
            Make("rgb24.png", "rgb24"), Make("rgba64be-i.png", "rgba64be", "-flags ildct"), Make("pal8-i.png", "pal8", "-flags ildct"), Make("a.pgmyuv", "yuv420p"), Make("a.phm", "gbrpf32le"), Make("ya8.pam", "ya8"),
            Make("a.qoi", "rgb24"), Make("bgra1.tga", "bgra", "-c:v targa -rle 1"), Make("pal81.tga", "pal8", "-c:v targa -rle 1"),
            Reference.Fate("bmp/testcompress4.bmp"), Reference.Fate("bmp/testcompress8.bmp"), Reference.Fate("bmp/test16bf565.bmp"), Reference.Fate("bmp/test4os2v2.bmp"),
            Make("pal8-lzw.tif", "pal8", "-compression_algo lzw"), Make("rgb24-packbits.tif", "rgb24", "-compression_algo packbits"), Make("yuv420p-deflate.tif", "yuv420p", "-compression_algo deflate"),
            Reference.Fate("CCITT_fax/G31DS.TIF"), Reference.Fate("CCITT_fax/G4.TIF"), Reference.Fate("webp/rgb_lena_lossless.webp"), Reference.Fate("webp/dual_transform.webp"),
            Reference.Fate("gif/m4nb.gif"), Reference.Fate("gif/banner2.gif"), Reference.Fate("apng/015.png"), Reference.Fate("apng/clock.png"),
        ];
        foreach (string f in files) Fuzz.Run(f, 60);
    }
}
