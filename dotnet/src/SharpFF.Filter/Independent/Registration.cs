// Independent implementation (LGPL-2.1-or-later): registration of the filters in this folder.
using SharpFF.Filter.Independent;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterIndependent()
    {
        RegisterPicture();
        RegisterIndependentRestoration();
    }

    static partial void RegisterIndependentRestoration();

    private static void RegisterPicture()
    {
        Add("boxblur", static () => new BoxBlurFilter());
        Add("colormatrix", static () => new ColorMatrixFilter());
        Add("eq", static () => new EqFilter());
        Add("delogo", static () => new DelogoFilter());
        Add("perspective", static () => new PerspectiveFilter());
        Add("blackframe", static () => new BlackFrameFilter());
        Add("cropdetect", static () => new CropDetectFilter());
        Add("interlace", static () => new InterlaceFilter());
        Add("tinterlace", static () => new InterlaceFilter());
        Add("repeatfields", static () => new RepeatFieldsFilter());
        Add("stereo3d", static () => new Stereo3dFilter());
        Add("histeq", static () => new HistEqFilter());
        Add("perlin", static () => new PerlinSource());
        Add("mptestsrc", static () => new MpTestSource());
        Add("codecview", static () => new CodecViewFilter());
        Add("phase", static () => new PhaseFilter());
    }
}
