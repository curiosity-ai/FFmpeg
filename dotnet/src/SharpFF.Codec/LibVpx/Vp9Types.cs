// Port of libvpx vp9/common/vp9_{enums,blockd,mv,onyxc_int}.h and vp9/encoder/{vp9_block,vp9_context_tree}.h (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.LibVpx;

/// <summary>The small enumerations of VP9. They index tables everywhere, so they are plain integers.</summary>
internal static class Vp9Const
{
    public const int Block4x4 = 0, Block4x8 = 1, Block8x4 = 2, Block8x8 = 3, Block8x16 = 4, Block16x8 = 5, Block16x16 = 6, Block16x32 = 7, Block32x16 = 8,
        Block32x32 = 9, Block32x64 = 10, Block64x32 = 11, Block64x64 = 12, BlockSizes = 13, BlockInvalid = 13;
    public const int PartitionNone = 0, PartitionHorz = 1, PartitionVert = 2, PartitionSplit = 3, PartitionTypes = 4, PartitionInvalid = 4;
    public const int Tx4x4 = 0, Tx8x8 = 1, Tx16x16 = 2, Tx32x32 = 3, TxSizes = 4;
    public const int Only4x4 = 0, Allow8x8 = 1, Allow16x16 = 2, Allow32x32 = 3, TxModeSelect = 4;
    public const int DctDct = 0, AdstDct = 1, DctAdst = 2, AdstAdst = 3;
    public const int DcPred = 0, VPred = 1, HPred = 2, D45Pred = 3, D135Pred = 4, D117Pred = 5, D153Pred = 6, D207Pred = 7, D63Pred = 8, TmPred = 9,
        NearestMv = 10, NearMv = 11, ZeroMv = 12, NewMv = 13, ModeCount = 14, IntraModes = 10, InterModes = 4;
    public const int NoRefFrame = -1, IntraFrame = 0, LastFrame = 1, GoldenFrame = 2, AltrefFrame = 3, MaxRefFrames = 4;
    public const int EightTap = 0, EightTapSmooth = 1, EightTapSharp = 2, Bilinear = 3, SwitchableFilters = 3, FourTap = 4, Switchable = 4, SwitchableFilterContexts = 4;
    public const int SingleReference = 0, CompoundReference = 1, ReferenceModeSelect = 2;
    public const int KeyFrame = 0, InterFrame = 1;
    public const int LastFlag = 1, GoldFlag = 2, AltFlag = 4;
    public const int MiBlockSize = 8, MiMask = 7;
    public const int SegAltQ = 0, SegAltLf = 1, SegRefFrame = 2, SegSkip = 3, MaxSegments = 8;
    public const int MaxQ = 255, QIndexRange = 256, MaxLoopFilter = 63;
    /// <summary>Border of the encoder's pictures, and the samples around a block an interpolation filter reads.</summary>
    public const int Border = 160, InterpExtend = 4;
    public const int SkipTxfmNone = 0, SkipTxfmAcDc = 1, SkipTxfmAcOnly = 2;
    public const int MvMax = (1 << 14) - 1, MvLow = -(1 << 14), MvUpp = (1 << 14) - 1;
    public const int EighthPel = 0, QuarterPel = 1, HalfPel = 2, FullPel = 3;
}

/// <summary>A motion vector; most are in units of an eighth of a sample.</summary>
internal struct Mv(int row, int col) : IEquatable<Mv>
{
    public short Row = (short)row, Col = (short)col;

    public static readonly Mv Invalid = FromInt(0x80008000);
    /// <summary>Both components, as the union int_mv has them.</summary>
    public readonly uint AsInt => (ushort)Row | (uint)(ushort)Col << 16;
    public static Mv FromInt(uint v) => new((short)v, (short)(v >> 16));
    public readonly bool IsZero => (Row | Col) == 0;
    public readonly bool Equals(Mv o) => Row == o.Row && Col == o.Col;
    public readonly override bool Equals(object? obj) => obj is Mv o && Equals(o);
    public readonly override int GetHashCode() => (int)AsInt;
    public static bool operator ==(Mv a, Mv b) => a.Equals(b);
    public static bool operator !=(Mv a, Mv b) => !a.Equals(b);
    public static Mv operator -(Mv a) => new(-a.Row, -a.Col);

