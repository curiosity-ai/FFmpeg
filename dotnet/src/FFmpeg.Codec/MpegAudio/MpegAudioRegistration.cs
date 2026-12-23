using FFmpeg.Codec.MpegAudio;

namespace FFmpeg.Codec;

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
