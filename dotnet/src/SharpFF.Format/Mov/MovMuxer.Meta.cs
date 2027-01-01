// Port of the metadata boxes of libavformat/movenc.c and of ff_mov_pack_lang in libavformat/isom.c (LGPL-2.1-or-later).
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    private const int Undefined = 0x55c4;

    /// <summary>ff_mov_pack_lang: -1 for codes that cannot be stored.</summary>
    private static int PackLanguage(string s)
    {
        if (s.Length is not (2 or 3) || !s.All(char.IsAsciiLetterLower)) return -1;
        s = Languages.ToTerminology(s) ?? s switch
        {
            "jaw" => "jav",
            "scc" => "srp",
            "scr" => "hrv",
            "mol" => "ron",
            "cnr" or "zgh" => s,
            _ when s.Length == 3 && string.CompareOrdinal(s, "qaa") >= 0 && string.CompareOrdinal(s, "qtz") <= 0 => s,
            _ => "",
        };
        return s.Length == 0 ? -1 : (s[0] - 0x60) << 10 | (s[1] - 0x60) << 5 | (s[2] - 0x60);
    }

    internal static int Atoi(string s)
    {
        s = s.TrimStart(' ', '\t', '\n', '\v', '\f', '\r');
        int n = s.Length > 0 && s[0] is '+' or '-' ? 1 : 0, start = n;
        while (n < s.Length && char.IsAsciiDigit(s[n])) n++;
        if (n == start) return 0;
        return long.TryParse(s.AsSpan(0, n), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) ? (int)v : s[0] == '-' ? 0 : -1;
    }

    /// <summary>get_metadata_lang: the value, and the language of an equal "tag-xxx" entry.</summary>
    private static string? Localized(Dictionary<string, string> m, string tag, out int lang)
    {
        lang = Undefined;
        if (Meta.Get(m, tag) is not { } value) return null;
        foreach (var (k, v) in m)
            if (k.Length == tag.Length + 4 && k.StartsWith(tag + "-", StringComparison.OrdinalIgnoreCase) && v == value && PackLanguage(k[^3..]) is >= 0 and var l)
            {
                lang = l;
                break;
            }
        return value;
    }

    private static void Write3gpString(IOWriter pb, Dictionary<string, string> m, string tag, string key)
    {
        if (Localized(m, key, out int lang) is not { Length: > 0 } value || Utf8Text.HasRawBytes(value)) return;
        long pos = Begin(pb, tag);
        pb.WriteU32BE(0);
        if (tag == "yrrc") pb.WriteU16BE((ushort)Atoi(value));
        else
        {
            pb.WriteU16BE((ushort)lang);
            pb.WriteUtf8(value);
            pb.WriteByte(0);
            if (tag == "albm" && Meta.Get(m, "track") is { } t)
            {
                int slash = t.IndexOf('/');
                if (int.TryParse(slash < 0 ? t : t[..slash], NumberStyles.AllowLeadingWhite | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) && n is >= 0 and <= 255)
                    pb.WriteByte((byte)n);
            }
        }
        End(pb, pos);
    }

    private static void WriteData(IOWriter pb, ReadOnlySpan<byte> data, uint type = 1)
    {
        pb.WriteU32BE((uint)data.Length + 16);
        pb.WriteTag("data");
        pb.WriteU32BE(type);
        pb.WriteU32BE(0);
        pb.Write(data);
    }

    /// <summary>mov_write_string_metadata. False when the tag does not exist.</summary>
    private bool WriteString(IOWriter pb, string name, string key, bool qt = false)
    {
        if (Localized(Metadata, key, out int lang) is not { } value) return false;
        var b = Utf8Text.Encode(value);
        if (b.Length == 0) return false;
        if (qt && b.Length > ushort.MaxValue)
        {
            Log.Warn($"Metadata '{key}' is too long for a QuickTime string, skipped");
            return false;
        }
        long pos = Begin(pb, name);
        if (qt)
        {
            pb.WriteU16BE((ushort)b.Length);
            pb.WriteU16BE((ushort)lang);
            pb.Write(b);
        }
        else WriteData(pb, b);
        End(pb, pos);
        return true;
    }

    private void WriteInteger(IOWriter pb, string name, string key, int size)
    {
        if (Meta.Get(Metadata, key) is not { } v) return;
        byte n = (byte)Atoi(v);
        pb.WriteU32BE((uint)(24 + size));
        pb.WriteTag(name);
        WriteData(pb, size == 4 ? [0, 0, 0, n] : [n], 0x15);
    }

    private void WriteNumberOf(IOWriter pb, string name, string key)
    {
        if (Meta.Get(Metadata, key) is not { } v || Atoi(v) is not (not 0 and var n)) return;
        int slash = v.IndexOf('/'), total = slash >= 0 ? Atoi(v[(slash + 1)..]) : 0;
        pb.WriteU32BE(32);
        pb.WriteTag(name);
        WriteData(pb, [0, 0, (byte)(n >> 8), (byte)n, (byte)(total >> 8), (byte)total, 0, 0], 0);
    }

    [GeneratedRegex(@"^\s*([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)\s*([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)(?:\s*([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?))?", RegexOptions.CultureInvariant)]
    private static partial Regex Location();

    private void WriteLoci(IOWriter pb)
    {
        if (Localized(Metadata, "location", out int lang) is not { } value) return;
        var m = Location().Match(value);
        if (!m.Success)
        {
            Log.Warn("malformed location metadata");
            return;
        }
        string place = m.Length < value.Length && value[m.Length] == '/' ? value[(m.Length + 1)..] : "";
        if (Utf8Text.HasRawBytes(place)) place = "";
        long pos = Begin(pb, "loci");
        pb.WriteU32BE(0);
        pb.WriteU16BE((ushort)lang);
        pb.WriteUtf8(place);
        pb.WriteU16BE(0);
        pb.WriteU32BE(Fix(2));
        pb.WriteU32BE(Fix(1));
        pb.WriteU32BE(Fix(3));
        pb.Write("earth\0"u8);
        pb.WriteByte(0);
        End(pb, pos);

        uint Fix(int g) => !m.Groups[g].Success ? 0
            : (uint)(int)Math.Round(Math.Clamp(65536 * double.Parse(m.Groups[g].ValueSpan, CultureInfo.InvariantCulture), int.MinValue, int.MaxValue), MidpointRounding.ToEven);
    }

    /// <summary>mov_write_ilst_tag.</summary>
    private void WriteIlst(IOWriter pb)
    {
        long pos = Begin(pb, "ilst");
        foreach (var (name, key) in (ReadOnlySpan<(string, string)>)[("\u00a9nam", "title"), ("\u00a9ART", "artist"), ("aART", "album_artist"), ("\u00a9wrt", "composer"), ("\u00a9alb", "album"), ("\u00a9day", "date")])
            WriteString(pb, name, key);
        if (!WriteString(pb, "\u00a9too", "encoding_tool") && !BitExact)
        {
            pb.WriteU32BE(28);
            pb.WriteTag("\u00a9too");
            WriteData(pb, "Lavf"u8);
        }
        foreach (var (name, key) in (ReadOnlySpan<(string, string)>)[("\u00a9cmt", "comment"), ("\u00a9gen", "genre"), ("cprt", "copyright"), ("\u00a9grp", "grouping"), ("\u00a9lyr", "lyrics"),
            ("desc", "description"), ("ldes", "synopsis"), ("tvsh", "show"), ("tven", "episode_id"), ("tvnn", "network"), ("keyw", "keywords")]) WriteString(pb, name, key);
        foreach (var (name, key, size) in (ReadOnlySpan<(string, string, int)>)[("tves", "episode_sort", 4), ("tvsn", "season_number", 4), ("stik", "media_type", 1), ("hdvd", "hd_video", 1),
            ("pgap", "gapless_playback", 1), ("cpil", "compilation", 1)]) WriteInteger(pb, name, key, size);

        long covr = 0;
        foreach (var t in _streamTracks)
        {
            if (t.Cover is not { Size: > 0 } cover) continue;
            if (covr == 0) covr = Begin(pb, "covr");
            WriteData(pb, cover.Data, t.Tag);
        }
        if (covr != 0) End(pb, covr);

        WriteNumberOf(pb, "trkn", "track");
        WriteNumberOf(pb, "disk", "disc");
        if (Meta.Get(Metadata, "tmpo") is { } bpm && Atoi(bpm) is not 0 and var tempo)
        {
            pb.WriteU32BE(26);
            pb.WriteTag("tmpo");
            WriteData(pb, [(byte)(tempo >> 8), (byte)tempo], 0x15);
        }
        if (Meta.Get(Metadata, "disc_subtitle") is { Length: > 0 } sub)
        {
            long p = Begin(pb, "----");
            pb.WriteU32BE(12 + 16);
            pb.Write("mean\0\0\0\0com.apple.iTunes"u8);
            pb.WriteU32BE(12 + 12);
            pb.Write("name\0\0\0\0DISCSUBTITLE"u8);
            WriteData(pb, Utf8Text.Encode(sub));
            End(pb, p);
        }
        End(pb, pos);
    }

    private static void WriteMetaHandler(IOWriter pb, string type, string vendor)
    {
        pb.WriteU32BE(33);
        pb.WriteTag("hdlr");
        pb.WriteU64BE(0);
        pb.WriteTag(type);
        pb.WriteTag(vendor);
        Fill(pb, 9);
    }

    /// <summary>mov_write_mdta_data_tag: some keys are numbers.</summary>
    private static void WriteMdtaData(IOWriter pb, string key, string value)
    {
        var (type, size) = key switch
        {
            "com.apple.quicktime.full-frame-rate-playback-intent" or "com.apple.quicktime.live-photo.auto" or "com.apple.quicktime.location.role" => (22, 1),
            "com.apple.quicktime.live-photo.vitality-score" or "com.apple.quicktime.rating.user" => (23, 4),
            "com.apple.quicktime.live-photo.vitality-scoring-version" => (21, 8),
            _ => (0, 0),
        };
        long v = 0;
        bool ok = false;
        if (type == 23 && float.TryParse(value, NumberStyles.Float & ~NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out float f) && float.IsFinite(f))
            (v, ok) = (BitConverter.SingleToUInt32Bits(f), true);
        else if (type is 21 or 22 && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v) && v.ToString(CultureInfo.InvariantCulture) == value)
            ok = type == 21 || v is >= 0 and <= 255;
        if (!ok)
        {
            WriteData(pb, Utf8Text.Encode(value));
            return;
        }
        Span<byte> b = stackalloc byte[size];
        for (int i = 0; i < size; i++) b[i] = (byte)(v >> (8 * (size - 1 - i)));
        WriteData(pb, b, (uint)type);
    }

    private void WriteMeta(IOWriter pb)
    {
        long pos = Begin(pb, "meta");
        pb.WriteU32BE(0);
        if (Has(MovFlags.UseMdta))
        {
            WriteMetaHandler(pb, "mdta", "\0\0\0\0");
            long p = Begin(pb, "keys");
            pb.WriteU32BE(0);
            pb.WriteU32BE((uint)Metadata.Count);
            foreach (var k in Metadata.Keys)
            {
                pb.WriteU32BE((uint)Utf8Text.Encode(k).Length + 8);
                pb.WriteTag("mdta");
                pb.WriteUtf8(k);
            }
            End(pb, p);
            p = Begin(pb, "ilst");
            uint count = 1;
            foreach (var (k, v) in Metadata)
            {
                long e = pb.Position;
                pb.WriteU32BE(0);
                pb.WriteU32BE(count++);
                WriteMdtaData(pb, k, v);
                End(pb, e);
            }
            End(pb, p);
        }
        else
        {
            WriteMetaHandler(pb, "mdir", "appl");
            WriteIlst(pb);
        }
        End(pb, pos);
    }

    private void WriteChpl(IOWriter pb)
    {
        long pos = Begin(pb, "chpl");
        int n = Math.Min(Chapters.Count, 255);
        pb.WriteU32BE(0x01000000);
        pb.WriteU32BE(0);
        pb.WriteByte((byte)n);
        foreach (var c in Chapters.Take(n))
        {
            pb.WriteU64BE((ulong)MathUtil.RescaleQ(c.Start, c.TimeBase, new(1, 10000000)));
            var b = Utf8Text.Encode(Meta.Get(c.Metadata, "title") ?? "");
            int len = Math.Min(b.Length, 255);
            while (len > 0 && len < b.Length && (b[len] & 0xC0) == 0x80) len--;
            pb.WriteByte((byte)len);
            pb.Write(b.AsSpan(0, len));
        }
        End(pb, pos);
    }

    /// <summary>mov_write_udta_tag.</summary>
    private void WriteMovieUdta(IOWriter pb)
    {
        using var buf = new DynBuffer();
        var io = buf.IO;
        if (_mode is Mode.Tgp or Mode.Tg2)
        {
            foreach (var (tag, key) in (ReadOnlySpan<(string, string)>)[("perf", "artist"), ("titl", "title"), ("auth", "author"), ("gnre", "genre"), ("dscp", "comment"), ("albm", "album"), ("cprt", "copyright"), ("yrrc", "date")])
                Write3gpString(io, Metadata, tag, key);
            WriteLoci(io);
        }
        else if (_mode == Mode.Mov && !Has(MovFlags.UseMdta))
        {
            foreach (var (tag, key) in (ReadOnlySpan<(string, string)>)[("ART", "artist"), ("nam", "title"), ("aut", "author"), ("alb", "album"), ("com", "composer"), ("day", "date"), ("swr", "encoder"),
                ("des", "comment"), ("cmt", "comment"), ("gen", "genre"), ("cpy", "copyright"), ("mak", "make"), ("mod", "model"), ("xyz", "location"), ("key", "keywords")])
                WriteString(io, "\u00a9" + tag, key, true);
            if (Meta.Get(Metadata, "xmp") is { Length: > 0 } xmp)
            {
                long p = Begin(io, "XMP_");
                io.WriteUtf8(xmp);
                End(io, p);
            }
        }
        else
        {
            WriteMeta(io);
            WriteLoci(io);
        }
        if (Chapters.Count != 0 && !Has(MovFlags.DisableChpl)) WriteChpl(io);
        WriteUdta(pb, buf);
    }

    /// <summary>mov_write_uuidusmt_tag.</summary>
    private void WriteUuidUsmt(IOWriter pb)
    {
        if (Meta.Get(Metadata, "title") is not { } title) return;
        long pos = Begin(pb, "uuid");
        pb.WriteTag("USMT");
        foreach (uint v in (ReadOnlySpan<uint>)[0x21d24fce, 0xbb88695c, 0xfac9c740]) pb.WriteU32BE(v);
        long mtdt = Begin(pb, "MTDT");
        pb.WriteU16BE(4);
        pb.WriteU16BE(0x0C);
        pb.WriteU32BE(0x0B);
        pb.WriteU16BE(Undefined);
        pb.WriteU16BE(0);
        pb.WriteU16BE(0x021C);
        if (!BitExact) Entry("Lavf", "eng", 4);
        Entry(title, "eng", 1);
        Entry("2006/04/01 11:11:11", "und", 3);
        End(pb, mtdt);
        End(pb, pos);

        void Entry(string s, string lang, uint type)
        {
            var runes = s.EnumerateRunes().ToArray();
            pb.WriteU16BE((ushort)((runes.Length + 1) * 2 + 10));
            pb.WriteU32BE(type);
            pb.WriteU16BE((ushort)PackLanguage(lang));
            pb.WriteU16BE(1);
            foreach (var r in runes) pb.WriteU16BE((ushort)r.Value);
            pb.WriteU16BE(0);
        }
    }
}
