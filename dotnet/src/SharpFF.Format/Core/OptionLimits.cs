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

    public static void Check(CodecOptions options, string format, bool muxer)
    {
        if (options.Count == 0) return;
        var limits = s_private.GetOrAdd((format, muxer), static k => Find(k.Format, k.Muxer ? MuxersTable() : DemuxersTable()));
        List<(string, string)>? plain = null;
        foreach (var (name, value) in options)
            if ((limits.TryGetValue(name, out var limit) || s_common.TryGetValue(name, out limit)) && Check(name, value, limit) is { } number && number != value)
                (plain ??= []).Add((name, number));
        if (plain is not null) foreach (var (name, number) in plain) options[name] = number;
    }

    /// <summary>Returns the value, as a number when it is a word that every option knows.</summary>
    private static string Check(string name, string value, in Limit limit)
    {
        if (limit.Bool)
        {
            string? number = value.ToLowerInvariant() switch
            {
                "auto" => "-1",
                "true" or "y" or "yes" or "enable" or "enabled" or "on" => "1",
                "false" or "n" or "no" or "disable" or "disabled" or "off" => "0",
                _ => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int b) && b is >= -1 and <= 1 ? value : null,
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
