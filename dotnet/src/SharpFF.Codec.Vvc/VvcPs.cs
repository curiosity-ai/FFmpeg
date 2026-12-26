// Port of libavcodec/vvc/ps.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vvc;

internal static partial class Vvc
{
    internal static int SpsBitDepth(VvcSps sps, int logCtx)
    {
        H266RawSPS r = sps.R;

        sps.BitDepth = (byte)(r.SpsBitdepthMinus8 + 8);
        sps.QpBdOffset = (byte)(6 * (sps.BitDepth - 8));
        sps.Log2TransformRange = (byte)(r.SpsExtendedPrecisionFlag != 0 ? Max(15, Min(20, sps.BitDepth + 6)) : 15);
        return SpsMapPixelFormat(sps);
    }

    internal static int SpsChromaQpTable(VvcSps sps)
    {
        Span<sbyte> qpIn = stackalloc sbyte[112];
        Span<sbyte> qpOut = stackalloc sbyte[112];
        Span<uint> deltaQpIn = stackalloc uint[111];
        H266RawSPS r = sps.R;
        int numQpTables = r.SpsSameQpTableForChromaFlag != 0 ? 1 : r.SpsJointCbcrEnabledFlag != 0 ? 3 : 2;

        for (int i = 0; i < numQpTables; i++)
        {
            int numPointsInQpTable = 0;
            int off = sps.QpBdOffset;

            numPointsInQpTable = r.SpsNumPointsInQpTableMinus1[i] + 1;

            qpOut[0] = qpIn[0] = (sbyte)(r.SpsQpTableStartMinus26[i] + 26);
            for (int j = 0; j < numPointsInQpTable; j++)
            {
                byte deltaQpOut = (byte)(r.SpsDeltaQpInValMinus1[i * 111 + j] ^ r.SpsDeltaQpDiffVal[i * 111 + j]);
                deltaQpIn[j] = (uint)(r.SpsDeltaQpInValMinus1[i * 111 + j] + 1);
                // Note: we cannot check qp_{in,out}[j+1] here as qp_*[j] + delta_qp_*
                // may not fit in an 8-bit signed integer.
                if ((uint)qpIn[j] + deltaQpIn[j] > 63u || qpOut[j] + deltaQpOut > 63)
                    return ErrInval;
                qpIn[j + 1] = (sbyte)((uint)qpIn[j] + deltaQpIn[j]);
                qpOut[j + 1] = (sbyte)(qpOut[j] + deltaQpOut);
            }
            sps.ChromaQpTable[i * 112 + qpIn[0] + off] = qpOut[0];
            for (int k = qpIn[0] - 1 + off; k >= 0; k--)
                sps.ChromaQpTable[i * 112 + k] = (sbyte)Clip(sps.ChromaQpTable[i * 112 + k + 1] - 1, -off, 63);

            for (int j = 0; j < numPointsInQpTable; j++)
            {
                int sh = (int)(deltaQpIn[j] >> 1);
                for (int k = qpIn[j] + 1 + off, m = 1; k <= qpIn[j + 1] + off; k++, m++)
                    sps.ChromaQpTable[i * 112 + k] = (sbyte)((uint)sps.ChromaQpTable[i * 112 + qpIn[j] + off] + (uint)((qpOut[j + 1] - qpOut[j]) * m + sh) / deltaQpIn[j]);
            }
            for (int k = qpIn[numPointsInQpTable] + 1 + off; k <= 63 + off; k++)
                sps.ChromaQpTable[i * 112 + k] = (sbyte)Clip(sps.ChromaQpTable[i * 112 + k - 1] + 1, -sps.QpBdOffset, 63);
        }
        if (r.SpsSameQpTableForChromaFlag != 0)
        {
            sps.ChromaQpTable.H(112).CopyFrom(sps.ChromaQpTable.H(), 112);
            sps.ChromaQpTable.H(224).CopyFrom(sps.ChromaQpTable.H(), 112);
        }

        return 0;
    }

    internal static void SpsPoc(VvcSps sps)
    {
        sps.MaxPicOrderCntLsb = (uint)(1 << sps.R.SpsLog2MaxPicOrderCntLsbMinus4 + 4);
    }

    internal static void SpsInter(VvcSps sps)
    {
        H266RawSPS r = sps.R;

        sps.MaxNumMergeCand = (byte)(6 - r.SpsSixMinusMaxNumMergeCand);
        sps.MaxNumIbcMergeCand = (byte)(6 - r.SpsSixMinusMaxNumIbcMergeCand);

        if (sps.R.SpsGpmEnabledFlag != 0)
        {
            sps.MaxNumGpmMergeCand = 2;
            if (sps.MaxNumMergeCand >= 3)
                sps.MaxNumGpmMergeCand = (byte)(sps.MaxNumMergeCand - r.SpsMaxNumMergeCandMinusMaxNumGpmCand);
        }

        sps.Log2ParallelMergeLevel = (byte)(r.SpsLog2ParallelMergeLevelMinus2 + 2);
    }

    internal static void SpsPartitionConstraints(VvcSps sps)
    {
        H266RawSPS r = sps.R;

        sps.CtbLog2SizeY = (byte)(r.SpsLog2CtuSizeMinus5 + 5);
        sps.CtbSizeY = (ushort)(1 << sps.CtbLog2SizeY);
        sps.MinCbLog2SizeY = (byte)(r.SpsLog2MinLumaCodingBlockSizeMinus2 + 2);
        sps.MinCbSizeY = (byte)(1 << sps.MinCbLog2SizeY);
        sps.MaxTbSizeY = (byte)(1 << (r.SpsMaxLumaTransformSize64Flag != 0 ? 6 : 5));
        sps.MaxTsSize = (byte)(1 << r.SpsLog2TransformSkipMaxSizeMinus2 + 2);
    }

    internal static void SpsLadf(VvcSps sps)
    {
        H266RawSPS r = sps.R;

        if (r.SpsLadfEnabledFlag != 0)
        {
            sps.NumLadfIntervals = (byte)(r.SpsNumLadfIntervalsMinus2 + 2);
            sps.LadfIntervalLowerBound[0] = 0u;
            for (int i = 0; i < sps.NumLadfIntervals - 1; i++)
                sps.LadfIntervalLowerBound[i + 1] = sps.LadfIntervalLowerBound[i] + (uint)r.SpsLadfDeltaThresholdMinus1[i] + 1u;
        }
    }

    internal static int SpsDerive(VvcSps sps)
    {
        int ret = 0;
        H266RawSPS r = sps.R;

        ret = SpsBitDepth(sps, 0);
        if (ret < 0)
            return ret;
        SpsPoc(sps);
        SpsInter(sps);
        SpsPartitionConstraints(sps);
        SpsLadf(sps);
        if (r.SpsChromaFormatIdc != 0)
        {
            ret = SpsChromaQpTable(sps);
            if (ret < 0)
                return ret;
        }

        return 0;
    }

    internal static VvcSps SpsAlloc(H266RawSPS rsps)
    {
        int ret = 0;
        VvcSps sps = new VvcSps();

        if (sps == null)
            return null!;

        sps.R = rsps;

        ret = SpsDerive(sps);
        if (ret < 0)
            goto fail;

        return sps;

    fail:
        sps = null!;
        return null!;
    }

