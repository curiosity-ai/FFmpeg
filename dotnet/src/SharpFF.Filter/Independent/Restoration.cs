// Independent implementation (LGPL-2.1-or-later): registration of the denoising, deblocking and inverse telecine filters.
using SharpFF.Filter.Independent;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterIndependentRestoration()
    {
        Add("hqdn3d", static () => new RecursiveDenoiser());
        Add("mpdecimate", static () => new DuplicateDropper());
        Add("pullup", static () => new FilmRestorer());
        Add("smartblur", static () => new OutlineBlur());
        Add("sab", static () => new ShapeAdaptiveBlur());
        Add("vaguedenoiser", static () => new WaveletShrinkage());
        Add("owdenoise", static () => new OvercompleteWavelet());
        Add("spp", static () => new SimplePostProcess(fast: false));
        Add("fspp", static () => new SimplePostProcess(fast: true));
        Add("uspp", static () => new RecodePostProcess());
        Add("pp7", static () => new SevenPointPostProcess());
        Add("kerndeint", static () => new KernelDeinterlacer());
        Add("mcdeint", static () => new MotionDeinterlacer());
        Add("signature", static () => new SignatureFilter());
        Add("find_rect", static () => new ObjectFinder());
        Add("cover_rect", static () => new ObjectCover());
    }
}
