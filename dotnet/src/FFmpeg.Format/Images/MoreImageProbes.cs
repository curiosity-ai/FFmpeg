// Port of the probe functions of libavformat/img2dec.c for the formats that are not in ImageProbes (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using FFmpeg.Codec;

namespace FFmpeg.Format.Images;

/// <summary>Image pipes that need nothing but a decoder and, for some, a parser.</summary>
internal static class MoreImageProbes
{
    private const int Max = 100, Ext = 50;

    private static uint BE(ReadOnlySpan<byte> d, int i) => d.Length >= i + 4 ? BinaryPrimitives.ReadUInt32BigEndian(d[i..]) : 0;
    private static uint LE(ReadOnlySpan<byte> d, int i) => d.Length >= i + 4 ? BinaryPrimitives.ReadUInt32LittleEndian(d[i..]) : 0;
    private static int BE16(ReadOnlySpan<byte> d, int i) => d.Length >= i + 2 ? BinaryPrimitives.ReadUInt16BigEndian(d[i..]) : 0;
    private static int LE16(ReadOnlySpan<byte> d, int i) => d.Length >= i + 2 ? BinaryPrimitives.ReadUInt16LittleEndian(d[i..]) : 0;

    /// <summary>In the order of the C table; Image2Demuxer uses it for single files.</summary>
    public static readonly (string Name, CodecId Id, Func<ReadOnlySpan<byte>, int> Probe)[] Pipes =
    [
        ("cri", CodecId.Cri, static d => LE(d, 0) == 1 && LE(d, 4) == 4 && d[8..].StartsWith("DVCC"u8) ? Max - 1 : 0),
        ("dds", CodecId.Dds, static d => BE(d, 0) == 0x44445320 && BE(d, 4) == 0x7c000000 && LE(d, 8) != 0 && LE(d, 12) != 0 ? Max - 1 : 0),
        ("dpx", CodecId.Dpx, Dpx),
        ("exr", CodecId.Exr, static d => LE(d, 0) == 20000630 ? Ext + 1 : 0),
        ("gem", CodecId.Gem, Gem),
        ("hdr", CodecId.Hdr, static d => d.StartsWith("#?RADIANCE\n"u8) || d.StartsWith("#?RGBE\n"u8) ? Max : 0),
        ("j2k", CodecId.Jpeg2000, static d => BE(d, 0) == 0xc && BE(d, 4) == 0x6a502020 || BE(d, 0) == 0xff4fff51 ? Ext + 1 : 0),
        ("jpegxs", CodecId.Jpegxs, static d => BE(d, 0) == 0xff10ff50 ? Ext + 1 : 0),
        ("jpegxl", CodecId.Jpegxl, static d => BE(d, 0) == 0xc && BE(d, 4) == 0x4a584c20 ? Ext + 1 : 0), // the header of a raw stream is not parsed
        ("pcx", CodecId.Pcx, Pcx),
        ("pgx", CodecId.Pgx, static d => d.StartsWith("PG ML "u8) ? Ext + 1 : 0),
        ("photocd", CodecId.Photocd, static d => d.StartsWith("PCD_OPA"u8) || d.Length >= 0x807 && d[0x800..].StartsWith("PCD_IPI"u8) ? Max - 1 : 0),
        ("pictor", CodecId.Pictor, static d => LE16(d, 0) == 0x1234 ? Ext / 4 : 0),
        ("psd", CodecId.Psd, static d => !d.StartsWith("8BPS\0\u0001"u8) ? 0 :
            Ext + 2 + (LE(d, 6) == 0 && LE16(d, 10) == 0 ? 1 : 0) + (BE16(d, 24) is <= 9 and not (5 or 6) ? 1 : 0)),
        ("rw2", CodecId.Rw2, static d => BE(d, 0) == 0x49495500 && LE(d, 4) >= 8 ? Max : 0),
        ("sgi", CodecId.Sgi, static d => BE16(d, 0) == 474 && d.Length > 6 && d[2] < 2 && d[3] is 1 or 2 or 3 && BE16(d, 4) is >= 1 and <= 7 ? Ext + 1 : 0),
        ("sunrast", CodecId.Sunrast, static d => BE(d, 0) == 0x59a66a95 ? Ext + 1 : 0),
        ("svg", CodecId.Svg, Svg),
        ("vbn", CodecId.Vbn, static d => LE(d, 0) == 0x900df11e && LE(d, 4) == 3 && LE(d, 8) == 4 ? Max - 1 : 0),
        ("xbm", CodecId.Xbm, static d => d.StartsWith("/* XBM X10 format */"u8) ? Max : d.StartsWith("#define"u8) ? Max - 1 : 0),
        ("xpm", CodecId.Xpm, static d => d.StartsWith("/* XPM */"u8) ? Max - 1 : 0),
        ("xwd", CodecId.Xwd, Xwd),
    ];

