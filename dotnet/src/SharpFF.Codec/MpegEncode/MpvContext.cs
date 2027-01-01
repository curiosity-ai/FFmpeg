// Port of the data structures of libavcodec/mpegvideoenc.h, mpegvideo.h and motion_est.h (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Mpeg4;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

internal struct Vec(int x, int y)
{
    public short X = (short)x, Y = (short)y;
}

internal enum OutFormat { Mpeg1, H261, H263, Mjpeg, SpeedHq }

/// <summary>CANDIDATE_MB_TYPE_*.</summary>
internal static class Cand
{
    public const int Intra = 1, Inter = 2, Inter4V = 4, Skipped = 8, Direct = 16, Forward = 32, Backward = 64, Bidir = 128,
        InterI = 256, ForwardI = 512, BackwardI = 1024, BidirI = 2048, Direct0 = 4096;
}

/// <summary>AV_CODEC_FLAG_*.</summary>
[Flags]
internal enum Flag
{
    None = 0, QScale = 1 << 1, Mv4 = 1 << 2, OutputCorrupt = 1 << 3, QPel = 1 << 4, Pass1 = 1 << 9, Pass2 = 1 << 10, Loop = 1 << 11, Gray = 1 << 13,
    Psnr = 1 << 15, IlDct = 1 << 18, LowDelay = 1 << 19, GlobalHeader = 1 << 22, BitExact = 1 << 23, AcPred = 1 << 24, IlMe = 1 << 29, ClosedGop = 1 << 31,
}

/// <summary>FF_MPV_FLAG_*.</summary>
internal static class MpvFlag
{
    public const int SkipRd = 1, StrictGop = 2, QpRd = 4, CbpRd = 8, NAq = 16, Mv0 = 32;
}

/// <summary>A picture buffer: the three planes in one array, surrounded by an edge.</summary>
internal sealed class EncPic
{
    public const int Edge = 32;
    public byte[] B = [];
    public int O0, O1, O2, Line, UvLine;

    // properties of the frame
    public PictureType Type;
    public int Quality;
    public long Pts, Duration;
    public bool Key, Reference;
    public int DisplayNumber, CodedNumber, BFrameScore;
    public object? Opaque;
    public bool Interlaced, TopFieldFirst;
    public int RepeatPict;
    public List<SideData>? SideData;

    // per macroblock tables; see MpvEnc for the index origins
    public sbyte[] QScale = [];
    public uint[] MbType = [];
    public byte[] MbSkip = [];
    /// <summary>field_select of the first two field vectors of each macroblock.</summary>
    public byte[] FieldRef = [];
    public Vec[] MotionVal = [], MotionVal1 = [];

    public int Plane(int i) => i == 0 ? O0 : i == 1 ? O1 : O2;
    public int Stride(int i) => i == 0 ? Line : UvLine;
}

/// <summary>
/// State of one slice context: MpegEncContext, MPVEncContext and MotionEstContext in one. Block indexes (motion vectors, DC and AC
/// predictors) are biased by <see cref="BIdx"/>, macroblock motion vector tables by <see cref="MvO"/>.
/// </summary>
internal sealed partial class MpvContext
{
    public const int DirForward = 1, DirBackward = 2, MvDirect = 4;
    public const int Mv16x16 = 0, Mv8x8 = 1, Mv16x8 = 2, MvField = 3, MvDmv = 4;
    public const uint MbIntra4x4 = 1, Mb16x16 = 1 << 3, Mb8x8 = 1 << 6, MbInterlaced = 1 << 7, MbDirect = 1 << 8, MbH261Fil = 1 << 9,
        MbForwardMv = 1 << 12, MbBackwardMv = 1 << 13, MbBidirMv = MbForwardMv | MbBackwardMv, MbTypeSkip = 1 << 17, MbAcPred = 1 << 18, IntraMask = 7;

    public MpvEnc M = null!;

    // ---- dimensions
    public int Width, Height, MbWidth, MbHeight, MbStride, B8Stride, MbNum, HEdgePos, VEdgePos;
    public int Line, UvLine, ChromaXShift, ChromaYShift, ChromaFormat; // 1 = 420, 2 = 422, 3 = 444
    public int BIdx, MvO;

