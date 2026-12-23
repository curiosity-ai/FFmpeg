// Port of the list handling of libavfilter/formats.c (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>A shared set of acceptable values; merged sets are unified. Null items = everything.</summary>
public sealed class ValueSet<T> where T : IEquatable<T>
{
    private ValueSet<T>? _parent;
    private List<T>? _items;

    public static ValueSet<T> All => new();
    public static ValueSet<T> Of(params ReadOnlySpan<T> items) => new() { _items = [.. items] };
    public static ValueSet<T> Of(IEnumerable<T> items) => new() { _items = [.. items] };

    public ValueSet<T> Root
    {
        get
        {
            var r = this;
            while (r._parent is { } p) r = p;
            return r;
        }
    }

    public List<T>? Items { get => Root._items; set => Root._items = value; }
    public bool IsSingle => Items is { Count: 1 };

    public static bool Intersects(ValueSet<T> a, ValueSet<T> b) => a.Items is not { } x || b.Items is not { } y || x.Exists(y.Contains);

    /// <summary>Intersects and unifies both sets (order of <paramref name="a"/>); false leaves them unchanged.</summary>
    public static bool Merge(ValueSet<T> a, ValueSet<T> b)
    {
        (a, b) = (a.Root, b.Root);
        if (a == b) return true;
        if (!Intersects(a, b)) return false;
        a._items = a._items is null ? b._items : b._items is null ? a._items : a._items.FindAll(b._items.Contains);
        b._parent = a;
        b._items = null;
        return true;
    }

    /// <summary>Makes <paramref name="v"/> the only value if it is allowed.</summary>
    public bool Reduce(T v)
    {
        if (Items is { Count: 1 } || Items is { } l && !l.Contains(v)) return false;
        Items = [v];
        return true;
    }
}

/// <summary>AVFilterFormatsConfig: what one end of a link accepts.</summary>
public sealed class LinkFormats
{
    /// <summary>PixelFormat or SampleFormat values.</summary>
    public ValueSet<int>? Formats;
    public ValueSet<int>? ColorSpaces, ColorRanges, AlphaModes, ChromaLocations, SampleRates;
    public ValueSet<ChannelLayout>? Layouts;
}

public static class FormatLists
{
    private static int[]? s_all;
    /// <summary>All software pixel formats in table order.</summary>
    public static int[] AllPixelFormats => s_all ??= [.. Enumerable.Range(0, 1024).Where(static i => PixelFormats.TryGet((PixelFormat)i) is { } d && !d.Has(PixFmtFlags.HwAccel))];
    public static readonly int[] AllSampleFormats = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
    public static readonly int[] AllColorSpaces = [2, 0, 1, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17];
    public static readonly int[] AllColorRanges = [0, 1, 2];
    public static readonly int[] AllAlphaModes = [0, 1, 2];
    public static readonly int[] AllChromaLocations = [0, 1, 2, 3, 4, 5, 6];

    public static int[] Where(Func<PixFmtDescriptor, bool> f) => [.. AllPixelFormats.Where(i => f(PixelFormats.Get((PixelFormat)i)))];
    public static int[] Of(params ReadOnlySpan<PixelFormat> f)
    {
        var r = new int[f.Length];
        for (int i = 0; i < r.Length; i++) r[i] = (int)f[i];
        return r;
    }

    /// <summary>merge_formats_internal's check: do not lose chroma or alpha when both sides have formats with it.</summary>
    public static bool CanMergePixelFormats(ValueSet<int> a, ValueSet<int> b)
    {
        if (a.Root == b.Root) return true;
        var x = a.Items ?? [.. AllPixelFormats];
        var y = b.Items ?? [.. AllPixelFormats];
        bool alpha1 = false, alpha2a = false, alpha2b = false, chroma1 = false, chroma2a = false, chroma2b = false, any = false;
        foreach (int i in y)
        {
            var d = PixelFormats.Get((PixelFormat)i);
            alpha2b |= d.Has(PixFmtFlags.Alpha);
            chroma2b |= d.NbComponents > 1;
        }
        foreach (int i in x)
        {
            var d = PixelFormats.Get((PixelFormat)i);
            alpha2a |= d.Has(PixFmtFlags.Alpha);
            chroma2a |= d.NbComponents > 1;
            if (!y.Contains(i)) continue;
            any = true;
            alpha1 |= d.Has(PixFmtFlags.Alpha);
            chroma1 |= d.NbComponents > 1;
        }
        return any && !(alpha2a && alpha2b && !alpha1) && !(chroma2a && chroma2b && !chroma1);
    }

    /// <summary>ff_fmt_is_regular_yuv: formats whose colour space and range tags mean something.</summary>
    public static bool IsRegularYuv(PixFmtDescriptor d) =>
        d.NbComponents >= 3 && !d.Has(PixFmtFlags.Rgb) && !d.Has(PixFmtFlags.Palette) && !d.Has(PixFmtFlags.Xyz) && !d.Has(PixFmtFlags.Bayer) && !d.Has(PixFmtFlags.Float);

    public static bool IsForcedFullRange(PixelFormat f) => f is PixelFormat.Yuvj420p or PixelFormat.Yuvj422p or PixelFormat.Yuvj444p or PixelFormat.Yuvj440p or PixelFormat.Yuvj411p;
}
