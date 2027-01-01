// Port of libavformat/id3v2/reader.c, id3v1.c and the parts of apetag.c needed to find and read trailing tags (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>ID3v1, ID3v2 and APE tag helpers shared by the audio demuxers.</summary>
public static class Id3
{
    public const int V2HeaderSize = 10, V1TagSize = 128;

    /// <summary>ID3v2ExtraMetaAPIC.</summary>
    public sealed record Picture(CodecId Codec, string Type, string Description, byte[] Data);
    /// <summary>ID3v2ExtraMetaCHAP (milliseconds).</summary>
    public sealed record ChapterFrame(string Id, uint Start, uint End, Dictionary<string, string> Metadata);

    /// <summary>ID3v2ExtraMeta lists.</summary>
    public sealed class Extra
    {
        public readonly List<Picture> Pictures = [];
        public readonly List<ChapterFrame> Chapters = [];
        public readonly List<(string Owner, byte[] Data)> Private = [];
        /// <summary>ID3v2ExtraMetaGEOB: general encapsulated objects; collected only on request.</summary>
        public List<(string Description, byte[] Data)>? Objects;
        /// <summary>-fflags legacy_id3v2_comm_keys: the description of a comment is a metadata key as well.</summary>
        internal bool LegacyKeys;
    }

    private static readonly string[] s_genres =
    [
        "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop", "Jazz", "Metal", "New Age", "Oldies", "Other", "Pop", "R&B", "Rap", "Reggae",
        "Rock", "Techno", "Industrial", "Alternative", "Ska", "Death Metal", "Pranks", "Soundtrack", "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk", "Fusion",
        "Trance", "Classical", "Instrumental", "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise", "AlternRock", "Bass", "Soul", "Punk", "Space", "Meditative",
        "Instrumental Pop", "Instrumental Rock", "Ethnic", "Gothic", "Darkwave", "Techno-Industrial", "Electronic", "Pop-Folk", "Eurodance", "Dream", "Southern Rock",
        "Comedy", "Cult", "Gangsta", "Top 40", "Christian Rap", "Pop/Funk", "Jungle", "Native American", "Cabaret", "New Wave", "Psychedelic", "Rave", "Showtunes",
        "Trailer", "Lo-Fi", "Tribal", "Acid Punk", "Acid Jazz", "Polka", "Retro", "Musical", "Rock & Roll", "Hard Rock", "Folk", "Folk-Rock", "National Folk", "Swing",
        "Fast Fusion", "Bebop", "Latin", "Revival", "Celtic", "Bluegrass", "Avantgarde", "Gothic Rock", "Progressive Rock", "Psychedelic Rock", "Symphonic Rock",
        "Slow Rock", "Big Band", "Chorus", "Easy Listening", "Acoustic", "Humour", "Speech", "Chanson", "Opera", "Chamber Music", "Sonata", "Symphony", "Booty Bass",
        "Primus", "Porn Groove", "Satire", "Slow Jam", "Club", "Tango", "Samba", "Folklore", "Ballad", "Power Ballad", "Rhythmic Soul", "Freestyle", "Duet", "Punk Rock",
        "Drum Solo", "A Cappella", "Euro-House", "Dance Hall", "Goa", "Drum & Bass", "Club-House", "Hardcore Techno", "Terror", "Indie", "BritPop", "Negerpunk",
        "Polsk Punk", "Beat", "Christian Gangsta Rap", "Heavy Metal", "Black Metal", "Crossover", "Contemporary Christian", "Christian Rock", "Merengue", "Salsa",
        "Thrash Metal", "Anime", "Jpop", "Synthpop", "Abstract", "Art Rock", "Baroque", "Bhangra", "Big Beat", "Breakbeat", "Chillout", "Downtempo", "Dub", "EBM",
        "Eclectic", "Electro", "Electroclash", "Emo", "Experimental", "Garage", "Global", "IDM", "Illbient", "Industro-Goth", "Jam Band", "Krautrock", "Leftfield",
        "Lounge", "Math Rock", "New Romantic", "Nu-Breakz", "Post-Punk", "Post-Rock", "Psytrance", "Shoegaze", "Space Rock", "Trop Rock", "World Music", "Neoclassical",
        "Audiobook", "Audio Theatre", "Neue Deutsche Welle", "Podcast", "Indie Rock", "G-Funk", "Dubstep", "Garage Rock", "Psybient",
    ];

