// Port of libavcodec/hevc/ps.c, h2645_vui.c and h2645data.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec.H264;
using SharpFF.Util;

namespace SharpFF.Codec.Hevc;

/// <summary>Return codes of the header parsers: C treats invalid data differently from every other error.</summary>
internal static class Err
{
    public const int InvalidData = -1000, PatchWelcome = -1001, Other = -1;
}

internal struct HevcWindow
{
    public int Left, Right, Top, Bottom;

    /// <summary>read_window.</summary>
    public bool Read(ref H264Bits gb, int chromaFormat, int w, int h)
    {
        long v = chromaFormat == 1 ? 2 : 1, hz = chromaFormat is 1 or 2 ? 2 : 1;
        long left = gb.UeLong() * hz, right = gb.UeLong() * hz, top = gb.UeLong() * v, bottom = gb.UeLong() * v;
        this = default;
        if (w <= left + right || h <= top + bottom) return false;
        (Left, Right, Top, Bottom) = ((int)left, (int)right, (int)top, (int)bottom);
        return true;
    }
}

internal sealed class ShortTermRps
{
    public readonly int[] DeltaPoc = new int[32];
    public uint Used;
    public int NumNegative, NumDelta;
}

internal sealed class HevcScalingList
{
    /// <summary>[size][matrix][64], flattened.</summary>
    public readonly byte[] Sl = new byte[4 * 6 * 64];
    /// <summary>[size - 2][matrix].</summary>
    public readonly byte[] Dc = new byte[2 * 6];

    private static ReadOnlySpan<byte> Intra =>
    [
        16, 16, 16, 16, 17, 18, 21, 24, 16, 16, 16, 16, 17, 19, 22, 25,
        16, 16, 17, 18, 20, 22, 25, 29, 16, 16, 18, 21, 24, 27, 31, 36,
        17, 17, 20, 24, 30, 35, 41, 47, 18, 19, 22, 27, 35, 44, 54, 65,
        21, 22, 25, 31, 41, 54, 70, 88, 24, 25, 29, 36, 47, 65, 88, 115,
    ];
    private static ReadOnlySpan<byte> Inter =>
    [
        16, 16, 16, 16, 17, 18, 20, 24, 16, 16, 16, 17, 18, 20, 24, 25,
        16, 16, 17, 18, 20, 24, 25, 28, 16, 17, 18, 20, 24, 25, 28, 33,
        17, 18, 20, 24, 25, 28, 33, 41, 18, 20, 24, 25, 28, 33, 41, 54,
        20, 24, 25, 28, 33, 41, 54, 71, 24, 25, 28, 33, 41, 54, 71, 91,
    ];

    public Span<byte> Get(int size, int matrix) => Sl.AsSpan((size * 6 + matrix) * 64, 64);

    public void SetDefault()
    {
        Dc.AsSpan().Fill(16);
        for (int m = 0; m < 6; m++)
        {
            Get(0, m)[..16].Fill(16);
            for (int s = 1; s < 4; s++) (m < 3 ? Intra : Inter).CopyTo(Get(s, m));
        }
    }

    /// <summary>scaling_list_data.</summary>
    public int Read(ref H264Bits gb, int chromaFormat)
    {
        for (int size = 0; size < 4; size++)
            for (int m = 0; m < 6; m += size == 3 ? 3 : 1)
            {
                if (gb.Get1() == 0)
                {
                    uint delta = gb.UeLong();
                    if (delta == 0) continue;
                    delta *= size == 3 ? 3u : 1u;
                    if (m < delta) return Err.InvalidData;
                    Get(size, m - (int)delta).CopyTo(Get(size, m));
                    if (size > 1) Dc[(size - 2) * 6 + m] = Dc[(size - 2) * 6 + m - (int)delta];
                }
                else
                {
                    int next = 8, count = Math.Min(64, 1 << (4 + (size << 1)));
                    if (size > 1)
                    {
                        int c = gb.Se();
                        if (c is < -7 or > 247) return Err.InvalidData;
                        next = c + 8;
                        Dc[(size - 2) * 6 + m] = (byte)next;
                    }
                    var sl = Get(size, m);
                    for (int i = 0; i < count; i++)
                    {
                        int pos = size == 0 ? 4 * HevcScans.Diag4Y[i] + HevcScans.Diag4X[i] : 8 * HevcScans.Diag8Y[i] + HevcScans.Diag8X[i];
                        next = (int)((uint)(next + 256 + gb.Se()) % 256);
                        sl[pos] = (byte)next;
                    }
                }
            }
        if (chromaFormat == 3)
            foreach (int m in (ReadOnlySpan<int>)[1, 2, 4, 5])
            {
                Get(2, m).CopyTo(Get(3, m));
                Dc[6 + m] = Dc[m];
            }
        return 0;
    }
}

internal sealed class HevcVps
{
    public byte[] Raw = [];
    public int MaxLayers, MaxSubLayers;
    public bool TimingInfoPresent;
    public uint NumUnitsInTick, TimeScale;
    public int NumLayerSets;
    /// <summary>2 when a second layer (view or alpha) was recognised.</summary>
    public int NbLayers = 1;
    public int ScalabilityMask;
    public int Layer1IdInNuh;
    public int NumDirectRefLayers1;
    public int PocLsbNotPresent;
    public ulong Ols1;
    public readonly int[] ViewId = new int[2];
    public bool DefaultRefLayersActive;
    public HevcSubLayer DpbSize;
    /// <summary>The picture format that parameter sets of the second layer refer to.</summary>
    public HevcRepFormat RepFormat;

    /// <summary>layer_idx: the layer of a nuh_layer_id, -1 if it is unknown.</summary>
    public int LayerIndex(int nuhLayerId) => nuhLayerId == 0 ? 0 : nuhLayerId == Layer1IdInNuh ? 1 : -1;

    /// <summary>ff_hevc_is_alpha_video.</summary>
    public bool IsAlphaVideo => NbLayers == 2 && Layer1IdInNuh != 0 && (ScalabilityMask & 1 << 12) != 0;
}

/// <summary>RepFormat of the VPS extension.</summary>
internal struct HevcRepFormat
{
    public int Width, Height, ChromaFormatIdc, BitDepth;
    public bool SeparateColourPlane;
    public HevcWindow ConfWin;
}

internal struct HevcSubLayer
{
    public int MaxDecPicBuffering, NumReorderPics, MaxLatencyIncrease;
}

internal sealed class HevcSps
{
    public byte[] Raw = [];
    public int SpsId, VpsId;
    public HevcVps? Vps;
    public int ChromaFormatIdc;
    public bool SeparateColourPlane;
    public HevcWindow OutputWindow, PicConfWin, DefDispWin;
    public int BitDepth, BitDepthChroma, PixelShift;
    public PixelFormat PixFmt;
    public int Log2MaxPocLsb, MaxSubLayers;
    public readonly HevcSubLayer[] TemporalLayer = new HevcSubLayer[7];

    public Rational Sar = new(0, 1);
    public bool VideoSignalTypePresent, ColourDescriptionPresent, FullRange;
    public int ColourPrimaries, Transfer, Matrix;
    /// <summary>Of 4:2:0 streams; left unless the VUI says otherwise.</summary>
    public int ChromaLocation = 1;
    public bool FieldSeq, FrameFieldInfoPresent, VuiTimingPresent;
    public uint VuiNumUnitsInTick, VuiTimeScale;

    public int ProfileIdc, LevelIdc;
    public uint ProfileCompat;

    public readonly HevcScalingList ScalingList = new();
    public ShortTermRps[] StRps = [];
    public readonly int[] LtRefPicPocLsb = new int[32];
    public uint UsedByCurrPicLt;
    public int NumLongTermRefPics;

    public int PcmBitDepth, PcmBitDepthChroma, Log2MinPcmCbSize, Log2MaxPcmCbSize;
    public int Log2MinCbSize, Log2DiffMaxMinCbSize, Log2MinTbSize, Log2MaxTrafoSize, Log2CtbSize, Log2MinPuSize;
    public int MaxTransformHierarchyDepthInter, MaxTransformHierarchyDepthIntra;

