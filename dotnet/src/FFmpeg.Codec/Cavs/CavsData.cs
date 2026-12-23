// Port of libavcodec/cavs.h, cavs.c, cavsdata.c and cavsdec.c (LGPL-2.1-or-later).
using FFmpeg.Codec.CPort;
using FFmpeg.Util;

namespace FFmpeg.Codec.Cavs;

internal sealed partial class CavsCtx
{
    public AvCtx Avctx = null!;
    public readonly BitCtx Gb = new();
    public readonly CavsFrame Cur = new();
    public readonly CavsFrame[] DPB = Mem.NewArray<CavsFrame>(2);
    public readonly CavsRef[] Ref = Mem.NewArray<CavsRef>(4);
    public readonly int[] RefBase = new int[2];
    public readonly int[] Dist = new int[4];
    public int LowDelay;
    public int ProgressiveSeq;
    public int Profile;
    public int Level;
    public int AspectRatio;
    public int MbWidth;
    public int MbHeight;
    public int Width;
    public int Height;
    public int StreamRevision;
    public int Progressive;
    public int PicStructure;
    public int TopFieldFirst;
    public int BFieldEnhanced;
    public int PFieldSkip;
    public int Field;
    public int FieldMby;
    public int SkipModeFlag;
    public int AecEnable;
    public int AecActive;
    public int Deemulated;
    public readonly CavsVector[] Un = new CavsVector[1];
    public int AecStart;
    public readonly CavsAec Aec = new();
    public int PrevDeltaQp;
    public int LeftCbp;
    public HPtr<byte> TopCbp;
    public int LeftMbType;
    public HPtr<byte> TopMbType;
    public int LeftCPredMode;
    public HPtr<byte> TopCPredMode;
    public int LoopFilterDisable;
    public int AlphaOffset;
    public int BetaOffset;
    public int WeightingQuant;
    public readonly int[] ChromaQpDelta = new int[2];
    public readonly byte[] WqMatrix = new byte[64];
    public int RefFlag;
    public int Mbx;
    public int Mby;
    public int Mbidx;
    public int Flags;
    public int Stc;
    public int PicDataEnd;
    public HPtr<byte> Cy;
    public HPtr<byte> Cu;
    public HPtr<byte> Cv;
    public int LeftQp;
    public HPtr<byte> TopQp;
    public readonly CavsVector[] Mv = new CavsVector[24];
    public readonly short[] Mvd = new short[48];
    public readonly HPtr<CavsVector>[] TopMv = new HPtr<CavsVector>[2];
    public HPtr<CavsVector> ColMv;
    public readonly int[] PredModeY = new int[9];
    public HPtr<int> TopPredY;
    public int LStride;
    public int CStride;
    public readonly int[] LumaScan = new int[4];
    public int Qp;
    public int QpFixed;
    public int PicQpFixed;
    public int Cbp;
    public readonly short[] Block = new short[64];
    public readonly byte[] PermutatedScantable = new byte[64];
    public readonly byte[] PermutatedScantableField = new byte[64];
    public HPtr<byte> Scantable;
    public HPtr<byte> TopBorderY;
    public HPtr<byte> TopBorderU;
    public HPtr<byte> TopBorderV;
    public readonly byte[] LeftBorderY = new byte[26];
    public readonly byte[] LeftBorderU = new byte[10];
    public readonly byte[] LeftBorderV = new byte[10];
    public readonly byte[] InternBorderY = new byte[26];
    public byte TopleftBorderY;
    public byte TopleftBorderU;
    public byte TopleftBorderV;
    public HPtr<byte> ColTypeBase;
    public readonly int[] ScaleDen = new int[4];
    public readonly ushort[] DirectDen = new ushort[512];
    public HPtr<byte> EdgeEmuBuffer;
    public HPtr<uint> StcOffset;
    public int NbStcOffset;
}

internal sealed partial class CavsAec
{
    public BitCtx Gb = null!;
    public int Rs1;
    public int Rt1;
    public int Vs;
    public int Vt;
    public readonly CavsAecModel[] Ctx = new CavsAecModel[323];
}

internal struct CavsAecModel
{
    public byte Mps;
    public byte Cycno;
    public ushort LgPmps;
}

internal struct CavsVector
{
    public short X;
    public short Y;
    public short Dist;
    public short Ref;
    public short RefIdx;
}

internal sealed partial class CavsFrame
{
    public MpvFrame F = null!;
    public int Poc;
}

internal sealed partial class CavsRef
{
    public MpvFrame F = null!;
    public int Parity;
}

