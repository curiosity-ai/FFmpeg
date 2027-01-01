// Port of libavformat/img2.c and the probe functions of img2dec.c, apngdec.c, gifdec.c and rawdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;

namespace SharpFF.Format.Images;

internal static class ImageProbes
{
    private const int Ext = 50, Retry = 25, Max = 100;

    /// <summary>ff_img_tags.</summary>
    private static readonly (CodecId Id, string Ext)[] s_tags =
    [
        (CodecId.Mjpeg, "jpeg"), (CodecId.Mjpeg, "jpg"), (CodecId.Mjpeg, "jps"), (CodecId.Mjpeg, "mpo"), (CodecId.Ljpeg, "ljpg"),
        (CodecId.Jpegls, "jls"), (CodecId.Png, "png"), (CodecId.Png, "pns"), (CodecId.Png, "mng"), (CodecId.Ppm, "ppm"), (CodecId.Ppm, "pnm"),
        (CodecId.Pgm, "pgm"), (CodecId.Pgmyuv, "pgmyuv"), (CodecId.Pbm, "pbm"), (CodecId.Pam, "pam"), (CodecId.Pfm, "pfm"), (CodecId.Phm, "phm"),
        (CodecId.Cri, "cri"), (CodecId.Alias_pix, "pix"), (CodecId.Dds, "dds"), (CodecId.Mpeg1video, "mpg1-img"), (CodecId.Mpeg2video, "mpg2-img"),
        (CodecId.Mpeg4, "mpg4-img"), (CodecId.Rawvideo, "y"), (CodecId.Rawvideo, "raw"), (CodecId.Bmp, "bmp"), (CodecId.Targa, "tga"),
        (CodecId.Tiff, "tiff"), (CodecId.Tiff, "tif"), (CodecId.Tiff, "dng"), (CodecId.Rw2, "rw2"), (CodecId.Sgi, "sgi"), (CodecId.Ptx, "ptx"),
        (CodecId.Photocd, "pcd"), (CodecId.Pcx, "pcx"), (CodecId.Qdraw, "pic"), (CodecId.Qdraw, "pct"), (CodecId.Qdraw, "pict"),
        (CodecId.Sunrast, "sun"), (CodecId.Sunrast, "ras"), (CodecId.Sunrast, "rs"), (CodecId.Sunrast, "im1"), (CodecId.Sunrast, "im8"),
        (CodecId.Sunrast, "im24"), (CodecId.Sunrast, "im32"), (CodecId.Sunrast, "sunras"), (CodecId.Svg, "svg"), (CodecId.Svg, "svgz"),
        (CodecId.Jpeg2000, "j2c"), (CodecId.Jpeg2000, "jp2"), (CodecId.Jpeg2000, "jpc"), (CodecId.Jpeg2000, "j2k"), (CodecId.Dpx, "dpx"),
        (CodecId.Exr, "exr"), (CodecId.Pictor, "pic"), (CodecId.V210x, "yuv10"), (CodecId.Webp, "webp"), (CodecId.Xbm, "xbm"), (CodecId.Xpm, "xpm"),
        (CodecId.Xface, "xface"), (CodecId.Xwd, "xwd"), (CodecId.Gem, "img"), (CodecId.Gem, "ximg"), (CodecId.Gem, "timg"), (CodecId.Vbn, "vbn"),
        (CodecId.Jpegxl, "jxl"), (CodecId.Jpegxs, "jxs"), (CodecId.Qoi, "qoi"), (CodecId.Hdr, "hdr"), (CodecId.Wbmp, "wbmp"),
    ];

    public static readonly string Extensions = string.Join(',', s_tags.Select(static t => t.Ext));

    /// <summary>ff_guess_image2_codec.</summary>
    public static CodecId Guess(string url)
    {
        int dot = url.LastIndexOf('.');
        if (dot < 0) return CodecId.None;
        foreach (var (id, ext) in s_tags) if (url.AsSpan(dot + 1).Equals(ext, StringComparison.OrdinalIgnoreCase)) return id;
        return CodecId.None;
    }

    /// <summary>img_read_probe.</summary>
    public static int Image2(ReadOnlySpan<byte> d, string url)
    {
        if (Guess(url) == CodecId.None) return 0;
        if (Image2Demuxer.FrameFileName(url, 1, false) is not null) return Max;
        if (url.AsSpan().IndexOfAny("*?{") >= 0) return Ext + 2;
        return d.Length == 0 ? 0 : Path.GetExtension(url).ToLowerInvariant() is ".raw" or ".gif" ? 5 : Ext;
    }

