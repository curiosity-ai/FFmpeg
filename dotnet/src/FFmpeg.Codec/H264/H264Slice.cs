// Port of the H264SliceContext half of libavcodec/h264dec.h and h264_slice.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

/// <summary>H264SliceContext: slice header, macroblock caches and the macroblock level decoder.</summary>
internal sealed partial class H264Slice
{
    public const int TypeI = 1, TypeP = 2, TypeB = 3;
    public const int MaxMmco = 32 * 2 + 3;
    /// <summary>scan8[0], and the row stride of every *_cache.</summary>
    public const int S0 = 4 + 1 * 8;
    public const sbyte ListNotUsed = -1, PartNotAvailable = -2;

    private readonly H264Decoder _h;
    public H264Bits Gb, GbDpb, GbDpc;

    // slice header
    public int SliceNum, SliceType, SliceTypeNos, PpsId, FirstMbAddr, FrameNum, PictureStructure, CurrPicNum, MaxPicNum;
    public int IdrPicId, PocLsb, DeltaPocBottom, DeltaPoc0, DeltaPoc1, RedundantPicCount;
    public bool DirectSpatialMvPred, ExplicitRefMarking;
    public int ListCount;
    public readonly int[] RefCount = new int[2];
    public readonly (int Op, uint Val)[] RefModifications = new (int, uint)[64];
    public readonly int[] NbRefModifications = new int[2];
    public readonly Mmco[] Mmcos = new Mmco[MaxMmco];
    public int NbMmco;
    public int CabacInitIdc, Qscale, ChromaQp0, ChromaQp1, LastQscaleDiff;
    public int DeblockingFilter, AlphaC0Offset, BetaOffset, QpThresh;
    public readonly H264PredWeight Pwt = new();
    public bool DataPartitioning, DpbAvailable, DpcAvailable;
    private uint _sliceId;

    /// <summary>[list * 48 + ref]: 0..15/31 frames or fields, 16.. MBAFF field references.</summary>
    public readonly H264Ref[] RefList = new H264Ref[96];

    // position
    public int MbX, MbY, MbXy, ResyncMbX, ResyncMbY;
    public bool MbField;

