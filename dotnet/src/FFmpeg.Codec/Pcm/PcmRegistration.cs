using FFmpeg.Codec.Pcm;
using FFmpeg.Util;
namespace FFmpeg.Codec;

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
    }
}
