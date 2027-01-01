// Port of the option parsing of libavfilter/avfilter.c and libavutil/opt.c used by filters (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Option values of one filter instance. The specification lists "name|alias=default" in C option order, separated by blanks.</summary>
public sealed partial class FilterOptions
{
    private readonly Dictionary<string, string> _alias = [];
    private readonly Dictionary<string, string> _values = [];
    private readonly List<string> _order = [];

    /// <summary>What the C library declares for a filter with a specification in words: it checks every value and converts numbers.</summary>
    private readonly FilterOptions? _check;

    internal FilterOptions(string spec, FilterSpec? declared) : this(spec) => _check = declared is null ? null : new(declared);

    public FilterOptions(string spec)
    {
        foreach (var item in spec.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = item.IndexOf('=');
            var names = (eq < 0 ? item : item[..eq]).Split('|');
            foreach (var n in names) _alias[n] = names[0];
            _order.Add(names[0]);
            if (eq >= 0) _values[names[0]] = item[(eq + 1)..];
        }
    }

    /// <summary>av_get_token: reads up to one of <paramref name="term"/>, resolving quotes and backslashes and trimming blanks.</summary>
    public static string GetToken(string s, ref int pos, string term)
    {
        while (pos < s.Length && s[pos] is ' ' or '\n' or '\t' or '\r') pos++;
        var sb = new StringBuilder();
        int keep = 0;
        while (pos < s.Length && !term.Contains(s[pos]))
        {
            char c = s[pos++];
            if (c == '\\' && pos < s.Length)
            {
                sb.Append(s[pos++]);
                keep = sb.Length;
            }
            else if (c == '\'')
            {
                while (pos < s.Length && s[pos] != '\'') sb.Append(s[pos++]);
                if (pos < s.Length) { pos++; keep = sb.Length; }
            }
            else sb.Append(c);
        }
        while (sb.Length > keep && sb[^1] is ' ' or '\n' or '\t' or '\r') sb.Length--;
        return sb.ToString();
    }

    /// <summary>ff_filter_opt_parse followed by av_opt_set_dict.</summary>
    public void Parse(string filter, string args)
    {
        int pos = 0, positional = 0;
        while (pos < args.Length)
        {
            int p = pos;
            while (p < args.Length && args[p] is ' ' or '\n' or '\t' or '\r') p++;
            int ks = p;
            while (p < args.Length && (char.IsAsciiLetterOrDigit(args[p]) || args[p] is '-' or '_' or '/' or '.')) p++;
            int ke = p;
            while (p < args.Length && args[p] is ' ' or '\n' or '\t' or '\r') p++;
            string key;
            if (p < args.Length && args[p] == '=')
            {
                key = args[ks..ke];
                pos = p + 1;
                positional = int.MaxValue;
            }
            else if (positional < _order.Count) key = _order[positional++];
            else throw SharpFFException.InvalidArgument($"{filter}: No option name near '{args[pos..]}'");
            string value = GetToken(args, ref pos, ":");
            if (pos < args.Length) pos++;
            Set(filter, key, value);
        }
    }

    public void Set(string filter, string key, string value)
    {
        if (!_alias.TryGetValue(key, out var name))
        {
            // filter_opt_apply of fftools: "/option=file"
            if (!key.StartsWith('/') || !_alias.TryGetValue(key[1..], out name)) throw new SharpFFException(ErrorCode.OptionNotFound, $"Option '{key}' not found in filter '{filter}'");
            try { value = File.ReadAllText(value); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { throw new SharpFFException(ErrorCode.IO, $"Error loading value for option '{name}' from file '{value}'"); }
        }
        _check?.TrySet(name, value);
        if (Spec is not null) Convert(name, value);
        _values[name] = value;
    }

    public bool TrySet(string key, string value)
    {
        if (!_alias.TryGetValue(key, out var name)) return false;
        if (Spec is not null) Convert(name, value);
        _values[name] = value;
        return true;
    }

    /// <summary>Takes back the value of an option that had none.</summary>
    internal void Unset(string key)
    {
        if (_alias.TryGetValue(key, out var name)) _values.Remove(name);
    }

    /// <summary>All values that are set, in option order.</summary>
    public IEnumerable<(string Name, string Value)> Values => _order.Where(_values.ContainsKey).Select(k => (k, _values[k]));
    public bool IsKnown(string key) => _alias.ContainsKey(key);
    public bool Has(string name) => _values.ContainsKey(name);
    public string? Get(string name) => _values.TryGetValue(name, out var v) || _alias.TryGetValue(name, out var n) && _values.TryGetValue(n, out v) ? v : null;
    public string Str(string name) => Get(name) ?? "";
    public uint Color(string name) => ParseUtils.Color(Str(name));
    public Rational Rate(string name) => ParseUtils.VideoRate(Str(name));
    public Rational Ratio(string name) => ParseUtils.Ratio(Str(name), int.MaxValue);
    public long Duration(string name, long def) => _values.TryGetValue(name, out var v) ? ParseUtils.Duration(v) : def;

    private bool Checked(string name, out double v)
    {
        v = 0;
        return _check is { } c && c._alias.TryGetValue(name, out var n) && c._given.Contains(n) && c._numbers.TryGetValue(n, out v);
    }

    public bool Bool(string name) => Checked(name, out double d) ? d != 0 : Str(name) switch
    {
        "1" or "true" or "y" or "yes" or "enable" or "enabled" or "on" => true,
        "0" or "false" or "n" or "no" or "disable" or "disabled" or "off" or "" => false,
        var s => Expr.Parse(s).Eval() != 0,
    };

    /// <summary>A number, an expression or one of the named constants.</summary>
    public double Double(string name, double min = double.NegativeInfinity, double max = double.PositiveInfinity, params (string Name, int Value)[] consts)
    {
        if (Checked(name, out double known)) return known;
        string s = Str(name);
        foreach (var (n, v) in consts) if (n == s) return v;
        double d = Expr.Parse(s, consts.Select(static c => c.Name).ToArray()).Eval(consts.Select(static c => (double)c.Value).ToArray());
        return d >= min && d <= max ? d : throw SharpFFException.OutOfRange($"Value {s} for parameter '{name}' out of range [{min} - {max}]");
    }

    public int Int(string name, int min = int.MinValue, int max = int.MaxValue, params (string Name, int Value)[] consts) =>
        (int)Math.Round(Double(name, min, max, consts), MidpointRounding.ToEven);

    public long Long(string name, long def)
    {
        if (!_values.TryGetValue(name, out var s)) return def;
        return long.TryParse(s, out long v) ? v : (long)Math.Round(Checked(name, out double d) ? d : Expr.Parse(s).Eval());
    }

    /// <summary>AV_OPT_TYPE_FLAGS: "a+b-c" or a number.</summary>
    public int Flags(string name, params (string Name, int Value)[] consts)
    {
        int r = 0;
        foreach (var part in Str(name).Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            int i = Array.FindIndex(consts, c => c.Name == part);
            r |= i >= 0 ? consts[i].Value : (int)Expr.Parse(part).Eval();
        }
        return r;
    }
}
