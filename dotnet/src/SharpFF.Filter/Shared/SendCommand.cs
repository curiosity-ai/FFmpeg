// Port of libavfilter/f_sendcmd.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>sendcmd and asendcmd.</summary>
public sealed class SendCommandFilter : Filter
{
    private const int Enter = 1, Leave = 2, Expression = 4;
    private const string Spaces = " \f\t\n\r", Delimiters = " \f\t\n\r,;";
    private static readonly string[] s_names = ["N", "T", "PTS", "TS", "TE", "TI", "W", "H"];

    private sealed record Order(int Flags, string Target, string Name, string Arg)
    {
        public Expr? Expr;
    }

    private sealed class Interval
    {
        public long Start, End = long.MaxValue;
        public readonly List<Order> Commands = [];
        public bool Enabled;
    }

    private Interval[] _intervals = [];
    private readonly double[] _vars = new double[s_names.Length];
    private string _s = "";
    private int _p;

    public SendCommandFilter(MediaType t) => (InputTypes, OutputTypes) = ([t], [t]);
    protected internal override bool MetadataOnly => true;

    protected internal override void Init()
    {
        string text = Options.Str("commands"), file = Options.Str("filename");
        if (text.Length > 0 == file.Length > 0) throw SharpFFException.InvalidArgument("One and only one of the filename or commands options must be specified");
        if (file.Length > 0)
            try { text = File.ReadAllText(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw SharpFFException.InvalidArgument($"{file}: {e.Message}"); }
        int nul = text.IndexOf('\0');
        _s = nul < 0 ? text : text[..nul];
        var l = new List<Interval>();
        while (true)
        {
            SkipComments();
            if (_p >= _s.Length) break;
            l.Add(ParseInterval(l.Count));
            Skip();
            if (_p >= _s.Length) continue;
            if (_s[_p++] != ';') throw SharpFFException.InvalidArgument($"Missing terminator or extraneous data found at the end of interval #{l.Count - 1}");
        }
        if (l.Count == 0) throw SharpFFException.InvalidArgument("No commands were specified");
        _intervals = [.. l.OrderBy(static i => i.Start)];
    }

    private void Skip() { while (_p < _s.Length && Spaces.Contains(_s[_p])) _p++; }

    private void SkipComments()
    {
        while (_p < _s.Length)
        {
            Skip();
            if (_p >= _s.Length || _s[_p] != '#') break;
            while (_p < _s.Length && _s[_p] != '\n') _p++;
            if (_p < _s.Length) _p++;
        }
    }

    private Interval ParseInterval(int index)
    {
        var r = new Interval();
        var spec = FilterOptions.GetToken(_s, ref _p, Delimiters);
        if (spec.Length == 0) throw SharpFFException.InvalidArgument($"No interval specified for interval #{index}");
        var t = spec.TrimStart('-');
        if (t.Length == 0) throw SharpFFException.InvalidArgument($"Invalid interval specification '{spec}' in interval #{index}");
        int dash = t.IndexOf('-');
        r.Start = ParseUtils.Duration(dash < 0 ? t : t[..dash]);
        if (dash >= 0) r.End = ParseUtils.Duration(t[(dash + 1)..]);
        if (r.End < r.Start) throw SharpFFException.InvalidArgument($"Invalid end time '{t}' in interval #{index}: cannot be lesser than the start time");
        while (_p < _s.Length)
        {
            r.Commands.Add(ParseCommand(index, r.Commands.Count));
            Skip();
            if (_p >= _s.Length || _s[_p] == ';') break;
            if (_s[_p++] != ',') throw SharpFFException.InvalidArgument($"Missing separator or extraneous data found at the end of interval #{index}, in command #{r.Commands.Count - 1}");
        }
        return r;
    }

    private Order ParseCommand(int interval, int index)
    {
        int flags = 0;
        Skip();
        if (_p < _s.Length && _s[_p] == '[')
        {
            _p++;
            while (_p < _s.Length)
            {
                var rest = _s.AsSpan(_p);
                flags |= rest.StartsWith("enter", StringComparison.Ordinal) ? Enter : rest.StartsWith("leave", StringComparison.Ordinal) ? Leave : rest.StartsWith("expr", StringComparison.Ordinal) ? Expression
                    : throw SharpFFException.InvalidArgument($"Unknown flag in interval #{interval}, command #{index}");
                while (_p < _s.Length && _s[_p] is not ('|' or '+' or ']')) _p++;
                if (_p >= _s.Length || _s[_p] == ']') break;
                _p++;
            }
            if (_p >= _s.Length) throw SharpFFException.InvalidArgument($"Missing flag terminator or extraneous data found at the end of flags in interval #{interval}, command #{index}");
            _p++;
        }
        else flags = Enter;
        string Token()
        {
            Skip();
            return FilterOptions.GetToken(_s, ref _p, Delimiters);
        }
        string target = Token();
        if (target.Length == 0) throw SharpFFException.InvalidArgument($"No target specified in interval #{interval}, command #{index}");
        string command = Token();
        if (command.Length == 0) throw SharpFFException.InvalidArgument($"No command specified in interval #{interval}, command #{index}");
        return new(flags, target, command, Token());
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (f.Pts != FFConst.NoPts)
        {
            long ts = MathUtil.RescaleQ(f.Pts, In.TimeBase, Rational.TimeBaseQ);
            foreach (var i in _intervals)
            {
                int flags = 0;
                bool within = ts >= i.Start && ts < i.End;
                if (within != i.Enabled)
                {
                    flags = within ? Enter : Leave;
                    i.Enabled = within;
                }
                if (i.Enabled) flags |= Expression;
                if (flags != 0) foreach (var c in i.Commands) if ((c.Flags & flags) != 0) Run(i, c, f);
            }
        }
        Send(0, f);
    }

    private void Run(Interval i, Order c, Frame f)
    {
        string arg = c.Arg;
        if ((c.Flags & Expression) != 0)
        {
            double start = i.Start / 1e6, end = i.End / 1e6, now = f.Pts * In.TimeBase.ToDouble();
            c.Expr ??= Expr.Parse(c.Arg, s_names);
            (_vars[0], _vars[1], _vars[2], _vars[3], _vars[4], _vars[5]) = (In.FramesIn, now, f.Pts, start, end, (now - start) / (end - start));
            (_vars[6], _vars[7]) = (f.Width, f.Height);
            arg = CFormat.G(c.Expr.Eval(_vars));
        }
        try { Graph.SendCommand(c.Target, c.Name, arg, one: true); }
        catch (SharpFFException e) { Log.Error($"[{Instance} @ 0x0] {c.Target} {c.Name} {arg}: {e.Message}"); }
    }
}
