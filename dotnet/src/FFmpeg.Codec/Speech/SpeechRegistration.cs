// Registration of the speech codecs (LGPL-2.1-or-later).
using FFmpeg.Codec.Speech;
using FFmpeg.Util;

namespace FFmpeg.Codec;

internal static partial class Registration
{
    static partial void RegisterSpeech()
    {
        CodecRegistry.Add(new DecoderInfo("anull", CodecId.Anull, static (p, o) => new NullAudioDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("anull", CodecId.Anull, static (p, tb, o) => new NullAudioEncoder(p, tb, o), null, NullAudioEncoder.Formats));
        CodecRegistry.Add(new DecoderInfo("gsm", CodecId.Gsm, static (p, o) => new GsmDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("gsm_ms", CodecId.Gsm_ms, static (p, o) => new GsmDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("g728", CodecId.G728, static (p, o) => new G728Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("real_288", CodecId.Ra_288, static (p, o) => new Ra288Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("truespeech", CodecId.Truespeech, static (p, o) => new TruespeechDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("comfortnoise", CodecId.Comfortnoise, static (p, o) => new ComfortNoiseDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("comfortnoise", CodecId.Comfortnoise, static (p, t, o) => new ComfortNoiseEncoder(p, t, o),
            SampleFormats: [SampleFormat.S16], ChannelLayouts: [ChannelLayout.Mono]));
        RegisterSpeechC();
    }

    static partial void RegisterMiscAudio() => RegisterMiscAudioC();

    /// <summary>Codecs translated by tools/c2cs.</summary>
    static partial void RegisterSpeechC();
    static partial void RegisterMiscAudioC();
}
