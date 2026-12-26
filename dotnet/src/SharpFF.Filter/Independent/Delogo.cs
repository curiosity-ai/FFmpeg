// The delogo filter. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, inverse distance weighting (Shepard, 1968); the border samples, the weights for non-square pixels and the
// rounding were measured with the ffmpeg program.
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Fills a rectangle from the samples just outside its four sides.</summary>
internal sealed class DelogoFilter : VideoFilter
{
    private static readonly string[] s_names = ["x", "y", "w", "h"];
    private static readonly string[] s_vars = ["x", "y", "w", "h", "n", "t"];
    private readonly Expr[] _expr = new Expr[4];
    private readonly double[] _vars = new double[6];
    // per column: sums above and below, the distances to the left and right side and their product
    private double[] _above = [], _below = [], _left = [], _right = [], _both = [];

    protected internal override void Init()
    {
        for (int i = 0; i < 4; i++)
        {
            _expr[i] = Expr.Parse(Options.Str(s_names[i]), s_vars);
            if (Value(i) == -1) throw Invalid($"Option {s_names[i]} was not set.");
        }
    }

    protected internal override void ConfigureInput(Link l) =>
        (_above, _below, _left, _right, _both) = (new double[l.Width], new double[l.Width], new double[l.Width], new double[l.Width], new double[l.Width]);

    private int Value(int i) => ToInt32(_expr[i].Eval(_vars));

    protected override void OnFrame(int pad, Frame f)
    {
        (_vars[4], _vars[5]) = (In.FrameCount, Seconds(f.Pts, In.TimeBase));
        int x = Value(0), y = Value(1), w = Value(2), h = Value(3);
        if (x < 1 || y < 1 || (long)x + w > In.Width - 1 || (long)y + h > In.Height - 1) throw Invalid("Logo area is outside of the frame.");
        Rational sar = f.SampleAspectRatio.Num == 0 || f.SampleAspectRatio.Den == 0 ? new(1, 1) : f.SampleAspectRatio;
        bool show = Options.B("show");
        for (int p = 0; p < f.PlaneCount && w > 0 && h > 0; p++)
        {
            int sx = p is 1 or 2 ? In.Desc.Log2ChromaW : 0, sy = p is 1 or 2 ? In.Desc.Log2ChromaH : 0;
            int x0 = MathUtil.CeilRShift(x, sx), y0 = MathUtil.CeilRShift(y, sy), pw = (x + w >> sx) - x0, ph = (y + h >> sy) - y0;
            if (pw <= 0 || ph <= 0) continue;
            Fill(f, p, x0, y0, pw, ph, sar);
            if (show) Outline(f, p, x0, y0, pw, ph);
        }
        Send(0, f);
    }

    private static int Sum3(ReadOnlySpan<byte> row, int x) => row[x - 1] + row[x] + row[x + 1];

    private void Fill(Frame f, int plane, int x0, int y0, int w, int h, Rational sar)
    {
        int n = PlaneW(plane), rows = PlaneH(plane);
        Span<double> above = _above.AsSpan(0, w), below = _below.AsSpan(0, w), left = _left.AsSpan(0, w), right = _right.AsSpan(0, w), both = _both.AsSpan(0, w);
        ReadOnlySpan<byte> up = f.Row(plane, y0 - 1, n), down = f.Row(plane, Math.Min(y0 + h, rows - 1), n);
        for (int x = 0; x < w; x++)
        {
            (above[x], below[x]) = (Sum3(up, x0 + x), Sum3(down, x0 + x));
            double l = (double)sar.Num * (x + 1), r = (double)sar.Num * (w - x);
            (left[x], right[x], both[x]) = (l, r, l * r);
        }
        double across = (double)sar.Num * (w + 1), along = (double)sar.Den * (h + 1);
        for (int y = 0; y < h; y++)
        {
            double t = (double)sar.Den * (y + 1), b = (double)sar.Den * (h - y), tb = t * b;
            // 1/distance for each side, times all four distances; every term is an integer, so the doubles are exact
            int sumLeft = Side(f, plane, y0 + y, x0 - 1, n), sumRight = Side(f, plane, y0 + y, x0 + w, n);
            double wl = tb * sumLeft, wr = tb * sumRight, sides = tb * across;
            var d = f.Row(plane, y0 + y, n).Slice(x0, w);
            int x = 0;
            for (; x <= w - 8; x += 8)
            {
                var lo = Four(above, below, left, right, both, x);
                var hi = Four(above, below, left, right, both, x + 4);
                var v = Vector256.ConvertToInt32(Vector256.Narrow(lo, hi));
                U8.Store8(d, x, v);
            }
            for (; x < w; x++)
            {
                double num = right[x] * wl + left[x] * wr + both[x] * (b * above[x] + t * below[x]), den = 3 * (sides + both[x] * along);
                d[x] = (byte)((num + num + den) / (den + den));
            }

            Vector256<double> Four(ReadOnlySpan<double> above, ReadOnlySpan<double> below, ReadOnlySpan<double> left, ReadOnlySpan<double> right, ReadOnlySpan<double> both, int i)
            {
                var lr = Vector256.Create(both.Slice(i, 4));
                var num = Vector256.Create(right.Slice(i, 4)) * wl + Vector256.Create(left.Slice(i, 4)) * wr
                    + lr * (Vector256.Create(above.Slice(i, 4)) * b + Vector256.Create(below.Slice(i, 4)) * t);
                var den = (lr * along + Vector256.Create(sides)) * 3.0;
                return Vector256.Floor((num + num + den) / (den + den));
            }
        }

        static int Side(Frame f, int plane, int y, int x, int n) => f.Row(plane, y - 1, n)[x] + f.Row(plane, y, n)[x] + f.Row(plane, y + 1, n)[x];
    }

    private static void Outline(Frame f, int plane, int x, int y, int w, int h)
    {
        for (int i = 0; i < h; i++)
        {
            var row = f.Row(plane, y + i, x + w)[x..];
            if (i == 0 || i == h - 1) row.Clear();
            else row[0] = row[^1] = 0;
        }
    }
}
