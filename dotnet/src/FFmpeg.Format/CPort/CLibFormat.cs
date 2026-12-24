// Port of the parts of libavformat/{aviobuf,utils,demux,demux_utils,seek,options}.c and libavutil/dict.c that translated demuxers and muxers call (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using System.Text;
using FFmpeg.Codec;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Pcm;
using FFmpeg.Format.Riff;
using FFmpeg.Util;

namespace FFmpeg.Format.CPort;

/// <summary>Base class of translated demuxers and muxers.</summary>
public abstract partial class CLibFormat : CLib
{
    private const int Eof = -541478725, Invalid = -1094995529, EInval = -22, EIO = -5;

    public static FFFormatContext ffformatcontext(AVFormatContext s) => (FFFormatContext)s;
    public static FFStream ffstream(AVStream s) => (FFStream)s;
    public static FFIOContext ffiocontext(AVIOContext s) => (FFIOContext)s;

    // ---- aviobuf.c, reading ----
    public static byte avio_r8(AVIOContext s) => s.R.ReadByte();
    public static uint avio_rl16(AVIOContext s) => s.R.ReadU16LE();
    public static uint avio_rb16(AVIOContext s) => s.R.ReadU16BE();
    public static uint avio_rl24(AVIOContext s) => s.R.ReadU24LE();
    public static uint avio_rb24(AVIOContext s) => s.R.ReadU24BE();
    public static uint avio_rl32(AVIOContext s) => s.R.ReadU32LE();
    public static uint avio_rb32(AVIOContext s) => s.R.ReadU32BE();
    public static ulong avio_rl64(AVIOContext s) => s.R.ReadU64LE();
    public static ulong avio_rb64(AVIOContext s) => s.R.ReadU64BE();
    public static int avio_feof(AVIOContext s) => s.R.Eof ? 1 : 0;
    public static long avio_tell(AVIOContext s) => s.R?.Position ?? s.W.Position;
    public static long avio_size(AVIOContext s) => s.R.Length is >= 0 and var n ? n : -38;

    public static int avio_read(AVIOContext s, PU8 buf, int size)
    {
        if (size <= 0) return size < 0 ? EInval : avio_feof(s) != 0 ? Eof : 0;
        int n = s.R.ReadExact(buf.A.AsSpan(buf.O, size));
        return n == 0 ? Eof : n;
    }

    public static int avio_read_partial(AVIOContext s, PU8 buf, int size) => avio_read(s, buf, size);

    public static int ffio_read_size(AVIOContext s, PU8 buf, int size)
    {
        int ret = avio_read(s, buf, size);
        return ret == size || ret < 0 && ret != Eof ? ret : Invalid;
    }

    public static long avio_seek(AVIOContext s, long offset, int whence)
    {
        whence &= ~0x20000; // AVSEEK_FORCE
        long pos = avio_tell(s);
        if (whence == 0x10000) return avio_size(s);
        if (whence == 1)
        {
            if (offset == 0) return pos;
            offset = unchecked(pos + offset);
        }
        else if (whence == 2) offset += avio_size(s);
        if (offset < 0) return EInval;
        if (s.W is not null) { s.W.Seek(offset); return offset; }
        if (!s.R.CanSeek && offset < pos) return -29;
        return s.R.Seek(offset);
    }
    public static long avio_skip(AVIOContext s, long offset) => avio_seek(s, offset, 1);
    public static int ffio_ensure_seekback(AVIOContext s, long size) => 0;

    public static int avio_get_str(AVIOContext s, int maxlen, PU8 buf, int buflen)
    {
        int i;
        if (buflen <= 0) return EInval;
        buflen = Math.Min(buflen - 1, maxlen);
        for (i = 0; i < buflen; i++)
            if ((buf[i] = avio_r8(s)) == 0) return i + 1;
        buf[i] = 0;
        for (; i < maxlen; i++)
            if (avio_r8(s) == 0) return i + 1;
        return maxlen;
    }
    public static int avio_get_str(AVIOContext s, int maxlen, PS8 buf, int buflen) => avio_get_str(s, maxlen, buf.U8(), buflen);

    public static int ff_get_line(AVIOContext s, PS8 buf, int maxlen)
    {
        int i = 0;
        byte c;
        do
        {
            c = avio_r8(s);
            if (c != 0 && i < maxlen - 1) buf[i++] = (sbyte)c;
        }
        while (c != '\n' && c != '\r' && c != 0);
        if (c == '\r' && avio_r8(s) != '\n' && avio_feof(s) == 0) avio_skip(s, -1);
        buf[i] = 0;
        return i;
    }

