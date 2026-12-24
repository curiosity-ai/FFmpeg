// Port of single functions of libavcodec/{utils,progressframe,huffman}.c, libavutil/{buffer,imgutils,lfg}.c, and calls to other decoders (LGPL-2.1-or-later).
#pragma warning disable CS8618
using FFmpeg.Util.Tx;
using FFmpeg.Util;

namespace FFmpeg.Codec.CPort;

public sealed class ProgressFrame : ICStruct<ProgressFrame>
{
    public AVFrame f;
    internal int[]? Refs;
    public void Clear() => (f, Refs) = (null!, null);
    public void CopyFrom(ProgressFrame o) => (f, Refs) = (o.f, o.Refs);
}

public abstract partial class CLib
{
    protected static int ok0<T>(T _) => 0;

    public static long ff_guess_coded_bitrate(AVCodecContext c)
    {
        var r = c.framerate;
        if (r.num == 0 || r.den == 0) r = new(c.time_base.den, c.time_base.num);
        if (r.num == 0 || r.den == 0) return 0;
        int bits = c.bits_per_coded_sample != 0 ? c.bits_per_coded_sample : PixelFormats.Get((PixelFormat)c.pix_fmt).BitsPerPixel;
        return (long)bits * c.width * c.height * r.num / r.den;
    }

    public static int av_image_alloc(SPtr<PU8> dst, PS32 ls, int w, int h, int fmt, int align)
    {
        var buf = PU8.Alloc(av_image_get_buffer_size(fmt, MathUtil.Align(w, 8), h, align));
        return av_image_fill_arrays(dst, ls, buf, fmt, w, h, align);
    }

    /// <summary>For RGB formats without alpha, where black is 0.</summary>
    public static int av_image_fill_black(SPtr<PU8> d, PS64 ls, int fmt, int range, int w, int h)
    {
        var f = PixelFormats.Get((PixelFormat)fmt);
        for (int p = 0; p < f.PlaneCount; p++)
            for (int y = 0; y < f.PlaneHeight(p, h); y++) memset(d[p] + (int)(y * ls[p]), 0, f.LineSize(p, w));
        return 0;
    }

    public static int av_get_bits_per_sample(int id) => FFmpeg.Codec.Pcm.AudioUtil.BitsPerSample((CodecId)id);
    // Frames only have the side data that a decoder reads back: the trimming (AV_FRAME_DATA_SKIP_SAMPLES).
    public static int ff_frame_new_side_data(AVCodecContext c, AVFrame f, int type, ulong size, ref AVFrameSideData sd) { sd = null!; return 0; }
    public static void av_display_rotation_set(PS32 m, double angle) { }
    public static void av_display_matrix_flip(PS32 m, int h, int v) { }
    private const int SkipSamples = 9;
    public static AVFrameSideData av_frame_get_side_data(AVFrame f, int type) => type == SkipSamples && f.Trim is { } t ? new() { data = new(t), size = (ulong)t.Length, type = type } : null!;
    public static AVFrameSideData av_frame_new_side_data(AVFrame f, int type, ulong size)
    {
        if (type != SkipSamples) return null!;
        f.Trim = new byte[size];
        return av_frame_get_side_data(f, type);
    }
    public static void av_frame_remove_side_data(AVFrame f, int type) { if (type == SkipSamples) f.Trim = null; }

    // ---- progressframe.h: one thread, so there is nothing to wait for ----
    public static int ff_progress_frame_get_buffer(AVCodecContext c, ProgressFrame p, int flags)
    {
        p.f = new(); p.Refs = [1];
        int r = ff_get_buffer(c, p.f, flags);
        if (r < 0) p.Clear();
        return r;
    }
    public static void ff_progress_frame_ref(ProgressFrame d, ProgressFrame s) { (d.f, d.Refs) = (s.f, s.Refs); d.Refs![0]++; }
    public static void ff_progress_frame_unref(ProgressFrame p)
    {
        if (p.Refs is not null && --p.Refs[0] == 0) av_frame_unref(p.f);
        p.Clear();
    }
    public static void ff_progress_frame_report(ProgressFrame p, int n) { }
    public static void ff_progress_frame_await(ProgressFrame p, int n) { }

