using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Format.Segmenting;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterSegmenting()
    {
        FormatRegistry.Add(new DemuxerInfo("ffmetadata", "", FFMetadataDemuxer.Probe, static () => new FFMetadataDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("concat", "", ConcatDemuxer.Probe, static () => new ConcatDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("hls", "", null, static () => new HlsDemuxer(), ProbeFile: HlsDemuxer.Probe));
        FormatRegistry.Add(new MuxerInfo("ffmetadata", "ffmeta", CodecId.None, CodecId.None, static () => new FFMetadataMuxer(), NoStreams: true));
        FormatRegistry.Add(new MuxerInfo("segment", "", CodecId.None, CodecId.None, static () => new SegmentMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("stream_segment,ssegment", "", CodecId.None, CodecId.None, static () => new SegmentMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("tee", "", CodecId.None, CodecId.None, static () => new TeeMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("fifo", "", CodecId.None, CodecId.None, static () => new FifoMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("webm_chunk", "chk", CodecId.None, CodecId.None, static () => new WebmChunkMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("webm_dash_manifest", "xml", CodecId.None, CodecId.None, static () => new WebmDashManifestMuxer()));
        FormatRegistry.Add(new MuxerInfo("smoothstreaming", "", CodecId.H264, CodecId.Aac, static () => new SmoothStreamingMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("hds", "", CodecId.H264, CodecId.Aac, static () => new HdsMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("dash", "mpd", CodecId.H264, CodecId.Aac, static () => new DashMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("hls", "m3u8", CodecId.H264, CodecId.Aac, static () => new HlsMuxer(), NoFile: true, SubtitleCodec: CodecId.Webvtt));
        FormatRegistry.Add(new MuxerInfo("mkvtimestamp_v2", "", CodecId.Rawvideo, CodecId.None, static () => new MkvTimestampMuxer()));
        FormatRegistry.Add(new MuxerInfo("uncodedframecrc", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new UncodedFrameCrcMuxer()));
    }
}
