// Port of the H264SliceContext half of libavcodec/h264dec.h and h264_slice.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Threading;

namespace SharpFF.Codec.H264;

/// <summary>H264SliceContext: slice header, macroblock caches and the macroblock level decoder.</summary>
internal sealed partial class H264Slice
{
    public const int TypeI = 1, TypeP = 2, TypeB = 3;
    public const int MaxMmco = H264Bits.MaxMmco;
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
    private bool _colLongRef;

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

    // ------------------------------------------------------------------ state of the decoder that the macroblock level needs

    private H264Picture _cur = null!;
    private H264PicContext _ctx = null!;
    private int _x264Build;
    private bool _bugDpNnz;
    /// <summary>ref2frm of this slice.</summary>
    public readonly int[] Ref2Frm = new int[2 * 64];
    public bool IsMbaff => _frameMbaff;

    /// <summary>Takes over what later headers may change.</summary>
    public void Capture()
    {
        var h = _h;
        _cur = h.CurPic!;
        _pps = h.Ps.Pps!;
        _sps = h.Ps.Sps!;
        _frameMbaff = h.MbAffFrame;
        if (_bitDepth > 8 != h.BitDepth > 8 && _bitDepth != 0 && HasResidue) ConvertResidue(h.BitDepth > 8);
        _bitDepth = h.BitDepth;
        (_x264Build, _bugDpNnz) = (h.X264Build, h.BugDpNnz);
    }

    /// <summary>Allocates the row tables if they do not fit the picture size.</summary>
    public void PrepareTables()
    {
        if (_topBorders.Length != 2 * BorderSize * (_h.MbStride + 1)) ContextInit();
    }

    /// <summary>Makes this a copy of a slice whose header has been parsed, to be decoded by another thread.</summary>
    public void CopyFrom(H264Slice s)
    {
        (Gb, GbDpb, GbDpc) = (s.Gb, s.GbDpb, s.GbDpc);
        (SliceNum, SliceType, SliceTypeNos, FirstMbAddr, PictureStructure) = (s.SliceNum, s.SliceType, s.SliceTypeNos, s.FirstMbAddr, s.PictureStructure);
        (DirectSpatialMvPred, ListCount, RefCount[0], RefCount[1]) = (s.DirectSpatialMvPred, s.ListCount, s.RefCount[0], s.RefCount[1]);
        (CabacInitIdc, Qscale, ChromaQp0, ChromaQp1, LastQscaleDiff) = (s.CabacInitIdc, s.Qscale, s.ChromaQp0, s.ChromaQp1, s.LastQscaleDiff);
        (DeblockingFilter, AlphaC0Offset, BetaOffset, QpThresh) = (s.DeblockingFilter, s.AlphaC0Offset, s.BetaOffset, s.QpThresh);
        (DataPartitioning, DpbAvailable, DpcAvailable) = (s.DataPartitioning, s.DpbAvailable, s.DpcAvailable);
        (MbX, MbY, ResyncMbX, ResyncMbY, MbField) = (s.MbX, s.MbY, s.ResyncMbX, s.ResyncMbY, s.MbField);
        s.RefList.AsSpan().CopyTo(RefList);
        s.Ref2Frm.AsSpan().CopyTo(Ref2Frm);
        Pwt.CopyFrom(s.Pwt);
        if (SliceTypeNos == TypeB)
        {
            s._distScale.AsSpan().CopyTo(_distScale);
            s._distScaleField.AsSpan().CopyTo(_distScaleField);
            s._mapCol.AsSpan().CopyTo(_mapCol);
            s._mapColField.AsSpan().CopyTo(_mapColField);
        }
        (_colFieldOff, _colParity, _colLongRef) = (s._colFieldOff, s._colParity, s._colLongRef);
        (_cur, _pps, _sps, _frameMbaff, _bitDepth) = (s._cur, s._pps, s._sps, s._frameMbaff, s._bitDepth);
        (_x264Build, _bugDpNnz) = (s._x264Build, s._bugDpNnz);
        WaitForReferences = s.WaitForReferences;
    }

    // ------------------------------------------------------------------ threads

    /// <summary>
    /// Damaged macroblocks leave coefficients behind which, as in C, are added to later ones. The slices of a job hand them on like
    /// a single slice decoder would. (Not to the next picture: it is being decoded already. C with frame threads does not either.)
    /// </summary>
    public void SetResidue(int[] mb, bool any, int cbp = 0)
    {
        _cbp = cbp;
        if (any) mb.CopyTo(_mb, 0);
        else Array.Clear(_mb);
    }

