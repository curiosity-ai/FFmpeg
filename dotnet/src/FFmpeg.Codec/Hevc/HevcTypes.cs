// Port of the data structures of libavcodec/hevc/hevc.h and hevcdec.h (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using FFmpeg.Codec.H264;
using FFmpeg.Codec.Threading;
using FFmpeg.Util;

namespace FFmpeg.Codec.Hevc;

internal static class NalUnit
{
    public const int TrailN = 0, TrailR = 1, TsaN = 2, StsaN = 4, RadlN = 6, RadlR = 7, RaslN = 8, RaslR = 9;
    public const int BlaWLp = 16, BlaWRadl = 17, BlaNLp = 18, IdrWRadl = 19, IdrNLp = 20, Cra = 21, RsvIrap23 = 23;
    public const int Vps = 32, Sps = 33, Pps = 34, Aud = 35, Eos = 36, Eob = 37, Fd = 38, SeiPrefix = 39, SeiSuffix = 40;

    public static bool IsIrap(int t) => t is >= BlaWLp and <= RsvIrap23;
    public static bool IsIdr(int t) => t is IdrWRadl or IdrNLp;
    public static bool IsBla(int t) => t is >= BlaWLp and <= BlaNLp;
    /// <summary>The slice types the decoder handles; reserved ones are skipped.</summary>
    public static bool IsSlice(int t) => t is <= RaslR or (>= BlaWLp and <= Cra);

    /// <summary>is_prev_tid0_pic (8.3.1).</summary>
    public static bool IsPrevTid0(int t, int temporalId) =>
        temporalId == 0 && t is not (TrailN or TsaN or StsaN or RadlN or RadlR or RaslN or RaslR);
}

internal static class SliceType
{
    public const int B = 0, P = 1, I = 2;
}

internal static class PredMode
{
    public const int Inter = 0, Intra = 1, Skip = 2;
}

internal static class Part
{
    public const int P2Nx2N = 0, P2NxN = 1, PNx2N = 2, PNxN = 3, P2NxnU = 4, P2NxnD = 5, PnLx2N = 6, PnRx2N = 7;
}

internal static class SaoType
{
    public const int NotApplied = 0, Band = 1, Edge = 2, Applied = 3;
}

/// <summary>MvField. The picture stores the vectors and <see cref="Info"/> in two arrays.</summary>
internal struct MvField
{
    /// <summary>Horizontal component in the low, vertical in the high 16 bits.</summary>
    public uint Mv0, Mv1;
    public int Ref0, Ref1;
    /// <summary>Bit 0: list 0, bit 1: list 1; 0 is intra.</summary>
    public int Pred;

    public readonly ulong Mvs { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Mv0 | (ulong)Mv1 << 32; }
    public readonly ushort Info { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => (ushort)(Pred | Ref0 << 4 | Ref1 << 8); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static MvField From(ulong mv, int info) =>
        new() { Mv0 = (uint)mv, Mv1 = (uint)(mv >> 32), Pred = info & 3, Ref0 = info >> 4 & 15, Ref1 = info >> 8 & 15 };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Pack(int x, int y) => (ushort)x | (uint)y << 16;
}

/// <summary>RefPicListTab: both reference lists of one slice, entry i of list l at l * 16 + i.</summary>
internal sealed class RefPicLists
{
    public readonly int[] Poc = new int[32];
    public readonly bool[] LongTerm = new bool[32];
    public readonly HevcFrame?[] Ref = new HevcFrame?[32];
    public readonly int[] Count = new int[2];

    public void Clear()
    {
        Array.Clear(Poc);
        Array.Clear(LongTerm);
        Array.Clear(Ref);
        Count[0] = Count[1] = 0;
    }
}

/// <summary>Per picture motion data, recycled through a stack.</summary>
internal sealed class MotionTables
{
    public ulong[] Mv = [];
    public ushort[] Info = [];
    /// <summary>Slice index into <see cref="Rpl"/> of every CTB in tile scan.</summary>
    public int[] RplTab = [];
    public readonly List<RefPicLists> Rpl = [];

    /// <summary>Makes the lists up to <paramref name="count"/> available; new ones are empty.</summary>
    public void SetListCount(int count)
    {
        if (count == 1) _lists = 0;
        while (Rpl.Count < count) Rpl.Add(new());
        for (; _lists < count; _lists++) Rpl[_lists].Clear();
    }

