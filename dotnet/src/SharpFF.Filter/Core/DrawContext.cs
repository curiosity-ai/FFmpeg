// Port of libavfilter/drawutils.c and the colour matrix helpers of colorspace.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Drawing of rectangles on any little-endian 8..16 bit format.</summary>
public sealed class DrawContext
{
    public readonly PixFmtDescriptor Desc;
    public readonly int[] PixelStep = new int[4], HSub = new int[4], VSub = new int[4];
    public readonly int Planes, HSubMax, VSubMax;
    private readonly bool _mpegRange, _premultiplied, _processAlpha;
    private readonly double[]? _rgb2yuv;

    public sealed class Color
    {
        public uint Rgba;
        public readonly byte[][] Comp = [new byte[16], new byte[16], new byte[16], new byte[16]];
    }

    private DrawContext(PixFmtDescriptor d, int csp, ColorRange range, bool premultiplied, bool processAlpha)
    {
        Desc = d;
        (_premultiplied, _processAlpha) = (premultiplied, processAlpha);
        foreach (var c in d.Comp) PixelStep[c.Plane] = c.Step;
        Planes = d.PlaneCount;
        bool rgb = d.Has(PixFmtFlags.Rgb);
        if (csp == 2) csp = rgb ? 0 : 6;
        if (!rgb) _rgb2yuv = Rgb2Yuv(csp) ?? throw SharpFFException.InvalidArgument($"drawing is not possible with the color space {csp}");
        if (range == ColorRange.Unspecified) range = FormatLists.IsForcedFullRange(d.Format) || csp == 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
        _mpegRange = range == ColorRange.Mpeg;
        HSubMax = HSub[1] = HSub[2] = d.Log2ChromaW;
        VSubMax = VSub[1] = VSub[2] = d.Log2ChromaH;
    }

    /// <summary>av_csp_luma_coeffs_from_avcsp.</summary>
    public static (double R, double G, double B)? LumaCoefficients(int csp) => csp switch
    {
        4 => (0.30, 0.59, 0.11), 5 or 6 => (0.299, 0.587, 0.114), 1 => (0.2126, 0.7152, 0.0722), 7 => (0.212, 0.701, 0.087),
        8 => (0.25, 0.5, 0.25), 0 => (1, 1, 1), 9 or 10 => (0.2627, 0.6780, 0.0593), _ => null,
    };

    /// <summary>ff_fill_rgb2yuv_table, row major.</summary>
    public static double[]? Rgb2Yuv(int csp)
    {
        if (LumaCoefficients(csp) is not var (r, g, b)) return null;
        if (csp == 8) return [0.25, 0.5, 0.25, -0.25, 0.5, -0.25, 0.5, 0, -0.5];
        if (csp == 0) return [0, 1, 0, 0, -0.5, 0.5, 0.5, -0.5, 0];
        double bs = 0.5 / (b - 1.0), rs = 0.5 / (r - 1.0);
        return [r, g, b, bs * r, bs * g, 0.5, 0.5, rs * g, rs * b];
    }

    public static bool IsSupported(PixFmtDescriptor d)
    {
        if (d.Has(PixFmtFlags.BigEndian) || (d.Flags & ~(PixFmtFlags.Planar | PixFmtFlags.Rgb | PixFmtFlags.Alpha)) != 0 || d.Comp.Length == 0) return false;
        int bytes = 0;
        Span<int> step = stackalloc int[4];
        foreach (var c in d.Comp)
        {
            if (c.Depth is < 8 or > 16 || c.Shift != 0 && ((c.Shift + c.Depth) & 7) != 0) return false;
            int db = (c.Depth + 7) / 8;
            if (bytes != 0 && bytes != db) return false;
            bytes = db;
            if (db * (c.Offset + 1) > 16 || c.Offset % db != 0 || step[c.Plane] != 0 && step[c.Plane] != c.Step || c.Step >= 8) return false;
            step[c.Plane] = c.Step;
        }
        return true;
    }

    public static int[] SupportedFormats() => FormatLists.Where(IsSupported);

