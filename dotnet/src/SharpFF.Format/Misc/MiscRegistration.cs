using SharpFF.Format.Misc;

namespace SharpFF.Format
{
    internal static partial class Registration
    {
        static partial void RegisterMisc()
        {
            FormatRegistry.Add(new DemuxerInfo("spdif", "", SpdifDemuxer.Probe, static () => new SpdifDemuxer()));
            FormatRegistry.Add(new DemuxerInfo("iv8", "", Iv8Demuxer.Probe, static () => new Iv8Demuxer()));
            FormatRegistry.Add(new DemuxerInfo("pva", "", PvaDemuxer.Probe, static () => new PvaDemuxer()));
        }
    }
}
