// Port of libavfilter/vf_aspect.c, vf_setparams.c, vf_framestep.c, vf_tpad.c and vf_negate.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>setdar and setsar.</summary>
public sealed class AspectFilter(bool dar) : VideoFilter
{
    private Rational _sar;

    protected internal override void ConfigureOutput(Link o)
    {
        var i = In;
        string expr = Options.Str(dar ? "dar" : "sar");
        int max = Options.I("max");
        double a = (double)i.Width / i.Height, sar = i.Sar.Num != 0 ? (double)i.Sar.Num / i.Sar.Den : 1;
        Rational r;
        try
        {
            r = Rational.FromDouble(Expr.Evaluate(expr, ["w", "h", "a", "dar", "sar", "hsub", "vsub"], [i.Width, i.Height, a, a * sar, sar, 1 << i.Desc.Log2ChromaW, 1 << i.Desc.Log2ChromaH]), max);
        }
        catch (SharpFFException) { r = ParseUtils.Ratio(expr, max); }
        if (r.Num < 0 || r.Den <= 0) throw Invalid($"Invalid string '{expr}' for aspect ratio");
        if (!dar) _sar = r;
        else if (r.Num != 0) _sar = Rational.Reduce(unchecked(r.Num * i.Height), unchecked(r.Den * i.Width));
        o.Sar = !dar || r.Num != 0 ? _sar : new(1, 1);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        f.SampleAspectRatio = _sar;
        Send(0, f);
    }
}

/// <summary>setparams, setrange and setfield.</summary>
public sealed class SetParamsFilter : VideoFilter
{
    private int _field = -1, _range = -1, _primaries = -1, _transfer = -1, _space = -1, _location = -1, _alpha = -1;

    protected internal override void Init()
    {
        if (Name == "setfield") _field = Options.I("mode");
        else _range = Options.I("range");
        if (Name != "setparams") return;
        _field = Options.I("field_mode");
        _primaries = Options.I("color_primaries");
        _transfer = Options.I("color_trc");
        _space = Options.I("colorspace");
        _location = Options.I("chroma_location");
        _alpha = Options.I("alpha_mode");
    }

    protected internal override void QueryFormats()
    {
        var o = Out.Out;
        if (_space >= 0) (o.ColorSpaces, In.In.ColorSpaces) = (ValueSet<int>.Of(_space), ValueSet<int>.Of(FormatLists.AllColorSpaces));
        if (_range >= 0) (o.ColorRanges, In.In.ColorRanges) = (ValueSet<int>.Of(_range), ValueSet<int>.Of(FormatLists.AllColorRanges));
        if (_location >= 0) (o.ChromaLocations, In.In.ChromaLocations) = (ValueSet<int>.Of(_location), ValueSet<int>.Of(FormatLists.AllChromaLocations));
        if (_alpha >= 0) (o.AlphaModes, In.In.AlphaModes) = (ValueSet<int>.Of(_alpha), ValueSet<int>.Of(FormatLists.AllAlphaModes));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_field == 2) f.Flags &= ~FrameFlags.Interlaced;
        else if (_field >= 0) f.Flags = _field == 1 ? f.Flags | FrameFlags.Interlaced | FrameFlags.TopFieldFirst : (f.Flags | FrameFlags.Interlaced) & ~FrameFlags.TopFieldFirst;
        if (_range >= 0) f.ColorRange = (ColorRange)_range;
        if (_primaries >= 0) f.ColorPrimaries = _primaries;
        if (_transfer >= 0) f.ColorTransfer = _transfer;
        if (_space >= 0) f.ColorSpace = _space;
        if (_location >= 0) f.ChromaLocation = _location;
        if (_alpha >= 0) f.AlphaMode = _alpha;
        Send(0, f);
    }
}

public sealed class FrameStepFilter : VideoFilter
{
    private int _step;
    protected internal override void Init() => _step = Options.I("step");
    protected internal override void ConfigureOutput(Link o) => o.FrameRate = Div(In.FrameRate, new(_step, 1));
    protected override void OnFrame(int pad, Frame f)
    {
        if (In.FrameCount % _step == 0) Send(0, f);
        else Graph.Recycle(f);
    }
}

