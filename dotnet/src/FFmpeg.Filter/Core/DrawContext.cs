// Port of libavfilter/drawutils.c and the colour matrix helpers of colorspace.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>Drawing of rectangles on any little-endian 8..16 bit format.</summary>
public sealed class DrawContext
{
    public readonly PixFmtDescriptor Desc;
    public readonly int[] PixelStep = new int[4], HSub = new int[4], VSub = new int[4];
    public readonly int Planes, HSubMax, VSubMax;
    private readonly bool _mpegRange, _processAlpha;
    private readonly double[]? _rgb2yuv;

    public sealed class Color
    {
        public uint Rgba;
        public readonly byte[][] Comp = [new byte[16], new byte[16], new byte[16], new byte[16]];
    }

    private DrawContext(PixFmtDescriptor d, int csp, ColorRange range, bool processAlpha)
    {
        Desc = d;
        _processAlpha = processAlpha;
        foreach (var c in d.Comp) PixelStep[c.Plane] = c.Step;
        Planes = d.PlaneCount;
        bool rgb = d.Has(PixFmtFlags.Rgb);
        if (csp == 2) csp = rgb ? 0 : 6;
        if (!rgb) _rgb2yuv = Rgb2Yuv(csp);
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

    public static DrawContext Create(Link l, bool processAlpha = false) => new(l.Desc, l.ColorSpace, l.ColorRange, processAlpha);

    /// <summary>ff_draw_color.</summary>
    public Color MakeColor(uint rgba)
    {
        var color = new Color { Rgba = rgba };
        Span<double> rgb = [(rgba >> 24) / 255.0, (rgba >> 16 & 255) / 255.0, (rgba >> 8 & 255) / 255.0, (rgba & 255) / 255.0];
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

    private Span<byte> At(Frame f, int plane, int x, int y, int bytes)
    {
        ref var p = ref f.Planes[plane];
        return p.Buffer!.Span.Slice(p.Offset + (y >> VSub[plane]) * p.Stride + (x >> HSub[plane]) * PixelStep[plane], bytes);
    }

    /// <summary>ff_fill_rectangle.</summary>
    public void Fill(Frame dst, Color color, int x, int y, int w, int h)
    {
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
}
