// Port of libavformat/rm.c and rmsipr.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Format.Riff;

namespace SharpFF.Format.Real;

internal static class Rm
{
    public static readonly string[] MetadataKeys = ["title", "author", "copyright", "comment"];

    public static uint Tag(string s) => (uint)(s[0] | s[1] << 8 | s[2] << 16 | s[3] << 24);

    public static readonly CodecTag[] Tags =
    [
        new(CodecId.Rv10, Tag("RV10")), new(CodecId.Rv20, Tag("RV20")), new(CodecId.Rv20, Tag("RVTR")), new(CodecId.Rv30, Tag("RV30")),
        new(CodecId.Rv40, Tag("RV40")), new(CodecId.Rv60, Tag("RV60")), new(CodecId.Ac3, Tag("dnet")), new(CodecId.Ra_144, Tag("lpcJ")),
        new(CodecId.Ra_288, Tag("28_8")), new(CodecId.Cook, Tag("cook")), new(CodecId.Atrac3, Tag("atrc")), new(CodecId.Sipr, Tag("sipr")),
        new(CodecId.Aac, Tag("raac")), new(CodecId.Aac, Tag("racp")), new(CodecId.Ralf, Tag("LSD:")), new(CodecId.Clearvideo, Tag("CLV1")),
    ];

    public static ReadOnlySpan<byte> SiprSubPacketSize => [29, 19, 37, 20];

    private static ReadOnlySpan<byte> SiprSwaps =>
    [
        0, 63, 1, 22, 2, 44, 3, 90, 5, 81, 7, 31, 8, 86, 9, 58, 10, 36, 12, 68, 13, 39, 14, 73, 15, 53, 16, 69, 17, 57, 19, 88, 20, 34, 21, 71, 24, 46, 25, 94,
        26, 54, 28, 75, 29, 50, 32, 70, 33, 92, 35, 74, 38, 85, 40, 56, 42, 87, 43, 65, 45, 59, 48, 79, 49, 93, 51, 89, 55, 95, 61, 76, 67, 83, 77, 80,
    ];

    /// <summary>ff_rm_reorder_sipr_data: swaps blocks of nibbles.</summary>
    public static void ReorderSipr(Span<byte> buf, int subPacketH, int frameSize)
    {
        int bs = (int)((long)subPacketH * frameSize * 2 / 96);
        var swaps = SiprSwaps;
        for (int n = 0; n < swaps.Length; n += 2)
        {
            int i = bs * swaps[n], o = bs * swaps[n + 1];
            for (int j = 0; j < bs; j++, i++, o++)
            {
                int si = 4 * (i & 1), so = 4 * (o & 1), x = buf[i >> 1] >> si & 15, y = buf[o >> 1] >> so & 15;
                buf[o >> 1] = (byte)(x << so | buf[o >> 1] & 0xF0 >> so);
                buf[i >> 1] = (byte)(y << si | buf[i >> 1] & 0xF0 >> si);
            }
        }
    }
}
