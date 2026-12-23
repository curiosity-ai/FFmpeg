// Port of libavfilter/vsrc_mandelbrot.c, vsrc_sierpinski.c, vsrc_life.c, vsrc_cellauto.c, vsrc_gradients.c, vsrc_perlin.c and perlin.c (GPL-2.0-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using FFmpeg.Util;

namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterFractals()
    {
        Add("mandelbrot", static () => new MandelbrotSource());
        Add("sierpinski", static () => new SierpinskiSource());
        Add("life", static () => new LifeSource());
        Add("cellauto", static () => new CellAutoSource());
        Add("gradients", static () => new GradientsSource());
        Add("perlin", static () => new PerlinSource());
    }
}

/// <summary>Sources that calculate every frame and leave the picture type unset.</summary>
public abstract class ComputedSource : VideoSource
{
    protected override PictureType Type => default;

    protected Lfg Random(string option = "seed")
    {
        long seed = Options.L(option);
        return new(seed == -1 ? (uint)System.Random.Shared.NextInt64(1L << 32) : (uint)seed);
    }

    protected static byte[] ReadFile(string name)
    {
        try { return File.ReadAllBytes(name); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { throw FFmpegException.InvalidArgument($"cannot read '{name}'"); }
    }

    protected static bool IsGraph(byte c) => c is > 32 and < 127;

    /// <summary>One bit per cell, the first in the most significant bit.</summary>
    protected static void PackBits(ReadOnlySpan<byte> cells, byte on, Span<byte> d)
    {
        for (int i = 0; i < d.Length; i++)
        {
            int v = 0;
            var c = cells.Slice(8 * i, Math.Min(8, cells.Length - 8 * i));
            for (int k = 0; k < c.Length; k++) if (c[k] == on) v |= 128 >> k;
            d[i] = (byte)v;
        }
    }
}

public sealed class MandelbrotSource : ComputedSource
{
    private readonly record struct CachedPoint(double X, double Y, uint Value);
    private readonly record struct Z(double R, double I);

    private CachedPoint[] _cache = [], _next = [];
    private Z[] _path = new Z[4096];
    private uint[] _colors = [];
    private uint _dither;
    private int _used, _nextUsed, _maxIter, _outer, _inner;
    private double _x, _y, _startScale, _endScale, _endPts, _bailout, _morphX, _morphY, _morph, _logBailout;

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Rgb0);

    protected internal override void Init()
    {
        base.Init();
        if ((long)Width * Height * 3 > 1 << 28) throw FFmpegException.InvalidArgument($"Picture size {Width}x{Height} is too large");
        _bailout = Options.D("bailout");
        _bailout *= _bailout;
        _logBailout = Math.Log(_bailout);
        (_startScale, _endScale, _endPts) = (Options.D("start_scale") / Height, Options.D("end_scale") / Height, Options.D("end_pts"));
        (_x, _y, _maxIter, _outer, _inner) = (Options.D("start_x"), Options.D("start_y"), Options.I("maxiter"), Options.I("outer"), Options.I("inner"));
        (_morph, _morphX, _morphY) = (Options.D("morphamp"), Options.D("morphxf"), Options.D("morphyf"));
        _colors = new uint[Width * Height];
        (_cache, _next) = (new CachedPoint[Width * Height * 3], new CachedPoint[Width * Height * 3]);
    }

    private void Keep(CachedPoint p)
    {
        if (_nextUsed < _next.Length) _next[_nextUsed++] = p;
    }

    private void FromCache(Span<uint> row, ref int index, bool keep, double y, double scale)
    {
        if (_morph != 0) return;
        for (; index < _used; index++)
        {
            ref readonly var p = ref _cache[index];
            if (p.Y > y) break;
            int x = (int)(long)Math.Round((p.X - _x) / scale + Width / 2);
            if ((uint)x >= (uint)Width) continue;
            if (row.Length > 0) row[x] = p.Value;
            if (keep) Keep(p);
        }
    }