    /// <summary>scan8, indexable with 6 bits.</summary>
    internal static ReadOnlySpan<byte> Scan8 =>
    [
        4 + 1 * 8, 5 + 1 * 8, 4 + 2 * 8, 5 + 2 * 8, 6 + 1 * 8, 7 + 1 * 8, 6 + 2 * 8, 7 + 2 * 8,
        4 + 3 * 8, 5 + 3 * 8, 4 + 4 * 8, 5 + 4 * 8, 6 + 3 * 8, 7 + 3 * 8, 6 + 4 * 8, 7 + 4 * 8,
        4 + 6 * 8, 5 + 6 * 8, 4 + 7 * 8, 5 + 7 * 8, 6 + 6 * 8, 7 + 6 * 8, 6 + 7 * 8, 7 + 7 * 8,
        4 + 8 * 8, 5 + 8 * 8, 4 + 9 * 8, 5 + 9 * 8, 6 + 8 * 8, 7 + 8 * 8, 6 + 9 * 8, 7 + 9 * 8,
        4 + 11 * 8, 5 + 11 * 8, 4 + 12 * 8, 5 + 12 * 8, 6 + 11 * 8, 7 + 11 * 8, 6 + 12 * 8, 7 + 12 * 8,
        4 + 13 * 8, 5 + 13 * 8, 4 + 14 * 8, 5 + 14 * 8, 6 + 13 * 8, 7 + 13 * 8, 6 + 14 * 8, 7 + 14 * 8,
        0 + 0 * 8, 0 + 5 * 8, 0 + 10 * 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    // caches (8 entries per row)
    private readonly sbyte[] _refCache = new sbyte[2 * 40];
    private readonly int[] _mvCache = new int[2 * 40];
    private readonly ushort[] _mvdCache = new ushort[2 * 40];
    private readonly byte[] _directCache = new byte[40];
    private readonly sbyte[] _intraModeCache = new sbyte[40];
    private readonly byte[] _nnzCache = new byte[16 * 8];
    private readonly ushort[] _subMbType = new ushort[4];

    // neighbours
    private int _topMbXy, _topleftMbXy, _toprightMbXy, _leftXy0, _leftXy1;
    private int _topType, _topleftType, _toprightType, _leftType0, _leftType1;
    private int _topleftPartition, _leftBlock;
    private int _topleftSamples, _topSamples, _toprightSamples, _leftSamples;
    private int _neighborTransformSize;
    private int _topCbp, _leftCbp, _cbp;
    private int _chromaPredMode, _intra16x16PredMode;

    // per-slice row tables: [mb2br_xy + n]
    private sbyte[] _intraModeTable = [];
    private ushort[] _mvd0 = [], _mvd1 = [];

    // cached picture tables
    private int[] _mbType = [], _mv0 = [], _mv1 = [];
    private sbyte[] _ref0 = [], _ref1 = [];
    private byte[] _qscaleTab = [];
    private ushort[] _sliceTab = [], _cbpTab = [];
    private byte[] _nnzTab = [], _chromaModeTab = [], _directTab = [], _listCountTab = [];
    private int[] _mb2b = [], _mb2br = [];
    private int _mbStride, _bStride, _mbBias, _mbWidth, _mbHeight;
    private H264Pps _pps = null!;
    private H264Sps _sps = null!;
    private bool _frameMbaff, _transform8x8, _constrainedIntra;
    private int _chromaIdc, _bitDepth;

    // direct prediction
    private readonly int[] _distScale = new int[32], _distScaleField = new int[2 * 32];
    /// <summary>[list * 48 + ref] and [field * 96 + list * 48 + ref]</summary>
    private readonly int[] _mapCol = new int[2 * 48], _mapColField = new int[4 * 48];
    private int _colFieldOff, _colParity;

    private int _mbSkipRun;
    private bool _prevMbSkipped, _nextMbSkipped;

    // residuals: 3 * 256 coefficients (transposed as in C), 3 * 16 luma DC
    internal readonly int[] _mb = new int[3 * 256 + 64];
    private readonly int[] _mbLumaDc = new int[3 * 16];

    public H264Slice(H264Decoder h) => _h = h;

    private static ReadOnlySpan<byte> GolombToPictType => [TypeP, TypeB, TypeI, 6, 5];

    private static int ChromaQp(H264Pps pps, int t, int qp) => pps.ChromaQpTable[(t * 128 + qp) & 255];

    /// <summary>ff_h264_slice_context_init and the per-slice tables of ff_h264_alloc_tables.</summary>
    public void ContextInit()
    {
        int n = 2 * _h.MbStride * 8 + 8;
        _intraModeTable = new sbyte[n];
        _mvd0 = new ushort[n];
        _mvd1 = new ushort[n];
        for (int l = 0; l < 2; l++)
        {
            _refCache[l * 40 + Scan8[5] + 1] = PartNotAvailable;
            _refCache[l * 40 + Scan8[7] + 1] = PartNotAvailable;
            _refCache[l * 40 + Scan8[13] + 1] = PartNotAvailable;
        }
        ReconInit();
    }

    /// <summary>h264_slice_header_parse.</summary>
    public bool ParseHeader(in H264Nal nal, bool firstSlice)
    {
        var h = _h;
        uint first = Gb.UeLong();
        FirstMbAddr = first > int.MaxValue ? int.MaxValue : (int)first;
        int type = Gb.Ue31();
        if ((uint)type > 9) return false;
        if (type > 4) type -= 5;
        SliceType = GolombToPictType[type];
        SliceTypeNos = SliceType & 3;
        if (nal.Type == NalType.IdrSlice && SliceTypeNos != TypeI) return false;
        PpsId = Gb.Ue();
        if ((uint)PpsId >= H264ParamSets.MaxPps || h.Ps.PpsList[PpsId] is not { } pps) return false;
        var sps = pps.Sps;
        FrameNum = Gb.Get(sps.Log2MaxFrameNum);
        if (!firstSlice && h.Poc.FrameNum != FrameNum) return false;

        PictureStructure = Pict.Frame;
        if (sps.FrameMbsOnly == 0)
        {
            if (!sps.Direct8x8Inference && SliceType == TypeB) return false;
            if (Gb.Get1() != 0) PictureStructure = Pict.Top + Gb.Get1();
        }
        MbField = PictureStructure != Pict.Frame;
        if (PictureStructure == Pict.Frame)
        {
            CurrPicNum = FrameNum;
            MaxPicNum = 1 << sps.Log2MaxFrameNum;
        }
        else
        {
            CurrPicNum = 2 * FrameNum + 1;
            MaxPicNum = 1 << (sps.Log2MaxFrameNum + 1);
        }
        if (nal.Type == NalType.IdrSlice)
        {
            uint id = Gb.UeLong();
            if (id < 65536) IdrPicId = (int)id;
        }
        PocLsb = DeltaPocBottom = DeltaPoc0 = DeltaPoc1 = 0;
        bool picOrder = pps.PicOrderPresent == 1 && PictureStructure == Pict.Frame;
        if (sps.PocType == 0)
        {
            PocLsb = Gb.Get(sps.Log2MaxPocLsb);
            if (picOrder) DeltaPocBottom = Gb.Se();
        }
        if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero)
        {
            DeltaPoc0 = Gb.Se();
            if (picOrder) DeltaPoc1 = Gb.Se();
        }
        RedundantPicCount = pps.RedundantPicCntPresent ? Gb.Ue() : 0;
        if (SliceTypeNos == TypeB) DirectSpatialMvPred = Gb.Get1() != 0;
        if (!H264ParseUtil.ParseRefCount(out ListCount, out RefCount[0], out RefCount[1], ref Gb, pps, SliceTypeNos, PictureStructure)) return false;
        if (SliceTypeNos != TypeI && !DecodeRefPicListReordering())
        {
            RefCount[0] = RefCount[1] = 0;
            return false;
        }
        Pwt.UseWeight = 0;
        Pwt.LumaFlag[0] = Pwt.LumaFlag[1] = Pwt.ChromaFlag[0] = Pwt.ChromaFlag[1] = 0;
        if ((pps.WeightedPred != 0 && SliceTypeNos == TypeP) || (pps.WeightedBipredIdc == 1 && SliceTypeNos == TypeB))
            if (!Pwt.Parse(ref Gb, sps, RefCount[0], RefCount[1], SliceTypeNos == TypeB, PictureStructure == Pict.Frame)) return false;
        ExplicitRefMarking = false;
        if (nal.RefIdc == 0) NbMmco = 0;
        else if (!DecodeRefPicMarking(nal.Type) && _h.Explode) return false;
        if (SliceTypeNos != TypeI && pps.Cabac)
        {
            int idc = Gb.Ue31();
            if ((uint)idc > 2) return false;
            CabacInitIdc = idc;
        }
        LastQscaleDiff = 0;
        int qp = pps.InitQp + Gb.Se();
        if ((uint)qp > (uint)(51 + 6 * (sps.BitDepthLuma - 8))) return false;
        Qscale = qp;
        ChromaQp0 = ChromaQp(pps, 0, qp);
        ChromaQp1 = ChromaQp(pps, 1, qp);
        if (SliceType == 6) Gb.Get1();
        if (SliceType is 5 or 6) Gb.Se();
        DeblockingFilter = 1;
        AlphaC0Offset = BetaOffset = 0;
        if (pps.DeblockingParamsPresent)
        {
            int idc = Gb.Ue31();
            if ((uint)idc > 2) return false;
            DeblockingFilter = idc < 2 ? idc ^ 1 : idc;
            if (DeblockingFilter != 0)
            {
                int a = Gb.Se(), b = Gb.Se();
                if (a is > 6 or < -6 || b is > 6 or < -6) return false;
                AlphaC0Offset = a * 2;
                BetaOffset = b * 2;
            }
        }
        return true;
    }