    private static readonly string[] s_pictureTypes =
    [
        "Other", "32x32 pixels 'file icon'", "Other file icon", "Cover (front)", "Cover (back)", "Leaflet page", "Media (e.g. label side of CD)",
        "Lead artist/lead performer/soloist", "Artist/performer", "Conductor", "Band/Orchestra", "Composer", "Lyricist/text writer",
        "Recording Location", "During recording", "During performance", "Movie/video screen capture", "A bright coloured fish", "Illustration",
        "Band/artist logotype", "Publisher/Studio logotype",
    ];

    /// <summary>ff_id3v2_picture_types; "Other" for unknown types.</summary>
    internal static string PictureType(int type) => s_pictureTypes[(uint)type < (uint)s_pictureTypes.Length ? type : 0];

    /// <summary>The number of a picture type; 0 for unknown ones.</summary>
    internal static int PictureType(string name) => Math.Max(0, Array.FindIndex(s_pictureTypes, s => s.Equals(name, StringComparison.OrdinalIgnoreCase)));
    /// <summary>The ID3v1 number of a genre name, or -1.</summary>
    internal static int GenreNumber(string name) => Array.FindIndex(s_genres, s => s.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>ff_id3v2_34_metadata_conv, id3v2_2_metadata_conv and ff_id3v2_4_metadata_conv.</summary>
    private static readonly Dictionary<string, string> s_names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["COMM"] = "comment", ["TALB"] = "album", ["TCOM"] = "composer", ["TCON"] = "genre", ["TCOP"] = "copyright", ["TENC"] = "encoded_by",
        ["TIT2"] = "title", ["TLAN"] = "language", ["TPE1"] = "artist", ["TPE2"] = "album_artist", ["TPE3"] = "performer", ["TPOS"] = "disc",
        ["TPUB"] = "publisher", ["TRCK"] = "track", ["TSSE"] = "encoder", ["USLT"] = "lyrics",
        ["TAL"] = "album", ["TCO"] = "genre", ["TCP"] = "compilation", ["TT2"] = "title", ["TEN"] = "encoded_by", ["TP1"] = "artist",
        ["TP2"] = "album_artist", ["TP3"] = "performer", ["TRK"] = "track",
        ["TCMP"] = "compilation", ["TDRC"] = "date", ["TDRL"] = "date", ["TDEN"] = "creation_time", ["TSOA"] = "album-sort", ["TSOP"] = "artist-sort",
        ["TSOT"] = "title-sort", ["TSST"] = "disc_subtitle", ["TIT1"] = "grouping",
    };

    /// <summary>ff_id3v2_match.</summary>
    public static bool IsV2(ReadOnlySpan<byte> b) => IsV2(b, "ID3"u8);

    /// <summary>The same with another magic ("ea3" of OpenMG files).</summary>
    public static bool IsV2(ReadOnlySpan<byte> b, ReadOnlySpan<byte> magic) =>
        b.Length >= V2HeaderSize && b.StartsWith(magic) && b[3] != 0xff && b[4] != 0xff && ((b[6] | b[7] | b[8] | b[9]) & 0x80) == 0;

    /// <summary>ff_id3v2_tag_len: total size of the tag that starts with this header.</summary>
    public static int V2TagLength(ReadOnlySpan<byte> b) => SyncSafe(b[6..]) + V2HeaderSize + ((b[5] & 0x10) != 0 ? V2HeaderSize : 0);

    private static int SyncSafe(ReadOnlySpan<byte> b) => (b[0] & 0x7f) << 21 | (b[1] & 0x7f) << 14 | (b[2] & 0x7f) << 7 | b[3] & 0x7f;