    /// <summary>In C coefficients take 16 or 32 bits of the same buffer, and what is left there survives a change of the bit depth.</summary>
    private void ConvertResidue(bool wide)
    {
        int[] old = (int[])_mb.Clone();
        Array.Clear(_mb);
        for (int i = 0; i < 384; i++)
        {
            if (wide) _mb[i] = (ushort)old[2 * i] | old[2 * i + 1] << 16;
            else (_mb[2 * i], _mb[2 * i + 1]) = ((short)old[i], old[i] >> 16);
        }
    }

    /// <summary>The coded block pattern of the last macroblock: error concealment uses it for the coefficients that are left.</summary>
    public int LastCbp => _cbp;

    public bool HasResidue => _mb.AsSpan().ContainsAnyExcept(0);

    /// <summary>True if there are coefficients left.</summary>
    public bool GetResidue(int[] mb)
    {
        if (!_mb.AsSpan().ContainsAnyExcept(0)) return false;
        _mb.CopyTo(mb, 0);
        return true;
    }

    /// <summary>References may still be decoded by other threads.</summary>
    public bool WaitForReferences;
    /// <summary>The current picture, if its finished rows are to be reported.</summary>
    public H264Picture? ReportTo;
    /// <summary>Address of the macroblock (pair) after the slice, in units of FirstMbAddr, or -1 if the slice is damaged.</summary>
    public int EndAddress { get; private set; }
    private bool _parallel;
    private int _erX, _erY, _erStatus;

    private void ReportRows()
    {
        // error concealment may still replace up to 50 macroblocks before the current one, but none of the previous slices
        int shift = PictureStructure != Pict.Frame ? 1 : 0, w = _mbWidth, pos = (MbY >> shift) * w;
        if (shift == 0) pos = Math.Max(pos - 50, ResyncMbX + ResyncMbY * w);
        // the deblocking filter of the next row changes three lines (of each field)
        ReportTo!.Report(PictureStructure, pos / w * 16 - (_frameMbaff ? 8 : 4));
    }

    /// <summary>Waits until all references are complete, as error concealment may use any part of them.</summary>
    public void AwaitReferences(H264Picture cur)
    {
        for (int list = 0; list < 2; list++)
            for (int i = 0; i < Math.Max(RefCount[list], 1); i++)
                if (RefList[list * 48 + i].Parent is { } p && p != cur)
                {
                    p.Progress[0].Await(RowProgress.Done);
                    if (p.FieldPicture) p.Progress[1].Await(RowProgress.Done);
                }
    }

    /// <summary>Waits for the lines [.., end) of a reference, in units of its lines.</summary>
    private void AwaitReference(in H264Ref r, int end, int height)
    {
        if (r.Parent is not { } p || p == _cur) return;
        // one line more for chroma vectors between fields of different parity
        p.AwaitLines(r.Reference, MbField, Math.Clamp(end + 5, 1, height));
    }

    /// <summary>Waits for the motion of the macroblock (pair) at the current position.</summary>
    private void AwaitColocated(H264Picture p)
    {
        if (p == _cur) return;
        int field = p.FieldPicture || PictureStructure != Pict.Frame ? 1 : 0;
        int row = field != 0 ? MbY >> 1 : _frameMbaff ? MbY | 1 : MbY;
        if (!p.FieldPicture) p.Progress[0].Await(Math.Min((row + 1) * 16 << field, 16 * _mbHeight));
        else
        {
            p.Progress[0].Await((row + 1) * 16);
            p.Progress[1].Await((row + 1) * 16);
        }
    }

    /// <summary>Decodes the slice while others are being decoded; edges to them are filtered by <see cref="FinishParallel"/>.</summary>
    public void DecodeUnfiltered(H264PicContext ctx, H264Slice result)
    {
        if (DeblockingFilter == 1) DeblockingFilter = 0;
        _parallel = true;
        WaitForReferences = false;
        try
        {
            DecodeSlice(ctx);
        }
        finally
        {
            _parallel = false;
        }
        (result.EndAddress, result._erX, result._erY, result._erStatus) = (EndAddress, _erX, _erY, _erStatus);
    }

