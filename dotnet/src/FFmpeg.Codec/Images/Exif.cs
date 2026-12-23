// Port of the orientation handling of libavcodec/exif.c and exif_attach_ifd in libavcodec/decode.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Images;

/// <summary>EXIF data of images. Only the orientation is used; it becomes the display matrix of the frame.</summary>
internal static class Exif
{
    private const int OrientationTag = 0x112, TypeShort = 3;

    /// <summary>The value of the orientation tag of the first directory, or 0. The data starts with a TIFF header.</summary>
    public static int Orientation(ReadOnlySpan<byte> d)
    {
        if (d.Length < 8) return 0;
        bool le = d[0] == 'I' && d[1] == 'I';
        if (!le && !(d[0] == 'M' && d[1] == 'M')) return 0;
        int U16(ReadOnlySpan<byte> s) => le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
        uint U32(ReadOnlySpan<byte> s) => le ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
        uint offset = U32(d[4..]);
        if (U16(d[2..]) != 42 || offset > (uint)d.Length - 2) return 0;
        var dir = d[(int)offset..];
        int n = U16(dir);
        if (n > 4096 || dir.Length - 2 < n * 12) return 0;
        for (int i = 0; i < n; i++)
        {
            var e = dir.Slice(2 + 12 * i, 12);
            if (U16(e) != OrientationTag || U16(e[2..]) != TypeShort || U32(e[4..]) is not (> 0 and var count)) continue;
            if (count <= 2) return U16(e[8..]);
            uint p = U32(e[8..]);
            return p <= (uint)d.Length - 2 ? U16(d[(int)p..]) : 0;
        }
        return 0;
    }

    public static void Attach(Frame f, int orientation)
    {
        if (DisplayMatrix.FromExif(orientation) is not { } m) return;
        f.SideData ??= [];
        f.SideData.RemoveAll(static s => s.Type == DisplayMatrix.FrameSideDataType);
        f.SideData.Add(new(DisplayMatrix.FrameSideDataType, m));
    }
}
