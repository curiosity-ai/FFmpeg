// Port of libavfilter/vf_delogo.c (GPL-2.0-or-later).
using SharpFF.SwScale;
using SharpFF.Util;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

public sealed class DelogoFilter : VideoFilter
{
    private static readonly string[] s_names = ["x", "y", "w", "h", "n", "t"];
    private readonly Expr[] _exprs = new Expr[4];
    private readonly double[] _vars = new double[6];
    private int _x, _y, _w, _h;

    protected internal override void Init()
    {
        for (int i = 0; i < 4; i++) _exprs[i] = Expr.Parse(Options.Str(s_names[i]), s_names);
        Eval();
        if (_x == -1 || _y == -1 || _w == -1 || _h == -1) throw Invalid("Option x, y, w and h must be set.");
        Grow();
    }

    private void Eval() => (_x, _y, _w, _h) = (ToInt32(_exprs[0].Eval(_vars)), ToInt32(_exprs[1].Eval(_vars)), ToInt32(_exprs[2].Eval(_vars)), ToInt32(_exprs[3].Eval(_vars)));
    private void Grow() => (_x, _y, _w, _h) = (_x - 1, _y - 1, _w + 2, _h + 2);

    protected internal override void ConfigureInput(Link l)
    {
        if (_x < 0 || _x + _w > l.Width || _y < 0 || _y + _h > l.Height) throw Invalid("Logo area is outside of the frame.");
    }

    protected override void OnFrame(int pad, Frame f)
    {
        (_vars[4], _vars[5]) = (In.FrameCount, Seconds(f.Pts, In.TimeBase));
        Eval();
        if (_x <= 0 || _x + _w > In.Width || _y <= 0 || _y + _h > In.Height) Log.Warn($"[{Instance} @ 0x0] Logo area is outside of the frame, auto set the area inside of the frame");
        if (_x <= 0) _x = 2;
        if (_y <= 0) _y = 2;
        if (_x + _w > In.Width) _w = In.Width - _x;
        if (_y + _h > In.Height) _h = In.Height - _y;
        ConfigureInput(In);
        Grow();
        MakeWritable(f);
        var sar = f.SampleAspectRatio.Num == 0 ? new(1, 1) : f.SampleAspectRatio;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int hs = p is 1 or 2 ? In.Desc.Log2ChromaW : 0, vs = p is 1 or 2 ? In.Desc.Log2ChromaH : 0;
            Apply(f, p, PlaneW(p), PlaneH(p), sar, _x >> hs, _y >> vs, MathUtil.CeilRShift(_w + (_x & ((1 << hs) - 1)), hs), MathUtil.CeilRShift(_h + (_y & ((1 << vs) - 1)), vs), 1 >> Math.Min(hs, vs));
        }
        Send(0, f);
    }

    private void Apply(Frame f, int p, int w, int h, Rational sar, int lx, int ly, int lw, int lh, int band)
    {
        int cl = Math.Max(-lx, 0), cr = Math.Max(lx + lw - w, 0), ct = Math.Max(-ly, 0), cb = Math.Max(ly + lh - h, 0);
        int x1 = lx + cl, x2 = lx + lw - cr - 1, y1 = ly + ct, y2 = ly + lh - cb - 1;
        if (x2 <= x1 || y2 <= y1) return;
        bool show = Options.B("show");
        ReadOnlySpan<byte> top = f.Row(p, y1, w), bottom = f.Row(p, y2, w);
        int Side(int x, int y) => f.Row(p, y, w)[x] + f.Row(p, y - 1, w)[x] + f.Row(p, y + 1, w)[x];
        for (int y = y1 + 1; y < y2; y++)
        {
            ulong left = (ulong)Side(x1, y), right = (ulong)Side(x2, y), dy1 = (ulong)(y - y1), dy2 = (ulong)(y2 - y), num = (ulong)sar.Num, den = (ulong)sar.Den;
            ulong wh = dy1 * dy2 * den, wt = dy2 * num, wb = dy1 * num;
            var d = f.Row(p, y, w);
            for (int x = x1 + 1; x < x2; x++)
            {
                if (show && (y == y1 + 1 || y == y2 - 1 || x == x1 + 1 || x == x2 - 1)) { d[x] = 0; continue; }
                ulong a = (ulong)(x2 - x), b = (ulong)(x - x1), ab = a * b;
                ulong v = left * (a * wh) + right * (b * wh) + (ulong)(top[x] + top[x - 1] + top[x + 1]) * (ab * wt) + (ulong)(bottom[x] + bottom[x - 1] + bottom[x + 1]) * (ab * wb);
                ulong weight = (a * wh + b * wh + ab * wt + ab * wb) * 3;
                v = (v + (weight >> 1)) / weight;
                if (y >= ly + band && y < ly + lh - band && x >= lx + band && x < lx + lw - band) { d[x] = (byte)v; continue; }
                int dist = 0;
                if (x < lx + band) dist = Math.Max(dist, lx - x + band);
                else if (x >= lx + lw - band) dist = Math.Max(dist, x - (lx + lw - 1 - band));
                if (y < ly + band) dist = Math.Max(dist, ly - y + band);
                else if (y >= ly + lh - band) dist = Math.Max(dist, y - (ly + lh - 1 - band));
                d[x] = (byte)((d[x] * (ulong)dist + v * (ulong)(band - dist)) / (ulong)band);
            }
        }
    }
}
