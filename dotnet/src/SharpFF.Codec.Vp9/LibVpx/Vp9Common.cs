// Port of libvpx vp9/common/vp9_{onyxc_int.h,alloccommon.c,tile_common.c,quant_common.c,entropymode.c} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp9Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>struct loopfilter: the parameters in the frame header.</summary>
internal sealed class LoopFilterParams
{
    public int FilterLevel, LastFilterLevel, SharpnessLevel, LastSharpnessLevel;
    public bool DeltaEnabled, DeltaUpdate;
    public readonly sbyte[] RefDeltas = new sbyte[4], LastRefDeltas = new sbyte[4], ModeDeltas = new sbyte[2], LastModeDeltas = new sbyte[2];
    /// <summary>The level per segment, reference and mode of the frame that is filtered: lfi_n->lvl.</summary>
    public readonly byte[] Levels = new byte[8 * 4 * 2];
}

/// <summary>VP9_COMMON: the state of the bitstream.</summary>
internal sealed class Vp9Common
{
    public const int RefFrames = 8, FrameBuffers = RefFrames + 1 + 3;

    public int ColorSpace, ColorRange;
    public int Width, Height, RenderWidth, RenderHeight, LastWidth, LastHeight, SubX, SubY;
    public bool HighBitDepth;
    public VpxFrame FrameToShow = null!;
    public ReferencePicture? PrevFrame;
    public ReferencePicture CurFrame = null!;
    /// <summary>Which picture is in each of the eight slots of the decoder; -1 for none.</summary>
    public readonly int[] RefFrameMap = new int[RefFrames];
    public readonly ReferencePicture[] Pictures = new ReferencePicture[FrameBuffers];
    /// <summary>The pictures of the references LAST, GOLDEN and ALTREF.</summary>
    public readonly VpxFrame[] FrameRefs = new VpxFrame[3];
    public int NewPicture;
    public int LastFrameType, FrameType, ResetFrameContext;
    public bool ShowFrame, LastShowFrame, ShowExistingFrame, IntraOnly, LastIntraOnly, AllowHighPrecisionMv;
    public int MbCount, MbRows, MbCols, MiRows, MiCols, MiStride;
    public int TxMode, BaseQIndex, YDcDeltaQ, UvDcDeltaQ, UvAcDeltaQ;
    /// <summary>Blocks of this and the last frame, with an extra row above and column to the left; the grids point to the block that covers a unit.</summary>
    public ModeInfo[] MiPool = [], PrevMiPool = [];
    public ModeInfo?[] MiGrid = [], PrevMiGrid = [];
    public int MiOrigin;
    public bool HasPrevMi, UsePrevFrameMvs;
    public byte[] LastSegMap = [], CurrentSegMap = [];
    public int InterpFilter;
    public bool RefreshFrameContext;
    public readonly int[] SignBias = new int[4];
    public readonly LoopFilterParams Lf = new();
    public readonly Segmentation Seg = new();
    public int CompFixedRef, CompVarRef0, CompVarRef1, ReferenceMode;
    public readonly Vp9FrameContext Fc = new();
    public readonly Vp9FrameContext[] FrameContexts = [new(), new(), new(), new()];
    public int FrameContextIdx;
    public readonly Vp9FrameCounts Counts = new();
    public int CurrentVideoFrame, CurrentFrameCodingIndex;
    public int Profile, BitDepth = 8;
    public bool ErrorResilient, FrameParallel;
    public int Log2TileCols, Log2TileRows;
    public byte[] AboveSegContext = [];
    public readonly byte[][] AboveContext = [[], [], []];

    public Vp9Common()
    {
        for (int i = 0; i < Pictures.Length; i++) Pictures[i] = new ReferencePicture();
    }

    /// <summary>frame_is_intra_only.</summary>
    public bool IntraOnlyFrame => FrameType == KeyFrame || IntraOnly;
    public int AlignedMiCols => (MiCols + 7) & ~7;
    public VpxFrame NewFrame => Pictures[NewPicture].Frame;

    public int DcQuant(int q, int delta)
    {
        q = Math.Clamp(q + delta, 0, 255);
        return BitDepth == 8 ? Vp9EncTables.DcQlookup[q] : BitDepth == 10 ? Vp9EncTables.DcQlookup10[q] : Vp9EncTables.DcQlookup12[q];
    }

    public int AcQuant(int q, int delta)
    {
        q = Math.Clamp(q + delta, 0, 255);
        return BitDepth == 8 ? Vp9EncTables.AcQlookup[q] : BitDepth == 10 ? Vp9EncTables.AcQlookup10[q] : Vp9EncTables.AcQlookup12[q];
    }

    /// <summary>vp9_convert_qindex_to_q.</summary>
    public double QIndexToQ(int q) => AcQuant(q, 0) / (BitDepth == 8 ? 4.0 : BitDepth == 10 ? 16.0 : 64.0);

    /// <summary>vp9_convert_q_to_qindex.</summary>
    public int QToQIndex(double q)
    {
        int i = 0;
        while (i < MaxQ && QIndexToQ(i) < q) i++;
        return i;
    }