    public void Clamp(int minCol, int maxCol, int minRow, int maxRow)
    {
        Col = (short)Math.Clamp((int)Col, minCol, maxCol);
        Row = (short)Math.Clamp((int)Row, minRow, maxRow);
    }
}

[InlineArray(2)]
internal struct Pair<T> { private T _0; }
[InlineArray(3)]
internal struct Triple<T> { private T _0; }
[InlineArray(4)]
internal struct Quad<T> { private T _0; }
[InlineArray(8)]
internal struct Eight<T> { private T _0; }
[InlineArray(12)]
internal struct Twelve<T> { private T _0; }

/// <summary>b_mode_info: mode and vectors of a 4x4 block.</summary>
internal struct SubBlockMode
{
    public int Mode;
    public Pair<Mv> Mv;
}

/// <summary>MODE_INFO: the decisions of one block. All 8x8 units of a block share one object.</summary>
internal sealed class ModeInfo
{
    public int SbType, Mode, TxSize, Skip, SegmentId, SegIdPredicted, UvMode, InterpFilter;
    public Pair<int> RefFrame;
    public Pair<Mv> Mv;
    public Quad<SubBlockMode> Bmi;

    public bool IsInter => RefFrame[0] > Vp9Const.IntraFrame;
    public bool HasSecondRef => RefFrame[1] > Vp9Const.IntraFrame;
    /// <summary>get_y_mode.</summary>
    public int YMode(int block) => SbType < Vp9Const.Block8x8 ? Bmi[block].Mode : Mode;

    public void CopyFrom(ModeInfo o)
    {
        (SbType, Mode, TxSize, Skip) = (o.SbType, o.Mode, o.TxSize, o.Skip);
        (SegmentId, SegIdPredicted, UvMode, InterpFilter) = (o.SegmentId, o.SegIdPredicted, o.UvMode, o.InterpFilter);
        RefFrame = o.RefFrame;
        Mv = o.Mv;
        Bmi = o.Bmi;
    }

    public void Clear()
    {
        SbType = Mode = TxSize = Skip = SegmentId = SegIdPredicted = UvMode = InterpFilter = 0;
        RefFrame = default;
        Mv = default;
        Bmi = default;
    }
}

/// <summary>MV_REF: what later frames need of a block.</summary>
internal struct MvRef
{
    public Pair<Mv> Mv;
    public sbyte Ref0, Ref1;
}

/// <summary>MB_MODE_INFO_EXT: the vector candidates of a block for each reference.</summary>
internal sealed class ModeInfoExt
{
    public Quad<Pair<Mv>> RefMvs;
    public Quad<int> ModeContext;

    public void Clear() => (RefMvs, ModeContext) = (default, default);
    public void CopyFrom(ModeInfoExt o) => (RefMvs, ModeContext) = (o.RefMvs, o.ModeContext);
}

/// <summary>A position in a plane; offset and stride count samples, whatever their size.</summary>
internal struct Buf2D(byte[] buf, int off, int stride)
{
    public byte[] Buf = buf;
    public int Off = off, Stride = stride;

    /// <summary>An assignment that writes the reference only if it is another one: storing it costs a call of the garbage collector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(in Buf2D o)
    {
        if (Buf != o.Buf) Buf = o.Buf;
        Off = o.Off;
        Stride = o.Stride;
    }
}

internal struct MvLimits
{
    public int ColMin, ColMax, RowMin, RowMax;

    public readonly bool Contains(Mv mv) => mv.Col >= ColMin && mv.Col <= ColMax && mv.Row >= RowMin && mv.Row <= RowMax;
}

internal struct TileInfo
{
    public int MiRowStart, MiRowEnd, MiColStart, MiColEnd;
}

/// <summary>RefCntBuffer: a reconstructed picture and the vectors it was coded with.</summary>
internal sealed class ReferencePicture
{
    public int RefCount, MiRows, MiCols, FrameIndex, FrameCodingIndex;
    public MvRef[] Mvs = [];
    public readonly VpxFrame Frame = new();

