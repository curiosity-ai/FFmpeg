using SharpFF.SwScale;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>
/// Bit-exactness of the scaler against the reference with +accurate_rnd+bitexact. One lavfi graph converts one picture into many
/// formats and sizes; every result is an output stream.
/// </summary>
public class SwScaleTests
{
    private static readonly string[] s_common = ["yuv420p", "yuv444p10le", "rgb24", "bgra", "gray16le", "nv12", "gbrp12le", "yuva422p", "rgb565le", "p010le", "yuyv422", "rgba64le", "gray"];

    private static IEnumerable<PixelFormat> Formats(Func<PixelFormat, bool> supported) =>
        Enum.GetValues<PixelFormat>().Distinct().Where(f => f != PixelFormat.None && supported(f));

    /// <summary>Converts the test picture from each source to each destination, unscaled and scaled.</summary>
    private static void Compare(IReadOnlyList<string> sources, IReadOnlyList<string> destinations, string size = "168x82", string flags = "bicubic", string[]? sizes = null)
    {
        sizes ??= ["iw:ih", "97:53", "200:120"];
        var g = new System.Text.StringBuilder($"sws_flags={flags}+accurate_rnd+bitexact;testsrc2=s={size}:d=0.04:alpha=180,format=yuva444p,split={sources.Count}");
        for (int s = 0; s < sources.Count; s++) g.Append($"[s{s}]");
        int n = 0;
        for (int s = 0; s < sources.Count; s++)
        {
            g.Append($";[s{s}]format={sources[s]},split={destinations.Count * sizes.Length}");
            for (int i = 0; i < destinations.Count * sizes.Length; i++) g.Append($"[t{n + i}]");
            foreach (var d in destinations)
                foreach (var z in sizes.Select(z => NeedsAlignedWidth(d) ? z.Replace("97:", "104:") : z)) g.Append($";[t{n}]scale={z}:flags={flags}+accurate_rnd+bitexact,format={d}[out{n++}]");
        }
        AssertSame(g.ToString(), "-map 0 -f framecrc", "-f lavfi");
    }

    /// <summary>
    /// The reference copies only half of each row between these (planarRgbToplanarRgbWrapper uses the width as byte count), the rest is undefined.
    /// </summary>
    private static bool Undefined(string s, string d) =>
        s != d && s.StartsWith("gbr") && d.StartsWith("gbr") && s.EndsWith("le") && d.EndsWith("le") && s.StartsWith("gbra") != d.StartsWith("gbra") && s.Replace("gbrap", "gbrp") == d.Replace("gbrap", "gbrp");

    /// <summary>Unless the width is a multiple of 8, C leaves half of the last pixel pair (or the padding bits) of these undefined.</summary>
    private static bool NeedsAlignedWidth(string f) => f is "monow" or "monob" or "yuyv422" or "uyvy422" or "yvyu422" || f.StartsWith("y21");

    [Fact]
    public void EveryInputFormat() => FilterTests.Run(string.Join('\n', Formats(Scaler.IsSupportedInput).Where(Scaler.IsSupportedOutput).Select(PixelFormats.GetName)),
        static f => Compare([f], [.. s_common.Where(d => !Undefined(f, d))]));

    [Fact]
    public void EveryOutputFormat() => FilterTests.Run(string.Join('\n', Formats(Scaler.IsSupportedOutput).Where(Scaler.IsSupportedInput).Select(PixelFormats.GetName)),
        static f => Compare([.. s_common.Where(s => !Undefined(s, f))], [f]));

    [Fact]
    public void Algorithms() => FilterTests.Run("bicubic\nbilinear\narea\nneighbor\nlanczos\nspline\ngauss\nsinc\nbicublin\nexperimental", static a =>
        Compare(["yuv420p", "yuv422p10le", "rgb24", "gbrp16le"], ["yuv420p", "rgb24", "yuv444p12le"], "320x180", a, ["640:360", "160:90", "101:57", "320:97", "77:180", "33:333"]));

    /// <summary>Not 32-aligned: there the reference switches to generated MMX code with a different result.</summary>
    [Fact]
    public void FastBilinear() => Compare(["yuv420p", "rgb24"], ["yuv420p", "rgb24"], "320x180", "fast_bilinear", ["330:360", "160:90", "101:57"]);