    /// <summary>vp9_set_mb_mi.</summary>
    public void SetSize(int width, int height)
    {
        MiCols = (width + 7) >> 3;
        MiRows = (height + 7) >> 3;
        MiStride = MiCols + 8;
        MbCols = (MiCols + 1) >> 1;
        MbRows = (MiRows + 1) >> 1;
        MbCount = MbRows * MbCols;
    }

    /// <summary>vp9_alloc_context_buffers.</summary>
    public void AllocateContexts()
    {
        SetSize(Width, Height);
        int size = MiStride * (MiRows + 8);
        MiPool = new ModeInfo[size];
        PrevMiPool = new ModeInfo[size];
        for (int i = 0; i < size; i++) (MiPool[i], PrevMiPool[i]) = (new ModeInfo(), new ModeInfo());
        MiGrid = new ModeInfo[size];
        PrevMiGrid = new ModeInfo[size];
        MiOrigin = MiStride + 1;
        for (int i = 0; i < 3; i++) AboveContext[i] = new byte[2 * AlignedMiCols + 16];
        AboveSegContext = new byte[AlignedMiCols + 8];
        LastSegMap = new byte[MiRows * MiCols];
        CurrentSegMap = new byte[MiRows * MiCols];
    }

    /// <summary>vp9_enc_setup_mi.</summary>
    public void ClearModeInfo()
    {
        foreach (var m in MiPool) m.Clear();
        Array.Clear(MiGrid);
        // of the previous frame only the border is cleared
        for (int i = 0; i < MiStride; i++) PrevMiPool[i].Clear();
        for (int row = 1; row <= MiRows; row++) PrevMiPool[row * MiStride].Clear();
    }

    /// <summary>vp9_swap_mi_and_prev_mi.</summary>
    public void SwapModeInfo()
    {
        (MiPool, PrevMiPool) = (PrevMiPool, MiPool);
        (MiGrid, PrevMiGrid) = (PrevMiGrid, MiGrid);
    }

    public void SwapSegMaps() => (LastSegMap, CurrentSegMap) = (CurrentSegMap, LastSegMap);

    /// <summary>get_free_fb.</summary>
    public int GetFreePicture()
    {
        for (int i = 0; i < FrameBuffers; i++)
            if (Pictures[i].RefCount == 0)
            {
                Pictures[i].RefCount = 1;
                return i;
            }
        return -1;
    }

    /// <summary>ref_cnt_fb.</summary>
    public void SetReference(int slot, int picture)
    {
        int old = RefFrameMap[slot];
        if (old >= 0 && Pictures[old].RefCount > 0) Pictures[old].RefCount--;
        RefFrameMap[slot] = picture;
        Pictures[picture].RefCount++;
    }

    private static int TileOffset(int index, int mis, int log2) => Math.Min((index * ((mis + 7) >> 3) >> log2) << 3, mis);

    /// <summary>vp9_tile_init.</summary>
    public TileInfo Tile(int row, int col) => new()
    {
        MiRowStart = TileOffset(row, MiRows, Log2TileRows),
        MiRowEnd = TileOffset(row + 1, MiRows, Log2TileRows),
        MiColStart = TileOffset(col, MiCols, Log2TileCols),
        MiColEnd = TileOffset(col + 1, MiCols, Log2TileCols),
    };

    /// <summary>vp9_get_tile_n_bits.</summary>
    public (int Min, int Max) TileColumnBits()
    {
        int sbCols = (MiCols + 7) >> 3, min = 0, max = 1;
        while (64 << min < sbCols) min++;
        while (sbCols >> max >= 4) max++;
        return (min, max - 1);
    }

    /// <summary>vp9_setup_past_independence.</summary>
    public void SetupPastIndependence()
    {
        Seg.ClearAll();
        Seg.AbsDelta = false;
        Array.Clear(LastSegMap);
        Array.Clear(CurrentSegMap);
        Array.Clear(Lf.LastRefDeltas);
        Array.Clear(Lf.LastModeDeltas);
        Lf.DeltaEnabled = Lf.DeltaUpdate = true;
        (Lf.RefDeltas[0], Lf.RefDeltas[1], Lf.RefDeltas[2], Lf.RefDeltas[3]) = (1, 0, -1, -1);
        Lf.ModeDeltas[0] = Lf.ModeDeltas[1] = 0;
        Lf.LastSharpnessLevel = -1;
        Fc.SetDefaults();
        if (FrameType == KeyFrame || ErrorResilient || ResetFrameContext == 3)
            foreach (var c in FrameContexts) c.CopyFrom(Fc);
        else if (ResetFrameContext == 2) FrameContexts[FrameContextIdx].CopyFrom(Fc);
        if (IntraOnlyFrame) foreach (var m in PrevMiPool) m.Clear();
        Array.Clear(SignBias);
        FrameContextIdx = 0;
    }

    /// <summary>vp9_setup_compound_reference_mode.</summary>
    public void SetupCompoundReferences() =>
        (CompFixedRef, CompVarRef0, CompVarRef1) = SignBias[LastFrame] == SignBias[GoldenFrame] ? (AltrefFrame, LastFrame, GoldenFrame)
            : SignBias[LastFrame] == SignBias[AltrefFrame] ? (GoldenFrame, LastFrame, AltrefFrame) : (LastFrame, GoldenFrame, AltrefFrame);
}