    /// <summary>h264_parse_slice_id.</summary>
    public bool ParseSliceId()
    {
        var pps = _h.Ps.PpsList[PpsId]!;
        uint n = (uint)(pps.Sps.MbWidth * pps.Sps.MbHeight);
        if (pps.Cabac) return false;
        if (PictureStructure != Pict.Frame || pps.Sps.MbAff) n /= 2;
        _sliceId = Gb.UeLong();
        if (_sliceId >= n) return false;
        DataPartitioning = true;
        return true;
    }

    /// <summary>ff_h264_attach_slice_partition.</summary>
    public bool AttachPartition(H264Bits gb, int type)
    {
        var pps = _h.Ps.PpsList[PpsId]!;
        if (!DataPartitioning) return false;
        uint id = gb.UeLong();
        int redundant = 0;
        if (pps.Sps.ResidualColorTransform) gb.Skip(2);
        if (pps.RedundantPicCntPresent) redundant = gb.Ue();
        if (gb.Left < 0 || id != _sliceId || redundant != RedundantPicCount) return false;
        if (type == NalType.Dpb)
        {
            GbDpb = gb;
            DpbAvailable = true;
        }
        else
        {
            GbDpc = gb;
            DpcAvailable = true;
        }
        return true;
    }

    private void CacheTables()
    {
        var h = _h;
        var t = h.CurPic!.Tables!;
        (_mbType, _qscaleTab, _mv0, _mv1, _ref0, _ref1) = (t.MbType, t.Qscale, t.Mv[0], t.Mv[1], t.RefIndex[0], t.RefIndex[1]);
        (_sliceTab, _cbpTab, _nnzTab, _chromaModeTab, _directTab, _listCountTab, _mb2b, _mb2br) =
            (h.SliceTable, h.CbpTable, h.NonZeroCount, h.ChromaPredModeTable, h.DirectTable, h.ListCounts, h.Mb2bXy, h.Mb2brXy);
        (_mbStride, _bStride, _mbBias, _mbWidth, _mbHeight) = (h.MbStride, h.BStride, h.MbBias, h.MbWidth, h.MbHeight);
        _pps = h.Ps.Pps!;
        _sps = h.Ps.Sps!;
        _frameMbaff = h.MbAffFrame;
        _transform8x8 = _pps.Transform8x8Mode;
        _constrainedIntra = _pps.ConstrainedIntraPred;
        _chromaIdc = _sps.ChromaFormatIdc;
        _bitDepth = h.BitDepth;
        SetupPicture();
    }