    public bool PcmEnabled, PcmLoopFilterDisabled, ScalingListEnabled, AmpEnabled, SaoEnabled, LongTermRefPicsPresent,
        TemporalMvpEnabled, StrongIntraSmoothing;
    public bool RangeExtension, TransformSkipRotation, TransformSkipContext, ImplicitRdpcm, ExplicitRdpcm, ExtendedPrecision,
        IntraSmoothingDisabled, HighPrecisionOffsets, PersistentRice, CabacBypassAlignment;
    public bool SccExtension, CurrPicRef, PaletteMode, IntraBoundaryFilteringDisabled;

    public int Width, Height, CtbWidth, CtbHeight, CtbCount;
    public int MinCbWidth, MinCbHeight, MinTbWidth, MinTbHeight, MinPuWidth, MinPuHeight, TbMask;
    public int HShift, VShift;
    public int QpBdOffset;

    public int DisplayWidth => Width - OutputWindow.Left - OutputWindow.Right;
    public int DisplayHeight => Height - OutputWindow.Top - OutputWindow.Bottom;
}

internal sealed class HevcPps
{
    public byte[] Raw = [];
    public int PpsId, SpsId;
    public HevcSps Sps = null!;
    public bool SignDataHiding, CabacInitPresent, ConstrainedIntraPred, TransformSkip, CuQpDeltaEnabled;
    public int NumRefIdxL0Default, NumRefIdxL1Default, PicInitQpMinus26, DiffCuQpDeltaDepth, CbQpOffset, CrQpOffset;
    public bool SliceChromaQpOffsetsPresent, WeightedPred, WeightedBipred, OutputFlagPresent, TransquantBypassEnable;
    public bool DependentSliceSegments, TilesEnabled, EntropyCodingSync;
    public int NumTileColumns = 1, NumTileRows = 1;
    public bool LoopFilterAcrossTiles = true, LoopFilterAcrossSlices;
    public bool DeblockingControlPresent, DeblockingOverrideEnabled, DisableDbf;
    public int BetaOffset, TcOffset;
    public bool ScalingListPresent;
    public readonly HevcScalingList ScalingList = new();
    public bool ListsModificationPresent, SliceHeaderExtensionPresent;
    public int Log2ParallelMergeLevel, NumExtraSliceHeaderBits;
    public int Log2MaxTransformSkipSize = 2;
    public bool CrossComponentPrediction, ChromaQpOffsetListEnabled;
    public int DiffCuChromaQpOffsetDepth, ChromaQpOffsetListLenMinus1;
    public readonly sbyte[] CbQpOffsetList = new sbyte[6], CrQpOffsetList = new sbyte[6];
    public int Log2SaoOffsetScaleLuma, Log2SaoOffsetScaleChroma;
    public bool CurrPicRef, SliceActQpOffsetsPresent;

    public int[] ColumnWidth = [], RowHeight = [], ColBd = [], RowBd = [], ColIdxX = [];
    public int[] CtbAddrRsToTs = [], CtbAddrTsToRs = [], TileId = [], TilePosRs = [];
    /// <summary>MinTbAddrZS for one CTB with a border of -1 before the first row and column; stride TbMask + 2.</summary>
    public int[] MinTbAddrZs = [];

    /// <summary>setup_pps.</summary>
    public void Setup(bool uniform)
    {
        var sps = Sps;
        ColBd = new int[NumTileColumns + 1];
        RowBd = new int[NumTileRows + 1];
        ColIdxX = new int[sps.CtbWidth];
        if (uniform)
        {
            ColumnWidth = new int[NumTileColumns];
            RowHeight = new int[NumTileRows];
            for (int i = 0; i < NumTileColumns; i++)
                ColumnWidth[i] = (i + 1) * sps.CtbWidth / NumTileColumns - i * sps.CtbWidth / NumTileColumns;
            for (int i = 0; i < NumTileRows; i++)
                RowHeight[i] = (i + 1) * sps.CtbHeight / NumTileRows - i * sps.CtbHeight / NumTileRows;
        }
        for (int i = 0; i < NumTileColumns; i++) ColBd[i + 1] = ColBd[i] + ColumnWidth[i];
        for (int i = 0; i < NumTileRows; i++) RowBd[i + 1] = RowBd[i] + RowHeight[i];
        for (int i = 0, j = 0; i < sps.CtbWidth; i++)
        {
            if (i > ColBd[j]) j++;
            ColIdxX[i] = j;
        }
        int n = sps.CtbWidth * sps.CtbHeight;
        CtbAddrRsToTs = new int[n];
        CtbAddrTsToRs = new int[n];
        TileId = new int[n];
        TilePosRs = new int[NumTileColumns * NumTileRows];
        // tile scan: every tile in turn, each in raster order
        int ts = 0, tile = 0;
        for (int j = 0; j < NumTileRows; j++)
            for (int i = 0; i < NumTileColumns; i++, tile++)
            {
                TilePosRs[tile] = RowBd[j] * sps.CtbWidth + ColBd[i];
                for (int y = RowBd[j]; y < RowBd[j + 1]; y++)
                    for (int x = ColBd[i]; x < ColBd[i + 1]; x++, ts++)
                    {
                        CtbAddrRsToTs[y * sps.CtbWidth + x] = ts;
                        CtbAddrTsToRs[ts] = y * sps.CtbWidth + x;
                        TileId[ts] = tile;
                    }
            }
        int stride = sps.TbMask + 2, log2Diff = sps.Log2CtbSize - sps.Log2MinTbSize;
        MinTbAddrZs = new int[stride * stride];
        MinTbAddrZs.AsSpan().Fill(-1);
        for (int y = 0; y <= sps.TbMask; y++)
            for (int x = 0; x <= sps.TbMask; x++)
            {
                int val = 0;
                for (int i = 0; i < log2Diff; i++) val += (x >> i & 1) << (2 * i) | (y >> i & 1) << (2 * i + 1);
                MinTbAddrZs[(y + 1) * stride + x + 1] = val;
            }
    }
}

/// <summary>HEVCParamSets.</summary>
internal sealed class HevcParamSets
{
    /// <summary>AV_CODEC_FLAG2_IGNORE_CROP.</summary>
    public bool IgnoreCrop;
    /// <summary>err_detect of the decoder that owns the parameter sets.</summary>
    public ErrorDetection Detect;
    public bool Explode => (Detect & ErrorDetection.Explode) != 0;

    public const int MaxSps = 16, MaxPps = 64, MaxRefs = 16, MaxDpb = 16;
    public readonly HevcVps?[] Vps = new HevcVps?[16];
    public readonly HevcSps?[] Sps = new HevcSps?[MaxSps];
    public readonly HevcPps?[] Pps = new HevcPps?[MaxPps];

    internal static readonly (int Num, int Den)[] PixelAspect =
        [(0, 1), (1, 1), (12, 11), (10, 11), (16, 11), (40, 33), (24, 11), (20, 11), (32, 11), (80, 33), (18, 11), (15, 11), (64, 33), (160, 99), (4, 3), (3, 2), (2, 1)];

    private void RemoveSps(int id)
    {
        if (Sps[id] is null) return;
        for (int i = 0; i < Pps.Length; i++)
            if (Pps[i]?.SpsId == id) Pps[i] = null;
        Sps[id] = null;
    }

    private void RemoveVps(int id)
    {
        if (Vps[id] is null) return;
        for (int i = 0; i < Sps.Length; i++)
            if (Sps[i]?.VpsId == id) RemoveSps(i);
        Vps[id] = null;
    }

