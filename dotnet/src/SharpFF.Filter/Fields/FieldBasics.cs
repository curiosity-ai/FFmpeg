// Port of libavfilter/vf_separatefields.c, vf_weave.c, vf_field.c, vf_fieldorder.c and vf_fieldhint.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterFields()
    {
        Add("separatefields", static () => new SeparateFieldsFilter());
        Add("weave", static () => new WeaveFilter(false));
        Add("doubleweave", static () => new WeaveFilter(true));
        Add("field", static () => new FieldFilter());
        Add("fieldorder", static () => new FieldOrderFilter());
        Add("fieldhint", static () => new FieldHintFilter());
        RegisterFieldsMore();
    }

    static partial void RegisterFieldsMore();
}

internal static class FieldUtil
{
    /// <summary>Turns a frame into one of its fields without copying.</summary>
    public static void Extract(Frame f, int planes, bool second)
    {
        for (int p = 0; p < planes; p++)
        {
            ref var x = ref f.Planes[p];
            if (second) x.Offset += x.Stride;
            x.Stride *= 2;
        }
    }
}

public sealed class SeparateFieldsFilter : VideoFilter
{
    private Frame? _second;

    protected internal override void ConfigureOutput(Link o)
    {
        if ((In.Height & 1) != 0) throw new SharpFFException(ErrorCode.InvalidData, "height must be even");
        if ((PlaneH(1) & 1) != 0) throw new SharpFFException(ErrorCode.InvalidData, "chroma height must be even");
        o.TimeBase = new(In.TimeBase.Num, unchecked(In.TimeBase.Den * 2));
        o.FrameRate = new(unchecked(In.FrameRate.Num * 2), In.FrameRate.Den);
        o.Height = In.Height / 2;
    }

    private void Split(Frame f, bool bottom) => FieldUtil.Extract(f, In.Desc.PlaneCount, bottom);

    protected override void OnFrame(int pad, Frame f)
    {
        f.Height = Out.Height;
        f.Flags &= ~FrameFlags.Interlaced;
        bool tff = (f.Flags & FrameFlags.TopFieldFirst) != 0;
        var s = _second;
        _second = Clone(f);
        if (s is not null)
        {
            Split(s, (s.Flags & FrameFlags.TopFieldFirst) != 0);
            s.Pts = s.Pts != FFConst.NoPts && f.Pts != FFConst.NoPts ? s.Pts + f.Pts : FFConst.NoPts;
            Send(0, s);
        }
        Split(f, !tff);
        if (f.Pts != FFConst.NoPts) f.Pts *= 2;
        Send(0, f);
    }

    protected override void OnEof(int pad, long pts)
    {
        long end = pts;
        if (_second is { } s)
        {
            _second = null;
            s.Pts = end = unchecked(s.Pts + pts);
            Split(s, (s.Flags & FrameFlags.TopFieldFirst) != 0);
            Send(0, s);
        }
        SendEof(0, end);
    }

    public override void Dispose() => _second?.Dispose();
}

/// <summary>weave and doubleweave.</summary>
public sealed class WeaveFilter(bool twice) : VideoFilter
{
    private int _first;
    private Frame? _prev;

    protected internal override void Init() => _first = Options.I("first_field");
    protected internal override void QueryFormats() => SetFormats(Formats(0, PixFmtFlags.Palette));

    protected internal override void ConfigureOutput(Link o)
    {
        if (!twice)
        {
            o.TimeBase = new(unchecked(In.TimeBase.Num * 2), In.TimeBase.Den);
            o.FrameRate = new(In.FrameRate.Num, unchecked(In.FrameRate.Den * 2));
        }
        o.Height = In.Height * 2;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_prev is not { } prev) { _prev = f; return; }
        var o = NewLike(f);
        int field = twice && (In.FrameCount & 1) == 0 ? _first : 1 - _first;
        var d = In.Desc;
        for (int p = 0; p < d.PlaneCount; p++)
        {
            int n = d.LineSize(p, In.Width), rows = PlaneH(Out, p);
            for (int y = 0; y < rows; y++) ((y & 1) == field ? f : prev).Row(p, y >> 1, n).CopyTo(o.Row(p, y, n));
        }
        o.Pts = twice ? prev.Pts : f.Pts / 2;
        o.Flags |= FrameFlags.Interlaced;
        o.Flags = _first != 0 ? o.Flags & ~FrameFlags.TopFieldFirst : o.Flags | FrameFlags.TopFieldFirst;
        Graph.Recycle(prev);
        _prev = twice ? f : null;
        if (!twice) Graph.Recycle(f);
        Send(0, o);
    }

    public override void Dispose() => _prev?.Dispose();
}

public sealed class FieldFilter : VideoFilter
{
    private bool _bottom;
    protected internal override void Init() => _bottom = Options.I("type") == 1;

    protected internal override void ConfigureOutput(Link o)
    {
        o.Height = (In.Height + (_bottom ? 0 : 1)) / 2;
        if (_bottom && PlaneH(o, 1) > PlaneH(1) / 2) throw Invalid($"The chroma planes of height {In.Height} have no complete bottom field");
        if (o.Height == 0) throw Invalid($"Height {In.Height} is too small");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        f.Height = Out.Height;
        f.Flags &= ~FrameFlags.Interlaced;
        FieldUtil.Extract(f, In.Desc.PlaneCount, _bottom);
        Send(0, f);
    }
}

