// Port of the playlist part of libavformat/hls.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Protocols;
using SharpFF.Util;

namespace SharpFF.Format.Segmenting;

internal sealed partial class HlsDemuxer
{
    private enum KeyType { None, Aes128, SampleAes }
    private enum PlaylistType { Unspecified, Event, Vod }

    private sealed class Segment
    {
        public long Duration, Offset, Size = -1;
        public string Url = "", Key = "";
        public KeyType KeyType;
        public byte[] Iv = [];
        public ulong Discontinuity;
        public Segment? Init;
    }

    private sealed class Rendition(MediaType type, string language, string name)
    {
        public readonly MediaType Type = type;
        public readonly string Name = name;
        public string Language = language;
        public Playlist? Playlist;
        public Disposition Disposition;
    }

    private sealed class RenditionGroup(MediaType type, string id)
    {
        public readonly MediaType Type = type;
        public readonly string Id = id;
        public readonly List<Playlist> Playlists = [];
        public readonly List<Rendition> Renditions = [];
        public readonly List<Variant> Variants = [];
    }

    private sealed class Variant
    {
        public ulong Bandwidth;
        public readonly List<Playlist> Playlists = [];
        public string Audio = "", Video = "", Subtitles = "";
    }

    private readonly List<Variant> _variants = [];
    private readonly List<Playlist> _playlists = [];
    private readonly Dictionary<string, Playlist> _byUrl = [];
    private readonly List<Rendition> _renditions = [];
    private readonly List<RenditionGroup> _groups = [];
    private string _allowed = "", _allowedSegments = "";
    private bool _picky, _unseekable, _masterOffset;

    // ----- text -----

    /// <summary>ff_make_absolute_url.</summary>
    private static string Absolute(string? root, string url) => RelativeUrl.Resolve(root, url);

    /// <summary>ff_parse_key_value.</summary>
    private static Dictionary<string, string> Attributes(ReadOnlySpan<char> s)
    {
        var d = new Dictionary<string, string>();
        var v = new StringBuilder();
        for (int p = 0; ;)
        {
            while (p < s.Length && (char.IsWhiteSpace(s[p]) || s[p] == ',')) p++;
            int eq = p < s.Length ? s[p..].IndexOf('=') : -1;
            if (eq < 0) return d;
            string key = s.Slice(p, eq).ToString();
            p += eq + 1;
            v.Clear();
            if (p < s.Length && s[p] == '"')
            {
                for (p++; p < s.Length && s[p] != '"'; p++)
                {
                    if (s[p] == '\\' && ++p >= s.Length) break;
                    v.Append(s[p]);
                }
                if (p < s.Length) p++;
            }
            else for (; p < s.Length && !char.IsWhiteSpace(s[p]) && s[p] != ','; p++) v.Append(s[p]);
            d[key] = v.ToString();
        }
    }

    /// <summary>strtoll; it saturates.</summary>
    private static long Integer(ReadOnlySpan<char> s)
    {
        s = s.TrimStart();
        int p = !s.IsEmpty && s[0] is '-' or '+' ? 1 : 0;
        Int128 v = 0;
        for (int i = p; i < s.Length && char.IsAsciiDigit(s[i]); i++) if (v < (Int128)1 << 80) v = v * 10 + (s[i] - '0');
        if (p == 1 && s[0] == '-') v = -v;
        return (long)Int128.Clamp(v, long.MinValue, long.MaxValue);
    }

    private static ulong Unsigned(ReadOnlySpan<char> s)
    {
        ulong v = 0;
        foreach (char c in s.TrimStart())
        {
            if (!char.IsAsciiDigit(c)) break;
            if (v > (ulong.MaxValue - (ulong)(c - '0')) / 10) return ulong.MaxValue;
            v = v * 10 + (ulong)(c - '0');
        }
        return v;
    }

