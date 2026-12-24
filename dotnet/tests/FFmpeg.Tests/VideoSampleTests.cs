using static FFmpeg.Tests.FilterTests;

namespace FFmpeg.Tests;

/// <summary>Video filters with real files: side data of decoders, captions, and the files that filters read.</summary>
public class VideoSampleTests
{
    /// <summary>Options before the input, a FATE sample, options after it.</summary>
    private static void Compare(string lines) => FilterTests.Run(lines, static l =>
    {
        var p = l.Split('|');
        Reference.AssertSame(Reference.Fate(p[1].Trim()), "-an -sws_flags +accurate_rnd+bitexact " + p[2].Trim() + " -f framecrc", p[0].Trim());
    });

    /// <summary>Quantisers and motion vectors of MPEG-1/2 frame and field pictures and of H.264 with all kinds of partitions.</summary>
    [Fact]
    public void DecoderSideData() => Compare("""
        -flags2 +export_mvs | mpeg2/t.mpg | -vf codecview=mv=pf+bf+bb -frames:v 12
        -export_side_data mvs+venc_params | mpeg2/matrixbench_mpeg2.lq1.mpg | -vf codecview=mv_type=fp+bp:qp=1 -frames:v 8
        -export_side_data venc_params | mpeg2/matrixbench_mpeg2.lq1.mpg | -vf codecview=block=1 -frames:v 4
        -export_side_data mvs | mpeg1/full_pel.m1v | -vf codecview=mv=pf+bf+bb:frame_type=pf -frames:v 6
        -export_side_data mvs+venc_params | h264-conformance/CAMA3_Sand_E.264 | -vf codecview=mv=pf+bf+bb:qp=1 -frames:v 10
        -export_side_data mvs | h264-conformance/CAFI1_SVA_C.264 | -vf codecview=mv=pf+bf+bb -frames:v 10
        -export_side_data mvs | h264-conformance/BA1_FT_C.264 | -vf codecview=mv_type=fp -frames:v 10
        -export_side_data mvs | h264-conformance/CAMA1_Sony_C.jsv | -vf mestimate,cropdetect=mode=mvedges,metadata=print:file=/dev/null -frames:v 6
        -export_side_data venc_params | mpeg2/t.mpg | -vf pp7 -frames:v 4
        -export_side_data venc_params | mpeg2/t.mpg | -vf spp=2 -frames:v 4
        -export_side_data venc_params | mpeg2/t.mpg | -vf fspp=4 -frames:v 4
        -export_side_data venc_params | mpeg2/t.mpg | -vf uspp=1 -frames:v 2
        -export_side_data venc_params | mpeg2/t.mpg | -vf spp=2:use_bframe_qp=1 -frames:v 8
        -export_side_data venc_params | mpeg2/t.mpg | -vf qp=2*qp+1,codecview=qp=1,spp=1 -frames:v 4
        -export_side_data venc_params | h264-conformance/CABAST3_Sony_E.jsv | -vf spp=2 -frames:v 6
        -export_side_data venc_params | h264-conformance/CABAST3_Sony_E.jsv | -vf pp7,qp=qp+x,codecview=qp=1 -frames:v 6
        -export_side_data venc_params | h264-conformance/CAFI1_SVA_C.264 | -vf fspp=4:-2 -frames:v 4
        """);

    /// <summary>The encoder writes the captions of the side data into the stream.</summary>
    [Fact]
    public void Captions() => Compare("""
        | sub/Closedcaption_rollup.m2v | -vf scale=64:48,ccrepack -c:v mpeg2video -qscale 5 -frames:v 100
        | sub/Closedcaption_rollup.m2v | -vf scale=64:48,fps=24000/1001,ccrepack -c:v mpeg2video -qscale 5 -frames:v 100
        | sub/Closedcaption_rollup.m2v | -vf scale=64:48,fps=60,ccrepack -c:v mpeg2video -qscale 5 -frames:v 100
        | sub/Closedcaption_rollup.m2v | -vf scale=64:48,fps=25,ccrepack -c:v mpeg2video -qscale 5 -frames:v 100
        | sub/scte20.ts | -vf scale=64:48,ccrepack -c:v mpeg2video -qscale 5 -frames:v 60
        """);

