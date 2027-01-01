// Port of libavfilter/vf_shufflepixels.c, vf_swaprect.c, vf_pixdesctest.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterMultiFrame()
    {
        Add("shufflepixels", static () => new ShufflePixelsFilter());
        Add("swaprect", static () => new SwapRectFilter());
        Add("pixdesctest", static () => new PixDescTestFilter());
        RegisterMultiEnd();
    }

    static partial void RegisterMultiEnd();
}

public sealed class ShufflePixelsFilter : VideoFilter
{
    private int _mode, _w, _h;
    private int[] _map = [];

    protected internal override void ConfigureOutput(Link o)
    {
        long seed = Options.L("seed");
        var lfg = new Lfg(seed == -1 ? (uint)Random.Shared.Next() : (uint)seed);
        int w = In.Width, h = In.Height;
        (_mode, _w, _h) = (Options.I("mode"), Options.I("width"), Options.I("height"));
        bool inverse = Options.I("direction") != 0;
        if (_mode < 2)
        {
            int size = _mode == 0 ? w : h, block = _mode == 0 ? _w : _h, blocks = (size + block - 1) / block;
            var used = new bool[blocks];
            // blocks may be moved past the end when the last one is narrower
            _map = new int[(blocks + 1) * block];
            for (int x = 0; x < size;)
            {
                int r = (int)(lfg.Next() % (uint)blocks);
                if (used[r]) continue;
                used[r] = true;
                int n = Math.Min(block, inverse ? size - x : size - r * block);
                for (int i = 0; i < n; i++)
                    if (inverse) _map[r * block + i] = x + i; else _map[x + i] = r * block + i;
                x += n;
            }
            return;
        }
        int bw = w / _w, total = h / _h * bw;
        _map = new int[w * h];
        var taken = new bool[total];
        for (int i = 0; i < total;)
        {
            int r = (int)(lfg.Next() % (uint)total);
            if (taken[r]) continue;
            taken[r] = true;
            int a = i / bw * _h * w + i % bw * _w, b = r / bw * _h * w + r % bw * _w;
            if (inverse) (a, b) = (b, a);
            for (int y = 0; y < _h; y++) for (int x = 0; x < _w; x++) _map[a + y * w + x] = b + y * w + x;
            i++;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        int w = In.Width, h = In.Height, n = Depth > 8 ? 2 * w : w;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            for (int y = 0; y < h; y++)
            {
                var d = o.Row(p, y, n);
                if (_mode == 1) f.Row(p, _map[y], n).CopyTo(d);
                else if (_mode == 0)
                {
                    var s = f.Row(p, y, n);
                    if (n == w) for (int x = 0; x < w; x++) d[x] = s[_map[x]];
                    else for (int x = 0; x < w; x++) U16.Put(d, x, U16.Get(s, _map[x]));
                }
                else
                {
                    var map = _map.AsSpan(y * w, w);
                    for (int x = 0; x < w; x++)
                    {
                        var (sy, sx) = Math.DivRem(map[x], w);
                        if (n == w) d[x] = f.Row(p, sy, n)[sx]; else U16.Put(d, x, U16.Get(f.Row(p, sy, n), sx));
                    }
                }
            }
        Graph.Recycle(f);
        Send(0, o);
    }
}

public sealed class SwapRectFilter : VideoFilter
{
    private static readonly string[] s_names = ["w", "h", "x1", "y1", "x2", "y2"];
    private readonly Expr[] _exprs = new Expr[6];
    private readonly int[] _step = new int[4];
    private readonly double[] _vars = new double[7];
    private byte[] _temp = [];
    private bool _parsed;

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d => (d.Flags & (PixFmtFlags.Palette | PixFmtFlags.Bitstream)) == 0));

    protected internal override void ConfigureInput(Link l)
    {
        FilterUtil.MaxPixelSteps(l.Desc, _step);
        _temp = new byte[l.Width * 16];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        // only here, as in C: a wrong expression in a command ends the filter with the next frame
        for (int i = 0; i < 6 && !_parsed; i++) _exprs[i] = Expr.Parse(Options.Str(s_names[i]), ["w", "h", "a", "n", "t", "sar", "dar"]);
        _parsed = true;
        double a = (float)In.Width / In.Height, sar = In.Sar.Num != 0 ? In.Sar.ToDouble() : 1;
        (_vars[0], _vars[1], _vars[2], _vars[3], _vars[4], _vars[5], _vars[6]) = (In.Width, In.Height, a, In.FrameCount, Seconds(f.Pts, In.TimeBase), sar, a * sar);
        Span<int> v = stackalloc int[6];
        for (int i = 0; i < 6; i++)
        {
            double d = Math.Truncate(_exprs[i].EvalAfresh(_vars));
            if (!double.IsFinite(d) || d < int.MinValue || d > int.MaxValue) throw Invalid($"swaprect: invalid value of '{s_names[i]}'");
            v[i] = (int)d;
        }
        int w = v[0], h = v[1];
        if (w <= 0 || h <= 0) throw Invalid("swaprect: invalid size");
        int x1 = Math.Clamp(v[2], 0, In.Width - 1), y1 = Math.Clamp(v[3], 0, In.Height - 1), x2 = Math.Clamp(v[4], 0, In.Width - 1), y2 = Math.Clamp(v[5], 0, In.Height - 1);
        int cw = Math.Min(w, Math.Min(In.Width - x1, In.Width - x2)), ch = Math.Min(h, Math.Min(In.Height - y1, In.Height - y2));
        var desc = In.Desc;
        for (int p = 0; p < desc.PlaneCount; p++)
        {
            int sx = p is 1 or 2 ? desc.Log2ChromaW : 0, sy = p is 1 or 2 ? desc.Log2ChromaH : 0;
            int pw = MathUtil.CeilRShift(cw, sx), ph = MathUtil.CeilRShift(ch, sy), n = pw * _step[p], rows = PlaneH(p), size = PlaneW(p) * _step[p];
            if (ph != MathUtil.CeilRShift(h, sy) || pw != MathUtil.CeilRShift(w, sx)) continue;
            var t = _temp.AsSpan(0, n);
            for (int y = 0; y < ph; y++)
            {
                int ya = (y1 >> sy) + y, yb = (y2 >> sy) + y;
                if (ya >= rows || yb >= rows) break;
                Span<byte> s = f.Row(p, ya, size).Slice((x1 >> sx) * _step[p], n), d = f.Row(p, yb, size).Slice((x2 >> sx) * _step[p], n);
                s.CopyTo(t);
                d.CopyTo(s);
                t.CopyTo(d);
            }
        }
        Send(0, f);
    }

    protected override void OnOptionsChanged() => _parsed = false;
}