    /// <summary>ff_hevc_decode_short_term_rps. <paramref name="index"/> is -1 for the slice header.</summary>
    public static int DecodeShortTermRps(ref H264Bits gb, ShortTermRps rps, HevcSps sps, int index)
    {
        rps.Used = 0;
        bool predict = index != 0 && sps.StRps.Length > 0 && gb.Get1() != 0;
        if (predict)
        {
            ShortTermRps rr;
            Span<bool> used = stackalloc bool[33];
            used.Clear();
            if (index < 0)
            {
                uint idx = (byte)(gb.UeLong() + 1);
                if (idx > (uint)sps.StRps.Length) return Err.InvalidData;
                rr = sps.StRps[(int)Math.Min(sps.StRps.Length - idx, sps.StRps.Length - 1)];
            }
            else rr = sps.StRps[index - 1];
            int sign = gb.Get1();
            int abs = (ushort)(gb.UeLong() + 1);
            if (abs > 32768) return Err.InvalidData;
            int delta = (1 - (sign << 1)) * abs, k = 0, k0 = 0;
            for (int i = 0; i <= rr.NumDelta; i++)
            {
                bool u = used[k] = gb.Get1() != 0;
                if (!u && gb.Get1() == 0) continue;
                if (k >= 31) return Err.InvalidData;
                int d = i < rr.NumDelta ? delta + rr.DeltaPoc[i] : delta;
                rps.DeltaPoc[k] = d;
                if (d < 0) k0++;
                k++;
            }
            rps.NumDelta = k;
            rps.NumNegative = k0;
            for (int i = 1; i < rps.NumDelta; i++)
            {
                int d = rps.DeltaPoc[i];
                bool u = used[i];
                for (k = i - 1; k >= 0; k--)
                {
                    int tmp = rps.DeltaPoc[k];
                    if (d >= tmp) continue;
                    rps.DeltaPoc[k + 1] = tmp;
                    used[k + 1] = used[k];
                    rps.DeltaPoc[k] = d;
                    used[k] = u;
                }
            }
            for (int i = 0, j = rps.NumNegative - 1; i < rps.NumNegative >> 1; i++, j--)
            {
                (rps.DeltaPoc[i], rps.DeltaPoc[j]) = (rps.DeltaPoc[j], rps.DeltaPoc[i]);
                (used[i], used[j]) = (used[j], used[i]);
            }
            for (int i = 0; i < 32; i++)
                if (used[i]) rps.Used |= 1u << i;
            return 0;
        }
        rps.NumNegative = (byte)gb.UeLong();
        uint positive = gb.UeLong();
        if (rps.NumNegative >= MaxRefs || positive >= MaxRefs) return Err.InvalidData;
        rps.NumDelta = rps.NumNegative + (int)positive;
        for (int s = 0, i = 0; s < 2; s++)
        {
            int prev = 0, end = s == 0 ? rps.NumNegative : rps.NumDelta;
            for (; i < end; i++)
            {
                int d = (int)(gb.UeLong() + 1);
                if (d is < 1 or > 32768) return Err.InvalidData;
                prev += s == 0 ? -d : d;
                rps.DeltaPoc[i] = prev;
                rps.Used |= (uint)gb.Get1() << i;
            }
        }
        return 0;
    }

    private struct Ptl
    {
        public int ProfileIdc, LevelIdc;
        public uint Compat;
    }

    private static bool DecodeProfileTierLevel(ref H264Bits gb, ref Ptl ptl)
    {
        if (gb.Left < 2 + 1 + 5 + 32 + 4 + 43 + 1) return false;
        gb.Skip(3);
        ptl.ProfileIdc = gb.Get(5);
        ptl.Compat = 0;
        for (int i = 0; i < 32; i++)
        {
            if (gb.Get1() == 0) continue;
            ptl.Compat |= 1u << i;
            if (ptl.ProfileIdc == 0 && i > 0) ptl.ProfileIdc = i;
        }
        gb.Skip(4 + 43 + 1); // source flags and constraint flags, whose total length does not depend on the profile
        return true;
    }

    private static int ParsePtl(ref H264Bits gb, bool profilePresent, ref Ptl ptl, int maxSubLayers)
    {
        bool ok = true;
        if (profilePresent) ok = DecodeProfileTierLevel(ref gb, ref ptl);
        else ptl = default;
        if (!ok || gb.Left < 8 + (maxSubLayers > 1 ? 16 : 0)) return Err.Other;
        ptl.LevelIdc = gb.Get(8);
        int n = maxSubLayers - 1;
        uint profile = 0, level = 0;
        for (int i = 0; i < n; i++)
        {
            profile |= (uint)gb.Get1() << i;
            level |= (uint)gb.Get1() << i;
        }
        if (n > 0)
            for (int i = n; i < 8; i++) gb.Skip(2);
        Ptl dummy = default;
        for (int i = 0; i < n; i++)
        {
            if ((profile >> i & 1) != 0 && !DecodeProfileTierLevel(ref gb, ref dummy)) return Err.Other;
            if ((level >> i & 1) == 0) continue;
            if (gb.Left < 8) return Err.Other;
            gb.Skip(8);
        }
        return 0;
    }

    private static void DecodeSublayerHrd(ref H264Bits gb, int nbCpb, bool subpic)
    {
        for (int i = 0; i < nbCpb; i++)
        {
            for (int k = subpic ? 4 : 2; k > 0; k--) gb.UeLong();
            gb.Get1();
        }
    }

    private static bool DecodeHrd(ref H264Bits gb, bool common, ref (bool Nal, bool Vcl, bool Subpic) h, int maxSublayers)
    {
        if (common)
        {
            h.Nal = gb.Get1() != 0;
            h.Vcl = gb.Get1() != 0;
            if (h.Nal || h.Vcl)
            {
                h.Subpic = gb.Get1() != 0;
                if (h.Subpic) gb.Skip(8 + 5 + 1 + 5);
                gb.Skip(8);
                if (h.Subpic) gb.Skip(4);
                gb.Skip(15);
            }
        }
        for (int i = 0; i < maxSublayers; i++)
        {
            bool fixedGeneral = gb.Get1() != 0, fixedCvs = false, lowDelay = false;
            uint cpb = 0;
            if (!fixedGeneral) fixedCvs = gb.Get1() != 0;
            if (fixedCvs || fixedGeneral) gb.UeLong();
            else lowDelay = gb.Get1() != 0;
            if (!lowDelay)
            {
                cpb = gb.UeLong();
                if (cpb > 31) return false;
            }
            if (h.Nal) DecodeSublayerHrd(ref gb, (int)cpb + 1, h.Subpic);
            if (h.Vcl) DecodeSublayerHrd(ref gb, (int)cpb + 1, h.Subpic);
        }
        return true;
    }

    private static void SkipLong(ref H264Bits gb, long n)
    {
        while (n > 0)
        {
            int k = (int)Math.Min(n, 1 << 20);
            gb.Skip(k);
            n -= k;
        }
    }

    private const int Multiview = 1 << 14, Auxiliary = 1 << 12;

