using SharpFF.Codec;
using SharpFF.Format.Matroska;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterMatroska()
    {
        FormatRegistry.Add(new DemuxerInfo("matroska,webm", "mkv,mk3d,mka,mks,webm", MatroskaDemuxer.Probe, static () => new MatroskaDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("webm_dash_manifest", "", null, static () => new MatroskaDemuxer { Manifest = true }));
        FormatRegistry.Add(new MuxerInfo("matroska", "mkv", CodecId.Mpeg4, CodecId.Ac3, static () => new MatroskaMuxer(false), SubtitleCodec: CodecId.Ass));
        FormatRegistry.Add(new MuxerInfo("matroska", "mka", CodecId.None, CodecId.Ac3, static () => new MatroskaMuxer(false)));
        FormatRegistry.Add(new MuxerInfo("webm", "webm", CodecId.Vp9, CodecId.Vorbis, static () => new MatroskaMuxer(true), SubtitleCodec: CodecId.Webvtt));
    }
}
