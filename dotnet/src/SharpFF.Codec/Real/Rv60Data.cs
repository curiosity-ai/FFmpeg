// Port of libavcodec/rv60dec.c, rv60data.h and rv60vlcs.h (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Real;

internal sealed partial class CUContext
{
    public int Xpos;
    public int Ypos;
    public int PuPos;
    public int BlkPos;
    public int CuType;
    public int PuType;
    public readonly int[] Imode = new int[4];
    public readonly int[] ImodeParam = new int[4];
    public readonly MVInfo[] Mv = new MVInfo[4];
    public readonly IntraPredContext Ipred = new();
}

internal sealed partial class CoeffVLCs
{
    public readonly Vlc[] L0 = new Vlc[2];
    public readonly Vlc[] L12 = new Vlc[2];
    public readonly Vlc[] L3 = new Vlc[2];
    public Vlc Esc = null!;
}

internal struct Dimensions
{
    public int W;
    public int H;
}

internal sealed partial class IntraPredContext
{
    public readonly byte[] T = new byte[129];
    public readonly byte[] L = new byte[129];
    public readonly byte[] F1 = new byte[96];
    public readonly byte[] F2 = new byte[96];
    public int HasT;
    public int HasTr;
    public int HasL;
    public int HasLd;
}

internal struct MV
{
    public short X;
    public short Y;
}

internal struct MVInfo
{
    public int Mvref;
    public MV FMv;
    public MV BMv;
}

internal struct PUInfo
{
    public int CuType;
    public int PuType;
}

internal sealed partial class RV60Context
{
    public ThreadContext Thread = null!;
    public readonly CUContext Cu = new();
    public readonly MpvFrame[] LastFrame = new MpvFrame[3];
    public int PictType;
    public int Qp;
    public int Osvquant;
    public int Ts;
    public int TwoFRefs;
    public int QpOffType;
    public int Deblock;
    public int DeblockChroma;
    public int Awidth;
    public int Aheight;
    public int CuWidth;
    public int CuHeight;
    public Slice[] Slice = [];
    public int PuStride;
    public HPtr<PUInfo> PuInfo;
    public int BlkStride;
    public HPtr<BlockInfo> BlkInfo;
    public int DblkStride;
    public HPtr<byte> LeftStr;
    public HPtr<byte> TopStr;
}

internal sealed partial class ThreadContext
{
    public int CuSplitPos;
    public readonly byte[] CuSplit = new byte[85];
    public readonly byte[] CodedBlk = new byte[64];
    public readonly byte[] AvgBuffer = new byte[6144];
    public readonly HPtr<byte>[] AvgData = new HPtr<byte>[3];
    public readonly int[] AvgLinesize = new int[3];
    public readonly UniqueListIntramode Ipm = new();
    public readonly UniqueListMvinfo Skip = new();
    public readonly short[] Coeffs = new short[384];
    public readonly byte[] Mcbuf = new byte[4900];
}

internal sealed partial class UniqueListIntramode
{
    public readonly int[] List = new int[3];
    public int Size;
}

internal sealed partial class UniqueListMvinfo
{
    public readonly MVInfo[] List = new MVInfo[4];
    public int Size;
}

internal struct BlockInfo
{
    public int Imode;
    public MVInfo Mv;
}

internal sealed partial class Slice
{
    public int Sign;
    public int Size;
}

internal static partial class Rv60
{
    internal const int INTRAMODE_INDEX = 0;
    internal const int INTRAMODE_MODE = 3;
    internal const int CU_INTRA = 0;
    internal const int INTRAMODE_DC64 = 1;
    internal const int INTRAMODE_PLANE64 = 2;
    internal const int MVREF_SKIP1 = 6;
    internal const int MVREF_SKIP2 = 7;
    internal const int MVREF_SKIP3 = 8;
    internal const int MVREF_NONE = 0;
    internal const int MVREF_REF0 = 1;
    internal const int PU_FULL = 0;
    internal const int PU_N2HOR = 1;
    internal const int PU_N2VER = 2;
    internal const int PU_QUARTERS = 3;
    internal const int PU_N4HOR = 4;
    internal const int PU_N34HOR = 5;
    internal const int PU_N4VER = 6;
    internal const int PU_N34VER = 7;
    internal const int MVREF_REF0ANDBREF = 4;
    internal const int MVREF_REF1 = 2;
    internal const int MVREF_BREF = 3;
    internal const int CU_INTER_MV = 1;
    internal const int CU_SKIP = 2;
    internal const int TRANSFORM_NONE = 0;
    internal const int TRANSFORM_16X16 = 1;
    internal const int TRANSFORM_4X4 = 3;
    internal const int TRANSFORM_8X8 = 2;
    internal const int MVREF_SKIP0 = 5;

    internal static readonly sbyte[] FrameTypes =
    [
        AV_PICTURE_TYPE_I, AV_PICTURE_TYPE_P, AV_PICTURE_TYPE_B, AV_PICTURE_TYPE_NONE,
    ];

