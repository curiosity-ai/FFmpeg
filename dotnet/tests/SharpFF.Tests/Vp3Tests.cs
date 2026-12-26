namespace SharpFF.Tests;

public class Vp3Tests
{
    private const string Hash = "-map 0:v:0 -f framemd5";

    private static string Theora(string name, string size, string options) => Reference.Media($"vpx-theora-{name}.mkv",
        $"-f lavfi -i testsrc2=s={size}:r=25:d=1.2,noise=alls=10:allf=t -c:v libtheora {options}", systemFFmpeg: true);

    /// <summary>Ogg samples are remuxed to Matroska.</summary>
    private static string Ogg(string rel) => Reference.Media("vpx-" + Path.GetFileNameWithoutExtension(rel) + ".mkv", $"-i {Reference.Fate(rel)} -map 0:v:0 -c copy");

    [Fact]
    public void Samples()
    {
        Reference.AssertSame(Reference.Fate("vp3/vp31.avi"), Hash);
        Reference.AssertSame(Reference.Fate("vp3/coeff_level64.mkv"), Hash);
        Reference.AssertSame(Ogg("vp3/offset_test.ogv"), Hash);
        Reference.AssertSame(Ogg("ogg/empty_theora_packets.ogv"), Hash);
    }

    [Fact]
    public void Generated()
    {
        Reference.AssertSame(Theora("odd", "351x287", "-b:v 300k"), Hash);
        Reference.AssertSame(Theora("422", "200x123", "-pix_fmt yuv422p -q:v 5"), Hash);
        Reference.AssertSame(Theora("444", "131x77", "-pix_fmt yuv444p -q:v 7"), Hash);
        Reference.AssertSame(Theora("q10", "176x144", "-q:v 10"), Hash);
        Reference.AssertSame(Theora("q0", "320x180", "-q:v 0 -g 8"), Hash);
        Reference.AssertSame(Theora("small", "20x18", "-q:v 4"), Hash);
    }

    [Fact]
    public void FuzzVp3()
    {
        Fuzz.Run(Theora("odd", "351x287", "-b:v 300k"), 90);
        Fuzz.Run(Theora("422", "200x123", "-pix_fmt yuv422p -q:v 5"), 45);
        Fuzz.Run(Reference.Fate("vp3/vp31.avi"), 60, maxFrames: 60);
        Fuzz.Run(Reference.Fate("vp3/coeff_level64.mkv"), 30);
    }
}
