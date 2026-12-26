using SharpFF.Codec.Lame;
using SharpFF.Codec.MpegAudio;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterMpegAudio()
    {
        CodecRegistry.Add(new DecoderInfo("mp1", CodecId.Mp1, static (p, o) => new MpegAudioDecoder(p, o, true)));
        CodecRegistry.Add(new DecoderInfo("mp2", CodecId.Mp2, static (p, o) => new MpegAudioDecoder(p, o, true)));
        CodecRegistry.Add(new DecoderInfo("mp1float", CodecId.Mp1, static (p, o) => new MpegAudioDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mp2float", CodecId.Mp2, static (p, o) => new MpegAudioDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mp3float", CodecId.Mp3, static (p, o) => new MpegAudioDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mp3adufloat", CodecId.Mp3adu, static (p, o) => new MpegAudioDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mp3", CodecId.Mp3, static (p, o) => new MpegAudioDecoder(p, o, true)));
        CodecRegistry.Add(new DecoderInfo("mp3adu", CodecId.Mp3adu, static (p, o) => new MpegAudioDecoder(p, o, true)));
        CodecRegistry.Add(new DecoderInfo("ahx", CodecId.Ahx, static (p, o) => new MpegAudioDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("mp3on4float", CodecId.Mp3on4, static (p, o) => new Mp3On4Decoder(p, o, false)));
        CodecRegistry.Add(new DecoderInfo("mp3on4", CodecId.Mp3on4, static (p, o) => new Mp3On4Decoder(p, o, true)));
        CodecRegistry.Add(new EncoderInfo("libmp3lame", CodecId.Mp3, static (p, t, o) => new LibMp3LameEncoder(p, t, o),
            SampleFormats: [SampleFormat.S32P, SampleFormat.FltP, SampleFormat.S16P], SampleRates: LibMp3LameEncoder.SampleRates,
            ChannelLayouts: [ChannelLayout.Mono, ChannelLayout.Stereo]));
    }

    static partial void ParseMpegAudio()
    {
        foreach (var id in (ReadOnlySpan<CodecId>)[CodecId.Mp1, CodecId.Mp2, CodecId.Mp3, CodecId.Mp3adu])
        {
            var captured = id;
            ParserRegistry.Add(id, () => new MpegAudioParser(captured));
        }
    }
}
