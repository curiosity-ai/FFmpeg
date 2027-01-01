// Port of stream_specifier_parse and stream_specifier_match of fftools/cmdutils.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>StreamSpecifier: selects streams, e.g. "a:1", "p:5:v", "#0x101", "m:language:eng", "disp:default".</summary>
public sealed class StreamSpecifier
{
    private static readonly StreamSpecifier s_all = new();
    private enum Streams { All, Id, Program, GroupId, GroupIndex }

    private int _index = -1;
    private Streams _list;
    private long _listId;
    private MediaType? _type;
    private bool _noAttachedPictures, _usable;
    private Disposition _disposition;
    private string? _key, _value;
    /// <summary>What follows the specifier when trailing text is allowed.</summary>
    public string Rest { get; private set; } = "";
    public MediaType? Type => _type;
    /// <summary>"g:N": the index of a stream group, or -1.</summary>
    public long GroupIndex => _list == Streams.GroupIndex ? _listId : -1;
    /// <summary>The index of the stream among those that match, or -1.</summary>
    public int Index => _index;

    public static StreamSpecifier Parse(string s, bool allowRest = false)
    {
        if (s.Length == 0) return s_all;
        var r = new StreamSpecifier();
        int p = 0;
        char At(int i) => i < s.Length ? s[i] : '\0';
        void List(Streams list, int skip)
        {
            if (r._list != Streams.All) throw SharpFFException.InvalidArgument("Cannot combine multiple program/group designators in a single stream specifier");
            (r._list, p) = (list, p + skip);
            r._listId = Number();
        }
        long Number()
        {
            long v = CScan.Strtol(s.AsSpan(p), out int used);
            p += used;
            return used > 0 ? v : throw SharpFFException.InvalidArgument($"Expected a number in stream specifier: {s}");
        }
        for (bool last = false; p < s.Length && !last;)
        {
            char c = s[p], next = At(p + 1);
            if (char.IsAsciiDigit(c)) (r._index, last) = ((int)Number(), true);
            else if (c is 'v' or 'a' or 's' or 'd' or 't' or 'V' && !char.IsAsciiLetterOrDigit(next))
            {
                if (r._type is not null) throw SharpFFException.InvalidArgument("Stream type specified multiple times");
                r._type = c switch { 'v' or 'V' => MediaType.Video, 'a' => MediaType.Audio, 's' => MediaType.Subtitle, 'd' => MediaType.Data, _ => MediaType.Attachment };
                r._noAttachedPictures = c == 'V';
                p++;
            }
            else if (c == 'g' && next == ':')
            {
                int id = At(p + 2) == '#' ? 1 : At(p + 2) == 'i' && At(p + 3) == ':' ? 2 : 0;
                List(id > 0 ? Streams.GroupId : Streams.GroupIndex, 2 + id);
            }
            else if (c == 'p' && next == ':') List(Streams.Program, 2);
            else if (s.AsSpan(p).StartsWith("disp:"))
            {
                if (r._disposition != 0) throw SharpFFException.InvalidArgument("Multiple disposition specifiers");
                int b = p += 5;
                while (p < s.Length && (char.IsAsciiLetterOrDigit(s[p]) || s[p] is '_' or '+')) p++;
                r._disposition = ParseDisposition(s[b..p], 0);
            }
            else if (c == '#' || c == 'i' && next == ':')
            {
                List(Streams.Id, c == '#' ? 1 : 2);
                last = true;
            }
            else if (c == 'm' && next == ':')
            {
                p += 2;
                r._key = OptionText.GetToken(s, ref p, ":");
                if (At(p) == ':')
                {
                    p++;
                    r._value = OptionText.GetToken(s, ref p, ":");
                }
                last = true;
            }
            else if (c == 'u' && next is '\0' or ':')
            {
                r._usable = last = true;
                p++;
            }
            else break;
            if (!last && At(p) == ':') p++;
        }
        if (p >= s.Length) return r;
        if (!allowRest) throw SharpFFException.InvalidArgument($"Trailing garbage at the end of a stream specifier: {s[p..]}");
        r.Rest = s[(s[p] == ':' ? p + 1 : p)..];
        return r;
    }