    public static DrawContext Create(Link l, bool processAlpha = false) => new(l.Desc, l.ColorSpace, l.ColorRange, l.AlphaMode == 1, processAlpha);

    /// <summary>ff_draw_init: the matrix, range and alpha mode of the link are left out.</summary>
    public static DrawContext CreateDefault(PixFmtDescriptor d) => new(d, 2, ColorRange.Unspecified, false, false);

    /// <summary>ff_draw_color.</summary>
    public Color MakeColor(uint rgba)
    {
        var color = new Color { Rgba = rgba };
        Span<double> rgb = [(rgba >> 24) / 255.0, (rgba >> 16 & 255) / 255.0, (rgba >> 8 & 255) / 255.0, (rgba & 255) / 255.0];
        if (_premultiplied) for (int i = 0; i < 3; i++) rgb[i] *= rgb[3];
        Span<double> yuv = [rgb[0], rgb[1], rgb[2], rgb[3]];
        if (_rgb2yuv is { } m) for (int i = 0; i < 3; i++) yuv[i] = rgb[0] * m[3 * i] + rgb[1] * m[3 * i + 1] + rgb[2] * m[3 * i + 2];
        for (int i = 0; i < 3; i++)
        {
            bool chroma = _rgb2yuv is not null && i > 0;
            if (_mpegRange)
            {
                yuv[i] *= (chroma ? 224.0 : 219.0) / 255.0;
                yuv[i] += (chroma ? 128.0 : 16.0) / 255.0;
            }
            else if (chroma) yuv[i] += 0.5;
        }
        if (Desc.NbComponents <= 2) yuv[1] = yuv[3];
        for (int i = 0; i < Desc.NbComponents; i++)
        {
            var c = Desc.Comp[i];
            uint val = (uint)(yuv[i] * ((1 << (c.Depth + c.Shift)) - 1) + 0.5);
            if (c.Depth > 8) BinaryPrimitives.WriteUInt16LittleEndian(color.Comp[c.Plane].AsSpan(c.Offset), (ushort)val);
            else color.Comp[c.Plane][c.Offset] = (byte)val;
        }
        return color;
    }

    /// <summary>ff_draw_round_to_sub with round_dir -1.</summary>
    public int RoundDown(bool vertical, int v)
    {
        int s = vertical ? VSubMax : HSubMax;
        return v >> s << s;
    }

    /// <summary>ff_draw_round_to_sub with round_dir 0.</summary>
    public int RoundNear(bool vertical, int v)
    {
        int s = vertical ? VSubMax : HSubMax;
        return s == 0 ? v : v + (1 << s - 1) >> s << s;
    }

    /// <summary>ff_draw_round_to_sub with round_dir +1.</summary>
    public int RoundUp(bool vertical, int v)
    {
        int s = vertical ? VSubMax : HSubMax;
        return v + (1 << s) - 1 >> s << s;
    }

    private Span<byte> At(Frame f, int plane, int x, int y, int bytes)
    {
        ref var p = ref f.Planes[plane];
        return p.Buffer!.Span.Slice(p.Offset + (y >> VSub[plane]) * p.Stride + (x >> HSub[plane]) * PixelStep[plane], bytes);
    }

    /// <summary>ff_fill_rectangle. Rows below the picture, which C writes past its end for very small sizes, are left out.</summary>
    public void Fill(Frame dst, Color color, int x, int y, int w, int h)
    {
        h = Math.Min(h, dst.Height - y);
        for (int p = 0; p < Planes; p++)
        {
            int wp = MathUtil.CeilRShift(w, HSub[p]), hp = MathUtil.CeilRShift(h, VSub[p]), step = PixelStep[p];
            if (hp <= 0) return;
            if (wp <= 0) continue;
            var first = At(dst, p, x, y, wp * step);
            if (step == 1) first.Fill(color.Comp[p][0]);
            else for (int i = 0; i < wp; i++) color.Comp[p].AsSpan(0, step).CopyTo(first[(i * step)..]);
            ref var pl = ref dst.Planes[p];
            int o = pl.Offset + (y >> VSub[p]) * pl.Stride + (x >> HSub[p]) * step;
            for (int i = 1; i < hp; i++) first.CopyTo(pl.Buffer!.Span.Slice(o + i * pl.Stride, wp * step));
        }
    }