    /// <summary>Moves a seekable reader behind any ID3v2 tags; returns the new position.</summary>
    public static long SkipV2(IOReader io)
    {
        while (io.CanSeek)
        {
            var h = io.Peek(V2HeaderSize);
            if (!IsV2(h)) break;
            long end = io.Position + V2TagLength(h);
            if (end >= io.Length) break;
            io.Seek(end);
        }
        return io.Position;
    }

    private static void SetNew(Dictionary<string, string> d, string key, string value) => d.TryAdd(key, value);

    /// <summary>ff_metadata_conv; the order stays. Of entries that get the same name only the first is kept (C keeps all, av_dict_get returns the first).</summary>
    private static void Convert(Dictionary<string, string> d)
    {
        var all = d.ToArray();
        d.Clear();
        foreach (var (k, v) in all) d.TryAdd(s_names.GetValueOrDefault(k, k), v);
    }

    /// <summary>
    /// ff_id3v2_read_dict: reads all ID3v2 tags at the current position into metadata. Demuxers call it first in ReadHeader and
    /// pass the result to <see cref="Apply"/> after adding their own stream.
    /// </summary>
    public static Extra ReadV2(IOReader io, Dictionary<string, string> metadata, bool legacyKeys = false) => ReadV2(io, metadata, "ID3"u8, false, legacyKeys);

    public static Extra ReadV2(IOReader io, Dictionary<string, string> metadata, ReadOnlySpan<byte> magic, bool objects, bool legacyKeys = false)
    {
        var extra = new Extra { Objects = objects ? [] : null, LegacyKeys = legacyKeys };
        while (true)
        {
            var h = io.Peek(V2HeaderSize);
            if (!IsV2(h, magic)) break;
            int len = SyncSafe(h[6..]);
            byte version = h[3], flags = h[5];
            io.Skip(V2HeaderSize);
            long end = io.Position + len;
            if (io.Length >= 0) len = (int)Math.Min(len, io.Length - io.Position);
            string? reason = Parse(io.ReadBytes(len), metadata, version, flags, extra);
            if (reason is not null) Log.Verbose($"ID3v2.{version} tag skipped, cannot handle {reason}");
            if (version == 4 && (flags & 0x10) != 0 && reason is null) end += 10;
            if (io.Length >= 0) end = Math.Min(end, io.Length);
            io.Seek(end);
        }
        Convert(metadata);
        MergeDate(metadata);
        return extra;
    }

    /// <summary>
    /// The end of avformat_open_input for formats with FF_INFMT_FLAG_ID3V2_AUTO: the text of the leading tag is only used when
    /// the demuxer found no metadata, its pictures, chapters and private frames always.
    /// </summary>
    public static void ApplyLeading(Extra extra, Dictionary<string, string> leading, Demuxer d, Func<MediaStream> newStream)
    {
        if (d.Metadata.Count == 0) foreach (var (k, v) in leading) d.Metadata[k] = v;
        else if (leading.Count > 0) Log.Warn("Discarding ID3 tags because more suitable tags were found.");
        Apply(extra, d, newStream);
    }