    private int _lists;

    private Stack<MotionTables> _pool = null!;

    /// <summary>The tables of a pool have the same size.</summary>
    public static MotionTables Get(Stack<MotionTables> pool, int puCount, int ctbCount)
    {
        lock (pool)
            if (pool.TryPop(out var t)) return t;
        return new() { Mv = new ulong[puCount], Info = new ushort[puCount], RplTab = new int[ctbCount], _pool = pool };
    }

    public void Release()
    {
        lock (_pool) _pool.Push(this);
    }
}

/// <summary>HEVCFrame: one slot of the decoded picture buffer.</summary>
internal sealed class HevcFrame
{
    public const int FlagOutput = 1, FlagShortRef = 2, FlagLongRef = 4, FlagUnavailable = 8, FlagCorrupt = 16;

    public readonly Frame F = new();
    /// <summary>The picture that is output instead of <see cref="F"/> if <see cref="Grain"/> is set.</summary>
    public readonly Frame GrainFrame = new();
    public GrainModel? Grain;
    /// <summary>The slot holds a picture.</summary>
    public bool InUse;
    public int Flags, Poc;
    public HevcPps? Pps;
    /// <summary>For the second layer: the DPB slot of the base layer picture of the same access unit, else -1.</summary>
    public int BaseLayerSlot = -1;
    public MotionTables? Motion;
    /// <summary>Lists of the current slice.</summary>
    public RefPicLists? RefPicList;
    public readonly byte[][] Buf = [[], [], []];
    public readonly int[] Off = new int[3], Stride = new int[3];
    /// <summary>Number of finished lines.</summary>
    public readonly RowProgress Progress = new();
    /// <summary>The buffer slot and the jobs that use this picture.</summary>
    private int _refs;

    public void AddRef() => Interlocked.Increment(ref _refs);
    public bool Release() => Interlocked.Decrement(ref _refs) == 0;

    public void SetPlanes()
    {
        for (int i = 0; i < 3; i++)
        {
            bool has = i < F.PlaneCount;
            Buf[i] = has ? F.Planes[i].Buffer!.Array : [];
            Off[i] = has ? F.Planes[i].Offset : 0;
            Stride[i] = has ? F.Planes[i].Stride : 0;
        }
    }

    /// <summary>ff_hevc_get_ref_list.</summary>
    public RefPicLists GetRefList(int x, int y)
    {
        var sps = Pps!.Sps;
        int ts = Pps.CtbAddrRsToTs[(y >> sps.Log2CtbSize) * sps.CtbWidth + (x >> sps.Log2CtbSize)];
        return Motion!.Rpl[Motion.RplTab[ts]];
    }
}

/// <summary>The picture sized arrays of HEVCLayerContext, valid for one SPS.</summary>
internal sealed class PicArrays
{
    public readonly HevcSps Sps;
    // SAO parameters; [ctb * 3 + plane], offsets [(ctb * 3 + plane) * 5 + category]
    public readonly byte[] SaoTypes, SaoEoClass, SaoBand;
    public readonly short[] SaoOffset;
    public readonly sbyte[] BetaOffset, TcOffset;
    public readonly bool[] FilterSliceEdges;
    public readonly byte[] SkipFlag, CtDepth, CbfLuma, Ipm, IsPcm;
    public readonly int[] SliceAddress;
    public readonly sbyte[] QpY;
    public readonly byte[] HorizontalBs, VerticalBs;
    public readonly int BsWidth;
    /// <summary>Rows/columns saved before SAO: two lines per CTB row/column.</summary>
    public readonly byte[][] SaoH = [[], [], []], SaoV = [[], [], []];

