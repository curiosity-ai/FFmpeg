// Registration of the DTS, MLP, ATRAC, speech and other audio containers (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format.MiscAudio;

namespace FFmpeg.Format;

internal static partial class Registration
{
    static partial void RegisterMiscAudio()
    {
        FormatRegistry.Add(new DemuxerInfo("dts", "dts", DtsProbe.Probe, static () => new RawAudioDemuxer(CodecId.Dts)));
        FormatRegistry.Add(new DemuxerInfo("dtshd", "dtshd", DtsHdDemuxer.Probe, static () => new DtsHdDemuxer()));
        FormatRegistry.Add(RawAudioMuxer.Info("dts", "dts", CodecId.Dts));
    }
}