    /// <summary>The mean of four known neighbours, if they are alike.</summary>
    private bool Interpolate(Span<uint> color, int x, int y)
    {
        int w = Width, h = Height;
        if (x == 0 || y == 0 || x + 1 == w || y + 1 == h) return false;
        if (Math.Max(Math.Abs(x - (w >> 1)) * h, Math.Abs(y - (h >> 1)) * w) < w * h >> 3) return false;
        int at = x + y * w;
        uint a = color[at + 1], b = color[at - 1 + w], c = color[at + w], d = color[at + 1 + w];
        if (a != 0 && c != 0) (b, d) = (color[at - 1], color[at - w]);
        else if (b != 0 && d != 0) (a, c) = (color[at + 1 - w], color[at - 1 - w]);
        else if (c != 0) (d, a, b) = (color[at - w], color[at - 1], color[at + 1 - w]);
        else if (d != 0) (c, a, b) = (color[at - 1 - w], color[at - 1], color[at + 1 - w]);
        else return false;
        uint mean = 0xFF000000;
        for (int s = 0; s < 24; s += 8)
        {
            int ac = (byte)(a >> s), bc = (byte)(b >> s), cc = (byte)(c >> s), dc = (byte)(d >> s), ab = ac + bc, cd = cc + dc;
            if (Math.Abs(ab - cd) > 5 || Math.Abs(ac - bc) + Math.Abs(cc - dc) > 20) return false;
            mean |= (uint)((ab + cd + 2) / 4) << s;
        }
        color[at] = mean;
        return true;
    }

    private static uint Wave(double v) => (uint)(long)MathF.Round((MathF.Sin((float)v) + 1) * 127);

    protected override void Draw(Frame f)
    {
        int w = Width, h = Height, index = 0, ahead;
        double scale = _startScale * Math.Pow(_endScale / _startScale, Pts / _endPts);
        Span<uint> color = _colors;
        _nextUsed = 0;
        FromCache(default, ref index, false, _y + scale * (-h / 2 - 0.5), scale);
        ahead = index;
        color[..w].Clear();
        for (int y = 0; y < h; y++)
        {
            double ci = _y + scale * (y - h / 2);
            FromCache(default, ref index, true, ci, scale);
            if (y + 1 < h)
            {
                var next = color.Slice((y + 1) * w, w);
                next.Clear();
                FromCache(next, ref ahead, false, ci + 3 * scale / 2, scale);
            }
            for (int x = 0; x < w; x++)
            {
                double cr = _x + scale * (x - w / 2), zr = cr, zi = ci, dither = _dither / (double)(1L << 32);
                _dither = _dither * 1664525 + 1013904223;
                int at = x + y * w;
                if ((color[at] & 0xFF000000) != 0) continue;
                if (_morph == 0)
                {
                    if (Interpolate(color, x, y))
                    {
                        Keep(new(cr, ci, color[at]));
                        continue;
                    }
                }
                else
                {
                    zr += Math.Cos(Pts * _morphX) * _morph;
                    zi += Math.Sin(Pts * _morphY) * _morph;
                }
                bool cycles = x == 0 || _inner != 0 || color[at - 1] == 0xFF000000;
                float epsilon = cycles ? (float)(scale * (Math.Abs(x - w / 2) + Math.Abs(y - h / 2)) / w) : 0;
                color[at] = 0xFF000000 | Iterate(cr, ci, zr, zi, cycles, epsilon, dither);
                Keep(new(cr, ci, color[at]));
            }
            FromCache(default, ref index, true, ci + scale / 2, scale);
        }
        (_cache, _next, _used) = (_next, _cache, _nextUsed);
        for (int y = 0; y < h; y++)
        {
            var d = f.Row(0, y, 4 * w);
            var s = color.Slice(y * w, w);
            for (int x = 0; x < s.Length; x++) BinaryPrimitives.WriteUInt32LittleEndian(d[(4 * x)..], s[x]);
        }
    }

