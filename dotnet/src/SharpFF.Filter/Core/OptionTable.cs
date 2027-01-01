// Port of the string conversion of libavutil/opt.c for the options listed in FilterTables.g.cs (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>What the C library declares about a filter: options with type, range, default and constants, flags and pixel formats.</summary>
internal sealed class FilterSpec
{
    public enum OptionType { Flags = 1, Int, Int64, Double, Float, String, Rational, Binary, Dict, UInt64, ImageSize = 12, PixelFormat, SampleFormat, VideoRate, Duration, Color, Bool, ChannelLayout, UInt }

    public sealed record Option(string Name, string Canonical, OptionType Type, bool IsArray, bool Runtime, double Min, double Max, string Unit, string? Default);

    public string Flags = "";
    public int[]? PixelFormats;
    public readonly List<Option> Options = [];
    public readonly Dictionary<(string Unit, string Name), long> Constants = [];

    private static readonly Dictionary<string, string> s_filters = Lines(FilterTables.Filters + "\n" + IndependentFilterTables.Filters), s_lists = Lines(FilterTables.Lists);
    private static readonly Dictionary<string, FilterSpec> s_cache = [];

    private static Dictionary<string, string> Lines(string s)
    {
        var d = new Dictionary<string, string>();
        foreach (var l in s.Split('\n'))
            if (l.IndexOf('\t') is > 0 and var t) d.Add(l[..t], l[(t + 1)..].TrimEnd('\r'));
        return d;
    }

    /// <summary>More descriptions. Those of the GPL package replace the ones of the independent implementations.</summary>
    public static void AddTables(string filters, string lists)
    {
        lock (s_cache)
        {
            foreach (var (k, v) in Lines(filters)) s_filters[k] = v;
            foreach (var (k, v) in Lines(lists)) s_lists[k] = v;
            s_cache.Clear();
        }
    }

    private static int[] Numbers(string s) => [.. s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static x => int.Parse(x, CultureInfo.InvariantCulture))];

    /// <summary>One of the format arrays of the C sources: "file.array".</summary>
    public static int[] List(string name)
    {
        lock (s_cache) return Numbers(s_lists[name]);
    }

    public static FilterSpec Get(string filter)
    {
        lock (s_cache)
        {
            if (s_cache.TryGetValue(filter, out var r)) return r;
            return s_cache[filter] = Parse(s_filters[filter]);
        }
    }

    public static FilterSpec? Find(string filter)
    {
        lock (s_cache) return s_filters.ContainsKey(filter) ? Get(filter) : null;
    }

    private static FilterSpec Parse(string line)
    {
        var f = line.Split('\t');
        var r = new FilterSpec { Flags = f[0] };
        if (f.Length > 1 && f[1].Length > 0) r.PixelFormats = Numbers(f[1]);
        foreach (var o in f.Skip(2))
        {
            if (o[0] == ':')
            {
                var c = o[1..].Split(',');
                r.Constants[(c[0], c[1])] = long.Parse(c[2], CultureInfo.InvariantCulture);
                continue;
            }
            var p = o.Split(',', 8);
            int type = int.Parse(p[2], CultureInfo.InvariantCulture);
            r.Options.Add(new(p[0], p[1].Length > 0 ? p[1] : p[0], (OptionType)(type % 100), type >= 100, p[3] == "T", double.Parse(p[4], CultureInfo.InvariantCulture), double.Parse(p[5], CultureInfo.InvariantCulture),
                p[6], p[7] == "\u0001" ? null : p[7]));
        }
        return r;
    }
}

public sealed partial class FilterOptions
{
    internal FilterSpec? Spec { get; }
    private readonly Dictionary<string, FilterSpec.Option> _defs = [];
    private readonly Dictionary<string, double> _numbers = [];
    private readonly HashSet<string> _given = [];

    internal FilterOptions(FilterSpec spec)
    {
        Spec = spec;
        foreach (var o in spec.Options)
        {
            _alias[o.Name] = o.Canonical;
            if (o.Name != o.Canonical) continue;
            _order.Add(o.Name);
            _defs[o.Name] = o;
            if (o.Default is not { } d) continue;
            _values[o.Name] = d;
            if (IsNumeric(o.Type) && !o.IsArray) _numbers[o.Name] = double.Parse(d, CultureInfo.InvariantCulture);
        }
        // positional arguments skip an alias that directly follows its option
        _order.Clear();
        string last = "";
        foreach (var o in spec.Options)
        {
            if (o.Canonical != last) _order.Add(o.Name);
            last = o.Canonical;
        }
        _alias["enable"] = "enable";
        _order.Add("enable");
    }

    private static bool IsNumeric(FilterSpec.OptionType t) => t is FilterSpec.OptionType.Flags or FilterSpec.OptionType.Int or FilterSpec.OptionType.Int64 or FilterSpec.OptionType.UInt64 or FilterSpec.OptionType.UInt
        or FilterSpec.OptionType.Double or FilterSpec.OptionType.Float or FilterSpec.OptionType.Bool or FilterSpec.OptionType.Duration or FilterSpec.OptionType.Rational;

    /// <summary>The user gave the option a value.</summary>
    public bool Given(string name) => _given.Contains(name);
    /// <summary>The option may be changed while the filter runs.</summary>
    public bool IsRuntime(string name) => _alias.TryGetValue(name, out var n) && _defs.TryGetValue(n, out var o) && o.Runtime;