internal static partial class Cavs
{
    internal const int CAVS_AEC_NUM_CTX = 323;
    internal const int CAVS_AEC_LGPMPS_MAX = 1023;
    internal const int CAVS_AEC_LGPMPS_REFLECT = 2047;
    internal const int CAVS_AEC_LGPMPS_BYPASS = 1023;
    internal const int CAVS_AEC_LGPMPS_STUFF = 4;
    internal const int BLK_16X16 = 0;
    internal const int BLK_16X8 = 1;
    internal const int BLK_8X16 = 2;
    internal const int CAVS_AEC_LGPMPS_INIT = 1023;
    internal const int CAVS_AEC_RT1_INIT = 255;
    internal const int REF_INTRA = -2;
    internal const int I_8X8 = 0;
    internal const int SPLITV = 128;
    internal const int P_8X8 = 5;
    internal const int SPLITH = 64;
    internal const int A_AVAIL = 1;
    internal const int B_AVAIL = 2;
    internal const int C_AVAIL = 4;
    internal const int MV_PRED_PSKIP = 4;
    internal const int NOT_AVAIL = -1;
    internal const int MV_FWD_X3 = 10;
    internal const int MV_BWD_X3 = 22;
    internal const int MV_PRED_LEFT = 1;
    internal const int MV_PRED_TOP = 2;
    internal const int MV_PRED_TOPRIGHT = 3;
    internal const int D_AVAIL = 8;
    internal const int MV_FWD_B2 = 1;
    internal const int MV_BWD_B2 = 13;
    internal const int REF_DIR = -3;
    internal const int ESCAPE_CODE = 59;
    internal const int AEC_MB_TYPE = 4;
    internal const int B_SKIP = 6;
    internal const int B_DIRECT = 7;
    internal const int AEC_MB_PART_TYPE = 19;
    internal const int AEC_MB_REFERENCE_INDEX = 30;
    internal const int AEC_MV_DIFF_Y = 42;
    internal const int AEC_MV_DIFF_X = 36;
    internal const int AEC_INTRA_LUMA_PRED_MODE = 22;
    internal const int INTRA_C_LP = 0;
    internal const int AEC_INTRA_CHROMA_PRED_MODE = 26;
    internal const int AEC_CBP = 48;
    internal const int AEC_MB_QP_DELTA = 54;
    internal const int AEC_COEFF_FRAME_CHROMA = 124;
    internal const int AEC_COEFF_FRAME_LUMA = 58;
    internal const int AEC_COEFF_FIELD_CHROMA = 256;
    internal const int AEC_COEFF_FIELD_LUMA = 190;
    internal const int AEC_COEFF_NUM_CTX = 66;
    internal const int AEC_COEFF_RUN = 46;
    internal const int AEC_COEFF_RUN_NUM_CTX = 20;
    internal const int CAVS_MAX_ABS_LEVEL = 2048;
    internal const int INTRA_L_LP = 2;
    internal const int P_SKIP = 1;
    internal const int MV_FWD_X0 = 5;
    internal const int MV_FWD_C2 = 3;
    internal const int P_16X16 = 2;
    internal const int MV_PRED_MEDIAN = 0;
    internal const int P_16X8 = 3;
    internal const int MV_FWD_X2 = 9;
    internal const int MV_FWD_A1 = 4;
    internal const int P_8X16 = 4;
    internal const int MV_FWD_X1 = 6;
    internal const int MV_FWD_B3 = 2;
    internal const int BLK_8X8 = 3;
    internal const int MV_PRED_BSKIP = 5;
    internal const int MV_BWD_X0 = 17;
    internal const int MV_BWD_C2 = 15;
    internal const int B_FWD_16X16 = 8;
    internal const int B_SYM_16X16 = 10;
    internal const int B_BWD_16X16 = 9;
    internal const int B_8X8 = 29;
    internal const int B_SUB_FWD = 1;
    internal const int B_SUB_SYM = 3;
    internal const int B_SUB_BWD = 2;
    internal const int MV_BWD_OFFS = 12;
    internal const int B_SUB_DIRECT = 0;
    internal const int FWD0 = 1;
    internal const int FWD1 = 2;
    internal const int BWD0 = 4;
    internal const int BWD1 = 8;
    internal const int MV_BWD_X2 = 21;
    internal const int SYM0 = 16;
    internal const int SYM1 = 32;
    internal const int MV_BWD_A1 = 16;
    internal const int MV_BWD_X1 = 18;
    internal const int MV_BWD_B3 = 14;
    internal const int SLICE_MAX_START_CODE = 431;
    internal const int USER_START_CODE = 434;
    internal const int EXT_START_CODE = 437;
    internal const int PIC_PB_START_CODE = 438;

    internal static readonly byte[] CavsAecUpdateCtxCwrTab =
    [
        3, 3, 4, 5,
    ];

    internal static readonly ushort[] CavsAecUpdateCtxLpsIncTab =
    [
        0, 0, 0, 197, 95, 46,
    ];