    // ---- pictures
    public EncPic New = null!, Cur = null!;
    public EncPic? Last, Next;
    public PictureType PictType;
    public int PictureNumber;

    // ---- macroblock position and state
    public int StartMbY, EndMbY, MbX, MbY, ResyncMbX, ResyncMbY;
    public bool FirstSliceLine;
    public int[] BlockIndex = new int[6];
    public int Dest0, Dest1, Dest2;
    /// <summary>Buffer that Dest0..2 point into (the picture or the RD scratch buffer).</summary>
    public byte[] DestB = [];
    public int QScale, ChromaQScale, YDcScale, CDcScale;
    public byte[] YDcScaleTable = [], CDcScaleTable = [], ChromaQScaleTable = [];
    public uint Lambda, Lambda2;
    public int DQuant;
    public uint SkipDct;
    public bool MbIntra, MbSkipped, InterlacedDct, NoRounding;
    public int MvType, MvDir, LastMvDir;
    /// <summary>mv[dir][block][xy] as dir * 8 + block * 2 + xy.</summary>
    public int[] Mv = new int[16];
    /// <summary>last_mv[dir][n][xy] as dir * 4 + n * 2 + xy.</summary>
    public int[] LastMv = new int[8];
    public int[] FieldSelect = new int[4];
    public int[] BlockLastIndex = new int[12];
    public int[] CodedScore = new int[12];
    public int FCode = 1, BCode = 1;

    // ---- coefficients
    public short[] Blocks = new short[2 * 12 * 64];
    public int BlockBase;

    // ---- prediction tables (own per slice where C has them per slice)
    public short[] DcVal = [], AcVal = [];
    public byte[] CodedBlock = [], MbIntraTable = [];

    // ---- bit output and statistics
    public PutBits Pb, Pb2, TexPb;
    public int PtrLastGob;
    /// <summary>Start of the bytes that MJPEG still has to escape.</summary>
    public int EscPos;
    public int MvBits, ITexBits, PTexBits, ICount, MiscBits, LastBits, MbSkipRun, Esc3LevelLength;
    public int[] LastDc = new int[3];
    public long[] EncodingError = new long[3];
    public int PrevMbInfo, LastMbInfo, MbInfoSize;
    public byte[]? MbInfoData;

    // ---- noise reduction
    public int[]? DctErrorSum;
    public int[] DctCount = new int[2];

    // ---- MPEG-4 timing and flags
    public long Time, LastNonBTime;
    public int PpTime, PbTime, TimeBase, LastTimeBase;
    public bool PartitionedFrame;
    public bool AcPred;
    public int H263Pred;

    // ---- MPEG-1/2
    public bool ProgressiveFrame, FramePredFrameDct;

    // ---- scratch
    /// <summary>me.scratchpad and me.temp, rd_scratchpad, edge emulation buffer.</summary>
    public byte[] Scratch = [], RdScratch = [], EdgeBuf = [], EmuIn = [];
    private byte[] _qpelTmp = new byte[QpelDsp.ScratchSize];

    // ---- shared tables of the encoder
    public ushort[] MbType = [], MbVar = [], McMbVar = [];
    public byte[] MbMean = [];
    public int[] LambdaTable = [];
    public Vec[] PMvTable = [], BForwMvTable = [], BBackMvTable = [], BBidirForwMvTable = [], BBidirBackMvTable = [], BDirectMvTable = [];
    /// <summary>[field][select] and [dir * 4 + field * 2 + select].</summary>
    public Vec[][] PFieldMvTable = [], BFieldMvTable = [];
    public byte[][] PFieldSelect = [], BFieldSelect = [];

    public Span<short> Block(int i) => Blocks.AsSpan(BlockBase + i * 64, 64);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Xy() => MbX + MbY * MbStride;

