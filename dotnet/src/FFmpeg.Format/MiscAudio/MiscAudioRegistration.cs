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
        FormatRegistry.Add(new DemuxerInfo("mlp", "mlp", static d => MlpDemuxer.Probe(d, 0xf8726fbb), static () => new MlpDemuxer(CodecId.Mlp)));
        FormatRegistry.Add(new DemuxerInfo("truehd", "thd", static d => MlpDemuxer.Probe(d, 0xf8726fba), static () => new MlpDemuxer(CodecId.Truehd)));
        FormatRegistry.Add(RawAudioMuxer.Info("mlp", "mlp", CodecId.Mlp));
        FormatRegistry.Add(RawAudioMuxer.Info("truehd", "thd", CodecId.Truehd));
    }
}
