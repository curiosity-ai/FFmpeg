// Port of the use of me_cmp.c in libavcodec/ac3enc.c (LGPL-2.1-or-later).
using FFmpeg.Codec.Ac3;

namespace FFmpeg.Codec.CPort;

internal partial class Ac3EncFixed
{
    /// <summary>mecc.sad[0] of 16 lines of 16 bytes.</summary>
    private static int c2cs_sad16(PU8 a, PU8 b) => Ac3EncDsp.Sad256(a.Bytes(256), b.Bytes(256));
}
