// Port of stream_specifier_parse and stream_specifier_match of fftools/cmdutils.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>StreamSpecifier: selects streams, e.g. "a:1", "p:5:v", "#0x101", "m:language:eng", "disp:default".</summary>
public sealed class StreamSpecifier
{
    private static readonly StreamSpecifier s_all = new();
    private int _index = -1;
    private long _id = -1, _program = -1, _group = long.MinValue;
    private MediaType? _type;
    private bool _noAttachedPictures, _usable, _groupById;
    private Disposition _disposition;
    private string? _key, _value;
    /// <summary>What follows the specifier when trailing text is allowed.</summary>
    public string Rest { get; private set; } = "";
    public MediaType? Type => _type;

    public static StreamSpecifier Parse(string s, bool allowRest = false)
    {
        if (s.Length == 0) return s_all;
        var r = new StreamSpecifier();
        int p = 0;
        SharpFFException Bad() => SharpFFException.InvalidArgument($"Invalid stream specifier: {s}");
        bool Number(out long v)
        {
            int b = p;
            if (p + 2 < s.Length && s[p] == '0' && s[p + 1] is 'x' or 'X')
            {
                for (p += 2; p < s.Length && char.IsAsciiHexDigit(s[p]);) p++;
                return long.TryParse(s.AsSpan(b + 2, p - b - 2), NumberStyles.AllowHexSpecifier, null, out v);
            }
            while (p < s.Length && char.IsAsciiDigit(s[p])) p++;
            return long.TryParse(s.AsSpan(b, p - b), out v);
        }
        while (p < s.Length)
        {
            char c = s[p];
            if (char.IsAsciiDigit(c))
            {
                if (!Number(out long v)) throw Bad();
                r._index = (int)Math.Min(v, int.MaxValue);
                if (allowRest && p < s.Length) { p += s[p] == ':' ? 1 : 0; r.Rest = s[p..]; return r; }
                if (p < s.Length) throw Bad();
                return r;
            }
            bool single = p + 1 == s.Length || !char.IsAsciiLetterOrDigit(s[p + 1]);
            if (c is 'v' or 'a' or 's' or 'd' or 't' or 'V' && single)
            {
                if (r._type is not null) throw SharpFFException.InvalidArgument("Stream type specified multiple times");
                r._type = c switch { 'v' or 'V' => MediaType.Video, 'a' => MediaType.Audio, 's' => MediaType.Subtitle, 'd' => MediaType.Data, _ => MediaType.Attachment };
                r._noAttachedPictures = c == 'V';
                p++;
            }
            else if (c == 'p' && p + 1 < s.Length && s[p + 1] == ':')
            {
                if (r._group != long.MinValue || r._program >= 0) throw SharpFFException.InvalidArgument("Cannot combine multiple program/group designators in a single stream specifier");
                p += 2;
                if (!Number(out r._program)) throw Bad();
            }
            else if (c == 'g' && p + 1 < s.Length && s[p + 1] == ':')
            {
                if (r._group != long.MinValue || r._program >= 0) throw SharpFFException.InvalidArgument("Cannot combine multiple program/group designators in a single stream specifier");
                p += 2;
                r._groupById = p < s.Length && (s[p] == '#' || s[p] == 'i' && p + 1 < s.Length && s[p + 1] == ':');
                if (r._groupById) p += s[p] == '#' ? 1 : 2;
                if (!Number(out r._group)) throw Bad();
            }
            else if (c == '#' || c == 'i' && p + 1 < s.Length && s[p + 1] == ':')
            {
                p += c == '#' ? 1 : 2;
                if (!Number(out r._id)) throw Bad();
                return p < s.Length ? Tail() : r;
            }
            else if (c == 'm' && p + 1 < s.Length && s[p + 1] == ':')
            {
                p += 2;
                r._key = Token();
                if (p < s.Length && s[p] == ':') { p++; r._value = Token(); }
                return p < s.Length ? Tail() : r;
            }
            else if (c == 'u' && single)
            {
                r._usable = true;
                p++;
                return p < s.Length ? Tail() : r;
            }
            else if (s.AsSpan(p).StartsWith("disp:"))
            {
                p += 5;
                int b = p;
                while (p < s.Length && (char.IsAsciiLetter(s[p]) || s[p] is '_' or '+')) p++;
                r._disposition = ParseDisposition(s[b..p], 0);
            }
            else return Tail();
            if (p < s.Length)
            {
                if (s[p] != ':') return Tail();
                p++;
            }
        }
        return r;

        StreamSpecifier Tail()
        {
            if (!allowRest) throw Bad();
            r.Rest = s[p..].TrimStart(':');
            return r;
        }

        string Token()
        {
            var sb = new System.Text.StringBuilder();
            while (p < s.Length && s[p] != ':')
            {
                if (s[p] == '\\' && p + 1 < s.Length) p++;
                sb.Append(s[p++]);
            }
            return sb.ToString();
        }
    }

