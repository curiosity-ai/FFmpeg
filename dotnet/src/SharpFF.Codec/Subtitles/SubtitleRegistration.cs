using SharpFF.Codec.Subtitles;

namespace SharpFF.Codec;

internal static partial class Registration
{
    /// <summary>Order: the first codec of an id is its default, like in allcodecs.c.</summary>
    internal static void RegisterSubtitleCodecs()
    {
        SubtitleRegistry.Add("ssa", CodecId.Ass, static (p, o) => new AssDecoder(p, o));
        SubtitleRegistry.Add("ass", CodecId.Ass, static (p, o) => new AssDecoder(p, o));
        SubtitleRegistry.Add("cc_dec", CodecId.Eia_608, static (p, o) => new ClosedCaptionDecoder(p, o));
        SubtitleRegistry.Add("dvbsub", CodecId.Dvb_subtitle, static (p, o) => new DvbSubtitleDecoder(p, o));
        SubtitleRegistry.Add("dvdsub", CodecId.Dvd_subtitle, static (p, o) => new DvdSubtitleDecoder(p, o));
        SubtitleRegistry.Add("jacosub", CodecId.Jacosub, static (p, o) => new JacosubDecoder(p, o));
        SubtitleRegistry.Add("microdvd", CodecId.Microdvd, static (p, o) => new MicroDvdDecoder(p, o));
        SubtitleRegistry.Add("mov_text", CodecId.Mov_text, static (p, o) => new MovTextDecoder(p, o));
        SubtitleRegistry.Add("mpl2", CodecId.Mpl2, static (p, o) => new Mpl2Decoder(p, o));
        SubtitleRegistry.Add("pgssub", CodecId.Hdmv_pgs_subtitle, static (p, o) => new PgsDecoder(p, o));
        SubtitleRegistry.Add("pjs", CodecId.Pjs, static (p, o) => new TextDecoder(p, o, '|'));
        SubtitleRegistry.Add("realtext", CodecId.Realtext, static (p, o) => new RealTextDecoder(p, o));
        SubtitleRegistry.Add("sami", CodecId.Sami, static (p, o) => new SamiDecoder(p, o));
        SubtitleRegistry.Add("srt", CodecId.Subrip, static (p, o) => new SrtDecoder(p, o));
        SubtitleRegistry.Add("stl", CodecId.Stl, static (p, o) => new TextDecoder(p, o, '|'));
        SubtitleRegistry.Add("subrip", CodecId.Subrip, static (p, o) => new SrtDecoder(p, o));
        SubtitleRegistry.Add("subviewer", CodecId.Subviewer, static (p, o) => new SubViewerDecoder(p, o));
        SubtitleRegistry.Add("subviewer1", CodecId.Subviewer1, static (p, o) => new TextDecoder(p, o, '|'));
        SubtitleRegistry.Add("text", CodecId.Text, static (p, o) => new TextDecoder(p, o));
        SubtitleRegistry.Add("vplayer", CodecId.Vplayer, static (p, o) => new TextDecoder(p, o, '|'));
        SubtitleRegistry.Add("webvtt", CodecId.Webvtt, static (p, o) => new WebVttDecoder(p, o));
        SubtitleRegistry.Add("xsub", CodecId.Xsub, static (p, o) => new XsubDecoder(p, o));

        SubtitleRegistry.Add("ssa", CodecId.Ass, static (p, h, o) => new AssEncoder(p, h));
        SubtitleRegistry.Add("ass", CodecId.Ass, static (p, h, o) => new AssEncoder(p, h));
        SubtitleRegistry.Add("dvbsub", CodecId.Dvb_subtitle, static (p, h, o) => new DvbSubtitleEncoder(p, o));
        SubtitleRegistry.Add("dvdsub", CodecId.Dvd_subtitle, static (p, h, o) => new DvdSubtitleEncoder(p, o));
        SubtitleRegistry.Add("mov_text", CodecId.Mov_text, static (p, h, o) => new MovTextEncoder(p, h, o));
        SubtitleRegistry.Add("srt", CodecId.Subrip, static (p, h, o) => new SrtEncoder(p, h));
        SubtitleRegistry.Add("subrip", CodecId.Subrip, static (p, h, o) => new SrtEncoder(p, h));
        SubtitleRegistry.Add("text", CodecId.Text, static (p, h, o) => new TextEncoder(p, h));
        SubtitleRegistry.Add("ttml", CodecId.Ttml, static (p, h, o) => new TtmlEncoder(p, h));
        SubtitleRegistry.Add("webvtt", CodecId.Webvtt, static (p, h, o) => new WebVttEncoder(p, h));
        SubtitleRegistry.Add("xsub", CodecId.Xsub, static (p, h, o) => new XsubEncoder(p));
    }

    static partial void ParseSubtitles() => ParserRegistry.Add(CodecId.Dvb_subtitle, static () => new DvbSubParser());
}
