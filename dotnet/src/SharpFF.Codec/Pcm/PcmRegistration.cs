using SharpFF.Codec.Pcm;
using SharpFF.Util;
namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterPcm()
    {
        (CodecId Id, SampleFormat Fmt, bool Encoder)[] all =
        [
            (CodecId.Pcm_alaw, SampleFormat.S16, true), (CodecId.Pcm_f16le, SampleFormat.Flt, false), (CodecId.Pcm_f24le, SampleFormat.Flt, false),
            (CodecId.Pcm_f32be, SampleFormat.Flt, true), (CodecId.Pcm_f32le, SampleFormat.Flt, true), (CodecId.Pcm_f64be, SampleFormat.Dbl, true),
            (CodecId.Pcm_f64le, SampleFormat.Dbl, true), (CodecId.Pcm_lxf, SampleFormat.S32P, false), (CodecId.Pcm_mulaw, SampleFormat.S16, true),
            (CodecId.Pcm_s8, SampleFormat.U8, true), (CodecId.Pcm_s8_planar, SampleFormat.U8P, true), (CodecId.Pcm_s16be, SampleFormat.S16, true),
            (CodecId.Pcm_s16be_planar, SampleFormat.S16P, true), (CodecId.Pcm_s16le, SampleFormat.S16, true), (CodecId.Pcm_s16le_planar, SampleFormat.S16P, true),
            (CodecId.Pcm_s24be, SampleFormat.S32, true), (CodecId.Pcm_s24daud, SampleFormat.S16, true), (CodecId.Pcm_s24le, SampleFormat.S32, true),
            (CodecId.Pcm_s24le_planar, SampleFormat.S32P, true), (CodecId.Pcm_s32be, SampleFormat.S32, true), (CodecId.Pcm_s32le, SampleFormat.S32, true),
            (CodecId.Pcm_s32le_planar, SampleFormat.S32P, true), (CodecId.Pcm_u8, SampleFormat.U8, true), (CodecId.Pcm_u16be, SampleFormat.S16, true),
            (CodecId.Pcm_u16le, SampleFormat.S16, true), (CodecId.Pcm_u24be, SampleFormat.S32, true), (CodecId.Pcm_u24le, SampleFormat.S32, true),
            (CodecId.Pcm_u32be, SampleFormat.S32, true), (CodecId.Pcm_u32le, SampleFormat.S32, true), (CodecId.Pcm_s64be, SampleFormat.S64, true),
            (CodecId.Pcm_s64le, SampleFormat.S64, true), (CodecId.Pcm_vidc, SampleFormat.S16, true), (CodecId.Pcm_sga, SampleFormat.U8, false),
        ];
        foreach (var (id, fmt, enc) in all)
        {
            string name = CodecDescriptors.GetName(id);
            CodecRegistry.Add(new DecoderInfo(name, id, (p, o) => new PcmDecoder(p, o, id, fmt)));
            if (enc) CodecRegistry.Add(new EncoderInfo(name, id, (p, tb, o) => new PcmEncoder(p, tb, o, id, fmt), SampleFormats: [fmt]));
        }

        foreach (var id in (ReadOnlySpan<CodecId>)[CodecId.Adpcm_ima_wav, CodecId.Adpcm_ima_qt, CodecId.Adpcm_ima_xbox, CodecId.Adpcm_ima_dk3, CodecId.Adpcm_ima_dk4,
            CodecId.Adpcm_ima_oki, CodecId.Adpcm_ms, CodecId.Adpcm_swf, CodecId.Adpcm_yamaha, CodecId.Adpcm_aica, CodecId.Adpcm_ct,
            CodecId.Adpcm_ima_apc, CodecId.Adpcm_ima_ssi, CodecId.Adpcm_ima_escape, CodecId.Adpcm_ima_apm, CodecId.Adpcm_ima_alp, CodecId.Adpcm_ima_ws, CodecId.Adpcm_ima_cunning,
            CodecId.Adpcm_sbpro_2, CodecId.Adpcm_sbpro_3, CodecId.Adpcm_sbpro_4, CodecId.Adpcm_afc, CodecId.Adpcm_dtk])
            CodecRegistry.Add(new DecoderInfo(CodecDescriptors.GetName(id), id, (p, o) => new AdpcmDecoder(p, o, id)));
        ChannelLayout[] monoStereo = [ChannelLayout.Mono, ChannelLayout.Stereo];
        foreach (var (id, fmt) in (ReadOnlySpan<(CodecId, SampleFormat)>)[(CodecId.Adpcm_ima_wav, SampleFormat.S16P), (CodecId.Adpcm_ima_qt, SampleFormat.S16P),
            (CodecId.Adpcm_ms, SampleFormat.S16), (CodecId.Adpcm_swf, SampleFormat.S16), (CodecId.Adpcm_yamaha, SampleFormat.S16)])
            CodecRegistry.Add(new EncoderInfo(CodecDescriptors.GetName(id), id, (p, tb, o) => new AdpcmEncoder(p, tb, o, id), SampleFormats: [fmt],
                SampleRates: id == CodecId.Adpcm_swf ? [11025, 22050, 44100] : null, ChannelLayouts: monoStereo));

        CodecRegistry.Add(new DecoderInfo("g722", CodecId.Adpcm_g722, static (p, o) => new G722Decoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("g722", CodecId.Adpcm_g722, static (p, tb, o) => new G722Encoder(p, tb, o), SampleFormats: [SampleFormat.S16], ChannelLayouts: [ChannelLayout.Mono]) { FrameSizeFromInput = true });
        foreach (bool le in (ReadOnlySpan<bool>)[false, true])
        {
            var (name, id) = le ? ("g726le", CodecId.Adpcm_g726le) : ("g726", CodecId.Adpcm_g726);
            CodecRegistry.Add(new DecoderInfo(name, id, (p, o) => new G726Decoder(p, o, le)));
            CodecRegistry.Add(new EncoderInfo(name, id, (p, tb, o) => new G726Encoder(p, tb, o, le), SampleFormats: [SampleFormat.S16]));
        }
    }
}
