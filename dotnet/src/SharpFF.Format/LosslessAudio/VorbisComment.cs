// Port of libavformat/vorbis/comment/{reader,writer}.c and the parts of metadata.c / dict.c they rely on (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Util;

namespace SharpFF.Format.LosslessAudio;

/// <summary>Vorbis comment blocks as used by FLAC, Ogg and Matroska.</summary>
public static class VorbisComment
{
    // ff_vorbis_comment_metadata_conv: native, generic
    private static readonly (string Native, string Generic)[] s_conv =
    [
        ("ALBUMARTIST", "album_artist"), ("TRACKNUMBER", "track"), ("DISCNUMBER", "disc"), ("DISCSUBTITLE", "disc_subtitle"), ("DESCRIPTION", "comment"),
    ];

    /// <summary>av_dict_get without flags: case-insensitive.</summary>
    public static string? Get(Dictionary<string, string> m, string key)
    {
        foreach (var (k, v) in m) if (k.Equals(key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>
    /// ff_vorbis_comment_read: merges the tags of a comment block into <paramref name="m"/>, converted to generic names. Returns false when the
    /// block is malformed. METADATA_BLOCK_PICTURE tags are passed (base64 decoded) to <paramref name="picture"/>; tags for
    /// which <paramref name="chapter"/> (see <see cref="ParseChapter"/>) returns true are left out.
    /// </summary>
    public static bool Read(Dictionary<string, string> m, ReadOnlySpan<byte> d, Action<byte[]>? picture = null, Func<string, string, bool>? chapter = null)
    {
        if (d.Length < 8) return false;
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(d);
        d = d[4..];
        if (n > int.MaxValue || d.Length - 4 < n) return false;
        d = d[(int)n..];
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(d);
        d = d[4..];
        var tags = new List<KeyValuePair<string, string>>(m);
        for (; d.Length >= 4 && count > 0; count--)
        {
            n = BinaryPrimitives.ReadUInt32LittleEndian(d);
            d = d[4..];
            if (n > d.Length) break;
            var c = d[..(int)n];
            d = d[(int)n..];
            int eq = c.IndexOf((byte)'=');
            if (eq <= 0 || eq == c.Length - 1) continue;
            string key = CString(c[..eq]), val = CString(c[(eq + 1)..]);
            if (picture is not null && key.Equals("METADATA_BLOCK_PICTURE", StringComparison.OrdinalIgnoreCase))
            {
                var buf = new byte[val.Length / 4 * 3 + 3];
                if (Convert.TryFromBase64String(val, buf, out int len)) picture(buf[..len]);
                else Log.Warn("Failed to parse cover art block.");
                continue;
            }
            if (chapter is not null && chapter(key, val)) continue;
            // av_dict_set(AV_DICT_APPEND): the last entry takes the slot of the replaced one
            int i = tags.FindIndex(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (i >= 0)
            {
                val = tags[i].Value + ";" + val;
                tags[i] = tags[^1];
                tags.RemoveAt(tags.Count - 1);
            }
            tags.Add(new(key, val));
        }
        m.Clear();
        foreach (var (k, v) in tags) m.TryAdd(Convert2(k, toNative: false), v);
        return true;
    }

    /// <summary>ogm_chapter: CHAPTERnnn=hh:mm:ss.ttt sets start (ms), CHAPTERnnnNAME= sets title. False when it is an ordinary tag.</summary>
    public static bool ParseChapter(string key, string val, out int id, out long start, out string? title)
    {
        (id, start, title) = (0, 0, null);
        if (key.Length < 9 || !key.StartsWith("CHAPTER", StringComparison.OrdinalIgnoreCase)) return false;
        int p = 7;
        if (!Num(key, ref p, 3, out id)) return false;
        if (key.Length > 10)
        {
            title = val;
            return key.EndsWith("NAME", StringComparison.OrdinalIgnoreCase);
        }
        p = 0;
        if (!Num(val, ref p, 2, out int h) || !Lit(':') || !Num(val, ref p, 2, out int m) || !Lit(':') ||
            !Num(val, ref p, 2, out int s) || !Lit('.') || !Num(val, ref p, 3, out int ms)) return false;
        start = ms + 1000 * (s + 60 * (m + 60 * h));
        return true;

        bool Lit(char c) => p < val.Length && val[p++] == c;
        static bool Num(string t, ref int p, int width, out int v) // sscanf("%0Nd")
        {
            v = 0;
            while (p < t.Length && char.IsWhiteSpace(t[p])) p++;
            int end = Math.Min(t.Length, p + width);
            bool neg = p < end && t[p] == '-';
            if (p < end && t[p] is '-' or '+') p++;
            int first = p;
            for (; p < end && char.IsAsciiDigit(t[p]); p++) v = v * 10 + t[p] - '0';
            if (neg) v = -v;
            return p > first;
        }
    }

    private static string CString(ReadOnlySpan<byte> b)
    {
        int z = b.IndexOf((byte)0);
        return Encoding.UTF8.GetString(z < 0 ? b : b[..z]);
    }

    private static string Convert2(string key, bool toNative)
    {
        foreach (var (native, generic) in s_conv)
            if (key.Equals(toNative ? generic : native, StringComparison.OrdinalIgnoreCase)) return toNative ? native : generic;
        return key;
    }

    /// <summary>ff_metadata_conv(m, ff_vorbis_comment_metadata_conv, NULL): renames generic keys to native ones in place.</summary>
    public static void ToNative(Dictionary<string, string> m)
    {
        var tags = m.ToList();
        m.Clear();
        foreach (var (k, v) in tags) m.TryAdd(Convert2(k, toNative: true), v);
    }

    /// <summary>ff_metadata_conv to native names + ff_vorbis_comment_write. Without tags no chapters are written, as in C.</summary>
    public static byte[] Write(IReadOnlyDictionary<string, string> m, string vendor, IReadOnlyList<Chapter>? chapters = null)
    {
        var ms = new MemoryStream();
        var tags = new List<string>();
        foreach (var (k, v) in m) tags.Add(Convert2(k, toNative: true) + "=" + v);
        for (int i = 0; tags.Count > 0 && i < Math.Min(chapters?.Count ?? 0, 1000); i++)
        {
            var c = chapters![i];
            int s = (int)MathUtil.Rescale(c.Start, c.TimeBase.Num, c.TimeBase.Den);
            int millis = (int)(MathUtil.RescaleQ(c.Start, c.TimeBase, new(1, 1000)) % 1000);
            string time = $"CHAPTER{i:000}={s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}.{millis:000}";
            tags.Add(time);
            foreach (var (k, v) in c.Metadata) tags.Add($"{time[..10]}{(k == "title" ? "NAME" : k)}={v}");
        }
        Put(vendor);
        Span<byte> t = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(t, tags.Count);
        ms.Write(t);
        foreach (var s in tags) Put(s);
        return ms.ToArray();

        void Put(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            Span<byte> l = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(l, b.Length);
            ms.Write(l);
            ms.Write(b);
        }
    }
}