    /// <summary>
    /// yuv2rgb.c without accurate_rnd, for the formats that have no SIMD version. One thread: the C dither of rgb444 depends on the slice height.
    /// </summary>
    [Fact]
    public void UnscaledYuvToRgbDefaultFlags() => FilterTests.Run("160x58\n101x58\n102x58\n103x58\n14x58", static size =>
    {
        int n = 0;
        var outs = new System.Text.StringBuilder();
        foreach (var s in (string[])["yuv420p", "yuv422p", "yuva420p"])
            foreach (var d in "argb abgr rgb8 bgr8 rgb4 bgr4 rgb4_byte bgr4_byte bgr565le rgb565be rgb555be bgr555le rgb444le bgr444le rgb444be rgb48le bgr48be x2rgb10le gbrap monob".Split(' '))
            {
                if (d == "monob" && size[2] == '3' | size[2] == '1') continue; // undefined padding bits
                outs.Append(n > 0 ? ";" : "").Append($"testsrc2=s=128x96:d=0.08:alpha=180,scale={size}:flags=accurate_rnd+bitexact,format={s},scale=flags=bicubic,format={d}[out{n++}]");
            }
        AssertSame(outs.ToString(), "-map 0 -f framecrc", "-filter_threads 1 -f lavfi");
    });

    [Fact]
    public void FlagsAndOptions() => FilterTests.Run("""
        flags=bicubic+full_chroma_int
        flags=bicubic+full_chroma_inp
        flags=bilinear+full_chroma_int+full_chroma_inp
        param0=0:param1=0.75
        flags=lanczos:param0=5
        flags=gauss:param0=1.5
        sws_dither=none
        sws_dither=bayer
        sws_dither=ed
        sws_dither=a_dither
        sws_dither=x_dither
        in_range=full:out_range=limited
        in_range=limited:out_range=full
        out_range=full
        in_color_matrix=bt709:out_color_matrix=bt601
        in_color_matrix=bt2020
        out_color_matrix=smpte240m
        in_chroma_loc=topleft:out_chroma_loc=left
        in_chroma_loc=center
        out_chroma_loc=bottom
        """, static o =>
    {
        int n = 0;
        var outs = new System.Text.StringBuilder();
        foreach (var s in (string[])["yuv420p", "rgb24", "yuv422p10le"])
            foreach (var d in (string[])["yuv420p", "rgb24", "rgb565le", "yuv444p", "rgb8", "nv12"])
                foreach (var z in (string[])["iw:ih", "90:70"])
                {
                    string opts = o.StartsWith("flags") ? o.Replace("flags=", "flags=accurate_rnd+bitexact+") : o + ":flags=bicubic+accurate_rnd+bitexact";
                    if (n > 0) outs.Append(';');
                    outs.Append($"testsrc2=s=128x96:d=0.04,format={s},scale={z}:{opts},format={d}[out{n++}]");
                }
        AssertSame("sws_flags=+accurate_rnd+bitexact;" + outs, "-map 0 -f framecrc", "-f lavfi");
    });

    [Theory]
    [InlineData("1x1"), InlineData("2x2"), InlineData("3x5"), InlineData("7x2"), InlineData("17x9"), InlineData("33x3"), InlineData("63x31")]
    public void SmallSizes(string size) => Compare(["yuv444p", "rgb24", "gray"], ["yuv444p", "bgra", "gray", "rgb48le"], size, sizes: ["iw:ih", "5:7", "40:24", "1:1"]);

    /// <summary>Pixels of 12, 15, 16 and 30 bits, unscaled and scaled, at widths that are no multiple of the vectors.</summary>
    [Theory]
    [InlineData("34x20"), InlineData("70x34"), InlineData("6x4")]
    public void LowAndHighDepthRgb(string size)
    {
        Compare(["rgb555le", "rgb555be", "bgr555le", "rgb565le", "bgr565be", "rgb444le", "rgb24", "argb"], ["rgb24", "bgr24", "bgra", "argb", "rgb555le", "bgr555be", "rgb565be", "bgr565le"], size, sizes: ["iw:ih"]);
        Compare(["rgb555le", "rgb555be", "bgr565be", "bgr444le", "gray", "p010le", "p016be", "nv24"], ["yuv420p", "rgb24", "bgra"], size);
        Compare(["yuv420p", "yuv422p10le", "p010le"], ["x2rgb10le", "x2bgr10le", "argb", "abgr"], size);
        Compare(["yuv420p", "yuv422p10le"], ["x2rgb10le", "x2bgr10le"], size, "bicubic+full_chroma_int");
    }

    [Fact]
    public void NoAllocationPerFrame()
    {
        using var s = new Scaler(320, 180, PixelFormat.Yuv420p, 200, 100, PixelFormat.Rgb24);
        using var src = new Frame();
        using var dst = new Frame();
        src.AllocVideo(PixelFormat.Yuv420p, 320, 180);
        for (int i = 0; i < 5; i++) s.Scale(src, dst);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++) s.Scale(src, dst);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 5000);
    }
}