    internal static int DecodeSps(VvcParamSets ps, VvcCtx s, H266RawSPS rsps, int isClvss)
    {
        int spsId = rsps.SpsSeqParameterSetId;
        VvcSps oldSps = ps.SpsList[spsId];
        VvcSps sps = null!;

        if (isClvss != 0)
        {
            ps.SpsIdUsed = 0;
            s.SeqDecode = (ushort)(s.SeqDecode + 1 & 255);
        }

        if (oldSps != null)
        {
            if (oldSps.R == rsps || SameSps(oldSps.R, rsps) != 0)
            {
                ps.SpsIdUsed |= (ushort)(1 << spsId);
                return 0;
            }
            else if ((ps.SpsIdUsed & 1 << spsId) != 0)
                return ErrInvalidData;
        }

        sps = SpsAlloc(rsps);
        if (sps == null)
            return ErrNoMem;

        ps.SpsList[spsId] = null!;
        ps.SpsList[spsId] = sps;
        ps.SpsIdUsed |= (ushort)(1 << spsId);

        return 0;
    }

    internal static void PpsChromaQpOffset(VvcPps pps)
    {
        pps.ChromaQpOffset[0] = pps.R.PpsCbQpOffset;
        pps.ChromaQpOffset[1] = pps.R.PpsCrQpOffset;
        pps.ChromaQpOffset[2] = pps.R.PpsJointCbcrQpOffsetValue;
        for (int i = 0; i < 6; i++)
        {
            pps.ChromaQpOffsetList[i * 3] = pps.R.PpsCbQpOffsetList[i];
            pps.ChromaQpOffsetList[i * 3 + 1] = pps.R.PpsCrQpOffsetList[i];
            pps.ChromaQpOffsetList[i * 3 + 2] = pps.R.PpsJointCbcrQpOffsetList[i];
        }
    }

    internal static void PpsWidthHeight(VvcPps pps, VvcSps sps)
    {
        H266RawPPS r = pps.R;

        pps.Width = r.PpsPicWidthInLumaSamples;
        pps.Height = r.PpsPicHeightInLumaSamples;

        pps.CtbWidth = (ushort)CeilRShift(pps.Width, sps.CtbLog2SizeY);
        pps.CtbHeight = (ushort)CeilRShift(pps.Height, sps.CtbLog2SizeY);
        pps.CtbCount = (uint)(pps.CtbWidth * pps.CtbHeight);

        pps.MinCbWidth = (ushort)(pps.Width >> sps.MinCbLog2SizeY);
        pps.MinCbHeight = (ushort)(pps.Height >> sps.MinCbLog2SizeY);

        pps.MinPuWidth = (ushort)(pps.Width >> MIN_PU_LOG2);
        pps.MinPuHeight = (ushort)(pps.Height >> MIN_PU_LOG2);
        pps.MinTuWidth = (ushort)(pps.Width >> MIN_TU_LOG2);
        pps.MinTuHeight = (ushort)(pps.Height >> MIN_TU_LOG2);

        pps.Width32 = (ushort)CeilRShift(pps.Width, 5);
        pps.Height32 = (ushort)CeilRShift(pps.Height, 5);
        pps.Width64 = (ushort)CeilRShift(pps.Width, 6);
        pps.Height64 = (ushort)CeilRShift(pps.Height, 6);
    }

    internal static int PpsBd(VvcPps pps)
    {
        H266RawPPS r = pps.R;

        pps.ColBd = NewUshort(r.NumTileColumns + 1);
        pps.RowBd = NewUshort(r.NumTileRows + 1);
        pps.CtbToColBd = NewUshort(pps.CtbWidth + 1);
        pps.CtbToRowBd = NewUshort(pps.CtbHeight + 1);
        if (pps.ColBd.IsNull || pps.RowBd.IsNull || pps.CtbToColBd.IsNull || pps.CtbToRowBd.IsNull)
            return ErrNoMem;

        for (int i = 0, j = 0; i < r.NumTileColumns; i++)
        {
            pps.ColBd[i] = (ushort)j;
            j += r.ColWidthVal[i];
            for (int k = pps.ColBd[i]; k < j; k++)
                pps.CtbToColBd[k] = pps.ColBd[i];
        }
        pps.ColBd[r.NumTileColumns] = pps.CtbToColBd[pps.CtbWidth] = pps.CtbWidth;

        for (int i = 0, j = 0; i < r.NumTileRows; i++)
        {
            pps.RowBd[i] = (ushort)j;
            j += r.RowHeightVal[i];
            for (int k = pps.RowBd[i]; k < j; k++)
                pps.CtbToRowBd[k] = pps.RowBd[i];
        }
        pps.RowBd[r.NumTileRows] = pps.CtbToRowBd[pps.CtbHeight] = pps.CtbHeight;

        return 0;
    }

    internal static int NextTileIdx(int tileIdx, int i, H266RawPPS r)
    {
        if (r.PpsTileIdxDeltaPresentFlag != 0)
            tileIdx += r.PpsTileIdxDeltaVal[i];
        else
        {
            tileIdx += r.PpsSliceWidthInTilesMinus1[i] + 1;
            if (tileIdx % r.NumTileColumns == 0)
                tileIdx += r.PpsSliceHeightInTilesMinus1[i] * r.NumTileColumns;
        }
        return tileIdx;
    }

    internal static void TileXy(Ptr<int> tileX, Ptr<int> tileY, int tileIdx, VvcPps pps)
    {
        tileX[0] = tileIdx % pps.R.NumTileColumns;
        tileY[0] = tileIdx / pps.R.NumTileColumns;
    }

    internal static void CtuXy(Ptr<int> rx, Ptr<int> ry, int tileX, int tileY, VvcPps pps)
    {
        rx[0] = pps.ColBd[tileX];
        ry[0] = pps.RowBd[tileY];
    }

    internal static int CtuRs(int rx, int ry, VvcPps pps)
    {
        return pps.CtbWidth * ry + rx;
    }