    /// <summary>atof.</summary>
    private static double Number(ReadOnlySpan<char> s)
    {
        s = s.TrimStart();
        for (int n = Math.Max(s.IndexOfAnyExcept("0123456789+-.eE"), s.IndexOfAnyExcept("0123456789+-.eE") < 0 ? s.Length : 0); n > 0; n--)
            if (double.TryParse(s[..n], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return v;
        return 0;
    }

    private static byte[] Hex(ReadOnlySpan<char> s, int size)
    {
        var b = new byte[size];
        int n = 0, v = 1;
        foreach (char c in s)
        {
            if (!char.IsAsciiHexDigit(c) || n == size) break;
            v = v << 4 | (c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10);
            if ((v & 0x100) == 0) continue;
            b[n++] = (byte)v;
            v = 1;
        }
        return b;
    }

    private static byte[] SequenceIv(long n)
    {
        var b = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(8), n);
        return b;
    }

    // ----- the lists -----

    private Playlist NewPlaylist(string url, string? root)
    {
        url = Absolute(root, url);
        if (url.Length == 0) throw SharpFFException.InvalidData("empty URL in playlist");
        if (_byUrl.TryGetValue(url, out var p)) return p;
        p = new(this, url);
        _playlists.Add(p);
        _byUrl[url] = p;
        return p;
    }

    private Variant NewVariant(Dictionary<string, string>? info, string url, string? root)
    {
        var v = new Variant();
        v.Playlists.Add(NewPlaylist(url, root));
        if (info is not null)
        {
            if (info.TryGetValue("BANDWIDTH", out var b) && b.Length > 0 && char.IsAsciiDigit(b[0])) v.Bandwidth = Unsigned(b);
            (v.Audio, v.Video, v.Subtitles) = (info.GetValueOrDefault("AUDIO", ""), info.GetValueOrDefault("VIDEO", ""), info.GetValueOrDefault("SUBTITLES", ""));
        }
        _variants.Add(v);
        return v;
    }

    private void NewRendition(Dictionary<string, string> info, string root)
    {
        MediaType type;
        switch (info.GetValueOrDefault("TYPE", ""))
        {
            case "AUDIO": type = MediaType.Audio; break;
            case "VIDEO": type = MediaType.Video; break;
            case "SUBTITLES": type = MediaType.Subtitle; break;
            case "CLOSED-CAPTIONS": return;
            case var x: Log.Warn($"Can't support the type: {x}"); return;
        }
        string uri = info.GetValueOrDefault("URI", ""), id = info.GetValueOrDefault("GROUP-ID", "");
        if (type == MediaType.Subtitle && uri.Length == 0) return;
        var group = _groups.Find(g => g.Type == type && g.Id == id);
        if (group is null) _groups.Add(group = new(type, id));
        var r = new Rendition(type, info.GetValueOrDefault("LANGUAGE", ""), info.GetValueOrDefault("NAME", ""));
        _renditions.Add(r);
        if (uri.Length > 0)
        {
            var p = r.Playlist = NewPlaylist(uri, root);
            if (type == MediaType.Subtitle) (p.IsSubtitle, p.IdTimestamped) = (true, 0);
            p.Renditions.Add(r);
            group.Playlists.Add(p);
        }
        else group.Renditions.Add(r);
        if (info.TryGetValue("ASSOC-LANGUAGE", out var assoc) && assoc.Length > 0 && r.Language.Length < 61) r.Language += "," + assoc;
        if (info.GetValueOrDefault("DEFAULT") == "YES") r.Disposition |= Disposition.Default;
        if (info.GetValueOrDefault("FORCED") == "YES") r.Disposition |= Disposition.Forced;
        foreach (string c in info.GetValueOrDefault("CHARACTERISTICS", "").Split(','))
            r.Disposition |= c switch
            {
                "public.accessibility.describes-music-and-sound" => Disposition.HearingImpaired,
                "public.accessibility.describes-video" => Disposition.VisualImpaired,
                _ => 0,
            };
    }

    /// <summary>The part of open_url that decides which files may be read.</summary>
    /// <summary>open_url.</summary>
    private Stream OpenInput(string url, CodecOptions? options = null)
    {
        CheckUrl(url);
        return UrlProtocols.Open(url, false, Lists, options is null ? null : new(options), out _);
    }

    private void CheckUrl(string url)
    {
        string? inner = url.StartsWith("crypto") && url.Length > 6 && url[6] is '+' or ':' ? url[7..] : url.StartsWith("data") && url.Length > 4 && url[4] is '+' or ':' ? url[5..] : null;
        string protocol = (inner is null ? null : UrlProtocols.Find(inner)) ?? UrlProtocols.Find(url) ?? throw SharpFFException.InvalidData($"{url}: unknown protocol");
        bool named = url.StartsWith(protocol + ":") || inner?.StartsWith(protocol + ":") == true;
        if (protocol is not ("file" or "data" or "http" or "https" or "httpproxy") || !named && protocol != "file") throw SharpFFException.InvalidData($"{url}: the protocol '{protocol}' is not allowed in a playlist");
        if (protocol == "file" && _allowed != "ALL" && !OptionText.HasExtension(url, _allowed))
            throw SharpFFException.InvalidData($"Filename extension of '{url}' is not a common multimedia extension, blocked for security reasons. If you wish to override this adjust allowed_extensions, you can set it to 'ALL' to allow all");
    }

    private void TestSegment(DemuxerInfo? format, Segment seg)
    {
        if (!_picky) return;
        if (_allowedSegments != "ALL" && !OptionText.HasExtension(seg.Url, _allowedSegments)) throw SharpFFException.InvalidData($"URL {seg.Url} is not in allowed_segment_extensions, consider updating hls.c");
        if (format is null) return;
        var names = format.Name.Split(',');
        const string Ts = "ts,m2t,m2ts,mts,mpg,m4s,mpeg,mpegts";
        bool ok = names[0] switch
        {
            "mpegts" => OptionText.HasExtension(seg.Url, Ts + ",html"),
            "webvtt" => OptionText.HasExtension(seg.Url, "vtt,webvtt"),
            _ => OptionText.HasExtension(seg.Url, format.Extensions) || (names.Contains("mp4") || names[0] == "aac") && OptionText.HasExtension(seg.Url, Ts + ",cmfv,cmfa"),
        };
        if (!ok) throw SharpFFException.InvalidData($"detected format {format.Name} extension {format.Extensions} mismatches allowed extensions in url {seg.Url}");
    }

    /// <summary>parse_playlist. The master playlist has no <paramref name="pls"/>; a media playlist given as the input makes one.</summary>
    private void ParsePlaylist(string url, Playlist? pls, IOReader? input)
    {
        string text;
        long start = Now;
        if (input is not null) text = ReadText(input);
        else
        {
            using var io = new IOReader(OpenInput(url));
            text = ReadText(io);
        }
        if (pls is not null) pls.LoadTime = start;
        try { ParseLines(url, ref pls, text); }
        finally
        {
            if (pls is not null) pls.LoadTime = start;
            var first = _variants.Count > 0 ? _variants[0].Playlists[0] : null;
            _unseekable = first is null || first.Segments.Count == 0;
            if (first is { Type: PlaylistType.Event, Finished: false }) Duration = first.TotalDuration;
        }
    }

    private static string ReadText(IOReader io)
    {
        using var ms = new MemoryStream();
        var b = new byte[4096];
        for (int n; ms.Length < 1 << 28 && (n = io.ReadExact(b)) > 0;) ms.Write(b, 0, n);
        return Utf8Text.Decode(ms.GetBuffer().AsSpan(0, (int)ms.Length));
    }

    private void ParseLines(string url, ref Playlist? pls, string text)
    {
        var lines = text.AsSpan().EnumerateLines();
        if (!lines.MoveNext() || !lines.Current.TrimEnd().SequenceEqual("#EXTM3U")) throw SharpFFException.InvalidData("not a playlist");
        List<Segment>? old = null;
        long oldStart = -1;
        if (pls is not null)
        {
            (oldStart, old) = (pls.StartSeq, pls.Segments);
            (pls.Segments, pls.Finished, pls.Type) = ([], false, PlaylistType.Unspecified);
        }
        bool isSegment = false, finished = false, hasOffset = false;
        Dictionary<string, string>? variant = null;
        long duration = 0, offset = 0, size = -1, timeOffset = 0;
        ulong discontinuity = 0;
        var keyType = KeyType.None;
        byte[]? iv = null;
        string key = "";
        Segment? init = null;
        while (lines.MoveNext())
        {
            var line = lines.Current.TrimEnd();
            if (line.IsEmpty) continue;
            if (line[0] == '#')
            {
                int colon = line.IndexOf(':');
                var arg = colon < 0 ? default : line[(colon + 1)..];
                switch (colon < 0 ? line : line[..colon])
                {
                    case "#EXT-X-STREAM-INF" when colon > 0:
                        if (pls is not null) throw SharpFFException.InvalidData("variant in a media playlist");
                        variant = Attributes(arg);
                        break;
                    case "#EXT-X-KEY" when colon > 0:
                        var k = Attributes(arg);
                        keyType = k.GetValueOrDefault("METHOD") switch
                        {
                            "AES-128" => KeyType.Aes128,
                            { } m when m.StartsWith("SAMPLE-AES", StringComparison.Ordinal) => KeyType.SampleAes, // C keeps ten characters, so SAMPLE-AES-CTR is the same
                            _ => KeyType.None,
                        };
                        iv = k.GetValueOrDefault("IV", "").StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Hex(k["IV"].AsSpan(2), 16) : null;
                        key = k.GetValueOrDefault("URI", "");
                        break;
                    case "#EXT-X-MEDIA" when colon > 0:
                        if (pls is not null) throw SharpFFException.InvalidData("rendition in a media playlist");
                        NewRendition(Attributes(arg), url);
                        break;
                    case "#EXT-X-TARGETDURATION" when colon > 0:
                        pls ??= NewVariant(null, url, null).Playlists[0];
                        long t = Integer(arg);
                        if (t is < 0 or >= long.MaxValue / 1000000) throw SharpFFException.InvalidData("invalid target duration");
                        pls.TargetDuration = t * 1000000;
                        break;
                    case "#EXT-X-MEDIA-SEQUENCE" when colon > 0:
                        pls ??= NewVariant(null, url, null).Playlists[0];
                        ulong seq = Unsigned(arg);
                        pls.StartSeq = (long)(seq > long.MaxValue / 2 ? seq & long.MaxValue / 2 : seq);
                        break;
                    case "#EXT-X-PLAYLIST-TYPE" when colon > 0:
                        pls ??= NewVariant(null, url, null).Playlists[0];
                        if (arg is "EVENT") pls.Type = PlaylistType.Event; else if (arg is "VOD") pls.Type = PlaylistType.Vod;
                        break;
                    case "#EXT-X-MAP" when colon > 0:
                        pls ??= NewVariant(null, url, null).Playlists[0];
                        init = pls.InitSection(NewInitSection(Attributes(arg), url, keyType, iv ?? SequenceIv(pls.StartSeq + pls.Segments.Count), key));
                        break;
                    case "#EXT-X-START" when colon > 0:
                        if (Attributes(arg).GetValueOrDefault("TIME-OFFSET", "") is { Length: > 0 } o)
                        {
                            double d = Number(o) * 1000000;
                            if (d is >= -9223372036854775808.0 and < 9223372036854775808.0) (timeOffset, hasOffset) = ((long)d, true);
                        }
                        break;
                    case "#EXT-X-DISCONTINUITY-SEQUENCE" when colon > 0: discontinuity = Unsigned(arg); break;
                    case "#EXT-X-DISCONTINUITY" when colon < 0: discontinuity++; break;
                    case "#EXTINF" when colon > 0:
                        double x = Number(arg) * 1000000;
                        duration = x is < 0 or >= 9223372036854775808.0 || double.IsNaN(x) ? 0 : (long)x;
                        isSegment = true;
                        break;
                    case "#EXT-X-BYTERANGE" when colon > 0:
                        size = Integer(arg);
                        if (arg.IndexOf('@') is >= 0 and var at) offset = Integer(arg[(at + 1)..]);
                        if (size < 0 || offset > long.MaxValue - size) throw SharpFFException.InvalidData("invalid byte range");
                        break;
                    default:
                        if (line.StartsWith("#EXT-X-ENDLIST")) finished = true;
                        break;
                }
                continue;
            }
            if (variant is not null)
            {
                NewVariant(variant, line.ToString(), url);
                variant = null;
            }
            if (!isSegment) continue;
            pls ??= NewVariant(null, url, null).Playlists[0];
            var seg = new Segment
            {
                Iv = iv ?? SequenceIv(pls.StartSeq + pls.Segments.Count), Key = keyType != KeyType.None ? Absolute(url, key) : "", Url = Absolute(url, line.ToString()),
                Duration = Math.Max(duration, 1000), KeyType = keyType, Discontinuity = discontinuity, Size = size, Init = init,
            };
            TestSegment(pls.Format, seg);
            pls.Segments.Add(seg);
            isSegment = false;
            if (size >= 0)
            {
                seg.Offset = offset;
                offset += size;
                size = -1;
            }
            else offset = 0;
        }
        if (old is not null && pls!.StartSeq > oldStart && _firstTimestamp != NoPts && _firstPlaylist == pls)
            for (int i = 0; i < old.Count && i < pls.StartSeq - oldStart; i++) _firstTimestamp += old[i].Duration;
        if (pls is not null && finished) pls.Finished = true;
        if (!hasOffset || _masterOffset) return;
        if (pls is not null) (pls.TimeOffset, pls.HasTimeOffset) = (timeOffset, true);
        else
        {
            _masterOffset = true;
            foreach (var p in _playlists) (p.TimeOffset, p.HasTimeOffset) = (timeOffset, true);
        }
    }

    private static Segment NewInitSection(Dictionary<string, string> info, string root, KeyType keyType, byte[] iv, string key)
    {
        string uri = info.GetValueOrDefault("URI", "");
        if (uri.Length == 0) throw SharpFFException.InvalidData("initialization section without URI");
        var s = new Segment { Url = Absolute(root, uri), KeyType = keyType, Iv = iv, Key = keyType != KeyType.None ? Absolute(root, key) : "" };
        if (info.GetValueOrDefault("BYTERANGE", "") is not { Length: > 0 } range) return s;
        s.Size = Integer(range);
        if (range.IndexOf('@') is >= 0 and var at) s.Offset = Integer(range.AsSpan(at + 1));
        return s.Size < 0 || s.Offset < 0 || s.Size > long.MaxValue - s.Offset ? throw SharpFFException.InvalidData("invalid byte range") : s;
    }

    private void AddRenditions(Variant v, MediaType type, string id)
    {
        if (id.Length == 0 || _groups.Find(g => g.Type == type && g.Id == id) is not { } group) return;
        group.Variants.Add(v);
        foreach (var p in group.Playlists)
        {
            if (p.LastVariant == v) continue;
            v.Playlists.Add(p);
            p.LastVariant = v;
        }
    }

    private void AddRenditionsToPlaylists(MediaType type)
    {
        foreach (var g in _groups)
        {
            if (g.Type != type || g.Renditions.Count == 0) continue;
            foreach (var v in g.Variants)
            {
                var p = v.Playlists[0];
                if (p.LastGroup == g) continue;
                p.Renditions.AddRange(g.Renditions);
                p.LastGroup = g;
            }
        }
    }
}