    public static ulong ffio_read_varlen(AVIOContext s)
    {
        ulong v = 0;
        uint t;
        do { t = avio_r8(s); v = (v << 7) + (t & 127); } while ((t & 128) != 0);
        return v;
    }

    public static int ffio_limit(AVIOContext s, int size)
    {
        if (s.maxsize < 0 && s.maxsize != -1) return size;
        if (s.maxsize == -1) s.maxsize = s.R.Length;
        if (s.maxsize < 0) return size;
        long pos = avio_tell(s), remaining = s.maxsize - pos;
        if (remaining < size)
        {
            long n = avio_size(s);
            if (s.maxsize == 0 || s.maxsize < n) s.maxsize = n - (n == 0 ? 1 : 0);
            if (pos > s.maxsize && s.maxsize >= 0) s.maxsize = EIO;
            if (s.maxsize >= 0) remaining = s.maxsize - pos;
        }
        if (s.maxsize >= 0 && remaining < size && size > 1) size = (int)(remaining + (remaining == 0 ? 1 : 0));
        return size;
    }

    public static void ffio_init_read_context(AVIOContext s, PU8 buf, int size) => s.R = new IOReader(new MemoryStream(buf.A, buf.O, size, false));
    public static AVIOContext avio_alloc_context(PU8 buf, int size, int write, object? a, object? b, object? c, object? d) { var s = new FFIOContext(); ffio_init_read_context(s, buf, size); return s; }
    public static AVIOContext avio_alloc_context(PU8 buf, int size, int write, object opaque, Func<object, PU8, int, int> read, object? w, Func<object, long, int, long> seek) =>
        new FFIOContext { opaque = opaque, R = new IOReader(new CallbackStream(opaque, read, seek), size) };

    /// <summary>The callbacks of avio_alloc_context as a stream.</summary>
    private sealed class CallbackStream(object opaque, Func<object, PU8, int, int> read, Func<object, long, int, long> seek) : Stream
    {
        private long _pos;
        private PU8 _tmp = PU8.New(4096);
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => seek(opaque, 0, 0x10000);
        public override long Position { get => _pos; set { if (seek(opaque, value, 0) >= 0) _pos = value; } }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> d)
        {
            int n = read(opaque, _tmp, Math.Min(d.Length, _tmp.A.Length));
            if (n <= 0) return 0;
            _tmp.A.AsSpan(_tmp.O, n).CopyTo(d);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => Length + offset };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    public static void avio_context_free(ref AVIOContext s) => s = null!;

    // ---- aviobuf.c, writing ----
    public static void avio_w8(AVIOContext s, int v) => s.W.WriteByte((byte)v);
    public static void avio_wl16(AVIOContext s, uint v) => s.W.WriteU16LE((ushort)v);
    public static void avio_wb16(AVIOContext s, uint v) => s.W.WriteU16BE((ushort)v);
    public static void avio_wl24(AVIOContext s, uint v) => s.W.WriteU24LE(v & 0xFFFFFF);
    public static void avio_wb24(AVIOContext s, uint v) => s.W.WriteU24BE(v & 0xFFFFFF);
    public static void avio_wl32(AVIOContext s, uint v) => s.W.WriteU32LE(v);
    public static void avio_wb32(AVIOContext s, uint v) => s.W.WriteU32BE(v);
    public static void avio_wl64(AVIOContext s, ulong v) => s.W.WriteU64LE(v);
    public static void avio_wb64(AVIOContext s, ulong v) => s.W.WriteU64BE(v);
    public static void avio_write(AVIOContext s, PU8 buf, int size) => s.W.Write(buf.A.AsSpan(buf.O, size));
    public static void avio_write(AVIOContext s, string v, int size)
    {
        for (int i = 0; i < size; i++) s.W.WriteByte(i < v.Length ? (byte)v[i] : (byte)0);
    }
    public static void avio_flush(AVIOContext s) => s.W.Flush();
    public static void ffio_fill(AVIOContext s, int b, long count) { while (count-- > 0) s.W.WriteByte((byte)b); }
    public static void ffio_wfourcc(AVIOContext s, PU8 v) => avio_write(s, v, 4);
    public static void ffio_wfourcc(AVIOContext s, string v) => avio_write(s, v, 4);
    public static int avio_open_dyn_buf(ref AVIOContext s) { var m = new MemoryStream(); s = new FFIOContext { Memory = m, W = new IOWriter(m) }; return 0; }
    public static int avio_get_dyn_buf(AVIOContext s, ref PU8 buf)
    {
        int n = (int)s.W.Position;
        s.W.Flush();
        var d = PU8.Alloc(n);
        s.Memory!.ToArray().CopyTo(d.A, 0);
        buf = d;
        return n;
    }
    public static void ffio_free_dyn_buf(ref AVIOContext s) => s = null!;
    public static int ff_format_shift_data(AVFormatContext s, long pos, int size) { s.pb.W.ShiftData(pos, size); return 0; }
    public static long ff_start_tag(AVIOContext s, PS8 tag) => ff_start_tag(s, Str(tag));
    public static long ff_start_tag(AVIOContext s, string tag) { avio_write(s, tag, 4); avio_wl32(s, 0xFFFFFFFF); return avio_tell(s); }

