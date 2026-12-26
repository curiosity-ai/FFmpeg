// Port of the lookup part of libavutil/pixdesc.c and libavutil/imgutils.c (LGPL-2.1-or-later).
// The data itself is generated from the C library: see PixelFormat.g.cs.
using System.Collections.Frozen;

namespace SharpFF.Util;

[Flags]
public enum PixFmtFlags : ulong
{
    BigEndian = 1 << 0, Palette = 1 << 1, Bitstream = 1 << 2, HwAccel = 1 << 3, Planar = 1 << 4,
    Rgb = 1 << 5, Alpha = 1 << 7, Bayer = 1 << 8, Float = 1 << 9, Xyz = 1 << 10,
}

/// <summary>AVComponentDescriptor.</summary>
public readonly record struct ComponentDescriptor(int Plane, int Step, int Offset, int Shift, int Depth);

/// <summary>AVPixFmtDescriptor.</summary>
public sealed record PixFmtDescriptor(PixelFormat Format, string Name, int NbComponents, int Log2ChromaW, int Log2ChromaH,
    PixFmtFlags Flags, ComponentDescriptor[] Comp, string? Alias)
{
    public bool Has(PixFmtFlags f) => (Flags & f) != 0;
    /// <summary>av_pix_fmt_count_planes.</summary>
    public int PlaneCount { get; } = Comp.Length == 0 ? 0 : Comp.Max(static c => c.Plane) + 1;
    /// <summary>av_get_bits_per_pixel.</summary>
    public int BitsPerPixel { get; } = Comp.Select((c, i) => c.Depth << (i is 1 or 2 ? 0 : Log2ChromaW + Log2ChromaH)).Sum() >> (Log2ChromaW + Log2ChromaH);
    public int ChromaWidth(int w) => MathUtil.CeilRShift(w, Log2ChromaW);
    public int ChromaHeight(int h) => MathUtil.CeilRShift(h, Log2ChromaH);

    /// <summary>av_image_get_linesize: used bytes per row of a plane (no alignment).</summary>
    public int LineSize(int plane, int width)
    {
        if (Has(PixFmtFlags.HwAccel)) throw SharpFFException.NotSupported("hardware pixel format");
        if (Has(PixFmtFlags.Palette) && plane == 1) return 256 * 4;
        int maxStep = 0, maxStepComp = 0;
        for (int i = 0; i < Comp.Length; i++)
            if (Comp[i].Plane == plane && Comp[i].Step > maxStep) (maxStep, maxStepComp) = (Comp[i].Step, i);
        int s = maxStepComp is 1 or 2 ? Log2ChromaW : 0;
        int line = maxStep * MathUtil.CeilRShift(width, s);
        return Has(PixFmtFlags.Bitstream) ? (line + 7) >> 3 : line;
    }

    /// <summary>Number of rows of a plane.</summary>
    public int PlaneHeight(int plane, int height) =>
        Has(PixFmtFlags.Palette) && plane == 1 ? 1 : plane is 1 or 2 ? MathUtil.CeilRShift(height, Log2ChromaH) : height;
}

public static partial class PixelFormats
{
    private static readonly PixFmtDescriptor?[] s_table = BuildTable();
    private static readonly FrozenDictionary<string, PixelFormat> s_byName = BuildNames();

    private static FrozenDictionary<string, PixelFormat> BuildNames()
    {
        var d = new Dictionary<string, PixelFormat>();
        foreach (var e in s_table)
        {
            if (e is null) continue;
            d.TryAdd(e.Name, e.Format);
            if (e.Alias is not null) foreach (var a in e.Alias.Split(',')) d.TryAdd(a, e.Format);
        }
        return d.ToFrozenDictionary();
    }

    /// <summary>av_pix_fmt_desc_get; null for None/unknown.</summary>
    public static PixFmtDescriptor? TryGet(PixelFormat f) => (uint)f < (uint)s_table.Length ? s_table[(int)f] : null;
    public static PixFmtDescriptor Get(PixelFormat f) => TryGet(f) ?? throw SharpFFException.InvalidArgument($"unknown pixel format {f}");
    public static string GetName(PixelFormat f) => TryGet(f)?.Name ?? "none";
    /// <summary>av_get_pix_fmt, including the native-endian fallback ("yuv420p10" -> "yuv420p10le").</summary>
    public static PixelFormat FromName(string name) =>
        s_byName.TryGetValue(name, out var f) || s_byName.TryGetValue(name + "le", out f) ? f :
        name switch { "rgb32" => PixelFormat.Bgra, "bgr32" => PixelFormat.Rgba, _ => PixelFormat.None };

    /// <summary>av_image_get_buffer_size with align=1.</summary>
    public static int GetBufferSize(PixelFormat f, int width, int height)
    {
        var d = Get(f);
        long size = 0;
        for (int p = 0; p < d.PlaneCount; p++) size += (long)d.LineSize(p, width) * d.PlaneHeight(p, height);
        if (d.Has(PixFmtFlags.Palette)) size += 256 * 4;
        return checked((int)size);
    }
}
