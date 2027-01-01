// The functions of libavutil/{bprint,avstring,parseutils,fifo,mem}.c, libavformat/{utils,apetag,mux}.c and libc that translated small containers use (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using System.Globalization;
using System.Text;
using SharpFF.Codec;
using SharpFF.Codec.CPort;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.CPort;

/// <summary>AVFifo with elements of one byte.</summary>
internal sealed class AVFifo { internal byte[] Data; internal int Head, Count; }

internal partial class SmallBase
{
    public static void ff_end_tag(AVIOContext pb, long start)
    {
        long pos = avio_tell(pb);
        if ((pos & 1) != 0) avio_w8(pb, 0);
        avio_seek(pb, start - 4, 0);
        avio_wl32(pb, (uint)(pos - start));
        avio_seek(pb, pos + (pos & 1), 0);
    }

    public static PU8 av_base64_encode(PS8 dst, int size, PU8 src, int n)
    {
        var b = src.Bytes(n);
        if (size < (n + 2) / 3 * 4 + 1) return default;
        System.Buffers.Text.Base64.EncodeToUtf8(b, dst.U8().Bytes(size), out _, out int written);
        dst[written] = 0;
        return dst.U8();
    }

    // --- bprint.c -----------------------------------------------------------------------------------------------

    public static void av_bprint_init(AVBPrint b, uint sizeInit, uint sizeMax)
    {
        b.str = PS8.New(1024);
        (b.len, b.size, b.size_max) = (0, 1024, sizeMax switch { 0 => 1024, 1 => 1000, _ => sizeMax });
    }
    public static void av_bprint_clear(AVBPrint b) { if (b.len != 0) { b.str.V = 0; b.len = 0; } }
    private static void Append(AVBPrint b, ReadOnlySpan<byte> s)
    {
        long need = (long)b.len + s.Length + 1;
        if (need > b.size && b.size < b.size_max)
        {
            int n = (int)Math.Min(Math.Max(need, Math.Min(2L * b.size, int.MaxValue)), b.size_max);
            var d = PS8.New(n);
            b.str.A.AsSpan(b.str.O, (int)Math.Min(b.len, b.size - 1)).CopyTo(d.A);
            (b.str, b.size) = (d, (uint)n);
        }
        if (b.len < b.size)
        {
            int room = (int)Math.Min(s.Length, b.size - b.len - 1);
            s[..room].CopyTo(b.str.A.AsSpan(b.str.O + (int)b.len));
            b.str[(int)b.len + room] = 0;
        }
        b.len = (uint)Math.Min((long)b.len + s.Length, uint.MaxValue - 5);
    }
    public static void av_bprint_chars(AVBPrint b, sbyte c, uint n) { Span<byte> v = [(byte)c]; for (; n > 0; n--) Append(b, v); }
    public static void av_bprintf(AVBPrint b, string f, params object[] v) => Append(b, Encoding.Latin1.GetBytes(Print(f, v)));
    public static int av_bprint_finalize(AVBPrint b, object? _) { b.str = default; b.size = 0; return 0; }
    public static int avio_read_to_bprint(AVIOContext s, AVBPrint b, ulong max)
    {
        Span<byte> buf = stackalloc byte[1024];
        while (max > 0)
        {
            int n = s.R.ReadExact(buf[..(int)Math.Min(max, 1024)]);
            if (n <= 0) return 0;
            Append(b, buf[..n]);
            if (b.len >= b.size) return -12;
            max -= (ulong)n;
        }
        return 0;
    }

    // --- printf -------------------------------------------------------------------------------------------------