    // ---- packets ----
    public static new int av_new_packet(AVPacket p, int size) { av_packet_unref(p); return CLib.av_new_packet(p, size); }

    public static int av_append_packet(AVIOContext s, AVPacket p, int size)
    {
        if (p.size == 0) return av_get_packet(s, p, size);
        return Append(s, p, size);
    }

    private static int Append(AVIOContext s, AVPacket p, int size)
    {
        const int chunk = 50000000;
        int orig = p.size, ret;
        do
        {
            int prev = p.size, n = size;
            if (n > chunk / 10)
            {
                n = ffio_limit(s, n);
                if (s.maxsize < 0) n = Math.Min(n, chunk);
            }
            if (prev == 0 && p.data.IsNull) { if (CLib.av_new_packet(p, n) < 0) { ret = -12; break; } }
            else if ((ret = av_grow_packet(p, n)) < 0) break;
            ret = avio_read(s, p.data + prev, n);
            if (ret != n) { av_shrink_packet(p, prev + Math.Max(ret, 0)); break; }
            size -= n;
        }
        while (size > 0);
        if (size > 0) p.flags |= 2;
        if (p.size == 0) { int f = p.flags; long pos = p.pos; av_packet_unref(p); }
        return p.size > orig ? p.size - orig : ret;
    }

    public static int av_get_packet(AVIOContext s, AVPacket p, int size)
    {
        av_packet_unref(p);
        p.pos = avio_tell(s);
        return Append(s, p, size);
    }

    public static int ff_alloc_extradata(AVCodecParameters par, int size)
    {
        par.extradata = default;
        par.extradata_size = 0;
        if (size < 0 || size >= int.MaxValue - 64) return EInval;
        par.extradata = PU8.Alloc(size);
        par.extradata_size = size;
        return 0;
    }

    public static int ff_get_extradata(AVFormatContext logctx, AVCodecParameters par, AVIOContext pb, int size)
    {
        if (size > ffio_limit(pb, size) + 65536) { avio_skip(pb, size); par.extradata = default; par.extradata_size = 0; return Invalid; } // cannot be complete
        int ret = ff_alloc_extradata(par, size);
        if (ret < 0) return ret;
        ret = ffio_read_size(pb, par.extradata, size);
        if (ret < 0) (par.extradata, par.extradata_size) = (default, 0);
        return ret;
    }

    public static int ff_add_param_change(AVPacket pkt, int channels, ulong layout, int rate, int width, int height)
    {
        if (pkt is null) return EInval;
        int flags = 0, size = 4;
        if (rate != 0) { size += 4; flags |= 4; }
        if (width != 0 || height != 0) { size += 8; flags |= 8; }
        var d = av_packet_new_side_data(pkt, 2, (ulong)size);
        AV_WL32(d, (uint)flags);
        d += 4;
        if (rate != 0) { AV_WL32(d, (uint)rate); d += 4; }
        if (width != 0 || height != 0) { AV_WL32(d, (uint)width); AV_WL32(d + 4, (uint)height); }
        return 0;
    }

    // ---- streams ----
    public static int ff_raw_video_read_header(AVFormatContext s)
    {
        var st = avformat_new_stream(s, null);
        st.codecpar.codec_type = 0;
        st.codecpar.codec_id = s.Demuxer.Input.raw_codec_id;
        ffstream(st).need_parsing = 5; // AVSTREAM_PARSE_FULL_RAW
        st.avg_frame_rate = new(25, 1);
        avpriv_set_pts_info(st, 64, 1, 1200000);
        return 0;
    }
    public static AVStream avformat_new_stream(AVFormatContext s, object? codec)
    {
        if (s.nb_streams >= s.max_streams) return null!;
        var st = new FFStream { index = (int)s.nb_streams, M = s.Nested ? new MediaStream((int)s.nb_streams) : s.Demuxer.AddStream() };
        if (s.streams.A is null || s.streams.A.Length <= s.nb_streams) s.streams = SPtr<AVStream>.Realloc(s.streams, s.nb_streams + 8);
        s.streams[(int)s.nb_streams++] = st;
        return st;
    }

