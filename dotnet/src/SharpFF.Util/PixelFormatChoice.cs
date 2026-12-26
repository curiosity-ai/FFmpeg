// Port of get_pix_fmt_score and av_find_best_pix_fmt_of_2 from libavutil/pixdesc.c (LGPL-2.1-or-later).
namespace SharpFF.Util;

/// <summary>Chooses the destination pixel format that loses the least information.</summary>
public static class PixelFormatChoice
{
    private enum Color { Na, Rgb, Gray, Yuv, YuvJpeg, Xyz }

    /// <summary>pixdesc_has_alpha: alpha channel or palette.</summary>
    public static bool HasAlpha(PixFmtDescriptor d) => d.Has(PixFmtFlags.Alpha) || d.Has(PixFmtFlags.Palette);

    private static Color ColorType(PixFmtDescriptor d) =>
        d.Has(PixFmtFlags.Palette) ? Color.Rgb : d.NbComponents is 1 or 2 ? Color.Gray : d.Name.StartsWith("yuvj", StringComparison.Ordinal) ? Color.YuvJpeg :
        d.Has(PixFmtFlags.Rgb) ? Color.Rgb : d.Has(PixFmtFlags.Xyz) ? Color.Xyz : d.NbComponents == 0 ? Color.Na : Color.Yuv;

    /// <summary>av_get_padded_bits_per_pixel.</summary>
    public static int PaddedBitsPerPixel(PixFmtDescriptor d)
    {
        int log2 = d.Log2ChromaW + d.Log2ChromaH, bits = 0;
        Span<int> steps = stackalloc int[4];
        for (int c = 0; c < d.NbComponents; c++) steps[d.Comp[c].Plane] = d.Comp[c].Step << (c is 1 or 2 ? 0 : log2);
        foreach (int s in steps) bits += s;
        if (!d.Has(PixFmtFlags.Bitstream)) bits *= 8;
        return bits >> log2;
    }

    private static int Score(PixFmtDescriptor dst, PixFmtDescriptor src, bool alpha)
    {
        if (src.Has(PixFmtFlags.HwAccel) || dst.Has(PixFmtFlags.HwAccel)) return dst.Format == src.Format ? -1 : -2;
        if (dst.Format == src.Format) return int.MaxValue;
        if (src.NbComponents == 0 || dst.NbComponents == 0) return -3;
        int score = int.MaxValue - 1;
        bool pal = dst.Format == PixelFormat.Pal8;
        var (sc, dc) = (ColorType(src), ColorType(dst));
        int n = Math.Min(src.NbComponents, pal ? 4 : dst.NbComponents);
        for (int i = 0; i < n; i++)
        {
            int depth = pal ? 7 / n : dst.Comp[i].Depth - 1, delta = src.Comp[i].Depth - 1 - depth;
            if (delta > 0) score -= 65536 >> depth;
            else if (delta < 0) score += delta;
        }

        if (dst.Log2ChromaW > src.Log2ChromaW) score -= 256 << dst.Log2ChromaW;
        if (dst.Log2ChromaH > src.Log2ChromaH) score -= 256 << dst.Log2ChromaH;
        if (dst.Log2ChromaW == 1 && src.Log2ChromaW == 0 && dst.Log2ChromaH == 1 && src.Log2ChromaH == 0) score += 512;
        if (dst.Log2ChromaW < src.Log2ChromaW) score -= 1 << (src.Log2ChromaW - dst.Log2ChromaW);
        if (dst.Log2ChromaH < src.Log2ChromaH) score -= 1 << (src.Log2ChromaH - dst.Log2ChromaH);
        if (dst.Log2ChromaW == 1 && src.Log2ChromaW == 2 && dst.Log2ChromaH == 1 && src.Log2ChromaH == 2) score += 4;

        bool colorLoss = dc switch
        {
            Color.Rgb => sc is not (Color.Rgb or Color.Gray),
            Color.Gray => sc != Color.Gray,
            Color.Yuv => sc != Color.Yuv,
            Color.YuvJpeg => sc is not (Color.YuvJpeg or Color.Yuv or Color.Gray),
            _ => sc != dc,
        };
        if (colorLoss) score -= (n * 65536) >> Math.Min(dst.Comp[0].Depth - 1, src.Comp[0].Depth - 1);
        if (dc == Color.Gray && sc != Color.Gray) score -= 2 * 65536;
        if (alpha && !HasAlpha(dst) && HasAlpha(src)) score -= 65536;
        if (pal && (sc != Color.Gray || alpha && HasAlpha(src))) score -= 65536;
        return score;
    }

    /// <summary>av_find_best_pix_fmt_of_2.</summary>
    public static PixelFormat BestOf2(PixelFormat a, PixelFormat b, PixelFormat src, bool hasAlpha)
    {
        if (PixelFormats.TryGet(a) is not { } da) return b;
        if (PixelFormats.TryGet(b) is not { } db) return a;
        var s = PixelFormats.Get(src);
        int sa = Score(da, s, hasAlpha), sb = Score(db, s, hasAlpha);
        if (sa != sb) return sa < sb ? b : a;
        int pa = PaddedBitsPerPixel(da), pb = PaddedBitsPerPixel(db);
        return pa != pb ? pb < pa ? b : a : db.NbComponents < da.NbComponents ? b : a;
    }

    /// <summary>avcodec_find_best_pix_fmt_of_list.</summary>
    public static PixelFormat BestOf(ReadOnlySpan<PixelFormat> list, PixelFormat src, bool hasAlpha)
    {
        var best = PixelFormat.None;
        foreach (var f in list) best = BestOf2(best, f, src, hasAlpha);
        return best;
    }
}
