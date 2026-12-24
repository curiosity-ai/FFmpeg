using FFmpeg.Filter.Independent;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterIndependent()
    {
        RegisterPicture();
    }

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
        Add("phase", static () => new PhaseFilter());
    }
}