    // ---- other decoders ----
    public static AVCodecContext avcodec_alloc_context3(AVCodec c) => new() { codec = c };
    public static int avcodec_open2(AVCodecContext c, AVCodec? codec, object? opts)
    {
        var par = new CodecParameters { CodecType = MediaType.Video, CodecId = (CodecId)c.codec.id, Width = c.width, Height = c.height, CodecTag = c.codec_tag };
        if (c.codec.type == 1) (par.CodecType, par.SampleRate, par.BlockAlign, par.SampleFormat, par.ChannelLayout) = (MediaType.Audio, c.sample_rate, c.block_align, (SampleFormat)c.sample_fmt, c.ch_layout.Layout);
        if (c.extradata_size > 0) par.ExtraData = c.extradata.Bytes(c.extradata_size).ToArray();
        c.Inner = CodecRegistry.CreateDecoder(par, c.InnerOptions ?? new());
        if (c.codec.type == 1 && c.Inner.Par is { SampleFormat: not SampleFormat.None } o)
        {
            (c.sample_fmt, c.sample_rate) = ((int)o.SampleFormat, o.SampleRate);
            c.ch_layout.Set(o.ChannelLayout);
        }
        return 0;
    }
    public static void avcodec_free_context(ref AVCodecContext c) { c?.Inner?.Dispose(); c = null!; }
    public static void avcodec_flush_buffers(AVCodecContext c) { c.InnerEof = false; c.Inner?.Flush(); }
    public static int avcodec_send_packet(AVCodecContext c, AVPacket? p)
    {
        try
        {
            if (p is null || p.size == 0) { c.InnerEof = true; c.Inner!.SendEof(); return 0; }
            using var q = new Packet();
            p.data.Bytes(p.size).CopyTo(q.Alloc(p.size));
            (q.Pts, q.Dts, q.Duration, q.Flags) = (p.pts, p.dts, p.duration, (PacketFlags)p.flags);
            c.Inner!.Send(q);
            return 0;
        }
        catch (FFmpegException) { return -1094995529; }
    }
    public static int avcodec_receive_frame(AVCodecContext c, AVFrame a)
    {
        av_frame_unref(a);
        var f = c.InnerFrame ??= new();
        try { if (!c.Inner!.TryReceive(f)) return c.InnerEof ? -541478725 : -11; }
        catch (FFmpegException) { return -1094995529; }
        (a.width, a.height, a.format, a.pict_type, a.pts, a.pkt_dts, a.duration, a.sample_aspect_ratio) = (f.Width, f.Height, (int)f.PixelFormat, (int)f.PictureType, f.Pts, f.PktDts, f.Duration, f.SampleAspectRatio);
        (a.color_range, a.color_primaries, a.color_trc, a.colorspace, a.chroma_location, a.flags, a.repeat_pict) = ((int)f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation, (int)f.Flags, f.RepeatPict);
        if (c.codec.type == 1)
        {
            (a.nb_samples, a.format, a.sample_rate) = (f.SampleCount, (int)f.SampleFormat, f.SampleRate);
            a.ch_layout.Set(f.ChannelLayout);
            (c.sample_fmt, c.sample_rate) = (a.format, a.sample_rate);
            c.ch_layout.Set(f.ChannelLayout);
            a.Planes(f.PlaneCount);
        }
        for (int i = 0; i < f.PlaneCount && (i < 4 || c.codec.type == 1); i++)
        {
            ref var p = ref f.Planes[i];
            (a.Buffers[i], a.data[i]) = (p.Buffer!.AddRef(), new(p.Buffer.Array, p.Offset));
            if (i < 8) a.linesize[i] = p.Stride;
        }
        (c.width, c.height, c.pix_fmt) = (f.Width, f.Height, (int)f.PixelFormat);
        var q = c.Inner!.Par;
        (c.sample_aspect_ratio, c.has_b_frames, c.colorspace, c.color_range, c.color_trc, c.color_primaries, c.chroma_sample_location, c.bit_rate) =
            (q.SampleAspectRatio, q.VideoDelay, q.ColorSpace, (int)q.ColorRange, q.ColorTransfer, q.ColorPrimaries, q.ChromaLocation, q.BitRate);
        f.Unref();
        return 0;
    }
}
public sealed class AVFrameSideData { public PU8 data; public ulong size; public int type; }