    internal static readonly byte[] Rv60AvailMask =
    [
        0, 1, 0, 3, 0, 1, 0, 7, 0, 1, 0, 3, 0, 1, 0, 15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    internal static readonly byte[] Rv60IpredAngle =
    [
        0, 2, 5, 9, 13, 17, 21, 26, 32,
    ];

    internal static readonly ushort[] Rv60IpredInvAngle =
    [
        0, 4096, 1638, 910, 630, 482, 390, 315, 256,
    ];

    internal static readonly byte[] Rv60CandidateIntraAngles =
    [
        0, 1, 10, 26, 18, 2,
    ];

    internal static readonly byte[] Rv60Edge1 =
    [
        0, 2, 2, 2,
    ];

    internal static readonly byte[] Rv60Edge2 =
    [
        0, 3, 3, 3,
    ];

    internal static readonly byte[] Rv60QpToIdx =
    [
        0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1,
        1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 0, 0,
    ];

    /// <summary>[107][4]</summary>
    internal static readonly byte[] Rv60DscToLx =
    [
        0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 1, 0, 0, 0, 1, 1, 0, 0, 1, 2, 0, 0, 2, 0, 0, 0, 2, 1, 0, 0, 2, 2, 0, 1, 0, 0, 0, 1, 0, 1, 0, 1, 0, 2, 0, 1,
        1, 0, 0, 1, 1, 1, 0, 1, 1, 2, 0, 1, 2, 0, 0, 1, 2, 1, 0, 1, 2, 2, 0, 2, 0, 0, 0, 2, 0, 1, 0, 2, 0, 2, 0, 2, 1, 0, 0, 2, 1, 1, 0, 2, 1, 2,
        0, 2, 2, 0, 0, 2, 2, 1, 0, 2, 2, 2, 1, 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 2, 1, 0, 1, 0, 1, 0, 1, 1, 1, 0, 1, 2, 1, 0, 2, 0, 1, 0, 2, 1, 1, 0,
        2, 2, 1, 1, 0, 0, 1, 1, 0, 1, 1, 1, 0, 2, 1, 1, 1, 0, 1, 1, 1, 1, 1, 1, 1, 2, 1, 1, 2, 0, 1, 1, 2, 1, 1, 1, 2, 2, 1, 2, 0, 0, 1, 2, 0, 1,
        1, 2, 0, 2, 1, 2, 1, 0, 1, 2, 1, 1, 1, 2, 1, 2, 1, 2, 2, 0, 1, 2, 2, 1, 1, 2, 2, 2, 2, 0, 0, 0, 2, 0, 0, 1, 2, 0, 0, 2, 2, 0, 1, 0, 2, 0,
        1, 1, 2, 0, 1, 2, 2, 0, 2, 0, 2, 0, 2, 1, 2, 0, 2, 2, 2, 1, 0, 0, 2, 1, 0, 1, 2, 1, 0, 2, 2, 1, 1, 0, 2, 1, 1, 1, 2, 1, 1, 2, 2, 1, 2, 0,
        2, 1, 2, 1, 2, 1, 2, 2, 2, 2, 0, 0, 2, 2, 0, 1, 2, 2, 0, 2, 2, 2, 1, 0, 2, 2, 1, 1, 2, 2, 1, 2, 2, 2, 2, 0, 2, 2, 2, 1, 2, 2, 2, 2, 3, 0,
        0, 0, 3, 0, 0, 1, 3, 0, 0, 2, 3, 0, 1, 0, 3, 0, 1, 1, 3, 0, 1, 2, 3, 0, 2, 0, 3, 0, 2, 1, 3, 0, 2, 2, 3, 1, 0, 0, 3, 1, 0, 1, 3, 1, 0, 2,
        3, 1, 1, 0, 3, 1, 1, 1, 3, 1, 1, 2, 3, 1, 2, 0, 3, 1, 2, 1, 3, 1, 2, 2, 3, 2, 0, 0, 3, 2, 0, 1, 3, 2, 0, 2, 3, 2, 1, 0, 3, 2, 1, 1, 3, 2,
        1, 2, 3, 2, 2, 0, 3, 2, 2, 1, 3, 2, 2, 2,
    ];

    internal static readonly ushort[] Rv60QuantsB =
    [
        60, 67, 76, 85, 96, 108, 121, 136, 152, 171, 192, 216, 242, 272, 305, 341, 383, 432, 481, 544, 606, 683, 767, 854, 963, 1074, 1212, 1392,
        1566, 1708, 1978, 2211,
    ];

    internal static readonly byte[] Rv60ChromaQuantDc =
    [
        0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 15, 16, 17, 18, 18, 19, 20, 20, 21, 21, 22, 22, 23, 23,
    ];

    internal static readonly byte[] Rv60ChromaQuantAc =
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 17, 18, 19, 20, 20, 21, 22, 22, 23, 23, 24, 24, 25, 25,
    ];

    internal static readonly byte[] SkipMvRef =
    [
        MVREF_SKIP0, MVREF_SKIP1, MVREF_SKIP2, MVREF_SKIP3,
    ];

    /// <summary>[32][4]</summary>
    internal static readonly byte[] Rv60DeblockLimits =
    [
        0, 0, 128, 0, 0, 0, 128, 0, 0, 0, 128, 0, 0, 0, 128, 0, 0, 0, 128, 0, 0, 0, 128, 0, 0, 0, 128, 0, 0, 0, 128, 0, 0, 0, 128, 3, 0, 1, 128, 3,
        0, 1, 122, 3, 1, 1, 96, 4, 1, 1, 75, 4, 1, 1, 59, 4, 1, 1, 47, 6, 1, 1, 37, 6, 1, 1, 29, 6, 1, 2, 23, 7, 1, 2, 18, 8, 1, 2, 15, 8, 1, 2,
        13, 9, 2, 3, 11, 9, 2, 3, 10, 10, 2, 3, 9, 10, 2, 4, 8, 11, 3, 4, 7, 11, 3, 5, 6, 12, 3, 5, 5, 13, 3, 5, 4, 14, 4, 7, 3, 15, 5, 8, 2, 16,
        5, 9, 1, 17,
    ];
}