    /// <summary>decode_vps_ext.</summary>
    private static int DecodeVpsExt(ref H264Bits gb, HevcVps vps, ulong layer1IdIncluded, int start)
    {
        if (vps.MaxLayers > 2 || vps.NumLayerSets > 2) return Err.PatchWelcome;
        gb.Skip(-(gb.Pos - start) & 7);
        vps.NbLayers = 2;
        Ptl dummy = default;
        if (ParsePtl(ref gb, false, ref dummy, vps.MaxSubLayers) < 0) return Err.InvalidData;
        int splitting = gb.Get1();
        vps.ScalabilityMask = gb.Get(16);
        int types = BitOperations.PopCount((uint)vps.ScalabilityMask);
        if (types == 0) return Err.InvalidData;
        if ((vps.ScalabilityMask & (Multiview | Auxiliary)) == 0) return Err.PatchWelcome;
        Span<int> idLen = stackalloc int[17], dimId = stackalloc int[17];
        idLen.Clear();
        dimId.Clear();
        int n = 0;
        for (int i = 0; i < types - splitting; i++) n += idLen[i] = gb.Get(3) + 1;
        if (gb.Get1() != 0)
        {
            int id = gb.Get(6);
            if (id is 0 or >= 63) return Err.InvalidData;
            vps.Layer1IdInNuh = id;
        }
        else vps.Layer1IdInNuh = 1;
        if (splitting == 0)
        {
            for (int i = 0; i < types; i++) dimId[i] = gb.Get(idLen[i]);
            int index = (vps.ScalabilityMask & Multiview) != 0 ? 1 : 0;
            if ((vps.ScalabilityMask & Auxiliary) != 0 && dimId[index] != 1) return Err.PatchWelcome;
        }
        int viewLen = gb.Get(4);
        if (viewLen != 0)
            for (int i = 0; i < ((vps.ScalabilityMask & Multiview) != 0 ? 2 : 1); i++) vps.ViewId[i] = gb.Get(viewLen);
        vps.NumDirectRefLayers1 = gb.Get1();
        int addSets = 0;
        if (vps.NumDirectRefLayers1 == 0)
        {
            addSets = (byte)gb.Ue();
            if (addSets > 1) return Err.PatchWelcome;
            if (addSets != 0 && gb.Get1() == 0) return Err.PatchWelcome;
        }
        if (vps.NumLayerSets + addSets != 2) return Err.PatchWelcome;
        int sub0 = 1, sub1 = 1;
        if (gb.Get1() != 0)
        {
            sub0 = gb.Get(3) + 1;
            sub1 = gb.Get(3) + 1;
        }
        if (gb.Get1() != 0) gb.Skip(3);
        vps.DefaultRefLayersActive = gb.Get1() != 0;
        int nbPtl = gb.Ue() + 1;
        for (int i = 2; i < nbPtl; i++)
        {
            bool present = gb.Get1() != 0;
            if (ParsePtl(ref gb, present, ref dummy, vps.MaxSubLayers) < 0) return Err.InvalidData;
        }
        if (gb.Ue() != 0) return Err.PatchWelcome;
        int outputIdc = gb.Get(2);
        if (outputIdc != 0) return Err.PatchWelcome;
        if (layer1IdIncluded != 0 && layer1IdIncluded != (1UL | 1UL << vps.Layer1IdInNuh)) return Err.PatchWelcome;
        vps.Ols1 = layer1IdIncluded == 0 ? 2u : 3u;
        if (vps.NumLayerSets == 1) gb.Get1();
        if (nbPtl > 1)
            for (int j = 0; j < BitOperations.PopCount(vps.Ols1); j++)
                if (gb.GetLong(CeilLog2(nbPtl)) >= nbPtl) return Err.InvalidData;
        if (gb.Ue31() != 0) return Err.PatchWelcome;
        ref var rf = ref vps.RepFormat;
        (rf.Width, rf.Height) = (gb.Get(16), gb.Get(16));
        if (gb.Get1() == 0) return Err.InvalidData;
        rf.ChromaFormatIdc = gb.Get(2);
        if (rf.ChromaFormatIdc == 3) rf.SeparateColourPlane = gb.Get1() != 0;
        rf.BitDepth = gb.Get(4) + 8;
        int bc = gb.Get(4) + 8;
        if (rf.BitDepth > 16 || bc > 16 || rf.BitDepth != bc) return Err.PatchWelcome;
        if (gb.Get1() != 0 && !rf.ConfWin.Read(ref gb, rf.ChromaFormatIdc, rf.Width, rf.Height)) return Err.InvalidData;
        gb.Get1(); // max_one_active_ref_layer
        gb.Get1(); // poc_lsb_aligned
        if (vps.NumDirectRefLayers1 == 0) vps.PocLsbNotPresent = gb.Get1() << 1;
        bool subInfo = gb.Get1() != 0;
        for (int j = 0; j < Math.Max(sub0, sub1); j++)
        {
            if (j > 0 && subInfo && gb.Get1() == 0) continue;
            for (int k = BitOperations.PopCount(vps.Ols1); k > 0; k--) vps.DpbSize.MaxDecPicBuffering = (int)(gb.UeLong() + 1);
            vps.DpbSize.NumReorderPics = (int)gb.UeLong();
            vps.DpbSize.MaxLatencyIncrease = (int)(gb.UeLong() - 1);
        }
        int depLen = gb.Ue31() + 2;
        if (depLen > 32) return Err.InvalidData;
        if (gb.Get1() != 0 && (int)gb.GetLong(depLen) > 2) return Err.PatchWelcome;
        uint nonVui = (uint)gb.Ue();
        if (nonVui > 4096) return Err.InvalidData;
        SkipLong(ref gb, nonVui * 8);
        gb.Get1();
        return 0;
    }

    public static int CeilLog2(int x) => x <= 1 ? 0 : BitOperations.Log2((uint)(x - 1)) + 1;

    /// <summary>ff_hevc_decode_nal_vps. <paramref name="raw"/> is the unescaped NAL with its header, up to the trailing bits.</summary>
    public int DecodeVps(H264Bits gb, ReadOnlySpan<byte> raw)
    {
        int start = gb.Pos;
        int id = gb.Get(4);
        if (Vps[id] is { } old && raw.SequenceEqual(old.Raw)) return 0;
        var vps = new HevcVps { Raw = raw.ToArray() };
        if (gb.Get(2) != 3) return Err.PatchWelcome;
        vps.MaxLayers = gb.Get(6) + 1;
        vps.MaxSubLayers = gb.Get(3) + 1;
        gb.Get1();
        if (gb.Get(16) != 0xFFFF) return Err.InvalidData;
        if (vps.MaxSubLayers > 7) return Err.InvalidData;
        Ptl ptl = default;
        if (ParsePtl(ref gb, true, ref ptl, vps.MaxSubLayers) < 0) return Err.InvalidData;
        for (int i = gb.Get1() != 0 ? 0 : vps.MaxSubLayers - 1; i < vps.MaxSubLayers; i++)
        {
            uint buffering = gb.UeLong() + 1;
            uint reorder = gb.UeLong();
            gb.UeLong();
            if (buffering is > MaxDpb or 0) return Err.InvalidData;
            if (reorder > buffering - 1 && Explode) return Err.InvalidData;
        }
        int maxLayerId = gb.Get(6);
        vps.NumLayerSets = (int)(gb.UeLong() + 1);
        if (vps.NumLayerSets is < 1 or > 1024 || (vps.NumLayerSets - 1L) * (maxLayerId + 1L) > gb.Left) return Err.InvalidData;
        ulong layer1 = 0;
        if (vps.NumLayerSets > 1)
        {
            int bits = maxLayerId + 1;
            if (bits > 32) layer1 = (ulong)gb.GetLong(bits - 32) << 32;
            layer1 |= gb.GetLong(Math.Min(bits, 32));
        }
        if (vps.NumLayerSets > 2) SkipLong(ref gb, (vps.NumLayerSets - 2L) * (maxLayerId + 1));
        vps.TimingInfoPresent = gb.Get1() != 0;
        if (vps.TimingInfoPresent)
        {
            vps.NumUnitsInTick = gb.GetLong(32);
            vps.TimeScale = gb.GetLong(32);
            if (gb.Get1() != 0) gb.UeLong();
            uint hrd = gb.UeLong();
            if (hrd > (uint)vps.NumLayerSets) return Err.InvalidData;
            for (int i = 0; i < hrd; i++)
            {
                gb.UeLong();
                (bool, bool, bool) h = default;
                DecodeHrd(ref gb, i == 0 || gb.Get1() != 0, ref h, vps.MaxSubLayers);
            }
        }
        if (vps.MaxLayers > 1 && gb.Get1() != 0)
        {
            int ret = DecodeVpsExt(ref gb, vps, layer1, start);
            if (ret == Err.PatchWelcome)
            {
                if ((Detect & (ErrorDetection.Bitstream | ErrorDetection.Compliant)) == 0 && vps.NbLayers == 2 && vps.Layer1IdInNuh != 0 && (vps.ScalabilityMask & Auxiliary) != 0)
                {
                    if (vps.NumDirectRefLayers1 == 0) vps.PocLsbNotPresent |= 2;
                }
                else vps.NbLayers = 1;
            }
            else if (ret < 0) return Err.InvalidData;
        }
        if (gb.Left < 0 && Vps[id] is not null) return Err.InvalidData;
        RemoveVps(id);
        Vps[id] = vps;
        return 0;
    }

