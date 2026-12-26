using SharpFF.Codec;
using SharpFF.Format;
using static SharpFF.Tests.Reference;

namespace SharpFF.Tests;

/// <summary>AV_PKT_FLAG_DISCARD: the MOV demuxer sets it on packets an edit list hides; they are decoded but never output.</summary>
public class DiscardTests
{
    [Theory]
    [InlineData("h264", "-c:v libx264 -bf 3 -g 40")]
    [InlineData("hevc", "-c:v libx265 -x265-params log-level=error:keyint=40")]
    [InlineData("mpeg4", "-c:v mpeg4 -bf 2 -g 40")]
    [InlineData("mpeg2", "-c:v mpeg2video -bf 2 -g 40 -b:v 2M")]
    [InlineData("vp9", "-c:v libvpx-vp9 -g 40 -b:v 500k")]
    public void HiddenByEditList(string name, string args)
    {
        string full = Media($"discard-src-{name}.mp4", "-f lavfi -i testsrc2=s=320x240:r=25 -frames:v 40 -pix_fmt yuv420p " + args, systemFFmpeg: true);
        string cut = Media($"discard-{name}.mp4", $"-ss 0.5 -i {full} -c copy", systemFFmpeg: true);
        int hidden = 0;
        using (var d = FormatRegistry.Open(cut))
        using (var p = new Packet())
            while (d.ReadFrame(p)) if ((p.Flags & PacketFlags.Discard) != 0) hidden++;
        Assert.True(hidden > 5, $"{hidden} discarded packets");
        AssertSame(cut, "-map 0:v:0 -f framecrc");
    }
}
