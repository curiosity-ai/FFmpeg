using FFmpeg.Format.Mxf;
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMxf()
    {
        FormatRegistry.Add(new DemuxerInfo("mxf", "", MxfDemuxer.Probe, static () => new MxfDemuxer()));
        MxfMuxer.Register();
    }
}