    private static void DecodeCommonVui(ref H264Bits gb, HevcSps sps)
    {
        if (gb.Get1() != 0)
        {
            int idc = gb.Get(8);
            if (idc < PixelAspect.Length) sps.Sar = new(PixelAspect[idc].Num, PixelAspect[idc].Den);
            else if (idc == 255)
            {
                int n = gb.Get(16), d = gb.Get(16);
                sps.Sar = n == 0 || d == 0 ? new(0, 1) : new(n, d);
            }
        }
        if (gb.Get1() != 0) gb.Get1();
        sps.VideoSignalTypePresent = gb.Get1() != 0;
        if (sps.VideoSignalTypePresent)
        {
            gb.Skip(3);
            sps.FullRange = gb.Get1() != 0;
            sps.ColourDescriptionPresent = gb.Get1() != 0;
            if (sps.ColourDescriptionPresent)
            {
                int pri = gb.Get(8), trc = gb.Get(8), spc = gb.Get(8);
                sps.ColourPrimaries = pri is (>= 1 and <= 12 and not 3) or 22 ? pri : 2;
                sps.Transfer = trc is >= 1 and <= 18 and not 3 ? trc : 2;
                sps.Matrix = spc is >= 0 and <= 17 and not 3 ? spc : 2;
            }
        }
        if (gb.Get1() != 0)
        {
            int top = gb.Ue31();
            gb.Ue31();
            sps.ChromaLocation = top <= 5 ? top + 1 : 0;
        }
        else sps.ChromaLocation = 1;
    }

    private static void DecodeVui(ref H264Bits gb, HevcSps sps)
    {
        DecodeCommonVui(ref gb, sps);
        if (sps.VideoSignalTypePresent)
        {
            if (sps.FullRange && sps.PixFmt == PixelFormat.Yuv420p) sps.PixFmt = PixelFormat.Yuvj420p;
            if (sps.ColourDescriptionPresent && sps.Matrix == 0)
                sps.PixFmt = sps.PixFmt switch
                {
                    PixelFormat.Yuv444p => PixelFormat.Gbrp,
                    PixelFormat.Yuv444p10le => PixelFormat.Gbrp10le,
                    PixelFormat.Yuv444p12le => PixelFormat.Gbrp12le,
                    var f => f,
                };
        }
        gb.Get1(); // neutral chroma
        sps.FieldSeq = gb.Get1() != 0;
        sps.FrameFieldInfoPresent = gb.Get1() != 0;
        var backup = gb;
        bool alt = false;
        bool window = !(gb.Left >= 68 && gb.Peek(21) == 0x100000) && gb.Get1() != 0;
        if (window) sps.DefDispWin.Read(ref gb, sps.ChromaFormatIdc, sps.Width, sps.Height);
        while (true)
        {
            sps.VuiTimingPresent = gb.Get1() != 0;
            if (sps.VuiTimingPresent)
            {
                if (gb.Left < 66 && !alt) goto retry;
                sps.VuiNumUnitsInTick = gb.GetLong(32);
                sps.VuiTimeScale = gb.GetLong(32);
                if (gb.Get1() != 0) gb.UeLong();
                (bool, bool, bool) h = default;
                if (gb.Get1() != 0) DecodeHrd(ref gb, true, ref h, sps.MaxSubLayers);
            }
            if (gb.Get1() != 0)
            {
                if (gb.Left < 8 && !alt) goto retry;
                gb.Skip(3);
                for (int i = 0; i < 5; i++) gb.UeLong();
            }
            if (gb.Left >= 1 || alt) return;
        retry:
            gb = backup;
            sps.DefDispWin = default;
            (sps.VuiTimingPresent, sps.VuiNumUnitsInTick, sps.VuiTimeScale) = (false, 0, 0);
            alt = true;
        }
    }

    private static PixelFormat MapPixelFormat(int depth, int chroma) => (depth, chroma) switch
    {
        (8, 0) => PixelFormat.Gray,
        (8, 1) => PixelFormat.Yuv420p,
        (8, 2) => PixelFormat.Yuv422p,
        (8, 3) => PixelFormat.Yuv444p,
        (9, 0) => PixelFormat.Gray9le,
        (9, 1) => PixelFormat.Yuv420p9le,
        (9, 2) => PixelFormat.Yuv422p9le,
        (9, 3) => PixelFormat.Yuv444p9le,
        (10, 0) => PixelFormat.Gray10le,
        (10, 1) => PixelFormat.Yuv420p10le,
        (10, 2) => PixelFormat.Yuv422p10le,
        (10, 3) => PixelFormat.Yuv444p10le,
        (12, 0) => PixelFormat.Gray12le,
        (12, 1) => PixelFormat.Yuv420p12le,
        (12, 2) => PixelFormat.Yuv422p12le,
        (12, 3) => PixelFormat.Yuv444p12le,
        _ => PixelFormat.None,
    };

    /// <summary>av_image_check_size.</summary>
    private static bool CheckSize(uint w, uint h)
    {
        if (w - 1 >= int.MaxValue || h - 1 >= int.MaxValue) return false;
        long stride = 8L * w + 128 * 8;
        return stride < int.MaxValue && (UInt128)(ulong)stride * (h + 128UL) < int.MaxValue;
    }

    private int ParsePictureFormat(HevcSps sps, ref H264Bits gb)
    {
        uint chroma = gb.UeLong();
        if (chroma > 3) return Err.InvalidData;
        sps.ChromaFormatIdc = (int)chroma;
        if (chroma == 3) sps.SeparateColourPlane = gb.Get1() != 0;
        if (sps.SeparateColourPlane) sps.ChromaFormatIdc = 0;
        uint w = gb.UeLong(), h = gb.UeLong();
        if (!CheckSize(w, h)) return Err.Other;
        (sps.Width, sps.Height) = ((int)w, (int)h);
        if (gb.Get1() != 0 && !sps.PicConfWin.Read(ref gb, sps.ChromaFormatIdc, sps.Width, sps.Height)) return Err.InvalidData;
        if (IgnoreCrop) sps.PicConfWin = default;
        sps.BitDepth = gb.Ue31() + 8;
        if (sps.BitDepth > 16) return Err.InvalidData;
        sps.BitDepthChroma = gb.Ue31() + 8;
        if (sps.BitDepthChroma > 16) return Err.InvalidData;
        return sps.ChromaFormatIdc != 0 && sps.BitDepthChroma != sps.BitDepth ? Err.InvalidData : 0;
    }

    /// <summary>The picture format of an SPS with the multilayer extension comes from the VPS. The chroma bit depth stays 0, as in C.</summary>
    private static int ApplyRepFormat(HevcSps sps, HevcVps vps, ref H264Bits gb)
    {
        ref var rf = ref vps.RepFormat;
        if (vps.NbLayers == 1) return Err.Other;
        if (gb.Get1() != 0 && gb.Get(8) != 0) return Err.PatchWelcome;
        sps.SeparateColourPlane = rf.SeparateColourPlane;
        sps.ChromaFormatIdc = rf.SeparateColourPlane ? 0 : rf.ChromaFormatIdc;
        (sps.BitDepth, sps.Width, sps.Height, sps.PicConfWin) = (rf.BitDepth, rf.Width, rf.Height, rf.ConfWin);
        return CheckSize((uint)rf.Width, (uint)rf.Height) ? 0 : Err.Other;
    }

