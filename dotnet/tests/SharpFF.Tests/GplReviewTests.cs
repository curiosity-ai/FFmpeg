namespace SharpFF.Tests;

/// <summary>Differences between C and port that a side by side review of the filters in SharpFF.Filter.Gpl found.</summary>
public class GplReviewTests
{
    /// <summary>Commands that C handles itself: they change one value only and refuse others.</summary>
    [Fact]
    public void Commands() => VideoGraph.Run("""
        sendcmd=c='0.3¶hqdn3d¶luma_spatial¶9',hqdn3d=2:1:3:4
        sendcmd=c='0.3¶hqdn3d¶luma_spatial¶0',hqdn3d
        sendcmd=c='0.3¶hqdn3d¶chroma_tmp¶0',hqdn3d
        sendcmd=c='0.3¶spp¶level¶1',spp=4:12
        sendcmd=c='0.3¶spp¶quality¶max',spp=1:12
        sendcmd=c='0.3¶spp¶quality¶99',spp=1:12
        sendcmd=c='0.3¶spp¶quality¶-3x',spp=4:12
        sendcmd=c='0.3¶spp¶quality¶abc',spp=4:12
        sendcmd=c='0.3¶spp¶qp¶30',spp=4:12
        """);

    /// <summary>Planes of odd height, pictures without room for the metrics, sums above 2^31.</summary>
    [Fact]
    public void Sizes() => VideoGraph.Run("""
        crop=64:49:0:0:exact=1,tinterlace=merge
        crop=64:49:0:0:exact=1,tinterlace=pad
        crop=64:49:0:0:exact=1,tinterlace=mergex2
        crop=64:49:0:0:exact=1,tinterlace=interleave_top:cvlpf
        crop=64:49:0:0:exact=1,format=yuv420p10,tinterlace=interleave_bottom:vlpf
        crop=16:16,pullup
        crop=40:8,pullup
        crop=33:65:0:0:exact=1,pullup=sb=0
        format=yuv420p,lutyuv=y=255*mod(val\,2),phase=a
        """);

    /// <summary>C parses these expressions anew for each evaluation: variables and random numbers start afresh.</summary>
    [Fact]
    public void ExpressionState() => VideoGraph.Run("""
        perspective=x0=st(0\,ld(0)+3):eval=frame
        perspective=x0=random(1)*9:eval=frame
        perspective=x0=st(0\,ld(0)+3)
        swaprect=w=20:h=20:x1=st(0\,ld(0)+4):y1=0:x2=90:y2=random(1)*50
        drawbox=x=st(0\,ld(0)+2):y=3:w=random(0)*30:h=20
        drawgrid=x=st(0\,ld(0)+2):y=3:w=random(0)*30+5:h=20
        pad=st(0\,ld(0)+200):random(0)*10+150:st(0\,ld(0)+2):5
        scale=w=st(0\,ld(0)+40):h=40
        rotate=0.3:ow=st(0\,ld(0)+oh):oh=st(0\,ld(0)+40)
        crop=st(0\,ld(0)+40):st(0\,ld(0)+40)
        """);
}
