// Port of the parts of libavcodec/{decode,utils,encode,packet}.c and libavutil/{frame,imgutils}.c that translated codecs call (LGPL-2.1-or-later).
#pragma warning disable CS8618
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal abstract partial class CLib
{
    // ---- frames ----
    private static readonly PixelFormat[] s_block16 = [.. Enum.GetValues<PixelFormat>().Where(static f => IsBlock16(PixelFormats.GetName(f)))];
    private static bool IsBlock16(string n)
    {
        if (n is "yuyv422" or "yvyu422" or "uyvy422" or "gray" or "gray16le" or "gray16be") return true;
        string s = n.EndsWith("le") || n.EndsWith("be") ? n[..^2] : n;
        string b = s.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9'), depth = s[b.Length..];
        if (n is "yuv420p" or "yuv422p" or "yuv440p" or "yuv444p" or "gbrp" or "gbrap" or "yuvj420p" or "yuvj422p" or "yuvj440p" or "yuvj444p" or "yuva420p" or "yuva422p" or "yuva444p") return true;
        return s == n ? false : b switch
        {
            "yuv420p" => depth is "9" or "10" or "12" or "14" or "16",
            "yuva420p" => depth is "9" or "10" or "16",
            "yuv422p" or "yuv444p" or "gbrp" => depth is "9" or "10" or "12" or "14" or "16",
            "yuva422p" or "yuva444p" => depth is "9" or "10" or "12" or "16",
            "yuv440p" => depth is "10" or "12",
            "gbrap" => depth is "12" or "16",
            _ => false,
        };
    }

    /// <summary>avcodec_align_dimensions2</summary>
    private static (int, int) AlignDimensions(AVCodecContext s, int w, int h)
    {
        var f = (PixelFormat)s.pix_fmt; var id = (CodecId)s.codec_id; var d = PixelFormats.Get(f);
        int wa = 1 << d.Log2ChromaW, ha = 1 << d.Log2ChromaH;
        if (Array.IndexOf(s_block16, f) >= 0) (wa, ha) = (id == CodecId.Binkvideo ? 32 : 16, 32);
        else switch (f)
        {
            case PixelFormat.Yuv411p or PixelFormat.Yuvj411p or PixelFormat.Uyyvyy411: (wa, ha) = (32, 32); break;
            case PixelFormat.Yuv410p when id == CodecId.Svq1: (wa, ha) = (64, 64); break;
            case PixelFormat.Rgb555le when id == CodecId.Rpza: (wa, ha) = (4, 4); break;
            case PixelFormat.Rgb555le when id == CodecId.Interplayvideo: (wa, ha) = (8, 8); break;
            case PixelFormat.Pal8 or PixelFormat.Bgr8 or PixelFormat.Rgb8:
                if (id is CodecId.Smc or CodecId.Cinepak) (wa, ha) = (4, 4);
                if (id is CodecId.Jv or CodecId.Argo or CodecId.Interplayvideo) (wa, ha) = (8, 8);
                if (id is CodecId.Mjpeg or CodecId.Mjpegb or CodecId.Smvjpeg or CodecId.Amv or CodecId.Sp5x) (wa, ha) = (8, 16);
                break;
            case PixelFormat.Bgr24 when id is CodecId.Mszh or CodecId.Zlib: (wa, ha) = (4, 4); break;
            case PixelFormat.Rgb24 when id is CodecId.Cinepak: (wa, ha) = (4, 4); break;
            case PixelFormat.Bgr0 when id is CodecId.Argo: (wa, ha) = (8, 8); break;
        }
        return (MathUtil.Align(w, wa), MathUtil.Align(h, ha));
    }

    public static int av_image_check_size2(uint w, uint h, long max, int fmt, int off, object? log)
    {
        long stride = 8L * w + 1024;
        return w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue || stride >= int.MaxValue || stride * (h + 128L) >= int.MaxValue || w * (long)h > max ? -22 : 0;
    }
    public static int av_image_check_size(uint w, uint h, int off, object? log) => av_image_check_size2(w, h, long.MaxValue, -1, 0, null);
    public static int ff_set_dimensions(AVCodecContext s, int w, int h)
    {
        int ret = av_image_check_size2((uint)w, (uint)h, s.max_pixels, -1, 0, s);
        if (ret < 0) w = h = 0;
        (s.coded_width, s.coded_height, s.width, s.height) = (w, h, MathUtil.CeilRShift(w, s.lowres), MathUtil.CeilRShift(h, s.lowres));
        return ret;
    }
    public static int ff_set_sar(AVCodecContext s, AVRational sar) { s.sample_aspect_ratio = sar.den == 0 ? new(0, 1) : sar; return 0; }

    private static void FrameProps(AVCodecContext c, AVFrame f)
    {
        if ((c.FF.caps_internal & 256) == 0) // FF_CODEC_CAP_SETS_FRAME_PROPS
        {
            var p = c.@internal.last_pkt_props;
            (f.pts, f.duration, f.PacketPosition, f.PacketSize) = (p.pts, p.duration, p.pos, p.size);
            if ((p.flags & 4) != 0) f.flags |= 4;
        }
        f.Trim ??= c.@internal.Trim;
        FillProps(c, f);
    }

    internal static void FillProps(AVCodecContext c, AVFrame f)
    {
        if (f.color_primaries == 2) f.color_primaries = c.color_primaries;
        if (f.color_trc == 2) f.color_trc = c.color_trc;
        if (f.colorspace == 2) f.colorspace = c.colorspace;
        if (f.color_range == 0) f.color_range = c.color_range;
        if (f.alpha_mode == 0) f.alpha_mode = c.alpha_mode;
        if (f.chroma_location == 0) f.chroma_location = c.chroma_sample_location;
        if (c.codec_type == 0)
        {
            if (f.sample_aspect_ratio.num == 0) f.sample_aspect_ratio = c.sample_aspect_ratio;
            if (f.format == -1) f.format = c.pix_fmt;
        }
        else
        {
            if (f.format == -1) f.format = c.sample_fmt;
            if (f.ch_layout.nb_channels == 0) f.ch_layout.CopyFrom(c.ch_layout);
            if (f.sample_rate == 0) f.sample_rate = c.sample_rate;
        }
    }

    private static void PoolFor(AVCodecContext c, (int, int, int) key)
    {
        if (c.PoolKey == key) return;
        c.PoolKey = key;
        Array.Clear(c.Pools);
    }

    public static int ff_get_buffer(AVCodecContext c, AVFrame f, int flags)
    {
        if (c.codec_type == 0)
        {
            if ((uint)c.width > int.MaxValue - 64 || c.pix_fmt < 0 || av_image_check_size2((uint)MathUtil.Align(c.width, 64), (uint)c.height, c.max_pixels, -1, 0, null) < 0) return Fail(-22);
            bool own = f.width > 0 && f.height > 0;
            if (!own) (f.width, f.height) = (Math.Max(c.width, c.coded_width), Math.Max(c.height, c.coded_height));
            if (!f.data[0].IsNull) return Fail(-22);
            FrameProps(c, f);
            c.sw_pix_fmt = c.pix_fmt;
            var d = PixelFormats.Get((PixelFormat)f.format);
            var (w, h) = AlignDimensions(c, f.width, f.height);
            bool pal = d.Has(PixFmtFlags.Palette);
            int planes = pal ? 1 : d.PlaneCount;
            for (bool bad = true; bad; w += w & -w)
            {
                bad = false;
                for (int p = 0; p < planes; p++) bad |= (d.LineSize(p, w) & 63) != 0;
                if (!bad) break;
            }
            PoolFor(c, (f.format, f.width, f.height));
            for (int p = 0; p < planes; p++)
            {
                f.linesize[p] = d.LineSize(p, w);
                long size = f.linesize[p] * (long)d.PlaneHeight(p, h) + 79;
                if (size > int.MaxValue) return Fail(-22);
                f.Buffers[p] = RefBuffer.FromPool(c.Pools[p] ??= [], (int)size);
                f.data[p] = new(f.Buffers[p]!.Array);
            }
            if (pal)
            {
                f.linesize[1] = 4;
                f.Buffers[1] = RefBuffer.FromPool(c.Pools[1] ??= [], 1024);
                f.data[1] = new(f.Buffers[1]!.Array);
            }
            if (!own) (f.width, f.height) = (c.width, c.height);
            return 0;
        }
        if (f.nb_samples <= 0) return Fail(-22);
        FrameProps(c, f);
        if (f.ch_layout.nb_channels <= 0 || f.format < 0) return Fail(-22);
        AllocSamples(c, f);
        return 0;

        int Fail(int e) { av_frame_unref(f); return e; }
    }

    private static void AllocSamples(AVCodecContext? c, AVFrame f)
    {
        var sf = (SampleFormat)f.format; int ch = f.ch_layout.nb_channels, planes = sf.IsPlanar ? ch : 1;
        int line = checked(MathUtil.Align(f.nb_samples, 32) * sf.BytesPerSample * (sf.IsPlanar ? 1 : ch));
        f.Planes(planes);
        if (c is not null) PoolFor(c, (f.format, ch, f.nb_samples));
        for (int p = 0; p < planes; p++)
        {
            f.Buffers[p] = c is null ? RefBuffer.Wrap(new byte[line]) : RefBuffer.FromPool(c.Pools[0] ??= [], line);
            f.data[p] = new(f.Buffers[p]!.Array);
        }
        f.linesize[0] = line;
    }

    public static int ff_thread_get_buffer(AVCodecContext c, AVFrame f, int flags) => ff_get_buffer(c, f, flags);
    public static void ff_thread_finish_setup(AVCodecContext c) { }

    public static int ff_reget_buffer(AVCodecContext c, AVFrame f, int flags)
    {
        f.flags &= ~4;
        if (!f.data[0].IsNull && (f.width != c.width || f.height != c.height || f.format != c.pix_fmt)) av_frame_unref(f);
        if (f.data[0].IsNull) return ff_get_buffer(c, f, 1);
        if ((flags & 1) != 0 || av_frame_is_writable(f) != 0) { FrameProps(c, f); return 0; }
        var old = av_frame_alloc();
        av_frame_move_ref(old, f);
        int ret = ff_get_buffer(c, f, 1);
        if (ret >= 0) av_frame_copy(f, old);
        av_frame_unref(old);
        return ret;
    }

    public static AVFrame av_frame_alloc() => new();
    /// <summary>Clones that were freed, for the queues of audio encoders.</summary>
    [ThreadStatic] private static Stack<AVFrame>? t_clones;
    public static void av_frame_free(ref AVFrame f)
    {
        if (f is null) return;
        av_frame_unref(f);
        if (f.IsClone && (t_clones ??= new()).Count < 64) { f.IsClone = false; t_clones.Push(f); }
        f = null!;
    }
    public static void av_frame_unref(AVFrame f)
    {
        if (f is null) return;
        for (int i = 0; i < f.Buffers.Length; i++) { f.Buffers[i]?.Release(); f.Buffers[i] = null; }
        f.Reset();
    }
    public static int av_frame_ref(AVFrame d, AVFrame s)
    {
        (d.format, d.width, d.height, d.nb_samples) = (s.format, s.width, s.height, s.nb_samples);
        d.CopyProps(s);
        d.ch_layout.CopyFrom(s.ch_layout);
        d.Planes(s.data.A.Length);
        for (int i = 0; i < s.data.A.Length; i++) { d.data[i] = s.data[i]; d.Buffers[i] = s.Buffers[i]?.AddRef(); }
        d.linesize.CopyFrom(s.linesize);
        return 0;
    }
    public static int av_frame_replace(AVFrame d, AVFrame s) { av_frame_unref(d); return s.data[0].IsNull ? 0 : av_frame_ref(d, s); }
    public static AVFrame av_frame_clone(AVFrame s) 
    {
        var f = t_clones is { Count: > 0 } c ? c.Pop() : new AVFrame();
        av_frame_ref(f, s);
        f.IsClone = true;
        return f;
    }
    public static void av_frame_move_ref(AVFrame d, AVFrame s) { av_frame_ref(d, s); av_frame_unref(s); }
    public static int av_frame_is_writable(AVFrame f)
    {
        if (f.Buffers[0] is null) return 0;
        foreach (var b in f.Buffers) if (b is not null && !b.IsWritable) return 0;
        return 1;
    }
    public static int av_frame_copy_props(AVFrame d, AVFrame s) { d.CopyProps(s); return 0; }
    public static int av_frame_copy(AVFrame d, AVFrame s)
    {
        // A frame without a picture, such as the last frame after a broken key frame, is an error in C.
        if (d.format != s.format || d.width > 0 && (d.width < s.width || d.height < s.height || d.data[0].A is null || s.data[0].A is null)) return -22; // EINVAL
        if (s.width > 0) av_image_copy(d.data, d.linesize, s.data, s.linesize, s.format, s.width, s.height);
        else for (int p = 0; p < (((SampleFormat)s.format).IsPlanar ? s.ch_layout.nb_channels : 1); p++) memcpy(d.data[p], s.data[p], s.linesize[0]);
        return 0;
    }
    public static int av_frame_get_buffer(AVFrame f, int align)
    {
        if (f.width <= 0) { AllocSamples(null, f); return 0; }
        var d = PixelFormats.Get((PixelFormat)f.format); bool pal = d.Has(PixFmtFlags.Palette);
        for (int p = 0; p < (pal ? 1 : d.PlaneCount); p++)
        {
            f.linesize[p] = MathUtil.Align(d.LineSize(p, MathUtil.Align(f.width, 16)), 64);
            f.Buffers[p] = RefBuffer.Wrap(new byte[f.linesize[p] * (d.PlaneHeight(p, MathUtil.Align(f.height, 32)) + 1) + 128]);
            f.data[p] = new(f.Buffers[p]!.Array);
        }
        if (pal) { f.Buffers[1] = RefBuffer.Wrap(new byte[1024]); f.data[1] = new(f.Buffers[1]!.Array); f.linesize[1] = 4; }
        return 0;
    }
    public static int av_frame_make_writable(AVFrame f)
    {
        if (av_frame_is_writable(f) != 0) return 0;
        var t = new AVFrame { format = f.format, width = f.width, height = f.height, nb_samples = f.nb_samples };
        t.ch_layout.CopyFrom(f.ch_layout);
        av_frame_get_buffer(t, 0);
        av_frame_copy(t, f);
        t.CopyProps(f);
        av_frame_unref(f);
        av_frame_move_ref(f, t);
        return 0;
    }

    // ---- imgutils.h, pixdesc.h ----
    private static readonly Dictionary<int, AVPixFmtDescriptor> s_desc = [];
    public static AVPixFmtDescriptor av_pix_fmt_desc_get(int fmt)
    {
        lock (s_desc)
        {
            if (s_desc.TryGetValue(fmt, out var r)) return r;
            if (PixelFormats.TryGet((PixelFormat)fmt) is not { } d) return null!;
            r = new() { name = d.Name, nb_components = d.NbComponents, log2_chroma_w = d.Log2ChromaW, log2_chroma_h = d.Log2ChromaH, flags = (ulong)d.Flags };
            r.comp = SPtr<AVComponentDescriptor>.Of([.. d.Comp.Select(static c => new AVComponentDescriptor { plane = c.Plane, step = c.Step, offset = c.Offset, shift = c.Shift, depth = c.Depth }), .. new AVComponentDescriptor[Math.Max(0, 4 - d.Comp.Length)].Select(static _ => new AVComponentDescriptor())]);
            return s_desc[fmt] = r;
        }
    }
    public static int av_pix_fmt_get_chroma_sub_sample(int fmt, ref int h, ref int v) { var d = av_pix_fmt_desc_get(fmt); (h, v) = (d.log2_chroma_w, d.log2_chroma_h); return 0; }
    public static int av_get_bits_per_pixel(AVPixFmtDescriptor d) => PixelFormats.Get(PixelFormats.FromName(d.name)).BitsPerPixel;
    public static int av_image_get_linesize(int fmt, int width, int plane) => PixelFormats.Get((PixelFormat)fmt).LineSize(plane, width);
    public static int av_image_get_buffer_size(int fmt, int w, int h, int align)
    {
        if (av_image_check_size((uint)w, (uint)h, 0, null) < 0) return -22;
        var d = PixelFormats.Get((PixelFormat)fmt); int n = 0;
        for (int p = 0; p < d.PlaneCount; p++) n += MathUtil.Align(d.LineSize(p, w), align) * d.PlaneHeight(p, h);
        return n + (d.Has(PixFmtFlags.Palette) ? 1024 : 0);
    }
    public static int av_image_fill_arrays(SPtr<PU8> dst, PS32 ls, PU8 src, int fmt, int w, int h, int align)
    {
        var d = PixelFormats.Get((PixelFormat)fmt); int n = 0;
        for (int p = 0; p < 4; p++) { dst[p] = default; ls[p] = 0; }
        for (int p = 0; p < d.PlaneCount; p++) { ls[p] = MathUtil.Align(d.LineSize(p, w), align); dst[p] = src + n; n += ls[p] * d.PlaneHeight(p, h); }
        if (d.Has(PixFmtFlags.Palette)) { dst[1] = src + n; ls[1] = 4; n += 1024; }
        return n;
    }
    public static void av_image_copy_plane(PU8 d, int dl, PU8 s, int sl, int bytes, int h)
    {
        if (d.IsNull || s.IsNull) return;
        for (; h > 0; h--, d.O += dl, s.O += sl) memcpy(d, s, bytes);
    }
    public static void av_image_copy(SPtr<PU8> d, PS32 dl, SPtr<PU8> s, PS32 sl, int fmt, int w, int h)
    {
        var f = PixelFormats.Get((PixelFormat)fmt); bool pal = f.Has(PixFmtFlags.Palette);
        for (int p = 0; p < (pal ? 1 : f.PlaneCount); p++) av_image_copy_plane(d[p], dl[p], s[p], sl[p], f.LineSize(p, w), f.PlaneHeight(p, h));
        if (pal) memcpy(d[1], s[1], 1024);
    }
    public static void av_image_copy2(SPtr<PU8> d, PS32 dl, SPtr<PU8> s, PS32 sl, int fmt, int w, int h) => av_image_copy(d, dl, s, sl, fmt, w, h);
    public static int av_image_copy_to_buffer(PU8 dst, int size, SPtr<PU8> s, PS32 sl, int fmt, int w, int h, int align)
    {
        var f = PixelFormats.Get((PixelFormat)fmt); int n = av_image_get_buffer_size(fmt, w, h, align);
        if (size < n) return -22;
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int line = f.LineSize(p, w), rows = f.PlaneHeight(p, h);
            av_image_copy_plane(dst, MathUtil.Align(line, align), s[p], sl[p], line, rows);
            dst.O += MathUtil.Align(line, align) * rows;
        }
        if (f.Has(PixFmtFlags.Palette)) memcpy(dst, s[1], 1024);
        return n;
    }

    // ---- sample formats, channel layouts ----
    public static int av_get_bytes_per_sample(int f) => ((SampleFormat)f).BytesPerSample;
    public static int av_sample_fmt_is_planar(int f) => ((SampleFormat)f).IsPlanar ? 1 : 0;
    public static int av_get_planar_sample_fmt(int f) => (int)((SampleFormat)f).ToPlanar();
    public static void av_channel_layout_default(AVChannelLayout l, int n) => l.Set(ChannelLayout.Default(n));
    public static void av_channel_layout_uninit(AVChannelLayout l) => l.Clear();
    public static int av_channel_layout_copy(AVChannelLayout d, AVChannelLayout s) { d.CopyFrom(s); return 0; }
    public static int av_channel_layout_from_mask(AVChannelLayout l, ulong mask) { l.Set(ChannelLayout.FromMask(mask)); return 0; }
    public static int av_channel_layout_check(AVChannelLayout l) => l.nb_channels > 0 && (l.order != 1 || BitOperations.PopCount(l.u.mask) == l.nb_channels) ? 1 : 0;

    // ---- packets ----
    public static AVPacket av_packet_alloc() => new();
    public static void av_packet_free(ref AVPacket p) => p = null!;
    public static void av_packet_unref(AVPacket p)
    {
        if (p.Owned) CHeap.Return(p.data.A, p.data.O);
        p.Owned = false;
        (p.data, p.size, p.flags, p.stream_index, p.pts, p.dts, p.duration, p.pos, p.time_base, p.side_data, p.side_data_elems, p.Side, p.Owner) =
            (default, 0, 0, 0, FFConst.NoPts, FFConst.NoPts, 0, -1, new(0, 1), default, 0, null, null);
    }
    public static int av_new_packet(AVPacket p, int size)
    {
        if (size < 0 || size >= int.MaxValue - 64) return -22;
        if (p.Spare is not null && p.data.IsNull)
        {
            if (p.Spare.Length < size + 64) p.Spare = new byte[size + size / 4 + 1024];
            p.data = new(p.Spare);
            p.data.A.AsSpan(0, size + 64).Clear();
        }
        else p.data = PU8.Alloc(size);
        p.size = size;
        return 0;
    }
    public static void av_shrink_packet(AVPacket p, int size)
    {
        if (p.size <= size) return;
        p.size = size;
        p.data.A.AsSpan(p.data.O + size, Math.Min(64, p.data.A.Length - p.data.O - size)).Clear();
    }
    public static int av_grow_packet(AVPacket p, int by)
    {
        if ((uint)by > int.MaxValue - (p.size + 64)) return -12;
        if (p.data.IsNull || p.data.O + p.size + by + 64 > p.data.A.Length)
        {
            var d = new byte[p.size + by + 64 + Math.Min(p.size / 16, 1 << 20)];
            if (p.size > 0) p.data.Bytes(p.size).CopyTo(d);
            p.data = new(d);
        }
        p.size += by;
        p.data.A.AsSpan(p.data.O + p.size, 64).Clear();
        return 0;
    }
    public static int av_packet_make_refcounted(AVPacket p) => 0;
    public static int av_packet_make_writable(AVPacket p) { if (p.data.IsNull || p.Owned) return 0; var d = PU8.Alloc(p.size); memcpy(d, p.data, p.size); (p.data, p.Owned) = (d, true); return 0; }
    public static void av_packet_move_ref(AVPacket d, AVPacket s) { bool owned = s.Owned; av_packet_ref(d, s); d.Owned |= owned; av_packet_unref(s); }
    public static int av_packet_ref(AVPacket d, AVPacket s)
    {
        d.Owned = s.Owner is not null;
        if (d.Owned) { d.data = PU8.Alloc(s.size); memcpy(d.data, s.data, s.size); } else d.data = s.data;
        s.Owned = false; // shared from here on: left to the garbage collector
        d.size = s.size;
        return av_packet_copy_props(d, s);
    }
    public static int av_packet_copy_props(AVPacket d, AVPacket s)
    {
        (d.flags, d.stream_index, d.pts, d.dts, d.duration, d.pos, d.time_base, d.Side) = (s.flags, s.stream_index, s.pts, s.dts, s.duration, s.pos, s.time_base, s.Side is null ? null : [.. s.Side]);
        return 0;
    }
    public static PU8 av_packet_get_side_data(AVPacket p, int type, ref ulong size)
    {
        var d = p.Side?.Find(s => s.Type == type)?.Data;
        size = (ulong)(d?.Length ?? 0);
        return d is null ? default : new(d);
    }
    public static PU8 av_packet_get_side_data(AVPacket p, int type, object? _) { ulong s = 0; return av_packet_get_side_data(p, type, ref s); }
    public static PU8 av_packet_new_side_data(AVPacket p, int type, ulong size)
    {
        var d = new byte[size];
        int i = (p.Side ??= []).FindIndex(s => s.Type == type);
        if (i >= 0) p.Side[i] = new(type, d); else p.Side.Add(new(type, d));
        return new(d);
    }
    public static int av_packet_add_side_data(AVPacket p, int type, PU8 d, ulong size)
    {
        d.Bytes((int)size).CopyTo(av_packet_new_side_data(p, type, size).Bytes((int)size));
        return 0;
    }
    public static int ff_copy_palette(PU8 dst, AVPacket src, object? log)
    {
        ulong size = 0;
        var pal = av_packet_get_side_data(src, 0, ref size);
        if (pal.IsNull || size != 1024) return 0;
        memcpy(dst, pal, 1024);
        return 1;
    }

    public static int ff_get_encode_buffer(AVCodecContext c, AVPacket p, long size, int flags) => ff_alloc_packet(c, p, size);
    public static int ff_alloc_packet(AVCodecContext c, AVPacket p, long size)
    {
        if (size < 0 || size > int.MaxValue - 64) return -22;
        if (p.Target is { } t)
        {
            t.Alloc((int)size);
            p.data = new(t.Storage.Array, t.Storage.Offset);
        }
        else
        {
            if (p.data.IsNull || p.data.A.Length < size + 64) p.data = PU8.Alloc(size);
            p.data.O = 0;
        }
        p.size = (int)size;
        return 0;
    }
    public static int ff_side_data_set_encoder_stats(AVPacket p, int quality, PS64 err, int n, int pict) => 0;
}