    internal static int PpsAddCtus(VvcPps pps, Ptr<int> off, int rx, int ry, int w, int h)
    {
        int start = off[0];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if ((uint)off[0] >= pps.CtbCount)
                    return ErrInvalidData;
                pps.CtbAddrInSlice[off[0]] = (uint)CtuRs(rx + x, ry + y, pps);
                off[0]++;
            }
        }
        return off[0] - start;
    }

    internal static int PpsSingleSlicePicture(VvcPps pps, Ptr<int> off)
    {
        pps.NumCtusInSlice[0] = 0u;
        for (int j = 0; j < pps.R.NumTileRows; j++)
        {
            for (int i = 0; i < pps.R.NumTileColumns; i++)
            {
                int ret = PpsAddCtus(pps, off, pps.ColBd[i], pps.RowBd[j], pps.R.ColWidthVal[i], pps.R.RowHeightVal[j]);
                if (ret < 0)
                    return ret;
                pps.NumCtusInSlice[0] += (uint)ret;
            }
        }

        return 0;
    }

    internal static int TileAtOrAfter(HPtr<ushort> bd, int numTiles, int ctbPos)
    {
        int tile = 0;

        while (tile < numTiles && bd[tile] < ctbPos)
            tile++;

        return tile;
    }

    internal static void SubpicTiles(Ptr<int> tileX, Ptr<int> tileY, Ptr<int> tileXEnd, Ptr<int> tileYEnd, VvcSps sps, VvcPps pps, int i)
    {
        H266RawPPS r = pps.R;
        int rx = sps.R.SpsSubpicCtuTopLeftX[i];
        int ry = sps.R.SpsSubpicCtuTopLeftY[i];

        tileX[0] = TileAtOrAfter(pps.ColBd, r.NumTileColumns, rx);
        tileY[0] = TileAtOrAfter(pps.RowBd, r.NumTileRows, ry);
        tileXEnd[0] = TileAtOrAfter(pps.ColBd, r.NumTileColumns, rx + sps.R.SpsSubpicWidthMinus1[i] + 1);
        tileYEnd[0] = TileAtOrAfter(pps.RowBd, r.NumTileRows, ry + sps.R.SpsSubpicHeightMinus1[i] + 1);
    }

    internal static int PpsSubpicLessThanOneTileSlice(VvcPps pps, VvcSps sps, int i, int tx, int ty, Ptr<int> off)
    {
        int ret = PpsAddCtus(pps, off, sps.R.SpsSubpicCtuTopLeftX[i], sps.R.SpsSubpicCtuTopLeftY[i], sps.R.SpsSubpicWidthMinus1[i] + 1, sps.R.SpsSubpicHeightMinus1[i] + 1);
        if (ret < 0)
            return ret;

        pps.NumCtusInSlice[i] = (uint)ret;
        return 0;
    }

    internal static int PpsSubpicOneOrMoreTilesSlice(VvcPps pps, int tileX, int tileY, int xEnd, int yEnd, int i, Ptr<int> off)
    {
        for (int ty = tileY; ty < yEnd; ty++)
        {
            for (int tx = tileX; tx < xEnd; tx++)
            {
                int ret = PpsAddCtus(pps, off, pps.ColBd[tx], pps.RowBd[ty], pps.R.ColWidthVal[tx], pps.R.RowHeightVal[ty]);
                if (ret < 0)
                    return ret;

                pps.NumCtusInSlice[i] += (uint)ret;
            }
        }
        return 0;
    }

    internal static int PpsSubpicSlice(VvcPps pps, VvcSps sps, int i, Ptr<int> off)
    {
        int tx = 0, ty = 0, xEnd = 0, yEnd = 0;

        pps.SliceStartOffset[i] = (uint)off[0];
        pps.NumCtusInSlice[i] = 0u;

        SubpicTiles(new Ptr<int>(ref tx), new Ptr<int>(ref ty), new Ptr<int>(ref xEnd), new Ptr<int>(ref yEnd), sps, pps, i);
        if (ty + 1 == yEnd && sps.R.SpsSubpicHeightMinus1[i] + 1 < pps.R.RowHeightVal[ty])
            return PpsSubpicLessThanOneTileSlice(pps, sps, i, tx, ty, off);
        else
            return PpsSubpicOneOrMoreTilesSlice(pps, tx, ty, xEnd, yEnd, i, off);
    }

    internal static int PpsSingleSlicePerSubpic(VvcPps pps, VvcSps sps, Ptr<int> off)
    {
        int ret = 0;

        if (sps.R.SpsSubpicInfoPresentFlag == 0)
        {
            ret = PpsSingleSlicePicture(pps, off);
            if (ret < 0)
                return ret;
        }
        else
        {
            for (int i = 0; i < pps.R.PpsNumSlicesInPicMinus1 + 1; i++)
            {
                int ret2 = PpsSubpicSlice(pps, sps, i, off);
                if (ret2 < 0)
                    return ret2;
            }
        }
        return 0;
    }

    internal static int PpsOneTileSlices(VvcPps pps, int tileIdx, int i, Ptr<int> off)
    {
        H266RawPPS r = pps.R;
        int rx = 0, ry = 0, ctuYEnd = 0, tileX = 0, tileY = 0;

        TileXy(new Ptr<int>(ref tileX), new Ptr<int>(ref tileY), tileIdx, pps);
        CtuXy(new Ptr<int>(ref rx), new Ptr<int>(ref ry), tileX, tileY, pps);
        ctuYEnd = ry + r.RowHeightVal[tileY];
        while (ry < ctuYEnd)
        {
            int ret = 0;
            pps.SliceStartOffset[i] = (uint)off[0];
            ret = PpsAddCtus(pps, off, rx, ry, r.ColWidthVal[tileX], r.SliceHeightInCtus[i]);
            if (ret < 0)
                return ret;
            pps.NumCtusInSlice[i] = (uint)ret;
            ry += r.SliceHeightInCtus[i++];
        }
        i--;
        return i;
    }

    internal static int PpsMultiTilesSlice(VvcPps pps, int tileIdx, int i, Ptr<int> off, Ptr<bool> tileInSlice)
    {
        H266RawPPS r = pps.R;
        int rx = 0, ry = 0, tileX = 0, tileY = 0;

        TileXy(new Ptr<int>(ref tileX), new Ptr<int>(ref tileY), tileIdx, pps);
        pps.SliceStartOffset[i] = (uint)off[0];
        pps.NumCtusInSlice[i] = 0u;
        for (int ty = tileY; ty <= tileY + r.PpsSliceHeightInTilesMinus1[i]; ty++)
        {
            for (int tx = tileX; tx <= tileX + r.PpsSliceWidthInTilesMinus1[i]; tx++)
            {
                int ret = 0;
                int idx = ty * r.NumTileColumns + tx;
                if (tileInSlice[idx])
                    return ErrInvalidData;
                tileInSlice[idx] = true;
                CtuXy(new Ptr<int>(ref rx), new Ptr<int>(ref ry), tx, ty, pps);
                ret = PpsAddCtus(pps, off, rx, ry, r.ColWidthVal[tx], r.RowHeightVal[ty]);
                if (ret < 0)
                    return ret;
                pps.NumCtusInSlice[i] += (uint)ret;
            }
        }

        return 0;
    }

    internal static int PpsRectSlice(VvcPps pps, VvcSps sps)
    {
        H266RawPPS r = pps.R;
        Span<bool> tileInSlice = stackalloc bool[VVC_MAX_TILES_PER_AU];
        tileInSlice.Clear();
        int tileIdx = 0, off = 0, ret = 0;

        if (r.PpsSingleSlicePerSubpicFlag != 0)
            return PpsSingleSlicePerSubpic(pps, sps, new Ptr<int>(ref off));

        for (int i = 0; i < r.PpsNumSlicesInPicMinus1 + 1; i++)
        {
            if (r.PpsSliceWidthInTilesMinus1[i] == 0 && r.PpsSliceHeightInTilesMinus1[i] == 0)
            {
                if (tileInSlice[tileIdx])
                    return ErrInvalidData;
                tileInSlice[tileIdx] = true;
                ret = PpsOneTileSlices(pps, tileIdx, i, new Ptr<int>(ref off));
                if (ret < 0)
                    return ret;
                i = ret;
            }
            else
            {
                ret = PpsMultiTilesSlice(pps, tileIdx, i, new Ptr<int>(ref off), tileInSlice.P());
                if (ret < 0)
                    return ret;
            }
            tileIdx = NextTileIdx(tileIdx, i, r);
        }

        for (int i = 0; i < r.NumTilesInPic; i++)
        {
            if (!tileInSlice[i])
                return ErrInvalidData;
        }

        return 0;
    }

    internal static int PpsNoRectSlice(VvcPps pps)
    {
        H266RawPPS r = pps.R;
        int rx = 0, ry = 0, off = 0;

        for (int tileY = 0; tileY < r.NumTileRows; tileY++)
        {
            for (int tileX = 0; tileX < r.NumTileColumns; tileX++)
            {
                int ret = 0;
                CtuXy(new Ptr<int>(ref rx), new Ptr<int>(ref ry), tileX, tileY, pps);
                ret = PpsAddCtus(pps, new Ptr<int>(ref off), rx, ry, r.ColWidthVal[tileX], r.RowHeightVal[tileY]);
                if (ret < 0)
                    return ret;
            }
        }

        return 0;
    }

    internal static int PpsSliceMap(VvcPps pps, VvcSps sps)
    {
        int ret = 0;

        pps.CtbAddrInSlice = NewUint((int)pps.CtbCount);
        if (pps.CtbAddrInSlice.IsNull)
            return ErrNoMem;

        if (pps.R.PpsRectSliceFlag != 0)
            return PpsRectSlice(pps, sps);

        ret = PpsNoRectSlice(pps);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static void PpsRefWraparoundOffset(VvcPps pps, VvcSps sps)
    {
        H266RawPPS r = pps.R;

        if (r.PpsRefWraparoundEnabledFlag != 0)
            pps.RefWraparoundOffset = (ushort)(pps.Width / sps.MinCbSizeY - r.PpsPicWidthMinusWraparoundOffset);
    }

    internal static void PpsSubpic(VvcPps pps, VvcSps sps)
    {
        H266RawSPS rsps = sps.R;
        for (int i = 0; i < rsps.SpsNumSubpicsMinus1 + 1; i++)
        {
            if (rsps.SpsSubpicTreatedAsPicFlag[i] != 0)
            {
                pps.SubpicX[i] = (ushort)(rsps.SpsSubpicCtuTopLeftX[i] << sps.CtbLog2SizeY);
                pps.SubpicY[i] = (ushort)(rsps.SpsSubpicCtuTopLeftY[i] << sps.CtbLog2SizeY);
                pps.SubpicWidth[i] = (ushort)Min(pps.Width - pps.SubpicX[i], rsps.SpsSubpicWidthMinus1[i] + 1 << sps.CtbLog2SizeY);
                pps.SubpicHeight[i] = (ushort)Min(pps.Height - pps.SubpicY[i], rsps.SpsSubpicHeightMinus1[i] + 1 << sps.CtbLog2SizeY);
            }
            else
            {
                pps.SubpicX[i] = 0;
                pps.SubpicY[i] = 0;
                pps.SubpicWidth[i] = pps.Width;
                pps.SubpicHeight[i] = pps.Height;
            }
        }
    }

    internal static int PpsDerive(VvcPps pps, VvcSps sps)
    {
        int ret = 0;

        PpsChromaQpOffset(pps);
        PpsWidthHeight(pps, sps);

        ret = PpsBd(pps);
        if (ret < 0)
            return ret;

        ret = PpsSliceMap(pps, sps);
        if (ret < 0)
            return ret;

        PpsRefWraparoundOffset(pps, sps);
        PpsSubpic(pps, sps);

        return 0;
    }

    internal static VvcPps PpsAlloc(H266RawPPS rpps, VvcSps sps)
    {
        int ret = 0;
        VvcPps pps = new VvcPps();

        if (pps == null)
            return null!;

        pps.R = rpps;

        ret = PpsDerive(pps, sps);
        if (ret < 0)
            goto fail;

        return pps;

    fail:
        pps = null!;
        return null!;
    }

    internal static int DecodePps(VvcParamSets ps, H266RawPPS rpps)
    {
        int ret = 0;
        int ppsId = rpps.PpsPicParameterSetId;
        int spsId = rpps.PpsSeqParameterSetId;
        VvcPps oldPps = ps.PpsList[ppsId];
        VvcPps pps = null!;

        if (oldPps != null && oldPps.R == rpps)
            return 0;

        pps = PpsAlloc(rpps, ps.SpsList[spsId]);
        if (pps == null)
            return ErrNoMem;

        ps.PpsList[ppsId] = null!;
        ps.PpsList[ppsId] = pps;

        return ret;
    }

    internal static int DecodePs(VvcParamSets ps, VvcCtx s, SliceContext sc, int isClvss)
    {
        H266RawSlice sl = sc.Ref;
        H266RawPPS rpps = sl.Pps;
        H266RawSPS rsps = sl.Sps;
        int ret = 0;

        if (rpps == null)
            return ErrInvalidData;

        if (rsps == null)
            return ErrInvalidData;

        ret = FrameDimCheck(rpps.PpsPicWidthInLumaSamples, rpps.PpsPicHeightInLumaSamples);
        if (ret < 0)
            return ret;

        ret = DecodeSps(ps, s, rsps, isClvss);
        if (ret < 0)
            return ret;

        if (rsps.SpsLog2CtuSizeMinus5 > 2)
        {
            // CTU > 128 are reserved in vvc spec v3
            return ErrPatchWelcome;
        }

        ret = DecodePps(ps, rpps);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static void PredWeightTable(PredWeightTable w, H266RawPredWeightTable r)
    {
        Span<int> denom = stackalloc int[2];

        w.Log2Denom[0] = r.LumaLog2WeightDenom;
        w.Log2Denom[1] = (byte)(w.Log2Denom[0] + r.DeltaChromaLog2WeightDenom);
        denom[0] = 1 << w.Log2Denom[0];
        denom[1] = 1 << w.Log2Denom[1];
        w.NbWeights[0] = r.NumWeightsL0;
        for (int i = 0; i < w.NbWeights[0]; i++)
        {
            w.WeightFlag[i] = r.LumaWeightL0Flag[i];
            w.WeightFlag[15 + i] = r.ChromaWeightL0Flag[i];
            w.Weight[i] = (short)(denom[0] + r.DeltaLumaWeightL0[i]);
            w.Offset[i] = (short)r.LumaOffsetL0[i];
            for (int j = CB; j <= CR; j++)
            {
                w.Weight[j * 15 + i] = (short)(denom[1] + r.DeltaChromaWeightL0[i * 2 + j - 1]);
                w.Offset[j * 15 + i] = (short)(128 + r.DeltaChromaOffsetL0[i * 2 + j - 1]);
                w.Offset[j * 15 + i] -= (short)(128 * w.Weight[j * 15 + i] >> w.Log2Denom[1]);
                w.Offset[j * 15 + i] = (short)ClipIntP2(w.Offset[j * 15 + i], 7);
            }
        }
        w.NbWeights[1] = r.NumWeightsL1;
        for (int i = 0; i < w.NbWeights[1]; i++)
        {
            w.WeightFlag[30 + i] = r.LumaWeightL1Flag[i];
            w.WeightFlag[30 + 15 + i] = r.ChromaWeightL1Flag[i];
            w.Weight[45 + i] = (short)(denom[0] + r.DeltaLumaWeightL1[i]);
            w.Offset[45 + i] = (short)r.LumaOffsetL1[i];
            for (int j = CB; j <= CR; j++)
            {
                w.Weight[45 + j * 15 + i] = (short)(denom[1] + r.DeltaChromaWeightL1[i * 2 + j - 1]);
                w.Offset[45 + j * 15 + i] = (short)(128 + r.DeltaChromaOffsetL1[i * 2 + j - 1]);
                w.Offset[45 + j * 15 + i] -= (short)(128 * w.Weight[45 + j * 15 + i] >> w.Log2Denom[1]);
                w.Offset[45 + j * 15 + i] = (short)ClipIntP2(w.Offset[45 + j * 15 + i], 7);
            }
        }
    }

    /// <summary>8.3.1 Decoding process for picture order count</summary>
    internal static int PhComputePoc(H266RawPictureHeader ph, H266RawSPS sps, int pocTid0, int isClvss)
    {
        int maxPocLsb = 1 << sps.SpsLog2MaxPicOrderCntLsbMinus4 + 4;
        int prevPocLsb = pocTid0 % maxPocLsb;
        int prevPocMsb = pocTid0 - prevPocLsb;
        int pocLsb = ph.PhPicOrderCntLsb;
        int pocMsb = 0;

        if (ph.PhPocMsbCyclePresentFlag != 0)
            pocMsb = ph.PhPocMsbCycleVal * maxPocLsb;
        else if (isClvss != 0)
            pocMsb = 0;
        else
        {
            if (pocLsb < prevPocLsb && prevPocLsb - pocLsb >= maxPocLsb / 2)
                pocMsb = prevPocMsb + maxPocLsb;
            else if (pocLsb > prevPocLsb && pocLsb - prevPocLsb > maxPocLsb / 2)
                pocMsb = prevPocMsb - maxPocLsb;
            else
                pocMsb = prevPocMsb;
        }

        return pocMsb + pocLsb;
    }

    internal static ushort LmcsDeriveLutSample(ushort sample, Ptr<uint> pivot1, Ptr<uint> pivot2, Ptr<ushort> scaleCoeff, int idx, int max)
    {
        int lutSample = (int)((long)pivot1[idx] + ((long)scaleCoeff[idx] * (long)(sample - (int)pivot2[idx]) + (long)(1 << 10) >> 11));
        return (ushort)Clip(lutSample, 0, max - 1);
    }

    /// <summary>8.8.2.2 Inverse mapping process for a luma sample</summary>
    internal static int LmcsDeriveLut(VvcLmcs lmcs, H266RawAPS rlmcs, H266RawSPS sps)
    {
        int bitDepth = sps.SpsBitdepthMinus8 + 8;
        int max = 1 << bitDepth;
        int orgCw = max / LMCS_MAX_BIN_SIZE;
        int shift = 31 - BitOperations.LeadingZeroCount((uint)(uint)(orgCw | 1));
        int off = 1 << shift - 1;
        Span<int> cw = stackalloc int[16];
        Span<uint> inputPivot = stackalloc uint[16];
        Span<ushort> scaleCoeff = stackalloc ushort[16];
        Span<ushort> invScaleCoeff = stackalloc ushort[16];
        int i = 0, deltaCrs = 0, sumCw = 0;
        if (bitDepth > LMCS_MAX_BIT_DEPTH)
            return ErrPatchWelcome;

        if (rlmcs == null)
            return ErrInvalidData;

        if (lmcs.IsMadeFrom(rlmcs, bitDepth))
            return 0;
        lmcs.SetSource(null, 0);

        lmcs.MinBinIdx = rlmcs.LmcsMinBinIdx;
        lmcs.MaxBinIdx = (byte)(LMCS_MAX_BIN_SIZE - 1 - rlmcs.LmcsDeltaMaxBinIdx);

        cw.P().Clear(16);
        for (int i2 = lmcs.MinBinIdx; i2 <= lmcs.MaxBinIdx; i2++)
        {
            cw[i2] = orgCw + (1 - 2 * rlmcs.LmcsDeltaSignCwFlag[i2]) * rlmcs.LmcsDeltaAbsCw[i2];
            sumCw += cw[i2];
        }
        if (sumCw > (1 << bitDepth) - 1)
            return ErrInvalidData;

        deltaCrs = (1 - 2 * rlmcs.LmcsDeltaSignCrsFlag) * rlmcs.LmcsDeltaAbsCrs;

        lmcs.Pivot[0] = 0u;
        for (i = 0; i < LMCS_MAX_BIN_SIZE; i++)
        {
            inputPivot[i] = (uint)(i * orgCw);
            lmcs.Pivot[i + 1] = lmcs.Pivot[i] + (uint)cw[i];
            if (i >= lmcs.MinBinIdx && i <= lmcs.MaxBinIdx && lmcs.Pivot[i] % (uint)(1 << bitDepth - 5) != 0u && lmcs.Pivot[i] >> bitDepth - 5 == lmcs.Pivot[i + 1] >> bitDepth - 5)
                return ErrInvalidData;
            scaleCoeff[i] = (ushort)(cw[i] * (1 << 11) + off >> shift);
            if (cw[i] == 0)
            {
                invScaleCoeff[i] = 0;
                lmcs.ChromaScaleCoeff[i] = 1 << 11;
            }
            else
            {
                int cwPlusD = cw[i] + deltaCrs;
                if (cwPlusD < orgCw >> 3 || cwPlusD > (orgCw << 3) - 1)
                    return ErrInvalidData;
                invScaleCoeff[i] = (ushort)(orgCw * (1 << 11) / cw[i]);
                lmcs.ChromaScaleCoeff[i] = (ushort)(orgCw * (1 << 11) / cwPlusD);
            }
        }

        if (lmcs.FwdLut.Length == 0) (lmcs.FwdLut, lmcs.InvLut) = (new ushort[65536], new ushort[65536]);

        // derive lmcs_fwd_lut
        for (int sample = 0; sample < max; sample++)
        {
            int idxY = sample >> shift;
            ushort fwdSample = LmcsDeriveLutSample((ushort)sample, lmcs.Pivot.H(), inputPivot.P(), scaleCoeff.P(), idxY, max);
            lmcs.FwdLut[sample] = fwdSample;
        }

        // derive lmcs_inv_lut
        i = lmcs.MinBinIdx;
        for (int sample = 0; sample < max; sample++)
        {
            ushort invSample = 0;
            while (i <= lmcs.MaxBinIdx && (uint)sample >= lmcs.Pivot[i + 1])
                i++;
            i = Min(i, LMCS_MAX_BIN_SIZE - 1);

            invSample = LmcsDeriveLutSample((ushort)sample, inputPivot.P(), lmcs.Pivot.H(), invScaleCoeff.P(), i, max);

            lmcs.InvLut[sample] = invSample;
        }
        lmcs.FwdCurve.Valid = lmcs.InvCurve.Valid = false;
        if (bitDepth == 10)
        {
            lmcs.FwdCurve.Set(lmcs.FwdLut, inputPivot, inputPivot, lmcs.Pivot, scaleCoeff);
            lmcs.InvCurve.Set(lmcs.InvLut, lmcs.Pivot, lmcs.Pivot, inputPivot, invScaleCoeff);
        }
        lmcs.SetSource(rlmcs, bitDepth);

        return 0;
    }

    internal static int PhMaxNumSubblockMergeCand(H266RawSPS sps, H266RawPictureHeader ph)
    {
        if (sps.SpsAffineEnabledFlag != 0)
            return 5 - sps.SpsFiveMinusMaxNumSubblockMergeCand;
        return sps.SpsSbtmvpEnabledFlag != 0 && ph.PhTemporalMvpEnabledFlag != 0 ? 1 : 0;
    }

    internal static int PhVbPos(HPtr<ushort> vbs, Ptr<byte> numVbs, HPtr<ushort> posMinus1, byte numPos, int max, int ctbSizeY)
    {
        max = CeilRShift(max, 3) - 2;
        for (int i = 0; i < numPos; i++)
        {
            if (posMinus1[i] > max)
                return ErrInvalidData;

            vbs[i] = (ushort)(posMinus1[i] + 1 << 3);

            // The distance between any two vertical virtual boundaries shall be greater than or equal to CtbSizeY luma samples
            if (i != 0 && vbs[i] < vbs[i - 1] + ctbSizeY)
                return ErrInvalidData;
        }
        numVbs[0] = numPos;

        return 0;
    }

    internal static int PhVb(VvcPh ph, H266RawSPS sps, H266RawPPS pps)
    {
        int ctbSizeY = 1 << sps.SpsLog2CtuSizeMinus5 + 5;
        int ret = 0;

        if (sps.SpsVirtualBoundariesEnabledFlag == 0)
            return 0;

        ret = PhVbPos(ph.VbPosX.H(), new Ptr<byte>(ref ph.NumVerVbs), (sps.SpsVirtualBoundariesPresentFlag != 0 ? sps.SpsVirtualBoundaryPosXMinus1.H() : ph.R.PhVirtualBoundaryPosXMinus1.H()), (byte)(sps.SpsVirtualBoundariesPresentFlag != 0 ? sps.SpsNumVerVirtualBoundaries : ph.R.PhNumVerVirtualBoundaries), pps.PpsPicWidthInLumaSamples, ctbSizeY);
        if (ret < 0)
            return ret;

        ret = PhVbPos(ph.VbPosY.H(), new Ptr<byte>(ref ph.NumHorVbs), (sps.SpsVirtualBoundariesPresentFlag != 0 ? sps.SpsVirtualBoundaryPosYMinus1.H() : ph.R.PhVirtualBoundaryPosYMinus1.H()), (byte)(sps.SpsVirtualBoundariesPresentFlag != 0 ? sps.SpsNumHorVirtualBoundaries : ph.R.PhNumHorVirtualBoundaries), pps.PpsPicHeightInLumaSamples, ctbSizeY);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static int PhDerive(VvcPh ph, H266RawSPS sps, H266RawPPS pps, int pocTid0, int isClvss)
    {
        int ret = 0;
        ph.MaxNumSubblockMergeCand = (uint)PhMaxNumSubblockMergeCand(sps, ph.R);

        ph.Poc = PhComputePoc(ph.R, sps, pocTid0, isClvss);

        if (pps.PpsWpInfoInPhFlag != 0)
            PredWeightTable(ph.Pwt, ph.R.PhPredWeightTable);

        ret = PhVb(ph, sps, pps);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static int DecodePh(VvcFrameParamSets fps, H266RawPictureHeader rph, int rphRef, int pocTid0, int isClvss)
    {
        int ret = 0;
        VvcPh ph = fps.Ph;
        H266RawSPS sps = fps.Sps.R;
        H266RawPPS pps = fps.Pps.R;

        ph.R = rph;

        ret = PhDerive(ph, sps, pps, pocTid0, isClvss);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static int DecodeFramePs(VvcFrameParamSets fps, VvcParamSets ps, SliceContext sc, int pocTid0, int isClvss, VvcCtx s)
    {
        H266RawSlice sl = sc.Ref;
        H266RawPictureHeader ph = sl.Ph;
        H266RawPPS rpps = sl.Pps;
        int ret = 0;

        if (ph == null)
            return ErrInvalidData;

        if (rpps == null)
            return ErrInvalidData;

        fps.Sps = ps.SpsList[rpps.PpsSeqParameterSetId];
        fps.Pps = ps.PpsList[rpps.PpsPicParameterSetId];

        ret = DecodePh(fps, ph, 0, pocTid0, isClvss);
        if (ret < 0)
            return ret;

        if (ph.PhExplicitScalingListEnabledFlag != 0)
            fps.Sl = ps.ScalingList[ph.PhScalingListApsId];

        if (ph.PhLmcsEnabledFlag != 0)
        {
            ret = LmcsDeriveLut(fps.Lmcs, ps.LmcsList[ph.PhLmcsApsId], fps.Sps.R);
            if (ret < 0)
                return ret;
        }

        for (int i = 0; (ulong)i < 64UL / 8UL; i++)
            fps.AlfList[i] = ps.AlfList[i];

        return 0;
    }

    internal static void DecodeRecoveryFlag(VvcCtx s)
    {
        if (s.VclUnitType == VVC_IDR_W_RADL || s.VclUnitType == VVC_IDR_N_LP)
            s.NoOutputBeforeRecoveryFlag = 1;
        else if (s.VclUnitType == VVC_CRA_NUT || s.VclUnitType == VVC_GDR_NUT)
            s.NoOutputBeforeRecoveryFlag = s.LastEos;
    }

    internal static int DecodeRecoveryPoc(VvcCtx s, VvcFrameParamSets fps)
    {
        VvcPh ph = fps.Ph;

        if (s.VclUnitType == VVC_GDR_NUT)
        {
            uint recoveryPocCnt = ph.R.PhRecoveryPocCnt;
            uint maxRecoveryPocCnt = fps.Sps.MaxPicOrderCntLsb - 1u;

            long recoveryPoc = (long)ph.Poc + (long)recoveryPocCnt;
            if (recoveryPoc < (long)(-2147483647 - 1) || recoveryPoc > 2147483647L)
                return ErrInvalidData;

            if (recoveryPocCnt > maxRecoveryPocCnt)
            {
                bool strict = false;
                if (strict)
                    return ErrInvalidData;
            }

            if (s.NoOutputBeforeRecoveryFlag != 0)
                s.GdrRecoveryPointPoc = (int)recoveryPoc;
        }

        if (s.NoOutputBeforeRecoveryFlag != 0)
        {
            if (!(s.GdrRecoveryPointPoc == INV_POC) && s.GdrRecoveryPointPoc <= ph.Poc)
                s.GdrRecoveryPointPoc = INV_POC;
        }

        return 0;
    }

    internal static void AlfCoeff(HPtr<short> coeff, HPtr<byte> abs, HPtr<byte> sign, int size)
    {
        for (int i = 0; i < size; i++)
            coeff[i] = (short)((1 - 2 * sign[i]) * abs[i]);
    }

    internal static void AlfCoeffCc(HPtr<short> coeff, HPtr<byte> mappedAbs, HPtr<byte> sign)
    {
        for (int i = 0; i < ALF_NUM_COEFF_CC; i++)
        {
            int c = mappedAbs[i];
            if (c != 0)
                c = (1 - 2 * sign[i]) * (1 << c - 1);
            coeff[i] = (short)c;
        }
    }

    internal static void AlfLuma(VvcAlf alf, H266RawAPS aps)
    {
        if (aps.AlfLumaFilterSignalFlag == 0)
            return;

        for (int i = 0; i < ALF_NUM_FILTERS_LUMA; i++)
        {
            int @ref = aps.AlfLumaCoeffDeltaIdx[i];
            HPtr<byte> abs = aps.AlfLumaCoeffAbs.H(@ref * 12);
            HPtr<byte> sign = aps.AlfLumaCoeffSign.H(@ref * 12);

            AlfCoeff(alf.LumaCoeff.H(i * 12), abs, sign, ALF_NUM_COEFF_LUMA);
            alf.LumaClipIdx.H(i * 12).CopyFrom(aps.AlfLumaClipIdx.H(@ref * 12), 12);
        }
    }

    internal static void AlfChroma(VvcAlf alf, H266RawAPS aps)
    {
        if (aps.AlfChromaFilterSignalFlag == 0)
            return;

        alf.NumChromaFilters = (byte)(aps.AlfChromaNumAltFiltersMinus1 + 1);
        for (int i = 0; i < alf.NumChromaFilters; i++)
        {
            HPtr<byte> abs = aps.AlfChromaCoeffAbs.H(i * 6);
            HPtr<byte> sign = aps.AlfChromaCoeffSign.H(i * 6);

            AlfCoeff(alf.ChromaCoeff.H(i * 6), abs, sign, ALF_NUM_COEFF_CHROMA);
            alf.ChromaClipIdx.H(i * 6).CopyFrom(aps.AlfChromaClipIdx.H(i * 6), 6);
        }
    }

    internal static void AlfCc(VvcAlf alf, H266RawAPS aps)
    {
        Span<int> signaled = [aps.AlfCcCbFilterSignalFlag, aps.AlfCcCrFilterSignalFlag];

        alf.NumCcFilters[0] = (byte)(aps.AlfCcCbFiltersSignalledMinus1 + 1);
        alf.NumCcFilters[1] = (byte)(aps.AlfCcCrFiltersSignalledMinus1 + 1);

        for (int idx = 0; idx < 2; idx++)
        {
            if (signaled[idx] != 0)
            {
                for (int i = 0; i < alf.NumCcFilters[idx]; i++)
                {
                    if (idx != 0)
                        AlfCoeffCc(alf.CcCoeff.H(28 + i * 7), aps.AlfCcCrMappedCoeffAbs.H(i * 7), aps.AlfCcCrCoeffSign.H(i * 7));
                    else
                        AlfCoeffCc(alf.CcCoeff.H(i * 7), aps.AlfCcCbMappedCoeffAbs.H(i * 7), aps.AlfCcCbCoeffSign.H(i * 7));
                }
            }
        }
    }

    internal static void AlfDerive(VvcAlf alf, H266RawAPS aps)
    {
        AlfLuma(alf, aps);
        AlfChroma(alf, aps);
        AlfCc(alf, aps);
    }

    internal static int IsLumaList(int id)
    {
        return id % VVC_MAX_SAMPLE_ARRAYS == SL_START_4x4 || id == SL_START_64x64 + 1 ? 1 : 0;
    }

    internal static int DeriveMatrixSize(int id)
    {
        return id < SL_START_4x4 ? 2 : id < SL_START_8x8 ? 4 : 8;
    }

    /// <summary>7.4.3.20 Scaling list data semantics</summary>
    internal static void ScalingDerive(VvcScalingList sl, H266RawAPS aps)
    {
        Span<int> coeff = stackalloc int[64];
        for (int id = 0; id < SL_MAX_ID; id++)
        {
            int matrixSize = DeriveMatrixSize(id);
            int log2Size = 31 - BitOperations.LeadingZeroCount((uint)(uint)(matrixSize | 1));
            int listSize = matrixSize * matrixSize;
            HPtr<byte> pred = default;
            scoped Ptr<int> scalingList = default;
            int dc = 0;

            if (aps.ApsChromaPresentFlag != 0 || IsLumaList(id) != 0)
            {
                if (aps.ScalingListCopyModeFlag[id] == 0)
                {
                    int nextCoef = 0;

                    if (id >= SL_START_16x16)
                        dc = nextCoef = aps.ScalingListDcCoef[id - SL_START_16x16];

                    for (int i = 0; i < listSize; i++)
                    {
                        int x = VvcDiagScanX[3840 + 768 + i];
                        int y = VvcDiagScanY[3840 + 768 + i];

                        if (!(id >= SL_START_64x64 && x >= 4 && y >= 4))
                            nextCoef += aps.ScalingListDeltaCoef[id * 64 + i];
                        coeff[i] = nextCoef;
                    }
                }
            }

            // dc
            if (id >= SL_START_16x16)
            {
                if (aps.ScalingListCopyModeFlag[id] == 0 && aps.ScalingListPredModeFlag[id] == 0)
                    dc += 8;
                else if (aps.ScalingListPredIdDelta[id] == 0)
                    dc += 16;
                else
                {
                    int refId = id - aps.ScalingListPredIdDelta[id];
                    if (refId >= SL_START_16x16)
                        dc += sl.ScalingMatrixDcRec[refId - SL_START_16x16];
                    else
                        dc += sl.ScalingMatrixRec[refId * 64];
                }
                sl.ScalingMatrixDcRec[id - SL_START_16x16] = (byte)(dc & 255);
            }

            // ac
            scalingList = (aps.ScalingListCopyModeFlag[id] != 0 ? VvcScalingList0.H().P() : coeff.P());
            if (aps.ScalingListCopyModeFlag[id] == 0 && aps.ScalingListPredModeFlag[id] == 0)
                pred = VvcScalingPred8.H();
            else if (aps.ScalingListPredIdDelta[id] == 0)
                pred = VvcScalingPred16.H();
            else
                pred = sl.ScalingMatrixRec.H((id - aps.ScalingListPredIdDelta[id]) * 64);
            for (int i = 0; i < listSize; i++)
            {
                int x = VvcDiagScanX[log2Size * 1280 + log2Size * 256 + i];
                int y = VvcDiagScanY[log2Size * 1280 + log2Size * 256 + i];
                int off = y * matrixSize + x;
                sl.ScalingMatrixRec[id * 64 + off] = (byte)(pred[off] + scalingList[i] & 255);
            }
        }
    }

    internal static int ShAlfAps(VvcSh sh, VvcFrameParamSets fps)
    {
        if (sh.R.ShAlfEnabledFlag == 0)
            return 0;

        for (int i = 0; i < sh.R.ShNumAlfApsIdsLuma; i++)
        {
            VvcAlf alfApsLuma = fps.AlfList[sh.R.ShAlfApsIdLuma[i]];
            if (alfApsLuma == null)
                return ErrInvalidData;
        }

        if (sh.R.ShAlfCbEnabledFlag != 0 || sh.R.ShAlfCrEnabledFlag != 0)
        {
            VvcAlf alfApsChroma = fps.AlfList[sh.R.ShAlfApsIdChroma];
            if (alfApsChroma == null)
                return ErrInvalidData;
        }

        if (fps.Sps.R.SpsCcalfEnabledFlag != 0)
        {
            if (sh.R.ShAlfCcCbEnabledFlag != 0)
            {
                VvcAlf alfApsCcCr = fps.AlfList[sh.R.ShAlfCcCbApsId];
                if (alfApsCcCr == null)
                    return ErrInvalidData;
            }
            if (sh.R.ShAlfCcCrEnabledFlag != 0)
            {
                VvcAlf alfApsCcCr = fps.AlfList[sh.R.ShAlfCcCrApsId];
                if (alfApsCcCr == null)
                    return ErrInvalidData;
            }
        }

        return 0;
    }

    internal static int ShSliceAddress(VvcSh sh, H266RawSPS sps, VvcPps pps)
    {
        int sliceAddress = sh.R.ShSliceAddress;

        if (pps.R.PpsRectSliceFlag != 0)
        {
            int picLevelSliceIdx = sliceAddress;
            for (int j = 0; j < sh.R.CurrSubpicIdx; j++)
                picLevelSliceIdx += pps.R.NumSlicesInSubpic[j];
            if (picLevelSliceIdx > pps.R.PpsNumSlicesInPicMinus1)
                return ErrInvalidData;
            sh.CtbAddrInCurrSlice = pps.CtbAddrInSlice + (int)pps.SliceStartOffset[picLevelSliceIdx];
            sh.NumCtusInCurrSlice = pps.NumCtusInSlice[picLevelSliceIdx];
        }
        else
        {
            int tileX = sliceAddress % pps.R.NumTileColumns;
            int tileY = sliceAddress / pps.R.NumTileColumns;
            int sliceStartCtb = pps.RowBd[tileY] * pps.CtbWidth + pps.ColBd[tileX] * pps.R.RowHeightVal[tileY];

            sh.CtbAddrInCurrSlice = pps.CtbAddrInSlice + sliceStartCtb;

            sh.NumCtusInCurrSlice = 0u;
            for (int tileIdx = sliceAddress; tileIdx <= sliceAddress + sh.R.ShNumTilesInSliceMinus1; tileIdx++)
            {
                tileX = tileIdx % pps.R.NumTileColumns;
                tileY = tileIdx / pps.R.NumTileColumns;
                sh.NumCtusInCurrSlice += (uint)(pps.R.RowHeightVal[tileY] * pps.R.ColWidthVal[tileX]);
            }
        }

        if (sh.NumCtusInCurrSlice == 0)
            return ErrInvalidData;

        return 0;
    }

    internal static void ShQpY(VvcSh sh, H266RawPPS pps, H266RawPictureHeader ph)
    {
        int initQp = pps.PpsInitQpMinus26 + 26;

        if (pps.PpsQpDeltaInfoInPhFlag == 0)
            sh.SliceQpY = (sbyte)(initQp + sh.R.ShQpDelta);
        else
            sh.SliceQpY = (sbyte)(initQp + ph.PhQpDelta);
    }

    internal static void ShInter(VvcSh sh, H266RawSPS sps, H266RawPPS pps)
    {
        H266RawSliceHeader rsh = sh.R;

        if (pps.PpsWpInfoInPhFlag == 0 && ((pps.PpsWeightedPredFlag != 0 && rsh.ShSliceType == VVC_SLICE_TYPE_P) || (pps.PpsWeightedBipredFlag != 0 && rsh.ShSliceType == VVC_SLICE_TYPE_B)))
            PredWeightTable(sh.Pwt, rsh.ShPredWeightTable);
    }

    internal static void ShDeblockOffsets(VvcSh sh)
    {
        H266RawSliceHeader r = sh.R;

        if (r.ShDeblockingFilterDisabledFlag == 0)
        {
            sh.Deblock.BetaOffset[0] = (sbyte)(r.ShLumaBetaOffsetDiv2 * 2);
            sh.Deblock.TcOffset[0] = (sbyte)(r.ShLumaTcOffsetDiv2 * 2);
            sh.Deblock.BetaOffset[1] = (sbyte)(r.ShCbBetaOffsetDiv2 * 2);
            sh.Deblock.TcOffset[1] = (sbyte)(r.ShCbTcOffsetDiv2 * 2);
            sh.Deblock.BetaOffset[2] = (sbyte)(r.ShCrBetaOffsetDiv2 * 2);
            sh.Deblock.TcOffset[2] = (sbyte)(r.ShCrTcOffsetDiv2 * 2);
        }
    }

    internal static void ShPartitionConstraints(VvcSh sh, H266RawSPS sps, H266RawPictureHeader ph)
    {
        int minCbLog2SizeY = sps.SpsLog2MinLumaCodingBlockSizeMinus2 + 2;
        Span<int> minQtLog2SizeY = stackalloc int[2];

        if (sh.R.ShSliceType == VVC_SLICE_TYPE_I)
        {
            minQtLog2SizeY[0] = minCbLog2SizeY + ph.PhLog2DiffMinQtMinCbIntraSliceLuma;
            minQtLog2SizeY[1] = minCbLog2SizeY + ph.PhLog2DiffMinQtMinCbIntraSliceChroma;

            sh.MaxBtSize[0] = (byte)(1 << minQtLog2SizeY[0] + ph.PhLog2DiffMaxBtMinQtIntraSliceLuma);
            sh.MaxBtSize[1] = (byte)(1 << minQtLog2SizeY[1] + ph.PhLog2DiffMaxBtMinQtIntraSliceChroma);

            sh.MaxTtSize[0] = (byte)(1 << minQtLog2SizeY[0] + ph.PhLog2DiffMaxTtMinQtIntraSliceLuma);
            sh.MaxTtSize[1] = (byte)(1 << minQtLog2SizeY[1] + ph.PhLog2DiffMaxTtMinQtIntraSliceChroma);

            sh.MaxMttDepth[0] = ph.PhMaxMttHierarchyDepthIntraSliceLuma;
            sh.MaxMttDepth[1] = ph.PhMaxMttHierarchyDepthIntraSliceChroma;

            sh.CuQpDeltaSubdiv = ph.PhCuQpDeltaSubdivIntraSlice;
            sh.CuChromaQpOffsetSubdiv = ph.PhCuChromaQpOffsetSubdivIntraSlice;
        }
        else
        {
            for (int i = 0; i <= CHROMA; i++)
            {
                minQtLog2SizeY[i] = minCbLog2SizeY + ph.PhLog2DiffMinQtMinCbInterSlice;
                sh.MaxBtSize[i] = (byte)(1 << minQtLog2SizeY[i] + ph.PhLog2DiffMaxBtMinQtInterSlice);
                sh.MaxTtSize[i] = (byte)(1 << minQtLog2SizeY[i] + ph.PhLog2DiffMaxTtMinQtInterSlice);
                sh.MaxMttDepth[i] = ph.PhMaxMttHierarchyDepthInterSlice;
            }

            sh.CuQpDeltaSubdiv = ph.PhCuQpDeltaSubdivInterSlice;
            sh.CuChromaQpOffsetSubdiv = ph.PhCuChromaQpOffsetSubdivInterSlice;
        }

        sh.MinQtSize[0] = (byte)(1 << minQtLog2SizeY[0]);
        sh.MinQtSize[1] = (byte)(1 << minQtLog2SizeY[1]);
    }

    internal static int ShEntryPoints(VvcSh sh, H266RawSPS sps, VvcPps pps)
    {
        if (sps.SpsEntryPointOffsetsPresentFlag != 0)
        {
            int j = 0;
            for (int i = 1; (uint)i < sh.NumCtusInCurrSlice; i++)
            {
                int preCtbAddrX = (int)(sh.CtbAddrInCurrSlice[i - 1] % (uint)pps.CtbWidth);
                int preCtbAddrY = (int)(sh.CtbAddrInCurrSlice[i - 1] / (uint)pps.CtbWidth);
                int ctbAddrX = (int)(sh.CtbAddrInCurrSlice[i] % (uint)pps.CtbWidth);
                int ctbAddrY = (int)(sh.CtbAddrInCurrSlice[i] / (uint)pps.CtbWidth);
                if (pps.CtbToRowBd[ctbAddrY] != pps.CtbToRowBd[preCtbAddrY] || pps.CtbToColBd[ctbAddrX] != pps.CtbToColBd[preCtbAddrX] || (ctbAddrY != preCtbAddrY && sps.SpsEntropyCodingSyncEnabledFlag != 0))
                {
                    if (j >= VVC_MAX_ENTRY_POINTS)
                        return ErrInvalidData;
                    sh.EntryPointStartCtu[j++] = (uint)i;
                }
            }
            if ((uint)j != sh.R.NumEntryPoints)
                return ErrInvalidData;
        }

        return 0;
    }

    internal static int ShDerive(VvcSh sh, VvcFrameParamSets fps)
    {
        H266RawSPS sps = fps.Sps.R;
        H266RawPPS pps = fps.Pps.R;
        H266RawPictureHeader ph = fps.Ph.R;
        int ret = 0;

        ret = ShSliceAddress(sh, sps, fps.Pps);
        if (ret < 0)
            return ret;
        ret = ShAlfAps(sh, fps);
        if (ret < 0)
            return ret;
        ShInter(sh, sps, pps);
        ShQpY(sh, pps, ph);
        ShDeblockOffsets(sh);
        ShPartitionConstraints(sh, sps, ph);
        ret = ShEntryPoints(sh, sps, fps.Pps);
        if (ret < 0)
            return ret;

        return 0;
    }

    internal static int VvcDecodeSh2(VvcSh sh, VvcFrameParamSets fps, H266RawSliceHeader raw)
    {
        int ret = 0;

        if (fps.Sps == null || fps.Pps == null)
            return ErrInvalidData;

        sh.R = raw;

        ret = ShDerive(sh, fps);
        if (ret < 0)
            return ret;

        return 0;
    }
}
