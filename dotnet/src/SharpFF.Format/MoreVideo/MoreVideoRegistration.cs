// Port of the demuxer and muxer entries for less common elementary video streams of libavformat (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.MoreVideo;
using SharpFF.Util;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterMoreVideo()
    {
        FormatRegistry.Add(new DemuxerInfo("vc1", "vc1", Vc1Probe.Probe, static () => new RawEsDemuxer(MediaType.Video, CodecId.Vc1)));
        FormatRegistry.Add(new MuxerInfo("vc1", "vc1", CodecId.Vc1, CodecId.None, static () => new Mpeg.RawVideoEsMuxer()));
        FormatRegistry.Add(new DemuxerInfo("vc1test", "rcv", Vc1TestDemuxer.Probe, static () => new Vc1TestDemuxer()));
        FormatRegistry.Add(new MuxerInfo("vc1test", "rcv", CodecId.Wmv3, CodecId.None, static () => new Vc1TestMuxer()));
        FormatRegistry.Add(new DemuxerInfo("h261", "h261", H261Probe.Probe, static () => new RawEsDemuxer(MediaType.Video, CodecId.H261)));
        FormatRegistry.Add(new MuxerInfo("h261", "h261", CodecId.H261, CodecId.None, static () => new Mpeg.RawVideoEsMuxer()));
        FormatRegistry.Add(new DemuxerInfo("vvc", "h266,266,vvc", VvcProbe.Probe, static () => new RawEsDemuxer(MediaType.Video, CodecId.Vvc)));
        FormatRegistry.Add(new DemuxerInfo("ipu", "ipu", IpuDemuxer.Probe, static () => new IpuDemuxer()));
        FormatRegistry.Add(new MuxerInfo("cavsvideo", "cavs", CodecId.Cavs, CodecId.None, static () => new Mpeg.RawVideoEsMuxer()));
        FormatRegistry.Add(new DemuxerInfo("av1", "obu", Av1AnnexBDemuxer.Probe, static () => new Av1AnnexBDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("obu", "obu", ObuDemuxer.Probe, static () => new ObuDemuxer()));
        FormatRegistry.Add(new MuxerInfo("obu", "obu", CodecId.Av1, CodecId.None, static () => new ObuMuxer()));
        FormatRegistry.Add(new DemuxerInfo("evc", "evc", EvcDemuxer.Probe, static () => new EvcDemuxer()));
        FormatRegistry.Add(new MuxerInfo("evc", "evc", CodecId.Evc, CodecId.None, static () => new Mpeg.RawVideoEsMuxer()));
        FormatRegistry.Add(new DemuxerInfo("apv", "apv", ApvDemuxer.Probe, static () => new ApvDemuxer()));
        FormatRegistry.Add(new MuxerInfo("apv", "apv", CodecId.Apv, CodecId.None, static () => new ApvMuxer()));
    }
}
