using FFmpeg.Codec.Pcm;
using FFmpeg.Util;
namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterPcm()
    {
        Copy("pcm_u8", CodecId.Pcm_u8, SampleFormat.U8);
        Copy("pcm_s16le", CodecId.Pcm_s16le, SampleFormat.S16);
        Copy("pcm_s32le", CodecId.Pcm_s32le, SampleFormat.S32);
        Copy("pcm_s64le", CodecId.Pcm_s64le, SampleFormat.S64);
        Copy("pcm_f32le", CodecId.Pcm_f32le, SampleFormat.Flt);
        Copy("pcm_f64le", CodecId.Pcm_f64le, SampleFormat.Dbl);

        static void Copy(string name, CodecId id, SampleFormat fmt)
        {
            CodecRegistry.Add(new DecoderInfo(name, id, (p, o) => new PcmCopyDecoder(p, o, fmt)));
            CodecRegistry.Add(new EncoderInfo(name, id, (p, tb, o) => new PcmCopyEncoder(p, tb, o, id, fmt), SampleFormats: [fmt]));
        }
    }
}