    private uint Iterate(double cr, double ci, double zr, double zi, bool cycles, float epsilon, double dither)
    {
        int i = 0, max = _maxIter, end = max - 8;
        var path = _path;
        double bailout = _bailout;
        for (; i < end; i++)
        {
            if (i + 8 > path.Length) path = Grow();
            var z = path.AsSpan(i, 8);
            int k = 0;
            for (; k < 8; k += 2)
            {
                double t = zr * zr - zi * zi + cr;
                zi = 2 * zr * zi + ci;
                z[k] = new(t, zi);
                zr = t * t - zi * zi + cr;
                zi = 2 * t * zi + ci;
                if (cycles)
                {
                    ref readonly var half = ref path[(i + k + 1) >> 1];
                    if (Math.Abs(half.R - zr) + Math.Abs(half.I - zi) <= epsilon) break;
                }
                z[k + 1] = new(zr, zi);
            }
            if (k < 8)
            {
                i += k + 1;
                break;
            }
            i += 7;
            if (zr * zr + zi * zi > bailout)
            {
                uint c = Escape(ref i, ref zr, ref zi);
                if (c != 0) return c;
                break;
            }
        }
        return i == 0 ? 0 : Inside(i, zr, zi, epsilon, dither);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Z[] Grow()
    {
        Array.Resize(ref _path, 2 * _path.Length);
        return _path;
    }

    private uint Escape(ref int i, ref double zr, ref double zi)
    {
        uint c = 0;
        // entries past the last iteration are only reached when none of the last eight is outside, which cannot be
        for (i -= Math.Min(7, i); i < _maxIter && i < _path.Length; i++)
        {
            (zr, zi) = (_path[i].R, _path[i].I);
            if (!(zr * zr + zi * zi > _bailout)) continue;
            switch (_outer)
            {
                case 0: zr = i; c = Wave(zr) + Wave(zr / 1.234) * 256 * 256 + Wave(zr / 100) * 256; break;
                case 1: zr = i + Math.Log2(_logBailout / Math.Log(zr * zr + zi * zi)); c = Wave(zr) + Wave(zr / 1.234) * 256 * 256 + Wave(zr / 100) * 256; break;
                case 2: c = 0xFFFFFF; break;
                case 3:
                    zr /= _bailout;
                    zi /= _bailout;
                    c = (uint)((FilterUtil.ToInt(zr * 128 + 128) & 0xFF) * 256 + (FilterUtil.ToInt(zi * 128 + 128) & 0xFF));
                    break;
            }
            break;
        }
        return c;
    }

    private uint Inside(int i, double zr, double zi, float epsilon, double dither)
    {
        var path = _path.AsSpan(0, i);
        switch (_inner)
        {
            case 1:
                double limit = epsilon * epsilon * 10;
                for (int j = i - 1; j > 0; j--)
                {
                    double r = path[j].R - zr, m = path[j].I - zi;
                    if (!(r * r + m * m < limit)) continue;
                    uint c = (uint)(i - j);
                    return (c << 5 & 0xE0) + (c << 10 & 0xE000) + (c << 15 & 0xE00000);
                }
                return 0;
            case 2: return (uint)((int)Math.Floor(i * 255.0 / _maxIter + dither) * 0x010101);
            case 3:
                double closest = 9999;
                int best = 0;
                for (int j = i - 1; j >= 0; j--)
                {
                    double d = path[j].R * path[j].R + path[j].I * path[j].I;
                    if (d < closest) (closest, best) = (d, j);
                }
                closest = Math.Sqrt(closest);
                return Lrintf((path[best].R / closest + 1) * 127 + dither) + Lrintf((path[best].I / closest + 1) * 127 + dither) * 256;
            default: return 0;
        }
    }

    private static uint Lrintf(double v) => (uint)(long)MathF.Round((float)v);
}

public sealed class SierpinskiSource : ComputedSource
{
    private Lfg _random = null!;
    private int _x, _y, _toX, _toY;
    private uint[] _digits = [];

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Rgb0);

    protected internal override void ConfigureOutput(Link l)
    {
        base.ConfigureOutput(l);
        _random = Random();
        _digits = new uint[Width];
    }