    /// <summary>printf with strings as Latin-1 characters, one per byte.</summary>
    private static string Print(string f, object[] v)
    {
        var b = new StringBuilder();
        for (int i = 0, k = 0; i < f.Length; i++)
        {
            if (f[i] != '%') { foreach (byte c in Encoding.UTF8.GetBytes(f, i, 1)) b.Append((char)c); continue; }
            if (f[++i] == '%') { b.Append('%'); continue; }
            bool zero = false, left = false;
            for (; f[i] is '0' or '-' or '+' or ' ' or '#'; i++) (zero, left) = (zero | f[i] == '0', left | f[i] == '-');
            int width = 0, precision = -1;
            if (f[i] == '*') { width = Convert.ToInt32(v[k++], CultureInfo.InvariantCulture); i++; }
            else for (; char.IsAsciiDigit(f[i]); i++) width = width * 10 + f[i] - '0';
            if (f[i] == '.')
            {
                precision = 0;
                if (f[++i] == '*') { precision = Convert.ToInt32(v[k++], CultureInfo.InvariantCulture); i++; }
                else for (; char.IsAsciiDigit(f[i]); i++) precision = precision * 10 + f[i] - '0';
            }
            bool wide = f[i] is 'l' or 'z' or 'j';
            while (f[i] is 'l' or 'h' or 'z' or 'j') i++;
            object a = v[k++];
            if (!wide && a is int or uint) a = f[i] is 'u' or 'x' or 'X' ? a is int n ? (uint)n : a : a is uint m ? (int)m : a; // the format decides, not the type of the argument
            string s = f[i] switch
            {
                'd' or 'i' or 'u' => Convert.ToString(a, CultureInfo.InvariantCulture)!,
                'x' => Convert.ToInt64(a, CultureInfo.InvariantCulture).ToString("x"),
                'X' => Convert.ToInt64(a, CultureInfo.InvariantCulture).ToString("X"),
                'c' => ((char)(byte)Convert.ToInt64(a, CultureInfo.InvariantCulture)).ToString(),
                'f' => Convert.ToDouble(a, CultureInfo.InvariantCulture).ToString("F" + (precision < 0 ? 6 : precision), CultureInfo.InvariantCulture),
                'g' => FormatUtil.G(Convert.ToDouble(a, CultureInfo.InvariantCulture)),
                's' => a is PS8 p ? Latin1(p, precision) : (string)a,
                _ => throw new NotSupportedException($"printf conversion {f[i]}"),
            };
            if (precision >= 0 && f[i] is ('d' or 'i' or 'u' or 'x' or 'X'))
            {   // the precision of an integer is its least number of digits
                s = s.StartsWith('-') ? '-' + s[1..].PadLeft(precision, '0') : s.PadLeft(precision, '0');
                zero = false;
            }
            if (left) b.Append(s.PadRight(width));
            else if (zero && s.StartsWith('-')) b.Append('-').Append(s[1..].PadLeft(width - 1, '0'));
            else b.Append(s.PadLeft(width, zero ? '0' : ' '));
        }
        return b.ToString();
    }
    private static string Latin1(PS8 p, int max = -1)
    {
        var s = p.A.AsSpan(p.O);
        if (max >= 0 && s.Length > max) s = s[..max];
        int n = s.IndexOf((byte)0);
        return Encoding.Latin1.GetString(n < 0 ? s : s[..n]);
    }
    public static int snprintf(PS8 d, ulong n, string f, params object[] v)
    {
        var b = Encoding.Latin1.GetBytes(Print(f, v));
        int k = (int)Math.Min((ulong)b.Length, n - 1);
        b.AsSpan(0, k).CopyTo(d.A.AsSpan(d.O));
        d[k] = 0;
        return b.Length;
    }
    public static int avio_printf(AVIOContext s, string f, params object[] v) { var b = Encoding.Latin1.GetBytes(Print(f, v)); s.W.Write(b); return b.Length; }
    public static PS8 av_asprintf(string f, params object[] v) { var b = Encoding.Latin1.GetBytes(Print(f, v)); var d = PS8.New(b.Length + 1); b.CopyTo(d.A, 0); return d; }

    // --- scanf --------------------------------------------------------------------------------------------------

    public static int sscanf(PS8 s, string f, ref double a) => av_sscanf(s, f, ref a);
    public static int sscanf(PS8 s, string f, PS32 a) { int v = 0, n = sscanf(s, f, ref v); if (n > 0) a.V = v; return n; }
    public static new int sscanf(PS8 s, string f, ref int a) => CLibFormat.sscanf(s, f, ref a);
    public static new int sscanf(PS8 s, string f, PS8 a) => CLibFormat.sscanf(s, f, a);
    /// <summary>"%c".</summary>
    public static int sscanf(PS8 s, string f, ref sbyte a) { if (s.V == 0) return 0; a = s.V; return 1; }
    /// <summary>"%d:%d:%d%c%d" of a time code.</summary>
    public static int sscanf(PS8 s, string f, ref int a, ref int b, ref int c, ref sbyte d, ref int e)
    {
        if (SmpteTimecode.Split(Latin1(s)) is not { } t) return 0;
        (a, b, c, d, e) = (t.H, t.M, t.S, (sbyte)t.Separator, t.F);
        return 5;
    }

    // --- strings ------------------------------------------------------------------------------------------------

