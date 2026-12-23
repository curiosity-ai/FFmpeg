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
        FormatRegistry.Add(new DemuxerInfo("oma", "oma,omg,aa3", OmaDemuxer.Probe, static () => new OmaDemuxer()));
        FormatRegistry.Add(new MuxerInfo("oma", "oma", CodecId.None, CodecId.Atrac3, static () => new OmaMuxer()));
        FormatRegistry.Add(new DemuxerInfo("aea", "aea", AeaDemuxer.Probe, static () => new AeaDemuxer()));
        FormatRegistry.Add(new MuxerInfo("aea", "aea", CodecId.None, CodecId.Atrac1, static () => new AeaMuxer()));
        FormatRegistry.Add(new DemuxerInfo("msf", "msf", MsfDemuxer.Probe, static () => new MsfDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("gsm", "gsm", GsmDemuxer.Probe, static () => new GsmDemuxer()));
        FormatRegistry.Add(RawAudioMuxer.Info("gsm", "gsm", CodecId.Gsm));
        FormatRegistry.Add(new DemuxerInfo("g728", "g728", static _ => 0, static () => new G728Demuxer()));
    }
}
