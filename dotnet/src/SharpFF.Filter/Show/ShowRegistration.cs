using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterShow()
    {
        RegisterShared();
        Add("a3dscope", static () => new ThreeDScopeFilter());
        Add("abitscope", static () => new BitScopeFilter());
        Add("ahistogram", static () => new AudioHistogramFilter());
        Add("avectorscope", static () => new VectorScopeFilter());
        Add("showvolume", static () => new ShowVolumeFilter());
        Add("showwaves", static () => new ShowWavesFilter());
        Add("showwavespic", static () => new ShowWavesPictureFilter());
        Add("showfreqs", static () => new ShowFreqsFilter());
        Add("showspatial", static () => new ShowSpatialFilter());
        Add("avsynctest", static () => new SyncTestSource());
        Add("showspectrum", static () => new ShowSpectrumFilter());
        Add("showspectrumpic", static () => new ShowSpectrumPictureFilter());
        Add("spectrumsynth", static () => new SpectrumSynthFilter());
        Add("showcqt", static () => new ShowCqtFilter());
        Add("showcwt", static () => new ShowCwtFilter());
    }
}
