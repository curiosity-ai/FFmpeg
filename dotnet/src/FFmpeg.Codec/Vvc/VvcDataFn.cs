// Port of libavcodec/vvc/data.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Vvc;

internal static partial class Vvc
{
    internal static HPtr<byte> VvcGetMipMatrix(int sizeId, int modeId)
    {
        if (sizeId == 0)
            return MipMatrix4x4.H(modeId * 64);
        if (sizeId == 1)
            return MipMatrix8x8.H(modeId * 128);
        return MipMatrix16x16.H(modeId * 448);
    }
}