    /// <summary>alloc_frame_mvs.</summary>
    public void AllocMvs(int miRows, int miCols)
    {
        if (Mvs.Length != 0 && MiRows >= miRows && MiCols >= miCols) return;
        Mvs = new MvRef[miRows * miCols];
        (MiRows, MiCols) = (miRows, miCols);
    }
}

/// <summary>struct segmentation.</summary>
internal sealed class Segmentation
{
    public bool Enabled, UpdateMap, UpdateData, AbsDelta, TemporalUpdate;
    public readonly byte[] TreeProbs = new byte[7], PredProbs = new byte[3];
    public readonly short[] FeatureData = new short[8 * 4];
    public readonly int[] FeatureMask = new int[8];
    public int AqAvOffset;

    public bool Active(int segment, int feature) => Enabled && (FeatureMask[segment] & 1 << feature) != 0;
    public int Get(int segment, int feature) => FeatureData[segment * 4 + feature];
    public void Set(int segment, int feature, int value) => FeatureData[segment * 4 + feature] = (short)value;
    public void EnableFeature(int segment, int feature) => FeatureMask[segment] |= 1 << feature;
    public void DisableFeature(int segment, int feature) => FeatureMask[segment] &= ~(1 << feature);
    /// <summary>vp9_enable_segmentation and vp9_disable_segmentation.</summary>
    public void Enable() => Enabled = UpdateMap = UpdateData = true;
    public void Disable() => Enabled = UpdateMap = UpdateData = false;
    /// <summary>vp9_clearall_segfeatures.</summary>
    public void ClearAll()
    {
        Array.Clear(FeatureData);
        Array.Clear(FeatureMask);
        AqAvOffset = 0;
    }
    /// <summary>vp9_get_qindex.</summary>
    public int QIndex(int segment, int baseQIndex) =>
        Active(segment, Vp9Const.SegAltQ) ? Math.Clamp(AbsDelta ? Get(segment, Vp9Const.SegAltQ) : baseQIndex + Get(segment, Vp9Const.SegAltQ), 0, 255) : baseQIndex;
}

/// <summary>vpx_svc_ref_frame_config_t: the references that the application chooses for the next frame.</summary>
internal class VpxReferenceConfig
{
    /// <summary>temporal_layer_id_per_spatial: the layer that <see cref="UseRefFrameConfig"/> puts the next frame in.</summary>
    public int NextTemporalLayerId;
    public bool UseRefFrameConfig;
    public int UpdateBufferSlot, LastIdx, GoldenIdx = 1, AltRefIdx = 2;
    public bool ReferenceLast, ReferenceGolden, ReferenceAltRef;
    public long Duration;

    /// <summary>Takes over what the application has chosen, as ctrl_set_svc_ref_frame_config does.</summary>
    public void CopyChoices(VpxReferenceConfig from)
    {
        (UpdateBufferSlot, LastIdx, GoldenIdx, AltRefIdx) = (from.UpdateBufferSlot, from.LastIdx, from.GoldenIdx, from.AltRefIdx);
        (ReferenceLast, ReferenceGolden, ReferenceAltRef) = (from.ReferenceLast, from.ReferenceGolden, from.ReferenceAltRef);
        Duration = from.Duration;
    }
}

/// <summary>struct lookahead_entry: a source picture; its times are in units of 1/10000000 s.</summary>
internal sealed class LookaheadEntry
{
    public readonly VpxFrame Image = new();
    public long Start, End;
    public int ShowIndex, Flags;
}

/// <summary>Where the edges of an intra predicted block come from.</summary>
internal struct IntraEdges
{
    public bool Top, Left, Right;
    /// <summary>Rows and columns from the block to the end of the picture; what is behind it repeats the last sample.</summary>
    public int Rows, Cols;
}

/// <summary>vpx_rc_mode.</summary>
internal enum RateControlMode { Vbr, Cbr, Cq, Q }

/// <summary>vp8e_tuning.</summary>
internal enum VpxTuning { Psnr, Ssim }
