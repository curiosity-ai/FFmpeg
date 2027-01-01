// Port of ff_url_decompose and ff_make_absolute_url2 of libavformat/url.c (LGPL-2.1-or-later).
namespace SharpFF.Format.Protocols;

/// <summary>Names in playlists and scripts are relative to the file that has them.</summary>
internal static class RelativeUrl
{
    /// <summary>The positions where the parts start; each ends where the next one starts.</summary>
    private readonly record struct Parts(string S, int Authority, int Path, int Query, int Fragment)
    {
        public bool HasScheme => Authority > 0;
        public bool HasAuthority => Path > Authority;
        public bool HasPath => Query > Path;
    }

    private static int Find(string s, string delimiters, int from, int end)
    {
        int n = from < end ? s.AsSpan(from, end - from).IndexOfAny(delimiters) : -1;
        return n < 0 ? end : from + n;
    }

    private static Parts? Decompose(string s)
    {
        int end = s.Length, p = Find(s, ":/?#", 0, end), cur = p < end && s[p] == ':' ? p + 1 : 0, authority = cur;
        if (string.CompareOrdinal(s, cur, "//", 0, 2) == 0)
        {
            int stop = Find(s, "/?#", cur + 2, end), at = Find(s, "@", cur + 2, stop);
            int host = at < stop ? at + 1 : cur + 2;
            if (host < end && s[host] == '[')
            {
                int close = Find(s, "]", host, stop);
                if (close == stop || close + 1 < stop && s[close + 1] != ':') return null;
            }
            cur = stop;
        }
        int query = Find(s, "?#", cur, end);
        return new(s, authority, cur, query, query < end && s[query] == '?' ? Find(s, "#", query, end) : query);
    }

    /// <summary>append_path: resolves "." and "..".</summary>
    private static string Append(string to, string path)
    {
        for (int p = path.StartsWith('/') ? 1 : 0; p < path.Length;)
        {
            int d = Find(path, "/", p, path.Length), next = Math.Min(d + 1, path.Length);
            var part = path.AsSpan(p, d - p);
            if (part is "..") to = to.Length > 1 ? to[..(to.LastIndexOf('/', to.Length - 2) + 1)] : to;
            else if (part is not ".") to += path[p..next];
            p = next;
        }
        return to;
    }

    public static string Resolve(string? root, string url)
    {
        bool windows = OperatingSystem.IsWindows();
        root ??= "";
        if (windows && IsDosPath(url) && (IsDosPath(root) || root.StartsWith("file:") || Decompose(root) is { Path: 0 })) root = "";
        if (Decompose(root) is not { } b || Decompose(url) is not { } u) return "invalid:syntax_error";
        int keep = 0;
        bool simplify = false;
        if (u.Authority == 0) keep = b.Authority;
        if (u.Path == 0 && b.Path > keep) (keep, simplify) = (b.Path, true);
        if (u.Query == 0 && b.Query > keep) keep = b.Query;
        if (u.Fragment == 0 && b.Fragment > keep) keep = b.Fragment;
        if (url.Length == 0 && root.Length > keep) keep = root.Length;
        string head = root[..keep] + url[..u.Path];
        bool useRoot = b.HasPath && keep <= b.Path && u.Path == 0 && !(u.HasPath && url[u.Path] == '/');
        int rootEnd = b.Query;
        if (useRoot && u.HasPath)
            while (rootEnd > b.Path && root[rootEnd - 1] != '/' && !(windows && b.Path == 0 && root[rootEnd - 1] == '\\')) rootEnd--;
        if (keep > b.Path || u.HasScheme) simplify = false;
        if (u.HasAuthority) simplify = true;
        if (!useRoot && !u.HasPath) simplify = false;
        string path = useRoot ? root[b.Path..rootEnd] : "", own = url[u.Path..u.Query];
        return head + (simplify ? Append(Append("/", path), own) : path + own) + url[u.Query..];
    }

    private static bool IsDosPath(string s) => s.Length > 2 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] is '/' or '\\' || s.Length > 1 && s[0] is '/' or '\\' && s[1] is '/' or '\\';
}