    /// <summary>One bit per base-3 digit that is 1.</summary>
    private static uint Ones(int v)
    {
        uint r = 0, n = (uint)Math.Abs(v);
        for (uint bit = 1; n != 0; n /= 3, bit <<= 1) if (n % 3 == 1) r |= bit;
        return r;
    }

    protected override void Draw(Frame f)
    {
        if (_x == _toX && _y == _toY)
        {
            uint rnd = _random.Next(), mod = 2 * (uint)Options.I("jump") + 1;
            _toX += (int)((rnd & 0xffff) % mod) - Options.I("jump");
            _toY += (int)((rnd >> 16) % mod) - Options.I("jump");
        }
        else
        {
            _x += Math.Sign(_toX - _x);
            _y += Math.Sign(_toY - _y);
        }
        bool triangle = Options.I("type") != 0;
        Span<uint> digits = _digits;
        for (int x = 0; x < digits.Length; x++) digits[x] = triangle ? (uint)(_x + x) : Ones(_x + x);
        for (int y = 0; y < Height; y++)
        {
            uint m = triangle ? (uint)(_y + y) : Ones(_y + y);
            var d = f.Row(0, y, 4 * Width);
            for (int x = 0; x < digits.Length; x++) BinaryPrimitives.WriteUInt32LittleEndian(d[(4 * x)..], (digits[x] & m) != 0 ? 0 : 0xFFFFFFFF);
        }
    }
}

public sealed class LifeSource : ComputedSource
{
    private const byte Alive = 255;
    private byte[] _cells = [], _above = [], _here = [], _below = [], _first = [];
    private int _born, _stay, _mold;
    private uint _life, _death, _moldColor;
    private bool _stitch, _rgb;

    protected internal override void QueryFormats() => SetFormats((int)(_rgb ? PixelFormat.Rgb24 : PixelFormat.Monob));