    /// <summary>ff_hevc_parse_sps.</summary>
    private int ParseSps(HevcSps sps, ref H264Bits gb, int nuhLayerId, bool applyDefDispWin)
    {
        sps.VpsId = gb.Get(4);
        if (Vps[sps.VpsId] is not { } vps) return Err.InvalidData;
        sps.Vps = vps;
        sps.MaxSubLayers = gb.Get(3) + 1;
        bool layerExt = nuhLayerId > 0 && sps.MaxSubLayers == 8;
        if (layerExt) sps.MaxSubLayers = vps.MaxSubLayers;
        if (sps.MaxSubLayers > vps.MaxSubLayers) return Err.InvalidData;
        int ret;
        if (!layerExt)
        {
            gb.Get1();
            Ptl ptl = default;
            ret = ParsePtl(ref gb, true, ref ptl, sps.MaxSubLayers);
            if (ret < 0) return ret;
            (sps.ProfileIdc, sps.LevelIdc, sps.ProfileCompat) = (ptl.ProfileIdc, ptl.LevelIdc, ptl.Compat);
        }
        uint id = gb.UeLong();
        if (id >= MaxSps) return Err.InvalidData;
        sps.SpsId = (int)id;
        ret = layerExt ? ApplyRepFormat(sps, vps, ref gb) : ParsePictureFormat(sps, ref gb);
        if (ret < 0) return ret;
        sps.OutputWindow = sps.PicConfWin;
        sps.PixFmt = MapPixelFormat(sps.BitDepth, sps.ChromaFormatIdc);
        if (sps.PixFmt == PixelFormat.None) return Err.InvalidData;
        (sps.HShift, sps.VShift) = (sps.ChromaFormatIdc is 1 or 2 ? 1 : 0, sps.ChromaFormatIdc == 1 ? 1 : 0);
        sps.PixelShift = sps.BitDepth > 8 ? 1 : 0;
        uint pocLsb = gb.UeLong() + 4;
        if (pocLsb > 16) return Err.InvalidData;
        sps.Log2MaxPocLsb = (int)pocLsb;

        int start = layerExt ? sps.MaxSubLayers : gb.Get1() != 0 ? 0 : sps.MaxSubLayers - 1;
        if (layerExt) sps.TemporalLayer.AsSpan().Fill(vps.DpbSize);
        for (int i = start; i < sps.MaxSubLayers; i++)
        {
            uint buffering = gb.UeLong() + 1, reorder = gb.UeLong(), latency = gb.UeLong() - 1;
            if (buffering > MaxDpb) return Err.InvalidData;
            if (reorder > buffering - 1)
            {
                if (Explode || reorder > MaxDpb - 1) return Err.InvalidData;
                buffering = reorder + 1;
            }
            sps.TemporalLayer[i] = new() { MaxDecPicBuffering = (int)buffering, NumReorderPics = (int)reorder, MaxLatencyIncrease = (int)latency };
        }
        for (int i = 0; i < start && !layerExt; i++) sps.TemporalLayer[i] = sps.TemporalLayer[start];

        uint minCb = gb.UeLong() + 3, diffCb = gb.UeLong(), minTb = gb.UeLong() + 2, diffTb = gb.UeLong();
        if (minCb is < 3 or > 30 || diffCb > 30 || minTb >= minCb || minTb < 2 || diffTb > 30) return Err.InvalidData;
        (sps.Log2MinCbSize, sps.Log2DiffMaxMinCbSize, sps.Log2MinTbSize, sps.Log2MaxTrafoSize) = ((int)minCb, (int)diffCb, (int)minTb, (int)(minTb + diffTb));
        sps.MaxTransformHierarchyDepthInter = (int)gb.UeLong();
        sps.MaxTransformHierarchyDepthIntra = (int)gb.UeLong();
        sps.ScalingListEnabled = gb.Get1() != 0;
        if (sps.ScalingListEnabled)
        {
            sps.ScalingList.SetDefault();
            if (layerExt && gb.Get1() != 0) return Err.PatchWelcome; // sps_infer_scaling_list_flag
            if (gb.Get1() != 0 && (ret = sps.ScalingList.Read(ref gb, sps.ChromaFormatIdc)) < 0) return ret;
        }
        sps.AmpEnabled = gb.Get1() != 0;
        sps.SaoEnabled = gb.Get1() != 0;
        sps.PcmEnabled = gb.Get1() != 0;
        if (sps.PcmEnabled)
        {
            sps.PcmBitDepth = gb.Get(4) + 1;
            sps.PcmBitDepthChroma = gb.Get(4) + 1;
            sps.Log2MinPcmCbSize = (int)Math.Min(gb.UeLong(), 60) + 3;
            sps.Log2MaxPcmCbSize = sps.Log2MinPcmCbSize + (int)Math.Min(gb.UeLong(), 60);
            if (Math.Max(sps.PcmBitDepth, sps.PcmBitDepthChroma) > sps.BitDepth) return Err.InvalidData;
            sps.PcmLoopFilterDisabled = gb.Get1() != 0;
        }
        uint nbRps = gb.UeLong();
        if (nbRps > 64) return Err.InvalidData;
        sps.StRps = new ShortTermRps[nbRps];
        for (int i = 0; i < nbRps; i++) sps.StRps[i] = new();
        for (int i = 0; i < nbRps; i++)
            if ((ret = DecodeShortTermRps(ref gb, sps.StRps[i], sps, i)) < 0) return ret;
        sps.LongTermRefPicsPresent = gb.Get1() != 0;
        if (sps.LongTermRefPicsPresent)
        {
            sps.NumLongTermRefPics = (byte)gb.UeLong();
            if (sps.NumLongTermRefPics > 32) return Err.InvalidData;
            for (int i = 0; i < sps.NumLongTermRefPics; i++)
            {
                sps.LtRefPicPocLsb[i] = gb.Get(sps.Log2MaxPocLsb);
                sps.UsedByCurrPicLt |= (uint)gb.Get1() << i;
            }
        }
        sps.TemporalMvpEnabled = gb.Get1() != 0;
        sps.StrongIntraSmoothing = gb.Get1() != 0;
        if (gb.Get1() != 0) DecodeVui(ref gb, sps);
        if (gb.Get1() != 0 && (ret = ParseSpsExtension(ref gb, sps)) < 0) return ret;
        if (applyDefDispWin)
        {
            sps.OutputWindow.Left += sps.DefDispWin.Left;
            sps.OutputWindow.Right += sps.DefDispWin.Right;
            sps.OutputWindow.Top += sps.DefDispWin.Top;
            sps.OutputWindow.Bottom += sps.DefDispWin.Bottom;
        }
        if (sps.OutputWindow.Left + (long)sps.OutputWindow.Right >= sps.Width || sps.OutputWindow.Top + (long)sps.OutputWindow.Bottom >= sps.Height)
        {
            if (Explode) return Err.InvalidData;
            sps.OutputWindow = sps.PicConfWin = default;
        }

        sps.Log2CtbSize = sps.Log2MinCbSize + sps.Log2DiffMaxMinCbSize;
        sps.Log2MinPuSize = sps.Log2MinCbSize - 1;
        if (sps.Log2CtbSize is > 6 or < 4) return Err.InvalidData;
        int ctb = sps.Log2CtbSize;
        sps.CtbWidth = (sps.Width + (1 << ctb) - 1) >> ctb;
        sps.CtbHeight = (sps.Height + (1 << ctb) - 1) >> ctb;
        sps.CtbCount = sps.CtbWidth * sps.CtbHeight;
        sps.MinCbWidth = sps.Width >> sps.Log2MinCbSize;
        sps.MinCbHeight = sps.Height >> sps.Log2MinCbSize;
        sps.MinTbWidth = sps.Width >> sps.Log2MinTbSize;
        sps.MinTbHeight = sps.Height >> sps.Log2MinTbSize;
        sps.MinPuWidth = sps.Width >> sps.Log2MinPuSize;
        sps.MinPuHeight = sps.Height >> sps.Log2MinPuSize;
        sps.TbMask = (1 << (ctb - sps.Log2MinTbSize)) - 1;
        sps.QpBdOffset = 6 * (sps.BitDepth - 8);
        int cbMask = (1 << sps.Log2MinCbSize) - 1;
        if ((sps.Width & cbMask) != 0 || (sps.Height & cbMask) != 0) return Err.InvalidData;
        if (sps.MaxTransformHierarchyDepthInter > ctb - sps.Log2MinTbSize || sps.MaxTransformHierarchyDepthIntra > ctb - sps.Log2MinTbSize) return Err.InvalidData;
        if (sps.MaxTransformHierarchyDepthInter < 0 || sps.MaxTransformHierarchyDepthIntra < 0) return Err.InvalidData; // not checked in C
        if (sps.Log2MaxTrafoSize > Math.Min(ctb, 5)) return Err.InvalidData;
        return gb.Left < 0 ? Err.InvalidData : 0;
    }

