// Port of libavcodec/bsf/{showinfo,side_data,trace_headers}.c and of the helpers of other files that translated bitstream filters use (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8981, IDE1006
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

/// <summary>A queue of packets.</summary>
internal sealed class AVFifo { internal readonly Queue<AVPacket> Queue = new(); internal ulong Limit = int.MaxValue; }

internal abstract partial class CLibBsf
{
    // ---- fifo.h ----
    public static AVFifo av_fifo_alloc2(ulong n, ulong size, uint flags) => new();
    public static void av_fifo_auto_grow_limit(AVFifo f, ulong max) => f.Limit = max;
    public static ulong av_fifo_can_read(AVFifo f) => (ulong)f.Queue.Count;
    public static int av_fifo_read(AVFifo f, ref AVPacket p, ulong n)
    {
        if (!f.Queue.TryDequeue(out var x)) return -22;
        p = x;
        return 0;
    }
    public static int av_fifo_write(AVFifo f, ref AVPacket p, ulong n)
    {
        if ((ulong)f.Queue.Count >= f.Limit) return -28;
        f.Queue.Enqueue(p);
        return 0;
    }
    public static void av_fifo_freep2(ref AVFifo f) => f = null!;

    // ---- mathematics.h, packet.c, start_code.c, mlp.c ----
    public static long av_rescale_q_rnd(long a, AVRational b, AVRational c, int rnd) => MathUtil.RescaleQRnd(a, b, c, (Rounding)rnd);
    public static void av_packet_rescale_ts(AVPacket p, AVRational a, AVRational b)
    {
        if (p.pts != long.MinValue) p.pts = av_rescale_q(p.pts, a, b);
        if (p.dts != long.MinValue) p.dts = av_rescale_q(p.dts, a, b);
        if (p.duration > 0) p.duration = av_rescale_q(p.duration, a, b);
    }
    public static PU8 avpriv_find_start_code(PU8 p, PU8 end, ref uint state)
    {
        if (p.O >= end.O) return end;
        var s = (ReadOnlySpan<byte>)p.A.AsSpan(p.O, end.O - p.O);
        for (int i = 0; i < 3; i++)
        {
            uint tmp = state << 8;
            state = tmp + s[i];
            if (tmp == 0x100 || i + 1 == s.Length) return p + (i + 1);
        }
        int k = s.IndexOf("\0\0\x1"u8);
        int e = k < 0 || k + 4 > s.Length ? s.Length : k + 4;
        state = AV_RB32(p + (e - 4));
        return p + e;
    }
    public static ushort ff_mlp_checksum16(PU8 buf, uint size)
    {
        uint crc = 0;
        foreach (byte b in buf.Bytes((int)size - 2))
        {
            crc ^= (uint)b << 8;
            for (int i = 0; i < 8; i++) crc = (crc & 0x8000) != 0 ? crc << 1 ^ 0x2D : crc << 1;
            crc &= 0xFFFF;
        }
        crc = crc >> 8 | (crc & 255) << 8; // av_crc keeps its state byte-swapped
        return (ushort)(crc ^ AV_RL16(buf + ((int)size - 2)));
    }

    public static long av_get_audio_frame_duration2(AVCodecParameters par, int bytes) { var p = new CodecParameters(); par.CopyTo(p); return Pcm.AudioUtil.FrameDuration(p, bytes); }
    protected static double hypot(double a, double b) => double.Hypot(a, b);
    protected static double atan2(double a, double b) => Math.Atan2(a, b);
    protected static int __builtin_isnan(double v) => double.IsNaN(v) ? 1 : 0;
    protected static double __builtin_nanf(string s) => double.NaN;
    protected static PU8 Hex(string? s) { if (s is null) return default; var b = Convert.FromHexString(s); var p = PU8.Alloc(b.Length); b.CopyTo(p.A, 0); return p; }
    protected static new long strtol(PS8 s, ref PS8 end, int radix)
    {
        var p = s;
        while (p.V is 32 or >= 9 and <= 13) p++;
        bool minus = p.V == '-';
        if (p.V is (sbyte)'-' or (sbyte)'+') p++;
        radix = p.V != '0' ? 10 : (p[1] | 32) == 'x' ? 16 : 8;
        if (radix == 16) p += 2;
        long v = 0;
        bool any = false;
        for (; ; p++, any = true)
        {
            int c = p.V is >= (sbyte)'0' and <= (sbyte)'9' ? p.V - '0' : (p.V | 32) is >= 'a' and <= 'f' ? (p.V | 32) - 'a' + 10 : 99;
            if (c >= radix) break;
            v = v > (long.MaxValue - c) / radix ? long.MaxValue : v * radix + c;
        }
        end = any ? p : s;
        return minus ? -v : v;
    }
    protected static void ParseColor(PU8 to, string s) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(to.Bytes(4), ParseUtils.Color(s));
    public static void ff_copy_bits(PutBitContext p, PU8 src, int length)
    {
        int words = length >> 4, bits = length & 15;
        if (length == 0) return;
        if (put_bits_count(p) % 8 == 0)
        {
            flush_put_bits(p);
            memcpy(put_bits_ptr(p), src, 2 * words);
            skip_put_bytes(p, 2 * words);
        }
        else for (int i = 0; i < words; i++) put_bits(p, 16, AV_RB16(src + 2 * i));
        if (bits > 0) put_bits(p, bits, (uint)(AV_RB16(src + 2 * words) >> (16 - bits)));
    }

