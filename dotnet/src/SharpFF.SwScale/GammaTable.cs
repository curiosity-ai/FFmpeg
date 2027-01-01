// Port of libswscale/gamma.c and alloc_gamma_tbl in utils.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.SwScale;

/// <summary>The tables of the "gamma" option, applied to rgba64le lines before and after scaling.</summary>
internal static class GammaTable
{
    private const double Value = 2.2;
    private static ushort[]? s_input, s_output;
    public static ushort[] Input => s_input ??= Create(1f / Value);
    public static ushort[] Output => s_output ??= Create(Value);

    private static ushort[] Create(double e)
    {
        var t = new ushort[65536];
        for (int i = 0; i < t.Length; i++) t[i] = (ushort)(Math.Pow(i / 65535.0, e) * 65535.0);
        return t;
    }

    public static void Apply(Frame f, int w, int h, ushort[] table)
    {
        for (int y = 0; y < h; y++)
        {
            for (var r = f.Row(0, y, 8 * w); r.Length >= 8; r = r[8..])
                for (int i = 0; i < 6; i += 2)
                    BinaryPrimitives.WriteUInt16LittleEndian(r[i..], table[BinaryPrimitives.ReadUInt16LittleEndian(r[i..])]);
        }
    }
}