    private void ParseRule(string s)
    {
        var e = FFmpegException.InvalidArgument($"Invalid rule code '{s}' provided");
        int p = 0;
        if (s.Length == 0) throw e;
        if ("bBsS".Contains(s[0]))
        {
            do
            {
                bool born = s[p++] is 'b' or 'B';
                for (; p < s.Length && s[p] is >= '0' and <= '8'; p++) (born ? ref _born : ref _stay) += 1 << (s[p] - '0');
                if (p >= s.Length || s[p] != '/') break;
                p++;
            } while (p < s.Length && "bBsS".Contains(s[p]));
            if (p < s.Length || s[^1] == '/') throw e;
            (_born, _stay) = ((ushort)_born, (ushort)_stay);
            return;
        }
        if (!long.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite, CultureInfo.InvariantCulture, out long rule)) throw e;
        (_born, _stay) = ((int)rule & 511, (ushort)(rule >> 9));
    }

    protected internal override void Init()
    {
        base.Init();
        string file = Options.Str("filename");
        if (Width == 0 && file == "") (Width, Height) = (320, 240);
        ParseRule(Options.Str("rule"));
        (_mold, _stitch, _life, _death, _moldColor) = (Options.I("mold"), Options.B("stitch"), Options.Color("life_color"), Options.Color("death_color"), Options.Color("mold_color"));
        _rgb = _mold != 0 || _life >> 8 != 0xFFFFFF || _death >> 8 != 0;
        if (file == "")
        {
            Allocate();
            var random = Random("random_seed");
            double ratio = Options.D("random_fill_ratio");
            for (int i = 0; i < _cells.Length; i++) if ((double)random.Next() / uint.MaxValue <= ratio) _cells[i] = Alive;
            return;
        }
        byte[] data = ReadFile(file);
        int h = 0, w = 0, max = 0;
        foreach (byte c in data)
        {
            if (c != '\n') { w++; continue; }
            h++;
            max = Math.Max(w, max);
            w = 0;
        }
        if (Width != 0)
        {
            if (max > Width || h > Height) throw FFmpegException.InvalidArgument($"The specified size is {Width}x{Height} which cannot contain the provided file size of {max}x{h}");
        }
        else (Width, Height) = (max, h);
        Allocate();
        for (int y = (Height - h) / 2, p = 0; h > 0; h--, y++, p++)
            for (int x = (Width - max) / 2; data[p] != '\n'; x++, p++) _cells[y * Width + x] = IsGraph(data[p]) ? Alive : (byte)0;
    }

    private void Allocate()
    {
        if (Width <= 0 || Height <= 0 || Width > int.MaxValue / 8 / Height) throw FFmpegException.InvalidArgument($"Invalid size {Width}x{Height}");
        _cells = new byte[Width * Height];
        (_above, _here, _below, _first) = (new byte[Width + 2], new byte[Width + 2], new byte[Width + 2], new byte[Width + 2]);
    }

    private static byte Mix(uint a, uint b, int shift, int age) => (byte)(((((int)(byte)(b >> shift) << 8) + ((byte)(a >> shift) - (byte)(b >> shift)) * age + 128) * 257) >> 16);

    protected override void Draw(Frame f)
    {
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> s = _cells.AsSpan(y * Width, Width);
            if (!_rgb)
            {
                PackBits(s, Alive, f.Row(0, y, (Width + 7) / 8));
                continue;
            }
            var d = f.Row(0, y, 3 * Width);
            for (int x = 0; x < s.Length; x++)
            {
                byte v = s[x];
                uint c = v == Alive ? _life : _death;
                if (_mold != 0 && v != Alive)
                {
                    int age = Math.Min((255 - v) * _mold, 255);
                    (d[3 * x], d[3 * x + 1], d[3 * x + 2]) = (Mix(_moldColor, c, 24, age), Mix(_moldColor, c, 16, age), Mix(_moldColor, c, 8, age));
                }
                else (d[3 * x], d[3 * x + 1], d[3 * x + 2]) = ((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8));
            }
        }
        Evolve();
    }

    /// <summary>1 for the living cells of a row, with one more at each end.</summary>
    private void Flags(int y, byte[] d)
    {
        ReadOnlySpan<byte> s = _cells.AsSpan(y * Width, Width);
        var o = d.AsSpan(1, s.Length);
        for (int x = 0; x < s.Length; x++) o[x] = s[x] == Alive ? (byte)1 : (byte)0;
        (d[0], d[^1]) = _stitch ? (o[^1], o[0]) : ((byte)0, (byte)0);
    }

    private void Evolve()
    {
        int h = Height;
        if (_stitch) Flags(h - 1, _above);
        else Array.Clear(_above);
        Flags(0, _here);
        _here.CopyTo(_first, 0);
        for (int y = 0; y < h; y++)
        {
            if (y + 1 < h) Flags(y + 1, _below);
            else if (_stitch) _first.CopyTo(_below, 0);
            else Array.Clear(_below);
            var cells = _cells.AsSpan(y * Width, Width);
            ReadOnlySpan<byte> a = _above.AsSpan(0, cells.Length + 2), b = _here.AsSpan(0, cells.Length + 2), c = _below.AsSpan(0, cells.Length + 2);
            for (int x = 0; x < cells.Length; x++)
            {
                int n = a[x] + a[x + 1] + a[x + 2] + b[x] + b[x + 2] + c[x] + c[x + 1] + c[x + 2];
                byte v = cells[x];
                cells[x] = ((v == Alive ? _stay : _born) >> n & 1) != 0 ? Alive : (byte)(v - (v != 0 ? 1 : 0));
            }
            (_above, _here, _below) = (_here, _below, _above);
        }
    }
}