public sealed class FieldOrderFilter : VideoFilter
{
    private bool _tff;
    protected internal override void Init() => _tff = Options.I("order") == 1;
    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d => (d.Flags & (PixFmtFlags.Palette | PixFmtFlags.Bitstream)) == 0 && d.NbComponents > 0 && d.Log2ChromaH == 0));

    protected override void OnFrame(int pad, Frame f)
    {
        if ((f.Flags & FrameFlags.Interlaced) == 0 || (f.Flags & FrameFlags.TopFieldFirst) != 0 == _tff) { Send(0, f); return; }
        MakeWritable(f);
        int h = f.Height;
        for (int p = 0; p < f.PlaneCount && h > 2; p++)
        {
            int n = In.Desc.LineSize(p, f.Width);
            if (_tff)
                for (int y = 0; y < h; y++) f.Row(p, y + 1 < h ? y + 1 : y - 2, n).CopyTo(f.Row(p, y, n));
            else
                for (int y = h - 1; y >= 0; y--) f.Row(p, y > 0 ? y - 1 : 2, n).CopyTo(f.Row(p, y, n));
        }
        f.Flags = _tff ? f.Flags | FrameFlags.TopFieldFirst : f.Flags & ~FrameFlags.TopFieldFirst;
        Send(0, f);
    }
}

public sealed class FieldHintFilter : VideoFilter
{
    private readonly Frame?[] _f = new Frame?[3];
    private string[] _lines = [];
    private int _line, _mode;
    private long _sent;

    protected internal override void Init()
    {
        if (Options.Get("hint") is not { } path) throw Invalid("Hint file must be set.");
        _mode = Options.I("mode");
        try { _lines = File.ReadAllText(path, Encoding.Latin1).Split('\n'); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SharpFFException(ErrorCode.InvalidData, $"{path}: {e.Message}"); }
        if (_lines.Length > 0 && _lines[^1].Length == 0) Array.Resize(ref _lines, _lines.Length - 1);
    }

    protected internal override void QueryFormats() => SetFormats(Formats(0, PixFmtFlags.Bitstream | PixFmtFlags.Palette));

    private static SharpFFException Bad(string s) => new(ErrorCode.InvalidData, s);

    private void NextHint(out long tf, out long bf, out char hint, out char field)
    {
        for (int tries = 0; ; )
        {
            if (_line >= _lines.Length)
            {
                if (_mode != 2 || _lines.Length == 0 || ++tries > 1) throw Bad($"Missing entry for {In.FrameCount}. input frame.");
                _line = 0;
                continue;
            }
            string s = _lines[_line++];
            if (s.Length > 0 && s[0] is '#' or ';') continue;
            (hint, field) = ('=', '=');
            int p = 0;
            bf = 0;
            if (!Number(s, ref p, out tf) || p >= s.Length || s[p++] != ',' || !Number(s, ref p, out bf)) throw Bad($"Invalid entry at line {_line}.");
            var rest = s.AsSpan(p).Trim();
            if (rest.Length > 0)
            {
                hint = rest[0];
                rest = rest[1..].Trim();
                if (rest.Length > 0) field = rest[0];
            }
            long lo = _mode == 0 ? Math.Max(0, _sent - 1) : -1, hi = _mode == 0 ? _sent + 1 : 1;
            if (tf > hi || tf < lo || bf > hi || bf < lo) throw Bad($"Out of range frames {tf} and/or {bf} on line {_line} for {In.FrameCount}. input frame.");
            return;
        }
    }

    private static bool Number(string s, ref int p, out long v)
    {
        while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
        int b = p;
        if (p < s.Length && s[p] is '-' or '+') p++;
        while (p < s.Length && char.IsAsciiDigit(s[p])) p++;
        return long.TryParse(s.AsSpan(b, p - b), out v);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_f[0] is not null) Graph.Recycle(_f[0]!);
        (_f[0], _f[1], _f[2]) = (_f[1], _f[2], f);
        if (_f[1] is null) return;
        _f[0] ??= Clone(_f[1]!);
        NextHint(out long tf, out long bf, out char hint, out char field);
        var o = NewLike(_f[1]!);
        long b = _mode == 0 ? _sent - 1 : -1;
        Frame top = _f[tf - b]!, bottom = _f[bf - b]!;
        int t = 0, u = 1;
        void Select(char c, bool isField)
        {
            if (c == 'b') (t, top) = (1, bottom);
            else if (c == 't') (u, bottom) = (0, top);
            else if (c == '+' && !isField) o.Flags |= FrameFlags.Interlaced;
            else if (c == '-' && !isField) o.Flags &= ~FrameFlags.Interlaced;
            else if (c != '=') throw Invalid($"Invalid {(isField ? "field" : "hint")}: {c}.");
        }
        Select(field, true);
        Select(hint, false);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int n = In.Desc.LineSize(p, In.Width), h = PlaneH(p);
            for (int y = 0; y < h; y++) // C also copies one row of padding when the height is odd
            {
                int s = (y & 1) == 0 ? y + t : y - 1 + u;
                ((y & 1) == 0 ? top : bottom).Row(p, Math.Min(s, h - 1), n).CopyTo(o.Row(p, y, n));
            }
        }
        _sent++;
        Send(0, o);
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_f[2] is not null) OnFrame(0, Clone(_f[2]!));
        base.OnEof(pad, pts);
    }

    public override void Dispose() { foreach (var f in _f) f?.Dispose(); }
}
