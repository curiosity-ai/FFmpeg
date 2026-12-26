// Port of libavformat/mxf.c and mxf.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

/// <summary>MXFCodecUL. The meaning of Id depends on the table.</summary>
internal readonly record struct MxfUl(UInt128 Uid, int Len, int Id, string? Desc = null, int WrapPos = 0, int WrapType = 0);

/// <summary>Universal labels are held as big-endian 128 bit numbers.</summary>
internal static partial class MxfTables
{
    internal static readonly UInt128 RandomIndexPackKey = U(0x060e2b3402050101, 0x0d01020101110100);

    private static UInt128 U(ulong hi, ulong lo) => new(hi, lo);

    /// <summary>The first <paramref name="len"/> bytes are equal.</summary>
    public static bool Prefix(UInt128 a, UInt128 b, int len) => len == 0 || (a ^ b) >> (128 - 8 * len) == 0;

    /// <summary>mxf_match_uid: a prefix match that ignores the version byte.</summary>
    public static bool Match(UInt128 a, UInt128 b, int len) => len == 0 || ((a ^ b) & ~((UInt128)0xFF << 64)) >> (128 - 8 * len) == 0;

    /// <summary>mxf_get_codec_ul: the entry, or the terminator of the table.</summary>
    public static ref readonly MxfUl Find(MxfUl[] table, UInt128 uid)
    {
        for (int i = 0; i < table.Length - 1; i++) if (Match(table[i].Uid, uid, table[i].Len)) return ref table[i];
        return ref table[^1];
    }

    public static ref readonly MxfUl FindById(MxfUl[] table, int id)
    {
        for (int i = 0; i < table.Length - 1; i++) if (table[i].Id == id) return ref table[i];
        return ref table[^1];
    }

    public static byte At(UInt128 uid, int index) => (byte)(uid >> (120 - 8 * index));

    public static UInt128 ReadUid(this IOReader io)
    {
        ulong hi = io.ReadU64BE();
        return new(hi, io.ReadU64BE());
    }

    public static void WriteUid(this IOWriter io, UInt128 uid)
    {
        Span<byte> b = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(b, uid);
        io.Write(b);
    }

    private static readonly (PixelFormat Format, byte[] Layout)[] s_pixelLayouts =
    [
        (PixelFormat.Abgr, "A\bB\bG\bR\b"u8.ToArray()), (PixelFormat.Argb, "A\bR\bG\bB\b"u8.ToArray()), (PixelFormat.Bgr24, "B\bG\bR\b"u8.ToArray()),
        (PixelFormat.Bgra, "B\bG\bR\bA\b"u8.ToArray()), (PixelFormat.Rgb24, "R\bG\bB\b"u8.ToArray()), (PixelFormat.Rgb444be, "F\u0004R\u0004G\u0004B\u0004"u8.ToArray()),
        (PixelFormat.Rgb48be, "R\br\bG\bg\bB\bb\b"u8.ToArray()), (PixelFormat.Rgb48be, "R\u0010G\u0010B\u0010"u8.ToArray()), (PixelFormat.Rgb48le, "r\bR\bg\bG\bb\bB\b"u8.ToArray()),
        (PixelFormat.Rgb555be, "F\u0001R\u0005G\u0005B\u0005"u8.ToArray()), (PixelFormat.Rgb565be, "R\u0005G\u0006B\u0005"u8.ToArray()), (PixelFormat.Rgba, "R\bG\bB\bA\b"u8.ToArray()),
        (PixelFormat.Pal8, "P\b"u8.ToArray()), (PixelFormat.Gray, "A\b"u8.ToArray()),
    ];

    /// <summary>ff_mxf_decode_pixel_layout.</summary>
    public static PixelFormat PixelLayout(ReadOnlySpan<byte> layout)
    {
        foreach (var (format, l) in s_pixelLayouts) if (layout.StartsWith(l) && !layout[l.Length..].ContainsAnyExcept((byte)0)) return format;
        return PixelFormat.None;
    }

    private static ReadOnlySpan<int> PackageRates =>
    [
        2, 1, 24, 3, 1001, 24000, 4, 1, 25, 6, 1, 30, 7, 1001, 30000, 8, 1, 48, 9, 1001, 48000, 10, 1, 50, 12, 1, 60, 13, 1001, 60000, 14, 1, 72, 15, 1001, 72000,
        16, 1, 75, 18, 1, 90, 19, 1001, 90000, 20, 1, 96, 21, 1001, 96000, 22, 1, 100, 24, 1, 120, 25, 1001, 120000,
    ];

    /// <summary>ff_mxf_get_content_package_rate.</summary>
    public static int ContentPackageRate(Rational timeBase)
    {
        for (var r = PackageRates; r.Length >= 3; r = r[3..]) if (timeBase.Den != 0 && (long)timeBase.Num * r[2] == (long)timeBase.Den * r[1]) return r[0];
        return 0;
    }
}