public sealed class CellAutoSource : ComputedSource
{
    private byte[] _cells = [];
    private int _row;
    private long _generation;

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Monob);

    protected internal override void Init()
    {
        base.Init();
        string? file = Options.Get("filename"), pattern = Options.Get("pattern");
        if (Width == 0 && file == null && pattern == null) (Width, Height) = (320, 518);
        if (file != null && pattern != null) throw FFmpegException.InvalidArgument("Only one of the filename or pattern options can be used");
        if (file == null && pattern == null)
        {
            _cells = new byte[Width * Height];
            var random = Random("random_seed");
            double ratio = Options.D("random_fill_ratio");
            for (int i = 0; i < Width; i++) if ((double)random.Next() / uint.MaxValue <= ratio) _cells[i] = 1;
            return;
        }
        byte[] text = file != null ? ReadFile(file) : Encoding.UTF8.GetBytes(pattern!);
        int w = Array.IndexOf(text, (byte)0) is >= 0 and var end ? end : text.Length;
        if (Width != 0)
        {
            if (w > Width) throw FFmpegException.InvalidArgument($"The specified width is {Width} which cannot contain the provided string width of {w}");
        }
        else (Width, Height) = (w, (int)(w * 1.61803398874989484820));
        if (Width <= 0 || Height <= 0) throw FFmpegException.InvalidArgument("empty pattern");
        _cells = new byte[Width * Height];
        for (int i = 0; i < w && text[i] != '\n'; i++) _cells[(Width - w) / 2 + i] = IsGraph(text[i]) ? (byte)1 : (byte)0;
    }

    private void Evolve()
    {
        int w = Width, rule = Options.I("rule");
        ReadOnlySpan<byte> s = _cells.AsSpan(_row * w, w);
        _row = _row == Height - 1 ? 0 : _row + 1;
        var d = _cells.AsSpan(_row * w, w);
        bool stitch = Options.B("stitch");
        // with a single row the cells change while they are read
        for (int i = 0; i < w; i++)
        {
            int left = i > 0 ? s[i - 1] : stitch ? s[w - 1] : 0, right = i + 1 < w ? s[i + 1] : stitch ? s[0] : 0;
            d[i] = (byte)(rule >> (left << 2 | s[i] << 1 | right) & 1);
        }
        _generation++;
    }

    protected override void Draw(Frame f)
    {
        // the alias "full" has a default of 1, which C applies last
        if (_generation == 0 && (!Options.Given("start_full") || Options.B("start_full"))) for (int i = 0; i < Height - 1; i++) Evolve();
        int row = Options.B("scroll") && _generation >= Height ? (_row + 1) % Height : 0;
        for (int y = 0; y < Height; y++, row = (row + 1) % Height) PackBits(_cells.AsSpan(row * Width, Width), 1, f.Row(0, y, (Width + 7) / 8));
        Evolve();
    }
}