    // Reads past the end yield zeros (AVPROBE_PADDING_SIZE).
    private static int B(ReadOnlySpan<byte> d, long i) => i < d.Length ? d[(int)i] : 0;
    private static int BE16(ReadOnlySpan<byte> d, long i) => B(d, i) << 8 | B(d, i + 1);
    private static uint BE32(ReadOnlySpan<byte> d, long i) => (uint)BE16(d, i) << 16 | (uint)BE16(d, i + 2);
    private static ulong BE64(ReadOnlySpan<byte> d, long i) => (ulong)BE32(d, i) << 32 | BE32(d, i + 4);
    private static uint LE32(ReadOnlySpan<byte> d, long i) => BinaryPrimitives.ReverseEndianness(BE32(d, i));

    public static int Bmp(ReadOnlySpan<byte> d)
    {
        if (BE16(d, 0) != 0x424d || LE32(d, 14) is < 12 or > 255) return 0;
        return BE32(d, 6) == 0 ? Ext + 1 : Ext / 4;
    }

    public static int Jpeg(ReadOnlySpan<byte> d)
    {
        if (BE16(d, 0) != 0xFFD8 || BE32(d, 0) == 0xFFD8FFF7) return 0;
        var b = d[2..];
        int state = 0xD8, header = 0;
        for (int i = 0; i < d.Length - 3; i++)
        {
            if (B(b, i) != 0xFF) continue;
            int c = B(b, i + 1);
            switch (c)
            {
                case 0xD8: return 0;
                case 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7:
                    i += BE16(b, i + 2) + 1;
                    if (state != 0xD8) return 0;
                    state = 0xC0;
                    break;
                case 0xDA:
                    i += BE16(b, i + 2) + 1;
                    if (state is not (0xC0 or 0xDA)) return 0;
                    state = 0xDA;
                    break;
                case 0xD9:
                    if (state != 0xDA) return 0;
                    state = 0xD9;
                    break;
                case >= 0xE0 and <= 0xEF or 0xDB or 0xFE:
                    if (c == 0xE0 && BE32(b, i + 4) == 0x4A464946 || c == 0xE1 && BE32(b, i + 4) == 0x45786966) header = 1;
                    i += BE16(b, i + 2) + 1;
                    break;
                default:
                    if (c is > 1 and < 0xC0 or 0xC8) return 0;
                    break;
            }
        }
        return state == 0xD9 ? Ext + 1 : state == 0xDA ? Ext / 2 + header : Ext / 8 + 1;
    }

    public static int JpegLs(ReadOnlySpan<byte> d) => BE32(d, 0) == 0xffd8fff7 ? Ext + 1 : 0;

    public static int Png(ReadOnlySpan<byte> d)
    {
        const ulong sig = 0x89504e470d0a1a0a;
        if (BE64(d, 0) != sig) return 0;
        int pos = 8, size = d.Length;
        while (size - pos >= 12)
        {
            uint len = BE32(d, pos), tag = BE32(d, pos + 4);
            if (len > (uint)(size - pos - 12)) break;
            pos += 12 + (int)len;
            if (tag != 0x49454E44) continue;
            int n = Math.Min(size - pos, 8);
            if (n != 0 && (BE64(d, pos) ^ sig) >> (64 - 8 * n) != 0) return Retry;
            pos += n;
        }
        return Max - 1;
    }

    public static int Apng(ReadOnlySpan<byte> d)
    {
        if (BE64(d, 0) != 0x89504e470d0a1a0a) return 0;
        long pos = 8;
        int state = 0;
        while (true)
        {
            if (d.Length - pos < 8) return DemuxerInfo.Undecided;
            uint len = BE32(d, pos), tag = BE32(d, pos + 4);
            if (len > 0x7fffffff) return 0;
            pos += 8;
            if (tag != 0x49444154 && len + 4 > (uint)(d.Length - pos))
                return (tag & 0x20000000) != 0 || tag == 0x504C5445 ? DemuxerInfo.Undecided : 0; // ancillary chunks and PLTE may be large
            switch (tag)
            {
                case 0x49484452:
                    if (len != 13 || BE32(d, pos) is 0 or > int.MaxValue || BE32(d, pos + 4) is 0 or > int.MaxValue || (BE32(d, pos) + 128UL) * 8 * (BE32(d, pos + 4) + 128UL) >= int.MaxValue) return 0;
                    state++;
                    break;
                case 0x6163544C:
                    if (state != 1 || len != 8 || BE32(d, pos) == 0) return 0;
                    state++;
                    break;
                case 0x49444154: return state == 2 ? Max : 0;
            }
            pos += len + 4L;
        }
    }

    public static int Tiff(ReadOnlySpan<byte> d) => BE32(d, 0) is 0x49492a00 or 0x4D4D002a ? Ext + 1 : 0;
    public static int Webp(ReadOnlySpan<byte> d) => BE32(d, 0) == 0x52494646 && BE32(d, 8) == 0x57454250 ? Max - 1 : 0;