    /// <summary>Does what depends on the slices before this one.</summary>
    public void FinishParallel(H264PicContext ctx)
    {
        CacheTables(ctx);
        Ref2Frm.AsSpan().CopyTo(ctx.Ref2Frm.AsSpan((SliceNum & 31) * 128));
        ctx.Er.AddSlice(ResyncMbX, ResyncMbY, _erX, _erY, _erStatus);
        if (DeblockingFilter != 1) return;
        int step = PictureStructure != Pict.Frame || _frameMbaff ? 2 : 1, endX = EndAddress % _mbWidth, endRow = EndAddress / _mbWidth;
        for (int row = FirstMbAddr / _mbWidth; row <= endRow; row++, MbY += step)
        {
            int stop = row < endRow ? _mbWidth : endX;
            if (stop > MbX) LoopFilterRow(MbX, stop);
            MbX = 0;
        }
    }

    private void CacheTables(H264PicContext h)
    {
        _ctx = h;
        var t = _cur.Tables!;
        (_mbType, _qscaleTab, _mv0, _mv1, _ref0, _ref1) = (t.MbType, t.Qscale, t.Mv[0], t.Mv[1], t.RefIndex[0], t.RefIndex[1]);
        (_sliceTab, _cbpTab, _nnzTab, _chromaModeTab, _directTab, _listCountTab, _mb2b, _mb2br) =
            (h.SliceTable, h.CbpTable, h.NonZeroCount, h.ChromaPredModeTable, h.DirectTable, h.ListCounts, h.Mb2bXy, h.Mb2brXy);
        (_mbStride, _bStride, _mbBias, _mbWidth, _mbHeight) = (h.MbStride, h.BStride, h.MbBias, h.MbWidth, h.MbHeight);
        _transform8x8 = _pps.Transform8x8Mode;
        _constrainedIntra = _pps.ConstrainedIntraPred;
        _chromaIdc = _sps.ChromaFormatIdc;
        _wholeMotion = h.WholeMotion;
        SetupPicture();
    }

    /// <summary>Points the slice at the current picture, as its last slice header may have been invalid.</summary>
    public void PrepareConcealment(H264PicContext ctx)
    {
        CacheTables(ctx);
        _frameMbaff = MbField = _copyRuns = _markMotion = false;
        _nnzCache.AsSpan().Clear();
    }

    /// <summary>h264_er_decode_mb: predicts a whole macroblock with one vector.</summary>
    public void ConcealMb(int refIdx, int mv, int mbX, int mbY)
    {
        (MbX, MbY, MbXy) = (mbX, mbY, mbX + mbY * _mbStride + _mbBias);
        if (refIdx >= RefCount[0] || RefList[refIdx].Buf0 is null) refIdx = 0;
        if ((RefList[refIdx].Reference & 3) != 3) return;
        _ref0.AsSpan(4 * MbXy, 4).Fill((sbyte)refIdx);
        Fill4x4(_refCache, S0, refIdx);
        Fill4x4(_mvCache, S0, mv);
        HlDecodeMb();
    }

    private void PredictFieldDecodingFlag()
    {
        int xy = MbX + MbY * _mbStride + _mbBias;
        int type = _sliceTab[xy - 1] == SliceNum ? _mbType[xy - 1] : _sliceTab[xy - _mbStride] == SliceNum ? _mbType[xy - _mbStride] : 0;
        MbField = (type & Mb.Interlaced) != 0;
    }

