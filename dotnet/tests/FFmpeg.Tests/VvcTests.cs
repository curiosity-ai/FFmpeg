namespace FFmpeg.Tests;

/// <summary>The VVC decoder, parser, raw formats and vvc_mp4toannexb against the reference.</summary>
public class VvcTests
{
    [Theory]
    [InlineData("10b422_L_5")]
    [InlineData("ACT_A_3")]
    [InlineData("APSALF_A_2")]
    [InlineData("APSLMCS_D_1")]
    [InlineData("APSMULT_A_4")]
    [InlineData("AUD_A_3")]
    [InlineData("BUMP_A_2")]
    [InlineData("CodingToolsSets_A_2")]
    [InlineData("CROP_B_4")]
    [InlineData("DCI_A_3")]
    [InlineData("FIELD_A_4")]
    [InlineData("GDR_B_2")]
    [InlineData("HRD_A_3")]
    [InlineData("IBC_B_Tencent_2")]
    [InlineData("PHSH_B_1")]
    [InlineData("POC_A_1")]
    [InlineData("PPS_B_1")]
    [InlineData("RAP_A_1")]
    [InlineData("RPR_A_4")]
    [InlineData("SAO_A_3")]
    [InlineData("SCALING_A_1")]
    [InlineData("SLICES_A_3")]
    [InlineData("SPS_B_1")]
    [InlineData("STILL_B_1")]
    [InlineData("SUBPIC_A_3")]
    [InlineData("SUBPIC_C_ERICSSON_1")]
    [InlineData("TILE_A_2")]
    [InlineData("WP_A_3")]
    [InlineData("WPP_A_3")]
    [InlineData("WRAP_A_4")]
    public void Conformance(string name) => Reference.AssertSame(Reference.Fate($"vvc-conformance/{name}.bit"), "-f framecrc");

    [Fact]
    public void Boundary() => Reference.AssertSame(Reference.Fate("vvc-conformance/BOUNDARY_A_3.bit"), "-frames:v 80 -f framecrc");

    [Theory]
    [InlineData("curr-ltrp-alias.vvc")]
    [InlineData("frame-packing-nested.vvc")]
    [InlineData("frame-packing-not-output.vvc")]
    [InlineData("frame-packing-sequence.vvc")]
    [InlineData("Hierarchical.bit")]
    [InlineData("mv-clip-wrap.vvc")]
    [InlineData("rpr-weighted-pred.vvc")]
    [InlineData("vvc-16bit-lmcs.vvc")]
    [InlineData("vvc-16bit-mc-rpc.vvc")]
    [InlineData("vvc_frames_with_ltr.vvc")]
    [InlineData("wpp-single-slice-pic.vvc")]
    public void Special(string name) => Reference.AssertSame(Reference.Fate("vvc/" + name), "-f framecrc");

    [Theory]
    [InlineData("vvc-conformance/AUD_A_3.bit")]
    [InlineData("vvc-conformance/FIELD_A_4.bit")]
    [InlineData("vvc-conformance/OPI_B_3.bit")]
    [InlineData("vvc-conformance/SLICES_A_3.bit")]
    [InlineData("vvc-conformance/VPS_A_3.bit")]
    [InlineData("vvc/Hierarchical.bit")]
    public void Parser(string name)
    {
        string f = Reference.Fate(name);
        Reference.AssertSame(f, "-c copy -f framecrc");
        Reference.AssertSame(f, "-c copy -f vvc");
        Reference.AssertSame(f, "-c copy -bsf:v extract_extradata=remove=1 -f framecrc");
    }

    [Theory]
    [InlineData("curr-ltrp-alias")]
    [InlineData("mv-clip-wrap")]
    [InlineData("vvc-16bit-lmcs")]
    [InlineData("wpp-single-slice-pic")]
    public void ConfigurationRecord(string name)
    {
        string f = Reference.Fate($"vvc/{name}.vvc");
        foreach (string format in (string[])["matroska", "flv", "mp4 -strict -2", "mp4 -strict -2 -tag:v vvi1"]) Reference.AssertSame(f, $"-t 1 -c copy -f {format}");
    }

    /// <summary>These have no timestamps, which only MP4 accepts.</summary>
    [Theory]
    [InlineData("AUD_A_3")]
    [InlineData("OPI_B_3")]
    [InlineData("SUBPIC_A_3")]
    [InlineData("VPS_A_3")]
    [InlineData("HRD_A_3")]
    public void ConfigurationRecordMp4(string name) => Reference.AssertSame(Reference.Fate($"vvc-conformance/{name}.bit"), "-t 1 -c copy -strict -2 -f mp4");

    [Theory]
    [InlineData("HRD_A_3")]
    [InlineData("RAP_A_1")]
    public void LengthPrefixed(string name)
    {
        string f = Reference.Media($"vvc-{name}.mp4", $"-i {Reference.Fate($"vvc-conformance/{name}.bit")} -c copy");
        Reference.AssertSame(f, "-f framecrc");
        Reference.AssertSame(f, "-c copy -f vvc");
        Reference.AssertSame(f, "-c copy -f mpegts");
        Reference.AssertSame(f, "-c copy -bsf:v vvc_mp4toannexb -f framecrc");
    }

    [Theory]
    [InlineData("vvc-conformance/CodingToolsSets_A_2.bit")]
    [InlineData("vvc-conformance/RAP_A_1.bit")]
    [InlineData("vvc-conformance/IBC_B_Tencent_2.bit")]
    [InlineData("vvc-conformance/RPR_A_4.bit")]
    [InlineData("vvc-conformance/WP_A_3.bit")]
    [InlineData("vvc-conformance/SUBPIC_C_ERICSSON_1.bit")]
    [InlineData("vvc/vvc-16bit-lmcs.vvc")]
    [InlineData("vvc/curr-ltrp-alias.vvc")]
    public void Damaged(string name) => VideoFuzz.Run(Reference.Fate(name), 6);
}