    private static void Text(string content, params string[] graphs)
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, content);
            foreach (var g in graphs) VideoGraph.Check(g.Replace("@", file));
        }
        finally { File.Delete(file); }
    }

    private static void Named(string name, string content, params string[] graphs)
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + name);
        try
        {
            File.WriteAllText(file, content);
            foreach (var g in graphs) VideoGraph.Check(g.Replace("@", file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void FieldHints()
    {
        Text("0,0 =\n# comment\n0,1 +\n1,2 -\n; other\n3,3\n4,5 = t\n5,4 = b\n6,6 - t\n7,6 +\n8,8\n8,9\n10,10\n11,10\n", "fieldhint=@", "odd fieldhint=hint=@:mode=absolute", "format=yuv420p10le,fieldhint=@");
        Text("0,0 =\n1,0 +\n-1,1 -\n0,0\n", "fieldhint=@:mode=pattern", "odd fieldhint=@:mode=pattern");
        Text("0,0\n1,0 +\n-1,0\n", "! fieldhint=@:mode=relative");
        Text("0,0\nx\n", "! fieldhint=@");
        Text("0,0\n5,0\n", "! fieldhint=@", "! fieldhint=@:mode=relative");
    }

    [Fact]
    public void Lut1dFiles()
    {
        string cube = "TITLE \"small\"\n# comment\nLUT_1D_SIZE 5\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1.0 1.0 0.8\n\n0 0.1 0\n0.3 0.2 0.15\n0.45 0.55 0.5\n0.8 0.7 0.9\n1 0.9 1\n";
        string[] interpolations = ["nearest", "linear", "cosine", "cubic", "spline"];
        Named(".cube", cube, [.. interpolations.Select(static i => $"format=gbrp,lut1d=@:interp={i}"), "format=rgb24,lut1d=@", "format=gbrp10le,lut1d=@:cubic", "format=rgba64le,lut1d=@", "format=gbrpf32le,lut1d=@,format=gbrp16le"]);
        Named(".csp", "CSPLUTV100\n1D\n\nBEGIN METADATA\nsomething\nEND METADATA\n\n2\n0 1\n0 1\n2\n0.1 1.2\n0 1\n2\n0 1\n0 0.9\n\n5\n0 0.1 0\n0.3 0.2 0.15\n0.45 0.55 0.5\n0.8 0.7 0.9\n1 0.9 1\n",
            "format=gbrp,lut1d=@", "format=rgb24,lut1d=@:nearest", "format=gbrp12le,lut1d=@:spline");
        Named(".cube", "LUT_1D_SIZE 1\n0 0 0\n", "! lut1d=@");
        Named(".cube", "LUT_1D_SIZE 4\n0 0 0\n1 1\n", "! lut1d=@");
        Named(".csp", "CSPLUTV100\n1D\n3\n0 0.4 1\n0 0.5 1\n", "! lut1d=@");
        Named(".csp", "CSPLUTV100\n3D\n", "! lut1d=@");
    }

    [Fact]
    public void CellularAutomatonFile() =>
        Text("  xx  x x xxx   x\n", "p cellauto=f=@:d=1:r=10", "p cellauto=f=@:s=40x30:rule=110:d=1:r=10", "p cellauto=f=@:s=17x20:rule=30:full=0:scroll=0:d=2:r=10", "p cellauto=f=@:s=33x20:stitch=0:d=1:r=10", "! p cellauto=f=@:s=8x20:d=1:r=10");

    /// <summary>showinfo prints the contents of the side data.</summary>
    [Fact]
    public void Logs() => FilterTests.Run("""
        telecine,fieldmatch
        telecine,fieldmatch=combmatch=full
        tinterlace=interleave_top,fieldmatch=combmatch=full:combpel=5:cthresh=2
        find_rect={object}
        find_rect={object}:threshold=0.2:mipmaps=1
        split[a][b];[a][b]framepack,showinfo
        split[a][b];[a][b]framepack=tab,showinfo
        split[a][b];[a][b]framepack=frameseq,showinfo
        split[a][b];[a][b]framepack=lines,showinfo
        split[a][b];[a][b]framepack=columns,showinfo
        addroi=10:20:iw/2:ih/4:1/5,showinfo
        addroi=0:0:16:16:-1/10,addroi=w=40:h=40:qoffset=0.25,showinfo
        addroi=0:0:16:16:-1/10,addroi=w=40:h=40:qoffset=0.25:clear=1,showinfo
        """, static l => GraphCompare.SameLog(Video, l.Replace("{object}", VideoGraph.Picture("filter_object.pgm"))));

    [Fact]
    public void CieXyz() => FilterTests.Run("""
        format=xyz12le,ciescope=s=256
        ciescope=s=256,format=rgb48le
        """, VideoGraph.Check);
}
