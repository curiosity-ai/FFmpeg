using static SharpFF.Tests.FilterTests;

namespace SharpFF.Tests;

/// <summary>
/// Filter graphs compared with the reference. Lines starting with "odd " use the 101x57 yuv444p input, "flt " and "gfl " a picture with float samples, "p " is a complete lavfi graph whose frames, flags and metadata
/// are compared as ffprobe text ("P " puts the usual test source in front), and "! " means that both programs must refuse the graph.
/// "s " compares the file that the graph writes to "@";
/// "0 " compares with the scalar code of the reference, for filters that scale without accurate_rnd inside;
/// "~ " is for float filters whose output the SIMD code of the reference changes too: samples may differ by 1, at most 1 of 5000 of them;
/// "~20 " allows 2 % of them, for convolve and fftfilt: they cut results that are nearly integers, and the SIMD code of the reference changes 1 % of the samples against its own scalar code.
/// </summary>
internal static class VideoGraph
{
    private const string Source = "testsrc2=s=160x120:r=10:d=1.2,format=yuv420p,";

    /// <summary>One picture in gbrpf32le and grayf32le ("flt " and "gfl ").</summary>
    private static string Float => Reference.Media("filter_float.pfm", "-f lavfi -i testsrc2=s=83x46:d=0.04,format=gbrp,scale=flags=accurate_rnd+bitexact -frames:v 1 -pix_fmt gbrpf32le");
    private static string GrayFloat => Reference.Media("filter_gfloat.pfm", "-f lavfi -i testsrc2=s=83x46:d=0.04,format=gbrp,scale=flags=accurate_rnd+bitexact -frames:v 1 -pix_fmt grayf32le");

    /// <summary>Pictures that filters load themselves.</summary>
    internal static string Picture(string name) => Reference.Media(name, name switch
    {
        "filter_object.pgm" => "-f lavfi -i testsrc2=s=160x120:d=0.04,format=yuv420p,extractplanes=y,crop=26:18:44:50 -frames:v 1",
        "filter_cover.jpg" => "-f lavfi -i mandelbrot=s=26x18:r=1,format=yuvj420p -frames:v 1 -bitexact",
        "filter_logo.pgm" => "-f lavfi -i color=black:s=160x120,format=gray,drawbox=20:10:31:17:white:fill,drawbox=100:80:20:20:white:3 -frames:v 1",
        _ => "-f lavfi -i color=black:s=160x120,format=rgb24,drawbox=20:10:31:17:red:fill,drawbox=100:80:20:20:white:3 -frames:v 1",
    });

    /// <summary>Filters that make new frames lose the time base of the demuxer.</summary>
    private static string Encode(string l) => (l[0] == '-' ? l : "-vf " + l) + " -enc_time_base filter";