    public static int av_strstart(PS8 s, PS8 prefix, object? _) { PS8 p = default; return Start(s, prefix, false, ref p); }
    public static int av_stristart(PS8 s, PS8 prefix, ref PS8 rest) => Start(s, prefix, true, ref rest);
    public static int av_stristart(PS8 s, string prefix, ref PS8 rest) => Start(s, S(prefix), true, ref rest);
    private static int Start(PS8 s, PS8 p, bool fold, ref PS8 rest)
    {
        int i = 0;
        for (; p[i] != 0; i++)
            if (fold ? char.ToUpperInvariant((char)(byte)s[i]) != char.ToUpperInvariant((char)(byte)p[i]) : s[i] != p[i]) return 0;
        rest = s + i;
        return 1;
    }
    public static PS8 strstr(PS8 s, PS8 t) => strstr(s, Latin1(t));
    public static PS8 av_strndup(PS8 s, ulong n)
    {
        int k = 0;
        while ((ulong)k < n && s[k] != 0) k++;
        var d = PS8.New(k + 1);
        s.A.AsSpan(s.O, k).CopyTo(d.A);
        return d;
    }
    public static ulong strspn(PS8 s, string set) { int n = 0; while (s[n] != 0 && set.Contains((char)(byte)s[n])) n++; return (ulong)n; }
    public static PU8 av_x_if_null(PU8 p, PU8 x) => p.IsNull ? x : p;
    /// <summary>strtod of a decimal number; hexadecimal numbers, inf and nan are not read.</summary>
    public static double strtod(PS8 s, ref PS8 end)
    {
        int i = 0;
        while (s[i] is 32 or >= 9 and <= 13) i++;
        string t = Latin1(s + i);
        int k = t.Length > 0 && t[0] is '-' or '+' ? 1 : 0, used;
        double v;
        if (k + 1 < t.Length && t[k] == '0' && (t[k + 1] | 0x20) == 'x' && Hex(t, k + 2, out used) is var h && used > 0) v = k > 0 && t[0] == '-' ? -h : h;
        else v = Expr.Strtod(t, out used);
        end = used == 0 ? s : s + i + used;
        return v;
    }
    /// <summary>The digits and the binary exponent of a hexadecimal number.</summary>
    private static double Hex(string t, int i, out int end)
    {
        double v = 0;
        int digits = 0, exponent = 0;
        for (bool point = false; i < t.Length && (char.IsAsciiHexDigit(t[i]) || t[i] == '.' && !point); i++)
            if (t[i] == '.') point = true;
            else { v = v * 16 + Convert.ToInt32(t[i].ToString(), 16); digits++; if (point) exponent -= 4; }
        end = digits > 0 ? i : 0;
        if (digits > 0 && i < t.Length && (t[i] | 0x20) == 'p')
        {
            int e = i + 1, x = 0;
            if (e < t.Length && t[e] is '-' or '+') e++;
            for (; e < t.Length && char.IsAsciiDigit(t[e]); e++) { x = Math.Min(x * 10 + t[e] - '0', 100000); end = e + 1; }
            if (end > i) exponent += t[i + 1] == '-' ? -x : x;
        }
        return Math.ScaleB(v, exponent);
    }
    // --- time ---------------------------------------------------------------------------------------------------

    public static long time(ref long t) => t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public static tm gmtime_r(ref long t, tm r) => Fill(DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime, r);
    public static tm localtime_r(ref long t, tm r) => Fill(DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, r);
    public static tm localtime_r(PS64 t, tm r) { long v = t.V; return localtime_r(ref v, r); }
    private static tm Fill(DateTime d, tm r)
    {
        (r.tm_year, r.tm_mon, r.tm_mday, r.tm_hour, r.tm_min, r.tm_sec, r.tm_wday, r.tm_yday, r.tm_isdst) =
            (d.Year - 1900, d.Month - 1, d.Day, d.Hour, d.Minute, d.Second, (int)d.DayOfWeek, d.DayOfYear - 1, d.IsDaylightSavingTime() ? 1 : 0);
        return r;
    }
    /// <summary>strftime for "%Y-%m-%d %H:%M:%S", with the fields as they are.</summary>
    public static ulong strftime(PS8 d, ulong n, string f, tm t)
    {
        int k = snprintf(d, n, "%d-%02d-%02d %02d:%02d:%02d", t.tm_year + 1900L, t.tm_mon + 1L, t.tm_mday, t.tm_hour, t.tm_min, t.tm_sec);
        return (ulong)k < n ? (ulong)k : 0;
    }
    /// <summary>av_parse_time.</summary>
    public static int av_parse_time(ref long t, PS8 s, int duration)
    {
        string v = Str(s);
        try { t = duration != 0 ? ParseUtils.Duration(v) : ParseUtils.Time(v); return 0; }
        catch (SharpFFException e) { return e.Code == ErrorCode.OutOfRange ? -34 : -22; }
    }
    public static int av_parse_video_rate(ref AVRational r, PS8 s)
    {
        try { r = ParseUtils.VideoRate(Str(s)); return 0; }
        catch (SharpFFException) { return -22; }
    }
    public static int ff_parse_creation_time_metadata(AVFormatContext s, ref long t, int seconds)
    {
        if (FormatUtil.CreationTime(s.Muxer.Metadata) is not { } v) return 0;
        t = seconds != 0 ? v / 1000000 : v;
        return 1;
    }

