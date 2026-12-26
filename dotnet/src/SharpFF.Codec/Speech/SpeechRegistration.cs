// Registration of the speech codecs (LGPL-2.1-or-later).
using SharpFF.Codec.DolbyE;
using SharpFF.Codec.Pcm;
using SharpFF.Codec.QDesign;
using SharpFF.Codec.Speech;
using SharpFF.Util;

namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterSpeech()
    {
        CodecRegistry.Add(new DecoderInfo("gsm", CodecId.Gsm, static (p, o) => new GsmDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("gsm_ms", CodecId.Gsm_ms, static (p, o) => new GsmDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("g728", CodecId.G728, static (p, o) => new G728Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("real_288", CodecId.Ra_288, static (p, o) => new Ra288Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("truespeech", CodecId.Truespeech, static (p, o) => new TruespeechDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("comfortnoise", CodecId.Comfortnoise, static (p, o) => new ComfortNoiseDecoder(p, o)));
        CodecRegistry.Add(new EncoderInfo("comfortnoise", CodecId.Comfortnoise, static (p, t, o) => new ComfortNoiseEncoder(p, t, o),
            SampleFormats: [SampleFormat.S16], ChannelLayouts: [ChannelLayout.Mono]));
        CodecRegistry.Add(new DecoderInfo("speex", CodecId.Speex, static (p, o) => new SpeexDecoder(p, o)));
        RegisterSpeechC();
    }

    static partial void RegisterMiscAudio()
    {
        CodecRegistry.Add(new DecoderInfo("qdmc", CodecId.Qdmc, static (p, o) => new QdmcDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("qdm2", CodecId.Qdm2, static (p, o) => new Qdm2Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("dolby_e", CodecId.Dolby_e, static (p, o) => new DolbyEDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("s302m", CodecId.S302m, static (p, o) => new S302mDecoder(p, o)));
        RegisterMiscAudioC();
    }

    /// <summary>Codecs translated by tools/c2cs.</summary>
    static partial void RegisterSpeechC();
    static partial void RegisterMiscAudioC();
}