    /// <summary>ff_id3v2_parse_apic, _parse_chapters and _parse_priv.</summary>
    public static void Apply(Extra extra, Demuxer d, Func<MediaStream> newStream)
    {
        foreach (var p in extra.Pictures)
        {
            var st = newStream();
            st.Disposition |= Disposition.AttachedPic;
            st.Par.CodecType = MediaType.Video;
            st.Par.CodecId = p.Data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]) ? CodecId.Png : p.Codec;
            var pkt = new Packet { StreamIndex = st.Index, Flags = PacketFlags.Key };
            pkt.CopyFrom(p.Data);
            st.AttachedPic = pkt;
            if (p.Description.Length > 0) Meta.Set(st.Metadata, "title", p.Description);
            Meta.Set(st.Metadata, "comment", p.Type);
        }
        for (int i = 0; i < extra.Chapters.Count; i++)
        {
            var c = extra.Chapters[i];
            var ch = new Chapter { Id = i, Start = c.Start, End = c.End, TimeBase = new(1, 1000) };
            Meta.Set(ch.Metadata, "title", c.Id);
            foreach (var (k, v) in c.Metadata) Meta.Set(ch.Metadata, k, v);
            d.Chapters.Add(ch);
        }
        AddPrivate(extra, d.Metadata);
    }

    /// <summary>ff_id3v2_parse_priv_dict.</summary>
    public static void AddPrivate(Extra extra, Dictionary<string, string> metadata)
    {
        foreach (var (owner, data) in extra.Private)
        {
            var sb = new StringBuilder(data.Length);
            foreach (byte b in data)
                if (b is < 32 or > 126 or (byte)'\\') sb.Append($"\\x{b:x2}"); else sb.Append((char)b);
            SetNew(metadata, "id3v2_priv." + owner, sb.ToString());
        }
    }

    private static bool IsTag(ReadOnlySpan<byte> t)
    {
        foreach (byte b in t) if (b is not (>= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9')) return false;
        return true;
    }

    private static bool IsSyncSafe(uint size) => (size & 0x80808080) == 0;
    private static uint FromSyncSafe(uint s) => s & 0x7f | (s & 0x7f00) >> 1 | (s & 0x7f0000) >> 2 | (s & 0x7f000000) >> 3;

    /// <summary>check_tag: is offset a plausible frame boundary?</summary>
    private static bool CheckTag(ReadOnlySpan<byte> d, long offset)
    {
        if (offset > d.Length) return false;
        d = d[(int)offset..];
        if (d.Length < 4) return !d.ContainsAnyExcept((byte)0);
        if (BinaryPrimitives.ReadUInt32BigEndian(d) == 0) return true;
        if (d.Length < V2HeaderSize || !IsTag(d[..4])) return false;
        uint n = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
        return (IsSyncSafe(n) ? FromSyncSafe(n) : n) <= d.Length - V2HeaderSize;
    }

    /// <summary>id3v2_parse on the tag body; returns why the tag was skipped, if so.</summary>
    private static string? Parse(byte[] tagData, Dictionary<string, string> metadata, byte version, byte flags, Extra extra)
    {
        var d = (ReadOnlySpan<byte>)tagData;
        if (version is < 2 or > 4) return "version";
        if (version == 2 && (flags & 0x40) != 0) return "compression";
        bool v34 = version != 2, unsync = (flags & 0x80) != 0;
        int header = v34 ? 10 : 6, idLen = v34 ? 4 : 3;
        if (v34 && (flags & 0x40) != 0)
        {
            if (d.Length < 4) return "extended header too long.";
            int ext = SyncSafe(d) - (version == 4 ? 4 : 0);
            if (ext < 0) return "invalid extended header length";
            if (ext + 4 > d.Length) return "extended header too long.";
            d = d[(ext + 4)..];
        }
        while (d.Length >= header)
        {
            var id = d[..idLen];
            uint size = v34 ? BinaryPrimitives.ReadUInt32BigEndian(d[4..]) : (uint)(d[3] << 16 | d[4] << 8 | d[5]);
            int tflags = v34 ? BinaryPrimitives.ReadUInt16BigEndian(d[8..]) : 0;
            if (version == 4 && size > 0x7f)
            {   // some encoders incorrectly use v3 sizes, so check the next tag to see which one to use
                if (size <= d.Length - header)
                {
                    uint ss = FromSyncSafe(size);
                    if (IsSyncSafe(size) && CheckTag(d, header + ss)) size = ss;
                    else if (!CheckTag(d, header + (long)size)) break;
                }
                else if (IsSyncSafe(size)) size = FromSyncSafe(size);
            }
            if (size > d.Length - header) break;
            var body = d.Slice(header, (int)size);
            d = d[(header + (int)size)..];
            if (body.IsEmpty) continue;
            int dlen = body.Length;
            if ((tflags & 1) != 0)
            {
                if (body.Length < 4) break;
                dlen = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(body), int.MaxValue);
                body = body[4..];
            }
            string tag = Encoding.Latin1.GetString(id);
            bool text = id[0] == 'T', lyrics = tag == "USLT", comment = tag == (v34 ? "COMM" : "COM");
            bool special = tag is "CHAP" or "PRIV" || tag == (v34 ? "APIC" : "PIC") || extra.Objects is not null && tag == (v34 ? "GEOB" : "GEO");
            if ((tflags & 4) != 0) { Log.Warn($"Skipping encrypted ID3v2 frame {tag}."); continue; }
            if (!(text || lyrics || comment || special))
            {
                if (id[0] == 0) break; // padding
                continue;
            }
            if (unsync || (tflags & 2) != 0)
            {
                var b = new byte[body.Length];
                int n = 0;
                for (int i = 0; i < body.Length; i++)
                {
                    b[n++] = body[i];
                    if (body[i] == 0xff && i + 1 < body.Length && body[i + 1] == 0) i++;
                }
                body = b.AsSpan(0, n);
            }
            if ((tflags & 8) != 0)
            {
                if (body.IsEmpty || dlen / 32768 > body.Length) continue;
                var u = new byte[dlen];
                try
                {
                    using var z = new ZLibStream(new MemoryStream(body.ToArray()), CompressionMode.Decompress);
                    body = u.AsSpan(0, z.ReadAtLeast(u, dlen, false));
                }
                catch (InvalidDataException) { Log.Error("Failed to uncompress tag"); continue; }
            }
            if (text) TextFrame(body, metadata, tag);
            else if (lyrics) LanguageFrame(body, "lyrics", metadata);
            else if (comment) LanguageFrame(body, "comment", metadata, extra.LegacyKeys);
            else if (tag == "CHAP") ChapterTag(body, version, extra);
            else if (tag == "PRIV")
            {
                if (DecodeString(ref body, 0) is { } owner) extra.Private.Add((owner, body.ToArray()));
            }
            else if (tag is "GEOB" or "GEO") ObjectTag(body, extra);
            else PictureTag(body, version, extra);
        }
        return null;
    }

    /// <summary>decode_str: reads up to the terminator or the end; null on error.</summary>
    private static string? DecodeString(ref ReadOnlySpan<byte> d, int encoding)
    {
        if (d.IsEmpty) return "";
        bool big = true;
        switch (encoding)
        {
            case 0 or 3:
            {
                int n = d.IndexOf((byte)0), len = n < 0 ? d.Length : n;
                string s = (encoding == 0 ? Encoding.Latin1 : Encoding.UTF8).GetString(d[..len]);
                d = d[(n < 0 ? len : len + 1)..];
                return s;
            }
            case 1:
            {
                if (d.Length < 2) return null;
                int bom = d[0] << 8 | d[1];
                d = d[2..];
                if (bom == 0) return "";
                if (bom is not (0xfffe or 0xfeff)) return null;
                big = bom == 0xfeff;
                goto case 2;
            }
            case 2:
            {
                int n = 0;
                while (n + 1 < d.Length && (d[n] | d[n + 1]) != 0) n += 2;
                string s = (big ? Encoding.BigEndianUnicode : Encoding.Unicode).GetString(d[..n]);
                d = d[Math.Min(d.Length, n + 2 <= d.Length ? n + 2 : n)..];
                return s;
            }
            default:
                Log.Warn($"Unknown encoding {encoding}");
                return "";
        }
    }

    private static int GenreIndex(string s)
    {
        bool paren = s.StartsWith('(');
        int i = paren ? 1 : 0, v = 0, start = i;
        for (; i < s.Length && char.IsAsciiDigit(s[i]) && i < 8; i++) v = v * 10 + s[i] - '0';
        if (i == start || v >= s_genres.Length) return -1;
        return paren ? i < s.Length && s[i] == ')' ? v : -1 : i == s.Length ? v : -1;
    }

    private static void TextFrame(ReadOnlySpan<byte> d, Dictionary<string, string> metadata, string key)
    {
        if (d.IsEmpty) return;
        int enc = d[0];
        d = d[1..];
        if (DecodeString(ref d, enc) is not { } value) { Log.Error($"Error reading frame {key}, skipped"); return; }
        if (key is "TCON" or "TCO" && GenreIndex(value) is >= 0 and int g) value = s_genres[g];
        else if (key is "TXXX" or "TXX")
        {
            key = value;
            if (DecodeString(ref d, enc) is not { } v) { Log.Error($"Error reading frame {key}, skipped"); return; }
            value = v;
        }
        else if (value.Length == 0) return;
        SetNew(metadata, key, value);
    }

    private static void LanguageFrame(ReadOnlySpan<byte> d, string key, Dictionary<string, string> metadata, bool legacy = false)
    {
        if (d.Length < 4) return;
        int enc = d[0], z = d.Slice(1, 3).IndexOf((byte)0);
        string lang = Encoding.Latin1.GetString(d.Slice(1, z < 0 ? 3 : z)).ToLowerInvariant();
        if (lang is "xxx" or "und") lang = "";
        d = d[4..];
        if (DecodeString(ref d, enc) is not { } descr || DecodeString(ref d, enc) is not { } value) { Log.Error($"Error reading {key} frame, skipped"); return; }
        if (descr.Length > 0)
        {
            if (legacy) SetNew(metadata, descr, value);
            bool looksLikeLanguage = descr.Length == 3 || descr.Length > 4 && descr[^4] == '-';
            if (lang.Length > 0) key = $"{key}-{descr}-{lang}";
            else if (looksLikeLanguage && IsLanguage(descr[^3..])) key = $"{key}-{descr}-und";
            else key = $"{key}-{descr}";
        }
        else if (lang.Length == 3) key = $"{key}-{lang}";
        SetNew(metadata, key, value);
    }

    /// <summary>ff_convert_lang_to(.., AV_LANG_ISO639_2_BIBL) != NULL, approximated with the ISO 639 codes known to the runtime.</summary>
    private static bool IsLanguage(string code) =>
        System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.NeutralCultures).Any(c => c.ThreeLetterISOLanguageName == code);

    private static void PictureTag(ReadOnlySpan<byte> d, int version, Extra extra)
    {
        if (d.Length <= 4 || version == 2 && d.Length <= 6) return;
        int enc = d[0];
        d = d[1..];
        string mime;
        if (version == 2)
        {
            mime = Encoding.Latin1.GetString(d[..3]);
            d = d[3..];
        }
        else
        {
            int n = d.IndexOf((byte)0);
            if (n < 0 || n + 1 >= d.Length) return;
            mime = Encoding.Latin1.GetString(d[..n]);
            d = d[(n + 1)..];
        }
        var id = mime.ToLowerInvariant() switch
        {
            "image/gif" => CodecId.Gif, "image/jpeg" or "image/jpg" or "jpg" => CodecId.Mjpeg, "image/jxl" => CodecId.Jpegxl, "image/png" or "png" => CodecId.Png,
            "image/tiff" => CodecId.Tiff, "image/bmp" => CodecId.Bmp, "image/webp" => CodecId.Webp, _ => CodecId.None,
        };
        if (id == CodecId.None) { Log.Warn($"Unknown attached picture mimetype: {mime}, skipping."); return; }
        int type = d[0] < s_pictureTypes.Length ? d[0] : 0;
        d = d[1..];
        if (DecodeString(ref d, enc) is not { } descr || d.IsEmpty) return;
        extra.Pictures.Add(new(id, s_pictureTypes[type], descr.TrimEnd(' '), d.ToArray()));
    }

    /// <summary>read_geobtag.</summary>
    private static void ObjectTag(ReadOnlySpan<byte> d, Extra extra)
    {
        if (d.IsEmpty) return;
        int enc = d[0];
        d = d[1..];
        if (DecodeString(ref d, 0) is null || d.IsEmpty || DecodeString(ref d, enc) is null || d.IsEmpty || DecodeString(ref d, enc) is not { } descr || d.IsEmpty) return;
        extra.Objects!.Add((descr, d.ToArray()));
    }

    private static void ChapterTag(ReadOnlySpan<byte> d, int version, Extra extra)
    {
        if (DecodeString(ref d, 0) is not { } id || d.Length < 16) return;
        uint start = BinaryPrimitives.ReadUInt32BigEndian(d), end = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
        d = d[16..];
        var meta = new Dictionary<string, string>();
        while (d.Length > 10)
        {
            string tag = Encoding.Latin1.GetString(d[..4]);
            uint size = version == 4 ? (uint)SyncSafe(d[4..]) : BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
            d = d[10..];
            if (size > d.Length) break;
            if (tag[0] == 'T') TextFrame(d[..(int)size], meta, tag);
            d = d[(int)size..];
        }
        Convert(meta);
        extra.Chapters.Add(new(id, start, end, meta));
    }

    private static void MergeDate(Dictionary<string, string> m)
    {
        string? Take(string a, string b)
        {
            foreach (var k in (string[])[a, b])
                if (m.TryGetValue(k, out var v) && v.Length == 4 && v.All(char.IsAsciiDigit))
                {
                    Meta.Remove(m, a);
                    Meta.Remove(m, b);
                    return v;
                }
            return null;
        }
        if (Take("TYER", "TYE") is not { } date) return;
        if (Take("TDAT", "TDA") is { } md)
        {
            date += $"-{md[2..]}-{md[..2]}";
            if (Take("TIME", "TIM") is { } t) date += $" {t[..2]}:{t[2..]}";
        }
        Meta.Set(m, "date", date);
    }

    /// <summary>ff_id3v1_read: reads the 128 byte trailer; the position is restored.</summary>
    public static void ReadV1(IOReader io, Dictionary<string, string> metadata)
    {
        if (!io.CanSeek || io.Length <= V1TagSize) return;
        long pos = io.Position;
        io.Seek(io.Length - V1TagSize);
        Span<byte> b = stackalloc byte[V1TagSize];
        if (io.ReadExact(b) == V1TagSize && b.StartsWith("TAG"u8))
        {
            Set("title", b.Slice(3, 30));
            Set("artist", b.Slice(33, 30));
            Set("album", b.Slice(63, 30));
            Set("date", b.Slice(93, 4));
            Set("comment", b.Slice(97, 30));
            if (b[125] == 0 && b[126] != 0) Meta.Set(metadata, "track", b[126].ToString());
            if (b[127] < s_genres.Length) Meta.Set(metadata, "genre", s_genres[b[127]]);
        }
        io.Seek(pos);

        void Set(string key, ReadOnlySpan<byte> s)
        {
            int n = s.IndexOf((byte)0);
            var v = Encoding.Latin1.GetString(n < 0 ? s : s[..n]).TrimEnd(' ');
            if (v.Length > 0) Meta.Set(metadata, key, v);
        }
    }

    /// <summary>ape_parse_footer: size of the APE items and footer that end at end, or 0.</summary>
    private static long ApeFooter(IOReader io, long end, out int fields, out uint flags)
    {
        (fields, flags) = (0, 0);
        if (end < 32) return 0;
        io.Seek(end - 32);
        Span<byte> b = stackalloc byte[32];
        if (io.ReadExact(b) != 32 || !b.StartsWith("APETAGEX"u8)) return 0;
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(b[8..]), size = BinaryPrimitives.ReadUInt32LittleEndian(b[12..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        flags = BinaryPrimitives.ReadUInt32LittleEndian(b[20..]);
        if (version > 2000 || size - 32 > 1024 * 1024 * 16 || size > end - 32 || count > 65536 || (flags & 1 << 29) != 0) return 0;
        fields = (int)count;
        return size;
    }

    /// <summary>ff_ape_tag_size; moves the position.</summary>
    public static long ApeTagSize(IOReader io, long end)
    {
        long size = ApeFooter(io, end, out _, out uint flags);
        return size > 0 && (flags & 1u << 31) != 0 ? size + 32 : size;
    }

    /// <summary>ff_ape_parse_tag; returns the start of the tag, or 0. Binary items become streams if newStream is given. Moves the position.</summary>
    public static long ReadApe(IOReader io, Dictionary<string, string> metadata, Func<MediaStream>? newStream = null)
    {
        long file = io.Length, size = ApeFooter(io, file, out int fields, out uint flags);
        if (size <= 0) return 0;
        io.Seek(file - size);
        for (int i = 0; i < fields && io.Position < file; i++)
        {
            long len = io.ReadU32LE();
            uint itemFlags = io.ReadU32LE();
            var key = new StringBuilder();
            byte c;
            while ((c = io.ReadByte()) is >= 0x20 and <= 0x7e && key.Length < 1023) key.Append((char)c);
            if (c != 0 || len > file - io.Position) break;
            if ((itemFlags & 2) != 0 && newStream is not null) ApeBinary(io.Position, io.ReadBytes((int)len), key.ToString(), newStream());
            else if ((itemFlags & 2) != 0) io.Skip(len);
            else
            {
                var v = io.ReadBytes((int)len);
                Meta.Set(metadata, key.ToString(), Encoding.UTF8.GetString(v).TrimEnd('\0'));
            }
        }
        return file - size - ((flags & 1u << 31) != 0 ? 32 : 0);
    }

    /// <summary>A binary APE item: file name, NUL, data.</summary>
    private static void ApeBinary(long position, byte[] d, string key, MediaStream st)
    {
        int n = Array.IndexOf(d, (byte)0);
        if (n < 0 || n + 1 >= d.Length) { Log.Warn($"Skipping binary tag '{key}'."); return; }
        string name = Encoding.UTF8.GetString(d, 0, n);
        Meta.Set(st.Metadata, key, name);
        var data = d.AsSpan(n + 1);
        var id = Path.GetExtension(name).ToLowerInvariant() switch // ff_guess_image2_codec, usual cover formats
        {
            ".jpg" or ".jpeg" or ".jps" or ".mpo" => CodecId.Mjpeg, ".png" or ".pns" or ".mng" => CodecId.Png, ".bmp" => CodecId.Bmp,
            ".gif" => CodecId.Gif, ".webp" => CodecId.Webp, ".tif" or ".tiff" => CodecId.Tiff, _ => CodecId.None,
        };
        if (id == CodecId.None)
        {
            (st.Par.CodecType, st.Par.ExtraData) = (MediaType.Attachment, data.ToArray());
            return;
        }
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, id);
        st.Disposition |= Disposition.AttachedPic;
        var pkt = new Packet { StreamIndex = st.Index, Flags = PacketFlags.Key };
        pkt.CopyFrom(data);
        pkt.Position = position + n + 1;
        st.AttachedPic = pkt;
    }

    /// <summary>ff_itunes_parse_smpb.</summary>
    public static bool ParseSmpb(string value, out long priming, out long remainder, out long samples)
    {
        (priming, remainder, samples) = (0, 0, 0);
        var f = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        const System.Globalization.NumberStyles Hex = System.Globalization.NumberStyles.AllowHexSpecifier;
        const long Max = 1L << 40;
        if (f.Length < 4 || !ulong.TryParse(f[0], Hex, null, out _) || !ulong.TryParse(f[1], Hex, null, out ulong p) ||
            !ulong.TryParse(f[2], Hex, null, out ulong r) || !ulong.TryParse(f[3], Hex, null, out ulong s) || p > Max || r > Max || s > Max) return false;
        (priming, remainder, samples) = ((long)p, (long)r, (long)s);
        return true;
    }
}