    private static int ParseSpsExtension(ref H264Bits gb, HevcSps sps)
    {
        sps.RangeExtension = gb.Get1() != 0;
        bool multilayer = gb.Get1() != 0, ext3d = gb.Get1() != 0;
        sps.SccExtension = gb.Get1() != 0;
        gb.Skip(4);
        if (sps.RangeExtension)
        {
            sps.TransformSkipRotation = gb.Get1() != 0;
            sps.TransformSkipContext = gb.Get1() != 0;
            sps.ImplicitRdpcm = gb.Get1() != 0;
            sps.ExplicitRdpcm = gb.Get1() != 0;
            sps.ExtendedPrecision = gb.Get1() != 0;
            sps.IntraSmoothingDisabled = gb.Get1() != 0;
            sps.HighPrecisionOffsets = gb.Get1() != 0;
            sps.PersistentRice = gb.Get1() != 0;
            sps.CabacBypassAlignment = gb.Get1() != 0;
            if (sps.ExtendedPrecision || sps.HighPrecisionOffsets || sps.CabacBypassAlignment)
                Log.Warn("HEVC: extended_precision_processing, high_precision_offsets or cabac_bypass_alignment not yet implemented");
        }
        if (multilayer) gb.Get1();
        if (ext3d)
        {
            gb.Skip(2);
            gb.UeLong();
            gb.Skip(4);
            gb.Skip(3);
            gb.UeLong();
            gb.Skip(5);
        }
        if (!sps.SccExtension) return 0;
        sps.CurrPicRef = gb.Get1() != 0;
        sps.PaletteMode = gb.Get1() != 0;
        if (sps.PaletteMode)
        {
            gb.Ue();
            gb.Ue();
            if (gb.Get1() != 0)
            {
                int n = gb.Ue() + 1;
                if (n > 128) return Err.InvalidData;
                for (int c = 0; c < (sps.ChromaFormatIdc == 0 ? 1 : 3); c++)
                    for (int i = 0; i < n; i++) gb.Skip(c == 0 ? sps.BitDepth : sps.BitDepthChroma);
            }
        }
        gb.Skip(2);
        sps.IntraBoundaryFilteringDisabled = gb.Get1() != 0;
        return 0;
    }

    /// <summary>ff_hevc_decode_nal_sps.</summary>
    public int DecodeSps(H264Bits gb, ReadOnlySpan<byte> raw, int nuhLayerId, bool applyDefDispWin)
    {
        foreach (var s in Sps)
            if (s is not null && raw.SequenceEqual(s.Raw)) return 0;
        var sps = new HevcSps { Raw = raw.ToArray() };
        int ret = ParseSps(sps, ref gb, nuhLayerId, applyDefDispWin);
        if (ret < 0) return ret;
        RemoveSps(sps.SpsId);
        Sps[sps.SpsId] = sps;
        return 0;
    }

    private static int PpsRangeExtensions(ref H264Bits gb, HevcPps pps, HevcSps sps)
    {
        if (pps.TransformSkip) pps.Log2MaxTransformSkipSize = gb.Ue31() + 2;
        pps.CrossComponentPrediction = gb.Get1() != 0;
        pps.ChromaQpOffsetListEnabled = gb.Get1() != 0;
        if (pps.ChromaQpOffsetListEnabled)
        {
            pps.DiffCuChromaQpOffsetDepth = gb.Ue31();
            pps.ChromaQpOffsetListLenMinus1 = gb.Ue31();
            if (pps.ChromaQpOffsetListLenMinus1 > 5) return Err.InvalidData;
            for (int i = 0; i <= pps.ChromaQpOffsetListLenMinus1; i++)
            {
                pps.CbQpOffsetList[i] = (sbyte)gb.Se();
                pps.CrQpOffsetList[i] = (sbyte)gb.Se();
            }
        }
        pps.Log2SaoOffsetScaleLuma = gb.Ue31();
        pps.Log2SaoOffsetScaleChroma = gb.Ue31();
        return pps.Log2SaoOffsetScaleLuma > Math.Max(sps.BitDepth - 10, 0) || pps.Log2SaoOffsetScaleChroma > Math.Max(sps.BitDepthChroma - 10, 0)
            ? Err.InvalidData : 0;
    }

    private static int PpsMultilayerExtension(ref H264Bits gb, HevcVps vps)
    {
        gb.Get1();
        if (gb.Get1() != 0) gb.Skip(6);
        int n = (byte)gb.Ue();
        if (n > vps.MaxLayers - 1) return Err.InvalidData;
        for (int i = 0; i < n; i++)
        {
            gb.Skip(6);
            for (int k = 0; k < 2; k++)
                if (gb.Get1() != 0)
                    for (int j = 0; j < 4; j++) gb.SeLong();
            if (gb.Get1() == 0) continue;
            gb.Ue31();
            gb.Ue31();
            gb.Ue();
            gb.Ue();
        }
        if (gb.Get1() == 0) return 0;
        // colour_mapping_table
        int layers = (byte)(gb.Ue() + 1);
        if (layers > 62) return Err.InvalidData;
        for (int i = 0; i < layers; i++) gb.Skip(6);
        int depth = gb.Get(2), parts = gb.Get(2);
        int li = (byte)(gb.Ue() + 8), ci = (byte)(gb.Ue() + 8), lo = (byte)(gb.Ue() + 8), co = (byte)(gb.Ue() + 8);
        if (lo < li || co < ci) return Err.InvalidData;
        int quant = gb.Get(2), flc = gb.Get(2) + 1;
        if (depth == 1)
        {
            gb.SeLong();
            gb.SeLong();
        }
        ColourMappingOctants(ref gb, 0, depth, 1 << parts, Math.Max(0, 10 + li - lo - quant - flc));
        return 0;
    }

    private static void ColourMappingOctants(ref H264Bits gb, int inpDepth, int depth, int parts, int resBits)
    {
        if (inpDepth < depth && gb.Get1() != 0)
        {
            for (int i = 0; i < 8; i++) ColourMappingOctants(ref gb, inpDepth + 1, depth, parts, resBits);
            return;
        }
        for (int i = 0; i < parts * 4; i++)
        {
            if (gb.Get1() == 0) continue;
            for (int c = 0; c < 3; c++)
            {
                uint q = gb.UeLong(), r = gb.GetLong(resBits);
                if ((q | r) != 0) gb.Get1();
            }
        }
    }

    private static void Pps3dExtension(ref H264Bits gb)
    {
        if (gb.Get1() == 0) return;
        int layers = gb.Get(6), bits = gb.Get(4) + 8;
        for (int i = 0; i <= layers; i++)
        {
            if (gb.Get1() == 0 || gb.Get1() != 0) continue;
            if (gb.Get1() != 0)
            {
                SkipLong(ref gb, 1L << bits);
                continue;
            }
            // delta_dlt
            uint num = gb.GetLong(bits), maxDiff = 0;
            int minDiff = -1;
            if (num == 0) continue;
            if (num > 1) maxDiff = gb.GetLong(bits);
            if (num > 2 && maxDiff != 0) minDiff = (int)gb.GetLong(BitOperations.Log2(maxDiff) + 1);
            if (maxDiff > (uint)(minDiff + 1)) SkipLong(ref gb, (num - 1L) * (BitOperations.Log2(maxDiff - (uint)(minDiff + 1)) + 1));
        }
    }

