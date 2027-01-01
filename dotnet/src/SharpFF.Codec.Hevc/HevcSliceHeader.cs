// Port of the slice header parsing in libavcodec/hevc/hevcdec.c (LGPL-2.1-or-later).
using SharpFF.Codec.H264;

namespace SharpFF.Codec.Hevc;

internal sealed class LongTermRps
{
    public readonly int[] Poc = new int[32];
    public readonly bool[] MsbPresent = new bool[32], Used = new bool[32];
    public int Count;
}

/// <summary>SliceHeader. Lists are flattened: entry i of list l is at l * 16 + i.</summary>
internal sealed class HevcSliceHeader
{
    public int PpsId, SegmentAddr, SliceAddr, Type, PocLsb, Poc;
    public bool InterLayerPred;
    public bool FirstSliceInPic, Dependent, PicOutput, NoOutputOfPriorPics, TemporalMvp;
    public ShortTermRps? ShortRps;
    private readonly ShortTermRps _sliceRps = new();
    private static readonly ShortTermRps s_emptyRps = new();
    public readonly LongTermRps LongRps = new();
    public bool SaoLuma, SaoChroma;
    public readonly int[] NbRefs = new int[2];
    public readonly bool[] RplModification = new bool[2];
    public readonly byte[] ListEntry = new byte[32];
    public bool MvdL1Zero, CabacInit, CuChromaQpOffsetEnabled, DisableDeblocking, LoopFilterAcrossSlices;
    public int CollocatedList, CollocatedRefIdx, MaxNumMergeCand;
    public int CbQpOffset, CrQpOffset, BetaOffset, TcOffset, SliceQp;
    public int LumaLog2Denom, ChromaLog2Denom;
    public readonly int[] LumaWeight = new int[32], LumaOffset = new int[32], ChromaWeight = new int[64], ChromaOffset = new int[64];
    public int NumEntryPoints;
    public int[] EntryPointOffset = [];
    /// <summary>Offset of the slice data in the RBSP buffer.</summary>
    public int DataOffset;

    private int PredWeightTable(HevcSps sps, ref H264Bits gb)
    {
        uint denom = gb.UeLong();
        if (denom > 7) return Err.InvalidData;
        LumaLog2Denom = (int)denom;
        bool chroma = sps.ChromaFormatIdc != 0;
        if (chroma)
        {
            long c = denom + (long)gb.Se();
            if (c is < 0 or > 7) return Err.InvalidData;
            ChromaLog2Denom = (int)c;
        }
        for (int list = 0; list < (Type == SliceType.B ? 2 : 1); list++)
        {
            int n = NbRefs[list];
            int lumaFlags = (int)gb.GetLong(n), chromaFlags = chroma ? (int)gb.GetLong(n) : 0;
            for (int i = 0; i < n; i++)
            {
                int bit = 1 << (n - 1 - i), k = list * 16 + i;
                LumaWeight[k] = 1 << LumaLog2Denom;
                LumaOffset[k] = 0;
                if ((lumaFlags & bit) != 0)
                {
                    int d = gb.Se();
                    if ((sbyte)d != d) return Err.InvalidData;
                    LumaWeight[k] += d;
                    LumaOffset[k] = (short)gb.Se();
                }
                for (int j = 0; j < 2; j++)
                {
                    ref int w = ref ChromaWeight[k * 2 + j];
                    ref int o = ref ChromaOffset[k * 2 + j];
                    w = 1 << ChromaLog2Denom;
                    o = 0;
                    if ((chromaFlags & bit) == 0) continue;
                    int dw = gb.Se(), d = gb.Se();
                    if ((sbyte)dw != dw || d < -(1 << 17) || d > 1 << 17) return Err.InvalidData;
                    w += dw;
                    o = Math.Clamp(d - ((128 * w) >> ChromaLog2Denom) + 128, -128, 127);
                }
            }
        }
        return 0;
    }

