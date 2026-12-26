// Port of libavutil/display.c and get_rotation of fftools/cmdutils.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Util;

/// <summary>The 3x3 matrix that turns or mirrors a picture for display: nine little endian 16.16 (last column 2.30) numbers.</summary>
public static class DisplayMatrix
{
    public const int FrameSideDataType = 6;

    public static byte[]? Of(Frame f)
    {
        if (f.SideData is { } l) foreach (var s in l) if (s.Type == FrameSideDataType && s.Data.Length >= 36) return s.Data;
        return null;
    }

    /// <summary>get_rotation of fftools: clockwise degrees, rounded, from 0 to 360.</summary>
    public static double Rotation(ReadOnlySpan<byte> m)
    {
        if (m.Length < 36) return 0;
        double theta = -Math.Round(RawRotation(m), MidpointRounding.AwayFromZero);
        return theta - 360 * Math.Floor(theta / 360 + 0.9 / 360);
    }

    /// <summary>av_display_rotation_get.</summary>
    public static double RawRotation(ReadOnlySpan<byte> m)
    {
        double a = At(m, 0) / 65536.0, b = At(m, 1) / 65536.0, c = At(m, 3) / 65536.0, d = At(m, 4) / 65536.0;
        double s0 = double.Hypot(a, c), s1 = double.Hypot(b, d);
        return s0 == 0 || s1 == 0 ? double.NaN : -(Math.Atan2(b / s1, a / s0) * 180 / Math.PI);
    }

    public static int At(ReadOnlySpan<byte> m, int i) => BinaryPrimitives.ReadInt32LittleEndian(m[(4 * i)..]);

    /// <summary>av_exif_orientation_to_matrix: null for values other than 1 to 8.</summary>
    public static byte[]? FromExif(int orientation) => orientation switch
    {
        1 or 2 => Create(0, orientation == 2, false),
        3 or 4 => Create(180, orientation == 4, false),
        5 or 6 => Create(90, orientation == 5, false),
        7 or 8 => Create(-90, orientation == 7, false),
        _ => null,
    };

    /// <summary>av_display_rotation_set and av_display_matrix_flip.</summary>
    public static byte[] Create(double angle, bool hflip, bool vflip)
    {
        double r = -angle * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        int[] m = [Fix(c), Fix(-s), 0, Fix(s), Fix(c), 0, 0, 0, 1 << 30];
        if (hflip || vflip)
            for (int i = 0; i < 9; i++) m[i] *= (i % 3) switch { 0 => hflip ? -1 : 1, 1 => vflip ? -1 : 1, _ => 1 };
        var d = new byte[36];
        for (int i = 0; i < 9; i++) BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(4 * i), m[i]);
        return d;
        static int Fix(double x) => (int)Math.Round(x * 65536, MidpointRounding.ToEven);
    }
}