    private static int PpsSccExtension(ref H264Bits gb, HevcPps pps, HevcSps sps)
    {
        pps.CurrPicRef = gb.Get1() != 0;
        if (gb.Get1() != 0)
        {
            pps.SliceActQpOffsetsPresent = gb.Get1() != 0;
            int y = (sbyte)(gb.Se() - 5), cb = (sbyte)(gb.Se() - 5), cr = (sbyte)(gb.Se() - 3);
            if (y is <= -12 or >= 12 || cb is <= -12 or >= 12 || cr is <= -12 or >= 12) return Err.InvalidData;
        }
        if (gb.Get1() == 0) return 0;
        int n = (byte)gb.Ue();
        if (n == 0) return 0;
        if (n > 128) return Err.InvalidData;
        bool mono = gb.Get1() != 0;
        int luma = gb.Ue31() + 8, chroma = 8;
        if (luma != sps.BitDepth) return Err.InvalidData;
        if (!mono && (chroma = gb.Ue31() + 8) != sps.BitDepthChroma) return Err.InvalidData;
        for (int c = 0; c < (mono ? 1 : 3); c++)
            for (int i = 0; i < n; i++) gb.Skip(c == 0 ? luma : chroma);
        return 0;
    }

    /// <summary>ff_hevc_decode_nal_pps.</summary>
    public int DecodePps(H264Bits gb, ReadOnlySpan<byte> raw)
    {
        uint id = gb.UeLong();
        if (id >= MaxPps) return Err.InvalidData;
        if (Pps[id] is { } old && raw.SequenceEqual(old.Raw)) return 0;
        var pps = new HevcPps { Raw = raw.ToArray(), PpsId = (int)id };
        uint spsId = gb.UeLong();
        if (spsId >= MaxSps || Sps[spsId] is not { } sps) return Err.InvalidData;
        pps.SpsId = (int)spsId;
        pps.Sps = sps;
        pps.DependentSliceSegments = gb.Get1() != 0;
        pps.OutputFlagPresent = gb.Get1() != 0;
        pps.NumExtraSliceHeaderBits = gb.Get(3);
        pps.SignDataHiding = gb.Get1() != 0;
        pps.CabacInitPresent = gb.Get1() != 0;
        pps.NumRefIdxL0Default = gb.Ue31() + 1;
        pps.NumRefIdxL1Default = gb.Ue31() + 1;
        if (pps.NumRefIdxL0Default >= MaxRefs || pps.NumRefIdxL1Default >= MaxRefs) return 0; // C returns success without storing it
        pps.PicInitQpMinus26 = gb.Se();
        pps.ConstrainedIntraPred = gb.Get1() != 0;
        pps.TransformSkip = gb.Get1() != 0;
        pps.CuQpDeltaEnabled = gb.Get1() != 0;
        if (pps.CuQpDeltaEnabled) pps.DiffCuQpDeltaDepth = (int)gb.UeLong();
        if (pps.DiffCuQpDeltaDepth < 0 || pps.DiffCuQpDeltaDepth > sps.Log2DiffMaxMinCbSize) return Err.InvalidData;
        pps.CbQpOffset = gb.Se();
        if (pps.CbQpOffset is < -12 or > 12) return Err.InvalidData;
        pps.CrQpOffset = gb.Se();
        if (pps.CrQpOffset is < -12 or > 12) return Err.InvalidData;
        pps.SliceChromaQpOffsetsPresent = gb.Get1() != 0;
        pps.WeightedPred = gb.Get1() != 0;
        pps.WeightedBipred = gb.Get1() != 0;
        pps.TransquantBypassEnable = gb.Get1() != 0;
        pps.TilesEnabled = gb.Get1() != 0;
        pps.EntropyCodingSync = gb.Get1() != 0;
        bool uniform = true;
        if (pps.TilesEnabled)
        {
            int cols = gb.Ue(), rows = gb.Ue();
            if (cols < 0 || cols >= sps.CtbWidth || rows < 0 || rows >= sps.CtbHeight) return Err.InvalidData;
            (pps.NumTileColumns, pps.NumTileRows) = (cols + 1, rows + 1);
            uniform = gb.Get1() != 0;
            if (!uniform)
            {
                if (!ReadTileSizes(ref gb, pps.ColumnWidth = new int[cols + 1], sps.CtbWidth)) return Err.InvalidData;
                if (!ReadTileSizes(ref gb, pps.RowHeight = new int[rows + 1], sps.CtbHeight)) return Err.InvalidData;
            }
            pps.LoopFilterAcrossTiles = gb.Get1() != 0;
        }
        pps.LoopFilterAcrossSlices = gb.Get1() != 0;
        pps.DeblockingControlPresent = gb.Get1() != 0;
        if (pps.DeblockingControlPresent)
        {
            pps.DeblockingOverrideEnabled = gb.Get1() != 0;
            pps.DisableDbf = gb.Get1() != 0;
            if (!pps.DisableDbf)
            {
                int beta = gb.Se(), tc = gb.Se();
                if (beta is < -6 or > 6 || tc is < -6 or > 6) return Err.InvalidData;
                (pps.BetaOffset, pps.TcOffset) = (2 * beta, 2 * tc);
            }
        }
        pps.ScalingListPresent = gb.Get1() != 0;
        int ret;
        if (pps.ScalingListPresent)
        {
            pps.ScalingList.SetDefault();
            if ((ret = pps.ScalingList.Read(ref gb, sps.ChromaFormatIdc)) < 0) return ret;
        }
        pps.ListsModificationPresent = gb.Get1() != 0;
        uint merge = gb.UeLong();
        if (merge > sps.Log2CtbSize) return Err.InvalidData;
        pps.Log2ParallelMergeLevel = (int)merge + 2;
        pps.SliceHeaderExtensionPresent = gb.Get1() != 0;
        if (gb.Get1() != 0)
        {
            bool range = gb.Get1() != 0, multilayer = gb.Get1() != 0, ext3d = gb.Get1() != 0, scc = gb.Get1() != 0;
            gb.Skip(4);
            if (sps.ProfileIdc >= 4 && range && (ret = PpsRangeExtensions(ref gb, pps, sps)) < 0) return ret;
            if (multilayer && (ret = PpsMultilayerExtension(ref gb, sps.Vps!)) < 0) return ret;
            if (ext3d) Pps3dExtension(ref gb);
            if (scc && (ret = PpsSccExtension(ref gb, pps, sps)) < 0) return ret;
        }
        pps.Setup(uniform);
        Pps[id] = pps;
        return 0;
    }

    private static bool ReadTileSizes(ref H264Bits gb, int[] sizes, int total)
    {
        ulong sum = 0;
        for (int i = 0; i < sizes.Length - 1; i++)
        {
            uint v = gb.UeLong() + 1;
            sizes[i] = (int)v;
            sum += v;
        }
        if (sum >= (ulong)total) return false;
        sizes[^1] = total - (int)sum;
        return true;
    }

    /// <summary>The frame rate export_stream_params derives from the VPS or VUI timing.</summary>
    public static Rational? FrameRate(HevcSps sps)
    {
        uint num = 0, den = 0;
        if (sps.Vps!.TimingInfoPresent) (num, den) = (sps.Vps.NumUnitsInTick, sps.Vps.TimeScale);
        else if (sps.VuiTimingPresent) (num, den) = (sps.VuiNumUnitsInTick, sps.VuiTimeScale);
        if (num == 0 || den == 0) return null;
        var r = Rational.Reduce(num, den, 1 << 30);
        return new(r.Den, r.Num);
    }

    /// <summary>ff_hevc_compute_poc2.</summary>
    public static int ComputePoc(int log2MaxPocLsb, int pocTid0, int pocLsb, int nalType)
    {
        int max = 1 << log2MaxPocLsb, prevLsb = pocTid0 % max, prevMsb = pocTid0 - prevLsb, msb;
        if (pocLsb < prevLsb && prevLsb - pocLsb >= max / 2) msb = prevMsb + max;
        else if (pocLsb > prevLsb && pocLsb - prevLsb > max / 2) msb = prevMsb - max;
        else msb = prevMsb;
        if (nalType is NalUnit.BlaWLp or NalUnit.BlaWRadl or NalUnit.BlaNLp) msb = 0;
        return msb + pocLsb;
    }
}