public sealed class GradientsSource : VideoSource
{
    private readonly float[] _colors = new float[8 * 4];
    private int _x0, _y0, _x1, _y1;
    private float _angle, _fx0, _fy0, _fx1, _fy1;

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Rgba, (int)PixelFormat.Rgba64le, (int)PixelFormat.Gbrapf32le);

    protected internal override void ConfigureOutput(Link l)
    {
        base.ConfigureOutput(l);
        long seed = Options.L("seed");
        var random = new Lfg(seed == -1 ? (uint)System.Random.Shared.NextInt64(1L << 32) : (uint)seed);
        int Point(string name, int size) => Options.I(name) is var v && (uint)v < (uint)size ? v : (int)(random.Next() % (uint)size);
        _x0 = Point("x0", Width);
        _y0 = Point("y0", Height);
        _x1 = Point("x1", Width);
        _y1 = Point("y1", Height);
        bool real = l.Desc.Comp[0].Depth == 32;
        for (int n = 0; n < 8; n++)
        {
            uint c = Options.Str($"c{n}") is "random" ? (uint)System.Random.Shared.NextInt64(1L << 32) : Options.Color($"c{n}");
            for (int i = 0; i < 4; i++) _colors[4 * n + i] = real ? (byte)(c >> (24 - 8 * i)) / 255f : (byte)(c >> (24 - 8 * i));
        }
    }

    private float Project(int type, float x, float y)
    {
        float px = x - _fx0, py = y - _fy0, dx = _fx1 - _fx0, dy = _fy1 - _fy0;
        float v = type switch
        {
            0 => (px * dx + py * dy) / (dx * dx + dy * dy),
            1 => MathF.Sqrt(px * px + py * py) / MathF.Sqrt(dx * dx + dy * dy),
            2 => (float)(MathF.Atan2(px, py) + Math.PI) / (float)(Math.PI * 2f),
            3 => (float)(MathF.Atan2(px, py) + Math.PI + x / float.MaxNumber(_fx0, _fx1)) % (float)(2f * Math.PI) / (float)(Math.PI * 2f),
            _ => float.MaxNumber(MathF.Abs(px), MathF.Abs(py)) / float.MaxNumber(MathF.Abs(dx), MathF.Abs(dy)),
        };
        return v > 0 ? v < 1 ? v : 1 : 0;
    }

    protected override void Draw(Frame f)
    {
        float angle = _angle % (float)(2f * Math.PI), w2 = Width / 2f, h2 = Height / 2f, sin = MathF.Sin(angle), cos = MathF.Cos(angle);
        _angle = angle + Options.F("speed");
        _fx0 = (_x0 - w2) * cos - (_y0 - h2) * sin + w2;
        _fy0 = (_x0 - w2) * sin + (_y0 - h2) * cos + h2;
        _fx1 = (_x1 - w2) * cos - (_y1 - h2) * sin + w2;
        _fy1 = (_x1 - w2) * sin + (_y1 - h2) * cos + h2;
        int type = Options.I("type"), count = Options.I("nb_colors"), wrap = count + (type is 2 or 3 ? 1 : 0), depth = Out.Desc.Comp[0].Depth;
        ReadOnlySpan<float> colors = _colors;
        for (int y = 0; y < Height; y++)
        {
            Span<byte> d = f.Row(0, y, Width * (depth == 16 ? 8 : 4)), b = default, r = default, a = default;
            if (depth == 32)
            {
                b = f.Row(1, y, 4 * Width);
                r = f.Row(2, y, 4 * Width);
                a = f.Row(3, y, 4 * Width);
            }
            for (int x = 0; x < Width; x++)
            {
                float step = Project(type, x, y), part = 0;
                int i = 0, j = 0;
                if (step >= 1f) i = j = count - 1;
                else if (step > 0f)
                {
                    float scaled = step * (wrap - 1);
                    i = (int)MathF.Floor(scaled);
                    j = i + 1;
                    if (i >= count - 1) (i, j) = (count - 1, 0);
                    part = scaled - i;
                }
                float rest = 1f - part;
                ReadOnlySpan<float> u = colors.Slice(4 * i, 4), v = colors.Slice(4 * j, 4);
                switch (depth)
                {
                    case 8:
                        var o = d.Slice(4 * x, 4);
                        for (int c = 0; c < o.Length; c++) o[c] = (byte)MathF.Round(u[c] * rest + v[c] * part);
                        break;
                    case 16:
                        for (int c = 0; c < 4; c++) U16.Put(d, 4 * x + c, (int)MathF.Round((u[c] * rest + v[c] * part) * 256));
                        break;
                    default:
                        Pix.F32(r, x, u[0] * rest + v[0] * part);
                        Pix.F32(d, x, u[1] * rest + v[1] * part);
                        Pix.F32(b, x, u[2] * rest + v[2] * part);
                        Pix.F32(a, x, u[3] * rest + v[3] * part);
                        break;
                }
            }
        }
    }
}

public sealed class PerlinSource : ComputedSource
{
    private readonly byte[] _permutations = new byte[512];

    private static ReadOnlySpan<byte> Ken =>
    [
        151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225,
        140, 36, 103, 30, 69, 142, 8, 99, 37, 240, 21, 10, 23, 190, 6, 148,
        247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219, 203, 117, 35, 11, 32,
        57, 177, 33, 88, 237, 149, 56, 87, 174, 20, 125, 136, 171, 168, 68, 175,
        74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83, 111, 229, 122,
        60, 211, 133, 230, 220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54,
        65, 25, 63, 161, 1, 216, 80, 73, 209, 76, 132, 187, 208, 89, 18, 169,
        200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173, 186, 3, 64,
        52, 217, 226, 250, 124, 123, 5, 202, 38, 147, 118, 126, 255, 82, 85, 212,
        207, 206, 59, 227, 47, 16, 58, 17, 182, 189, 28, 42, 223, 183, 170, 213,
        119, 248, 152, 2, 44, 154, 163, 70, 221, 153, 101, 155, 167, 43, 172, 9,
        129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232, 178, 185, 112, 104,
        218, 246, 97, 228, 251, 34, 242, 193, 238, 210, 144, 12, 191, 179, 162, 241,
        81, 51, 145, 235, 249, 14, 239, 107, 49, 192, 214, 31, 181, 199, 106, 157,
        184, 84, 204, 176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205, 93,
        222, 114, 67, 29, 24, 72, 243, 141, 128, 195, 78, 66, 215, 61, 156, 180,
    ];