    internal static readonly byte[] CavsChromaQp =
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36,
        37, 38, 39, 40, 41, 42, 42, 43, 43, 44, 44, 45, 45, 46, 46, 47, 47, 48, 48, 48, 49, 49, 49, 50, 50, 50, 51,
    ];

    internal static readonly byte[] CavsPartitionFlags =
    [
        0, 0, 0, SPLITH, SPLITV, SPLITH | SPLITV, SPLITH | SPLITV, SPLITH | SPLITV, 0, 0, 0, FWD0 | FWD1 | SPLITH, FWD0 | FWD1 | SPLITV,
        BWD0 | BWD1 | SPLITH, BWD0 | BWD1 | SPLITV, FWD0 | BWD1 | SPLITH, FWD0 | BWD1 | SPLITV, BWD0 | FWD1 | SPLITH, BWD0 | FWD1 | SPLITV,
        FWD0 | FWD1 | SYM1 | SPLITH, FWD0 | FWD1 | SYM1 | SPLITV, BWD0 | FWD1 | SYM1 | SPLITH, BWD0 | FWD1 | SYM1 | SPLITV,
        FWD0 | FWD1 | SYM0 | SPLITH, FWD0 | FWD1 | SYM0 | SPLITV, FWD0 | BWD1 | SYM0 | SPLITH, FWD0 | BWD1 | SYM0 | SPLITV,
        FWD0 | FWD1 | SYM0 | SYM1 | SPLITH, FWD0 | FWD1 | SYM0 | SYM1 | SPLITV, SPLITH | SPLITV,
    ];

    internal static readonly byte[] AlphaTab =
    [
        0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 2, 3, 3, 4, 4, 5, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15, 16, 18, 20, 22, 24, 26, 28, 30, 33, 33, 35, 35,
        36, 37, 37, 39, 39, 42, 44, 46, 48, 50, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64,
    ];

    internal static readonly byte[] BetaTab =
    [
        0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 7, 7, 7, 8, 8, 8, 9, 9, 10, 10, 11, 11,
        12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 23, 24, 24, 25, 25, 26, 27,
    ];

    internal static readonly byte[] TcTab =
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 4,
        4, 4, 5, 5, 5, 6, 6, 6, 7, 7, 7, 7, 8, 8, 8, 9, 9, 9,
    ];

    internal static readonly sbyte[] LeftModifierL =
    [
        0, -1, 6, -1, -1, 7, 6, 7,
    ];

    internal static readonly sbyte[] LeftModifierC =
    [
        5, -1, 2, -1, 6, 5, 6,
    ];

    internal static readonly sbyte[] TopModifierL =
    [
        -1, 1, 5, -1, -1, 5, 7, 7,
    ];

    internal static readonly sbyte[] TopModifierC =
    [
        4, 1, -1, -1, 4, 6, 6,
    ];

    internal static readonly ushort[] DequantMul =
    [
        32768, 36061, 38968, 42495, 46341, 50535, 55437, 60424, 32932, 35734, 38968, 42495, 46177, 50535, 55109, 59933, 65535, 35734, 38968, 42577,
        46341, 50617, 55027, 60097, 32809, 35734, 38968, 42454, 46382, 50576, 55109, 60056, 65535, 35734, 38968, 42495, 46320, 50515, 55109, 60076,
        65535, 35744, 38968, 42495, 46341, 50535, 55099, 60087, 65535, 35734, 38973, 42500, 46341, 50535, 55109, 60097, 32771, 35734, 38965, 42497,
        46341, 50535, 55109, 60099,
    ];

    internal static readonly byte[] DequantShift =
    [
        14, 14, 14, 14, 14, 14, 14, 14, 13, 13, 13, 13, 13, 13, 13, 13, 13, 12, 12, 12, 12, 12, 12, 12, 11, 11, 11, 11, 11, 11, 11, 11, 11, 10, 10,
        10, 10, 10, 10, 10, 10, 9, 9, 9, 9, 9, 9, 9, 9, 8, 8, 8, 8, 8, 8, 8, 7, 7, 7, 7, 7, 7, 7, 7,
    ];

    internal static readonly byte[] CavsAecPriIdx =
    [
        0, 1, 2, 3, 3, 4,
    ];

    internal static readonly sbyte[] ChromaDec =
    [
        1, 1, 1, -1, 1, 1, 1, 2, 1, -1, 2, 1, 1, 3, 1, -1, 3, 1, 1, 4, 1, -1, 4, 1, 1, 5, 1, -1, 5, 1, 1, 6, 1, -1, 6, 1, 1, 7, 1, -1, 7, 1, 2, 1,
        2, -2, 1, 2, 1, 8, 1, -1, 8, 1, 1, 9, 1, -1, 9, 1, 1, 10, 1, -1, 10, 1, 1, 11, 1, -1, 11, 1, 1, 12, 1, -1, 12, 1, 1, 13, 1, -1, 13, 1, 1,
        14, 1, -1, 14, 1, 1, 15, 1, -1, 15, 1, 3, 1, 3, -3, 1, 3, 1, 16, 1, -1, 16, 1, 1, 17, 1, -1, 17, 1, 1, 18, 1, -1, 18, 1, 1, 19, 1, -1, 19,
        1, 1, 20, 1, -1, 20, 1, 1, 21, 1, -1, 21, 1, 1, 22, 1, -1, 22, 1, 2, 2, 2, -2, 2, 2, 1, 23, 1, -1, 23, 1, 1, 24, 1, -1, 24, 1, 1, 25, 1,
        -1, 25, 1, 4, 1, 3, -4, 1, 3, 0, 0, 0, 0, 5, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, -1, 2, 0, 25, 0, 0, 0,
        1, 1, 0, -1, 1, 0, 1, 2, 0, -1, 2, 0, 2, 1, 1, -2, 1, 1, 1, 3, 0, -1, 3, 0, 1, 4, 0, -1, 4, 0, 1, 5, 0, -1, 5, 0, 1, 6, 0, -1, 6, 0, 3, 1,
        2, -3, 1, 2, 1, 7, 0, -1, 7, 0, 1, 8, 0, -1, 8, 0, 2, 2, 1, -2, 2, 1, 1, 9, 0, -1, 9, 0, 1, 10, 0, -1, 10, 0, 1, 11, 0, -1, 11, 0, 4, 1, 2,
        -4, 1, 2, 1, 12, 0, -1, 12, 0, 1, 13, 0, -1, 13, 0, 1, 14, 0, -1, 14, 0, 2, 3, 1, -2, 3, 1, 1, 15, 0, -1, 15, 0, 2, 4, 1, -2, 4, 1, 5, 1,
        3, -5, 1, 3, 3, 2, 2, -3, 2, 2, 1, 16, 0, -1, 16, 0, 1, 17, 0, -1, 17, 0, 1, 18, 0, -1, 18, 0, 2, 5, 1, -2, 5, 1, 1, 19, 0, -1, 19, 0, 1,
        20, 0, -1, 20, 0, 0, 6, 4, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, -1, -1, -1, -1, -1, -1, 0, 1, 20, 1, 1, 0, -1, 1, 0, 0, 0,
        0, 2, 1, 0, -2, 1, 0, 1, 2, 0, -1, 2, 0, 3, 1, 1, -3, 1, 1, 1, 3, 0, -1, 3, 0, 4, 1, 1, -4, 1, 1, 2, 2, 0, -2, 2, 0, 1, 4, 0, -1, 4, 0, 5,
        1, 2, -5, 1, 2, 1, 5, 0, -1, 5, 0, 3, 2, 1, -3, 2, 1, 2, 3, 0, -2, 3, 0, 1, 6, 0, -1, 6, 0, 6, 1, 2, -6, 1, 2, 1, 7, 0, -1, 7, 0, 2, 4, 0,
        -2, 4, 0, 7, 1, 2, -7, 1, 2, 1, 8, 0, -1, 8, 0, 4, 2, 1, -4, 2, 1, 1, 9, 0, -1, 9, 0, 3, 3, 1, -3, 3, 1, 2, 5, 0, -2, 5, 0, 2, 6, 0, -2, 6,
        0, 8, 1, 2, -8, 1, 2, 1, 10, 0, -1, 10, 0, 1, 11, 0, -1, 11, 0, 9, 1, 2, -9, 1, 2, 5, 2, 2, -5, 2, 2, 3, 4, 1, -3, 4, 1, 0, 10, 6, 4, 4, 3,
        3, 2, 2, 2, 2, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 1, 2, 11, 0, 0, 0, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3,
        1, 0, -3, 1, 0, 4, 1, 0, -4, 1, 0, 1, 2, 0, -1, 2, 0, 5, 1, 1, -5, 1, 1, 2, 2, 0, -2, 2, 0, 6, 1, 1, -6, 1, 1, 1, 3, 0, -1, 3, 0, 7, 1, 1,
        -7, 1, 1, 3, 2, 0, -3, 2, 0, 8, 1, 1, -8, 1, 1, 1, 4, 0, -1, 4, 0, 2, 3, 0, -2, 3, 0, 9, 1, 1, -9, 1, 1, 4, 2, 0, -4, 2, 0, 1, 5, 0, -1, 5,
        0, 10, 1, 1, -10, 1, 1, 3, 3, 0, -3, 3, 0, 5, 2, 1, -5, 2, 1, 2, 4, 0, -2, 4, 0, 11, 1, 1, -11, 1, 1, 1, 6, 0, -1, 6, 0, 12, 1, 1, -12, 1,
        1, 1, 7, 0, -1, 7, 0, 6, 2, 1, -6, 2, 1, 13, 1, 1, -13, 1, 1, 2, 5, 0, -2, 5, 0, 1, 8, 0, -1, 8, 0, 0, 14, 7, 4, 3, 3, 2, 2, 2, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 1, 4, 8, 0, 0, 0, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1, 0, 4,
        1, 0, -4, 1, 0, 5, 1, 0, -5, 1, 0, 6, 1, 0, -6, 1, 0, 7, 1, 0, -7, 1, 0, 8, 1, 0, -8, 1, 0, 1, 2, 0, -1, 2, 0, 9, 1, 0, -9, 1, 0, 10, 1, 0,
        -10, 1, 0, 11, 1, 0, -11, 1, 0, 2, 2, 0, -2, 2, 0, 12, 1, 0, -12, 1, 0, 13, 1, 0, -13, 1, 0, 3, 2, 0, -3, 2, 0, 14, 1, 0, -14, 1, 0, 1, 3,
        0, -1, 3, 0, 15, 1, 0, -15, 1, 0, 4, 2, 0, -4, 2, 0, 16, 1, 0, -16, 1, 0, 17, 1, 0, -17, 1, 0, 5, 2, 0, -5, 2, 0, 1, 4, 0, -1, 4, 0, 2, 3,
        0, -2, 3, 0, 18, 1, 0, -18, 1, 0, 6, 2, 0, -6, 2, 0, 19, 1, 0, -19, 1, 0, 1, 5, 0, -1, 5, 0, 0, 20, 7, 3, 2, 2, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 0, -1, 5,
    ];

    /// <summary>[64][2]</summary>
    internal static readonly byte[] CbpTab =
    [
        63, 0, 15, 15, 31, 63, 47, 31, 0, 16, 14, 32, 13, 47, 11, 13, 7, 14, 5, 11, 10, 12, 8, 5, 12, 10, 61, 7, 4, 48, 55, 3, 1, 2, 2, 8, 59, 4,
        3, 1, 62, 61, 9, 55, 6, 59, 29, 62, 45, 29, 51, 27, 23, 23, 39, 19, 27, 30, 46, 28, 53, 9, 30, 6, 43, 60, 37, 21, 60, 44, 16, 26, 21, 51,
        28, 35, 19, 18, 35, 20, 42, 24, 26, 53, 44, 17, 32, 37, 58, 39, 24, 45, 20, 58, 17, 43, 18, 42, 48, 46, 22, 36, 33, 33, 25, 34, 49, 40, 40,
        52, 36, 49, 34, 50, 50, 56, 52, 25, 54, 22, 41, 54, 56, 57, 38, 41, 57, 38,
    ];

    internal static readonly sbyte[] InterDec =
    [
        1, 1, 1, -1, 1, 1, 1, 2, 1, -1, 2, 1, 1, 3, 1, -1, 3, 1, 1, 4, 1, -1, 4, 1, 1, 5, 1, -1, 5, 1, 1, 6, 1, -1, 6, 1, 1, 7, 1, -1, 7, 1, 1, 8,
        1, -1, 8, 1, 1, 9, 1, -1, 9, 1, 1, 10, 1, -1, 10, 1, 1, 11, 1, -1, 11, 1, 1, 12, 1, -1, 12, 1, 1, 13, 1, -1, 13, 1, 2, 1, 2, -2, 1, 2, 1,
        14, 1, -1, 14, 1, 1, 15, 1, -1, 15, 1, 1, 16, 1, -1, 16, 1, 1, 17, 1, -1, 17, 1, 1, 18, 1, -1, 18, 1, 1, 19, 1, -1, 19, 1, 3, 1, 3, -3, 1,
        3, 1, 20, 1, -1, 20, 1, 1, 21, 1, -1, 21, 1, 2, 2, 2, -2, 2, 2, 1, 22, 1, -1, 22, 1, 1, 23, 1, -1, 23, 1, 1, 24, 1, -1, 24, 1, 1, 25, 1,
        -1, 25, 1, 1, 26, 1, -1, 26, 1, 0, 0, 0, 0, 4, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 3, 0, 26, 1, 1,
        0, -1, 1, 0, 0, 0, 0, 1, 2, 0, -1, 2, 0, 1, 3, 0, -1, 3, 0, 1, 4, 0, -1, 4, 0, 1, 5, 0, -1, 5, 0, 1, 6, 0, -1, 6, 0, 2, 1, 1, -2, 1, 1, 1,
        7, 0, -1, 7, 0, 1, 8, 0, -1, 8, 0, 1, 9, 0, -1, 9, 0, 1, 10, 0, -1, 10, 0, 2, 2, 1, -2, 2, 1, 1, 11, 0, -1, 11, 0, 1, 12, 0, -1, 12, 0, 3,
        1, 2, -3, 1, 2, 1, 13, 0, -1, 13, 0, 1, 14, 0, -1, 14, 0, 2, 3, 1, -2, 3, 1, 1, 15, 0, -1, 15, 0, 2, 4, 1, -2, 4, 1, 1, 16, 0, -1, 16, 0,
        2, 5, 1, -2, 5, 1, 1, 17, 0, -1, 17, 0, 4, 1, 3, -4, 1, 3, 2, 6, 1, -2, 6, 1, 1, 18, 0, -1, 18, 0, 1, 19, 0, -1, 19, 0, 2, 7, 1, -2, 7, 1,
        3, 2, 2, -3, 2, 2, 0, 5, 4, 3, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, -1, -1, -1, -1, -1, -1, -1, 2, 1, 19, 1, 1, 0, -1, 1, 0, 0,
        0, 0, 1, 2, 0, -1, 2, 0, 2, 1, 0, -2, 1, 0, 1, 3, 0, -1, 3, 0, 1, 4, 0, -1, 4, 0, 3, 1, 1, -3, 1, 1, 2, 2, 0, -2, 2, 0, 1, 5, 0, -1, 5, 0,
        1, 6, 0, -1, 6, 0, 1, 7, 0, -1, 7, 0, 2, 3, 0, -2, 3, 0, 4, 1, 2, -4, 1, 2, 1, 8, 0, -1, 8, 0, 3, 2, 1, -3, 2, 1, 2, 4, 0, -2, 4, 0, 1, 9,
        0, -1, 9, 0, 1, 10, 0, -1, 10, 0, 5, 1, 2, -5, 1, 2, 2, 5, 0, -2, 5, 0, 1, 11, 0, -1, 11, 0, 2, 6, 0, -2, 6, 0, 1, 12, 0, -1, 12, 0, 3, 3,
        1, -3, 3, 1, 6, 1, 2, -6, 1, 2, 4, 2, 2, -4, 2, 2, 1, 13, 0, -1, 13, 0, 2, 7, 0, -2, 7, 0, 3, 4, 1, -3, 4, 1, 1, 14, 0, -1, 14, 0, 0, 7, 5,
        4, 4, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 2, 14, 1, 1, 0, -1, 1, 0, 0, 0, 0, 2, 1, 0, -2, 1,
        0, 1, 2, 0, -1, 2, 0, 3, 1, 0, -3, 1, 0, 1, 3, 0, -1, 3, 0, 2, 2, 0, -2, 2, 0, 4, 1, 1, -4, 1, 1, 1, 4, 0, -1, 4, 0, 5, 1, 1, -5, 1, 1, 1,
        5, 0, -1, 5, 0, 3, 2, 0, -3, 2, 0, 2, 3, 0, -2, 3, 0, 1, 6, 0, -1, 6, 0, 6, 1, 1, -6, 1, 1, 2, 4, 0, -2, 4, 0, 1, 7, 0, -1, 7, 0, 4, 2, 1,
        -4, 2, 1, 7, 1, 2, -7, 1, 2, 3, 3, 0, -3, 3, 0, 1, 8, 0, -1, 8, 0, 2, 5, 0, -2, 5, 0, 8, 1, 2, -8, 1, 2, 1, 9, 0, -1, 9, 0, 3, 4, 0, -3, 4,
        0, 2, 6, 0, -2, 6, 0, 5, 2, 1, -5, 2, 1, 1, 10, 0, -1, 10, 0, 9, 1, 2, -9, 1, 2, 4, 3, 1, -4, 3, 1, 0, 10, 6, 5, 4, 3, 3, 2, 2, 2, 2, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 3, 10, 1, 1, 0, -1, 1, 0, 0, 0, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1, 0, 1,
        2, 0, -1, 2, 0, 4, 1, 0, -4, 1, 0, 5, 1, 0, -5, 1, 0, 2, 2, 0, -2, 2, 0, 1, 3, 0, -1, 3, 0, 6, 1, 0, -6, 1, 0, 3, 2, 0, -3, 2, 0, 7, 1, 1,
        -7, 1, 1, 1, 4, 0, -1, 4, 0, 8, 1, 1, -8, 1, 1, 2, 3, 0, -2, 3, 0, 4, 2, 0, -4, 2, 0, 1, 5, 0, -1, 5, 0, 9, 1, 1, -9, 1, 1, 5, 2, 0, -5, 2,
        0, 2, 4, 0, -2, 4, 0, 1, 6, 0, -1, 6, 0, 10, 1, 2, -10, 1, 2, 3, 3, 0, -3, 3, 0, 11, 1, 2, -11, 1, 2, 1, 7, 0, -1, 7, 0, 6, 2, 0, -6, 2, 0,
        3, 4, 0, -3, 4, 0, 2, 5, 0, -2, 5, 0, 12, 1, 2, -12, 1, 2, 4, 3, 0, -4, 3, 0, 0, 13, 7, 5, 4, 3, 2, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 6, 7, 0, 0, 0, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1, 0, 4, 1, 0, -4, 1, 0, 5, 1,
        0, -5, 1, 0, 1, 2, 0, -1, 2, 0, 6, 1, 0, -6, 1, 0, 7, 1, 0, -7, 1, 0, 8, 1, 0, -8, 1, 0, 2, 2, 0, -2, 2, 0, 9, 1, 0, -9, 1, 0, 1, 3, 0, -1,
        3, 0, 10, 1, 1, -10, 1, 1, 3, 2, 0, -3, 2, 0, 11, 1, 1, -11, 1, 1, 4, 2, 0, -4, 2, 0, 12, 1, 1, -12, 1, 1, 1, 4, 0, -1, 4, 0, 2, 3, 0, -2,
        3, 0, 13, 1, 1, -13, 1, 1, 5, 2, 0, -5, 2, 0, 14, 1, 1, -14, 1, 1, 6, 2, 0, -6, 2, 0, 1, 5, 0, -1, 5, 0, 15, 1, 1, -15, 1, 1, 3, 3, 0, -3,
        3, 0, 16, 1, 1, -16, 1, 1, 2, 4, 0, -2, 4, 0, 7, 2, 0, -7, 2, 0, 0, 17, 8, 4, 3, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, 2, 9, 5, 0, 0, 0, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1, 0, 4, 1, 0, -4, 1, 0, 5, 1, 0, -5, 1,
        0, 6, 1, 0, -6, 1, 0, 7, 1, 0, -7, 1, 0, 1, 2, 0, -1, 2, 0, 8, 1, 0, -8, 1, 0, 9, 1, 0, -9, 1, 0, 10, 1, 0, -10, 1, 0, 11, 1, 0, -11, 1, 0,
        12, 1, 0, -12, 1, 0, 2, 2, 0, -2, 2, 0, 13, 1, 0, -13, 1, 0, 1, 3, 0, -1, 3, 0, 14, 1, 0, -14, 1, 0, 15, 1, 0, -15, 1, 0, 3, 2, 0, -3, 2,
        0, 16, 1, 0, -16, 1, 0, 17, 1, 0, -17, 1, 0, 18, 1, 0, -18, 1, 0, 4, 2, 0, -4, 2, 0, 19, 1, 0, -19, 1, 0, 20, 1, 0, -20, 1, 0, 2, 3, 0, -2,
        3, 0, 1, 4, 0, -1, 4, 0, 5, 2, 0, -5, 2, 0, 21, 1, 0, -21, 1, 0, 0, 22, 6, 3, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, 2, -1, 4,
    ];

    internal static readonly byte[] Scan3x3 =
    [
        4, 5, 7, 8,
    ];

    internal static readonly sbyte[] IntraDec =
    [
        1, 1, 1, -1, 1, 1, 1, 2, 1, -1, 2, 1, 1, 3, 1, -1, 3, 1, 1, 4, 1, -1, 4, 1, 1, 5, 1, -1, 5, 1, 1, 6, 1, -1, 6, 1, 1, 7, 1, -1, 7, 1, 1, 8,
        1, -1, 8, 1, 1, 9, 1, -1, 9, 1, 1, 10, 1, -1, 10, 1, 1, 11, 1, -1, 11, 1, 2, 1, 2, -2, 1, 2, 1, 12, 1, -1, 12, 1, 1, 13, 1, -1, 13, 1, 1,
        14, 1, -1, 14, 1, 1, 15, 1, -1, 15, 1, 2, 2, 2, -2, 2, 2, 1, 16, 1, -1, 16, 1, 1, 17, 1, -1, 17, 1, 3, 1, 3, -3, 1, 3, 1, 18, 1, -1, 18, 1,
        1, 19, 1, -1, 19, 1, 2, 3, 2, -2, 3, 2, 1, 20, 1, -1, 20, 1, 1, 21, 1, -1, 21, 1, 2, 4, 2, -2, 4, 2, 1, 22, 1, -1, 22, 1, 2, 5, 2, -2, 5,
        2, 1, 23, 1, -1, 23, 1, 0, 0, 0, 0, 4, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, -1, -1, -1, 2, 0, 23, 1, 1, 0, -1,
        1, 0, 1, 2, 0, -1, 2, 0, 2, 1, 1, -2, 1, 1, 1, 3, 0, -1, 3, 0, 0, 0, 0, 1, 4, 0, -1, 4, 0, 1, 5, 0, -1, 5, 0, 1, 6, 0, -1, 6, 0, 3, 1, 2,
        -3, 1, 2, 2, 2, 1, -2, 2, 1, 1, 7, 0, -1, 7, 0, 1, 8, 0, -1, 8, 0, 1, 9, 0, -1, 9, 0, 2, 3, 1, -2, 3, 1, 4, 1, 2, -4, 1, 2, 1, 10, 0, -1,
        10, 0, 1, 11, 0, -1, 11, 0, 2, 4, 1, -2, 4, 1, 3, 2, 2, -3, 2, 2, 1, 12, 0, -1, 12, 0, 2, 5, 1, -2, 5, 1, 5, 1, 3, -5, 1, 3, 1, 13, 0, -1,
        13, 0, 2, 6, 1, -2, 6, 1, 1, 14, 0, -1, 14, 0, 2, 7, 1, -2, 7, 1, 2, 8, 1, -2, 8, 1, 3, 3, 2, -3, 3, 2, 6, 1, 3, -6, 1, 3, 1, 15, 0, -1,
        15, 0, 0, 7, 4, 4, 3, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 1, 15, 1, 1, 0, -1, 1, 0, 2, 1, 0,
        -2, 1, 0, 1, 2, 0, -1, 2, 0, 3, 1, 1, -3, 1, 1, 0, 0, 0, 1, 3, 0, -1, 3, 0, 2, 2, 0, -2, 2, 0, 4, 1, 1, -4, 1, 1, 1, 4, 0, -1, 4, 0, 5, 1,
        2, -5, 1, 2, 1, 5, 0, -1, 5, 0, 3, 2, 1, -3, 2, 1, 2, 3, 0, -2, 3, 0, 1, 6, 0, -1, 6, 0, 6, 1, 2, -6, 1, 2, 2, 4, 0, -2, 4, 0, 1, 7, 0, -1,
        7, 0, 4, 2, 1, -4, 2, 1, 7, 1, 2, -7, 1, 2, 3, 3, 1, -3, 3, 1, 2, 5, 0, -2, 5, 0, 1, 8, 0, -1, 8, 0, 2, 6, 0, -2, 6, 0, 8, 1, 3, -8, 1, 3,
        1, 9, 0, -1, 9, 0, 5, 2, 2, -5, 2, 2, 3, 4, 1, -3, 4, 1, 2, 7, 0, -2, 7, 0, 9, 1, 3, -9, 1, 3, 1, 10, 0, -1, 10, 0, 0, 10, 6, 4, 4, 3, 3,
        3, 2, 2, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 2, 10, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1,
        0, 1, 2, 0, -1, 2, 0, 0, 0, 0, 4, 1, 0, -4, 1, 0, 5, 1, 1, -5, 1, 1, 2, 2, 0, -2, 2, 0, 1, 3, 0, -1, 3, 0, 6, 1, 1, -6, 1, 1, 3, 2, 0, -3,
        2, 0, 7, 1, 1, -7, 1, 1, 1, 4, 0, -1, 4, 0, 8, 1, 2, -8, 1, 2, 2, 3, 0, -2, 3, 0, 4, 2, 0, -4, 2, 0, 1, 5, 0, -1, 5, 0, 9, 1, 2, -9, 1, 2,
        5, 2, 1, -5, 2, 1, 2, 4, 0, -2, 4, 0, 10, 1, 2, -10, 1, 2, 3, 3, 0, -3, 3, 0, 1, 6, 0, -1, 6, 0, 11, 1, 3, -11, 1, 3, 6, 2, 1, -6, 2, 1, 1,
        7, 0, -1, 7, 0, 2, 5, 0, -2, 5, 0, 3, 4, 0, -3, 4, 0, 12, 1, 3, -12, 1, 3, 4, 3, 0, -4, 3, 0, 0, 13, 7, 5, 4, 3, 2, 2, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 4, 7, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1, 0, 0, 0, 0, 4, 1, 0,
        -4, 1, 0, 5, 1, 0, -5, 1, 0, 6, 1, 0, -6, 1, 0, 1, 2, 0, -1, 2, 0, 7, 1, 0, -7, 1, 0, 8, 1, 1, -8, 1, 1, 2, 2, 0, -2, 2, 0, 9, 1, 1, -9, 1,
        1, 10, 1, 1, -10, 1, 1, 1, 3, 0, -1, 3, 0, 3, 2, 0, -3, 2, 0, 11, 1, 2, -11, 1, 2, 4, 2, 0, -4, 2, 0, 12, 1, 2, -12, 1, 2, 13, 1, 2, -13,
        1, 2, 5, 2, 0, -5, 2, 0, 1, 4, 0, -1, 4, 0, 2, 3, 0, -2, 3, 0, 14, 1, 2, -14, 1, 2, 6, 2, 0, -6, 2, 0, 15, 1, 2, -15, 1, 2, 16, 1, 2, -16,
        1, 2, 3, 3, 0, -3, 3, 0, 1, 5, 0, -1, 5, 0, 7, 2, 0, -7, 2, 0, 17, 1, 2, -17, 1, 2, 0, 18, 8, 4, 2, 2, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 7, 5, 0, 0, 0, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1, 0, 4, 1, 0, -4, 1,
        0, 5, 1, 0, -5, 1, 0, 6, 1, 0, -6, 1, 0, 7, 1, 0, -7, 1, 0, 8, 1, 0, -8, 1, 0, 9, 1, 0, -9, 1, 0, 10, 1, 0, -10, 1, 0, 1, 2, 0, -1, 2, 0,
        11, 1, 1, -11, 1, 1, 12, 1, 1, -12, 1, 1, 13, 1, 1, -13, 1, 1, 2, 2, 0, -2, 2, 0, 14, 1, 1, -14, 1, 1, 15, 1, 1, -15, 1, 1, 3, 2, 0, -3, 2,
        0, 16, 1, 1, -16, 1, 1, 1, 3, 0, -1, 3, 0, 17, 1, 1, -17, 1, 1, 4, 2, 0, -4, 2, 0, 18, 1, 1, -18, 1, 1, 5, 2, 0, -5, 2, 0, 19, 1, 1, -19,
        1, 1, 20, 1, 1, -20, 1, 1, 6, 2, 0, -6, 2, 0, 21, 1, 1, -21, 1, 1, 2, 3, 0, -2, 3, 0, 0, 22, 7, 3, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, 10, 3, 0, 0, 0, 1, 1, 0, -1, 1, 0, 2, 1, 0, -2, 1, 0, 3, 1, 0, -3, 1, 0, 4, 1, 0,
        -4, 1, 0, 5, 1, 0, -5, 1, 0, 6, 1, 0, -6, 1, 0, 7, 1, 0, -7, 1, 0, 8, 1, 0, -8, 1, 0, 9, 1, 0, -9, 1, 0, 10, 1, 0, -10, 1, 0, 11, 1, 0,
        -11, 1, 0, 12, 1, 0, -12, 1, 0, 13, 1, 0, -13, 1, 0, 14, 1, 0, -14, 1, 0, 15, 1, 0, -15, 1, 0, 16, 1, 0, -16, 1, 0, 1, 2, 0, -1, 2, 0, 17,
        1, 0, -17, 1, 0, 18, 1, 0, -18, 1, 0, 19, 1, 0, -19, 1, 0, 20, 1, 0, -20, 1, 0, 21, 1, 0, -21, 1, 0, 2, 2, 0, -2, 2, 0, 22, 1, 0, -22, 1,
        0, 23, 1, 0, -23, 1, 0, 24, 1, 0, -24, 1, 0, 25, 1, 0, -25, 1, 0, 3, 2, 0, -3, 2, 0, 26, 1, 0, -26, 1, 0, 0, 27, 4, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 2, -1, 2,
    ];

    internal static readonly byte[] MvScan =
    [
        MV_FWD_X0, MV_FWD_X1, MV_FWD_X2, MV_FWD_X3,
    ];

    /// <summary>[4][6]</summary>
    internal static readonly byte[] DecodeWeightingQuantWqParam =
    [
        128, 98, 106, 116, 116, 128, 135, 143, 143, 160, 160, 213, 128, 98, 106, 116, 116, 128, 128, 128, 128, 128, 128, 128,
    ];

    /// <summary>[4][64]</summary>
    internal static readonly byte[] DecodeWeightingQuantWqModel =
    [
        0, 0, 0, 4, 4, 4, 5, 5, 0, 0, 3, 3, 3, 3, 5, 5, 0, 3, 2, 2, 1, 1, 5, 5, 4, 3, 2, 2, 1, 5, 5, 5, 4, 3, 1, 1, 5, 5, 5, 5, 4, 3, 1, 5, 5, 5,
        5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
        0, 0, 0, 4, 4, 4, 5, 5, 0, 0, 4, 4, 4, 4, 5, 5, 0, 3, 2, 2, 2, 1, 5, 5, 3, 3, 2, 2, 1, 5, 5, 5, 3, 3, 2, 1, 5, 5, 5, 5, 3, 3, 1, 5, 5, 5,
        5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
        0, 0, 0, 4, 4, 3, 5, 5, 0, 0, 4, 4, 3, 2, 5, 5, 0, 4, 4, 3, 2, 1, 5, 5, 4, 4, 3, 2, 1, 5, 5, 5, 4, 3, 2, 1, 5, 5, 5, 5, 3, 2, 1, 5, 5, 5,
        5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
        0, 0, 0, 3, 2, 1, 5, 5, 0, 0, 4, 3, 2, 1, 5, 5, 0, 4, 4, 3, 2, 1, 5, 5, 3, 3, 3, 3, 2, 5, 5, 5, 2, 2, 2, 2, 5, 5, 5, 5, 1, 1, 1, 5, 5, 5,
        5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
    ];
}
