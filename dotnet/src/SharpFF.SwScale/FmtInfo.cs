using System.Collections.Concurrent;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.SwScale;

/// <summary>Format predicates of swscale_internal.h, precomputed per format.</summary>
internal sealed class FmtInfo
{
    private static readonly ConcurrentDictionary<PixelFormat, FmtInfo> s_cache = new();
    public static FmtInfo Get(PixelFormat f) => s_cache.GetOrAdd(f, static k => new FmtInfo(PixelFormats.Get(k)));

    public readonly PixFmtDescriptor Desc;
    public readonly PixelFormat Fmt;
    public readonly bool BE, Is16, IsN, IsMono, IsGray, IsYuv, IsAnyRgb, IsAlpha, IsPacked, IsPlanar, IsPlanarYuv, IsPlanarRgb, IsPackedRgb,
        IsSemiPlanar, IsHighBits, IsSwappedChroma, UsePal, IsFloat, IsFloat16, IsBayer, IsRgbInInt, IsBgrInInt;
    public readonly int Depth, Bpp;

    private FmtInfo(PixFmtDescriptor d)
    {
        Desc = d;
        Fmt = d.Format;
        BE = d.Has(PixFmtFlags.BigEndian);
        Depth = d.Comp.Length > 0 ? d.Comp[0].Depth : 0;
        Is16 = Depth == 16;
        IsN = Depth is >= 9 and <= 14;
        IsMono = Fmt is Monow or Monob;
        bool pal = d.Has(PixFmtFlags.Palette), rgb = d.Has(PixFmtFlags.Rgb), planar = d.Has(PixFmtFlags.Planar);
        IsGray = !pal && d.NbComponents <= 2 && !IsMono && !d.Has(PixFmtFlags.HwAccel);
        IsYuv = !rgb && d.NbComponents >= 2;
        IsAnyRgb = rgb || IsMono;
        IsAlpha = Fmt == Pal8 || d.Has(PixFmtFlags.Alpha);
        IsPacked = (d.NbComponents >= 2 && !planar) || Fmt is Pal8 or Monow or Monob;
        IsPlanar = d.NbComponents >= 2 && planar;
        IsPlanarYuv = planar && IsYuv;
        IsPlanarRgb = planar && rgb;
        IsPackedRgb = rgb && !planar && !d.Has(PixFmtFlags.Bayer);
        IsSemiPlanar = IsPlanarYuv && d.Comp[1].Plane == d.Comp[2].Plane;
        IsHighBits = !d.Has(PixFmtFlags.Bitstream) && !d.Has(PixFmtFlags.HwAccel) && d.Comp.Length > 0;
        foreach (var c in d.Comp)
            if (c.Shift == 0 || ((c.Shift + c.Depth) & 7) != 0) IsHighBits = false;
        IsSwappedChroma = IsYuv && !(d.Has(PixFmtFlags.Alpha) && d.NbComponents < 4) && d.NbComponents >= 3 &&
            (!IsPlanarYuv || IsSemiPlanar ? d.Comp[1].Offset > d.Comp[2].Offset : d.Comp[1].Plane > d.Comp[2].Plane);
        UsePal = Fmt is Pal8 or Bgr4_byte or Bgr8 or Gray or Rgb4_byte or Rgb8;
        IsFloat = d.Has(PixFmtFlags.Float);
        IsFloat16 = IsFloat && Depth == 16;
        IsBayer = d.Has(PixFmtFlags.Bayer);
        Bpp = d.BitsPerPixel;
        IsRgbInInt = Fmt is Rgb48be or Rgb48le or Bgra or Abgr or Rgb24 or Rgb565be or Rgb565le or Rgb555be or Rgb555le or Rgb444be or Rgb444le
            or Rgb8 or Rgb4 or Rgb4_byte or Rgba64be or Rgba64le or Monob or Monow;
        IsBgrInInt = Fmt is Bgr48be or Bgr48le or Rgba or Argb or Bgr24 or Bgr565be or Bgr565le or Bgr555be or Bgr555le or Bgr444be or Bgr444le
            or Bgr8 or Bgr4 or Bgr4_byte or Bgra64be or Bgra64le or Monob or Monow;
    }

    /// <summary>handle_jpeg.</summary>
    public static PixelFormat Unjpeg(PixelFormat f, ref bool range)
    {
        PixelFormat r = f switch
        {
            Yuvj420p => Yuv420p, Yuvj411p => Yuv411p, Yuvj422p => Yuv422p, Yuvj444p => Yuv444p, Yuvj440p => Yuv440p, _ => f,
        };
        if (r != f || Get(f).IsGray) range = true;
        return r;
    }

    /// <summary>handle_0alpha; returns the substituted format and the 1-based alpha byte position (0 = none).</summary>
    public static PixelFormat Handle0Alpha(PixelFormat f, out int alphaPos)
    {
        switch (f)
        {
            case _0bgr: alphaPos = 1; return Abgr;
            case Bgr0: alphaPos = 4; return Bgra;
            case _0rgb: alphaPos = 1; return Argb;
            case Rgb0: alphaPos = 4; return Rgba;
            default: alphaPos = 0; return f;
        }
    }

    public static PixelFormat SwapEndian(PixelFormat f)
    {
        string n = PixelFormats.GetName(f);
        if (n.EndsWith("le", StringComparison.Ordinal)) return PixelFormats.FromName(n[..^2] + "be");
        if (n.EndsWith("be", StringComparison.Ordinal)) return PixelFormats.FromName(n[..^2] + "le");
        return None;
    }
}
