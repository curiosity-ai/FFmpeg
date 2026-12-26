// Port of libavformat/id3v2/writer.c and the tag writer of libavformat/mp3enc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>ID3v2EncContext: collects the frames of a tag, version 3 or 4, and writes them with one call.</summary>
internal sealed class Id3Writer(int version)
{
    private const byte Latin1 = 0, Utf16 = 1, Utf8 = 3;
    private const string PrivatePrefix = "id3v2_priv.";
    private readonly MemoryStream _tag = new();
    private readonly byte _encoding = version == 3 ? Utf16 : Utf8;
    private int _length;

    /// <summary>ff_id3v2_34_metadata_conv, backwards.</summary>
    private static readonly Dictionary<string, string> s_names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["comment"] = "COMM", ["album"] = "TALB", ["composer"] = "TCOM", ["genre"] = "TCON", ["copyright"] = "TCOP", ["encoded_by"] = "TENC", ["title"] = "TIT2", ["language"] = "TLAN",
        ["artist"] = "TPE1", ["album_artist"] = "TPE2", ["performer"] = "TPE3", ["disc"] = "TPOS", ["publisher"] = "TPUB", ["track"] = "TRCK", ["encoder"] = "TSSE", ["lyrics"] = "USLT",
    };

    /// <summary>ff_id3v2_4_metadata_conv, backwards.</summary>
    private static readonly Dictionary<string, string> s_names4 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["compilation"] = "TCMP", ["date"] = "TDRC", ["creation_time"] = "TDEN", ["album-sort"] = "TSOA", ["artist-sort"] = "TSOP", ["title-sort"] = "TSOT", ["disc_subtitle"] = "TSST", ["grouping"] = "TIT1",
    };

    private static readonly HashSet<string> s_frames =
    [
        "TALB", "TBPM", "TCOM", "TCON", "TCOP", "TDLY", "TENC", "TEXT", "TFLT", "TIT1", "TIT2", "TIT3", "TKEY", "TLAN", "TLEN", "TMED",
        "TOAL", "TOFN", "TOLY", "TOPE", "TOWN", "TPE1", "TPE2", "TPE3", "TPE4", "TPOS", "TPUB", "TRCK", "TRSN", "TRSO", "TSRC", "TSSE",
    ];
    private static readonly HashSet<string> s_frames4 = ["TDEN", "TDOR", "TDRC", "TDRL", "TDTG", "TIPL", "TMCL", "TMOO", "TPRO", "TSOA", "TSOP", "TSOT", "TSST"];
    private static readonly HashSet<string> s_frames3 = ["TDAT", "TIME", "TORY", "TRDA", "TSIZ", "TYER"];

    private static void PutSize(Span<byte> d, int size)
    {
        d[0] = (byte)(size >> 21 & 0x7f);
        d[1] = (byte)(size >> 14 & 0x7f);
        d[2] = (byte)(size >> 7 & 0x7f);
        d[3] = (byte)(size & 0x7f);
    }

    private static void PutString(Stream s, string text, byte encoding)
    {
        if (encoding == Utf16)
        {
            s.Write([0xff, 0xfe]);
            s.Write(Encoding.Unicode.GetBytes(text + "\0"));
        }
        else s.Write(Encoding.UTF8.GetBytes(text + "\0"));
    }

    private void Frame(Stream dst, ReadOnlySpan<byte> id, MemoryStream body, int counted)
    {
        Span<byte> h = stackalloc byte[Id3.V2HeaderSize];
        h.Clear();
        id.CopyTo(h);
        if (version == 3) BinaryPrimitives.WriteInt32BigEndian(h[4..], (int)body.Length);
        else PutSize(h[4..], (int)body.Length);
        dst.Write(h);
        body.WriteTo(dst);
        _length += counted + Id3.V2HeaderSize;
    }

    private void Frame(Stream dst, ReadOnlySpan<byte> id, MemoryStream body) => Frame(dst, id, body, (int)body.Length);

    private byte Pick(params ReadOnlySpan<string> texts)
    {
        if (_encoding == Utf16)
        {
            bool ascii = true;
            foreach (var s in texts) ascii &= Ascii.IsValid(s);
            if (ascii) return Latin1;
        }
        return _encoding;
    }

    private void Text(Stream dst, ReadOnlySpan<byte> id, params ReadOnlySpan<string> texts)
    {
        var body = new MemoryStream();
        byte enc = Pick(texts);
        body.WriteByte(enc);
        foreach (var s in texts) PutString(body, s, enc);
        Frame(dst, id, body);
    }

    private static bool IsLanguage(string s) => s.Length == 3 && Languages.ToBibliographic(s) is not null;

    /// <summary>id3v2_check_write_lang_descr_tag: COMM/USLT with optional "-description-lang" key suffixes.</summary>
    private bool Described(Stream dst, string key, string value)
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
            var body = new MemoryStream();
            byte enc = Pick(value, descr);
            body.WriteByte(enc);
            body.Write(Encoding.ASCII.GetBytes(lang));
            PutString(body, descr, enc);
            PutString(body, value, enc);
            Frame(dst, Encoding.ASCII.GetBytes(id), body);
            return true;
        }
        return false;
    }

    private bool Private(Stream dst, string key, string value)
    {
        if (!key.StartsWith(PrivatePrefix, StringComparison.Ordinal)) return false;
        var body = new MemoryStream();
        PutString(body, key[PrivatePrefix.Length..], Utf8);
        byte[] v = Encoding.UTF8.GetBytes(value);
        for (int i = 0; i < v.Length; i++)
        {
            if (v[i] == '\\' && i + 1 < v.Length && v[i + 1] == 'x')
            {
                if (i + 3 >= v.Length || !char.IsAsciiHexDigit((char)v[i + 2]) || !char.IsAsciiHexDigit((char)v[i + 3])) throw SharpFFException.InvalidArgument($"Invalid escape in metadata tag '{key}'");
                body.WriteByte(Convert.ToByte(Encoding.ASCII.GetString(v, i + 2, 2), 16));
                i += 3;
            }
            else body.WriteByte(v[i]);
        }
        Frame(dst, "PRIV"u8, body);
        return true;
    }

    private static void Rename(Dictionary<string, string> d, Dictionary<string, string> names)
    {
        var all = d.ToArray();
        d.Clear();
        foreach (var (k, v) in all) Meta.Set(d, names.GetValueOrDefault(k, k), v);
    }

    /// <summary>id3v2_3_metadata_split_date.</summary>
    private static void SplitDate(Dictionary<string, string> d)
    {
        var all = d.ToArray();
        d.Clear();
        foreach (var (key, v) in all)
        {
            int i = 0;
            if (key.Equals("date", StringComparison.OrdinalIgnoreCase))
            {
                while (i < v.Length && char.IsAsciiDigit(v[i])) i++;
                if (i == v.Length || v[i] == '-')
                {
                    Meta.Set(d, "TYER", v[..Math.Min(4, v.Length)]);
                    if (v.Length >= i + 6 && v[i + 1] is '0' or '1' && char.IsAsciiDigit(v[i + 2]) && v[i + 3] == '-' && v[i + 4] is >= '0' and <= '3' && char.IsAsciiDigit(v[i + 5]) && (v.Length == i + 6 || v[i + 6] == ' '))
                        Meta.Set(d, "TDAT", string.Concat(v.AsSpan(i + 4, 2), v.AsSpan(i + 1, 2)));
                    continue;
                }
            }
            Meta.Set(d, key, v);
        }
    }

    private void Metadata(Stream dst, Dictionary<string, string> metadata)
    {
        Rename(metadata, s_names);
        if (version == 3) SplitDate(metadata);
        else Rename(metadata, s_names4);
        foreach (var (key, value) in metadata)
        {
            if (Described(dst, key, value)) continue;
            if (s_frames.Contains(key) || (version == 3 ? s_frames3 : s_frames4).Contains(key)) Text(dst, Encoding.ASCII.GetBytes(key), value);
            else if (!Private(dst, key, value)) Text(dst, "TXXX"u8, key, value);
        }
    }

    /// <summary>ff_id3v2_write_metadata; as in C the keys of the muxer's metadata become frame names.</summary>
    public void Metadata(Muxer m)
    {
        if (FormatUtil.CreationTime(m.Metadata) is { } time) FormatUtil.SetTimestamp(m.Metadata, "creation_time", time);
        Metadata(_tag, m.Metadata);
        if (m.Chapters.Count == 0) return;
        var body = new MemoryStream();
        body.Write("toc\0"u8);
        body.Write([3, (byte)m.Chapters.Count]);
        for (int i = 0; i < m.Chapters.Count; i++) PutString(body, $"ch{i}", Utf8);
        Frame(_tag, "CTOC"u8, body);
        Span<byte> times = stackalloc byte[16];
        for (int i = 0; i < m.Chapters.Count; i++)
        {
            var c = m.Chapters[i];
            Rational ms = new(1, 1000);
            body = new();
            PutString(body, $"ch{i}", Utf8);
            int name = (int)body.Length;
            times.Fill(0xff);
            BinaryPrimitives.WriteInt32BigEndian(times, (int)MathUtil.RescaleQ(c.Start, c.TimeBase, ms));
            BinaryPrimitives.WriteInt32BigEndian(times[4..], (int)MathUtil.RescaleQ(c.End, c.TimeBase, ms));
            body.Write(times);
            Metadata(body, c.Metadata);
            Frame(_tag, "CHAP"u8, body, name + 16);
        }
    }

    /// <summary>The MIME type of attached pictures of a codec; null when they cannot be stored.</summary>
    private static string? MimeType(CodecId id) => id switch
    {
        CodecId.Gif => "image/gif", CodecId.Mjpeg => "image/jpeg", CodecId.Jpegxl => "image/jxl", CodecId.Png => "image/png", CodecId.Tiff => "image/tiff", CodecId.Bmp => "image/bmp", CodecId.Webp => "image/webp", _ => null,
    };

    /// <summary>ff_id3v2_write_apic.</summary>
    public void Picture(MediaStream st, ReadOnlySpan<byte> data)
    {
        string mime = MimeType(st.Par.CodecId) ?? throw SharpFFException.InvalidArgument($"No mimetype is known for stream {st.Index}, cannot write an attached picture.");
        string title = Meta.Get(st.Metadata, "title") ?? "";
        var body = new MemoryStream();
        byte enc = Pick(title);
        body.WriteByte(enc);
        PutString(body, mime, Utf8);
        body.WriteByte((byte)(Meta.Get(st.Metadata, "comment") is { } type ? Id3.PictureType(type) : 0));
        PutString(body, title, enc);
        body.Write(data);
        Frame(_tag, "APIC"u8, body);
    }

    /// <summary>ff_id3v2_finish.</summary>
    public void Finish(IOWriter io, int padding, string magic = "ID3")
    {
        padding = Math.Clamp(padding < 0 ? 10 : padding, 10, 268435455 - _length);
        Span<byte> h = stackalloc byte[Id3.V2HeaderSize];
        h.Clear();
        Encoding.ASCII.GetBytes(magic, h);
        h[3] = (byte)version;
        PutSize(h[6..], _length + padding);
        io.Write(h);
        io.Write(_tag.GetBuffer().AsSpan(0, (int)_tag.Length));
        io.Fill(0, padding);
    }

    /// <summary>ff_id3v2_write_simple.</summary>
    public static void WriteSimple(Muxer m, int version, string magic = "ID3")
    {
        var w = new Id3Writer(version);
        w.Metadata(m);
        w.Finish(m.IO, m.Options.GetInt("metadata_header_padding", -1), magic);
    }

    /// <summary>id3v1_create_tag from frame names; false when nothing was stored.</summary>
    public static bool CreateV1(Dictionary<string, string> d, Span<byte> tag)
    {
        tag.Clear();
        "TAG"u8.CopyTo(tag);
        bool any = Put(tag[3..], 30, "TIT2");
        any |= Put(tag[33..], 30, "TPE1");
        any |= Put(tag[63..], 30, "TALB");
        any |= Put(tag[93..], 4, "TYER") || Put(tag[93..], 4, "TDRC") || Put(tag[93..], 4, "TDAT");
        any |= Put(tag[97..], 30, "comment");
        if (Meta.Get(d, "TRCK") is { } track)
        {
            tag[125] = 0;
            tag[126] = (byte)Mov.MovMuxer.Atoi(track);
            any = true;
        }
        tag[127] = 0xff;
        if (Meta.Get(d, "TCON") is { } genre && Id3.GenreNumber(genre) is >= 0 and int g)
        {
            tag[127] = (byte)g;
            any = true;
        }
        return any;

        bool Put(Span<byte> dst, int size, string key)
        {
            if (Meta.Get(d, key) is not { } v) return false;
            var b = Encoding.UTF8.GetBytes(v);
            b.AsSpan(0, Math.Min(size, b.Length)).CopyTo(dst);
            return true;
        }
    }
}
