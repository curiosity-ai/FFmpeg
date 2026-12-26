// Port of ff_codec_get_id/ff_codec_get_tag (libavformat/utils.c), ff_wav_codec_get_id and the INFO tables of riff*.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Riff;

public static partial class RiffTags
{
    private static uint Upper(uint t)
    {
        uint r = 0;
        for (int i = 0; i < 32; i += 8)
        {
            uint c = t >> i & 255;
            r |= (c is >= 'a' and <= 'z' ? c - 32 : c) << i;
        }
        return r;
    }

    /// <summary>ff_codec_get_id: exact match first, then case-insensitive. Usable with any CodecTag table.</summary>
    public static CodecId GetId(ReadOnlySpan<CodecTag> table, uint tag)
    {
        foreach (var t in table) if (t.Tag == tag) return t.Id;
        tag = Upper(tag);
        foreach (var t in table) if (Upper(t.Tag) == tag) return t.Id;
        return CodecId.None;
    }

    /// <summary>ff_codec_get_tag; 0 when the codec is not in the table.</summary>
    public static uint GetTag(ReadOnlySpan<CodecTag> table, CodecId id)
    {
        foreach (var t in table) if (t.Id == id) return t.Tag;
        return 0;
    }

    /// <summary>ff_wav_codec_get_id.</summary>
    public static CodecId GetWavId(uint tag, int bps)
    {
        var id = GetId(Audio, tag);
        if (id == CodecId.Pcm_s16le) return AudioUtil.PcmCodecId(bps, false, false, ~1);
        if (id == CodecId.Pcm_f32le) return AudioUtil.PcmCodecId(bps, true, false, 0);
        if (id == CodecId.Adpcm_ima_wav && bps == 8) return CodecId.Adpcm_zork;
        return id;
    }

    /// <summary>ff_codec_guid_get_id.</summary>
    public static CodecId GetId(ReadOnlySpan<byte> guid)
    {
        foreach (var (id, g) in AudioGuids) if (guid.SequenceEqual(g)) return id;
        return CodecId.None;
    }

    /// <summary>
    /// The codec_tag a muxer with this tag table uses for the stream (ffmpeg stream copy rules + init_muxer/validate_codec_tag in
    /// mux.c): keeps a valid input tag, replaces a foreign one, 0 when the container has no tag for the codec.
    /// </summary>
    public static uint ResolveMuxTag(ReadOnlySpan<CodecTag> table, CodecParameters par)
    {
        uint own = GetTag(table, par.CodecId);
        if (par.CodecTag == 0) return own;
        var id = GetId(table, par.CodecTag); // the first codec with this tag, e.g. AAC for mp4a even if the codec is MP3
        if (id == par.CodecId) return par.CodecTag;
        foreach (var e in table) if (e.Id == par.CodecId) return own; // may be 0, as for raw video in the RIFF table
        return id == CodecId.None ? par.CodecTag : own;
    }

    /// <summary>av_codec_get_id: the first table that knows the tag decides.</summary>
    public static CodecId GetId(ReadOnlySpan<CodecTag[]> tables, uint tag)
    {
        foreach (var t in tables) if (GetId(t, tag) is not CodecId.None and var id) return id;
        return CodecId.None;
    }

    /// <summary>av_codec_get_tag2.</summary>
    public static uint? FindTag(ReadOnlySpan<CodecTag[]> tables, CodecId id)
    {
        foreach (var t in tables) foreach (var e in t) if (e.Id == id) return e.Tag;
        return null;
    }

    /// <summary>validate_codec_tag of libavformat/mux.c.</summary>
    public static bool IsValid(ReadOnlySpan<CodecTag[]> tables, CodecParameters par, bool strict)
    {
        uint tag = Upper(par.CodecTag);
        bool other = false, known = false;
        foreach (var t in tables)
            foreach (var e in t)
            {
                if (Upper(e.Tag) == tag)
                {
                    if (e.Id == par.CodecId) return true;
                    other = true;
                }
                known |= e.Id == par.CodecId;
            }
        return !other && !(known && strict);
    }

    /// <summary>The same for a muxer with several tables, where a tag can mean different codecs: the first table decides, as in the stream copy of ffmpeg.</summary>
    public static uint ResolveMuxTag(ReadOnlySpan<CodecTag[]> tables, CodecParameters par)
    {
        if (par.CodecTag != 0 && GetId(tables, par.CodecTag) == par.CodecId) return par.CodecTag;
        foreach (var t in tables) foreach (var e in t) if (e.Id == par.CodecId) return e.Tag;
        return par.CodecTag;
    }

    /// <summary>ff_riff_info_conv.</summary>
    public static readonly (string Native, string Generic)[] InfoConv =
    [
        ("IART", "artist"), ("ICMT", "comment"), ("ICOP", "copyright"), ("ICRD", "date"), ("IGNR", "genre"), ("ILNG", "language"), ("INAM", "title"),
        ("IPRD", "album"), ("IPRT", "track"), ("ITRK", "track"), ("ISFT", "encoder"), ("ISMP", "timecode"), ("ITCH", "encoded_by"),
    ];

    internal static readonly string[] InfoTags =
    [
        "IARL", "IART", "IAS1", "IAS2", "IAS3", "IAS4", "IAS5", "IAS6", "IAS7", "IAS8", "IAS9", "ICMS", "ICMT", "ICOP", "ICRD", "ICRP", "IDIM", "IDPI",
        "IENG", "IGNR", "IKEY", "ILGT", "ILNG", "IMED", "INAM", "IPLT", "IPRD", "IPRT", "ITRK", "ISBJ", "ISFT", "ISHP", "ISMP", "ISRC", "ISRF", "ITCH",
    ];

    /// <summary>ff_metadata_conv: renames native keys to generic ones (demuxing).</summary>
    public static void ToGeneric(Dictionary<string, string> meta, ReadOnlySpan<(string Native, string Generic)> conv)
    {
        KeyValuePair<string, string>[] old = [.. meta];
        meta.Clear();
        foreach (var (k, v) in old)
        {
            string key = k;
            foreach (var (n, g) in conv) if (n.Equals(k, StringComparison.OrdinalIgnoreCase)) { key = g; break; }
            meta.TryAdd(key, v);
        }
    }

    /// <summary>ff_metadata_conv in the muxing direction.</summary>
    public static Dictionary<string, string> ToNative(Dictionary<string, string> meta, ReadOnlySpan<(string Native, string Generic)> conv)
    {
        var d = new Dictionary<string, string>();
        foreach (var (k, v) in meta)
        {
            string key = k;
            foreach (var (n, g) in conv) if (g.Equals(k, StringComparison.OrdinalIgnoreCase)) { key = n; break; }
            d.TryAdd(key, v);
        }
        return d;
    }
}
