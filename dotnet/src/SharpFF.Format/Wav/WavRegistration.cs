using SharpFF.Codec;
using SharpFF.Format.Core;
using SharpFF.Format.Wav;
namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterWav()
    {
        FormatRegistry.Add(new DemuxerInfo("wav", "", WavDemuxer.ProbeWav, static () => new WavDemuxer(false)));
        FormatRegistry.Add(new DemuxerInfo("w64", "", WavDemuxer.ProbeW64, static () => new WavDemuxer(true)));
        FormatRegistry.Add(new MuxerInfo("wav", "wav", CodecId.None, CodecId.Pcm_s16le, static () => new WavMuxer()));
        FormatRegistry.Add(new MuxerInfo("w64", "w64", CodecId.None, CodecId.Pcm_s16le, static () => new W64Muxer()));

        FormatRegistry.Add(new DemuxerInfo("aiff", "", AiffDemuxer.Probe, static () => new AiffDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("au", "", AuDemuxer.Probe, static () => new AuDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("caf", "", CafDemuxer.Probe, static () => new CafDemuxer()));
        FormatRegistry.Add(new MuxerInfo("aiff", "aif,aiff,afc,aifc", CodecId.Png, CodecId.Pcm_s16be, static () => new AiffMuxer()));
        FormatRegistry.Add(new MuxerInfo("au", "au", CodecId.None, CodecId.Pcm_s16be, static () => new AuMuxer()));
        FormatRegistry.Add(new MuxerInfo("caf", "caf", CodecId.None, CodecId.Pcm_s16be, static () => new CafMuxer()));

        (string Name, string Ext, CodecId Id)[] raw =
        [
            ("f64be", "", CodecId.Pcm_f64be), ("f64le", "", CodecId.Pcm_f64le), ("f32be", "", CodecId.Pcm_f32be), ("f32le", "", CodecId.Pcm_f32le),
            ("s32be", "", CodecId.Pcm_s32be), ("s32le", "", CodecId.Pcm_s32le), ("s24be", "", CodecId.Pcm_s24be), ("s24le", "", CodecId.Pcm_s24le),
            ("s16be", "", CodecId.Pcm_s16be), ("s16le", "sw", CodecId.Pcm_s16le), ("s8", "sb", CodecId.Pcm_s8), ("u32be", "", CodecId.Pcm_u32be),
            ("u32le", "", CodecId.Pcm_u32le), ("u24be", "", CodecId.Pcm_u24be), ("u24le", "", CodecId.Pcm_u24le), ("u16be", "", CodecId.Pcm_u16be),
            ("u16le", "uw", CodecId.Pcm_u16le), ("u8", "ub", CodecId.Pcm_u8), ("alaw", "al", CodecId.Pcm_alaw), ("mulaw", "ul", CodecId.Pcm_mulaw),
            ("vidc", "", CodecId.Pcm_vidc),
        ];
        foreach (var (name, ext, id) in raw)
        {
            FormatRegistry.Add(new DemuxerInfo(name, ext, null, () => new RawPcmDemuxer(id)));
            FormatRegistry.Add(new MuxerInfo(name, ext, CodecId.None, id, static () => new RawMuxer()));
        }
        FormatRegistry.Add(new DemuxerInfo("sln", "sln", null, static () => new RawPcmDemuxer(CodecId.Pcm_s16le, 8000)));
        foreach (var (name, ext, id) in (ReadOnlySpan<(string, string, CodecId)>)[("g722", "g722,722", CodecId.Adpcm_g722), ("g726", "", CodecId.Adpcm_g726), ("g726le", "", CodecId.Adpcm_g726le)])
        {
            FormatRegistry.Add(new DemuxerInfo(name, ext, null, () => new RawG72xDemuxer(id)));
            FormatRegistry.Add(new MuxerInfo(name, name == "g722" ? name : "", CodecId.None, id, static () => new RawMuxer()));
        }
    }
}