    protected internal override void QueryFormats() => SetFormats((int)PixelFormat.Gray);

    protected internal override void Init()
    {
        base.Init();
        var p = _permutations.AsSpan();
        int mode = Options.I("random_mode");
        if (mode == 1) Ken.CopyTo(p);
        else
        {
            var random = new Lfg(mode == 0 ? (uint)System.Random.Shared.NextInt64(1L << 32) : (uint)Options.L("random_seed"));
            Span<byte> left = stackalloc byte[256];
            for (int i = 0; i < 256; i++) left[i] = (byte)i;
            for (int i = 0; i < 256; i++)
            {
                int at = (int)(random.Next() % (uint)(256 - i));
                p[i] = left[at];
                left[at] = left[255 - i];
            }
        }
        p[..256].CopyTo(p[256..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Gradient(int hash, double x, double y, double z)
    {
        int h = hash & 15;
        double u = h < 8 ? x : y, v = h < 4 ? y : h is 12 or 14 ? x : z;
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);
    private static double Lerp(double a, double b, double x) => a + x * (b - a);

    private static double Noise(ReadOnlySpan<byte> p, double x, double y, double z)
    {
        int ix = FilterUtil.ToInt(x), iy = FilterUtil.ToInt(y), iz = FilterUtil.ToInt(z), xi = ix & 255, yi = iy & 255, zi = iz & 255;
        double xf = x - ix, yf = y - iy, zf = z - iz, u = Fade(xf), v = Fade(yf), w = Fade(zf);
        p = p[..512];
        int a = p[xi], b = p[xi + 1], aa = p[a + yi], ab = p[a + yi + 1], ba = p[b + yi], bb = p[b + yi + 1];
        double y1 = Lerp(Lerp(Gradient(p[aa + zi], xf, yf, zf), Gradient(p[ba + zi], xf - 1, yf, zf), u),
            Lerp(Gradient(p[ab + zi], xf, yf - 1, zf), Gradient(p[bb + zi], xf - 1, yf - 1, zf), u), v);
        double y2 = Lerp(Lerp(Gradient(p[aa + zi + 1], xf, yf, zf - 1), Gradient(p[ba + zi + 1], xf - 1, yf, zf - 1), u),
            Lerp(Gradient(p[ab + zi + 1], xf, yf - 1, zf - 1), Gradient(p[bb + zi + 1], xf - 1, yf - 1, zf - 1), u), v);
        return (Lerp(y1, y2, w) + 1) / 2;
    }

    protected override void Draw(Frame f)
    {
        double xs = Options.D("xscale"), ys = Options.D("yscale"), t = Options.D("tscale") * ((Pts + 1) * Out.TimeBase.ToDouble()), persistence = Options.D("persistence");
        int octaves = Options.I("octaves");
        for (int i = 0; i < Height; i++)
        {
            double y = ys * i / Height;
            var d = f.Row(0, i, Width);
            for (int j = 0; j < d.Length; j++)
            {
                double x = xs * j / Width, total = 0, frequency = 1, amplitude = 1, max = 0;
                for (int o = 0; o < octaves; o++)
                {
                    total += Noise(_permutations, x * frequency, y * frequency, t * frequency) * amplitude;
                    max += amplitude;
                    amplitude *= persistence;
                    frequency *= 2;
                }
                d[j] = (byte)FilterUtil.ToInt(total / max * 255);
            }
        }
    }
}
