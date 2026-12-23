// Port of libavformat/id3v2/writer.c (text frames of version 2.4) and ff_ape_write_tag of libavformat/apetag.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using FFmpeg.Codec;
using FFmpeg.Util;

namespace FFmpeg.Format.Aac;

/// <summary>Metadata tags written around raw audio streams.</summary>
internal static class TagWriter
{
    private const string PrivatePrefix = "id3v2_priv.";

    /// <summary>ff_id3v2_34_metadata_conv and ff_id3v2_4_metadata_conv, first match wins.</summary>
    private static readonly Dictionary<string, string> s_id3Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["comment"] = "COMM", ["album"] = "TALB", ["composer"] = "TCOM", ["genre"] = "TCON", ["copyright"] = "TCOP", ["encoded_by"] = "TENC",
        ["title"] = "TIT2", ["language"] = "TLAN", ["artist"] = "TPE1", ["album_artist"] = "TPE2", ["performer"] = "TPE3", ["disc"] = "TPOS",
        ["publisher"] = "TPUB", ["track"] = "TRCK", ["encoder"] = "TSSE", ["lyrics"] = "USLT", ["compilation"] = "TCMP", ["date"] = "TDRC",
        ["creation_time"] = "TDEN", ["album-sort"] = "TSOA", ["artist-sort"] = "TSOP", ["title-sort"] = "TSOT", ["disc_subtitle"] = "TSST", ["grouping"] = "TIT1",
    };

    private static readonly HashSet<string> s_textFrames =
    [
        "TALB", "TBPM", "TCOM", "TCON", "TCOP", "TDLY", "TENC", "TEXT", "TFLT", "TIT1", "TIT2", "TIT3", "TKEY", "TLAN", "TLEN", "TMED",
        "TOAL", "TOFN", "TOLY", "TOPE", "TOWN", "TPE1", "TPE2", "TPE3", "TPE4", "TPOS", "TPUB", "TRCK", "TRSN", "TRSO", "TSRC", "TSSE",
        "TDEN", "TDOR", "TDRC", "TDRL", "TDTG", "TIPL", "TMCL", "TMOO", "TPRO", "TSOA", "TSOP", "TSOT", "TSST",
    ];

    private static void PutSize(Span<byte> d, int size)
    {
        d[0] = (byte)(size >> 21 & 0x7f);
        d[1] = (byte)(size >> 14 & 0x7f);
        d[2] = (byte)(size >> 7 & 0x7f);
        d[3] = (byte)(size & 0x7f);
    }

    private static void Frame(MemoryStream tag, string id, ReadOnlySpan<byte> body)
    {
        Span<byte> h = stackalloc byte[Id3.V2HeaderSize];
        h.Clear();
        Encoding.ASCII.GetBytes(id, h);
        PutSize(h[4..], body.Length);
        tag.Write(h);
        tag.Write(body);
    }

    /// <summary>An ISO 639-2 looking suffix; the reference checks it against its language table.</summary>
    private static bool IsLanguage(string s) => s.Length == 3 && s.All(char.IsAsciiLetterLower);

    /// <summary>id3v2_check_write_lang_descr_tag: COMM/USLT with optional "-description-lang" key suffixes.</summary>
    private static bool LangFrame(MemoryStream tag, string key, string value)
    {
        foreach (var (name, id) in (ReadOnlySpan<(string, string)>)[("comment", "COMM"), ("lyrics", "USLT")])
        {
            string lang = "und", descr = "";
            if (key != id)
            {
                if (!key.StartsWith(name, StringComparison.Ordinal) || key.Length > name.Length && key[name.Length] != '-') continue;
                if (key.Length > name.Length)
                {
                    string rest = key[(name.Length + 1)..];
                    int dash = rest.LastIndexOf('-');
                    string suffix = rest[(dash + 1)..];
                    if (IsLanguage(suffix)) (lang, descr) = (suffix, dash < 0 ? "" : rest[..dash]);
                    else descr = dash >= 0 && suffix.Length == 0 ? rest[..dash] : rest;
                }
            }
            Frame(tag, id, Encoding.UTF8.GetBytes($"\u0003{lang}{descr}\0{value}\0"));
            return true;
        }
        return false;
    }

    private static bool PrivateFrame(MemoryStream tag, string key, string value)
    {
        if (!key.StartsWith(PrivatePrefix, StringComparison.Ordinal)) return false;
        var body = new MemoryStream();
        body.Write(Encoding.UTF8.GetBytes(key[PrivatePrefix.Length..] + "\0"));
        byte[] v = Encoding.UTF8.GetBytes(value);
        for (int i = 0; i < v.Length; i++)
        {
            if (v[i] == '\\' && i + 1 < v.Length && v[i + 1] == 'x')
            {
                if (i + 3 >= v.Length || !char.IsAsciiHexDigit((char)v[i + 2]) || !char.IsAsciiHexDigit((char)v[i + 3])) throw FFmpegException.InvalidArgument($"Invalid escape in metadata tag '{key}'");
                body.WriteByte(Convert.ToByte(Encoding.ASCII.GetString(v, i + 2, 2), 16));
                i += 3;
            }
            else body.WriteByte(v[i]);
        }
        Frame(tag, "PRIV", body.ToArray());
        return true;
    }

    /// <summary>ff_id3v2_write_simple(s, 4, "ID3") without chapters.</summary>
    public static void WriteId3v24(IOWriter io, Dictionary<string, string> metadata)
    {
        var tag = new MemoryStream();
        foreach (var (k, value) in metadata)
        {
            string key = s_id3Names.GetValueOrDefault(k, k);
            if (LangFrame(tag, key, value)) continue;
            if (s_textFrames.Contains(key)) Frame(tag, key, Encoding.UTF8.GetBytes($"\u0003{value}\0"));
            else if (!PrivateFrame(tag, key, value)) Frame(tag, "TXXX", Encoding.UTF8.GetBytes($"\u0003{key}\0{value}\0"));
        }
        tag.Write(stackalloc byte[10]); // padding
        Span<byte> size = stackalloc byte[4];
        PutSize(size, (int)tag.Length);
        io.Write("ID3\u0004\0\0"u8);
        io.Write(size);
        io.Write(tag.ToArray());
    }

    /// <summary>ff_ape_write_tag.</summary>
    public static void WriteApe(IOWriter io, Dictionary<string, string> metadata)
    {
        var items = new MemoryStream();
        uint count = 0;
        Span<byte> head = stackalloc byte[8];
        foreach (var (key, value) in metadata)
        {
            if (!Ascii.IsValid(key)) continue;
            byte[] v = Encoding.UTF8.GetBytes(value);
            head.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(head, v.Length);
            items.Write(head);
            items.Write(Encoding.ASCII.GetBytes(key + "\0"));
            items.Write(v);
            count++;
        }
        if (count == 0) return;
        const uint containsHeader = 1u << 31, isHeader = 1u << 29;
        Block(containsHeader | isHeader);
        io.Write(items.ToArray());
        Block(containsHeader);

        void Block(uint flags)
        {
            io.Write("APETAGEX"u8);
            io.WriteU32LE(2000);
            io.WriteU32LE((uint)items.Length + 32);
            io.WriteU32LE(count);
            io.WriteU32LE(flags);
            io.WriteU64LE(0);
        }
    }
}
