// Port of libavformat/vorbis/comment/{reader,writer}.c and the parts of metadata.c / dict.c they rely on (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using FFmpeg.Util;

namespace FFmpeg.Format.LosslessAudio;

/// <summary>Vorbis comment blocks as used by FLAC, Ogg and Matroska. Chapters (CHAPTERxxx tags) are kept as plain tags.</summary>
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
    /// block is malformed. METADATA_BLOCK_PICTURE tags are passed (base64 decoded) to <paramref name="picture"/>.
    /// </summary>
    public static bool Read(Dictionary<string, string> m, ReadOnlySpan<byte> d, Action<byte[]>? picture = null)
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

    /// <summary>ff_metadata_conv to native names + ff_vorbis_comment_write.</summary>
    public static byte[] Write(IReadOnlyDictionary<string, string> m, string vendor)
    {
        var ms = new MemoryStream();
        var tags = new List<string>();
        foreach (var (k, v) in m) tags.Add(Convert2(k, toNative: true) + "=" + v);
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