    public PicArrays(HevcSps sps)
    {
        Sps = sps;
        int ctbs = sps.CtbCount;
        SaoTypes = new byte[ctbs * 3];
        SaoEoClass = new byte[ctbs * 3];
        SaoBand = new byte[ctbs * 3];
        SaoOffset = new short[ctbs * 15];
        BetaOffset = new sbyte[ctbs];
        TcOffset = new sbyte[ctbs];
        FilterSliceEdges = new bool[ctbs];
        SliceAddress = new int[ctbs];
        SkipFlag = new byte[sps.MinCbWidth * sps.MinCbHeight];
        CtDepth = new byte[sps.MinCbWidth * sps.MinCbHeight];
        QpY = new sbyte[sps.MinCbWidth * sps.MinCbHeight];
        CbfLuma = new byte[sps.MinTbWidth * sps.MinTbHeight];
        Ipm = new byte[sps.MinPuWidth * sps.MinPuHeight];
        IsPcm = new byte[sps.MinPuWidth * sps.MinPuHeight];
        BsWidth = (sps.Width >> 2) + 1;
        int bs = BsWidth * ((sps.Height >> 2) + 1);
        HorizontalBs = new byte[bs];
        VerticalBs = new byte[bs];
        if (!sps.SaoEnabled) return;
        for (int c = 0; c < (sps.ChromaFormatIdc != 0 ? 3 : 1); c++)
        {
            int w = sps.Width >> (c > 0 ? sps.HShift : 0), h = sps.Height >> (c > 0 ? sps.VShift : 0);
            SaoH[c] = new byte[w * 2 * sps.CtbHeight << sps.PixelShift];
            SaoV[c] = new byte[h * 2 * sps.CtbWidth << sps.PixelShift];
        }
    }

    public void StartPicture()
    {
        HorizontalBs.AsSpan().Clear();
        VerticalBs.AsSpan().Clear();
        CbfLuma.AsSpan().Clear();
        IsPcm.AsSpan().Clear();
        SliceAddress.AsSpan().Fill(-1);
    }

    /// <summary>Neutral values for a CTB that is missing.</summary>
    public void ForgetCtb(int rs, int x, int y, int w, int h)
    {
        SaoTypes.AsSpan(rs * 3, 3).Clear();
        BetaOffset[rs] = TcOffset[rs] = 0;
        FilterSliceEdges[rs] = false;
        Clear(QpY, Sps.MinCbWidth, Sps.Log2MinCbSize);
        Clear(SkipFlag, Sps.MinCbWidth, Sps.Log2MinCbSize);
        Clear(CtDepth, Sps.MinCbWidth, Sps.Log2MinCbSize);
        Clear(Ipm, Sps.MinPuWidth, Sps.Log2MinPuSize);
        Clear(IsPcm, Sps.MinPuWidth, Sps.Log2MinPuSize);
        Clear(CbfLuma, Sps.MinTbWidth, Sps.Log2MinTbSize);
        Clear(HorizontalBs, BsWidth, 2);
        Clear(VerticalBs, BsWidth, 2);

        void Clear<T>(T[] a, int stride, int log2)
        {
            for (int j = y >> log2; j < (y + h) >> log2; j++) a.AsSpan(j * stride + (x >> log2), w >> log2).Clear();
        }
    }

    /// <summary>True if nothing from CTB <paramref name="ts"/> on (in tile scan) has been decoded.</summary>
    public bool IsEmptyFrom(HevcPps pps, int ts)
    {
        for (; ts < Sps.CtbCount; ts++)
            if (SliceAddress[pps.CtbAddrTsToRs[ts]] >= 0) return false;
        return true;
    }

    /// <summary>Restores the state of <see cref="StartPicture"/> for the CTBs from <paramref name="ts"/> on.</summary>
    public void ClearFrom(HevcPps pps, int ts)
    {
        var sps = Sps;
        int size = 1 << sps.Log2CtbSize;
        for (; ts < sps.CtbCount; ts++)
        {
            int rs = pps.CtbAddrTsToRs[ts], x = rs % sps.CtbWidth * size, y = rs / sps.CtbWidth * size;
            int w = Math.Min(size, sps.Width - x), h = Math.Min(size, sps.Height - y);
            SliceAddress[rs] = -1;
            Clear(HorizontalBs, BsWidth, 2);
            Clear(VerticalBs, BsWidth, 2);
            Clear(CbfLuma, sps.MinTbWidth, sps.Log2MinTbSize);
            Clear(IsPcm, sps.MinPuWidth, sps.Log2MinPuSize);

            void Clear(byte[] a, int stride, int log2)
            {
                for (int j = y >> log2; j < (y + h) >> log2; j++) a.AsSpan(j * stride + (x >> log2), w >> log2).Clear();
            }
        }
    }
}