    public static void Register()
    {
        foreach (var (name, id, probe) in Pipes) FormatRegistry.Add(new DemuxerInfo(name + "_pipe", "", probe, () => new Image2Demuxer(true, id)));
        FormatRegistry.Add(new DemuxerInfo("alias_pix", "", AliasPix, static () => new Image2Demuxer(true, CodecId.Alias_pix)));
        FormatRegistry.Add(new DemuxerInfo("brender_pix", "", BrenderPix, static () => new Image2Demuxer(true, CodecId.Brender_pix)));
    }

    private static int Dpx(ReadOnlySpan<byte> d)
    {
        if (d.Length < 0x304 + 8) return 0;
        bool big = d.StartsWith("SDPX"u8);
        return (int)(big ? BE(d, 0x304) : LE(d, 0x304)) > 0 && (int)(big ? BE(d, 0x308) : LE(d, 0x308)) > 0 && (big || d.StartsWith("XPDS"u8)) ? Ext + 1 : 0;
    }

    private static int Gem(ReadOnlySpan<byte> d)
    {
        if (BE16(d, 0) is < 1 or > 3 || BE16(d, 2) is < 8 or > 779 || BE16(d, 4) is < 1 or > 32 || BE16(d, 6) is < 1 or > 8 || BE16(d, 8) == 0 || BE16(d, 10) == 0 || BE16(d, 12) == 0 || BE16(d, 14) == 0) return 0;
        var t = d[16..];
        return t.StartsWith("STTT"u8) || t.StartsWith("TIMG"u8) || t.StartsWith("XIMG"u8) ? Ext + 1 : Ext / 4;
    }

    private static int Pcx(ReadOnlySpan<byte> d)
    {
        if (d.Length < 128 || d[0] != 10 || d[1] > 5 || d[2] > 1 || BitOperations.PopCount(d[3]) != 1 || d[3] > 8 || LE16(d, 4) > LE16(d, 8) || LE16(d, 6) > LE16(d, 10) || d[64] != 0) return 0;
        return d[74..128].ContainsAnyExcept((byte)0) ? Ext / 4 : Ext + 1;
    }

    private static int Svg(ReadOnlySpan<byte> d)
    {
        int i = 0;
        while (i < d.Length && d[i] is 32 or >= 9 and <= 13) i++;
        if (i >= d.Length - 5) return 0;
        if (d[i..].StartsWith("<svg"u8)) return Ext + 1;
        if (!d.StartsWith("<?xml"u8) && !d[i..].StartsWith("<!--"u8)) return 0;
        while (i < d.Length)
        {
            int n = d[i..].IndexOfAny((byte)'\r', (byte)'\n');
            if (n < 0) n = d.Length - i;
            int skip = i + n;
            while (skip < d.Length && d[skip] == '\r') { skip++; }
            if (skip < d.Length && d[skip] == '\n') skip++;
            if (skip == i) break;
            i = skip;
            if (i >= d.Length - 4) return 0;
            if (d[i..].StartsWith("<svg"u8)) return Ext + 1;
        }
        return 0;
    }

    private static int Xwd(ReadOnlySpan<byte> d)
    {
        if (d.Length < 100 || BE(d, 0) < 100 || BE(d, 4) != 7 || BE(d, 8) != 2 || BE(d, 12) is 0 or > 32 || BE(d, 16) == 0 || BE(d, 20) == 0 || BE(d, 28) > 1 ||
            BE(d, 32) is not (8 or 16 or 32) || BE(d, 36) > 1 || BE(d, 40) is not (8 or 16 or 32) || BE(d, 44) is 0 or > 32 || BE(d, 68) > 256) return 0;
        uint pad = BE(d, 40);
        return BE(d, 48) < (BE(d, 16) * BE(d, 44) + pad - 1 & ~(pad - 1)) >> 3 ? 0 : Max / 2 + 1;
    }

    /// <summary>img2_alias_pix.c.</summary>
    private static int AliasPix(ReadOnlySpan<byte> d)
    {
        int width = BE16(d, 0), height = BE16(d, 2), bpp = BE16(d, 8);
        if (width == 0 || height == 0 || bpp is not (8 or 24)) return 0;
        for (int y = 0, p = 10; y < 2 && y < height; y++)
            for (int x = 0; x < width;)
            {
                if (p >= d.Length) return Max / 8;
                int count = d[p++];
                if (count == 0 || x + count > width) return 0;
                p += bpp / 8;
                x += count;
            }
        return Ext + 1;
    }

    /// <summary>img2_brender_pix.c.</summary>
    private static int BrenderPix(ReadOnlySpan<byte> d) =>
        d.StartsWith("\0\0\0\u0012\0\0\0\u0008\0\0\0\u0002\0\0\0\u0002"u8) && BE(d, 16) is (3 or 0x3d) ? Max - 10 : 0;
}
