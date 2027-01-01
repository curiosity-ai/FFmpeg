// Port of the checks of set_string_number, set_string_bool and write_number of libavutil/opt.c (LGPL-2.1-or-later).
using System.Collections.Concurrent;
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>Checks the options of a format before it is opened: C refuses a value that is no number or outside of the limits, also when the option is not used afterwards.</summary>
internal static partial class OptionLimits
{
    private readonly record struct Limit(double Min, double Max, string[] Names, bool Bool);

    private static readonly Dictionary<string, Limit> s_common = Read(Common);
    private static readonly ConcurrentDictionary<(string Format, bool Muxer), Dictionary<string, Limit>> s_private = [];

    /// <summary>The booleans whose lowest value is -1, which the help text does not show.</summary>
    private static readonly HashSet<string> s_auto =
        ["http_multiple", "http_seekable", "mpegts_copyts", "mpegts_m2ts_mode", "scan_all_pmts", "use_editlist", "use_odml", "write_btrt", "write_prft", "write_tmcd"];

    public static void Check(CodecOptions options, string format, bool muxer)
    {
        if (options.Count == 0) return;
        if (!muxer)
        {
            if (options.TryGetValue("video_size", out var size))
            {
                if (size == "none") options.Remove("video_size");
                else ParseUtils.VideoSize(size);
            }
            if (options.TryGetValue("stride", out var stride) && stride.Length > 0)
                foreach (string part in stride.Split('|', ',')) Check("stride", part, s_stride);
            CheckRatio(options, "subfps", int.MaxValue);
        }
        else if (format == "apng") CheckRatio(options, "final_delay", 65535);
        var limits = s_private.GetOrAdd((format, muxer), static k => Find(k.Format, k.Muxer ? MuxersTable() : DemuxersTable()));
        List<(string, string)>? plain = null;
        foreach (var (name, value) in options)
            if ((limits.TryGetValue(name, out var limit) || s_common.TryGetValue(name, out limit)) && Check(name, value, limit) is { } number && number != value)
                (plain ??= []).Add((name, number));
        if (plain is not null) foreach (var (name, number) in plain) options[name] = number;
    }

    private static readonly Limit s_stride = new(0, int.MaxValue, [], false);

    private static void CheckRatio(CodecOptions options, string name, int max)
    {
        if (options.TryGetValue(name, out var value) && ParseUtils.Ratio(value, int.MaxValue) is var r && !(r.ToDouble() >= 0 && r.ToDouble() <= max))
            throw SharpFFException.OutOfRange($"Value {value} for parameter '{name}' out of range [0 - {max}]");
    }

    /// <summary>Returns the value, as a number when it is a word that every option knows.</summary>
    private static string Check(string name, string value, in Limit limit)
    {
        if (limit.Bool)
        {
            string? number = value.ToLowerInvariant() switch
            {
                "auto" or "-1" when s_auto.Contains(name) => "-1",
                "true" or "y" or "yes" or "enable" or "enabled" or "on" => "1",
                "false" or "n" or "no" or "disable" or "disabled" or "off" or "" => "0",
                _ => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int b) && b is 0 or 1 ? value : null,
            };
            return number ?? throw SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{value}\" as boolean");
        }
        if (value is "max" && limit.Max is var max) return double.IsInfinity(max) ? "9223372036854775807" : max.ToString("F0", CultureInfo.InvariantCulture);
        if (value is "min" && limit.Min is var min) return double.IsInfinity(min) ? "-9223372036854775808" : min.ToString("F0", CultureInfo.InvariantCulture);
        if (limit.Names.Contains(value)) return value;
        Expr e;
        try { e = Expr.Parse(value, limit.Names); }
        catch (SharpFFException) { throw SharpFFException.InvalidArgument($"Unable to parse \"{name}\" option value \"{value}\""); }
        for (int i = 0; i < limit.Names.Length; i++) if (e.UsesConstant(i)) return value;
        double v = e.Eval(new double[limit.Names.Length]);
        if (!(v >= limit.Min && v <= limit.Max)) throw SharpFFException.OutOfRange($"Value {value} for parameter '{name}' out of range [{limit.Min} - {limit.Max}]");
        return value;
    }

    private static Dictionary<string, Limit> Find(string format, (string Names, string Options)[] table)
    {
        var names = format.Split(',');
        foreach (var (formats, options) in table)
            if (formats.Split(',').Intersect(names).Any()) return Read(options);
        return [];
    }

    /// <summary>"name:b" for a boolean, else "name:min:max:constant|constant"; what is missing at the end or empty has no limit.</summary>
    private static Dictionary<string, Limit> Read(string options)
    {
        var d = new Dictionary<string, Limit>();
        foreach (string o in options.Split(' '))
        {
            var p = o.Split(':');
            string At(int i) => i < p.Length ? p[i] : "";
            double Number(int i, double none) => At(i) is { Length: > 0 } s ? double.Parse(s, CultureInfo.InvariantCulture) : none;
            bool isBool = At(1) == "b";
            d[p[0]] = isBool ? new(0, 0, [], true)
                : new(Number(1, double.NegativeInfinity), Number(2, double.PositiveInfinity), [.. At(3).Split('|', StringSplitOptions.RemoveEmptyEntries), "default", "max", "min", "none", "all"], false);
        }
        return d;
    }
}