    private bool DecodeLongTermRps(HevcSps sps, ref H264Bits gb)
    {
        var rps = LongRps;
        rps.Count = 0;
        if (!sps.LongTermRefPicsPresent) return true;
        uint nbSps = sps.NumLongTermRefPics > 0 ? gb.UeLong() : 0, nbSh = gb.UeLong();
        if (nbSps > (uint)sps.NumLongTermRefPics || nbSh + (ulong)nbSps > 32) return false;
        rps.Count = (int)(nbSh + nbSps);
        int max = 1 << sps.Log2MaxPocLsb;
        long prevDelta = 0;
        for (int i = 0; i < rps.Count; i++)
        {
            if (i < nbSps)
            {
                int idx = sps.NumLongTermRefPics > 1 ? gb.Get(HevcParamSets.CeilLog2(sps.NumLongTermRefPics)) : 0;
                rps.Poc[i] = sps.LtRefPicPocLsb[idx];
                rps.Used[i] = (sps.UsedByCurrPicLt >> idx & 1) != 0;
            }
            else
            {
                rps.Poc[i] = gb.Get(sps.Log2MaxPocLsb);
                rps.Used[i] = gb.Get1() != 0;
            }
            rps.MsbPresent[i] = gb.Get1() != 0;
            if (!rps.MsbPresent[i]) continue;
            long delta = gb.UeLong();
            if (i != 0 && i != nbSps) delta += prevDelta;
            long poc = rps.Poc[i] + (long)Poc - delta * max - PocLsb;
            if (poc != (int)poc) return false;
            rps.Poc[i] = (int)poc;
            prevDelta = (int)delta;
        }
        return true;
    }

    /// <summary>ff_hevc_frame_nb_refs.</summary>
    private int FrameRefCount(HevcPps pps)
    {
        int n = (pps.CurrPicRef ? 1 : 0) + (InterLayerPred ? 1 : 0);
        if (ShortRps is { } r)
            for (int i = 0; i < r.NumDelta; i++) n += (int)(r.Used >> i & 1);
        for (int i = 0; i < LongRps.Count; i++)
            if (LongRps.Used[i]) n++;
        return n;
    }

    /// <summary>hls_slice_header. Returns 0 or an <see cref="Err"/> code.</summary>
    public int Parse(ref H264Bits gb, HevcParamSets ps, HevcPps? curPps, int nalType, int nuhLayerId, bool lastEos, bool sliceInitialized, int pocTid0)
    {
        bool idr = NalUnit.IsIdr(nalType);
        FirstSliceInPic = gb.Get1() != 0;
        NoOutputOfPriorPics = NalUnit.IsIrap(nalType) && gb.Get1() != 0;
        uint id = gb.UeLong();
        if (id >= HevcParamSets.MaxPps || ps.Pps[id] is not { } pps) return Err.InvalidData;
        if (!FirstSliceInPic && pps != curPps) return Err.InvalidData;
        PpsId = (int)id;
        var sps = pps.Sps;
        if (sps.Vps!.LayerIndex(nuhLayerId) < 0) return Err.InvalidData;
        if (nalType == NalUnit.Cra && lastEos) NoOutputOfPriorPics = true;

        Dependent = false;
        if (!FirstSliceInPic)
        {
            if (pps.DependentSliceSegments) Dependent = gb.Get1() != 0;
            if (Dependent && !sliceInitialized) return Err.InvalidData;
            SegmentAddr = (int)gb.GetLong(HevcParamSets.CeilLog2(sps.CtbCount));
            if ((uint)SegmentAddr >= (uint)sps.CtbCount) return Err.InvalidData;
            if (!Dependent) SliceAddr = SegmentAddr;
        }
        else SegmentAddr = SliceAddr = 0;

        if (!Dependent)
        {
            int ret = ParseIndependent(ref gb, pps, sps, nalType, nuhLayerId, idr, pocTid0, ps.Explode);
            if (ret < 0) return ret;
        }

        NumEntryPoints = 0;
        if (pps.TilesEnabled || pps.EntropyCodingSync)
        {
            uint n = gb.UeLong();
            if (n > (uint)Math.Max(gb.Left, 0) || n > ushort.MaxValue) return Err.InvalidData;
            if (n > 0)
            {
                uint len = gb.UeLong();
                if (len > 31) return Err.InvalidData;
                if (EntryPointOffset.Length < n) EntryPointOffset = new int[n];
                for (int i = 0; i < n; i++) EntryPointOffset[i] = (int)gb.GetLong((int)len + 1) + 1;
            }
            NumEntryPoints = (int)n;
        }
        if (pps.SliceHeaderExtensionPresent)
        {
            uint length = gb.UeLong();
            if (length * 8L > gb.Left) return Err.InvalidData;
            gb.Skip((int)length * 8);
        }
        if (gb.Get1() == 0 && gb.Left >= 0) return Err.InvalidData;
        gb.Pos = (gb.Pos + 7) & ~7;
        DataOffset = gb.Pos >> 3;
        if (gb.Left < 0) return Err.InvalidData;
        SliceQp = (sbyte)(26 + pps.PicInitQpMinus26 + _sliceQpDelta);
        if (SliceQp > 51 || SliceQp < -sps.QpBdOffset) return Err.InvalidData;
        if (Dependent && (SegmentAddr == 0 || pps.CtbAddrRsToTs[SegmentAddr] == 0)) return Err.InvalidData;
        return 0;
    }