    private static int Pnm(ReadOnlySpan<byte> d, char a, char b)
    {
        if (B(d, 0) != 'P' || B(d, 1) != a && B(d, 1) != b) return 0;
        int i = 2;
        while (B(d, i) == '\r') i++;
        return B(d, i) == '\n' && B(d, i + 1) is '#' or >= '0' and <= '9' ? Ext + 2 : 0;
    }

    public static int Pbm(ReadOnlySpan<byte> d) => Pnm(d, '1', '4');
    public static int Pfm(ReadOnlySpan<byte> d) => Pnm(d, 'F', 'f');
    public static int Phm(ReadOnlySpan<byte> d) => Pnm(d, 'H', 'h');
    public static int Ppm(ReadOnlySpan<byte> d) => Pnm(d, '3', '6');
    public static int Pam(ReadOnlySpan<byte> d) => Pnm(d, '7', '7');
    private static bool IsPgmYuv(string url) => url.EndsWith(".pgmyuv", StringComparison.OrdinalIgnoreCase);
    public static int Pgm(ReadOnlySpan<byte> d, string url) => IsPgmYuv(url) ? 0 : Pnm(d, '2', '5');
    public static int PgmYuv(ReadOnlySpan<byte> d, string url) => IsPgmYuv(url) ? Pnm(d, '2', '5') : 0;

    public static int GifPipe(ReadOnlySpan<byte> d) =>
        (d.StartsWith("GIF87a"u8) || d.StartsWith("GIF89a"u8)) && BE16(d, 6) != 0 && BE16(d, 8) != 0 ? Max - 1 : 0;
    public static int Gif(ReadOnlySpan<byte> d) => GifPipe(d) != 0 ? Max : 0;

    public static int Qoi(ReadOnlySpan<byte> d) =>
        d.StartsWith("qoif"u8) && BE32(d, 4) != 0 && BE32(d, 8) != 0 && B(d, 12) is 3 or 4 && B(d, 13) <= 1 ? Max - 1 : 0;

    public static int Cri(ReadOnlySpan<byte> d) => d.StartsWith("\x01\0\0\0\x04\0\0\0DVCC"u8) ? Max - 1 : 0;

    public static int Vbn(ReadOnlySpan<byte> d) => d.StartsWith((ReadOnlySpan<byte>)[0x1E, 0xF1, 0x0D, 0x90, 3, 0, 0, 0, 4, 0, 0, 0]) ? Max - 1 : 0;

    public static int Gem(ReadOnlySpan<byte> d)
    {
        if (BE16(d, 0) is < 1 or > 3 || BE16(d, 2) is < 8 or > 779 || BE16(d, 4) is 0 or > 32 || BE16(d, 6) is 0 or > 8 || BE16(d, 8) == 0 || BE16(d, 10) == 0 || BE16(d, 12) == 0 || BE16(d, 14) == 0) return 0;
        var id = d.Length >= 20 ? d.Slice(16, 4) : default;
        return id.SequenceEqual("STTT"u8) || id.SequenceEqual("TIMG"u8) || id.SequenceEqual("XIMG"u8) ? Ext + 1 : Ext / 4;
    }

    public static int Qdraw(ReadOnlySpan<byte> d)
    {
        const ulong sig = 0x001102ff0c00;
        if (d.Length >= 528 && (BE64(d, 520) & 0xFFFFFFFFFFFF) == sig && BE16(d, 520) != 0 && BE16(d, 518) != 0) return Max * 3 / 4;
        return (BE64(d, 8) & 0xFFFFFFFFFFFF) == sig && BE16(d, 8) != 0 && BE16(d, 6) != 0 ? Ext / 4 : 0;
    }

    /// <summary>mjpeg_probe of rawdec.c.</summary>
    public static int RawMjpeg(ReadOnlySpan<byte> d)
    {
        int state = -1, invalid = 0, frames = 0;
        for (int i = 0; i < d.Length - 1; i++)
        {
            int skip = d[i..^1].IndexOf((byte)0xFF);
            if (skip < 0) break;
            i += skip;
            int c = d[i + 1];
            switch (c)
            {
                case 0xD8: state = 0xD8; break;
                case 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xF7:
                    if (state == 0xD8) state = 0xC0; else invalid++;
                    break;
                case 0xDA:
                    if (state == 0xC0) state = 0xDA; else invalid++;
                    break;
                case 0xD9:
                    if (state == 0xDA) { state = 0xD9; frames++; } else invalid++;
                    break;
                default:
                    if (c is >= 2 and <= 0xBF or 0xC8) invalid++;
                    break;
            }
        }
        if (invalid * 4 + 1 < frames)
        {
            if (d.Length > 31 && d[..Math.Min(d.Length, 129)].IndexOf("\r\nContent-Type: image/jpeg\r\n"u8) >= 0) return Ext;
            return invalid == 0 && frames > 2 ? Ext / 2 : Ext / 4;
        }
        return invalid == 0 && frames != 0 ? Ext / 4 : 0;
    }
}
