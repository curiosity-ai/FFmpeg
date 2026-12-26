using SharpFF.Codec.Games;
using SharpFF.Codec.MiscVideo;
namespace SharpFF.Codec;

internal static partial class Registration
{
    static partial void RegisterGames()
    {
        CodecRegistry.Add(new DecoderInfo("4xm", CodecId._4xm, static (p, o) => new FourXmDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("binkvideo", CodecId.Binkvideo, static (p, o) => new BinkVideoDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("bmv_video", CodecId.Bmv_video, static (p, o) => new BmvVideoDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("cdxl", CodecId.Cdxl, static (p, o) => new CdxlDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("dxa", CodecId.Dxa, static (p, o) => new DxaDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("eamad", CodecId.Mad, static (p, o) => new EaMadDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("eatgq", CodecId.Tgq, static (p, o) => new EaTgqDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("eatgv", CodecId.Tgv, static (p, o) => new EaTgvDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("eatqi", CodecId.Tqi, static (p, o) => new EaTqiDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("escape130", CodecId.Escape130, static (p, o) => new Escape130Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("fmvc", CodecId.Fmvc, static (p, o) => new FmvcDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("jv", CodecId.Jv, static (p, o) => new JvDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("motionpixels", CodecId.Motionpixels, static (p, o) => new MotionPixelsDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("smackvid", CodecId.Smackvideo, static (p, o) => new SmackerDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("tiertexseqvideo", CodecId.Tiertexseqvideo, static (p, o) => new TiertexSeqDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("truemotion2", CodecId.Truemotion2, static (p, o) => new TrueMotion2Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("truemotion2rt", CodecId.Truemotion2rt, static (p, o) => new TrueMotion2RtDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("tscc2", CodecId.Tscc2, static (p, o) => new Tscc2Decoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("ultimotion", CodecId.Ulti, static (p, o) => new UltiDecoder(p, o)));
        CodecRegistry.Add(new DecoderInfo("yop", CodecId.Yop, static (p, o) => new YopDecoder(p, o)));
    }
}
