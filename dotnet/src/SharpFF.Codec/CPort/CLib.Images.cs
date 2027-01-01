// The library calls of image codecs and small video encoders, after libavcodec/decode.c, libavutil/frame.c, buffer.c and pixdesc.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal abstract partial class CLib
{
    // ---- side data of frames ----
    private const int SkipSamples = 9;
    public static AVFrameSideData av_frame_new_side_data(AVFrame f, int type, ulong size)
    {
        if (type == SkipSamples)
        {
            f.Trim = new byte[size];
            return av_frame_get_side_data(f, type);
        }
        var sd = new AVFrameSideData { type = type, size = size, data = new(new byte[size]) };
        (f.Side ??= []).Add(sd);
        return sd;
    }
    public static int ff_frame_new_side_data(AVCodecContext c, AVFrame f, int type, ulong size, ref AVFrameSideData sd) { sd = av_frame_new_side_data(f, type, size); return 0; }
    public static int ff_frame_new_side_data(AVCodecContext c, AVFrame f, int type, ulong size, object? _) { av_frame_new_side_data(f, type, size); return 0; }
    public static int ff_frame_new_side_data_from_buf(AVCodecContext c, AVFrame f, int type, ref AVBufferRef buf)
    {
        buf.data.Bytes((int)buf.size).CopyTo(av_frame_new_side_data(f, type, buf.size).data.A);
        buf = null!;
        return 0;
    }
    /// <summary>Only the types whose data are bytes: the port keeps no C structs in frames.</summary>
    public static AVFrameSideData av_frame_get_side_data(AVFrame f, int type) =>
        type == SkipSamples ? f.Trim is { } t ? new() { data = new(t), size = (ulong)t.Length, type = type } : null! :
        type is DisplayMatrix.FrameSideDataType or 15 /* ICC profile */ or Images.Exif.FrameSideDataType ? f.Side?.Find(s => s.type == type)! : null!;

    /// <summary>The chunks of APNG for side data that are structs in C: Images/PngEncoder.cs.</summary>
    public static int c2cs_side_chunk(AVFrame f, int type, PU8 buf) => f.Source is { } src ? Images.PngEncoder.SideChunk(src, type, buf.Bytes(24)) : 0;
    /// <summary>The "name" entry of the metadata.</summary>
    public static AVDictionaryEntry c2cs_profile_name(AVFrameSideData sd) =>
        sd.Name is { Length: > 0 } n ? new() { value = new([.. System.Text.Encoding.Latin1.GetBytes(n), 0]) } : null!;

    public static void av_frame_remove_side_data(AVFrame f, int type) { if (type == SkipSamples) f.Trim = null; else f.Side?.RemoveAll(s => s.type == type); }

    /// <summary>av_exif_matrix_to_orientation</summary>
    public static int av_exif_matrix_to_orientation(PS32 m)
    {
        for (int i = 1; i <= 8; i++)
        {
            var d = i == 1 ? DisplayMatrix.Create(0, false, false) : DisplayMatrix.FromExif(i);
            if (d is null) continue;
            bool same = true;
            for (int j = 0; j < 9 && same; j++) same = Math.Sign(DisplayMatrix.At(d, j)) == Math.Sign(m[j]);
            if (same) return i;
        }
        return 0;
    }
    public static int av_exif_orientation_to_matrix(PS32 m, int orientation)
    {
        if (DisplayMatrix.FromExif(orientation) is not { } d) return -22;
        for (int j = 0; j < 9; j++) m[j] = DisplayMatrix.At(d, j);
        return 0;
    }
    public static int ff_exif_get_buffer(AVCodecContext c, AVFrame f, ref AVBufferRef b, int mode)
    {
        b = null!;
        if (f.Source is { } s && Images.Exif.ForFrame(s) is { } d) b = new() { data = new(d), size = (ulong)d.Length };
        return 0;
    }

    // ---- hardware decoding does not exist here ----
    /// <summary>The software format is the last one.</summary>
    public static int ff_get_format(AVCodecContext c, PS32 fmt)
    {
        int i = 0;
        while (fmt[i + 1] != -1) i++;
        return fmt[i];
    }
    public static int ff_hwaccel_frame_priv_alloc<T>(AVCodecContext c, ref T p) => 0;
    public static void av_refstruct_unref<T>(ref T p) => p = default!;

    public static AVBufferRef av_buffer_create(PU8 data, ulong size, object? free, object? opaque, int flags) => new() { data = data, size = size };
    public static int avpriv_set_systematic_pal2(PU32 pal, int fmt)
    {
        Span<uint> p = stackalloc uint[256];
        if (!Images.ImageUtil.SystematicPalette(p, (PixelFormat)fmt)) return -22;
        for (int i = 0; i < 256; i++) pal[i] = p[i];
        return 0;
    }

    /// <summary>AV_QSORT: the order of equal elements is part of what it does.</summary>
    protected static void AvQsort<T>(SPtr<T> p, int num, Func<object, object, int> cmp) where T : class
    {
        var a = p.A.AsSpan(p.O, num);
        Span<(int, int)> stack = stackalloc (int, int)[64];
        int sp = 1;
        stack[0] = (0, num - 1);
        while (sp > 0)
        {
            var (start, end) = stack[--sp];
            while (start < end)
            {
                if (start >= end - 1)
                {
                    if (Compare(a[start], a[end]) > 0) (a[start], a[end]) = (a[end], a[start]);
                    break;
                }
                bool check = false;
                int right = end - 2, left = start + 1, mid = start + (end - start >> 1);
                if (Compare(a[start], a[end]) > 0)
                {
                    if (Compare(a[end], a[mid]) > 0) (a[start], a[mid]) = (a[mid], a[start]); else (a[start], a[end]) = (a[end], a[start]);
                }
                else if (Compare(a[start], a[mid]) > 0) (a[start], a[mid]) = (a[mid], a[start]);
                else check = true;
                if (Compare(a[mid], a[end]) > 0) { (a[mid], a[end]) = (a[end], a[mid]); check = false; }
                if (start == end - 2) break;
                (a[end - 1], a[mid]) = (a[mid], a[end - 1]);
                while (left <= right)
                {
                    while (left <= right && Compare(a[left], a[end - 1]) < 0) left++;
                    while (left <= right && Compare(a[right], a[end - 1]) > 0) right--;
                    if (left <= right) { (a[left], a[right]) = (a[right], a[left]); left++; right--; }
                }
                (a[end - 1], a[left]) = (a[left], a[end - 1]);
                if (check && (mid == left - 1 || mid == left))
                {
                    mid = start;
                    while (mid < end && Compare(a[mid], a[mid + 1]) <= 0) mid++;
                    if (mid == end) break;
                }
                if (end - left < left - start) { stack[sp++] = (start, right); start = left + 1; }
                else { stack[sp++] = (left + 1, end); end = right; }
            }
        }

        int Compare(in Cell<T> x, in Cell<T> y) => cmp(x.Value, y.Value);
    }

    public static AVRational av_add_q(AVRational a, AVRational b) => (Rational)a + (Rational)b;
    public static AVRational av_sub_q(AVRational a, AVRational b) => (Rational)a - (Rational)b;
    public static int av_pix_fmt_count_planes(int f) => PixelFormats.Get((PixelFormat)f).PlaneCount;
    public static int av_pix_fmt_get_chroma_sub_sample(int f, PS32 h, PS32 v) { int a = 0, b = 0, r = av_pix_fmt_get_chroma_sub_sample(f, ref a, ref b); (h.V, v.V) = (a, b); return r; }
    public static int av_codec_is_encoder(AVCodec c) => c.IsEncoder ? 1 : 0;
    public static ulong av_cpu_max_align() => 64;
    public static int ff_encode_reordered_opaque(AVCodecContext c, AVPacket p, AVFrame f) => 0;
    public static void ff_put_string(PutBitContext pb, PS8 s, int terminate)
    {
        foreach (char c in Str(s)) put_bits(pb, 8, c);
        if (terminate != 0) put_bits(pb, 8, 0);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static void put_bits_le(PutBitContext s, int n, ulong value)
    {
        ulong b = s.bit_buf | value << (64 - s.bit_left);
        if (n >= s.bit_left)
        {
            if (s.buf_end.O - s.buf_ptr.O >= 8) { AV_WL64(s.buf_ptr, b); s.buf_ptr.O += 8; }
            b = s.bit_left == 64 ? 0 : value >> s.bit_left;
            s.bit_left += 64;
        }
        s.bit_left -= n;
        s.bit_buf = b;
    }
    public static void flush_put_bits_le(PutBitContext s)
    {
        while (s.bit_left < 64) { s.buf_ptr.Put((byte)s.bit_buf); s.bit_buf >>= 8; s.bit_left += 8; }
        (s.bit_left, s.bit_buf) = (64, 0);
    }
    public static void ff_put_string(PutBitContext pb, string s, int terminate) => ff_put_string(pb, S(s), terminate);

    // ---- libc and zlib ----
    public static int compress(PU8 dst, ref ulong len, PU8 src, ulong size) => compress2(dst, ref len, src, size, -1);
    public static int strncmp(PS8 a, PS8 b, ulong n) => strncmp(a, Str(b), n);
    public static PU8 memchr(PU8 p, int c, ulong n) { int i = p.Bytes((int)n).IndexOf((byte)c); return i < 0 ? default : p + i; }
    public static double fmax(double a, double b) => a > b ? a : b;
    public static double log10(double x) => Math.Log10(x);
    public static float floorf(float x) => MathF.Floor(x);
    public static float frexpf(float x, ref int e)
    {
        if (x == 0 || !float.IsFinite(x)) { e = 0; return x; }
        e = MathF.ILogB(x) + 1;
        return MathF.ScaleB(x, -e);
    }
    public static ulong __builtin_constant_p<T>(T x) => 0;
    public static ulong strcspn(PS8 s, string reject)
    {
        int n = 0;
        while (s[n] != 0 && !reject.Contains((char)(byte)s[n])) n++;
        return (ulong)n;
    }
    public static PS8 strncpy(PS8 d, PS8 s, ulong n)
    {
        bool end = false;
        for (int i = 0; i < (int)n; i++) { if (!end) d[i] = s[i]; else d[i] = 0; end |= d[i] == 0; }
        return d;
    }
    public static PS8 av_strtok(PS8 s, string delim, ref PS8 save)
    {
        if (s.IsNull) s = save;
        if (s.IsNull) return default;
        while (s.V != 0 && delim.Contains((char)(byte)s.V)) s++;
        if (s.V == 0) { save = default; return default; }
        var start = s;
        while (s.V != 0 && !delim.Contains((char)(byte)s.V)) s++;
        if (s.V == 0) save = default; else { s.V = 0; save = s + 1; }
        return start;
    }
}
