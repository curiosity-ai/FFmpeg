using SharpFF.Codec.Indeo;
using SharpFF.Codec.Intermediate;
using SharpFF.Codec.MiscVideo;
namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterMiscVideo()
    {
        CodecRegistry.Add(new DecoderInfo("fic", CodecId.Fic, static (p, o) => new FicDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("qdraw", CodecId.Qdraw, static (p, o) => new QuickDrawDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("xface", CodecId.Xface, static (p, o) => new XFaceDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("msrle", CodecId.Msrle, static (p, o) => new MsRleDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("escape124", CodecId.Escape124, static (p, o) => new Escape124Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("roqvideo", CodecId.Roq, static (p, o) => new RoqDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("lscr", CodecId.Lscr, static (p, o) => new LscrDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("msvideo1", CodecId.Msvideo1, static (p, o) => new MsVideo1Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("cljr", CodecId.Cljr, static (p, o) => new CljrDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("rscc", CodecId.Rscc, static (p, o) => new RsccDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("qtrle", CodecId.Qtrle, static (p, o) => new QtRleDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("cllc", CodecId.Cllc, static (p, o) => new CllcDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("hq_hqa", CodecId.Hq_hqa, static (p, o) => new HqHqaDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("hqx", CodecId.Hqx, static (p, o) => new HqxDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("notchlc", CodecId.Notchlc, static (p, o) => new NotchLcDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("aic", CodecId.Aic, static (p, o) => new AicDecoder(p, o)) { IndependentFrames = true });
        CodecRegistry.Add(new DecoderInfo("indeo3", CodecId.Indeo3, static (p, o) => new Indeo3Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("indeo4", CodecId.Indeo4, static (p, o) => new Indeo4Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("indeo5", CodecId.Indeo5, static (p, o) => new Indeo5Decoder(p, o)));
    }
}