    // --- fifo.c -------------------------------------------------------------------------------------------------

    public static AVFifo av_fifo_alloc2(ulong n, ulong size, uint flags) => new() { Data = new byte[n * size] };
    public static void av_fifo_auto_grow_limit(AVFifo f, ulong n) { }
    public static ulong av_fifo_can_read(AVFifo f) => (ulong)f.Count;
    public static void av_fifo_drain2(AVFifo f, ulong n) { f.Head = (f.Head + (int)n) % f.Data.Length; f.Count -= (int)n; }
    public static void av_fifo_freep2(ref AVFifo f) => f = null!;
    public static int av_fifo_peek(AVFifo f, PU8 d, ulong n, ulong offset)
    {
        if (offset + n > (ulong)f.Count) return -22;
        int at = (f.Head + (int)offset) % f.Data.Length, k = Math.Min((int)n, f.Data.Length - at);
        f.Data.AsSpan(at, k).CopyTo(d.A.AsSpan(d.O));
        f.Data.AsSpan(0, (int)n - k).CopyTo(d.A.AsSpan(d.O + k));
        return 0;
    }
    public static int av_fifo_write(AVFifo f, PU8 s, ulong n)
    {
        int size = f.Count + (int)n;
        if (size > 100 * 48000 * 4) return -28;
        if (size > f.Data.Length)
        {
            var d = new byte[Math.Max(size, 2 * f.Data.Length)];
            int k = Math.Min(f.Count, f.Data.Length - f.Head);
            f.Data.AsSpan(f.Head, k).CopyTo(d);
            f.Data.AsSpan(0, f.Count - k).CopyTo(d.AsSpan(k));
            (f.Data, f.Head) = (d, 0);
        }
        int at = (f.Head + f.Count) % f.Data.Length, m = Math.Min((int)n, f.Data.Length - at);
        s.A.AsSpan(s.O, m).CopyTo(f.Data.AsSpan(at));
        s.A.AsSpan(s.O + m, (int)n - m).CopyTo(f.Data);
        f.Count = size;
        return 0;
    }

    // --- subtitles.c --------------------------------------------------------------------------------------------

    /// <summary>ff_text_init_avio: skips a byte order mark.</summary>
    public void ff_text_init_avio(object _, FFTextReader r, AVIOContext pb)
    {
        r.pb = pb;
        (r.buf_pos, r.buf_len, r.type) = (0, 0, 0);
        for (int i = 0; i < 2; i++) r.buf[r.buf_len++] = (byte)avio_r8(r.pb);
        if (r.buf[0] == 0xff && r.buf[1] == 0xfe) { r.type = FF_UTF16LE; r.buf_pos += 2; }
        else if (r.buf[0] == 0xfe && r.buf[1] == 0xff) { r.type = FF_UTF16BE; r.buf_pos += 2; }
        else
        {
            r.buf[r.buf_len++] = (byte)avio_r8(r.pb);
            if (r.buf[0] == 0xef && r.buf[1] == 0xbb && r.buf[2] == 0xbf) r.buf_pos += 3;
        }
    }

