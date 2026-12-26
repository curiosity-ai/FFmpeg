namespace SharpFF.Tests;

/// <summary>Not in parallel with other tests, because there is one log for all.</summary>
[Collection(nameof(FilterLogTests))]
public class VideoLogTests
{
    /// <summary>showinfo prints the contents of the side data.</summary>
    [Fact]
    public void Logs()
    {
        // one after the other: there is one log for all
        foreach (var l in """
        telecine,fieldmatch
        telecine,fieldmatch=combmatch=full
        tinterlace=interleave_top,fieldmatch=combmatch=full:combpel=5:cthresh=2
        find_rect={object}
        find_rect={object}:threshold=0.2:mipmaps=1
        split[a][b];[a][b]framepack=sbs,showinfo
        split[a][b];[a][b]framepack=tab,showinfo
        split[a][b];[a][b]framepack=frameseq,showinfo
        split[a][b];[a][b]framepack=lines,showinfo
        split[a][b];[a][b]framepack=columns,showinfo
        addroi=10:20:iw/2:ih/4:1/5,showinfo
        addroi=0:0:16:16:-1/10,addroi=w=40:h=40:qoffset=0.25,showinfo
        addroi=0:0:16:16:-1/10,addroi=w=40:h=40:qoffset=0.25:clear=1,showinfo
        """.Split('\n')) GraphCompare.SameLog(FilterTests.Video, l.Replace("{object}", VideoGraph.Picture("filter_object.pgm")));
        foreach (var l in """
            sub/Closedcaption_rollup.m2v | trim=end_frame=8,showinfo
            sub/Closedcaption_rollup.m2v | trim=end_frame=8,scale=64:48,showinfo
            sub/Closedcaption_rollup.m2v | trim=end_frame=8,lutyuv=y=negval,scale=iw:ih:flags=neighbor,showinfo
            filter/sample-vitc.avi | trim=end_frame=8,readvitc,metadata=print
            filter/sample-vitc.avi | trim=end_frame=8,readvitc=thr_b=0.3:thr_w=0.5,metadata=print
            h264/sei-1.h264 | trim=end_frame=4,showinfo
            h264/sei-1.h264 | trim=end_frame=4,showinfo=udu_sei_as_ascii=1
            """.Split('\n'))
        {
            var p = l.Split('|');
            GraphCompare.SameLog(Reference.Fate(p[0].Trim()), p[1].Trim());
        }
    }
}