    public bool Matches(IReadOnlyList<MediaStream> streams, MediaStream st, Demuxer? file = null)
    {
        if (ReferenceEquals(this, s_all)) return true;
        if (_list == Streams.Id) return st.Id == _listId && MatchesProperties(st);
        if (_list == Streams.Program)
        {
            if (file is not null)
                foreach (var p in file.Programs)
                    if (p.Id == _listId) return Matches(st, p.StreamIndexes.Count, (streams, p.StreamIndexes), static (s, i) => s.streams.FirstOrDefault(x => x.Index == s.StreamIndexes[i]));
            return false;
        }
        if (_list != Streams.All)
        {
            var group = file is null ? null : _list == Streams.GroupId ? file.StreamGroups.Find(g => g.Id == _listId) : _listId >= 0 && _listId < file.StreamGroups.Count ? file.StreamGroups[(int)_listId] : null;
            if (group is not null) return Matches(st, group.StreamIndexes.Count, (streams, group.StreamIndexes), static (s, i) => s.streams.FirstOrDefault(x => x.Index == s.StreamIndexes[i]));
            Log.Warn($"No stream group with group {(_list == Streams.GroupId ? "ID" : "index")} {_listId} exists, stream specifier can never match");
            return false;
        }
        return Matches(st, streams.Count, streams, static (s, i) => s[i]);
    }

    /// <summary>stream_group_specifier_match.</summary>
    public bool MatchesGroup(Demuxer file, StreamGroup g, int index)
    {
        if (_index >= 0 || _list is not (Streams.GroupId or Streams.GroupIndex) || _list == Streams.GroupId && g.Id != _listId) return false;
        int matched = 0;
        for (int i = _list == Streams.GroupId || _listId < 0 ? index : 0; i <= index; i++)
        {
            var c = file.StreamGroups[i];
            if (_key is not null && (Meta.Get(c.Metadata, _key) is not { } v || _value is not null && _value != v)) continue;
            if (_usable && c.Grid is not { CodedWidth: not 0, CodedHeight: not 0, Width: not 0, Height: not 0, Tiles.Length: > 0 }) continue;
            if ((c.Disposition & _disposition) != _disposition) continue;
            if (c == g) return _listId < 0 || _listId == matched;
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
        if (_type is { } t && (par.CodecType != t || _noAttachedPictures && (c.Disposition & Disposition.AttachedPic) != 0)) return false;
        if (_key is not null && (Meta.Get(c.Metadata, _key) is not { } v || _value is not null && _value != v)) return false;
        if ((c.Disposition & _disposition) != _disposition) return false;
        if (!_usable) return true;
        return par.CodecType switch
        {
            MediaType.Audio => par.SampleRate != 0 && par.ChannelLayout.Channels != 0 && par.SampleFormat != SampleFormat.None,
            MediaType.Video => par.Width != 0 && par.Height != 0 && par.PixelFormat != PixelFormat.None,
            MediaType.Unknown => false,
            _ => true,
        };
    }

    private static readonly string[] s_dispositions =
    [
        "default", "dub", "original", "comment", "lyrics", "karaoke", "forced", "hearing_impaired", "visual_impaired", "clean_effects", "attached_pic", "timed_thumbnails",
        "non_diegetic", "captions", "descriptions", "metadata", "dependent", "still_image", "multilayer", "max", "min", "none", "all",
    ];
    private static readonly double[] s_dispositionValues =
    [
        (double)Disposition.Default, (double)Disposition.Dub, (double)Disposition.Original, (double)Disposition.Comment, (double)Disposition.Lyrics, (double)Disposition.Karaoke,
        (double)Disposition.Forced, (double)Disposition.HearingImpaired, (double)Disposition.VisualImpaired, (double)Disposition.CleanEffects, (double)Disposition.AttachedPic,
        (double)Disposition.TimedThumbnails, (double)Disposition.NonDiegetic, (double)Disposition.Captions, (double)Disposition.Descriptions, (double)Disposition.Metadata,
        (double)Disposition.Dependent, (double)Disposition.StillImage, (double)Disposition.Multilayer,
    ];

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
            int k = Array.IndexOf(s_dispositions, name);
            double x = k >= 0 && k < s_dispositionValues.Length ? s_dispositionValues[k] : Expr.Evaluate(name, s_dispositions, [.. s_dispositionValues, 0, 0, 0, -1]);
            if (!(x >= 0 && x <= uint.MaxValue || x == -1) || x != Math.Truncate(x)) throw SharpFFException.OutOfRange($"Value {x} for parameter 'disposition' is not within 0 - {uint.MaxValue}");
            var v = (Disposition)(int)(long)x;
            if (op == '-') d &= ~v; else d |= v;
        }
        return d;
    }
}