    public bool Matches(IReadOnlyList<MediaStream> streams, MediaStream st, Demuxer? file = null)
    {
        if (ReferenceEquals(this, s_all)) return true;
        if (_id >= 0) return st.Id == _id;
        if (_program >= 0)
        {
            if (file is not null)
                foreach (var p in file.Programs)
                    if (p.Id == _program) return Matches(st, p.StreamIndexes.Count, (streams, p.StreamIndexes), static (s, i) => s.streams.FirstOrDefault(x => x.Index == s.StreamIndexes[i]));
            return false;
        }
        if (_group != long.MinValue)
        {
            var group = file is null ? null : _groupById ? file.StreamGroups.Find(g => g.Id == _group) : _group < file.StreamGroups.Count ? file.StreamGroups[(int)_group] : null;
            if (group is not null) return Matches(st, group.StreamIndexes.Count, (streams, group.StreamIndexes), static (s, i) => s.streams.FirstOrDefault(x => x.Index == s.StreamIndexes[i]));
            Log.Warn($"No stream group with group {(_groupById ? "ID" : "index")} {_group} exists, stream specifier can never match");
            return false;
        }
        return Matches(st, streams.Count, streams, static (s, i) => s[i]);
    }

    /// <summary>stream_group_specifier_match.</summary>
    public bool MatchesGroup(Demuxer file, StreamGroup g, int index)
    {
        if (_index >= 0 || _group == long.MinValue || _groupById && g.Id != _group) return false;
        int matched = 0;
        for (int i = _groupById || _group < 0 ? index : 0; i <= index; i++)
        {
            var c = file.StreamGroups[i];
            if (_key is not null && (Meta.Get(c.Metadata, _key) is not { } v || _value is not null && _value != v)) continue;
            if (_usable && c.Grid is not { CodedWidth: not 0, CodedHeight: not 0, Width: not 0, Height: not 0, Tiles.Length: > 0 }) continue;
            if ((c.Disposition & _disposition) != _disposition) continue;
            if (c == g) return _group < 0 || _group == matched;
            matched++;
        }
        return false;
    }

    private bool Matches<T>(MediaStream st, int count, T state, Func<T, int, MediaStream?> get)
    {
        int matched = 0;
        for (int i = 0; i < count; i++)
        {
            if (get(state, i) is not { } c || !MatchesProperties(c)) continue;
            if (c == st) return _index < 0 || _index == matched;
            matched++;
        }
        return false;
    }

    private bool MatchesProperties(MediaStream c)
    {
        var par = c.Par;
        if (_type is { } t && (par.CodecType != t || _noAttachedPictures && (c.Disposition & (Disposition.AttachedPic | Disposition.TimedThumbnails)) != 0)) return false;
        if (_key is not null && (Meta.Get(c.Metadata, _key) is not { } v || _value is not null && _value != v)) return false;
        if ((c.Disposition & _disposition) != _disposition) return false;
        if (!_usable) return true;
        return par.CodecId != CodecId.None && par.CodecType switch
        {
            MediaType.Audio => par.SampleRate != 0 && par.ChannelLayout.Channels != 0 && par.SampleFormat != SampleFormat.None,
            MediaType.Video => par.Width != 0 && par.Height != 0 && par.PixelFormat != PixelFormat.None,
            MediaType.Unknown => false,
            _ => true,
        };
    }

    /// <summary>The disposition option of AVStream: "default+forced", "+dub-default", or a number.</summary>
    public static Disposition ParseDisposition(string s, Disposition current)
    {
        int p = 0;
        Disposition d = s.Length > 0 && s[0] is '+' or '-' ? current : 0;
        while (p < s.Length)
        {
            char op = s[p] is '+' or '-' ? s[p++] : '+';
            int e = s.AsSpan(p).IndexOfAny('+', '-');
            string name = e < 0 ? s[p..] : s[p..(p + e)];
            p += name.Length;
            var v = int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? (Disposition)n : name switch
            {
                "default" => Disposition.Default, "dub" => Disposition.Dub, "original" => Disposition.Original, "comment" => Disposition.Comment, "lyrics" => Disposition.Lyrics,
                "karaoke" => Disposition.Karaoke, "forced" => Disposition.Forced, "hearing_impaired" => Disposition.HearingImpaired, "visual_impaired" => Disposition.VisualImpaired,
                "clean_effects" => Disposition.CleanEffects, "attached_pic" => Disposition.AttachedPic, "timed_thumbnails" => Disposition.TimedThumbnails, "non_diegetic" => Disposition.NonDiegetic,
                "captions" => Disposition.Captions, "descriptions" => Disposition.Descriptions, "metadata" => Disposition.Metadata, "dependent" => Disposition.Dependent,
                "still_image" => Disposition.StillImage, "multilayer" => Disposition.Multilayer,
                _ => throw SharpFFException.InvalidArgument($"Undefined constant or missing '(' in '{name}'"),
            };
            if (op == '-') d &= ~v; else d |= v;
        }
        return d;
    }
}