    public static void avpriv_set_pts_info(AVStream st, int wrap, uint num, uint den)
    {
        var tb = Rational.Reduce(num, den);
        if (tb.Num <= 0 || tb.Den <= 0) return;
        (st.time_base, st.pts_wrap_bits) = (tb, wrap);
        ((FFStream)st).need_context_update = 1; // avctx->pkt_timebase
    }

    public static void avpriv_update_cur_dts(AVFormatContext s, AVStream r, long ts)
    {
        for (int i = 0; i < s.nb_streams; i++)
        {
            var st = s.streams[i];
            ((FFStream)st).cur_dts = av_rescale(ts, st.time_base.den * (long)r.time_base.num, st.time_base.num * (long)r.time_base.den);
        }
    }

    public static int av_add_index_entry(AVStream st, long pos, long ts, int size, int distance, int flags)
    {
        ((FFStream)st).StoreIndex();
        return st.M.State.Index.Add(pos, Demuxer.WrapTimestamp(st.M, ts), size, distance, (IndexFlags)flags);
    }
    public static int av_index_search_timestamp(AVStream st, long ts, int flags) { ((FFStream)st).StoreIndex(); return st.M.State.Index.Search(ts, (SeekFlags)flags); }
    public static AVIndexEntry avformat_index_get_entry(AVStream st, int i) => i >= 0 && i < ((FFStream)st).nb_index_entries ? ((FFStream)st).index_entries[i] : null!;
    public static AVIndexEntry avformat_index_get_entry_from_timestamp(AVStream st, long ts, int flags) => avformat_index_get_entry(st, av_index_search_timestamp(st, ts, flags));
    public static int avformat_index_get_entries_count(AVStream st) => ((FFStream)st).nb_index_entries;

    public static AVChapter avpriv_new_chapter(AVFormatContext s, long id, AVRational tb, long start, long end, PS8 title)
    {
        s.Demuxer.AddChapter(id, tb, start, end, title.IsNull ? null : Text(title));
        if (s.chapters.A is null || s.chapters.A.Length <= s.nb_chapters) s.chapters = SPtr<AVChapter>.Realloc(s.chapters, s.nb_chapters + 16);
        return s.chapters[(int)s.nb_chapters++] = new() { id = id, start = start, end = end, time_base = tb };
    }

    // ---- riff.c, riffdec.c, utils.c ----
    public static int ff_get_wav_header(AVFormatContext s, AVIOContext pb, AVCodecParameters par, int size, int bigEndian)
    {
        var p = new CodecParameters();
        par.CopyTo(p);
        try { RiffReader.ReadWavHeader(pb.R, p, size, bigEndian != 0); }
        catch (FFmpegException) { return Invalid; }
        par.Load(p);
        return 0;
    }
    public static int ff_get_pcm_codec_id(int bps, int flt, int be, int sflags) => (int)Pcm(bps, flt, be, sflags);
    private static CodecId Pcm(int bps, int flt, int be, int sflags)
    {
        if (bps is <= 0 or > 64) return CodecId.None;
        if (flt != 0) return bps switch { 32 => be != 0 ? CodecId.Pcm_f32be : CodecId.Pcm_f32le, 64 => be != 0 ? CodecId.Pcm_f64be : CodecId.Pcm_f64le, _ => CodecId.None };
        bps = (bps + 7) >> 3;
        if ((sflags & (1 << (bps - 1))) != 0)
            return bps switch { 1 => CodecId.Pcm_s8, 2 => be != 0 ? CodecId.Pcm_s16be : CodecId.Pcm_s16le, 3 => be != 0 ? CodecId.Pcm_s24be : CodecId.Pcm_s24le, 4 => be != 0 ? CodecId.Pcm_s32be : CodecId.Pcm_s32le,
                8 => be != 0 ? CodecId.Pcm_s64be : CodecId.Pcm_s64le, _ => CodecId.None };
        return bps switch { 1 => CodecId.Pcm_u8, 2 => be != 0 ? CodecId.Pcm_u16be : CodecId.Pcm_u16le, 3 => be != 0 ? CodecId.Pcm_u24be : CodecId.Pcm_u24le, 4 => be != 0 ? CodecId.Pcm_u32be : CodecId.Pcm_u32le, _ => CodecId.None };
    }

