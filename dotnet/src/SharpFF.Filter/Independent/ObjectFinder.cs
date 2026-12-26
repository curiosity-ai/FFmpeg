// find_rect: finds a picture in the frames by template matching. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: J. P. Lewis, "Fast Normalized Cross-Correlation" (Vision Interface 1995): the coefficient, with the sums of the windows from running
// sums; coarse-to-fine search in a pyramid as in P. Burt, "Fast filter transforms for image processing" (1981); doc/filters.texi and
// "ffmpeg -h filter=find_rect". The score (1 - |coefficient|) and the ranges of the searches were measured (dotnet/licences/independent-filters.md).
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

internal sealed class ObjectFinder : VideoFilter
{
    /// <summary>How far the object is looked for around a position: of the last frame, and of the level above.</summary>
    private const int LastRange = 8, LevelRange = 4;

    /// <summary>One level of the pyramid: a picture, and the sums of its samples and of their squares above and left of each one.</summary>
    private sealed class Level(int w, int h)
    {
        public readonly int W = w, H = h, Stride = w + 32;
        public readonly byte[] Data = new byte[(w + 32) * h];
        public long[] Sum = [], Squares = [];

        public ReadOnlySpan<byte> Row(int x, int y, int n) => Data.AsSpan(y * Stride + x, n);

        public void Accumulate()
        {
            int s = W + 1;
            if (Sum.Length == 0) (Sum, Squares) = (new long[s * (H + 1)], new long[s * (H + 1)]);
            for (int y = 0; y < H; y++)
            {
                var row = Row(0, y, W);
                Span<long> a = Sum.AsSpan(y * s, 2 * s), b = Squares.AsSpan(y * s, 2 * s);
                Span<long> a0 = a[..s], a1 = a[s..], b0 = b[..s], b1 = b[s..];
                long sum = 0, squares = 0;
                for (int x = 0; x < row.Length; x++)
                {
                    int v = row[x];
                    sum += v;
                    squares += v * v;
                    a1[x + 1] = a0[x + 1] + sum;
                    b1[x + 1] = b0[x + 1] + squares;
                }
            }
        }

        public long Window(long[] t, int x, int y, int w, int h)
        {
            int a = y * (W + 1) + x, b = a + h * (W + 1);
            return t[b + w] - t[b] - t[a + w] + t[a];
        }

        /// <summary>Fills this level with the means of 2x2 samples.</summary>
        public void Shrink(Level from)
        {
            for (int y = 0; y < H; y++)
            {
                // the last row and column count twice if there is an odd number of them
                int top = 2 * y, bottom = Math.Min(top + 1, from.H - 1), last = from.W - 1;
                ReadOnlySpan<byte> a = from.Row(0, top, from.W), b = from.Row(0, bottom, from.W);
                var d = Data.AsSpan(y * Stride, W);
                int x = 0;
                for (; x <= from.W / 2 - 16; x += 16)
                {
                    var v = Pairs(Vector256.Create(a.Slice(2 * x, 32))) + Pairs(Vector256.Create(b.Slice(2 * x, 32))) + Vector256.Create((ushort)2) >>> 2;
                    Vector128.Narrow(v.GetLower(), v.GetUpper()).CopyTo(d[x..]);
                }
                for (; x < W; x++) d[x] = (byte)(a[2 * x] + a[Math.Min(2 * x + 1, last)] + b[2 * x] + b[Math.Min(2 * x + 1, last)] + 2 >> 2);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static Vector256<ushort> Pairs(Vector256<byte> v) => (v.AsUInt16() & Vector256.Create((ushort)255)) + (v.AsUInt16() >>> 8);
        }
    }

    private readonly record struct Match(int X, int Y, double Score);

    private Level[] _object = [], _frame = [];
    private double _threshold;
    private bool _discard;
    private int _x0, _y0, _x1, _y1;
    private Match _last;