    /// <summary>ff_filter_process_command: sets an option that may change at run time.</summary>
    internal bool SetRuntime(string filter, string key, string value)
    {
        if (!IsRuntime(key)) return false;
        Set(filter, key, value);
        return true;
    }

    public void SetValue(string name, double v) => _numbers[name] = v;

    /// <summary>av_opt_set for an option of the table: checks and converts the value at once.</summary>
    private void Convert(string name, string value)
    {
        _given.Add(name);
        if (!_defs.TryGetValue(name, out var o) || o.IsArray || !IsNumeric(o.Type)) return;
        _numbers[name] = o.Type switch
        {
            FilterSpec.OptionType.Bool => ToBool(o, value),
            FilterSpec.OptionType.Duration => Check(o, ParseUtils.Duration(value), value),
            FilterSpec.OptionType.Flags => ToFlags(o, value),
            FilterSpec.OptionType.Rational => ToRational(o, value),
            _ => Check(o, Evaluate(o, value), value),
        };
    }

    private static double Check(FilterSpec.Option o, double d, string s) =>
        d >= o.Min && d <= o.Max ? d : throw SharpFFException.OutOfRange($"Value {s} for parameter '{o.Name}' out of range [{o.Min} - {o.Max}]");

    private static double ToBool(FilterSpec.Option o, string v)
    {
        int n = v.ToLowerInvariant() switch
        {
            "auto" => -1,
            "true" or "y" or "yes" or "enable" or "enabled" or "on" => 1,
            "false" or "n" or "no" or "disable" or "disabled" or "off" => 0,
            _ => int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int i) ? i : int.MinValue,
        };
        return n >= o.Min && n <= o.Max ? n : throw SharpFFException.InvalidArgument($"Unable to parse \"{o.Name}\" option value \"{v}\" as boolean");
    }

    private double ToRational(FilterSpec.Option o, string v)
    {
        int at = v.AsSpan().IndexOfAny(':', '/');
        if (at > 0 && int.TryParse(v.AsSpan(0, at), out int n) && int.TryParse(v.AsSpan(at + 1), out int d)) return Check(o, (double)n / d, v);
        return Check(o, Evaluate(o, v), v);
    }

    private double Evaluate(FilterSpec.Option o, string v)
    {
        if (o.Unit.Length > 0 && Spec!.Constants.TryGetValue((o.Unit, v), out long c)) return c;
        var names = new List<string>();
        var values = new List<double>();
        if (o.Unit.Length > 0)
            foreach (var (k, x) in Spec!.Constants)
                if (k.Unit == o.Unit)
                {
                    names.Add(k.Name);
                    values.Add(x);
                }
        names.AddRange(["default", "max", "min", "none", "all"]);
        values.AddRange([o.Type is FilterSpec.OptionType.Duration || o.Default is not { } def ? 0 : double.Parse(def, CultureInfo.InvariantCulture), o.Max, o.Min, 0, -1]);
        return Expr.Parse(v, names.ToArray()).Eval(values.ToArray());
    }

    private double ToFlags(FilterSpec.Option o, string v)
    {
        uint r = (uint)(long)_numbers.GetValueOrDefault(o.Name);
        int p = 0;
        do
        {
            char cmd = '\0';
            if (p < v.Length && v[p] is '+' or '-') cmd = v[p++];
            int e = p;
            while (e < v.Length && v[e] is not ('+' or '-')) e++;
            double d = Evaluate(o, v[p..e]);
            if (d % 1 != 0 || d is < int.MinValue or > uint.MaxValue) throw SharpFFException.InvalidArgument($"Value {v} for parameter '{o.Name}' is not a valid set of 32bit integer flags");
            uint x = (uint)(long)d;
            r = cmd == '+' ? r | x : cmd == '-' ? r & ~x : x;
            p = e;
        } while (p < v.Length);
        return r;
    }

    /// <summary>The value of a numeric option of the table.</summary>
    public double Number(string name) => _numbers.TryGetValue(name, out double d) ? d : _alias.TryGetValue(name, out var n) && n != name ? Number(n) : 0;
    public int I(string name) => (int)(long)Math.Round(Number(name), MidpointRounding.ToEven);
    public long L(string name) => _values.TryGetValue(name, out var v) && long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l) && !IsDuration(name) ? l : (long)Math.Round(Number(name), MidpointRounding.ToEven);
    private bool IsDuration(string name) => _defs.TryGetValue(name, out var o) && o.Type == FilterSpec.OptionType.Duration;
    public bool B(string name) => Number(name) != 0;
    public float F(string name) => (float)Number(name);
    public double D(string name) => Number(name);
    /// <summary>A pixel format option.</summary>
    public PixelFormat Format(string name) => Get(name) is not { } s ? PixelFormat.None : int.TryParse(s, out int n) ? (PixelFormat)n
        : PixelFormats.FromName(s) is not PixelFormat.None and var f ? f : throw SharpFFException.InvalidArgument($"Unable to parse option value \"{s}\" as pixel format");
    public (int Width, int Height) Size(string name) => Get(name) is { Length: > 0 } s && s != "none" ? ParseUtils.VideoSize(s) : (0, 0);
}