public partial class Dsp
{
    /// <summary>ff_huff_build_tree with a comparison that is a total order, so that the sort is unambiguous.</summary>
    public int ff_huff_build_tree(object? log, VLC vlc, int nb_codes, int nb_bits, SPtr<Node> nodes, Func<object, object, int> cmp, int flags)
    {
        long sum = 0;
        for (int i = 0; i < nb_codes; i++) { nodes[i].sym = (short)i; nodes[i].n0 = -2; sum += nodes[i].count; }
        if (sum >> 31 != 0) return -1;
        nodes.A.AsSpan(nodes.O, nb_codes).Sort((a, b) => cmp(a, b));
        int cur = nb_codes;
        nodes[nb_codes * 2 - 1].count = 0;
        for (int i = 0; i < nb_codes * 2 - 1; i += 2)
        {
            uint count = nodes[i].count + nodes[i + 1].count;
            int j;
            for (j = cur; j > i + 2; j--)
            {
                if (count > nodes[j - 1].count || count == nodes[j - 1].count && (flags & 1) == 0) break;
                nodes[j].CopyFrom(nodes[j - 1]);
            }
            (nodes[j].sym, nodes[j].count, nodes[j].n0) = (-1, count, (short)i);
            cur++;
        }
        return build_huff_tree(vlc, nodes, nb_codes * 2 - 2, flags, nb_bits, log) < 0 ? -1 : 0;
    }
}

