// Port of libavcodec/canopus.c and hq_common.c (LGPL-2.1-or-later).
using SharpFF.Codec.Images;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

internal static class Canopus
{
    /// <summary>ff_hq_cbp_vlc</summary>
    public static readonly Vlc Cbp = Vlc.FromLengths(5, [2, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 5, 5, 5],
        [0xFF, 0, 0xEE, 0xDD, 0xBB, 0x77, 0x33, 0xCC, 0x55, 0xAA, 0x99, 0x66, 0x11, 0x22, 0x44, 0x88]);

    /// <summary>Skips the INFO chunk in front of a frame after taking over its aspect ratio and field order.</summary>
    public static ReadOnlySpan<byte> SkipInfo(CodecParameters par, ReadOnlySpan<byte> d)
    {
        if (d.Length < 8) throw SharpFFException.InvalidData($"Frame is too small {d.Length}.");
        if (!d.StartsWith("INFO"u8)) return d;
        uint size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(d[4..]);
        if (size > d.Length - 8) throw SharpFFException.InvalidData($"Invalid INFO header offset: 0x{size:X8} is too large.");
        var g = new ByteReader(d.Slice(8, (int)size));
        g.Skip(8);
        int x = (int)g.LE32(), y = (int)g.LE32();
        if (x != 0 && y != 0) par.SampleAspectRatio = Rational.Reduce(x, y, 255);
        if (size != 0x18)
        {
            g.Skip(24);
            par.FieldOrder = g.LE32() switch { 0 => FieldOrder.TT, 1 => FieldOrder.BB, 2 => FieldOrder.Progressive, _ => par.FieldOrder };
        }
        return d[(8 + (int)size)..];
    }

    public static ReadOnlySpan<byte> Zigzag =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    /// <summary>A picture whose buffers hold whole macroblocks; also stores the size and format in the parameters.</summary>
    public static void Allocate(Frame f, CodecParameters par, int w, int h, PixelFormat format, int bits, PicturePool pool)
    {
        (par.Width, par.Height, par.PixelFormat, par.BitsPerRawSample) = (MathUtil.Align(w, 16), MathUtil.Align(h, 16), format, bits);
        try { ImageUtil.GetBuffer(f, par, pool); }
        finally { (par.Width, par.Height) = (w, h); }
        (f.Width, f.Height) = (w, h);
    }

    public static int[] Widen(ReadOnlySpan<short> v)
    {
        var r = new int[v.Length];
        for (int i = 0; i < r.Length; i++) r[i] = v[i];
        return r;
    }

    public static uint[] Widen(ReadOnlySpan<ushort> v)
    {
        var r = new uint[v.Length];
        for (int i = 0; i < r.Length; i++) r[i] = v[i];
        return r;
    }

    public static sbyte[] Signed(ReadOnlySpan<byte> v)
    {
        var r = new sbyte[v.Length];
        for (int i = 0; i < r.Length; i++) r[i] = (sbyte)v[i];
        return r;
    }
}