    public AVPacket ff_subtitles_queue_insert(FFDemuxSubtitlesQueue q, PU8 text, ulong len, int merge)
    {
        AVPacket sub;
        if (merge != 0 && q.nb_subs > 0)
        {
            sub = q.subs[q.nb_subs - 1];
            int old = sub.size;
            if (!text.IsNull)
            {
                if (av_grow_packet(sub, (int)len) < 0) return null!;
                memcpy(sub.data + old, text, (int)len);
            }
            return sub;
        }
        if (q.nb_subs == q.allocated_size)
        {
            q.allocated_size = Math.Max(2 * q.nb_subs, 64);
            q.subs = SPtr<AVPacket>.Realloc(q.subs, q.allocated_size);
        }
        sub = av_packet_alloc();
        if (!text.IsNull)
        {
            if (av_new_packet(sub, (int)len) < 0) return null!;
            memcpy(sub.data, text, (int)len);
        }
        sub.flags |= 1;
        sub.pts = sub.dts = 0;
        q.subs[q.nb_subs++] = sub;
        return sub;
    }

    public void ff_subtitles_queue_finalize(object log, FFDemuxSubtitlesQueue q)
    {
        if (q.nb_subs == 0) return;
        var a = q.subs.A.AsSpan(q.subs.O, q.nb_subs);
        var sorted = q.sort == 0 ? a.ToArray().OrderBy(static p => p.Value.pts).ThenBy(static p => p.Value.pos) : a.ToArray().OrderBy(static p => p.Value.pos).ThenBy(static p => p.Value.pts);
        sorted.ToArray().CopyTo(a);
        for (int i = 0; i < a.Length - 1; i++)
            if (a[i].Value.duration < 0 && (ulong)(a[i + 1].Value.pts - a[i].Value.pts) <= long.MaxValue) a[i].Value.duration = a[i + 1].Value.pts - a[i].Value.pts;
        if (q.keep_duplicates == 0) drop_dups(log, q);
    }

    // --- others -------------------------------------------------------------------------------------------------

    public static int av_buffer_realloc(ref AVBufferRef b, ulong size) { b.data = PU8.Realloc(b.data, (long)size); b.size = size; return 0; }
    public static PS32 __errno_location() => PS32.Of([5]);
    /// <summary>av_opt_get of the protocol; local files have no MIME type.</summary>
    public static int av_opt_get(AVIOContext s, string name, int flags, ref PU8 value) => -1;
    public static void ff_ape_write_tag(AVFormatContext s) => Aac.TagWriter.WriteApe(s.pb.W, s.Muxer.Metadata);

    public static int ff_stream_add_bitstream_filter(AVStream st, string name, PS8 args) => ff_stream_add_bitstream_filter(st, name, Str(args));
    public static int ff_stream_add_bitstream_filter(AVStream st, string name, string args)
    {
        PacketFilter f;
        if (name == "pcm_rechunk") f = new PcmRechunkFilter(st.M.Par, st.M.TimeBase, 2000, pad: false);
        else if (name == "eia608_to_smpte436m") f = new Eia608ToSmpte436mFilter(st.M.TimeBase, ParseUtils.Ratio(args[(args.IndexOf('=') + 1)..], int.MaxValue));
        else return -1179861752;
        st.Filter = f;
        return 0;
    }

    public static void ktx_set_matrix(AVStream st, int hflip, int vflip) => st.M.Par.SideData.Add(new(PacketSideDataType.Displaymatrix, DisplayMatrix.Create(0, hflip != 0, vflip != 0)));
    public static AVPacketSideData ktx_get_matrix(AVStream st) =>
        st.M.Par.SideData.Find(static s => s.Type == PacketSideDataType.Displaymatrix) is { Data: { } d } ? new() { data = new(d), size = (ulong)d.Length, type = PacketSideDataType.Displaymatrix } : null!;

    /// <summary>Opens a further file of the recording.</summary>
    public static int mlv_open(AVFormatContext s, ref AVIOContext pb, PS8 name)
    {
        string file = Str(name);
        if (!File.Exists(file)) return -2;
        var r = IOReader.OpenFile(file);
        pb = new FFIOContext { R = r, seekable = r.CanSeek ? 1 : 0 };
        return 0;
    }
    public static int ff_format_io_close(AVFormatContext s, ref AVIOContext pb) { if (pb is not null && pb != s.pb) pb.R.Dispose(); pb = null!; return 0; }
}

internal partial class Fmt_sbgdec
{
    public T alloc_array_elem<T>(ref SPtr<T> array, ulong elsize, ref int size, ref int max) where T : class, ICStruct, new()
    {
        if (size == max)
        {
            int m = Math.Max(32, Math.Min(max, int.MaxValue / 2) * 2);
            if (size >= m) return null!;
            array = SPtr<T>.Realloc(array, m);
            max = m;
        }
        var r = array[size] ??= new();
        r.Clear();
        size++;
        return r;
    }
}