public sealed class TPadFilter : VideoFilter
{
    private int _start, _stop, _startMode, _stopMode;
    private long _startDuration, _stopDuration, _pts;
    private DrawContext? _draw;
    private DrawContext.Color _color = null!;
    private Frame? _last;
    private bool _eof, _begun, _ended;

    protected internal override void Init()
    {
        (_start, _stop) = (Options.I("start"), Options.I("stop"));
        (_startMode, _stopMode) = (Options.I("start_mode"), Options.I("stop_mode"));
        (_startDuration, _stopDuration) = (Options.L("start_duration"), Options.L("stop_duration"));
    }

    private bool NeedsDrawing => _stopMode == 0 && (_stop != 0 || _stopDuration != 0) || _startMode == 0 && (_start != 0 || _startDuration != 0);
    protected internal override void QueryFormats() { if (NeedsDrawing) SetFormats(DrawContext.SupportedFormats()); }

    protected internal override void ConfigureInput(Link l)
    {
        if (NeedsDrawing)
        {
            _draw = DrawContext.Create(l);
            _color = _draw.MakeColor(Options.Color("color"));
        }
        var inv = new Rational(1000000, 1);
        if (_startDuration != 0) _start = (int)MathUtil.RescaleQ(_startDuration, l.FrameRate, inv);
        if (_stopDuration != 0) _stop = (int)MathUtil.RescaleQ(_stopDuration, l.FrameRate, inv);
    }

    private void Emit(Frame f)
    {
        long d = MathUtil.RescaleQ(1, Out.FrameRate.Invert(), Out.TimeBase);
        (f.Pts, f.Duration) = (_pts, d);
        _pts += d;
        Send(0, f);
    }

    private Frame Blank()
    {
        var f = NewVideo(Out);
        _draw!.Fill(f, _color, 0, 0, f.Width, f.Height);
        return f;
    }

    private void Begin()
    {
        if (_begun || _startMode != 0) return;
        _begun = true;
        for (; _start > 0 && !AllOutputsDone; _start--) Emit(Blank());
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_startMode == 0) Begin();
        else if (!_begun)
        {
            _begun = true;
            for (; _start > 0 && !AllOutputsDone; _start--) Emit(Clone(f));
        }
        if (_stopMode == 1 && _stop != 0)
        {
            if (_last is not null) Graph.Recycle(_last);
            _last = Clone(f);
        }
        f.Pts += _pts;
        Send(0, f);
    }

    protected override void OnEof(int pad, long pts)
    {
        pts = Rescale(pts, In.TimeBase, Out.TimeBase);
        if (_stop == 0 && _start == 0) { SendEof(0, pts); return; }
        _eof = true;
        // the start frames are only written when the output asks for them, so they come after the end of an empty input
        _pts += pts;
        Begin();
        if (_startMode == 1 && _start > 0) { SendEof(0, 0); return; }
        if (_stop > 0) while (_stop > 0 && !AllOutputsDone && Tail()) _stop--;
        if (_stop == 0 || _ended) SendEof(0, _pts);
    }

    private bool Tail()
    {
        if (_stopMode == 0) { Emit(Blank()); return true; }
        if (_last is null) { _ended = true; return false; }
        Emit(Clone(_last));
        return true;
    }

    /// <summary>An endless tail is written one frame per request.</summary>
    protected internal override bool Request()
    {
        if (!_eof) return base.Request();
        if (Out.Eof || Out.Closed) return false;
        if (!Tail()) SendEof(0, _pts);
        return true;
    }

    public override void Dispose() => _last?.Dispose();
}

public sealed class NegateFilter : VideoFilter
{
    private int _planes, _components;

