using FFmpeg.Codec;
using FFmpeg.Format.Core;
namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterCore()
    {
        FormatRegistry.Add(new DemuxerInfo("yuv4mpegpipe", "y4m", Yuv4MpegDemuxer.Probe, static () => new Yuv4MpegDemuxer()));
        FormatRegistry.Add(new MuxerInfo("framecrc", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new FrameCrcMuxer()));
        FormatRegistry.Add(new MuxerInfo("framemd5", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new FrameHashMuxer("MD5")));
        FormatRegistry.Add(new MuxerInfo("framehash", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new FrameHashMuxer("SHA256")));
        FormatRegistry.Add(new MuxerInfo("md5", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new Md5Muxer()));
        FormatRegistry.Add(new MuxerInfo("crc", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new CrcMuxer()));
        FormatRegistry.Add(new MuxerInfo("null", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new NullMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("rawvideo", "yuv,rgb", CodecId.Rawvideo, CodecId.None, static () => new RawMuxer()));
        foreach (var (name, id) in new[] { ("s16le", CodecId.Pcm_s16le), ("s24le", CodecId.Pcm_s24le), ("s32le", CodecId.Pcm_s32le), ("f32le", CodecId.Pcm_f32le), ("f64le", CodecId.Pcm_f64le), ("u8", CodecId.Pcm_u8), ("data", CodecId.None) })
            FormatRegistry.Add(new MuxerInfo(name, "", CodecId.None, id, static () => new RawMuxer()));
    }
}