    /// <summary>ff_copy_rectangle2.</summary>
    public void Copy(Frame dst, Frame src, int dx, int dy, int sx, int sy, int w, int h)
    {
        for (int p = 0; p < Planes; p++)
        {
            int wp = MathUtil.CeilRShift(w, HSub[p]) * PixelStep[p], hp = MathUtil.CeilRShift(h, VSub[p]);
            for (int y = 0; y < hp; y++) At(src, p, sx, sy + (y << VSub[p]), wp).CopyTo(At(dst, p, dx, dy + (y << VSub[p]), wp));
        }
    }

    // ----- blending -----

    private static void ClipInterval(int max, ref int x, ref int w, out int dx)
    {
        dx = 0;
        if (x < 0)
        {
            dx = -x;
            w += x;
            x = 0;
        }
        if (x + w > max) w = max - x;
    }

    /// <summary>subsampling_bounds: start + (w units) + end pixels.</summary>
    private static void Bounds(int sub, int x, ref int w, out int start, out int end)
    {
        int mask = (1 << sub) - 1;
        start = Math.Min(-x & mask, w);
        w -= start;
        end = w & mask;
        w >>= sub;
    }

    private bool HasUnprocessedAlpha => Desc.Has(PixFmtFlags.Alpha) && !_processAlpha;

    /// <summary>Component value of the colour as blended; an alpha component is covered fully.</summary>
    private uint Value(Color color, int comp)
    {
        var c = Desc.Comp[comp];
        if (Desc.Has(PixFmtFlags.Alpha) && comp == Desc.NbComponents - 1) return c.Depth <= 8 ? 0xFFu : (1u << c.Depth) - 1;
        return c.Depth <= 8 ? color.Comp[c.Plane][c.Offset] : BinaryPrimitives.ReadUInt16LittleEndian(color.Comp[c.Plane].AsSpan(c.Offset));
    }

