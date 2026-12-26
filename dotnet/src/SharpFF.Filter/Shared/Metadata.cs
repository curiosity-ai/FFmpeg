// Port of libavfilter/f_metadata.c, libavfilter/f_sidedata.c and libavfilter/f_bench.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

internal static class FrameMetadata
{
    public static string? Get(Frame f, string key)
    {
        if (f.Metadata is not { } m) return null;
        if (m.TryGetValue(key, out var v)) return v;
        foreach (var (k, w) in m) if (k.Equals(key, StringComparison.OrdinalIgnoreCase)) return w;
        return null;
    }

    /// <summary>av_dict_set with flags 0: the last entry takes the place of the one that is replaced; the new one goes to the end.</summary>
    public static void Set(Frame f, string key, string? value)
    {
        var m = f.Metadata ??= [];
        if (Get(f, key) is not null)
        {
            var l = new List<KeyValuePair<string, string>>(m);
            int i = l.FindIndex(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            l[i] = l[^1];
            l.RemoveAt(l.Count - 1);
            m.Clear();
            foreach (var (k, v) in l) m[k] = v;
        }
        if (value is not null) m[key] = value;
        if (m.Count == 0) f.Metadata = null;
    }

    /// <summary>sscanf("%f") / sscanf("%lf").</summary>
    public static bool TryNumber(string s, out double v)
    {
        v = Expr.Strtod(s, out int n);
        return n > 0;
    }
}

/// <summary>metadata and ametadata.</summary>
public sealed class MetadataFilter : Filter
{
    private int _mode, _function;
    private string? _key, _value;
    private Expr? _expr;
    private readonly double[] _vars = new double[4];
    private Stream? _file;
    private bool _direct;

    public MetadataFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);
    protected override bool GenericTimeline => true;
    protected internal override bool MetadataOnly => true;

    protected internal override void Init()
    {
        (_mode, _function, _direct) = (Options.I("mode"), Options.I("function"), Options.B("direct"));
        _key = Options.Str("key") is { Length: > 0 } k ? k : null;
        _value = Options.Str("value") is { Length: > 0 } v ? v : null;
        if (_key is null && _mode is not (3 or 4)) throw SharpFFException.InvalidArgument("Metadata key must be set");
        if (_mode is 1 or 2 && _value is null) throw SharpFFException.InvalidArgument("Missing metadata value");
        if (_function == 5)
        {
            if (Options.Str("expr") is not { Length: > 0 } e) throw SharpFFException.InvalidArgument("expr option not set");
            _expr = Expr.Parse(e, ["VALUE1", "VALUE2", "FRAMEVAL", "USERVAL"]);
        }
        if (Options.Str("file") is not { Length: > 0 } file) return;
        try { _file = file is "-" or "pipe:1" ? Console.OpenStandardOutput() : File.Create(file.StartsWith("file:", StringComparison.Ordinal) ? file[5..] : file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw SharpFFException.InvalidArgument($"Could not open {file}: {e.Message}");
        }
        if (!_direct) _file = new BufferedStream(_file, 32768);
    }

    private bool Compare(string a, string b)
    {
        switch (_function)
        {
            case 0: return a == b;
            case 1: return a.StartsWith(b, StringComparison.Ordinal);
            case 6: return a.EndsWith(b, StringComparison.Ordinal);
        }
        if (!FrameMetadata.TryNumber(a, out double x) || !FrameMetadata.TryNumber(b, out double y)) return false;
        const float eps = 1.1920929e-7f;
        float d = (float)x - (float)y;
        switch (_function)
        {
            case 2: return d < eps;
            case 3: return MathF.Abs(d) < eps;
            case 4: return (float)y - (float)x < eps;
        }
        _vars[0] = _vars[2] = x;
        _vars[1] = _vars[3] = y;
        return CMath.ToInt(_expr!.Eval(_vars)) != 0;
    }

    private void Print(string line)
    {
        if (_mode == 4 && _file is not null) _file.Write(Encoding.UTF8.GetBytes(line + "\n"));
        else Info(line);
    }

    private void PrintHeader(Frame f) =>
        Print($"frame:{In.FrameCount,-4} pts:{CFormat.Timestamp(f.Pts),-7} pts_time:{CFormat.Time(f.Pts, In.TimeBase)}");

    protected override void OnFrame(int pad, Frame f)
    {
        string? e = _key is null ? null : FrameMetadata.Get(f, _key);
        bool match = e is not null && (_value is null || Compare(e, _value));
        switch (_mode)
        {
            case 0:
                if (match) break;
                Graph.Recycle(f);
                return;
            case 1:
                if (e is null) FrameMetadata.Set(f, _key!, _value);
                break;
            case 2:
                if (e is not null) FrameMetadata.Set(f, _key!, _value);
                break;
            case 3:
                if (_key is null) f.Metadata = null;
                else if (match) FrameMetadata.Set(f, _key, null);
                break;
            case 4:
                if (_key is null)
                {
                    if (f.Metadata is not { Count: > 0 } m) break;
                    PrintHeader(f);
                    foreach (var (k, v) in m) Print($"{k}={v}");
                }
                else if (match)
                {
                    PrintHeader(f);
                    Print($"{_key}={e}");
                }
                break;
        }
        Send(0, f);
    }

    public override void Dispose() => _file?.Dispose();
}

/// <summary>sidedata and asidedata.</summary>
public sealed class SideDataFilter : Filter
{
    private bool _delete;
    private int _type;

    public SideDataFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);
    protected override bool GenericTimeline => true;
    protected internal override bool MetadataOnly => true;

    protected internal override void Init()
    {
        (_delete, _type) = (Options.I("mode") == 1, Options.I("type"));
        if (_type == -1 && !_delete) throw SharpFFException.InvalidArgument("Side data type must be set");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int at = -1;
        if (f.SideData is { } l) for (int i = 0; i < l.Count && at < 0; i++) if (l[i].Type == _type) at = i;
        if (!_delete && at < 0)
        {
            Graph.Recycle(f);
            return;
        }
        if (_delete && _type == -1) f.SideData = null;
        else if (_delete && at >= 0) for (int i = f.SideData!.Count - 1; i >= 0; i--) if (f.SideData[i].Type == _type) f.SideData.RemoveAt(i);
        Send(0, f);
    }
}

/// <summary>bench and abench.</summary>
public sealed class BenchFilter : Filter
{
    private const string Key = "lavfi.bench.start_time";
    private bool _stop;
    private long _min = long.MaxValue, _max = long.MinValue, _sum, _count;

    public BenchFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);
    protected internal override bool MetadataOnly => true;
    protected internal override void Init() => _stop = Options.I("action") == 1;

    /// <summary>av_gettime.</summary>
    internal static long Now => (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10;

    protected override void OnFrame(int pad, Frame f)
    {
        long t = Now;
        if (!_stop) FrameMetadata.Set(f, Key, t.ToString(CultureInfo.InvariantCulture));
        else
        {
            if (FrameMetadata.Get(f, Key) is { } s)
            {
                long.TryParse(s, CultureInfo.InvariantCulture, out long start);
                long d = unchecked(t - start);
                _sum = unchecked(_sum + d);
                _count++;
                (_min, _max) = (Math.Min(_min, d), Math.Max(_max, d));
                Info($"t:{CFormat.F(d / 1e6)} avg:{CFormat.F(_sum / _count / 1e6)} max:{CFormat.F(_max / 1e6)} min:{CFormat.F(_min / 1e6)}");
                FrameMetadata.Set(f, Key, null);
            }
        }
        Send(0, f);
    }
}