    internal static void Check(string l)
    {
        if (t_seeds is not null) return;
        l = l.Replace('¶', '\n');
        if (l.Contains('{')) l = l.Replace("{object}", Picture("filter_object.pgm")).Replace("{cover}", Picture("filter_cover.jpg")).Replace("{logo}", Picture("filter_logo.pgm")).Replace("{rgblogo}", Picture("filter_logo.png"));
        bool fails = l.StartsWith("! ");
        if (fails) l = l[2..];
        void Compare()
        {
            if (l[0] is 'P' or 'p' && l[1] == ' ') ProbeCompare.Same("-bitexact", "-f", "lavfi", "-i", (l[0] == 'P' ? Source : "") + l[2..], "-show_entries", "frame=pts,duration,width,height,pix_fmt,sample_aspect_ratio,interlaced_frame,top_field_first,key_frame,pict_type,color_range,color_space,color_primaries,color_transfer,chroma_location,alpha_mode:frame_tags:stream=width,height,pix_fmt,r_frame_rate,time_base,color_range,color_space,chroma_location,alpha_mode", "-of", "compact");
            else if (l.StartsWith("~ ")) Near(l[2..], 0.2);
            else if (l.StartsWith("~20 ")) Near(l[4..], 20);
            else if (l.StartsWith("s ")) Stats(l[2..]);
            else if (l.StartsWith("0 ")) Reference.AssertSame(l.StartsWith("0 odd ") ? Odd : Video, "-sws_flags +accurate_rnd+bitexact " + Encode(l[(l.StartsWith("0 odd ") ? 6 : 2)..]) + " -f framecrc", "-cpuflags 0");
            else if (l.StartsWith("odd ")) Same(Odd, Encode(l[4..]));
            else if (l.StartsWith("flt ")) Same(Float, Encode(l[4..]));
            else if (l.StartsWith("gfl ")) Same(GrayFloat, Encode(l[4..]));
            else Same(Video, Encode(l));
        }
        if (!fails) { Compare(); return; }
        string exe = Path.Combine(Reference.RefDir, "ffmpeg"), graph = l.StartsWith("odd ") ? l[4..] : l;
        string[] a = l[0] is 'P' or 'p' && l[1] == ' ' ? ["-f", "lavfi", "-i", (l[0] == 'P' ? Source : "") + l[2..]] : ["-i", l.StartsWith("odd ") ? Odd : Video, .. (graph[0] == '-' ? graph : "-vf " + graph).Split(' ')];
        Assert.NotEqual(0, Reference.ExecAny(exe, ["-v", "quiet", "-nostdin", .. a, "-f", "null", "-"]).Code);
        int code;
        try { code = Transcode.Transcoder.Run(Transcode.ToolOptions.Parse([.. a, "-f", "null", "-"])); }
        catch (Util.SharpFFException) { return; }
        Assert.True(code != 0, "the port accepts the graph");
    }

    private static void Stats(string l)
    {
        string[] files = [Path.GetTempFileName(), Path.GetTempFileName()];
        try
        {
            string args = "-sws_flags +accurate_rnd+bitexact " + Encode(l) + " -f framecrc";
            byte[] a = Reference.Ref(Video, args.Replace("@", files[0])), b = Reference.Net(Video, args.Replace("@", files[1]));
            Assert.Equal(a, b);
            Assert.Equal(File.ReadAllText(files[0]), File.ReadAllText(files[1]));
        }
        finally { foreach (string f in files) File.Delete(f); }
    }

    private static void Near(string l, double perMille)
    {
        string args = "-sws_flags +accurate_rnd+bitexact " + Encode(l) + " -f rawvideo";
        byte[] a = Reference.Ref(Video, args), b = Reference.Net(Video, args);
        Assert.Equal(a.Length, b.Length);
        int size = l.Contains("10le") || l.Contains("16le") ? 2 : 1, changed = 0;
        for (int i = 0; i < a.Length; i += size)
        {
            int d = size == 1 ? a[i] - b[i] : BitConverter.ToUInt16(a, i) - BitConverter.ToUInt16(b, i);
            if (d == 0) continue;
            changed++;
            Assert.InRange(d, -1, 1);
        }
        Assert.InRange(changed, 0, (int)(a.Length / size * perMille / 1000));
    }

    /// <summary>While set, <see cref="Run"/> only collects its graphs.</summary>
    [ThreadStatic] private static List<string>? t_seeds;

    /// <summary>All graphs of the tests without parameters of these classes.</summary>
    internal static List<string> Seeds(params Type[] classes)
    {
        var seeds = t_seeds = [];
        try
        {
            foreach (var c in classes)
            {
                object tests = Activator.CreateInstance(c)!;
                foreach (var m in c.GetMethods())
                    if (m.GetParameters().Length == 0 && m.GetCustomAttributes(typeof(FactAttribute), false).Length > 0) m.Invoke(tests, null);
            }
        }
        finally { t_seeds = null; }
        return seeds;
    }

    internal static void Run(string lines)
    {
        if (t_seeds is { } seeds) seeds.Add(lines);
        else FilterTests.Run(lines, Check);
    }
}