public sealed class PixDescTestFilter : VideoFilter
{
    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        var d = In.Desc;
        // formats whose unused bits have a component descriptor in C
        bool whole = In.PixelFormat is PixelFormat.X2rgb10le or PixelFormat.X2rgb10be or PixelFormat.X2bgr10le or PixelFormat.X2bgr10be or PixelFormat._0rgb or PixelFormat.Rgb0 or PixelFormat._0bgr or PixelFormat.Bgr0
            or PixelFormat.Vuyx or PixelFormat.Xv30le or PixelFormat.Xv30be or PixelFormat.Xv36le or PixelFormat.Xv36be or PixelFormat.Xv48le or PixelFormat.Xv48be or PixelFormat.V30xle or PixelFormat.V30xbe;
        for (int p = 0; p < o.PlaneCount; p++)
            for (int y = 0; y < (p == 1 && d.Has(PixFmtFlags.Palette) ? 1 : PlaneH(p)); y++)
            {
                int n = p == 1 && d.Has(PixFmtFlags.Palette) ? 1024 : d.LineSize(p, In.Width);
                if (p == 1 && d.Has(PixFmtFlags.Palette) || whole) f.Row(p, y, n).CopyTo(o.Row(p, y, n));
                else o.Row(p, y, n).Clear();
            }
        for (int c = 0; c < d.NbComponents && !whole; c++)
        {
            var k = d.Comp[c];
            int w = PlaneW(c), h = PlaneH(c), n = d.LineSize(k.Plane, In.Width);
            uint mask = k.Depth == 32 ? uint.MaxValue : (1u << k.Depth) - 1;
            bool be = d.Has(PixFmtFlags.BigEndian);
            for (int y = 0; y < h; y++)
            {
                Span<byte> s = f.Row(k.Plane, y, n), t = o.Row(k.Plane, y, n);
                if (d.Has(PixFmtFlags.Bitstream))
                {
                    for (int x = 0, bit = k.Offset; x < w; x++, bit += k.Step)
                    {
                        int m = (int)mask << 8 - k.Depth - (bit & 7);
                        t[bit >> 3] |= (byte)(s[bit >> 3] & m);
                    }
                    continue;
                }
                if (k.Shift + k.Depth <= 8)
                {
                    for (int x = 0, i = k.Offset + (be ? 1 : 0); x < w; x++, i += k.Step) t[i] |= (byte)(s[i] & mask << k.Shift);
                    continue;
                }
                bool big = k.Shift + k.Depth > 16;
                uint sm = mask << k.Shift;
                if (be) sm = big ? BinaryPrimitives.ReverseEndianness(sm) : BinaryPrimitives.ReverseEndianness((ushort)sm);
                for (int x = 0, i = k.Offset; x < w; x++, i += k.Step)
                {
                    if (big) BinaryPrimitives.WriteUInt32LittleEndian(t[i..], BinaryPrimitives.ReadUInt32LittleEndian(t[i..]) | BinaryPrimitives.ReadUInt32LittleEndian(s[i..]) & sm);
                    else BinaryPrimitives.WriteUInt16LittleEndian(t[i..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(t[i..]) | BinaryPrimitives.ReadUInt16LittleEndian(s[i..]) & sm));
                }
            }
        }
        Graph.Recycle(f);
        Send(0, o);
    }
}