    /// <summary>decode_slice. Decoding errors end the slice, leaving the rest to error concealment; false then.</summary>
    public bool DecodeSlice(H264PicContext ctx)
    {
        CacheTables(ctx);
        EndAddress = -1;
        Ref2Frm.AsSpan().CopyTo(ctx.Ref2Frm.AsSpan((SliceNum & 31) * 128));
        _mbSkipRun = -1;
        StartCopyRuns();
        bool complete;
        if (_pps.Cabac)
        {
            if (!InitCabacReader()) return false;
            InitCabacStates();
            complete = _frameMbaff ? RunCabac<CabacMbaff>() : RunCabac<CabacFrame>();
        }
        else
        {
            Gb.RunOn();
            if (DpbAvailable) GbDpb.RunOn();
            if (DpcAvailable) GbDpc.RunOn();
            complete = _frameMbaff ? RunCavlc<CavlcMbaff>() : RunCavlc<CavlcFrame>();
        }
        if (_runCount != 0) EndRun();
        return complete;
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

    private void ErAdd(int endX, int endY, int status)
    {
        if (status == H264ErrorResilience.MbEnd && Gb.Left >= 0)
            EndAddress = MbX + (_frameMbaff || PictureStructure != Pict.Frame ? MbY >> 1 : MbY) * _mbWidth;
        if (_parallel) (_erX, _erY, _erStatus) = (endX, endY, status);
        else _ctx.Er.AddSlice(ResyncMbX, ResyncMbY, endX, endY, status);
    }

    /// <summary>End of a macroblock row: filters it and moves on to the next one.</summary>
    private void FinishRow(ref int lfStart)
    {
        if (_runCount != 0) EndRun();
        LoopFilterRow(lfStart, MbX);
        MbX = lfStart = 0;
        ++MbY;
        if (_frameMbaff || PictureStructure != Pict.Frame)
        {
            ++MbY;
            if (_frameMbaff && MbY < _mbHeight) PredictFieldDecodingFlag();
        }
        if (ReportTo is not null) ReportRows();
    }

    /// <summary>
    /// The current macroblock (or macroblock <paramref name="second"/> of the pair) is damaged and will not be reconstructed. Later slices
    /// may filter their edges to it, so it must not keep what was in the recycled buffers.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ClearFailedMb(int second)
    {
        for (int i = second; i < (_frameMbaff ? 2 : 1); i++) UnmarkMotion(MbXy = MbX + (MbY + i) * _mbStride + _mbBias);
        if (!_ctx.Threaded) return;
        var f = _cur.F;
        var d = SharpFF.Util.PixelFormats.Get(f.PixelFormat);
        bool field = PictureStructure != Pict.Frame, pair = _frameMbaff;
        for (int i = second; i < (pair ? 2 : 1); i++)
        {
            int xy = MbX + (MbY + i) * _mbStride + _mbBias;
            _ctx.NonZeroCount.AsSpan(xy * 48, 48).Clear();
            _ctx.CbpTable[xy] = 0;
        }
        for (int p = 0; p < f.PlaneCount; p++)
        {
            var plane = f.Planes[p];
            int lines = 16 >> (p > 0 ? d.Log2ChromaH : 0), bytes = d.LineSize(p, 16), o = plane.Offset + MbX * bytes, step = plane.Stride, count = lines;
            if (field)
            {
                o += ((MbY >> 1) * lines * 2 + (MbY & 1)) * step;
                step *= 2;
            }
            else
            {
                o += MbY * lines * step;
                if (pair && second == 0) count = 2 * lines;
                else if (pair && MbField) (o, step) = (o + step, 2 * step);
                else if (pair) o += lines * step;
            }
            for (; count > 0; count--, o += step) plane.Buffer!.Array.AsSpan(o, bytes).Clear();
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
            else ClearFailedMb(0);
            if (ok && C.Mbaff)
            {
                MbY++;
                ok = DecodeMbCabac<C>();
                if (ok) HlDecodeMb();
                MbY--;
                if (!ok) ClearFailedMb(1);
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
            else ClearFailedMb(0);
            if (ok && C.Mbaff)
            {
                MbY++;
                ok = DecodeMbCavlc<C>();
                if (ok) HlDecodeMb();
                MbY--;
                if (!ok) ClearFailedMb(1);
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
        // One store per row: the write-back loads whole rows, which cannot be forwarded from four separate stores.
        var x = Vector128.Create(v);
        var d = a.AsSpan(i, 28);
        x.CopyTo(d);
        x.CopyTo(d[8..]);
        x.CopyTo(d[16..]);
        x.CopyTo(d[24..]);
    }

    /// <summary>The reference index of a whole macroblock.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Fill4x4(sbyte[] a, int i, int v)
    {
        sbyte x = (sbyte)v;
        var d = a.AsSpan(i, 28);
        d[0] = d[1] = d[2] = d[3] = x;
        d[8] = d[9] = d[10] = d[11] = x;
        d[16] = d[17] = d[18] = d[19] = x;
        d[24] = d[25] = d[26] = d[27] = x;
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
    private static int MidPredMv(int a, int b, int c)
    {
        // both components at once; the comparisons are unpredictable as branches
        Vector128<short> x = Vector128.CreateScalar(a).AsInt16(), y = Vector128.CreateScalar(b).AsInt16(), z = Vector128.CreateScalar(c).AsInt16();
        return Vector128.Max(Vector128.Min(x, y), Vector128.Min(Vector128.Max(x, y), z)).AsInt32().ToScalar();
    }
}