    private int _sliceQpDelta;

    /// <summary>Copies what is needed to decode the slice data.</summary>
    public void CopyFrom(HevcSliceHeader s)
    {
        (PpsId, SegmentAddr, SliceAddr, Type, PocLsb, Poc) = (s.PpsId, s.SegmentAddr, s.SliceAddr, s.Type, s.PocLsb, s.Poc);
        (FirstSliceInPic, Dependent, TemporalMvp, SaoLuma, SaoChroma) = (s.FirstSliceInPic, s.Dependent, s.TemporalMvp, s.SaoLuma, s.SaoChroma);
        (NbRefs[0], NbRefs[1], MvdL1Zero, CabacInit) = (s.NbRefs[0], s.NbRefs[1], s.MvdL1Zero, s.CabacInit);
        (CuChromaQpOffsetEnabled, DisableDeblocking, LoopFilterAcrossSlices) = (s.CuChromaQpOffsetEnabled, s.DisableDeblocking, s.LoopFilterAcrossSlices);
        (CollocatedList, CollocatedRefIdx, MaxNumMergeCand) = (s.CollocatedList, s.CollocatedRefIdx, s.MaxNumMergeCand);
        (CbQpOffset, CrQpOffset, BetaOffset, TcOffset, SliceQp) = (s.CbQpOffset, s.CrQpOffset, s.BetaOffset, s.TcOffset, s.SliceQp);
        (LumaLog2Denom, ChromaLog2Denom, NumEntryPoints, DataOffset) = (s.LumaLog2Denom, s.ChromaLog2Denom, s.NumEntryPoints, s.DataOffset);
        s.LumaWeight.CopyTo(LumaWeight, 0);
        s.LumaOffset.CopyTo(LumaOffset, 0);
        s.ChromaWeight.CopyTo(ChromaWeight, 0);
        s.ChromaOffset.CopyTo(ChromaOffset, 0);
    }

