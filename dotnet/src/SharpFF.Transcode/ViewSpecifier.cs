// Port of the view selection of fftools/ffmpeg_opt.c and fftools/ffmpeg_dec.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Transcode;

internal enum ViewSpecifierType { None, Index, Id, Position, All }

/// <summary>ViewSpecifier: selects a view of a multiview stream, e.g. "view:1", "view:all", "vidx:0" or "vpos:left".</summary>
internal readonly record struct ViewSpecifier(ViewSpecifierType Type, uint Value)
{
    private const uint Left = 1, Right = 2;

    /// <summary>view_specifier_parse: removes the specifier from the start of <paramref name="s"/>.</summary>
    public static ViewSpecifier Parse(ref string s)
    {
        if (s.StartsWith("view:all")) return Take(ref s, 8, ViewSpecifierType.All, 0);
        if (s.StartsWith("view:")) return Number(ref s, ViewSpecifierType.Id, "ID");
        if (s.StartsWith("vidx:")) return Number(ref s, ViewSpecifierType.Index, "index");
        if (!s.StartsWith("vpos:")) return default;
        if (s.AsSpan(5).StartsWith("left") && End(s, 9)) return Take(ref s, 9, ViewSpecifierType.Position, Left);
        if (s.AsSpan(5).StartsWith("right") && End(s, 10)) return Take(ref s, 10, ViewSpecifierType.Position, Right);
        throw SharpFFException.InvalidArgument($"Invalid view position: {s[5..]}");
    }

    private static bool End(string s, int i) => i == s.Length || !char.IsAsciiLetterOrDigit(s[i]);

    private static ViewSpecifier Take(ref string s, int n, ViewSpecifierType type, uint value)
    {
        s = s[n..];
        return new(type, value);
    }

    private static ViewSpecifier Number(ref string s, ViewSpecifierType type, string what)
    {
        int b = 5, e;
        bool hex = s.AsSpan(b).StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (hex) b += 2;
        for (e = b; e < s.Length && (hex ? char.IsAsciiHexDigit(s[e]) : char.IsAsciiDigit(s[e]));) e++;
        if (!uint.TryParse(s.AsSpan(b, e - b), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, null, out uint v))
            throw SharpFFException.InvalidArgument($"Invalid view {what}: {s[5..]}");
        return Take(ref s, e, type, v);
    }
}

/// <summary>The views that the consumers of one decoder asked for.</summary>
internal sealed class ViewSelection(bool exitOnError)
{
    private static readonly ViewSpecifier s_base = new(ViewSpecifierType.Index, 0);
    private readonly List<ViewSpecifier> _requests = [];
    private (int Id, ulong Outputs)[] _map = [];

    /// <summary>Whether anything but the base view is wanted.</summary>
    public bool NeedsViews => _requests.Count > 0 && !(_requests.Count == 1 && _requests[0] == s_base);

    /// <summary>dec_request_view: returns the decoder output that delivers the view.</summary>
    public int Request(ViewSpecifier v)
    {
        if (v.Type == ViewSpecifierType.None) v = s_base;
        int i = _requests.IndexOf(v);
        if (i >= 0) return i;
        if (_requests.Count >= 64) throw SharpFFException.NotSupported("Too many view specifiers");
        _requests.Add(v);
        return _requests.Count - 1;
    }

    /// <summary>The outputs that get a frame of a view, as a bit mask.</summary>
    public ulong OutputsOf(int viewId)
    {
        foreach (var (id, outputs) in _map)
            if (id == viewId) return outputs != 0 ? outputs : 1;
        return 1;
    }

    /// <summary>multiview_setup: the views to decode for the sequence that starts.</summary>
    public int[] Select(int[] ids, int[] positions)
    {
        if (!NeedsViews) return [];
        if (ids.Length == 0) (ids, positions) = ([0], [3]);
        _map = [.. ids.Select(static id => (id, 0UL))];
        for (int i = 0; i < _requests.Count; i++)
        {
            var r = _requests[i];
            if (r.Type == ViewSpecifierType.All)
            {
                for (int j = 0; j < _map.Length; j++) _map[j].Outputs |= 1UL << i;
                continue;
            }
            int view = r.Type switch
            {
                ViewSpecifierType.Index => r.Value < ids.Length ? (int)r.Value : -1,
                ViewSpecifierType.Id => Array.IndexOf(ids, (int)r.Value),
                _ => Array.IndexOf(positions, (int)r.Value),
            };
            if (view >= 0)
            {
                _map[view].Outputs |= 1UL << i;
                continue;
            }
            string message = $"View with {r.Type switch { ViewSpecifierType.Index => "index", ViewSpecifierType.Id => "ID", _ => "position" }} {r.Value} requested, but is not available in the video sequence";
            if (exitOnError) throw SharpFFException.InvalidArgument(message);
            Log.Warn(message);
        }
        int[] wanted = [.. _map.Where(static v => v.Outputs != 0).Select(static v => v.Id)];
        return wanted.Length > 0 ? wanted : throw SharpFFException.InvalidArgument("No views were selected for decoding");
    }
}