    /// <summary>Points the slice at the current picture, as its last slice header may have been invalid.</summary>
    public void PrepareConcealment()
    {
        CacheTables();
        _frameMbaff = MbField = false;
        _nnzCache.AsSpan().Clear();
    }

    /// <summary>h264_er_decode_mb: predicts a whole macroblock with one vector.</summary>
    public void ConcealMb(int refIdx, int mv, int mbX, int mbY)
    {
        (MbX, MbY, MbXy) = (mbX, mbY, mbX + mbY * _mbStride + _mbBias);
        if (refIdx >= RefCount[0] || RefList[refIdx].Buf0 is null) refIdx = 0;
        if ((RefList[refIdx].Reference & 3) != 3) return;
        _ref0.AsSpan(4 * MbXy, 4).Fill((sbyte)refIdx);
        FillRect(_refCache, S0, 4, 4, (sbyte)refIdx);
        FillRect(_mvCache, S0, 4, 4, mv);
        HlDecodeMb();
    }

    private void PredictFieldDecodingFlag()
    {
        int xy = MbX + MbY * _mbStride + _mbBias;
        int type = _sliceTab[xy - 1] == SliceNum ? _mbType[xy - 1] : _sliceTab[xy - _mbStride] == SliceNum ? _mbType[xy - _mbStride] : 0;
        MbField = (type & Mb.Interlaced) != 0;
    }

    /// <summary>decode_slice. Decoding errors end the slice, leaving the rest to error concealment; false then.</summary>
    public bool DecodeSlice()
    {
        CacheTables();
        _mbSkipRun = -1;
        if (_pps.Cabac)
        {
            if (!InitCabacReader()) return false;
            InitCabacStates();
            return _frameMbaff ? RunCabac<CabacMbaff>() : RunCabac<CabacFrame>();
        }
        return _frameMbaff ? RunCavlc<CavlcMbaff>() : RunCavlc<CavlcFrame>();
    }

    private bool CheckOverlap()
    {
        if (MbX + MbY * _mbWidth >= _mbWidth * _mbHeight)
        {
            ErAdd(MbX, MbY, H264ErrorResilience.MbError);
            return false;
        }
        if (_sliceTab[MbX + MbY * _mbStride + _mbBias] != 0xFFFF)
        {
            if (MbX != ResyncMbX || MbY != ResyncMbY) ErAdd(MbX - 1, MbY, H264ErrorResilience.MbError);
            return false;
        }
        return true;
    }