    protected internal override void ConfigureInput(Link l)
    {
        const int r = 1, g = 2, b = 4, a = 8, y = 16, u = 32, v = 64;
        var d = l.Desc;
        int want = Options.I("components");
        bool rgb = d.Has(PixFmtFlags.Rgb), packed = !d.Has(PixFmtFlags.Planar) && d.NbComponents > 1;
        _planes = Options.B("negate_alpha") ? 15 : 7;
        if (want != 0x77)
        {
            int avail = (rgb ? r | g | b : y | (d.NbComponents > 2 ? u | v : 0)) | (d.Has(PixFmtFlags.Alpha) ? a : 0);
            if ((want & ~avail) != 0) throw Invalid("Requested components not available.");
            _planes = (rgb ? (want & r) << 2 | (want & (g | b)) >> 1 : want >> 4) | want & a;
        }
        _components = 0;
        if (rgb)
            for (int i = 0; i < d.NbComponents; i++)
                if ((want >> i & 1) != 0) _components |= 1 << d.Comp[i].Offset / ((d.Comp[i].Depth + 7) / 8);
        if (packed) _planes = 1;
        else _components = 0;
    }

    /// <summary>All samples of 8 bits, from one frame to another.</summary>
    private void Invert(Frame f)
    {
        bool own = true;
        foreach (ref var p in f.Planes) own &= p.Buffer!.IsWritable;
        var o = own ? f : NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            for (int y = 0, n = In.Desc.LineSize(p, In.Width); y < PlaneH(p); y++)
            {
                ReadOnlySpan<byte> s = f.Row(p, y, n);
                var d = o.Row(p, y, n);
                if ((_planes >> p & 1) == 0)
                {
                    if (!own) s.CopyTo(d);
                    continue;
                }
                int x = 0;
                for (; x <= n - 32; x += 32) (~Vector256.Create(s.Slice(x, 32))).CopyTo(d.Slice(x, 32));
                for (; x < n; x++) d[x] = (byte)~s[x];
            }
        if (!own) Graph.Recycle(f);
        Send(0, o);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_components == 0 && Depth <= 8)
        {
            Invert(f);
            return;
        }
        MakeWritable(f);
        var d = In.Desc;
        int depth = Depth, max = (1 << depth) - 1;
        bool wide = depth > 8;
        Span<byte> pattern = stackalloc byte[96], keep = stackalloc byte[96];
        for (int p = 0; p < d.PlaneCount; p++)
        {
            if ((_planes >> p & 1) == 0) continue;
            int n = d.LineSize(p, In.Width), step = _components != 0 ? d.Comp[0].Step : wide ? 2 : 1;
            // max - x is x ^ max for x <= max, but wraps for larger samples
            for (int i = 0; i < pattern.Length; i++)
            {
                int c = i % step / (wide ? 2 : 1);
                bool on = _components == 0 || (_components >> c & 1) != 0;
                pattern[i] = !on ? (byte)0 : wide ? (byte)(max >> 8 * (i & 1)) : (byte)255;
                keep[i] = on ? (byte)0 : (byte)255;
            }
            for (int y = 0; y < PlaneH(p); y++)
            {
                var r = f.Row(p, y, n);
                int x = 0;
                for (; x <= n - 96; x += 96)
                    for (int k = 0; k < 96; k += 32)
                    {
                        var (v, m, q) = (Vector256.Create(r.Slice(x + k, 32)), Vector256.Create<byte>(pattern.Slice(k, 32)), Vector256.Create<byte>(keep.Slice(k, 32)));
                        var t = wide ? (m.AsUInt16() - (v & ~q).AsUInt16()).AsByte() : m - (v & ~q);
                        (t | v & q).CopyTo(r[(x + k)..]);
                    }
                for (; x < n; x += wide ? 2 : 1)
                {
                    if (keep[x % 96] != 0) continue;
                    if (wide) U16.Put(r, x >> 1, max - U16.Get(r, x >> 1));
                    else r[x] = (byte)(255 - r[x]);
                }
            }
        }
        Send(0, f);
    }

    protected override void OnOptionsChanged()
    {
        int old = _planes;
        try { ConfigureInput(In); }
        catch (SharpFFException)
        {
            _planes = old;
            throw;
        }
    }
}