    private static uint Upper(uint v)
    {
        uint r = 0;
        for (int i = 0; i < 4; i++) { uint c = v >> (8 * i) & 255; if (c is >= 'a' and <= 'z') c -= 32; r |= c << (8 * i); }
        return r;
    }
    public static int ff_codec_get_id(SPtr<AVCodecTag> t, uint tag)
    {
        for (int i = 0; t[i].id != 0; i++) if (tag == t[i].tag) return t[i].id;
        for (int i = 0; t[i].id != 0; i++) if (Upper(tag) == Upper(t[i].tag)) return t[i].id;
        return 0;
    }
    public static uint ff_codec_get_tag(SPtr<AVCodecTag> t, int id)
    {
        for (; t.V.id != 0; t++) if (t.V.id == id) return t.V.tag;
        return 0;
    }

    public static int av_get_audio_frame_duration2(AVCodecParameters par, int bytes)
    {
        var p = new CodecParameters();
        par.CopyTo(p);
        return AudioUtil.FrameDuration(p, bytes);
    }

    // ---- dict.c and strings ----
    /// <summary>UTF-8 text of a C string.</summary>
    public static string Text(PS8 p)
    {
        if (p.IsNull) return "";
        int n = 0;
        while (p[n] != 0) n++;
        return Encoding.UTF8.GetString(p.U8().Bytes(n));
    }

