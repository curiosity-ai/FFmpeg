// Port of the codec checks of init_muxer in libavformat/mux.c, with the FF_OFMT_FLAG_* of the muxers (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>FF_OFMT_FLAG_MAX_ONE_OF_EACH and FF_OFMT_FLAG_ONLY_DEFAULT_CODECS.</summary>
internal static class StreamLimits
{
    private static readonly HashSet<string> s_one =
    [
        "a64", "amr", "ast", "au", "avm2", "caf", "ircam", "iterm2", "ivf", "latm", "lrc", "oma", "rso", "film_cpk", "smjpeg", "sox", "spdif", "srt", "swf", "w64",
        "wav", "yuv4mpegpipe",
    ];

    private static readonly HashSet<string> s_default = ["dv", "jpeg_mpf", "mpjpeg"];

    private static readonly HashSet<string> s_both =
    [
        "ac3", "ac4", "adts", "adx", "aea", "alp", "amv", "apm", "apng", "aptx", "aptx_hd", "apv", "argo_asf", "argo_cvg", "ass", "astc", "avs2", "avs3", "bit",
        "cavsvideo", "codec2", "codec2raw", "daud", "dfpwm", "dirac", "dnxhd", "dts", "eac3", "evc", "filmstrip", "fits", "g722", "g723_1", "g726", "g726le", "gif",
        "gsm", "h261", "h263", "h264", "hevc", "ilbc", "jacosub", "ktx", "kvag", "lc3", "lcevc", "m4v", "microdvd", "mjpeg", "mlp", "mmf", "mp2", "mpeg1video",
        "mpeg2video", "obu", "alaw", "mulaw", "vidc", "f64be", "f64le", "f32be", "f32le", "s32be", "s32le", "s24be", "s24le", "s16be", "s16le", "s8", "u32be", "u32le",
        "u24be", "u24le", "u16be", "u16le", "u8", "pdv", "rcwt", "roq", "sbc", "scc", "sup", "truehd", "tta", "ttml", "vc1", "vc1test", "vvc", "webp", "webvtt", "wsaud",
        "wv",
    ];

    public static void Check(MuxerInfo info, CodecParameters par, Dictionary<MediaType, int> count)
    {
        bool both = s_both.Contains(info.Name), one = both || s_one.Contains(info.Name), only = both || s_default.Contains(info.Name);
        if (!one && !only) return;
        var codec = par.CodecType switch { MediaType.Video => info.VideoCodec, MediaType.Audio => info.AudioCodec, MediaType.Subtitle => info.SubtitleCodec, _ => CodecId.None };
        int n = count[par.CodecType] = count.GetValueOrDefault(par.CodecType) + 1;
        if (only && codec != CodecId.None && par.CodecId != codec)
            throw SharpFFException.InvalidArgument($"{info.Name} muxer supports only codec {CodecDescriptors.GetName(codec)} for type {par.CodecType.ToString().ToLowerInvariant()}");
        if (codec == CodecId.None || one && n > 1)
            throw SharpFFException.InvalidArgument($"{info.Name} muxer does not support {(codec == CodecId.None ? "any" : "more than one")} stream of type {par.CodecType.ToString().ToLowerInvariant()}");
    }
}
