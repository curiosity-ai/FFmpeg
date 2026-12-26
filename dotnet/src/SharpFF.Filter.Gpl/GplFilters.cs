// Registration of the filters whose C code is under the GPL (GPL-2.0-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>
/// The filters of FFmpeg that are under the GPL, such as eq, hqdn3d, boxblur and cropdetect. They are in a package of their own, because a
/// program that is distributed with them has to be under the GPL as a whole. The other packages do not need this one.
/// </summary>
public static class GplFilters
{
    private static readonly Lock s_lock = new();
    private static bool s_done;

    /// <summary>Adds the filters to those that graphs can use. Call it once when the program starts; more calls do nothing.</summary>
    public static void Register()
    {
        lock (s_lock)
        {
            if (s_done) return;
            s_done = true;
            FilterSpec.AddTables(GplFilterTables.Filters, GplFilterTables.Lists);
            Add("blackframe", static () => new BlackFrameFilter());
            Add("boxblur", "luma_radius|lr=2 luma_power|lp=2 chroma_radius|cr chroma_power|cp=-1 alpha_radius|ar alpha_power|ap=-1", static () => new BoxBlurFilter());
            Add("codecview", static () => new CodecViewFilter());
            Add("colormatrix", static () => new ColorMatrixFilter());
            Add("cover_rect", static () => new CoverRectFilter());
            Add("cropdetect", static () => new CropDetectFilter());
            Add("delogo", static () => new DelogoFilter());
            Add("eq", "contrast=1.0 brightness=0.0 saturation=1.0 gamma=1.0 gamma_r=1.0 gamma_g=1.0 gamma_b=1.0 gamma_weight=1.0 eval=init", static () => new EqFilter());
            Add("find_rect", static () => new FindRectFilter());
            Add("fspp", static () => new FastSppFilter());
            Add("histeq", static () => new HistEqFilter());
            Add("hqdn3d", static () => new Hqdn3dFilter());
            Add("interlace", static () => new TInterlaceFilter());
            Add("kerndeint", static () => new KerndeintFilter());
            Add("mcdeint", static () => new McDeintFilter());
            Add("mpdecimate", static () => new MpDecimateFilter());
            Add("mptestsrc", static () => new MpTestSource());
            Add("nnedi", static () => new NnediFilter());
            Add("owdenoise", static () => new OwDenoiseFilter());
            Add("perlin", static () => new PerlinSource());
            Add("perspective", static () => new PerspectiveFilter());
            Add("phase", static () => new PhaseFilter());
            Add("pp7", static () => new Pp7Filter());
            Add("pullup", static () => new PullupFilter());
            Add("repeatfields", static () => new RepeatFieldsFilter());
            Add("sab", static () => new SabFilter());
            Add("signature", static () => new SignatureFilter());
            Add("smartblur", static () => new SmartblurFilter());
            Add("spp", static () => new SppFilter());
            Add("stereo3d", static () => new Stereo3DFilter());
            Add("super2xsai", static () => new Super2xSaiFilter());
            Add("tinterlace", static () => new TInterlaceFilter());
            Add("uspp", static () => new UsppFilter());
            Add("vaguedenoiser", static () => new VagueDenoiserFilter());
        }
    }

    private static void Add(string name, Func<Filter> create) => FilterRegistry.AddOrReplace(name, null, create);
    private static void Add(string name, string spec, Func<Filter> create) => FilterRegistry.AddOrReplace(name, spec, create);
}