    private int ParseIndependent(ref H264Bits gb, HevcPps pps, HevcSps sps, int nalType, int nuhLayerId, bool idr, int pocTid0, bool explode)
    {
        int ret;
        gb.Skip(pps.NumExtraSliceHeaderBits);
        uint type = gb.UeLong();
        Type = (int)Math.Min(type, 3);
        if (type > 2) return Err.InvalidData;
        if (NalUnit.IsIrap(nalType) && Type != SliceType.I && !pps.CurrPicRef && nuhLayerId == 0) return Err.InvalidData;
        PicOutput = !pps.OutputFlagPresent || gb.Get1() != 0;
        if (sps.SeparateColourPlane) gb.Skip(2);

        var vps = sps.Vps!;
        if (!idr || (nuhLayerId > 0 && (vps.PocLsbNotPresent & 1 << vps.LayerIndex(nuhLayerId)) == 0))
        {
            PocLsb = gb.Get(sps.Log2MaxPocLsb);
            int poc = HevcParamSets.ComputePoc(sps.Log2MaxPocLsb, pocTid0, PocLsb, nalType);
            if (FirstSliceInPic) Poc = poc; // a change between slices is ignored
            else if (poc != Poc && explode) return Err.InvalidData;
        }
        if (!idr)
        {
            if (gb.Get1() == 0)
            {
                ret = HevcParamSets.DecodeShortTermRps(ref gb, _sliceRps, sps, -1);
                if (ret < 0) return ret;
                ShortRps = _sliceRps;
            }
            else
            {
                if (sps.StRps.Length == 0) return Err.InvalidData;
                int bits = HevcParamSets.CeilLog2(sps.StRps.Length);
                int idx = bits > 0 ? gb.Get(bits) : 0;
                ShortRps = idx < sps.StRps.Length ? sps.StRps[idx] : s_emptyRps; // C has an array of 64, the rest of it zero
            }
            if (!DecodeLongTermRps(sps, ref gb) && explode) return Err.InvalidData; // otherwise only a warning
            TemporalMvp = sps.TemporalMvpEnabled && gb.Get1() != 0;
        }
        else
        {
            Poc = PocLsb = 0;
            ShortRps = null;
            LongRps.Count = 0;
            TemporalMvp = false;
        }

        InterLayerPred = nuhLayerId > 0 && vps.LayerIndex(nuhLayerId) == 1 && vps.NumDirectRefLayers1 != 0 && (vps.DefaultRefLayersActive || gb.Get1() != 0);

        SaoLuma = SaoChroma = false;
        if (sps.SaoEnabled)
        {
            SaoLuma = gb.Get1() != 0;
            if (sps.ChromaFormatIdc != 0) SaoChroma = gb.Get1() != 0;
        }
        NbRefs[0] = NbRefs[1] = 0;
        if (Type != SliceType.I && (ret = ParseInter(ref gb, pps, sps)) < 0) return ret;

        _sliceQpDelta = gb.Se();
        CbQpOffset = CrQpOffset = 0;
        if (pps.SliceChromaQpOffsetsPresent)
        {
            CbQpOffset = gb.Se();
            CrQpOffset = gb.Se();
            if (CbQpOffset is < -12 or > 12 || CrQpOffset is < -12 or > 12) return Err.InvalidData;
        }
        if (pps.SliceActQpOffsetsPresent)
            for (int i = 0; i < 3; i++) gb.Se();
        CuChromaQpOffsetEnabled = pps.ChromaQpOffsetListEnabled && gb.Get1() != 0;
        if (!pps.DeblockingControlPresent)
        {
            DisableDeblocking = false;
            BetaOffset = TcOffset = 0;
        }
        else if (pps.DeblockingOverrideEnabled && gb.Get1() != 0)
        {
            DisableDeblocking = gb.Get1() != 0;
            if (!DisableDeblocking)
            {
                int beta = gb.Se(), tc = gb.Se();
                if (beta is < -6 or > 6 || tc is < -6 or > 6) return Err.InvalidData;
                (BetaOffset, TcOffset) = (beta * 2, tc * 2);
            }
        }
        else (DisableDeblocking, BetaOffset, TcOffset) = (pps.DisableDbf, pps.BetaOffset, pps.TcOffset);
        LoopFilterAcrossSlices = pps.LoopFilterAcrossSlices;
        if (LoopFilterAcrossSlices && (SaoLuma || SaoChroma || !DisableDeblocking)) LoopFilterAcrossSlices = gb.Get1() != 0;
        return 0;
    }

    private int ParseInter(ref H264Bits gb, HevcPps pps, HevcSps sps)
    {
        bool b = Type == SliceType.B;
        NbRefs[0] = pps.NumRefIdxL0Default;
        if (b) NbRefs[1] = pps.NumRefIdxL1Default;
        if (gb.Get1() != 0)
        {
            NbRefs[0] = gb.Ue31() + 1;
            if (b) NbRefs[1] = gb.Ue31() + 1;
        }
        // Ue31 yields a negative number for invalid codes
        if ((uint)NbRefs[0] >= 16 || (uint)NbRefs[1] >= 16) return Err.InvalidData;
        RplModification[0] = RplModification[1] = false;
        int refs = FrameRefCount(pps);
        if (refs == 0) return Err.InvalidData;
        if (pps.ListsModificationPresent && refs > 1)
            for (int list = 0; list < (b ? 2 : 1); list++)
            {
                RplModification[list] = gb.Get1() != 0;
                if (!RplModification[list]) continue;
                for (int i = 0; i < NbRefs[list]; i++) ListEntry[list * 16 + i] = (byte)gb.Get(HevcParamSets.CeilLog2(refs));
            }
        if (b) MvdL1Zero = gb.Get1() != 0;
        CabacInit = pps.CabacInitPresent && gb.Get1() != 0;
        CollocatedRefIdx = 0;
        if (TemporalMvp)
        {
            CollocatedList = b && gb.Get1() == 0 ? 1 : 0;
            if (NbRefs[CollocatedList] > 1)
            {
                uint idx = gb.UeLong();
                CollocatedRefIdx = (int)Math.Min(idx, 16);
                if (idx >= NbRefs[CollocatedList]) return Err.InvalidData;
            }
        }
        if (b ? pps.WeightedBipred : pps.WeightedPred)
        {
            int ret = PredWeightTable(sps, ref gb);
            if (ret < 0) return ret;
        }
        uint cand = gb.UeLong();
        MaxNumMergeCand = cand > 4 ? 0 : 5 - (int)cand;
        return cand > 4 ? Err.InvalidData : 0;
    }
}