    // ---- showinfo.c, side_data.c ----
    private sealed class ShowInfo { public ulong Packets; }
    internal static FFBitStreamFilter ShowInfoFilter() => new()
    {
        p = new() { name = "showinfo" }, new_priv = static () => new ShowInfo(),
        filter = static (c, p) =>
        {
            int ret = ff_bsf_get_packet_ref(c, p);
            if (ret < 0) return ret;
            var s = (ShowInfo)c.priv_data;
            if (Log.IsEnabled(LogLevel.Info))
            {
                string T(long t) => t == long.MinValue ? "NOPTS" : t.ToString();
                string S(long t) => t == long.MinValue ? "NOPTS" : CFormat.G((double)c.time_base_in.num / c.time_base_in.den * t, 6);
                Log.Write(LogLevel.Info, $"[showinfo @ 0x0] n:{s.Packets,7} size:{p.size,7} pts:{T(p.pts)} pt:{S(p.pts)} dts:{T(p.dts)} dt:{S(p.dts)} ds:{p.duration} d:{S(p.duration)} adler32:0x{Adler32.Update(0, p.size > 0 ? p.data.Bytes(p.size) : default):x8}");
            }
            s.Packets++;
            return 0;
        },
    };

    // ---- golomb.h, dovi_meta.h ----
    public static PU8 ff_ue_golomb_len = PU8.Of(MakeUeLengths());
    private static byte[] MakeUeLengths()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++) t[i] = (byte)(2 * System.Numerics.BitOperations.Log2((uint)i + 1) + 1);
        return t;
    }
    protected static void dovi_conf_add(AVCodecParameters p, BsfBase.AVDOVIDecoderConfigurationRecord cfg)
        => dovi_conf_put(av_packet_side_data_new(ref p.coded_side_data, ref p.nb_coded_side_data, (int)PacketSideDataType.DoviConf, 9, 0).data, cfg);
    protected static void dovi_conf_get(BsfBase.AVDOVIDecoderConfigurationRecord c, PU8 d)
    {
        (c.dv_version_major, c.dv_version_minor, c.dv_profile, c.dv_level, c.rpu_present_flag) = (d[0], d[1], d[2], d[3], d[4]);
        (c.el_present_flag, c.bl_present_flag, c.dv_bl_signal_compatibility_id, c.dv_md_compression) = (d[5], d[6], d[7], d[8]);
    }
    protected static void dovi_conf_put(PU8 d, BsfBase.AVDOVIDecoderConfigurationRecord c)
    {
        (d[0], d[1], d[2], d[3], d[4]) = (c.dv_version_major, c.dv_version_minor, c.dv_profile, c.dv_level, c.rpu_present_flag);
        (d[5], d[6], d[7], d[8]) = (c.el_present_flag, c.bl_present_flag, c.dv_bl_signal_compatibility_id, c.dv_md_compression);
    }

    // ---- trace_headers.c ----
    private sealed class TraceHeaders { public CodedBitstreamContext Cbc = null!; public readonly CodedBitstreamFragment Fragment = new(); }
    internal static FFBitStreamFilter TraceHeadersFilter() => new()
    {
        p = new() { name = "trace_headers", codec_ids = ff_cbs_all_codec_ids }, new_priv = static () => new TraceHeaders(),
        init = static c =>
        {
            var s = (TraceHeaders)c.priv_data;
            int err = ff_cbs_init(ref s.Cbc, c.par_in.codec_id, c);
            if (err < 0) return err;
            (s.Cbc.trace_enable, s.Cbc.TraceLevel) = (1, LogLevel.Info);
            if (c.par_in.extradata.IsNull) return 0;
            Trace(s.Cbc, "Extradata");
            err = ff_cbs_read_extradata(s.Cbc, s.Fragment, c.par_in);
            ff_cbs_fragment_reset(s.Fragment);
            return err;
        },
        close = static c => { var s = (TraceHeaders)c.priv_data; ff_cbs_fragment_free(s.Fragment); ff_cbs_close(ref s.Cbc); },
        filter = static (c, p) =>
        {
            int err = ff_bsf_get_packet_ref(c, p);
            if (err < 0) return err;
            var s = (TraceHeaders)c.priv_data;
            if (Log.IsEnabled(LogLevel.Info))
                Trace(s.Cbc, $"Packet: {p.size} bytes{((p.flags & 1) != 0 ? ", key frame" : "")}{((p.flags & 2) != 0 ? ", corrupt" : "")}{(p.pts != long.MinValue ? $", pts {p.pts}" : ", no pts")}{(p.dts != long.MinValue ? $", dts {p.dts}" : ", no dts")}{(p.duration > 0 ? $", duration {p.duration}" : "")}.");
            ulong size = 0;
            if (!av_packet_get_side_data(p, PacketSideDataType.NewExtradata, ref size).IsNull)
            {
                Trace(s.Cbc, "Side data:");
                err = ff_cbs_read_packet_side_data(s.Cbc, s.Fragment, p);
                ff_cbs_fragment_reset(s.Fragment);
                if (err < 0) { av_packet_unref(p); return err; }
                Trace(s.Cbc, "Payload:");
            }
            err = ff_cbs_read_packet(s.Cbc, s.Fragment, p);
            ff_cbs_fragment_reset(s.Fragment);
            if (err < 0) av_packet_unref(p);
            return err;
        },
    };

    internal static readonly (string Name, int Type)[] SideDataNames = [("palette", 0), ("new_extradata", 1), ("param_change", 2), ("h263_mb_info", 3), ("replaygain", 4), ("displaymatrix", 5), ("stereo3d", 6), ("audio_service_type", 7), ("quality_stats", 8), ("fallback_track", 9), ("cpb_properties", 10), ("skip_samples", 11), ("jp_dualmono", 12), ("strings_metadata", 13), ("subtitle_position", 14), ("matroska_blockadditional", 15), ("webvtt_identifier", 16), ("webvtt_settings", 17), ("metadata_update", 18), ("mpegts_stream_id", 19), ("mastering_display_metadata", 20), ("content_light_level", 22), ("spherical", 21), ("a53_cc", 23), ("encryption_init_info", 24), ("encryption_info", 25), ("afd", 26), ("prft", 27), ("icc_profile", 28), ("dovi_conf", 29), ("s12m_timecode", 30), ("hdr10_plus", 31), ("hdr_smpte_2094_app5", 41), ("ambient_viewing_environment", 35), ("iamf_mix_gain_param", 32), ("iamf_demixing_info_param", 33), ("iamf_recon_gain_info_param", 34), ("frame_cropping", 36), ("lcevc", 37), ("3d_reference_displays", 38), ("rtcp_sr", 39), ("exif", 40), ("hevc_conf", 42), ("gain_map_params", 43)];
    private sealed class SideDataOptions { public HashSet<int> Remove = [], Select = []; }
    private static HashSet<int> Types(string? list, string name)
    {
        var r = new HashSet<int>();
        foreach (string x in (list ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            int i = Array.FindIndex(SideDataNames, n => n.Name == x);
            if (i < 0 && !(int.TryParse(x, out int v) && (uint)v < 44)) throw SharpFFException.InvalidArgument($"Unable to parse option value \"{x}\" for {name}");
            r.Add(i < 0 ? int.Parse(x) : SideDataNames[i].Type);
        }
        return r;
    }
    internal static FFBitStreamFilter SideDataFilter() => new()
    {
        p = new() { name = "side_data", options = [
            new("remove", "STRING", null, null, static (o, v) => ((SideDataOptions)o).Remove = Types(v.str, "remove")),
            new("select", "STRING", null, null, static (o, v) => ((SideDataOptions)o).Select = Types(v.str, "select"))] },
        new_priv = static () => new SideDataOptions(),
        init = static c =>
        {
            foreach (int t in ((SideDataOptions)c.priv_data).Remove) av_packet_side_data_remove(c.par_out.coded_side_data, ref c.par_out.nb_coded_side_data, t);
            return 0;
        },
        filter = static (c, p) =>
        {
            int ret = ff_bsf_get_packet_ref(c, p);
            if (ret < 0) return ret;
            var s = (SideDataOptions)c.priv_data;
            if (s.Select.Count > 0)
            {
                bool any = false;
                if (p.Side is not null) foreach (var d in p.Side) any |= s.Select.Contains((int)d.Type);
                if (!any) { av_packet_unref(p); return -EAGAIN; }
            }
            if (p.Side is not null) for (int i = p.Side.Count - 1; i >= 0; i--) if (s.Remove.Contains((int)p.Side[i].Type)) p.Side.RemoveAt(i);
            return 0;
        },
    };
}