public abstract partial class CLib
{
    // ---- buffer.h: data of translated code is garbage collected ----
    public static AVBufferRef av_buffer_alloc(ulong size) => new() { data = PU8.Alloc((long)size), size = size };
    public static AVBufferRef av_buffer_allocz(ulong size) => av_buffer_alloc(size);
    public static AVBufferRef av_buffer_ref(AVBufferRef b) => new() { data = b.data, size = b.size };
    public static void av_buffer_unref(ref AVBufferRef b) => b = null!;
    public static int av_buffer_replace(ref AVBufferRef d, AVBufferRef s) { d = s is null ? null! : av_buffer_ref(s); return 0; }

}
public sealed class AVClass { }
public abstract partial class CLib
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] protected static int imin(int a, int b) => Math.Min(a, b);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] protected static int imax(int a, int b) => Math.Max(a, b);
    protected static uint imin(uint a, uint b) => Math.Min(a, b);
    protected static uint imax(uint a, uint b) => Math.Max(a, b);
    protected static long imin(long a, long b) => Math.Min(a, b);
    protected static long imax(long a, long b) => Math.Max(a, b);
    protected static ulong imin(ulong a, ulong b) => Math.Min(a, b);
    protected static ulong imax(ulong a, ulong b) => Math.Max(a, b);

    /// <summary>(int16_t **)p and the like.</summary>
    protected static SPtr<PS16> ptrs_PS16(SPtr<PU8> p) { var r = SPtr<PS16>.New(p.A.Length); for (int i = 0; i < p.A.Length; i++) r.A[i] = p.A[i].S16(); r.O = p.O; return r; }
    protected static SPtr<PS32> ptrs_PS32(SPtr<PU8> p) { var r = SPtr<PS32>.New(p.A.Length); for (int i = 0; i < p.A.Length; i++) r.A[i] = p.A[i].S32(); r.O = p.O; return r; }
    protected static SPtr<PU16> ptrs_PU16(SPtr<PU8> p) { var r = SPtr<PU16>.New(p.A.Length); for (int i = 0; i < p.A.Length; i++) r.A[i] = p.A[i].U16(); r.O = p.O; return r; }
    protected static SPtr<PF32> ptrs_PF32(SPtr<PU8> p) { var r = SPtr<PF32>.New(p.A.Length); for (int i = 0; i < p.A.Length; i++) r.A[i] = p.A[i].F32(); r.O = p.O; return r; }

    public static int ff_decode_get_packet(AVCodecContext c, AVPacket p)
    {
        var i = c.Queued;
        if (i.size == 0) return c.InnerEof ? -541478725 : -11;
        av_packet_move_ref(p, i);
        return 0;
    }

    public static int ff_encode_alloc_frame(AVCodecContext c, AVFrame f)
    {
        f.format = c.pix_fmt;
        if (f.width <= 0 || f.height <= 0) (f.width, f.height) = (c.width, c.height);
        return av_frame_get_buffer(f, 0);
    }

    public static double ldexp(double x, int e) => Math.ScaleB(x, e);
    public static double frexp(double x, ref int e)
    {
        if (x == 0 || !double.IsFinite(x)) { e = 0; return x; }
        e = Math.ILogB(x) + 1;
        return Math.ScaleB(x, -e);
    }
    public static float ldexpf(float x, int e) => (float)Math.ScaleB((double)x, e);
    public static readonly PU8 ff_log2_tab = PU8.Of([.. Enumerable.Range(0, 256).Select(static i => (byte)(i == 0 ? 0 : System.Numerics.BitOperations.Log2((uint)i)))]);

    private static FFCodec Other(CodecId id) => new() { p = new() { id = (int)id, name = id.ToString() } };
    public static readonly FFCodec ff_h264_decoder = Other(CodecId.H264), ff_hevc_decoder = Other(CodecId.Hevc), ff_mjpeg_decoder = Other(CodecId.Mjpeg);

    /// <summary>qsort of bytes where equal elements are identical, so that the algorithm does not matter.</summary>
    public static void qsort(PU8 p, ulong n, ulong size, Func<PU8, PU8, int> cmp)
    {
        PU8 a = PU8.New(1), b = PU8.New(1);
        var v = new byte[n];
        for (int i = 0; i < v.Length; i++) v[i] = p[i];
        Array.Sort(v, (x, y) => { a.V = x; b.V = y; return cmp(a, b); });
        for (int i = 0; i < v.Length; i++) p[i] = v[i];
    }

    public static long llabs(long v) => v < 0 ? -v : v;
    /// <summary>av_lfg_init</summary>
    public static void av_lfg_init(AVLFG c, uint seed)
    {
        var tmp = new byte[16];
        for (int i = 8; i < 64; i += 4)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(tmp, seed);
            tmp[4] = (byte)i;
            tmp = System.Security.Cryptography.MD5.HashData(tmp);
            for (int j = 0; j < 4; j++) c.state[i + j] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(tmp.AsSpan(j * 4));
        }
        c.index = 0;
    }
    public static uint av_lfg_get(AVLFG c) { uint a = c.state[c.index & 63] = c.state[(c.index - 24) & 63] + c.state[(c.index - 55) & 63]; c.index++; return a; }

    public static int av_lfg_init_from_data(AVLFG c, PU8 data, uint length)
    {
        c.index = 0;
        var t = av_crc_get_table(3);
        uint crc = 1, beg = 0;
        for (uint s = 0; s < 64; s++)
        {
            uint end = (s + 1) * length / 64;
            c.state[(int)s] = crc = av_crc(t, crc, data + (int)beg, end - beg);
            beg = end;
        }
        return 0;
    }

    private static readonly PU32[] s_crc = new PU32[8];
    /// <summary>av_crc_get_table; the tables hold byte-swapped values, except the _LE ones.</summary>
    public static PU32 av_crc_get_table(int id)
    {
        if (!s_crc[id].IsNull) return s_crc[id];
        var (le, bits, poly) = id switch
        {
            0 => (false, 8, 0x07u), 1 => (false, 16, 0x8005u), 2 => (false, 16, 0x1021u), 3 => (false, 32, 0x04C11DB7u), 4 => (true, 32, 0xEDB88320u),
            5 => (true, 16, 0xA001u), 6 => (false, 24, 0x864CFBu), _ => (false, 8, 0x1Du),
        };
        var t = PU32.New(256);
        for (uint i = 0; i < 256; i++)
        {
            uint c = le ? i : i << 24;
            for (int j = 0; j < 8; j++) c = le ? (c >> 1) ^ (poly & (0u - (c & 1))) : (c << 1) ^ (poly << (32 - bits) & (uint)((int)c >> 31));
            t[(int)i] = le ? c : System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(c);
        }
        return s_crc[id] = t;
    }
    public static uint av_crc(PU32 t, uint crc, PU8 p, ulong n) { for (ulong i = 0; i < n; i++) crc = t[(int)((byte)crc ^ p[(int)i])] ^ (crc >> 8); return crc; }
}
public sealed class AVLFG { public PU32 state = PU32.New(64); public int index; public void Clear() { state.Clear(64); index = 0; } public void CopyFrom(AVLFG o) { state.CopyFrom(o.state); index = o.index; } }
