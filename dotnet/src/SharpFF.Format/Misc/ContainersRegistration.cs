using SharpFF.Codec;
using SharpFF.Format.Misc;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterMiscVideo()
    {
        FormatRegistry.Add(new MuxerInfo("mp3", "mp3", CodecId.Png, CodecId.Mp3, static () => new Mp3Muxer()));
        FormatRegistry.Add(new MuxerInfo("spdif", "spdif", CodecId.None, CodecId.Ac3, static () => new SpdifMuxer()));
        FormatRegistry.Add(new DemuxerInfo("swf", "", SwfDemuxer.Probe, static () => new SwfDemuxer()));
        RawDemuxers.Register();
        Images.MoreImageProbes.Register();
        FormatRegistry.Add(new MuxerInfo("tta", "tta", CodecId.None, CodecId.Tta, static () => new TtaMuxer()));
        FormatRegistry.Add(new MuxerInfo("swf", "swf", CodecId.Flv1, CodecId.Mp3, static () => new SwfMuxer(false)));
        FormatRegistry.Add(new MuxerInfo("avm2", "", CodecId.Flv1, CodecId.Mp3, static () => new SwfMuxer(true)));
        FormatRegistry.Add(new DemuxerInfo("lxf", "", LxfDemuxer.Probe, static () => new LxfDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("nsv", "", null, static () => new NsvDemuxer(), ProbeFile: NsvDemuxer.Probe));
    }
}
