using SharpFF.Codec;

namespace SharpFF.Format;

internal static partial class Registration
{
    static partial void RegisterOgg()
    {
        FormatRegistry.Add(new DemuxerInfo("ogg", "ogg", Ogg.OggDemuxer.Probe, static () => new Ogg.OggDemuxer()));
        FormatRegistry.Add(new MuxerInfo("ogg", "ogg", CodecId.Theora, CodecId.Flac, static () => new Ogg.OggMuxer(true)));
        FormatRegistry.Add(new MuxerInfo("oga", "oga", CodecId.None, CodecId.Flac, static () => new Ogg.OggMuxer(false)));
        FormatRegistry.Add(new MuxerInfo("ogv", "ogv", CodecId.Vp8, CodecId.Flac, static () => new Ogg.OggMuxer(true)));
        FormatRegistry.Add(new MuxerInfo("spx", "spx", CodecId.None, CodecId.Speex, static () => new Ogg.OggMuxer(false)));
        FormatRegistry.Add(new MuxerInfo("opus", "opus", CodecId.None, CodecId.Opus, static () => new Ogg.OggMuxer(false)));
    }
}
