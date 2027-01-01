// Port of libavfilter/vf_fillborders.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class FillBordersFilter : VideoFilter
{
    private readonly byte[] _fill = new byte[4];
    private int _left, _right, _top, _bottom, _mode;

    protected internal override void ConfigureInput(Link l)
    {
        var (left, right, top, bottom, mode) = (Options.I("left"), Options.I("right"), Options.I("top"), Options.I("bottom"), Options.I("mode"));
        int w = l.Width, h = l.Height;
        long w2 = 2L * Math.Max(left, right), h2 = 2L * Math.Max(top, bottom);
        if (w < (long)left + right || w <= left || w <= right || h < (long)top + bottom || h <= top || h <= bottom || w < w2 || h < h2) throw Invalid("Borders are bigger than input frame size.");
        if (mode == 3 && (w <= w2 || h <= h2)) throw Invalid("Borders must be smaller than half the input frame size in reflect mode.");
        (_left, _right, _top, _bottom, _mode) = (left, right, top, bottom, mode);
        uint c = Options.Color("color");
        int r = (int)(c >> 24), g = (int)(c >> 16 & 255), b = (int)(c >> 8 & 255);
        var d = l.Desc;
        if (d.Has(PixFmtFlags.Rgb)) for (int i = 0; i < d.NbComponents; i++) _fill[d.Comp[i].Plane] = (byte)(c >> 24 - 8 * i);
        else (_fill[0], _fill[1], _fill[2], _fill[3]) = ((byte)Pix.RgbToYCcir(r, g, b), (byte)Pix.RgbToUCcir(r, g, b), (byte)Pix.RgbToVCcir(r, g, b), (byte)c);
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);

    protected override void OnFrame(int pad, Frame f)
    {
        var d = In.Desc;
        for (int p = 0; p < d.NbComponents; p++)
        {
            int sx = p is 1 or 2 ? d.Log2ChromaW : 0, sy = p is 1 or 2 ? d.Log2ChromaH : 0;
            if (Depth <= 8) Plane<U8>(f, p, PlaneW(p), PlaneH(p), _left >> sx, _right >> sx, _top >> sy, _bottom >> sy);
            else Plane<U16>(f, p, PlaneW(p), PlaneH(p), _left >> sx, _right >> sx, _top >> sy, _bottom >> sy);
        }
        Send(0, f);
    }

    private void Plane<T>(Frame f, int p, int w, int h, int left, int right, int top, int bottom) where T : struct, IPix
    {
        int n = w * T.Size, fill = _fill[p] << Depth - 8;
        bool wide = T.Size == 2;
        Span<byte> Row(int y) => f.Row(p, y, n);
        if (_mode == 5) { Fade<T>(f, p, w, h, left, right, top, bottom, fill); return; }
        for (int y = top; y < h - bottom; y++)
        {
            var r = Row(y);
            for (int x = 0; x < left; x++)
                T.Put(r, x, _mode switch { 0 or 6 => T.Get(r, left), 1 => T.Get(r, left * 2 - 1 - x), 2 => fill, 3 => T.Get(r, left * 2 - x), _ => T.Get(r, w - right - left + x) });
            int e = w - right;
            for (int x = 0; x < right; x++)
                T.Put(r, e + x, _mode switch { 0 or 6 => T.Get(r, e - 1), 1 => T.Get(r, e - 1 - x), 2 => fill, 3 => T.Get(r, e - 2 - x), _ => T.Get(r, left + x) });
        }
        if (_mode == 6)
        {
            for (int y = top - 1; y >= 0; y--) Margin<T>(Row(y), Row(y + 1), w);
            for (int y = h - bottom; y < h; y++) Margin<T>(Row(y), Row(y - 1), w);
            return;
        }
        for (int y = 0; y < top; y++)
            if (_mode == 2) Pix.Fill(Row(y), fill, wide);
            else Row(_mode switch { 0 => top, 1 => top * 2 - 1 - y, 3 => top * 2 - y, _ => h - bottom - top + y }).CopyTo(Row(y));
        for (int y = 0; y < bottom; y++)
            if (_mode == 2) Pix.Fill(Row(h - bottom + y), fill, wide);
            else Row(_mode switch { 0 => h - bottom - 1, 1 => h - bottom - 1 - y, 3 => h - bottom - 2 - y, _ => top + y }).CopyTo(Row(h - bottom + y));
    }

    private static void Margin<T>(Span<byte> d, ReadOnlySpan<byte> s, int w) where T : struct, IPix
    {
        T.Put(d, 0, T.Get(s, 0));
        int tail = Math.Min(w, 8) * T.Size;
        s[^tail..].CopyTo(d[^tail..]);
        for (int x = 1; x < w - 8; x++) T.Put(d, x, 3 * T.Get(s, x - 1) + 2 * T.Get(s, x) + 3 * T.Get(s, x + 1) + 4 >> 3);
    }

    private void Fade<T>(Frame f, int p, int w, int h, int left, int right, int top, int bottom, int fill) where T : struct, IPix
    {
        int depth = Depth, bottomStart = h - bottom;
        int Lerp(int src, int pos, int size) => T.Size == 1
            ? MathUtil.ClipUInt8(fill * 256 * pos / size + src * 256 * (size - pos) / size >> 8)
            : MathUtil.ClipUIntP2((int)(fill * (1L << depth) * pos / size + src * (1L << depth) * (size - pos) / size >> depth), depth);
        for (int y = 0; y < h; y++)
        {
            var r = f.Row(p, y, w * T.Size);
            if (y < top) for (int x = 0; x < w; x++) T.Put(r, x, Lerp(T.Get(r, x), top - y, top));
            if (y >= bottomStart) for (int x = 0; x < w; x++) T.Put(r, x, Lerp(T.Get(r, x), y - bottomStart, bottom));
            for (int x = 0; x < left; x++) T.Put(r, x, Lerp(T.Get(r, x), left - x, left));
            for (int x = 0; x < right; x++) T.Put(r, w - right + x, Lerp(T.Get(r, w - right + x), x, right));
        }
    }
}
