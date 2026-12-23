// Port of the demuxer and muxer entries for less common elementary video streams of libavformat (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format.MoreVideo;
using FFmpeg.Util;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMoreVideo()
    {
        FormatRegistry.Add(new DemuxerInfo("vc1", "vc1", Vc1Probe.Probe, static () => new RawEsDemuxer(MediaType.Video, CodecId.Vc1)));
        FormatRegistry.Add(new MuxerInfo("vc1", "vc1", CodecId.Vc1, CodecId.None, static () => new Mpeg.RawVideoEsMuxer()));
        FormatRegistry.Add(new DemuxerInfo("vc1test", "rcv", Vc1TestDemuxer.Probe, static () => new Vc1TestDemuxer()));
        FormatRegistry.Add(new MuxerInfo("vc1test", "rcv", CodecId.Wmv3, CodecId.None, static () => new Vc1TestMuxer()));
    }
}
