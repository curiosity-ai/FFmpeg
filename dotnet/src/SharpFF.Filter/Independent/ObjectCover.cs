// cover_rect: covers the rectangle that find_rect has found. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: D. Shepard, "A two-dimensional interpolation function for irregularly-spaced data" (ACM National Conference 1968) for the weights by
// inverse distance; doc/filters.texi and "ffmpeg -h filter=cover_rect". Which samples are used and the precision of the weights were measured
// (dotnet/licences/independent-filters.md).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

internal sealed class ObjectCover : VideoFilter
{
    private Frame? _cover;
    private int[] _weights = [];

    protected internal override void Init()
    {
        if (Options.I("mode") != 0) return;
        if (Options.Str("cover") is not { Length: > 0 } file) throw Invalid("cover filename not set");
        _cover = FilterGraph.LoadImage(file);
        if (_cover.PixelFormat is not (PixelFormat.Yuv420p or PixelFormat.Yuvj420p)) throw Invalid("cover image is not a YUV420 image");
    }

    protected internal override void ConfigureInput(Link l)
    {
        _weights = new int[Math.Max(l.Width, l.Height) + 1];
        for (int i = 1; i < _weights.Length; i++) _weights[i] = (1 << 16) / i;
    }

    private static bool Read(Frame f, string key, out int value)
    {
        value = 0;
        return f.Metadata is { } m && m.TryGetValue(key, out var s) && int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (!Read(f, "lavfi.rect.x", out int x) | !Read(f, "lavfi.rect.y", out int y) | !Read(f, "lavfi.rect.w", out int w) | !Read(f, "lavfi.rect.h", out int h))
        {
            Send(0, f);
            return;
        }
        if (x < 0) (w, x) = (w + x, 0);
        if (y < 0) (h, y) = (h + y, 0);
        (w, h) = (Math.Min(w, In.Width - x), Math.Min(h, In.Height - y));
        if (w <= 0 || h <= 0) throw Invalid("cover_rect: the rectangle is outside of the picture");
        if (_cover is not null && (_cover.Width != w || _cover.Height != h)) throw Invalid($"cover_rect: the cover image has {_cover.Width}x{_cover.Height} samples, the rectangle {w}x{h}");
        MakeWritable(f);
        for (int p = 0; p < 3; p++)
        {
            int s = p == 0 ? 0 : 1;
            var (px, py, pw, ph) = (x >> s, y >> s, w + s >> s, h + s >> s);
            (pw, ph) = (Math.Min(pw, PlaneW(In, p) - px), Math.Min(ph, PlaneH(In, p) - py));
            if (_cover is null) Interpolate(f, p, px, py, pw, ph);
            else
                for (int i = 0; i < ph; i++) _cover.Row(p, i, pw).CopyTo(f.Row(p, py + i, px + pw)[px..]);
        }
        Send(0, f);
    }

    /// <summary>Each sample becomes the mean of the four next to the rectangle in its row and column, the closer ones with more weight.</summary>
    private void Interpolate(Frame f, int p, int x, int y, int w, int h)
    {
        int width = PlaneW(In, p);
        bool above = y > 0, below = y + h < PlaneH(In, p), before = x > 0, after = x + w < width;
        ReadOnlySpan<byte> top = above ? f.Row(p, y - 1, width).Slice(x, w) : [], bottom = below ? f.Row(p, y + h, width).Slice(x, w) : [];
        ReadOnlySpan<int> weights = _weights;
        for (int j = 0; j < h; j++)
        {
            var row = f.Row(p, y + j, width);
            int left = before ? row[x - 1] : 0, right = after ? row[x + w] : 0;
            int wt = above ? weights[j + 1] : 0, wb = below ? weights[h - j] : 0;
            var d = row.Slice(x, w);
            for (int i = 0; i < d.Length; i++)
            {
                int wl = before ? weights[i + 1] : 0, wr = after ? weights[w - i] : 0, all = wt + wb + wl + wr;
                uint sum = (uint)(left * wl) + (uint)(right * wr) + (above ? (uint)(top[i] * wt) : 0) + (below ? (uint)(bottom[i] * wb) : 0);
                d[i] = all == 0 ? (byte)0 : (byte)((sum + ((uint)all >> 1)) / (uint)all);
            }
        }
    }
}
