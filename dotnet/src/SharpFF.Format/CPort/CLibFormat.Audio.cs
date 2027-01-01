// Helpers of translated audio formats: raw audio, ID3 and APE tags (LGPL-2.1-or-later).
#pragma warning disable CS8618
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.CPort;
using SharpFF.Util;

namespace SharpFF.Format.CPort;

internal sealed class ID3v2ExtraMeta { internal Id3.Extra X; }

internal abstract partial class CLibFormat
{
    public static int ff_raw_audio_read_header(AVFormatContext s)
    {
        var st = avformat_new_stream(s, null);
        (st.codecpar.codec_type, st.codecpar.codec_id, st.start_time) = (1, s.Demuxer.Input.raw_codec_id, 0);
        ((FFStream)st).need_parsing = (int)ParseMode.FullRaw;
        return 0;
    }

    /// <summary>The next packet of the demuxer itself; the generic layer has nothing to add for its callers.</summary>
    public static int av_read_frame(AVFormatContext s, AVPacket p) => s.Demuxer.Input.read_packet(s, p);
    public static int av_dict_count(AVDictionary? d) => d?.Items.Count ?? 0;

    // ---- tags ----
    private static void Tags(AVFormatContext s, Action<Dictionary<string, string>> read)
    {
        var d = new Dictionary<string, string>(s.Demuxer.Metadata, s.Demuxer.Metadata.Comparer);
        if (s.metadata is not null) StoreMetadata(s.metadata, d);
        read(d);
        s.metadata = LoadMetadata(d);
        s.metadata.Version = d.Count + 1;
    }

    /// <summary>A stream that the port's tag readers fill.</summary>
    private static MediaStream TagStream(AVFormatContext s, List<AVStream> made)
    {
        var st = avformat_new_stream(s, null);
        made.Add(st);
        return st.M;
    }

    private static void Loaded(List<AVStream> made)
    {
        foreach (var st in made)
        {
            st.codecpar.Load(st.M.Par);
            st.disposition = (int)st.M.Disposition;
        }
    }

    public static void ff_id3v1_read(AVFormatContext s) => Tags(s, d => Id3.ReadV1(s.pb.R, d));

    public static long ff_ape_parse_tag(AVFormatContext s)
    {
        long start = 0;
        var made = new List<AVStream>();
        Tags(s, d => start = Id3.ReadApe(s.pb.R, d, () => TagStream(s, made)));
        Loaded(made);
        return start;
    }

    public static void ff_id3v2_read(AVFormatContext s, string magic, ref ID3v2ExtraMeta extra, uint size)
    {
        Id3.Extra? x = null;
        Tags(s, d => x = Id3.ReadV2(s.pb.R, d, (s.flags & 0x400000) != 0));
        extra = new() { X = x! };
    }

    private static void Apply(AVFormatContext s, Id3.Extra x)
    {
        var made = new List<AVStream>();
        Id3.Apply(x, s.Demuxer, () => TagStream(s, made));
        Loaded(made);
    }

    public static int ff_id3v2_parse_apic(AVFormatContext s, ID3v2ExtraMeta e)
    {
        var x = new Id3.Extra();
        x.Pictures.AddRange(e.X.Pictures);
        Apply(s, x);
        return 0;
    }

    public static int ff_id3v2_parse_chapters(AVFormatContext s, ID3v2ExtraMeta e)
    {
        var x = new Id3.Extra();
        x.Chapters.AddRange(e.X.Chapters);
        Apply(s, x);
        return 0;
    }

    public static int ff_id3v2_parse_priv(AVFormatContext s, ID3v2ExtraMeta e)
    {
        Tags(s, d => Id3.AddPrivate(e.X, d));
        return 0;
    }

    public static void ff_id3v2_free_extra_meta(ref ID3v2ExtraMeta e) => e = null!;

    public static int ff_id3v2_write_simple(AVFormatContext s, int version, string magic)
    {
        Id3Writer.WriteSimple(s.Muxer, version, magic);
        return 0;
    }

    // ---- checksums that are only reported ----
    public static void ffio_init_checksum(AVIOContext s, Func<ulong, PU8, uint, ulong>? f, ulong v) { }
    public static ulong ffio_get_checksum(AVIOContext s) => 0;

    /// <summary>ff_spdif_bswap_buf16</summary>
    public static void ff_spdif_bswap_buf16(PU16 d, PU16 s, int n)
    {
        for (int i = 0; i < n; i++) d[i] = BinaryPrimitives.ReverseEndianness(s[i]);
    }
}