    public static int av_dict_set(ref AVDictionary d, string key, PS8 value, int flags) => Set(ref d, key, value.IsNull ? null : Text(value), flags);
    public static int av_dict_set(ref AVDictionary d, PS8 key, PS8 value, int flags) => Set(ref d, Text(key), value.IsNull ? null : Text(value), flags);
    public static int av_dict_set(ref AVDictionary d, string key, string value, int flags) => Set(ref d, key, value, flags);
    public static int av_dict_set(ref AVDictionary d, PS8 key, string value, int flags) => Set(ref d, Text(key), value, flags);
    public static int av_dict_set_int(ref AVDictionary d, string key, long value, int flags) => Set(ref d, key, value.ToString(System.Globalization.CultureInfo.InvariantCulture), flags);
    public static int av_dict_set_int(ref AVDictionary d, PS8 key, long value, int flags) => av_dict_set_int(ref d, Text(key), value, flags);
    private static int Set(ref AVDictionary d, string key, string? value, int flags)
    {
        d ??= new();
        int i = d.Items.FindIndex(x => string.Equals(x.Key, key, (flags & 1) != 0 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
        if (i >= 0 && (flags & 16) != 0) return 0; // AV_DICT_DONT_OVERWRITE
        d.Version++;
        if (i >= 0) d.Items.RemoveAt(i);
        if (value is not null) d.Items.Add(new(key, value));
        return 0;
    }
    public static AVDictionaryEntry av_dict_iterate(AVDictionary d, AVDictionaryEntry prev)
    {
        int i = prev is null ? 0 : prev.Index + 1;
        return d is null || i >= d.Items.Count ? null! : new() { key = Utf8(d.Items[i].Key), value = Utf8(d.Items[i].Value), Index = i };
    }
    public static AVDictionaryEntry av_dict_get(AVDictionary d, string key, AVDictionaryEntry? prev, int flags)
    {
        for (var e = av_dict_iterate(d, prev!); e is not null; e = av_dict_iterate(d, e))
        {
            string k = Text(e.key);
            if ((flags & 2) != 0 ? k.StartsWith(key, StringComparison.OrdinalIgnoreCase) : string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return e;
        }
        return null!;
    }
    private static PS8 Utf8(string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        var p = PS8.New(b.Length + 1);
        b.CopyTo(p.A, 0);
        return p;
    }
    internal static void StoreMetadata(AVDictionary d, Dictionary<string, string> to)
    {
        to.Clear();
        foreach (var (k, v) in d.Items) to[k] = v;
    }
    internal static AVDictionary LoadMetadata(Dictionary<string, string> from)
    {
        var d = new AVDictionary();
        foreach (var (k, v) in from) d.Items.Add(new(k, v));
        return d;
    }

    public static int av_match_ext(PS8 file, string ext) => AvMatch(Text(file), ext);
    private static int AvMatch(string file, string ext)
    {
        int i = file.LastIndexOf('.');
        return i >= 0 && ext.Split(',').Contains(file[(i + 1)..], StringComparer.OrdinalIgnoreCase) ? 1 : 0;
    }
    public static PS8 av_basename(PS8 p) => Utf8(Path.GetFileName(Text(p)));

    public static int av_stricmp(string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    public static int av_strcasecmp(PS8 a, PS8 b) => av_stricmp(Str(a), Str(b));
    public static int av_strcasecmp(PS8 a, string b) => av_stricmp(Str(a), b);
    public static int av_strncasecmp(PS8 a, string b, ulong n) { string x = Str(a); return av_stricmp(x.Length > (int)n ? x[..(int)n] : x, b.Length > (int)n ? b[..(int)n] : b); }
    public static int strncmp(string a, PS8 b, ulong n) => strncmp(b, a, n);
    public static int strncmp(PU8 a, string b, ulong n) => strncmp(a.S8(), b, n);
    public static int strncmp(string a, PU8 b, ulong n) => strncmp(b.S8(), a, n);
    public static ulong av_strlcpy(PS8 d, PS8 s, ulong n)
    {
        ulong i = 0;
        for (; i + 1 < n && s[(int)i] != 0; i++) d[(int)i] = s[(int)i];
        d[(int)i] = 0;
        return strlen(s);
    }
    public static PS8 av_strdup(string s) => Utf8(s);
    public static PS8 av_strdup(PS8 s) => Utf8(Text(s));
    private static PS8 At(PS8 s, int i) => i < 0 ? default : s + i;
    public static PS8 strstr(PS8 s, string t) => At(s, Str(s).IndexOf(t, StringComparison.Ordinal));
    public static PS8 av_stristr(PS8 s, string t) => At(s, Str(s).IndexOf(t, StringComparison.OrdinalIgnoreCase));
    public static PS8 strchr(PS8 s, int c) => At(s, Str(s).IndexOf((char)c));
    public static PS8 strrchr(PS8 s, int c) => At(s, Str(s).LastIndexOf((char)c));
    public static int atoi(PS8 s) => (int)strtol(s, null, 10);
    public static long strtol(PS8 s, object? _, int radix) { PS8 e = default; return strtol(s, ref e, radix); }
    public static long strtol(PS8 s, ref PS8 end, int radix)
    {
        string t = Str(s);
        int i = 0;
        while (i < t.Length && (t[i] == ' ' || t[i] is >= '\t' and <= '\r')) i++;
        bool neg = i < t.Length && t[i] == '-';
        if (i < t.Length && t[i] is '-' or '+') i++;
        int first = i;
        System.Numerics.BigInteger v = 0;
        for (; i < t.Length && t[i] is >= '0' and <= '9'; i++) v = v * 10 + (t[i] - '0');
        end = i == first ? s : s + i;
        if (neg) v = -v;
        return v > long.MaxValue ? long.MaxValue : v < long.MinValue ? long.MinValue : (long)v;
    }
    public static double av_strtod(PS8 s, object? _) => ScanDouble(Str(s), 0, out int end);
    private static double ScanDouble(string t, int i, out int end)
    {
        while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
        var m = System.Text.RegularExpressions.Regex.Match(t[i..], @"^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?");
        end = m.Success ? i + m.Length : i;
        return m.Success ? double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>The conversions of sscanf that the demuxers use: %d %u %s %lf %*s with widths, and literal text.</summary>
    private static List<object> Scan(string t, string f)
    {
        var r = new List<object>();
        int i = 0;
        for (int k = 0; k < f.Length; k++)
        {
            if (char.IsWhiteSpace(f[k])) { while (i < t.Length && char.IsWhiteSpace(t[i])) i++; continue; }
            if (f[k] != '%') { if (i >= t.Length || t[i] != f[k]) return r; i++; continue; }
            bool skip = f[++k] == '*';
            if (skip) k++;
            int width = 0;
            while (f[k] is >= '0' and <= '9') width = width * 10 + f[k++] - '0';
            while (f[k] == 'l') k++;
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            if (i >= t.Length) return r;
            int s = i;
            object v;
            switch (f[k])
            {
                case 's':
                    while (i < t.Length && !char.IsWhiteSpace(t[i]) && (width == 0 || i - s < width)) i++;
                    v = t[s..i];
                    break;
                case 'f': { double x = ScanDouble(t, i, out i); v = x; break; }
                default:
                {
                    PS8 p = S(t) + i, e = default;
                    v = strtol(p, ref e, 10);
                    i += e.IsNull ? 0 : e - p;
                    break;
                }
            }
            if (i == s) return r;
            if (!skip) r.Add(v);
        }
        return r;
    }
    private static void Put(PS8 d, object v) { var s = (string)v; for (int i = 0; i < s.Length; i++) d[i] = (sbyte)s[i]; d[s.Length] = 0; }
    public static int sscanf(PS8 s, string f, ref int a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (int)(long)r[0]; return r.Count; }
    public static int sscanf(PS8 s, string f, ref uint a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (uint)(long)r[0]; return r.Count; }
    public static int sscanf(PS8 s, string f, ref long a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (long)r[0]; return r.Count; }
    public static int av_sscanf(PS8 s, string f, ref double a) { var r = Scan(Str(s), f); if (r.Count > 0) a = (double)r[0]; return r.Count; }
    public static int sscanf(PS8 s, string f, ref int a, ref int b, ref int c)
    {
        var r = Scan(Str(s), f);
        if (r.Count > 0) a = (int)(long)r[0];
        if (r.Count > 1) b = (int)(long)r[1];
        if (r.Count > 2) c = (int)(long)r[2];
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref long a, ref long b, ref long c)
    {
        var r = Scan(Str(s), f);
        if (r.Count > 0) a = (long)r[0];
        if (r.Count > 1) b = (long)r[1];
        if (r.Count > 2) c = (long)r[2];
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref uint a, ref uint b, ref uint c, ref uint d)
    {
        var r = Scan(Str(s), f);
        if (r.Count > 0) a = (uint)(long)r[0];
        if (r.Count > 1) b = (uint)(long)r[1];
        if (r.Count > 2) c = (uint)(long)r[2];
        if (r.Count > 3) d = (uint)(long)r[3];
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref int a, ref int b, ref int c, ref int d, ref int e, ref int g)
    {
        var r = Scan(Str(s), f);
        if (r.Count == 6) (a, b, c, d, e, g) = ((int)(long)r[0], (int)(long)r[1], (int)(long)r[2], (int)(long)r[3], (int)(long)r[4], (int)(long)r[5]);
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, ref uint a, ref uint b, ref uint c, ref uint d, ref uint e, ref uint g)
    {
        var r = Scan(Str(s), f);
        if (r.Count == 6) (a, b, c, d, e, g) = ((uint)(long)r[0], (uint)(long)r[1], (uint)(long)r[2], (uint)(long)r[3], (uint)(long)r[4], (uint)(long)r[5]);
        return r.Count;
    }
    public static int sscanf(PS8 s, string f, PU32 a, PU32 b, PU32 c, PU32 d)
    {
        uint w = 0, x = 0, y = 0, z = 0;
        int n = sscanf(s, f, ref w, ref x, ref y, ref z);
        (a.V, b.V, c.V, d.V) = (w, x, y, z);
        return n;
    }
    public static int sscanf(PS8 s, string f, PS8 a) { var r = Scan(Str(s), f); if (r.Count > 0) Put(a, r[0]); return r.Count; }
    public static int sscanf(PS8 s, string f, PS8 a, PS8 b) { var r = Scan(Str(s), f); if (r.Count > 0) Put(a, r[0]); if (r.Count > 1) Put(b, r[1]); return r.Count; }

    /// <summary>%d with optional zero padding and width.</summary>
    public static int snprintf(PS8 d, ulong n, string f, params ReadOnlySpan<long> v)
    {
        var b = new System.Text.StringBuilder();
        for (int i = 0, k = 0; i < f.Length; i++)
        {
            if (f[i] != '%') { b.Append(f[i]); continue; }
            int w = 0;
            for (i++; char.IsAsciiDigit(f[i]); i++) w = w * 10 + f[i] - '0';
            b.Append(v[k++].ToString("D" + w, System.Globalization.CultureInfo.InvariantCulture));
        }
        av_strlcpy(d, Utf8(b.ToString()), n);
        return b.Length;
    }
    public static int snprintf(PS8 d, ulong n, string f, double v)
    {
        string s = v.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        av_strlcpy(d, Utf8(s), n);
        return s.Length;
    }
    public static PS8 ff_data_to_hex(PS8 d, PU8 s, int n, int lower)
    {
        for (int i = 0; i < n; i++)
        {
            string h = s[i].ToString(lower != 0 ? "x2" : "X2");
            (d[2 * i], d[2 * i + 1]) = ((sbyte)h[0], (sbyte)h[1]);
        }
        d[2 * n] = 0;
        return d;
    }
    public static int __builtin_isnan(double v) => double.IsNaN(v) ? 1 : 0;

    public static long av_timegm(tm t)
    {
        int y = t.tm_year + 1900, m = t.tm_mon + 1;
        if (m < 3) { m += 12; y--; }
        long d = 86400L * (t.tm_mday + (153 * m - 457) / 5 + 365L * y + y / 4 - y / 100 + y / 400 - 719469);
        return d + 3600L * t.tm_hour + 60L * t.tm_min + t.tm_sec;
    }
    private static string IsoTime(long us) => DateTime.UnixEpoch.AddTicks(us * 10).ToString("yyyy-MM-dd'T'HH:mm:ss'.'ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    public static int ff_dict_set_timestamp(ref AVDictionary d, string key, long us) => Set(ref d, key, IsoTime(us), 0);
    public static int ff_standardize_creation_time(AVFormatContext s)
    {
        if (av_dict_get(s.metadata, "creation_time", null, 0) is { } e && DateTime.TryParse(Text(e.value), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
            Set(ref s.metadata, "creation_time", IsoTime((t - DateTime.UnixEpoch).Ticks / 10), 0);
        return 0;
    }
    /// <summary>av_timecode_make_smpte_tc_string2 for 25 or fewer frames per second.</summary>
    public static PS8 av_timecode_make_smpte_tc_string2(PS8 buf, AVRational rate, uint t, int preventDf, int skipField)
    {
        static uint Bcd(uint v, int tens) => (v >> 4 & (uint)tens) * 10 + (v & 15);
        uint hh = Bcd(t & 0x3f, 3), mm = Bcd(t >> 8 & 0x7f, 7), ss = Bcd(t >> 16 & 0x7f, 7), ff = Bcd(t >> 24 & 0x3f, 3);
        bool drop = (t & 1u << 30) != 0 && preventDf == 0;
        av_strlcpy(buf, Utf8($"{hh:00}:{mm:00}:{ss:00}{(drop ? ';' : ':')}{ff:00}"), 23);
        return buf;
    }
    public static void ff_metadata_conv_ctx(AVFormatContext s, SPtr<AVMetadataConv> dst, SPtr<AVMetadataConv> src)
    {
        if (s.metadata is not { } d) return;
        for (int i = 0; i < d.Items.Count; i++)
        {
            string key = d.Items[i].Key;
            for (int k = 0; !src.IsNull && src[k].native is not null; k++)
                if (string.Equals(key, src[k].native, StringComparison.OrdinalIgnoreCase)) { key = src[k].generic!; break; }
            d.Items[i] = new(key, d.Items[i].Value);
        }
        d.Version++;
    }

    /// <summary>ff_raw_read_partial_packet with the default raw_packet_size</summary>
    public static int ff_raw_read_partial_packet(AVFormatContext s, AVPacket pkt)
    {
        int ret;
        if ((ret = av_new_packet(pkt, 1024)) < 0) return ret;
        pkt.pos = avio_tell(s.pb);
        pkt.stream_index = 0;
        ret = avio_read(s.pb, pkt.data, (int)Math.Min(1024, 32768 - (pkt.pos & 32767))); // avio_read_partial stops at the end of the I/O buffer
        if (ret < 0) { av_packet_unref(pkt); return ret; }
        av_shrink_packet(pkt, ret);
        return ret;
    }

    /// <summary>qsort of structures (a merge sort in glibc, so equal elements keep their order)</summary>
    public static void qsort<T>(SPtr<T> p, ulong n, ulong size, Func<object, object, int> cmp) where T : class
    {
        for (int i = 1; i < (int)n; i++)
        {
            T v = p[i];
            int k = i;
            for (; k > 0 && cmp(p[k - 1], v) > 0; k--) p[k] = p[k - 1];
            p[k] = v;
        }
    }
    /// <summary>Value of a binary option.</summary>
    public static PU8 Hex(string? s) { if (s is null) return default; var b = Convert.FromHexString(s); var p = PU8.Alloc(b.Length); b.CopyTo(p.A, 0); return p; }

    /// <summary>ff_raw_write_packet</summary>
    public static int ff_raw_write_packet(AVFormatContext s, AVPacket pkt) { avio_write(s.pb, pkt.data, pkt.size); return 0; }
    public static int ff_wav_codec_get_id(uint tag, int bps) => (int)RiffTags.GetWavId(tag, bps);
    public static PS8 av_fourcc_make_string(PS8 buf, uint tag) => S("tag");
}

public sealed class tm : ICStruct { public int tm_sec, tm_min, tm_hour, tm_mday, tm_mon, tm_year, tm_wday, tm_yday, tm_isdst; public void Clear() => tm_sec = tm_min = tm_hour = tm_mday = tm_mon = tm_year = 0; }
public sealed class AVMetadataConv : ICStruct { public string? native, generic; public void Clear() => native = generic = null; }
