// Port of libavfilter/vf_waveform.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class WaveformFilter : VideoScopeFilter
{
    private const int Lowpass = 0, Flat = 1, AFlat = 2, Chroma = 3, Color = 4, AColor = 5, XFlat = 6, YFlat = 7;

    private int _filter, _display, _ncomp, _dcomp, _pcomp, _acomp, _max, _size, _intensity, _envelope, _peakSize;
    private bool _column, _mirror, _rgb;
    private readonly int[] _bg = new int[4], _start = new int[4], _shiftW = new int[4], _shiftH = new int[4];
    private int[] _peak = [];
    private (string Name, int Pos)[][] _lines = [];

    private string InputList => Options.I("filter") switch { Lowpass => "lowpass", Color or AColor => "color", _ => "flat" };

    private string? OutputList()
    {
        if (In.Out.Formats?.Items is not { Count: > 0 } offered) return null;
        // C looks at what is offered, and if that differs from its own first format, at what both sides know
        int[] own = List($"waveform.in_{InputList}_pix_fmts");
        bool all = Options.I("input") == 0;
        PixFmtDescriptor first = PixelFormats.Get((PixelFormat)offered[0]), mine = PixelFormats.Get((PixelFormat)own[0]);
        var set = ValueSet<int>.Of([.. offered]);
        if (first.NbComponents != mine.NbComponents || first.Comp[0].Depth != mine.Comp[0].Depth) set = ValueSet<int>.Of([.. offered.Where(f => Array.IndexOf(own, f) >= 0)]);
        if (!Uniform(set, out bool rgb, out int bits, all) || bits is not (8 or 9 or 10 or 12)) return null;
        int n = PixelFormats.Get((PixelFormat)set.Items![0]).NbComponents;
        return n == 1 && Options.I("filter") == Lowpass ? "gray" + bits : n > 2 ? (rgb ? "rgb" : "yuv") + bits : null;
    }

    protected internal override bool FormatsReady => OutputList() is not null;

    protected internal override void QueryFormats()
    {
        In.In.Formats = ValueSet<int>.Of(List($"waveform.in_{InputList}_pix_fmts"));
        Out.Out.Formats = ValueSet<int>.Of(List($"waveform.out_{OutputList()}_lowpass_pix_fmts"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        var d = l.Desc;
        (_filter, _display, _column, _mirror) = (Options.I("filter"), Options.I("display"), Options.I("mode") == 1, Options.B("mirror"));
        (_ncomp, _max, _rgb, _pcomp) = (d.NbComponents, 1 << d.Comp[0].Depth, d.Has(PixFmtFlags.Rgb), Options.I("components"));
        (_shiftW[1], _shiftH[1]) = (_shiftW[2], _shiftH[2]) = (d.Log2ChromaW, d.Log2ChromaH);
        _size = _max * (_filter switch { XFlat or YFlat or AFlat => 2, Flat => 3, _ => 1 });
        _bg[1] = _bg[2] = _rgb ? 0 : 127 * (_max / 256);
        _lines = Lines();
    }

    /// <summary>The graticule: lines with a position for luma, chroma and alpha.</summary>
    private (string, int)[][] Lines()
    {
        int m = _max / 256, scale = Options.I("scale"), offset = _filter == Flat ? _max : _filter is AFlat or XFlat or YFlat ? _max / 2 : 0;
        if (scale == 0)
            return _filter == Chroma
                ? [.. Enumerable.Range(1, 5).Select(i => Digital(i == 5 && m == 1 ? 255 : 50 * i * m, i == 5 && m == 1 ? 255 : 50 * i * m, i == 5 && m == 1 ? 255 : 50 * i * m))]
                : [Digital(16 * m, 16 * m, 0), Digital(128 * m, 128 * m, 128 * m), Digital(235 * m, 240 * m, _max - 1)];
        (string, int)[] Digital(int y, int c, int a) => [(Inv($"{y}"), y + offset), (Inv($"{c}"), c + offset), (Inv($"{c}"), c + offset), (Inv($"{a}"), a + offset)];
        bool wide = scale == 2 && offset > 0; // IRE with room below 0 and above 100
        var r = new List<(string, int)[]>();
        for (int i = wide ? -1 : 0; i <= (wide ? 5 : 4); i++)
        {
            string name = Inv($"{(scale == 1 ? 175 : 25) * i}");
            int y = i switch { -1 => -39 * m, 5 => 290 * m, _ => (int)(m * (16 + 219 * i / 4.0) + 0.5) }, c = (16 + 56 * i) * m, a = i == 4 && !wide ? _max - 1 : 64 * i * m;
            r.Add([(name, y + offset), (name, c + offset), (name, c + offset), (name, a + offset)]);
        }
        return [.. r];
    }

    protected internal override void ConfigureOutput(Link o)
    {
        _dcomp = o.Desc.NbComponents;
        var d = In.Desc;
        int planes = _filter is Lowpass or Chroma ? 1 : _filter == Flat ? 2 : 3;
        for (int i = 0; i < _ncomp; i++)
        {
            int plane = _filter == Lowpass && !_rgb && _display != 0 ? 0 : d.Comp[i].Plane;
            for (int k = 0; k < planes; k++) if ((plane + k) % _ncomp >= _dcomp) _pcomp &= ~(1 << i);
        }
        _acomp = System.Numerics.BitOperations.PopCount((uint)_pcomp & (1u << _ncomp) - 1);
        if (_acomp == 0) throw Invalid("no components to display");
        int stack = _display == 1 ? _acomp : 1, parade = _display == 2 ? _acomp : 1;
        (o.Width, o.Height, _peakSize) = _column ? (In.Width * parade, _size * stack, In.Width) : (_size * stack, In.Height * parade, In.Height);
        _peak = new int[_peakSize * 32];
        for (int c = 0, j = 0; c < _ncomp; c++)
        {
            if ((1 << c & _pcomp) == 0) continue;
            int plane = d.Comp[c].Plane;
            _start[plane] = j++ * _size * (_display == 1 ? 1 : 0);
            _peak.AsSpan(_peakSize * plane * 4, 4 * _peakSize).Fill(_start[plane]);
            _peak.AsSpan(_peakSize * (plane * 4 + 16), 4 * _peakSize).Fill(_start[plane] + _size - 1);
        }
        o.Sar = Options.I("fitmode") == 0 ? new(1, 1) : _column ? Rational.Reduce(_size * (long)_acomp, In.Height) : Rational.Reduce(In.Width, _size * (long)_acomp);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        _intensity = (int)(Options.F("intensity") * (_max - 1));
        _envelope = Options.I("envelope");
        _bg[3] = (byte)(Options.F("bgopacity") * 255) * (_max / 256);
        var o = NewVideo(Out);
        if (_max == 256) Draw<U8>(f, o);
        else Draw<U16>(f, o);
        o.CopyProps(f);
        (o.ColorRange, o.SampleAspectRatio) = (ColorRange.Jpeg, Out.Sar);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Draw<T>(Frame f, Frame o) where T : struct, IPix
    {
        for (int k = 0; k < _dcomp; k++)
        {
            int p = Out.Desc.Comp[k].Plane;
            for (int y = 0; y < o.Height; y++) Pix.Fill(o.Row(p, y, o.Width * T.Size), _bg[k], T.Size == 2);
        }
        for (int k = 0, i = 0; k < _ncomp; k++)
        {
            if ((1 << k & _pcomp) == 0) continue;
            int plane = In.Desc.Comp[k].Plane, along = 0, level = 0;
            if (_display == 2) along = i++ * _peakSize;
            else level = i++ * _size * _display;
            switch (_filter)
            {
                case Lowpass: DrawLowpass<T>(f, o, k, along, level); break;
                case Chroma: DrawChroma<T>(f, o, k, along, level); break;
                case Color or AColor: DrawColor<T>(f, o, k, along, level); break;
                default: DrawFlat<T>(f, o, k, along, level); break;
            }
            if (_envelope == 0) continue;
            int first = _filter == Lowpass && !_rgb && _display != 0 ? 0 : plane, n = _filter == Flat ? 2 : _filter is AFlat or XFlat or YFlat ? 3 : 1;
            for (int j = 0; j < n; j++) Envelope<T>(o, plane, (first + j) % _ncomp, along);
        }
        if (Options.I("graticule") != 0) Graticule<T>(o);
    }

    /// <summary>Where a level and a position along the picture are in a plane: At + level * Level + position * Along.</summary>
    private readonly record struct Axes(int At, int Level, int Along);

    private Axes AxesOf<T>(Frame o, int plane, int along, int level) where T : struct, IPix
    {
        int stride = StrideOf<T>(o, plane), sign = _mirror ? -1 : 1, first = level + (_mirror ? _size - 1 : 0);
        return _column ? new(first * stride + along, sign * stride, 1) : new(along * stride + first, sign, stride);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void More<T>(Span<byte> d, int i, int add, int limit) where T : struct, IPix => T.Put(d, i, Math.Min(T.Get(d, i) + add, limit));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Less<T>(Span<byte> d, int i, int sub) where T : struct, IPix => T.Put(d, i, Math.Max(T.Get(d, i) - sub, 0));

    private void DrawLowpass<T>(Frame f, Frame o, int comp, int along, int level) where T : struct, IPix
    {
        int plane = In.Desc.Comp[comp].Plane, dplane = _rgb || _display == 0 ? plane : 0, sw = _shiftW[comp], sh = _shiftH[comp], limit = _max - 1, add = _intensity;
        int w = MathUtil.CeilRShift(f.Width, sw), h = MathUtil.CeilRShift(f.Height, sh);
        // an odd size makes the last chroma sample cover one position more than there is; what does not fall into the picture is dropped
        int length = (_column ? o.Width : o.Height) - along;
        var ax = AxesOf<T>(o, dplane, along, level);
        var d = Whole(o, dplane);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(plane, y, w * T.Size);
            if (_column && sw == 0)
                for (int x = 0; x < w; x++) More<T>(d, ax.At + Math.Min(T.Get(s, x), limit) * ax.Level + x, add, limit);
            else if (_column)
                for (int x = 0; x < w; x++)
                {
                    int at = ax.At + Math.Min(T.Get(s, x), limit) * ax.Level;
                    for (int n = x << sw; n < Math.Min(x + 1 << sw, length); n++) More<T>(d, at + n, add, limit);
                }
            else
                for (int n = y << sh; n < Math.Min(y + 1 << sh, length); n++)
                {
                    // the levels of one row, which is written backwards if mirrored
                    int at = ax.At + n * ax.Along, first = ax.Level < 0 ? at - limit : at;
                    Count<T>(s, d.Slice(first * T.Size, _max * T.Size), ax.Level < 0 ? limit : 0, add, limit);
                }
        }
        if (_display == 0 || _rgb || o.PlaneCount < 3) return;
        int t0 = (int)(.5f * (Options.F("tint0") + 1f) * (_size - 1)), t1 = (int)(.5f * (Options.F("tint1") + 1f) * (_size - 1)), bg = _bg[0];
        var (x0, y0, tw, th) = _column ? (along, level, Math.Min(w << sw, length), _max) : (level, along, _max, Math.Min(h << sh, length));
        for (int y = y0; y < y0 + th; y++)
        {
            Span<byte> l = o.Row(0, y, o.Width * T.Size).Slice(x0 * T.Size, tw * T.Size), u = o.Row(1, y, o.Width * T.Size).Slice(x0 * T.Size, tw * T.Size), v = o.Row(2, y, o.Width * T.Size).Slice(x0 * T.Size, tw * T.Size);
            for (int x = 0; x < tw; x++)
                if (T.Get(l, x) != bg)
                {
                    T.Put(u, x, t0);
                    T.Put(v, x, t1);
                }
        }
    }

    /// <summary>Counts the levels; flip is the highest level if the counters are in reverse order, else 0.</summary>
    private static void Count<T>(ReadOnlySpan<byte> s, Span<byte> d, int flip, int add, int limit) where T : struct, IPix
    {
        if (T.Size == 1 && d.Length == 256)
        {
            d = d[..256];
            foreach (byte v in s)
            {
                ref byte count = ref d[v ^ flip];
                int sum = count + add;
                count = (byte)(sum | 255 - sum >> 31); // no branch: unpredictable where the counts saturate
            }
            return;
        }
        for (int x = 0; x < s.Length / T.Size; x++)
        {
            int level = Math.Min(T.Get(s, x), limit);
            More<T>(d, flip != 0 ? flip - level : level, add, limit);
        }
    }

    /// <summary>The rows of the next line; like C, right only for shifts of 0 and 1.</summary>
    private static int Next(int row, int y, int shift) => shift == 0 || (y & shift) != 0 ? row + 1 : row;

    private ref struct Sources
    {
        public ReadOnlySpan<byte> A, B, C;
        public int ShiftA, ShiftB, ShiftC;
        private readonly Frame _f;
        private readonly int _pa, _pb, _pc, _va, _vb, _vc;
        private int _ra, _rb, _rc;

        public Sources(WaveformFilter w, Frame f, int comp)
        {
            int n = w._ncomp, plane = w.In.Desc.Comp[comp].Plane;
            (_f, _pa, _pb, _pc) = (f, plane, (plane + 1) % n, (plane + 2) % n);
            (ShiftA, ShiftB, ShiftC) = (w._shiftW[comp], w._shiftW[(comp + 1) % n], w._shiftW[(comp + 2) % n]);
            (_va, _vb, _vc) = (w._shiftH[comp], w._shiftH[(comp + 1) % n], w._shiftH[(comp + 2) % n]);
        }

        public void Row(int y, int size)
        {
            A = _f.Row(_pa, _ra, MathUtil.CeilRShift(_f.Width, ShiftA) * size);
            B = _f.Row(_pb, _rb, MathUtil.CeilRShift(_f.Width, ShiftB) * size);
            C = _f.Row(_pc, _rc, MathUtil.CeilRShift(_f.Width, ShiftC) * size);
            (_ra, _rb, _rc) = (Next(_ra, y, _va), Next(_rb, y, _vb), Next(_rc, y, _vc));
        }
    }

    private void DrawChroma<T>(Frame f, Frame o, int comp, int along, int level) where T : struct, IPix
    {
        int plane = In.Desc.Comp[comp].Plane, limit = _max - 1, mid = _max / 2, add = _intensity, other = T.Size == 1 ? 127 : mid + 1, top = T.Size == 1 ? 256 : limit;
        int extent = _column ? o.Height : o.Width;
        var ax = AxesOf<T>(o, plane, along, level);
        var d = Whole(o, plane);
        var s = new Sources(this, f, comp);
        for (int y = 0; y < f.Height; y++)
        {
            s.Row(y, T.Size);
            for (int x = 0; x < f.Width; x++)
            {
                int sum = Math.Min(Math.Abs(T.Get(s.B, x >> s.ShiftB) - mid) + Math.Abs(T.Get(s.C, x >> s.ShiftC) - other), top);
                // a sum of 256 leaves the display of 8-bit formats
                if (sum == _size && (uint)(level + (_mirror ? -1 : _size)) >= (uint)extent) continue;
                More<T>(d, ax.At + sum * ax.Level + (_column ? x : y * ax.Along), add, limit);
            }
        }
    }

    private void DrawColor<T>(Frame f, Frame o, int comp, int along, int level) where T : struct, IPix
    {
        int plane = In.Desc.Comp[comp].Plane, limit = _max - 1, add = _intensity, p1 = (plane + 1) % _ncomp, p2 = (plane + 2) % _ncomp;
        Axes a0 = AxesOf<T>(o, plane, along, level), a1 = AxesOf<T>(o, p1, along, level), a2 = AxesOf<T>(o, p2, along, level);
        Span<byte> d0 = Whole(o, plane), d1 = Whole(o, p1), d2 = Whole(o, p2);
        var s = new Sources(this, f, comp);
        for (int y = 0; y < f.Height; y++)
        {
            s.Row(y, T.Size);
            for (int x = 0; x < f.Width; x++)
            {
                int c0 = Math.Min(T.Get(s.A, x >> s.ShiftA), limit), c1 = T.Get(s.B, x >> s.ShiftB), c2 = T.Get(s.C, x >> s.ShiftC), n = _column ? x : y;
                if (_filter == Color) T.Put(d0, a0.At + c0 * a0.Level + n * a0.Along, c0);
                else More<T>(d0, a0.At + c0 * a0.Level + n * a0.Along, add, limit);
                T.Put(d1, a1.At + c0 * a1.Level + n * a1.Along, c1);
                T.Put(d2, a2.At + c0 * a2.Level + n * a2.Along, c2);
            }
        }
    }

    private void DrawFlat<T>(Frame f, Frame o, int comp, int along, int level) where T : struct, IPix
    {
        int plane = In.Desc.Comp[comp].Plane, limit = _max - 1, mid = _max / 2, add = _intensity, p1 = (plane + 1) % _ncomp, p2 = (plane + 2) % _ncomp, top = T.Size == 1 ? 256 : limit;
        Axes a0 = AxesOf<T>(o, plane, along, level), a1 = AxesOf<T>(o, p1, along, level), a2 = _filter == Flat ? default : AxesOf<T>(o, p2, along, level);
        Span<byte> d0 = Whole(o, plane), d1 = Whole(o, p1), d2 = _filter == Flat ? default : Whole(o, p2);
        var s = new Sources(this, f, comp);
        for (int y = 0; y < f.Height; y++)
        {
            s.Row(y, T.Size);
            if (_filter == Flat)
                for (int x = 0; x < f.Width; x++)
                {
                    int c0 = Math.Min(T.Get(s.A, x >> s.ShiftA), limit) + _max, c1 = Math.Min(Math.Abs(T.Get(s.B, x >> s.ShiftB) - mid) + Math.Abs(T.Get(s.C, x >> s.ShiftC) - mid), top), n = _column ? x : y;
                    More<T>(d0, a0.At + c0 * a0.Level + n * a0.Along, add, limit);
                    More<T>(d1, a1.At + (c0 - c1) * a1.Level + n * a1.Along, add, limit);
                    More<T>(d1, a1.At + (c0 + c1) * a1.Level + n * a1.Along, add, limit);
                }
            else
                for (int x = 0; x < f.Width; x++)
                {
                    int c0 = Math.Min(T.Get(s.A, x >> s.ShiftA), limit) + mid, c1 = Math.Min(T.Get(s.B, x >> s.ShiftB), limit) - mid, c2 = Math.Min(T.Get(s.C, x >> s.ShiftC), limit) - mid, n = _column ? x : y;
                    More<T>(d0, a0.At + c0 * a0.Level + n * a0.Along, add, limit);
                    int i1 = a1.At + (c0 + c1) * a1.Level + n * a1.Along, i2 = a2.At + (c0 + c2) * a2.Level + n * a2.Along;
                    if (_filter == YFlat) Less<T>(d1, i1, add);
                    else More<T>(d1, i1, add, limit);
                    if (_filter == AFlat) More<T>(d2, i2, add, limit);
                    else Less<T>(d2, i2, add);
                }
        }
    }

    private void Envelope<T>(Frame o, int plane, int component, int along) where T : struct, IPix
    {
        int stride = StrideOf<T>(o, component), bg = _bg[component], limit = _max - 1, start = _start[plane], end = start + _size - 1;
        var (step, next) = _column ? (stride, 1) : (1, stride); // from level to level, and along the picture
        var d = Whole(o, component);
        Span<int> high = _peak.AsSpan(_peakSize * (plane * 4 + component), _peakSize), low = _peak.AsSpan(_peakSize * (plane * 4 + component + 16), _peakSize);
        if (_envelope > 1)
            for (int n = 0; n < _peakSize; n++)
            {
                int at = (along + n) * next;
                for (int l = start; l < end && l < low[n]; l++) if (T.Get(d, at + l * step) != bg) { low[n] = l; break; }
                for (int l = end - 1; l >= start && l >= high[n]; l--) if (T.Get(d, at + l * step) != bg) { high[n] = l; break; }
            }
        if (_envelope != 2)
            for (int n = 0; n < _peakSize; n++)
            {
                int at = (along + n) * next;
                for (int l = start; l < end; l++) if (T.Get(d, at + l * step) != bg) { T.Put(d, at + l * step, limit); break; }
                for (int l = end - 1; l >= start; l--) if (T.Get(d, at + l * step) != bg) { T.Put(d, at + l * step, limit); break; }
            }
        if (_envelope > 1)
            for (int n = 0; n < _peakSize; n++)
            {
                T.Put(d, (along + n) * next + low[n] * step, limit);
                T.Put(d, (along + n) * next + high[n] * step, limit);
            }
    }

    private void Graticule<T>(Frame o) where T : struct, IPix
    {
        int kind = Options.I("graticule"), flags = Options.I("flags"), step = (flags & 2) + 1, m = _max / 256, along = 0, level = 0, drawn = 0;
        bool invert = kind == 3;
        float o1 = Options.F("opacity"), o2 = (float)(1.0 - o1);
        Span<int> color = [255 * m, invert ? 255 * m : 0, kind >= 2 ? 255 * m : 0, 255 * m];
        for (int c = 0; c < _ncomp; c++)
        {
            if ((1 << c & _pcomp) == 0 || _display == 0 && drawn > 0) continue;
            drawn++;
            for (int p = 0; p < Math.Min(_ncomp, _dcomp); p++)
            {
                int stride = StrideOf<T>(o, p);
                var d = Whole(o, p);
                foreach (var line in _lines)
                {
                    int l = level + Shown(line);
                    var (at, next) = _column ? (l * stride + along, 1) : (along * stride + l, stride);
                    for (int n = 0; n < _peakSize; n += step) Blend<T>(d, at + n * next, o1, o2, color[p], invert);
                }
            }
            if ((flags & 1) != 0)
                foreach (var line in _lines)
                {
                    string name = line[_rgb ? 0 : c].Name;
                    int l = level + Shown(line) - 10;
                    if (l < 0) l = 4;
                    if (_column) Text<T>(o, along + 2, l, name, color, o1, o2, invert);
                    else if (along + 10 * name.Length <= o.Height) Text<T>(o, l, along + 2, name, color, o1, o2, invert);
                }
            if (_display == 1) level += _size;
            if (_display == 2) along += _peakSize;

            int Shown((string, int Pos)[] line) => _mirror ? _size - 1 - line[_rgb ? 0 : c].Pos : line[_rgb ? 0 : c].Pos;
        }
    }

    /// <summary>Text to the right, or downwards for the row mode.</summary>
    private void Text<T>(Frame o, int x, int y, string text, ReadOnlySpan<int> color, float o1, float o2, bool invert) where T : struct, IPix
    {
        for (int p = 0; p < o.PlaneCount; p++)
        {
            int stride = StrideOf<T>(o, p);
            var d = Whole(o, p);
            for (int k = 0; k < text.Length; k++)
                for (int r = 0; r < 8; r++)
                {
                    int bits = VgaFont.Cga[text[k] * 8 + r];
                    for (int b = 0; b < 8; b++)
                    {
                        if ((bits & 0x80 >> b) == 0) continue;
                        var (px, py) = _column ? (x + 8 * k + b, y + r) : (x + 7 - r, y + 10 * k + b);
                        if (px < o.Width && py < o.Height) Blend<T>(d, py * stride + px, o1, o2, color[p], invert);
                    }
                }
        }
    }
}
