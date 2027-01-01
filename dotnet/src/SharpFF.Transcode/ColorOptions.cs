// Port of the colour options of libavcodec/options_table.h (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>-color_primaries, -color_trc, -colorspace, -color_range, -chroma_sample_location and -alpha_mode, for decoders and encoders.</summary>
internal static class ColorOptions
{
    public static readonly string[] Names = ["color_primaries", "color_trc", "colorspace", "color_range", "chroma_sample_location", "alpha_mode"];

    // position = value; several names of one value are separated by |
    private static readonly string[] s_primaries = ["", "bt709", "unknown|unspecified", "", "bt470m", "bt470bg", "smpte170m", "smpte240m", "film", "bt2020",
        "smpte428|smpte428_1", "smpte431", "smpte432", "", "", "", "", "", "", "", "", "", "jedec-p22|ebu3213"];
    private static readonly string[] s_transfers = ["", "bt709", "unknown|unspecified", "", "gamma22|bt470m", "gamma28|bt470bg", "smpte170m", "smpte240m", "linear", "log100|log",
        "log316|log_sqrt", "iec61966-2-4|iec61966_2_4", "bt1361e|bt1361", "iec61966-2-1|iec61966_2_1", "bt2020-10|bt2020_10bit", "bt2020-12|bt2020_12bit",
        "smpte2084", "smpte428|smpte428_1", "arib-std-b67"];
    private static readonly string[] s_spaces = ["rgb", "bt709", "unknown|unspecified", "", "fcc", "bt470bg", "smpte170m", "smpte240m", "ycgco|ycocg", "bt2020nc|bt2020_ncl",
        "bt2020c|bt2020_cl", "smpte2085", "chroma-derived-nc", "chroma-derived-c", "ictcp", "ipt-c2", "ycgco-re", "ycgco-ro"];
    private static readonly string[] s_ranges = ["unknown|unspecified", "tv|mpeg|limited", "pc|jpeg|full"];
    private static readonly string[] s_locations = ["unknown|unspecified", "left", "center", "topleft", "top", "bottomleft", "bottom"];

    private static readonly string[] s_alphaModes = ["unknown|unspecified", "premultiplied", "straight"];

    /// <summary>The value of one of the options, null if it is not set.</summary>
    public static int? Get(CodecOptions options, string name)
    {
        if (!options.TryGetValue(name, out string? text)) return null;
        var (names, min) = name switch
        {
            "color_primaries" => (s_primaries, 1),
            "color_trc" => (s_transfers, 1),
            "colorspace" => (s_spaces, 0),
            "color_range" => (s_ranges, 0),
            "alpha_mode" => (s_alphaModes, 0),
            _ => (s_locations, 0),
        };
        for (int i = 0; i < names.Length; i++)
            if (text.Length > 0 && names[i].Split('|').Contains(text)) return i;
        if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v))
            throw SharpFFException.InvalidArgument($"Error setting option {name} to value {text}.");
        if (v < min) throw SharpFFException.OutOfRange($"Value {text} for parameter '{name}' out of range [{min} - {int.MaxValue}]");
        return v;
    }

    /// <summary>Puts the options of a decoder into its parameters, where the values of the container would be.</summary>
    public static CodecParameters Apply(CodecParameters par, CodecOptions options)
    {
        if (par.CodecType != MediaType.Video || !Array.Exists(Names, options.ContainsKey)) return par;
        par = par.Clone();
        ApplyTags(par, options);
        if (Get(options, "colorspace") is { } s) par.ColorSpace = s;
        if (Get(options, "color_range") is { } r) par.ColorRange = (ColorRange)r;
        if (Get(options, "chroma_sample_location") is { } l) par.ChromaLocation = l;
        if (Get(options, "alpha_mode") is { } a) par.AlphaMode = a;
        return par;
    }

    /// <summary>Primaries and transfer characteristics, which no filter negotiates.</summary>
    public static void ApplyTags(CodecParameters par, CodecOptions options)
    {
        if (Get(options, "color_primaries") is { } p) par.ColorPrimaries = p;
        if (Get(options, "color_trc") is { } t) par.ColorTransfer = t;
    }
}
