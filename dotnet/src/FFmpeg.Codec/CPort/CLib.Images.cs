// The library calls of image codecs and small video encoders, after libavcodec/decode.c, libavutil/frame.c, buffer.c and pixdesc.c (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec.CPort;

public abstract partial class CLib
{
    // ---- side data of frames ----
    public static AVFrameSideData av_frame_new_side_data(AVFrame f, int type, ulong size)
    {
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
        type is DisplayMatrix.FrameSideDataType or 15 /* ICC profile */ or Images.Exif.FrameSideDataType ? f.Side?.Find(s => s.type == type)! : null!;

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
        var p = new byte[1024];
        if (!Images.ImageUtil.SystematicPalette(p, (PixelFormat)fmt)) return -22;
        p.CopyTo(pal.Bytes(1024));
        return 0;
    }

    public static AVRational av_add_q(AVRational a, AVRational b) => (Rational)a + (Rational)b;
    public static AVRational av_sub_q(AVRational a, AVRational b) => (Rational)a - (Rational)b;
    public static int av_pix_fmt_count_planes(int f) => PixelFormats.Get((PixelFormat)f).PlaneCount;
    public static ulong av_cpu_max_align() => 64;
    public static int ff_encode_reordered_opaque(AVCodecContext c, AVPacket p, AVFrame f) => 0;
    public static void ff_put_string(PutBitContext pb, string s, int terminate)
    {
        foreach (char c in s) put_bits(pb, 8, c);
        if (terminate != 0) put_bits(pb, 8, 0);
    }

    // ---- libc and zlib ----
    public static int compress(PU8 dst, ref ulong len, PU8 src, ulong size) => compress2(dst, ref len, src, size, -1);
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
    /// <summary>sscanf for literals, white space, %d, %u and %f; the number of values read.</summary>
    private static int Scan(PS8 s, string f, Span<double> v)
    {
        string t = Str(s);
        int n = 0, i = 0;
        for (int k = 0; k < f.Length; k++)
        {
            if (char.IsWhiteSpace(f[k])) { while (i < t.Length && t[i] is ' ' or >= '\t' and <= '\r') i++; continue; }
            if (f[k] != '%') { if (i >= t.Length || t[i] != f[k]) return n; i++; continue; }
            char c = f[++k];
            while (i < t.Length && t[i] is ' ' or >= '\t' and <= '\r') i++;
            int a = i;
            if (i < t.Length && t[i] is '+' or '-') i++;
            int d = i;
            while (i < t.Length && char.IsAsciiDigit(t[i])) i++;
            if (c == 'f' && i < t.Length && t[i] == '.') { i++; while (i < t.Length && char.IsAsciiDigit(t[i])) i++; }
            if (!t.AsSpan(d, i - d).ContainsAnyInRange('0', '9')) return n;
            if (c == 'f' && i < t.Length && t[i] is 'e' or 'E')
            {
                int e = i + 1;
                if (e < t.Length && t[e] is '+' or '-') e++;
                int b = e;
                while (e < t.Length && char.IsAsciiDigit(t[e])) e++;
                if (e > b) i = e;
            }
            v[n++] = double.Parse(t.AsSpan(a, i - a), System.Globalization.CultureInfo.InvariantCulture);
        }
        return n;
    }
    private static int Int(double d) => d is >= int.MinValue and <= uint.MaxValue ? (int)(long)d : -1;
    protected static int sscanf(PS8 s, string f, ref float a) { Span<double> v = [0]; int n = Scan(s, f, v); if (n > 0) a = (float)v[0]; return n; }
    protected static int sscanf(PS8 s, string f, ref int a, ref int b)
    {
        Span<double> v = [0, 0];
        int n = Scan(s, f, v);
        if (n > 0) a = Int(v[0]);
        if (n > 1) b = Int(v[1]);
        return n;
    }
    protected static int sscanf(PS8 s, string f, ref int a, ref int b, ref int c, ref int d)
    {
        Span<double> v = [0, 0, 0, 0];
        int n = Scan(s, f, v);
        if (n > 0) a = Int(v[0]);
        if (n > 1) b = Int(v[1]);
        if (n > 2) c = Int(v[2]);
        if (n > 3) d = Int(v[3]);
        return n;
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
