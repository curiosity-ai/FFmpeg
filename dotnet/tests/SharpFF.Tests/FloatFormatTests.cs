using System.Buffers.Binary;
using System.Text;
using SharpFF.SwScale;
using SharpFF.Util;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>Float, half float, Bayer and XYZ pictures in the scaler, and filters that work on float samples.</summary>
public class FloatFormatTests
{
    private const string Flags = "bicubic+accurate_rnd+bitexact";
    private const int W = 136, H = 74; // a multiple of 8: C leaves padding bits and half pixel pairs of some outputs undefined
    private static readonly string s_dir = Directory.CreateDirectory(Path.Combine(DotnetDir, "artifacts/test-media")).FullName;

    /// <summary>"ffmpeg -pix_fmts" marks the formats sws_isSupportedInput and sws_isSupportedOutput accept.</summary>
    [Fact]
    public void FormatsAreThoseOfTheReference()
    {
        var bad = new List<string>();
        int seen = 0;
        foreach (string line in Encoding.ASCII.GetString(Reference.FFmpeg("-pix_fmts")).Split('\n'))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 4 || p[0].Length != 5 || p[1] == "=") continue;
            seen++;
            var f = PixelFormats.FromName(p[1]);
            if (Scaler.IsSupportedInput(f) != (p[0][0] == 'I') || Scaler.IsSupportedOutput(f) != (p[0][1] == 'O')) bad.Add(line);
        }
        Assert.True(seen > 250 && bad.Count == 0, $"{seen} formats, different: {string.Join('\n', bad)}");
    }

    /// <summary>A raw picture: half floats around 0..1 or any bits, float samples with special values, or noise for the other formats.</summary>
    private static string Raw(string format)
    {
        var f = PixelFormats.FromName(format);
        var d = PixelFormats.Get(f);
        var r = new Random(3);
        var b = new byte[PixelFormats.GetBufferSize(f, W, H)];
        bool be = d.Has(PixFmtFlags.BigEndian);
        if (format.Contains("f32"))
        {
            float[] special = [float.NaN, -float.NaN, float.PositiveInfinity, float.NegativeInfinity, -1, 2, 1e10f, -1e10f, 1e-40f, 1.5f / 65535, 2.5f / 65535, 1, -0f];
            for (int i = 0; i < b.Length; i += 4)
            {
                float v = r.Next(5) == 0 ? special[r.Next(special.Length)] : (float)(r.NextDouble() * 1.2 - 0.1);
                if (be) BinaryPrimitives.WriteSingleBigEndian(b.AsSpan(i), v); else BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(i), v);
            }
        }
        else if (format.Contains("f16"))
        {
            for (int i = 0; i < b.Length; i += 2)
            {
                ushort v = r.Next(5) == 0 ? (ushort)r.Next(65536) : BitConverter.HalfToUInt16Bits((Half)(r.NextDouble() * 1.2 - 0.1));
                if (be) BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(i), v); else BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i), v);
            }
        }
        else r.NextBytes(b);
        string path = Path.Combine(s_dir, $"float_{format}_{Environment.ProcessId}.raw");
        File.WriteAllBytes(path, b);
        return path;
    }

    private static void FromRaw(string format, Action<string, string> compare)
    {
        string path = Raw(format);
        try { compare(path, $"-f rawvideo -pixel_format {format} -video_size {W}x{H}"); }
        finally { File.Delete(path); }
    }

    private static string Names(Func<string, bool> pick) => string.Join('\n', Enum.GetValues<PixelFormat>().Distinct()
        .Where(static f => f != PixelFormat.None && Scaler.IsSupportedInput(f)).Select(PixelFormats.GetName).Where(pick));

    [Fact]
    public void SpecialInputs() => FilterTests.Run(Names(static n => n.Contains("f32") || n.Contains("f16") || n.Contains("bayer") || n.Contains("xyz12")), static format =>
        FromRaw(format, static (path, inArgs) =>
        {
            string[] outs = ["yuv420p", "yuv444p10le", "rgb24", "bgra", "gray", "gray16be", "nv12", "gbrp12le", "yuva444p", "rgb48le", "gbrpf32le", "gbrapf32be", "rgbf32le", "rgbaf32be", "grayf32le", "yaf32be", "xyz12le"];
            foreach (string size in (string[])["iw:ih", "104:53"])
                foreach (string o in outs)
                    AssertSame(path, $"-vf scale={size}:flags={Flags},format={o} -f framecrc", inArgs);
        }));

    [Fact]
    public void FloatAndXyzOutputs() => FilterTests.Run("""
        yuv420p
        yuv422p10le
        yuva420p
        nv12
        rgb24
        bgra
        gbrp10le
        gbrap16le
        rgba64le
        gray
        ya8
        pal8
        gbrpf32le
        yuyv422
        rgb565le
        """, static s =>
    {
        string[] outs = ["gbrpf32le", "gbrpf32be", "gbrapf32le", "rgbf32le", "rgbf32be", "rgbaf32le", "grayf32le", "grayf32be", "yaf32le", "xyz12le", "xyz12be"];
        foreach (string flags in (string[])[Flags, "bilinear+full_chroma_int+accurate_rnd+bitexact", "lanczos+accurate_rnd+bitexact"])
        {
            var g = new StringBuilder($"sws_flags={Flags};testsrc2=s=101x58:d=0.04:alpha=180,format={s},split={2 * outs.Length}");
            for (int i = 0; i < 2 * outs.Length; i++) g.Append($"[s{i}]");
            for (int i = 0; i < 2 * outs.Length; i++) g.Append($";[s{i}]scale={(i % 2 == 0 ? "iw:ih" : "67:90")}:flags={flags},format={outs[i / 2]}[out{i}]");
            AssertSame(g.ToString(), "-map 0 -f framecrc", "-f lavfi");
        }
    });

    /// <summary>Large factors need a second scaler in C, which gets other flags.</summary>
    [Fact]
    public void ExtremeDownscale() => FilterTests.Run("yuv420p\nyuv444p\nrgb24\ngbrp10le\nrgbf32le", static s =>
    {
        foreach (string d in (string[])["yuv420p", "rgb24", "gbrp", "rgb48le", "gbrpf32le"])
            AssertSame($"sws_flags={Flags};testsrc2=s=1280x720:d=0.04,format={s},scale=8:4:flags={Flags},format={d}", "-f framecrc", "-f lavfi");
    });

    internal const string FilterList = """
        exposure=.5
        exposure=-.5:.02,format=yuv420p
        format=yuv422p10le,exposure=1,format=yuv420p10le
        format=gbrpf32le,tonemap=hable,format=yuv420p
        format=gbrapf32le,tonemap=reinhard,format=rgb24
        format=nv12,exposure=.5,tonemap=mobius,format=yuv444p10le
        format=gbrpf32le,setparams=color_trc=smpte2084,tonemap=hable:peak=5
        format=gbrpf32le,gblur=2
        format=gbrapf32le,gblur=5:steps=3:sigmaV=1
        format=grayf32le,exposure=2,gblur=1.5:planes=1
        format=gbrpf32le,lut3d=file=CUBE
        format=gbrapf32le,exposure=1,lut3d=file=CUBE:interp=trilinear
        format=gbrpf32le,lut3d=file=CUBE:interp=nearest
        format=gbrpf32le,lut3d=file=CUBE:interp=pyramid
        format=gbrpf32le,lut3d=file=CUBE:interp=prism
        haldclutsrc=4:d=0.3,format=gbrpf32le[h];[in]format=gbrpf32le[a];[a][h]haldclut[out]
        format=gbrpf32le,tblend=all_expr='A*B+T*0.1-X/W*.2+N'
        format=grayf32le,tblend=all_expr='if(gt(A,B),A,B/2)'
        format=grayf32le,negate
        format=gbrpf32le,colorchannelmixer=.5:.3:.1:0:.2:.6:.1:0:.1:.1:.9
        format=gbrpf32le,crop=60:40:3:3,transpose=2,hflip
        format=yaf32le,vflip
        format=xyz12le,hflip,format=yuv420p
        format=xyz12le,ciescope
        format=xyz12le,ciescope=gamma=2.43:cie=luv
        """;

    [Fact]
    public void Filters()
    {
        string cube = Path.Combine(s_dir, $"float_{Environment.ProcessId}.cube");
        var t = new StringBuilder("LUT_3D_SIZE 5\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\n");
        for (int i = 0; i < 125; i++) t.Append(FormattableString.Invariant($"{Math.Sqrt(i % 5 / 4.0):F6} {Math.Pow(i / 5 % 5 / 4.0, 1.7):F6} {(i / 25 / 4.0 * 0.8 + i % 5 * 0.05):F6}\n"));
        File.WriteAllText(cube, t.ToString());
        try { FilterTests.Run(FilterList.Replace("CUBE", cube), static l => Graph(l)); }
        finally { File.Delete(cube); }
    }

    /// <summary>The flags stand in the graph, so that converters that are inserted automatically have them too.</summary>
    private static void Graph(string line) => AssertSame(FilterTests.Video, $"-vf sws_flags={Flags};{(line.Contains("[in]") ? line : $"[in]{line}[out]")} -enc_time_base filter -f framecrc");

    [Fact]
    public void FloatBlendModes() => FilterTests.Run("normal\naddition\nand\naverage\nburn\ndarken\ndifference\ngrainextract\ndivide\ndodge\nexclusion\nhardlight\nlighten\nmultiply\nnegation\nor\noverlay\nphoenix\npinlight\nreflect\nscreen\nsoftlight\nsubtract\nvividlight\nxor\nhardmix\nlinearlight\nglow\ngrainmerge\nmultiply128\nheat\nfreeze\nextremity\nsoftdifference\ngeometric\nharmonic\nbleach\nstain\ninterpolate\nhardoverlay", static m =>
    {
        Graph($"format=gbrpf32le,exposure=.8,tblend=all_mode={m}:all_opacity=.7");
        Graph($"[in]format=gbrapf32le,exposure=.5:-.1,split[a][b];[b]hflip,negate[c];[a][c]blend=all_mode={m}[out]");
    });

    [Theory]
    [InlineData("yuv420p", "gbrpf32le"), InlineData("gbrpf32le", "yuv420p"), InlineData("rgbaf16le", "rgbf32le"), InlineData("xyz12le", "yuv420p"), InlineData("bayer_bggr8", "yuv420p10le")]
    public void NoAllocationPerFrame(string source, string destination)
    {
        var (sf, df) = (PixelFormats.FromName(source), PixelFormats.FromName(destination));
        using var s = new Scaler(320, 180, sf, 200, 100, df);
        using var src = new Frame();
        using var dst = new Frame();
        src.AllocVideo(sf, 320, 180);
        for (int i = 0; i < 5; i++) s.Scale(src, dst);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++) s.Scale(src, dst);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 5000);
    }
}
