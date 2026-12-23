// Port of the typed option handling of libavutil/opt.c for filters listed in FilterOptionTable (LGPL-2.1-or-later).
using System.Globalization;
using System.Text.RegularExpressions;
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>AVOption: kinds are i(nt), d(ouble), f(loat), b(ool), g (flags), t (duration), s(tring) and types that are parsed as strings.</summary>
internal sealed class OptionInfo(string[] names, char kind, bool runtime, string def, double min, double max, (string, int)[] consts)
{
    public readonly string[] Names = names;
    public readonly char Kind = kind;
    public readonly bool Runtime = runtime;
    public readonly string Default = def;
    public readonly double Min = min, Max = max;
    public readonly (string Name, int Value)[] Consts = consts;
    private readonly string[] _constNames = [.. consts.Select(static c => c.Item1), "default", "max", "min", "none", "all"];

    public static OptionInfo[] ParseTable(string table)
    {
        var r = new List<OptionInfo>();
        foreach (var line in table.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\t');
            // names may contain spaces: "a=1 b c=2 "
            var consts = Regex.Matches(f[6], @"(\S.*?)=(-?\d+) ").Select(static m => (m.Groups[1].Value, (int)long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)));
            r.Add(new(f[0].Split('|'), f[1][0], f[2] == "R", f[3], double.Parse(f[4], CultureInfo.InvariantCulture), double.Parse(f[5], CultureInfo.InvariantCulture), [.. consts]));
        }
        return [.. r];
    }

    public bool IsNumber => Kind is 'i' or 'd' or 'f' or 'b' or 'g' or 't';

    /// <summary>av_opt_set for numeric types.</summary>
    public double Parse(string s)
    {
        double d;
        switch (Kind)
        {
            case 't':
                d = ParseUtils.Duration(s);
                break;
            case 'b':
                d = s switch
                {
                    "auto" => -1, "true" or "y" or "yes" or "enable" or "enabled" or "on" => 1, "false" or "n" or "no" or "disable" or "disabled" or "off" => 0, _ => ParseUtils.Number(s),
                };
                break;
            case 'g':
                long bits = 0;
                for (int p = 0; p < s.Length;)
                {
                    char op = s[p] is '+' or '-' ? s[p++] : '\0';
                    int e = p;
                    while (e < s.Length && s[e] is not ('+' or '-')) e++;
                    long v = (long)Eval(s[p..e]);
                    bits = op == '+' ? bits | v : op == '-' ? bits & ~v : v;
                    p = e;
                }
                d = bits;
                break;
            default:
                d = Eval(s);
                break;
        }
        if (Kind != 'g' && !(d >= Min && d <= Max)) throw FFmpegException.InvalidArgument($"Value {s} for parameter '{Names[0]}' out of range [{Min} - {Max}]");
        if (Kind == 'f') d = (float)d;
        return Kind is 'i' ? Math.Round(d, MidpointRounding.ToEven) : d;
    }

    private double Eval(string s)
    {
        foreach (var (n, v) in Consts) if (n == s) return v;
        var values = new double[_constNames.Length];
        for (int i = 0; i < Consts.Length; i++) values[i] = Consts[i].Value;
        double def = Default.Length > 0 && Default != s ? double.Parse(Default, CultureInfo.InvariantCulture) : 0;
        (values[^5], values[^4], values[^3], values[^2], values[^1]) = (def, Max, Min, 0, ~0);
        return Expr.Evaluate(s, _constNames, values);
    }
}

public sealed partial class FilterOptions
{
    private readonly Dictionary<string, OptionInfo> _info = [];
    private readonly Dictionary<string, double> _numbers = [];

    /// <summary>Options with types, ranges and constants.</summary>
    internal FilterOptions(OptionInfo[] table)
    {
        foreach (var o in table)
        {
            string name = o.Names[0];
            if (_alias.ContainsKey(name)) continue;
            foreach (var n in o.Names) _alias.TryAdd(n, name);
            _order.Add(name);
            _info[name] = o;
            _values[name] = o.Default;
            if (o.IsNumber) _numbers[name] = double.Parse(o.Default, CultureInfo.InvariantCulture);
        }
        _alias["enable"] = "enable";
    }

    private void SetNumber(string name, string value)
    {
        if (_info.TryGetValue(name, out var o) && o.IsNumber) _numbers[name] = o.Parse(value);
    }

    /// <summary>ff_filter_process_command: sets an option that may change at run time.</summary>
    internal bool SetRuntime(string filter, string key, string value)
    {
        if (!_alias.TryGetValue(key, out var name) || !_info.TryGetValue(name, out var o) || !o.Runtime) return false;
        Set(filter, key, value);
        return true;
    }

    // short accessors for typed options
    private double Number(string name) => _numbers.TryGetValue(name, out double v) ? v : _numbers[_alias[name]];
    public double D(string name) => Number(name);
    public float F(string name) => (float)Number(name);
    public int I(string name) => unchecked((int)(long)Number(name));
    public long L(string name) => Number(name) is var v && v >= 9.2233720368547758e18 ? long.MaxValue : (long)v;
    public bool B(string name) => Number(name) > 0;
    public void SetValue(string name, double v) => _numbers[name] = v;
}