    private void ErAdd(int endX, int endY, int status) => _h.Er.AddSlice(ResyncMbX, ResyncMbY, endX, endY, status);

    /// <summary>End of a macroblock row: filters it and moves on to the next one.</summary>
    private void FinishRow(ref int lfStart)
    {
        LoopFilterRow(lfStart, MbX);
        MbX = lfStart = 0;
        ++MbY;
        if (_h.FieldOrMbaff)
        {
            ++MbY;
            if (_frameMbaff && MbY < _mbHeight) PredictFieldDecodingFlag();
        }
    }

    private bool RunCabac<C>() where C : struct, IMbConfig
    {
        int lfStart = MbX;
        while (true)
        {
            if (!CheckOverlap()) return false;
            bool ok = DecodeMbCabac<C>();
            if (ok) HlDecodeMb();
            if (ok && C.Mbaff)
            {
                MbY++;
                ok = DecodeMbCabac<C>();
                if (ok) HlDecodeMb();
                MbY--;
            }
            bool eos = _cabac.Terminate();
            if (!ok || CabacOverread)
            {
                ErAdd(MbX, MbY, H264ErrorResilience.MbError);
                return false;
            }
            if (++MbX >= _mbWidth) FinishRow(ref lfStart);
            if (eos || MbY >= _mbHeight)
            {
                ErAdd(MbX - 1, MbY, H264ErrorResilience.MbEnd);
                if (MbX > lfStart) LoopFilterRow(lfStart, MbX);
                return true;
            }
        }
    }

    private bool RunCavlc<C>() where C : struct, IMbConfig
    {
        int lfStart = MbX;
        while (true)
        {
            if (!CheckOverlap()) return false;
            bool ok = DecodeMbCavlc<C>();
            if (ok) HlDecodeMb();
            if (ok && C.Mbaff)
            {
                MbY++;
                ok = DecodeMbCavlc<C>();
                if (ok) HlDecodeMb();
                MbY--;
            }
            if (!ok)
            {
                ErAdd(MbX, MbY, H264ErrorResilience.MbError);
                return false;
            }
            if (++MbX >= _mbWidth)
            {
                FinishRow(ref lfStart);
                if (MbY >= _mbHeight)
                {
                    bool complete = Gb.Left == 0 || Gb.Left > 0 && (_h.Detect & ErrorDetection.Aggressive) == 0;
                    ErAdd(complete ? MbX - 1 : MbX, MbY, H264ErrorResilience.MbEnd);
                    return complete;
                }
            }
            if (Gb.Left <= 0 && _mbSkipRun <= 0)
            {
                if (Gb.Left == 0)
                {
                    ErAdd(MbX - 1, MbY, H264ErrorResilience.MbEnd);
                    if (MbX > lfStart) LoopFilterRow(lfStart, MbX);
                }
                else ErAdd(MbX, MbY, H264ErrorResilience.MbError);
                return Gb.Left == 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fill4x4(int[] a, int i, int v)
    {
        a.AsSpan(i, 4).Fill(v);
        a.AsSpan(i + 8, 4).Fill(v);
        a.AsSpan(i + 16, 4).Fill(v);
        a.AsSpan(i + 24, 4).Fill(v);
    }

    /// <summary>fill_rectangle for 32 bit entries with a stride of 8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRect(int[] a, int i, int w, int h, int v)
    {
        for (; h > 0; h--, i += 8)
        {
            a[i] = v;
            if (w > 1) a[i + 1] = v;
            if (w > 2) a[i + 3] = a[i + 2] = v;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRect(ushort[] a, int i, int w, int h, ushort v)
    {
        for (; h > 0; h--, i += 8)
        {
            a[i] = v;
            if (w > 1) a[i + 1] = v;
            if (w > 2) a[i + 3] = a[i + 2] = v;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRect(sbyte[] a, int i, int w, int h, sbyte v)
    {
        for (; h > 0; h--, i += 8)
        {
            a[i] = v;
            if (w > 1) a[i + 1] = v;
            if (w > 2) a[i + 3] = a[i + 2] = v;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pack(int x, int y) => (ushort)x | y << 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MidPred(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MidPredMv(int a, int b, int c) =>
        Pack(MidPred((short)a, (short)b, (short)c), MidPred(a >> 16, b >> 16, c >> 16));
}
