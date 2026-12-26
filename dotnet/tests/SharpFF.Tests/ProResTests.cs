using System.Security.Cryptography;
using SharpFF.Codec;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

public class ProResTests
{
    private const string Source = "-f lavfi -i testsrc2=s=334x230:r=25:d=0.3,noise=alls=20:allf=t,";
    private const string Alpha = "format=yuva444p10,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='if(gt(mod(X+N*4\\,90)\\,50)\\,1023\\,if(gt(Y\\,120)\\,X*3\\,0))'";

    [Theory]
    [InlineData("proxy", "format=yuv422p10 -c:v prores_ks -profile:v proxy")]
    [InlineData("hq", "format=yuv422p10 -c:v prores_ks -profile:v hq -mbs_per_slice 4")]
    [InlineData("tff", "format=yuv422p10,setfield=tff -c:v prores_ks -flags +ildct")]
    [InlineData("bff", "format=yuv422p10,setfield=bff -c:v prores_ks -flags +ildct -mbs_per_slice 2")]
    [InlineData("4444", "format=yuv444p10 -c:v prores_ks -mbs_per_slice 1")]
    [InlineData("a16", Alpha + " -c:v prores_ks -profile:v 4444")]
    [InlineData("a8xq", Alpha + " -c:v prores_ks -profile:v 4444xq -alpha_bits 8")]
    public void Generated(string name, string args) => AssertSame(Media($"prores-{name}.mov", Source + args), "-map 0:v:0 -f framemd5");

    [Theory]
    [InlineData("Sequence_1-Apple_ProRes_422_Proxy.mov")]
    [InlineData("Sequence_1-Apple_ProRes_with_Alpha.mov")]
    [InlineData("prores4444_with_transparency.mov")]
    [InlineData("gray.mov")]
    [InlineData("color-tags-fallback.mov")]
    public void Fate(string path) => AssertSame(Reference.Fate("prores/" + path), "-map 0:v:0 -f framemd5");

    [Theory]
    [InlineData("yuv422p10", "")]
    [InlineData("yuv422p10", "-profile:v 0")]
    [InlineData("yuv422p10", "-profile:v 1 -flags +ildct")]
    [InlineData("yuv422p10", "-profile:v 3")]
    [InlineData("yuv444p10", "-profile:v 4 -flags +ildct")]
    [InlineData("yuv444p10", "-profile:v 5")]
    public void Encode(string format, string options)
    {
        string input = Media($"prores-src-{format}.y4m", Source + $"format={format} -strict -1");
        AssertSame(input, $"-c:v prores {options} -f framecrc");
        AssertSame(input, $"-c:v prores_ks {options} -f framecrc");
    }

    [Theory]
    [InlineData("-q:v 6")]
    [InlineData("-bits_per_mb 300 -mbs_per_slice 4 -quant_mat default")]
    [InlineData("-bits_per_mb 1100 -quant_mat lt -vendor abcd")]
    public void EncodeKsOptions(string options) =>
        AssertSame(Media("prores-src-yuv422p10.y4m", Source + "format=yuv422p10 -strict -1"), $"-c:v prores_ks {options} -f framecrc");

    [Theory]
    [InlineData("prores", "")]
    [InlineData("prores", "flags=+ildct")]
    [InlineData("prores_ks", "")]
    [InlineData("prores_ks", "alpha_bits=8 flags=+ildct")]
    public void EncodeAlpha(string encoder, string options)
    {
        const int w = 334, h = 230;
        string raw = Media("prores-src-a.yuv", Source + Alpha + " -f rawvideo");
        string[] opts = options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        byte[] expected = Reference.FFmpeg(["-bitexact", "-f", "rawvideo", "-pix_fmt", "yuva444p10le", "-s", $"{w}x{h}", "-i", raw, "-map", "0:v", "-c:v", encoder,
            .. opts.SelectMany(static o => new[] { "-" + o.Split('=')[0], o.Split('=')[1] }), "-f", "data", "-"]);

        var par = new CodecParameters { CodecType = MediaType.Video, PixelFormat = PixelFormat.Yuva444p10le, Width = w, Height = h };
        var co = new CodecOptions();
        foreach (var o in opts) co[o.Split('=')[0]] = o.Split('=')[1];
        using var enc = CodecRegistry.FindEncoder(encoder)!.Create(par, new Rational(1, 25), co);
        using var frame = new Frame();
        using var pkt = new Packet();
        var actual = new MemoryStream();
        var data = File.ReadAllBytes(raw).AsSpan();
        for (; data.Length > 0;)
        {
            frame.AllocVideo(PixelFormat.Yuva444p10le, w, h);
            (frame.ColorPrimaries, frame.ColorTransfer, frame.ColorSpace) = (2, 2, 2);
            for (int p = 0; p < 4; p++)
                for (int y = 0; y < h; y++, data = data[(w * 2)..]) data[..(w * 2)].CopyTo(frame.Row(p, y, w * 2));
            enc.Send(frame);
            while (enc.TryReceive(pkt)) actual.Write(pkt.Data);
        }
        Assert.Equal(expected.Length, actual.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expected)), Convert.ToHexString(SHA256.HashData(actual.ToArray())));
    }

    [Theory]
    [InlineData("a16", Alpha + " -c:v prores_ks -profile:v 4444")]
    [InlineData("bff", "format=yuv422p10,setfield=bff -c:v prores_ks -flags +ildct -mbs_per_slice 2")]
    public void Corrupt(string name, string args) => VideoFuzz.Run(Media($"prores-{name}.mov", Source + args), 12);
}