    private static void Blend8(ref byte d, uint src, uint alpha) => d = (byte)(d * (0x1010101 - alpha) + src * alpha >> 24);
    private static void Blend16(Span<byte> d, uint src, uint alpha) =>
        BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(d) * (0x10001 - alpha) + src * alpha >> 16));

    private static void BlendLine(Span<byte> d, uint src, uint alpha, bool wide, int dx, int w, int hsub, int left, int right)
    {
        int o = 0;
        if (left > 0) Pixel(d, (uint)left * alpha >> hsub);
        if (left > 0) o = dx;
        int x = 0;
        if (dx == 1 && !wide)
        {
            var (keep, add) = (Vector256.Create(0x1010101 - alpha), Vector256.Create(alpha * src));
            for (; x <= w - 32; x += 32, o += 32)
            {
                var r = d.Slice(o, 32);
                var (l, h) = Vector256.Widen(Vector256.Create((ReadOnlySpan<byte>)r));
                var ((a0, a1), (a2, a3)) = (Vector256.Widen(l), Vector256.Widen(h));
                Vector256.Narrow(Vector256.Narrow(a0 * keep + add >>> 24, a1 * keep + add >>> 24), Vector256.Narrow(a2 * keep + add >>> 24, a3 * keep + add >>> 24)).CopyTo(r);
            }
        }
        for (; x < w; x++, o += dx) Pixel(d[o..], alpha);
        if (right > 0) Pixel(d[o..], (uint)right * alpha >> hsub);

        void Pixel(Span<byte> p, uint a)
        {
            if (wide) Blend16(p, src, a);
            else Blend8(ref p[0], src, a);
        }
    }

    /// <summary>ff_blend_rectangle.</summary>
    public void BlendRectangle(Frame dst, Color color, int x0, int y0, int w, int h)
    {
        ClipInterval(dst.Width, ref x0, ref w, out _);
        ClipInterval(dst.Height, ref y0, ref h, out _);
        uint a = color.Rgba & 255;
        if (w <= 0 || h <= 0 || a == 0) return;
        bool wide = Desc.Comp[0].Depth > 8;
        uint alpha = wide ? 0x101 * a + 2 : 0x10203 * a + 2;
        int comps = Desc.NbComponents - (HasUnprocessedAlpha ? 1 : 0);
        for (int i = 0; i < comps; i++)
        {
            var c = Desc.Comp[i];
            int p = c.Plane, ws = w, hs = h, step = PixelStep[p];
            Bounds(HSub[p], x0, ref ws, out int left, out int right);
            Bounds(VSub[p], y0, ref hs, out int top, out int bottom);
            ref var pl = ref dst.Planes[p];
            int o = pl.Offset + (y0 >> VSub[p]) * pl.Stride + (x0 >> HSub[p]) * step + c.Offset;
            uint src = Value(color, i);
            for (int y = top > 0 ? -1 : 0; y < hs + (bottom > 0 ? 1 : 0); y++, o += pl.Stride)
                BlendLine(pl.Buffer!.Span[o..], src, y < 0 || y >= hs ? alpha >> 1 : alpha, wide, step, ws, HSub[p], left, right);
        }
    }

    /// <summary>ff_blend_mask; <paramref name="l2depth"/> is log2 of the bits per mask sample.</summary>
    public void BlendMask(Frame dst, Color color, ReadOnlySpan<byte> mask, int stride, int mw, int mh, int l2depth, int x0, int y0)
    {
        ClipInterval(dst.Width, ref x0, ref mw, out int xm0);
        ClipInterval(dst.Height, ref y0, ref mh, out int ym0);
        uint a = color.Rgba & 255;
        if (mw <= 0 || mh <= 0 || a == 0) return;
        mask = mask[(ym0 * stride)..];
        bool wide = Desc.Comp[0].Depth > 8;
        uint alpha = wide ? 0x101 * a + 2 >> 8 : 0x10307 * a + 3 >> 8;
        int comps = Desc.NbComponents - (HasUnprocessedAlpha ? 1 : 0);
        for (int i = 0; i < comps; i++)
        {
            var c = Desc.Comp[i];
            int p = c.Plane, ws = mw, hs = mh, step = PixelStep[p], hsub = HSub[p], vsub = VSub[p];
            Bounds(hsub, x0, ref ws, out int left, out int right);
            Bounds(vsub, y0, ref hs, out int top, out int bottom);
            ref var pl = ref dst.Planes[p];
            int o = pl.Offset + (y0 >> vsub) * pl.Stride + (x0 >> hsub) * step + c.Offset, my = 0;
            uint src = Value(color, i);
            for (int y = top > 0 ? -1 : 0; y < hs + (bottom > 0 ? 1 : 0); y++, o += pl.Stride)
            {
                int band = y < 0 ? top : y >= hs ? bottom : 1 << vsub, xm = xm0;
                var line = pl.Buffer!.Span[o..];
                var m = mask[(my * stride)..];
                my += band;
                int x = 0;
                if (left > 0) { Pixel(line, m, left, band, xm); x = step; xm += left; }
                for (int k = 0; k < ws; k++, x += step, xm += 1 << hsub) Pixel(line[x..], m, 1 << hsub, band, xm);
                if (right > 0) Pixel(line[x..], m, right, band, xm);
            }

            void Pixel(Span<byte> d, ReadOnlySpan<byte> m, int pw, int ph, int xm)
            {
                uint t = 0;
                int shift = 3 - l2depth, mod = 7 >> l2depth, bits = (1 << (1 << l2depth)) - 1;
                for (int y = 0; y < ph; y++)
                    for (int x = xm; x < xm + pw; x++) t += (uint)(m[y * stride + (x >> shift)] >> ((~x & mod) << l2depth) & bits);
                uint cover = (t * (255 / (uint)bits) >> hsub + vsub) * alpha;
                if (wide) Blend16(d, src, cover);
                else Blend8(ref d[0], src, cover);
            }
        }
    }
}