    /// <summary>Copies everything that ff_update_duplicate_context shares from the main context and keeps the own buffers.</summary>
    public MpvContext Duplicate(MpvContext old)
    {
        var d = (MpvContext)MemberwiseClone();
        (d.StartMbY, d.EndMbY) = (old.StartMbY, old.EndMbY);
        d.BlockIndex = old.BlockIndex;
        d.Mv = old.Mv;
        d.LastMv = old.LastMv;
        d.FieldSelect = old.FieldSelect;
        d.BlockLastIndex = old.BlockLastIndex;
        d.CodedScore = old.CodedScore;
        d.Blocks = old.Blocks;
        d.DcVal = old.DcVal;
        d.AcVal = old.AcVal;
        d.LastDc = old.LastDc;
        d.EncodingError = old.EncodingError;
        d.DctErrorSum = old.DctErrorSum;
        d.DctCount = old.DctCount;
        d.Scratch = old.Scratch;
        d.RdScratch = old.RdScratch;
        d.EdgeBuf = old.EdgeBuf;
        d.EmuIn = old.EmuIn;
        d._pb = old._pb;
        d._pb2 = old._pb2;
        d._tex = old._tex;
        d._weight = old._weight;
        d._orig = old._orig;
        d._qpDc = old._qpDc;
        d._qpAc = old._qpAc;
        d._tmpBlock = old._tmpBlock;
        d._rdTmp = old._rdTmp;
        d._qpelTmp = old._qpelTmp;
        d._backup = old._backup;
        d._best = old._best;
        d._bitBuf = old._bitBuf;
        d.CodecState = old.CodecState;
        // ff_update_duplicate_context copies MpegEncContext only: what is in MPVEncContext and MotionEstContext stays
        d.PictureNumber = old.PictureNumber;
        (d.FCode, d.BCode, d.DQuant, d.SkipDct, d.LastMvDir, d.MbSkipRun) = (old.FCode, old.BCode, old.DQuant, old.SkipDct, old.LastMvDir, old.MbSkipRun);
        d.InitMotionEstBuffers(old);
        (d.Pb, d.Pb2, d.TexPb) = (old.Pb, old.Pb2, old.TexPb);
        return d;
    }

    /// <summary>Private state of the codec for this slice context.</summary>
    public object? CodecState;

    /// <summary>ff_init_block_index.</summary>
    public void InitBlockIndex()
    {
        int w = B8Stride, b = BIdx;
        BlockIndex[0] = b + w * (MbY * 2) - 2 + MbX * 2;
        BlockIndex[1] = b + w * (MbY * 2) - 1 + MbX * 2;
        BlockIndex[2] = b + w * (MbY * 2 + 1) - 2 + MbX * 2;
        BlockIndex[3] = b + w * (MbY * 2 + 1) - 1 + MbX * 2;
        BlockIndex[4] = b + MbStride * (MbY + 1) + B8Stride * MbHeight * 2 + MbX - 1;
        BlockIndex[5] = b + MbStride * (MbY + MbHeight + 2) + B8Stride * MbHeight * 2 + MbX - 1;
        DestB = Cur.B;
        Dest0 = Cur.O0 + MbY * 16 * Line + (MbX - 1) * 16;
        int cw = 16 >> ChromaXShift, ch = 16 >> ChromaYShift;
        Dest1 = Cur.O1 + MbY * ch * UvLine + (MbX - 1) * cw;
        Dest2 = Cur.O2 + MbY * ch * UvLine + (MbX - 1) * cw;
    }

    /// <summary>ff_update_block_index.</summary>
    public void UpdateBlockIndex()
    {
        var b = BlockIndex;
        b[0] += 2;
        b[1] += 2;
        b[2] += 2;
        b[3] += 2;
        b[4]++;
        b[5]++;
        Dest0 += 16;
        Dest1 += 16 >> ChromaXShift;
        Dest2 += 16 >> ChromaXShift;
    }

    /// <summary>ff_set_qscale.</summary>
    public void SetQScale(int q)
    {
        q = Math.Clamp(q, 1, 31);
        QScale = q;
        ChromaQScale = ChromaQScaleTable[q];
        YDcScale = YDcScaleTable[q];
        CDcScale = CDcScaleTable[ChromaQScale];
    }
}
