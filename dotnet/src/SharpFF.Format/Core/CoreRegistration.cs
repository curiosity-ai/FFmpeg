using SharpFF.Codec;
using SharpFF.Format.Core;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterCore()
    {
        FormatRegistry.Add(new DemuxerInfo("yuv4mpegpipe", "y4m", Yuv4MpegDemuxer.Probe, static () => new Yuv4MpegDemuxer()));
        FormatRegistry.Add(new MuxerInfo("yuv4mpegpipe", "y4m", CodecId.Rawvideo, CodecId.None, static () => new Yuv4MpegMuxer()));
        FormatRegistry.Add(new MuxerInfo("framecrc", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new FrameCrcMuxer()));
        FormatRegistry.Add(new MuxerInfo("framemd5", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new FrameHashMuxer("MD5")));
        FormatRegistry.Add(new MuxerInfo("framehash", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new FrameHashMuxer("SHA256")));
        FormatRegistry.Add(new MuxerInfo("md5", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new HashMuxer("MD5")));
        FormatRegistry.Add(new MuxerInfo("hash", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new HashMuxer("SHA256")));
        FormatRegistry.Add(new MuxerInfo("streamhash", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new StreamHashMuxer()));
        FormatRegistry.Add(new MuxerInfo("crc", "", CodecId.Rawvideo, CodecId.Pcm_s16le, static () => new CrcMuxer()));
        FormatRegistry.Add(new MuxerInfo("null", "", CodecId.Wrapped_avframe, CodecId.Pcm_s16le, static () => new NullMuxer(), NoFile: true));
        FormatRegistry.Add(new MuxerInfo("rawvideo", "yuv,rgb", CodecId.Rawvideo, CodecId.None, static () => new RawMuxer()));
        FormatRegistry.Add(new DemuxerInfo("iamf", "iamf", Iamf.IamfDemuxer.Probe, static () => new Iamf.IamfDemuxer()));
        FormatRegistry.Add(new MuxerInfo("iamf", "iamf", CodecId.None, CodecId.Opus, static () => new Iamf.IamfMuxer()));
        RawEsMuxer.Register();
        RawVideoDemuxer.Register();
        FormatRegistry.Add(new MuxerInfo("data", "", CodecId.None, CodecId.None, static () => new RawMuxer()));
    }
}