    protected internal override void Init()
    {
        if (Options.Str("object") is not { Length: > 0 } file) throw Invalid("object filename not set");
        var image = FilterGraph.LoadImage(file);
        if (image.PixelFormat != PixelFormat.Gray) throw Invalid("object image is not a grayscale image");
        _object = Pyramid(image.Width, image.Height);
        Load(_object, image);
        foreach (var l in _object) l.Accumulate();
        (_threshold, _discard) = (Options.F("threshold"), Options.B("discard"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        _frame = Pyramid(l.Width, l.Height);
        (_x0, _y0) = (Options.I("xmin"), Options.I("ymin"));
        (_x1, _y1) = (Math.Min(Options.I("xmax"), l.Width - _object[0].W), Math.Min(Options.I("ymax"), l.Height - _object[0].H));
    }

    private Level[] Pyramid(int w, int h)
    {
        var p = new Level[Options.I("mipmaps")];
        for (int i = 0; i < p.Length; i++) p[i] = new Level(w >> i, h >> i);
        return p;
    }

    private static void Load(Level[] pyramid, Frame f)
    {
        var first = pyramid[0];
        for (int y = 0; y < first.H; y++) f.Row(0, y, first.W).CopyTo(first.Data.AsSpan(y * first.Stride));
        for (int i = 1; i < pyramid.Length; i++) pyramid[i].Shrink(pyramid[i - 1]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        Load(_frame, f);
        foreach (var l in _frame) l.Accumulate();
        // the object is often where it was before
        var best = Search(0, new(0, 0, double.MaxValue), _last.X - LastRange, _last.Y - LastRange, _last.X + LastRange, _last.Y + LastRange);
        int top = _frame.Length - 1;
        var m = Search(top, new(0, 0, double.MaxValue), 0, 0, int.MaxValue, int.MaxValue);
        for (int i = top - 1; i >= 0; i--)
            m = Search(i, new(2 * m.X, 2 * m.Y, double.MaxValue), 2 * m.X - LevelRange, 2 * m.Y - LevelRange, 2 * m.X + LevelRange, 2 * m.Y + LevelRange);
        if (m.Score < best.Score) best = m;

        if (best.Score > _threshold)
        {
            if (_discard) Graph.Recycle(f);
            else Send(0, f);
            return;
        }
        _last = best;
        Meta(f, "lavfi.rect.w", _object[0].W);
        Meta(f, "lavfi.rect.h", _object[0].H);
        Meta(f, "lavfi.rect.x", best.X);
        Meta(f, "lavfi.rect.y", best.Y);
        Meta(f, "lavfi.rect.score", best.Score.ToString("F6", CultureInfo.InvariantCulture));
        Send(0, f);
    }

    /// <summary>The first position with the smallest score in a rectangle, both ends included, cut to the one of the options.</summary>
    private Match Search(int level, Match best, int x0, int y0, int x1, int y1)
    {
        (x0, y0) = (Math.Max(x0, _x0 >> level), Math.Max(y0, _y0 >> level));
        (x1, y1) = (Math.Min(x1, _x1 >> level), Math.Min(y1, _y1 >> level));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double s = Score(_frame[level], _object[level], x, y);
                if (s < best.Score) best = new(x, y, s);
            }
        return best;
    }

    private static double Score(Level f, Level o, int x, int y)
    {
        long n = o.W * o.H;
        if (n == 0) return 1;
        long sumF = f.Window(f.Sum, x, y, o.W, o.H), sumO = o.Sum[^1];
        long varF = n * f.Window(f.Squares, x, y, o.W, o.H) - sumF * sumF, varO = n * o.Squares[^1] - sumO * sumO;
        if (varF == 0 || varO == 0) return 1;
        long product = 0;
        for (int i = 0; i < o.H; i++) product += Dot(f.Row(x, y + i, o.W), o.Row(0, i, o.W));
        return 1 - Math.Abs((n * product - sumF * sumO) / Math.Sqrt((double)varF * varO));
    }

    private static int Dot(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int i = 0, r = 0;
        var sum = Vector256<int>.Zero;
        for (; i <= a.Length - 16; i += 16)
            sum += Pix.MulAdd(Vector256.WidenLower(Vector128.Create(a.Slice(i, 16)).ToVector256()).AsInt16(), Vector256.WidenLower(Vector128.Create(b.Slice(i, 16)).ToVector256()).AsInt16());
        r = Vector256.Sum(sum);
        for (; i < a.Length; i++) r += a[i] * b[i];
        return r;
    }
}
