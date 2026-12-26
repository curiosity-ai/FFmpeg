using SharpFF.Codec;
using SharpFF.Format.Subtitles;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterSubtitles()
    {
        FormatRegistry.Add(new DemuxerInfo("aqtitle", "aqt", AqTitleDemuxer.Probe, static () => new AqTitleDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("ass", "", AssDemuxer.Probe, static () => new AssDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("dvbsub", "", DvbSubDemuxer.Probe, static () => new DvbSubDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("jacosub", "", JacosubDemuxer.Probe, static () => new JacosubDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("lrc", "", LrcDemuxer.Probe, static () => new LrcDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("microdvd", "", MicroDvdDemuxer.Probe, static () => new MicroDvdDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("mpl2", "txt,mpl2", Mpl2Demuxer.Probe, static () => new Mpl2Demuxer()));
        FormatRegistry.Add(new DemuxerInfo("mpsub", "sub", MpSubDemuxer.Probe, static () => new MpSubDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("pjs", "pjs", PjsDemuxer.Probe, static () => new PjsDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("rcwt", "", RcwtDemuxer.Probe, static () => new RcwtDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("realtext", "rt", RealTextDemuxer.Probe, static () => new RealTextDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("sami", "smi,sami", SamiDemuxer.Probe, static () => new SamiDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("scc", "scc", SccDemuxer.Probe, static () => new SccDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("srt", "", SrtDemuxer.Probe, static () => new SrtDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("stl", "stl", StlDemuxer.Probe, static () => new StlDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("subviewer1", "sub", SubViewer1Demuxer.Probe, static () => new SubViewer1Demuxer()));
        FormatRegistry.Add(new DemuxerInfo("subviewer", "sub", SubViewerDemuxer.Probe, static () => new SubViewerDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("sup", "sup", SupDemuxer.Probe, static () => new SupDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("vobsub", "idx", VobSubDemuxer.Probe, static () => new VobSubDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("vplayer", "txt", VPlayerDemuxer.Probe, static () => new VPlayerDemuxer()));
        FormatRegistry.Add(new DemuxerInfo("webvtt", "vtt,webvtt", WebVttDemuxer.Probe, static () => new WebVttDemuxer()));

        Mux("ass", "ass,ssa", CodecId.Ass, static () => new AssMuxer());
        Mux("jacosub", "jss,js", CodecId.Jacosub, static () => new JacosubMuxer());
        Mux("lrc", "lrc", CodecId.Subrip, static () => new LrcMuxer());
        Mux("microdvd", "sub", CodecId.Microdvd, static () => new MicroDvdMuxer());
        Mux("rcwt", "", CodecId.Eia_608, static () => new RcwtMuxer());
        Mux("scc", "scc", CodecId.Eia_608, static () => new SccMuxer());
        Mux("srt", "srt", CodecId.Subrip, static () => new SrtMuxer());
        Mux("sup", "sup", CodecId.Hdmv_pgs_subtitle, static () => new SupMuxer());
        Mux("ttml", "ttml", CodecId.Ttml, static () => new TtmlMuxer());
        Mux("webvtt", "vtt", CodecId.Webvtt, static () => new WebVttMuxer());
    }

    private static void Mux(string name, string extensions, CodecId codec, Func<Muxer> create) =>
        FormatRegistry.Add(new MuxerInfo(name, extensions, CodecId.None, CodecId.None, create, SubtitleCodec: codec));
}
