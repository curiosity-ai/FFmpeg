// Port of libavcodec/rv60dec.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Real;

internal static partial class Rv60
{
    internal static int ReadCode012(BitCtx gb)
    {
        if (GetBits1(gb) == 0)
            return 0;
        return (int)(GetBits1(gb) + 1u);
    }

    internal static int ReadFrameHeader(RV60Context s, BitCtx gb, HPtr<int> width, HPtr<int> height)
    {
        if (GetBits(gb, 2) != 3u)
            return ErrInvalidData;

        SkipBits(gb, 2);
        SkipBits(gb, 4);

        s.PictType = FrameTypes[(int)GetBits(gb, 2)];
        if (s.PictType == AV_PICTURE_TYPE_NONE)
            return ErrInvalidData;

        s.Qp = (int)GetBits(gb, 6);
        SkipBits1(gb);
        SkipBits(gb, 2);
        s.Osvquant = (int)GetBits(gb, 2);
        SkipBits1(gb);
        SkipBits(gb, 2);
        s.Ts = (int)GetBits(gb, 24);
        width[0] = (int)((GetBits(gb, 11) + 1u) * 4u);
        height[0] = (int)(GetBits(gb, 11) * 4u);
        SkipBits1(gb);
        if (s.PictType == AV_PICTURE_TYPE_I)
            s.TwoFRefs = 0;
        else
        {
            if (GetBits1(gb) != 0)
                SkipBits(gb, 3);
            s.TwoFRefs = (int)GetBits1(gb);
        }
        ReadCode012(gb);
        ReadCode012(gb);
        s.QpOffType = ReadCode012(gb);
        s.Deblock = (int)GetBits1(gb);
        s.DeblockChroma = s.Deblock != 0 && GetBits1(gb) == 0 ? 1 : 0;

        if (GetBits1(gb) != 0)
        {
            int count = (int)GetBits(gb, 2);
            if (count != 0)
            {
                SkipBits(gb, 2);
                for (int i = 0; i < count; i++)
                {
                    for (int j = 0; j < 2 << i; j++)
                        SkipBits(gb, 8);
                }
            }
        }

        return 0;
    }

    internal static int ReadSliceSizes(RV60Context s, BitCtx gb)
    {
        int nbits = (int)(GetBits(gb, 5) + 1u);
        long lastSize = 0;

        for (int i = 0; i < s.CuHeight; i++)
            s.Slice[i].Sign = (int)GetBits1(gb);

        s.Slice[0].Size = (int)(lastSize = (long)GetBitsLong(gb, nbits));

        if (lastSize < 0L || lastSize > 2147483647L)
            return ErrInvalidData;

        for (int i = 1; i < s.CuHeight; i++)
        {
            int diff = (int)GetBitsLong(gb, nbits);
            if (s.Slice[i].Sign != 0)
                lastSize += (long)diff;
            else
                lastSize -= (long)diff;
            if (lastSize <= 0L || lastSize > 2147483647L)
                return ErrInvalidData;
            s.Slice[i].Size = (int)lastSize;
        }

        AlignGetBits(gb);
        return 0;
    }

    internal static int ReadIntraMode(BitCtx gb, HPtr<int> param)
    {
        if (GetBits1(gb) != 0)
        {
            param[0] = ReadCode012(gb);
            return INTRAMODE_INDEX;
        }
        else
        {
            param[0] = (int)GetBits(gb, 5);
            return INTRAMODE_MODE;
        }
    }

    internal static int HasTopBlock(RV60Context s, int xpos, int ypos, int dx, int dy, int size)
    {
        return ypos + dy != 0 && xpos + dx + size <= s.Awidth ? 1 : 0;
    }

    internal static int HasLeftBlock(RV60Context s, int xpos, int ypos, int dx, int dy, int size)
    {
        return xpos + dx != 0 && ypos + dy + size <= s.Aheight ? 1 : 0;
    }

    internal static int HasTopRightBlock(RV60Context s, int xpos, int ypos, int dx, int dy, int size)
    {
        if (HasTopBlock(s, xpos, ypos, dx, dy, size * 2) != 0)
        {
            int cxpos = (xpos + dx & 63) >> 31 - BitOperations.LeadingZeroCount((uint)(uint)(size | 1));
            int cypos = (ypos + dy & 63) >> 31 - BitOperations.LeadingZeroCount((uint)(uint)(size | 1));
            return (Rv60AvailMask[cxpos] & cypos) == 0 ? 1 : 0;
        }
        return 0;
    }

    internal static int HasLeftDownBlock(RV60Context s, int xpos, int ypos, int dx, int dy, int size)
    {
        if (HasLeftBlock(s, xpos, ypos, dx, dy, size * 2) != 0)
        {
            int cxpos = (~(xpos + dx) & 63) >> 31 - BitOperations.LeadingZeroCount((uint)(uint)(size | 1));
            int cypos = (~(ypos + dy) & 63) >> 31 - BitOperations.LeadingZeroCount((uint)(uint)(size | 1));
            return Rv60AvailMask[cxpos] & cypos;
        }
        return 0;
    }

    internal static void IpredInit(IntraPredContext i)
    {
        i.T.H().Fill(128, 129);
        i.L.H().Fill(128, 129);
        i.HasT = i.HasTr = i.HasL = i.HasLd = 0;
    }

    internal static void PopulateIpred(RV60Context s, CUContext cu, HPtr<byte> src, int stride, int xoff, int yoff, int size, int isLuma)
    {
        if (isLuma != 0)
            src += (cu.Ypos + yoff) * stride + cu.Xpos + xoff;
        else
            src += (cu.Ypos >> 1) * stride + (cu.Xpos >> 1);

        IpredInit(cu.Ipred);

        if (cu.Ypos + yoff > 0)
        {
            cu.Ipred.HasT = 1;

            cu.Ipred.T.H(1).CopyFrom(src - stride, size);

            if ((isLuma != 0 && HasTopRightBlock(s, cu.Xpos, cu.Ypos, xoff, yoff, size) != 0) || (isLuma == 0 && HasTopRightBlock(s, cu.Xpos, cu.Ypos, 0, 0, size << 1) != 0))
            {
                cu.Ipred.HasTr = 1;
                cu.Ipred.T.H(size + 1).CopyFrom(src + (-stride + size), size);
            }
            else
                cu.Ipred.T.H(size + 1).Fill((byte)cu.Ipred.T[size], size);

            if (cu.Xpos + xoff > 0)
                cu.Ipred.T[0] = src[-stride - 1];
        }

        if (cu.Xpos + xoff > 0)
        {
            cu.Ipred.HasL = 1;

            for (int y = 0; y < size; y++)
                cu.Ipred.L[y + 1] = src[y * stride - 1];

            if ((isLuma != 0 && HasLeftDownBlock(s, cu.Xpos, cu.Ypos, xoff, yoff, size) != 0) || (isLuma == 0 && HasLeftDownBlock(s, cu.Xpos, cu.Ypos, 0, 0, size << 1) != 0))
            {
                cu.Ipred.HasLd = 1;
                for (int y = size; y < size * 2; y++)
                    cu.Ipred.L[y + 1] = src[y * stride - 1];
            }
            else
                cu.Ipred.L.H(size + 1).Fill((byte)cu.Ipred.L[size], size);

            if (cu.Ypos + yoff > 0)
                cu.Ipred.L[0] = src[-stride - 1];
        }
    }

    internal static void PredPlane(IntraPredContext p, HPtr<byte> dst, int stride, int size)
    {
        int lastl = p.L[size + 1];
        int lastt = p.T[size + 1];
        Stack64<int> tmp1Buf = default;
        Span<int> tmp1 = tmp1Buf;
        Stack64<int> tmp2Buf = default;
        Span<int> tmp2 = tmp2Buf;
        Stack64<int> topRefBuf = default;
        Span<int> topRef = topRefBuf;
        Stack64<int> leftRefBuf = default;
        Span<int> leftRef = leftRefBuf;
        int shift = 0;

        for (int i = 0; i < size; i++)
        {
            tmp1[i] = lastl - p.T[i + 1];
            tmp2[i] = lastt - p.L[i + 1];
        }

        shift = 31 - BitOperations.LeadingZeroCount((uint)(uint)(size | 1)) + 1;
        for (int i = 0; i < size; i++)
        {
            topRef[i] = p.T[i + 1] << shift - 1;
            leftRef[i] = p.L[i + 1] << shift - 1;
        }

        for (int y = 0; y < size; y++)
        {
            int add = tmp2[y];
            int sum = leftRef[y] + size;
            for (int x = 0; x < size; x++)
            {
                int v = tmp1[x] + topRef[x];
                sum += add;
                topRef[x] = v;
                dst[y * stride + x] = (byte)(sum + v >> shift);
            }
        }
    }

    internal static void PredDc(IntraPredContext p, HPtr<byte> dst, int stride, int size, int filter)
    {
        int dc = 0;

        if (p.HasT == 0 && p.HasL == 0)
            dc = 128;
        else
        {
            int sum = 0;
            if (p.HasT != 0)
            {
                for (int x = 0; x < size; x++)
                    sum += p.T[x + 1];
            }
            if (p.HasL != 0)
            {
                for (int y = 0; y < size; y++)
                    sum += p.L[y + 1];
            }
            if (p.HasT != 0 && p.HasL != 0)
                dc = (sum + size) / (size * 2);
            else
                dc = (sum + size / 2) / size;
        }

        for (int y = 0; y < size; y++)
            (dst + y * stride).Fill((byte)dc, size);

        if (filter != 0 && p.HasT != 0 && p.HasL != 0)
        {
            dst[0] = (byte)(p.T[1] + p.L[1] + 2 * dst[0] + 2 >> 2);
            for (int x = 1; x < size; x++)
                dst[x] = (byte)(p.T[x + 1] + 3 * dst[x] + 2 >> 2);
            for (int y = 1; y < size; y++)
                dst[y * stride] = (byte)(p.L[y + 1] + 3 * dst[y * stride] + 2 >> 2);
        }
    }

    internal static void FilterWeak(HPtr<byte> dst, HPtr<byte> src, int size)
    {
        dst[0] = src[0];
        for (int i = 1; i < size - 1; i++)
            dst[i] = (byte)(src[i - 1] + 2 * src[i] + src[i + 1] + 2 >> 2);
        dst[size - 1] = src[size - 1];
    }

    internal static void FilterBilin32(HPtr<byte> dst, int v0, int v1, int size)
    {
        int diff = v1 - v0;
        int sum = (v0 << 5) + (1 << 5 - 1);
        for (int i = 0; i < size; i++)
        {
            dst[i] = (byte)(sum >> 5);
            sum += diff;
        }
    }

    internal static void PredHorAngle(HPtr<byte> dst, int stride, int size, int weight, HPtr<byte> src)
    {
        int sum = 0;
        for (int x = 0; x < size; x++)
        {
            int off = 0, frac = 0;
            sum += weight;
            off = (sum >> 5) + 32;
            frac = sum & 31;
            if (frac == 0)
            {
                for (int y = 0; y < size; y++)
                    dst[y * stride + x] = src[off + y];
            }
            else
            {
                for (int y = 0; y < size; y++)
                {
                    int a = src[off + y];
                    int b = src[off + y + 1];
                    dst[y * stride + x] = (byte)((32 - frac) * a + frac * b + 16 >> 5);
                }
            }
        }
    }

    internal static void PredVerAngle(HPtr<byte> dst, int stride, int size, int weight, HPtr<byte> src)
    {
        int sum = 0;
        for (int y = 0; y < size; y++)
        {
            int off = 0, frac = 0;
            sum += weight;
            off = (sum >> 5) + 32;
            frac = sum & 31;
            if (frac == 0)
                (dst + y * stride).CopyFrom(src + off, size);
            else
            {
                for (int x = 0; x < size; x++)
                {
                    int a = src[off + x];
                    int b = src[off + x + 1];
                    dst[y * stride + x] = (byte)((32 - frac) * a + frac * b + 16 >> 5);
                }
            }
        }
    }

    internal static int PredAngle(IntraPredContext p, HPtr<byte> dst, int stride, int size, int imode, int filter)
    {
        HPtr<byte> filtered1 = p.F1.H(), filtered2 = p.F2.H();

        if (size < 4 || size > 64 || (size & size - 1) != 0)
            return ErrInvalidData;

        if (imode == 0)
            PredPlane(p, dst, stride, size);
        else if (imode == 1)
            PredDc(p, dst, stride, size, filter);
        else if (imode <= 9)
        {
            int angWeight = Rv60IpredAngle[10 - imode];
            int addSize = size * angWeight + 31 >> 5;
            if (size <= 16)
            {
                int filteredSize = size + addSize;
                if (filteredSize < 1 || filteredSize > 64)
                    return ErrInvalidData;
                FilterWeak(filtered1 + 32, p.L.H(1), filteredSize);
            }
            else
            {
                if (addSize < 0 || addSize > 32)
                    return ErrInvalidData;
                FilterBilin32(filtered1 + 32, p.L[1], p.L[33], 32);
                FilterBilin32(filtered1 + 64, p.L[32], p.L[64], addSize);
            }
            PredHorAngle(dst, stride, size, angWeight, filtered1);
        }
        else if (imode == 10)
        {
            if (size <= 16)
                FilterWeak(filtered1 + 32, p.L.H(1), size);
            else
                FilterBilin32(filtered1 + 32, p.L[1], p.L[33], 32);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                    dst[y * stride + x] = filtered1[32 + y];
            }
            if (filter != 0)
            {
                int tl = p.T[0];
                for (int x = 0; x < size; x++)
                    dst[x] = ClipUInt8(dst[x] + (p.T[x + 1] - tl >> 1));
            }
        }
        else if (imode <= 17)
        {
            int angWeight = Rv60IpredAngle[imode - 10];
            int invAngle = Rv60IpredInvAngle[imode - 10];
            int addSize = size * angWeight + 31 >> 5;
            if (size <= 16)
            {
                (filtered1 + (32 - 1)).CopyFrom(p.L.H(), size + 1);
                (filtered2 + (32 - 1)).CopyFrom(p.T.H(), size + 1);
            }
            else
            {
                filtered1[31] = p.L[0];
                FilterBilin32(filtered1 + 32, p.L[0], p.L[32], 32);
                filtered2[31] = p.T[0];
                FilterBilin32(filtered2 + 32, p.T[0], p.T[32], 32);
            }
            if (addSize > 1)
            {
                int sum = 128;
                for (int i = 1; i < addSize; i++)
                {
                    sum += invAngle;
                    filtered1[32 - 1 - i] = filtered2[32 - 1 + (sum >> 8)];
                }
            }
            PredHorAngle(dst, stride, size, -angWeight, filtered1);
        }
        else if (imode <= 25)
        {
            int angWeight = Rv60IpredAngle[26 - imode];
            int invAngle = Rv60IpredInvAngle[26 - imode];
            int addSize = size * angWeight + 31 >> 5;
            if (size <= 16)
            {
                (filtered1 + (32 - 1)).CopyFrom(p.T.H(), size + 1);
                (filtered2 + (32 - 1)).CopyFrom(p.L.H(), size + 1);
            }
            else
            {
                filtered1[31] = p.T[0];
                FilterBilin32(filtered1 + 32, p.T[0], p.T[32], 32);
                filtered2[31] = p.L[0];
                FilterBilin32(filtered2 + 32, p.L[0], p.L[32], 32);
            }
            if (addSize > 1)
            {
                int sum = 128;
                for (int i = 1; i < addSize; i++)
                {
                    sum += invAngle;
                    filtered1[32 - 1 - i] = filtered2[32 - 1 + (sum >> 8)];
                }
            }
            PredVerAngle(dst, stride, size, -angWeight, filtered1);
        }
        else if (imode == 26)
        {
            if (size <= 16)
                FilterWeak(filtered1 + 32, p.T.H(1), size);
            else
                FilterBilin32(filtered1 + 32, p.T[1], p.T[33], 32);
            for (int i = 0; i < size; i++)
                (dst + i * stride).CopyFrom(filtered1 + 32, size);
            if (filter != 0)
            {
                int tl = p.L[0];
                for (int y = 0; y < size; y++)
                    dst[y * stride] = ClipUInt8(dst[y * stride] + (p.L[y + 1] - tl >> 1));
            }
        }
        else if (imode <= 34)
        {
            int angWeight = Rv60IpredAngle[imode - 26];
            int addSize = size * angWeight + 31 >> 5;
            if (size <= 16)
            {
                int filteredSize = size + addSize;
                if (filteredSize < 1 || filteredSize > 64)
                    return ErrInvalidData;
                FilterWeak(filtered1 + 32, p.T.H(1), filteredSize);
            }
            else
            {
                if (addSize < 0 || addSize > 32)
                    return ErrInvalidData;
                FilterBilin32(filtered1 + 32, p.T[1], p.T[33], 32);
                FilterBilin32(filtered1 + 64, p.T[32], p.T[64], addSize);
            }
            PredVerAngle(dst, stride, size, angWeight, filtered1);
        }
        else
            return ErrInvalidData;
        return 0;
    }

    internal static int PuIsIntra(HPtr<PUInfo> pu)
    {
        return pu.V.CuType == CU_INTRA ? 1 : 0;
    }

    internal static void UniqueListIntramodeAdd(UniqueListIntramode s, int cand)
    {
        if (s.Size == 3)
            return;
        for (int i = 0; i < s.Size; i++)
        {
            if (s.List[i] == cand)
                return;
        }
        s.List[s.Size++] = cand;
    }

    internal static void UniqueListMvinfoAdd(UniqueListMvinfo s, MVInfo cand)
    {
        if (s.Size == 4)
            return;
        for (int i = 0; i < s.Size; i++)
        {
            if (MviEq(s.List[i], cand) != 0)
                return;
        }
        s.List[s.Size++] = cand;
    }

    internal static int ReconstructIntra(RV60Context s, CUContext cu, int size, int sub)
    {
        int blkPos = 0, tlX = 0, tlY = 0;
        UniqueListIntramode ipmCand = s.Thread.Ipm;
        ipmCand.Size = 0;

        if (cu.Imode[0] == INTRAMODE_DC64)
            return 1;

        if (cu.Imode[0] == INTRAMODE_PLANE64)
            return 0;

        if (HasTopBlock(s, cu.Xpos, cu.Ypos, (sub & 1) * 4, 0, size) != 0)
        {
            HPtr<PUInfo> pu = s.PuInfo + (cu.PuPos - s.PuStride);
            if (PuIsIntra(pu) != 0)
                UniqueListIntramodeAdd(ipmCand, s.BlkInfo[cu.BlkPos - s.BlkStride + (sub & 1)].Imode);
        }

        blkPos = cu.BlkPos + (sub >> 1) * s.BlkStride + (sub & 1);

        if (HasLeftBlock(s, cu.Xpos, cu.Ypos, 0, (sub & 2) * 2, size) != 0)
        {
            HPtr<PUInfo> pu = s.PuInfo + (cu.PuPos - 1);
            if (PuIsIntra(pu) != 0)
                UniqueListIntramodeAdd(ipmCand, s.BlkInfo[blkPos - 1 - (sub & 1)].Imode);
        }

        tlX = (sub & 2) == 0 ? cu.Xpos + (sub & 1) * 4 : cu.Xpos;
        tlY = cu.Ypos + (sub & 2) * 4;
        if (tlX > 0 && tlY > 0)
        {
            HPtr<PUInfo> pu = default;
            switch (sub)
            {
                case 0:
                    pu = s.PuInfo + (cu.PuPos - s.PuStride - 1);
                    break;
                case 1:
                    pu = s.PuInfo + (cu.PuPos - s.PuStride);
                    break;
                default:
                    pu = s.PuInfo + (cu.PuPos - 1);
                    break;
            }
            if (PuIsIntra(pu) != 0)
            {
                if (sub != 3)
                    UniqueListIntramodeAdd(ipmCand, s.BlkInfo[blkPos - s.BlkStride - 1].Imode);
                else
                    UniqueListIntramodeAdd(ipmCand, s.BlkInfo[blkPos - s.BlkStride - 2].Imode);
            }
        }

        for (int i = 0; (ulong)i < 6UL / 1UL; i++)
            UniqueListIntramodeAdd(ipmCand, Rv60CandidateIntraAngles[i]);

        if (cu.Imode[sub] == INTRAMODE_INDEX)
            return ipmCand.List[cu.ImodeParam[sub]];

        if (cu.Imode[sub] == INTRAMODE_MODE)
        {
            int imode = cu.ImodeParam[sub];
            Sort3(ipmCand.List.H());
            for (int i = 0; i < 3; i++)
            {
                if (imode >= ipmCand.List[i])
                    imode++;
            }
            return imode;
        }

        return 0;
    }

    internal static int GetSkipMvIndex(int mvref)
    {
        switch (mvref)
        {
            case MVREF_SKIP1:
                return 1;
            case MVREF_SKIP2:
                return 2;
            case MVREF_SKIP3:
                return 3;
            default:
                return 0;
        }
    }

    internal static void AddIfValid(UniqueListMvinfo skipCand, Ptr<MVInfo> mvi)
    {
        if (mvi.V.Mvref != MVREF_NONE)
            UniqueListMvinfoAdd(skipCand, mvi[0]);
    }

    internal static void FillMvSkipCand(RV60Context s, CUContext cu, UniqueListMvinfo skipCand, int size)
    {
        int mvSize = size >> 2;

        if (cu.Xpos != 0)
            AddIfValid(skipCand, new Ptr<MVInfo>(ref s.BlkInfo[cu.BlkPos - 1].Mv));
        if (cu.Ypos != 0)
            AddIfValid(skipCand, new Ptr<MVInfo>(ref s.BlkInfo[cu.BlkPos - s.BlkStride].Mv));
        if (cu.Ypos != 0 && cu.Xpos + size < s.Awidth)
            AddIfValid(skipCand, new Ptr<MVInfo>(ref s.BlkInfo[cu.BlkPos - s.BlkStride + mvSize].Mv));
        if (cu.Xpos != 0 && cu.Ypos + size < s.Aheight)
            AddIfValid(skipCand, new Ptr<MVInfo>(ref s.BlkInfo[cu.BlkPos + s.BlkStride * mvSize - 1].Mv));
        if (cu.Xpos != 0)
            AddIfValid(skipCand, new Ptr<MVInfo>(ref s.BlkInfo[cu.BlkPos + s.BlkStride * (mvSize - 1) - 1].Mv));
        if (cu.Ypos != 0)
            AddIfValid(skipCand, new Ptr<MVInfo>(ref s.BlkInfo[cu.BlkPos - s.BlkStride + mvSize - 1].Mv));
        if (cu.Xpos != 0 && cu.Ypos != 0)
            AddIfValid(skipCand, new Ptr<MVInfo>(ref s.BlkInfo[cu.BlkPos - s.BlkStride - 1].Mv));

        for (int i = skipCand.Size; i < 4; i++)
            skipCand.List[i] = new MVInfo { Mvref = MVREF_REF0, FMv = new MV { X = 0, Y = 0 }, BMv = new MV { X = 0, Y = 0 } };
    }

    internal static void GetMvDimensions(Ptr<Dimensions> dim, int puType, int partNo, int size)
    {
        int mvSize = size >> 2;
        switch (puType)
        {
            case PU_FULL:
                dim.V.W = dim.V.H = mvSize;
                break;
            case PU_N2HOR:
                dim.V.W = mvSize;
                dim.V.H = mvSize >> 1;
                break;
            case PU_N2VER:
                dim.V.W = mvSize >> 1;
                dim.V.H = mvSize;
                break;
            case PU_QUARTERS:
                dim.V.W = dim.V.H = mvSize >> 1;
                break;
            case PU_N4HOR:
                dim.V.W = mvSize;
                dim.V.H = partNo == 0 ? mvSize >> 2 : 3 * mvSize >> 2;
                break;
            case PU_N34HOR:
                dim.V.W = mvSize;
                dim.V.H = partNo == 0 ? 3 * mvSize >> 2 : mvSize >> 2;
                break;
            case PU_N4VER:
                dim.V.W = partNo == 0 ? mvSize >> 2 : 3 * mvSize >> 2;
                dim.V.H = mvSize;
                break;
            case PU_N34VER:
                dim.V.W = partNo == 0 ? 3 * mvSize >> 2 : mvSize >> 2;
                dim.V.H = mvSize;
                break;
        }
    }

    internal static int HasHorSplit(int puType)
    {
        return puType == PU_N2HOR || puType == PU_N4HOR || puType == PU_N34HOR || puType == PU_QUARTERS ? 1 : 0;
    }

    internal static int HasVerSplit(int puType)
    {
        return puType == PU_N2VER || puType == PU_N4VER || puType == PU_N34VER || puType == PU_QUARTERS ? 1 : 0;
    }

    internal static int PuTypeNumParts(int puType)
    {
        switch (puType)
        {
            case PU_FULL:
                return 1;
            case PU_QUARTERS:
                return 4;
            default:
                return 2;
        }
    }

    internal static void GetNextMv(RV60Context s, Ptr<Dimensions> dim, int puType, int partNo, Ptr<int> mvPos, Ptr<int> mvX, Ptr<int> mvY)
    {
        if (puType == PU_QUARTERS)
        {
            if (partNo != 1)
            {
                mvPos[0] += dim.V.W;
                mvX[0] += dim.V.W;
            }
            else
            {
                mvPos[0] += dim.V.H * s.BlkStride - dim.V.W;
                mvX[0] -= dim.V.W;
                mvY[0] += dim.V.H;
            }
        }
        else if (HasHorSplit(puType) != 0)
        {
            mvPos[0] += dim.V.H * s.BlkStride;
            mvY[0] += dim.V.H;
        }
        else if (HasVerSplit(puType) != 0)
        {
            mvPos[0] += dim.V.W;
            mvX[0] += dim.V.W;
        }
    }

    internal static int MvIsRef0(int mvref)
    {
        return mvref == MVREF_REF0 || mvref == MVREF_REF0ANDBREF ? 1 : 0;
    }

    internal static int MvIsForward(int mvref)
    {
        return mvref == MVREF_REF0 || mvref == MVREF_REF1 || mvref == MVREF_REF0ANDBREF ? 1 : 0;
    }

    internal static int MvIsBackward(int mvref)
    {
        return mvref == MVREF_BREF || mvref == MVREF_REF0ANDBREF ? 1 : 0;
    }

    internal static int MvinfoMatchesForward(Ptr<MVInfo> a, HPtr<MVInfo> b)
    {
        return a.V.Mvref == b.V.Mvref || (MvIsRef0(a.V.Mvref) != 0 && MvIsRef0(b.V.Mvref) != 0) ? 1 : 0;
    }

    internal static int MvinfoMatchesBackward(Ptr<MVInfo> a, HPtr<MVInfo> b)
    {
        return MvIsBackward(a.V.Mvref) != 0 && MvIsBackward(b.V.Mvref) != 0 ? 1 : 0;
    }

    internal static int MvinfoIsDeblockCand(Ptr<MVInfo> a, Ptr<MVInfo> b)
    {
        int diff = 0;

        if (a.V.Mvref != b.V.Mvref)
            return 1;

        diff = 0;
        if (MvIsForward(a.V.Mvref) != 0)
        {
            int dx = a.V.FMv.X - b.V.FMv.X;
            int dy = a.V.FMv.Y - b.V.FMv.Y;
            diff += Abs(dx) + Abs(dy);
        }
        if (MvIsBackward(a.V.Mvref) != 0)
        {
            int dx = a.V.BMv.X - b.V.BMv.X;
            int dy = a.V.BMv.Y - b.V.BMv.Y;
            diff += Abs(dx) + Abs(dy);
        }
        return diff > 4 ? 1 : 0;
    }

    internal static void MvPred(Ptr<MV> ret, MV a, MV b, MV c)
    {
        if (a.X < b.X)
        {
            if (b.X < c.X)
                ret.V.X = b.X;
            else
                ret.V.X = (short)(a.X < c.X ? c.X : a.X);
        }
        else if (b.X < c.X)
            ret.V.X = (short)(a.X < c.X ? a.X : c.X);
        else
            ret.V.X = b.X;
        if (a.Y < b.Y)
        {
            if (b.Y < c.Y)
                ret.V.Y = b.Y;
            else
                ret.V.Y = (short)(a.Y < c.Y ? c.Y : a.Y);
        }
        else if (b.Y < c.Y)
            ret.V.Y = (short)(a.Y < c.Y ? a.Y : c.Y);
        else
            ret.V.Y = b.Y;
    }

    internal static void PredictMv(RV60Context s, Ptr<MVInfo> dst, int mvX, int mvY, int mvW, HPtr<MVInfo> src)
    {
        int mvPos = mvY * s.BlkStride + mvX;
        MV fMv = default, bMv = default;

        dst.V.Mvref = src.V.Mvref;

        if (MvIsForward(src.V.Mvref) != 0)
        {
            Span<MV> cand = [new MV { X = 0 }, default, default];
            int candSize = 0;
            if (mvX > 0)
            {
                Ptr<MVInfo> mv = new Ptr<MVInfo>(ref s.BlkInfo[mvPos - 1].Mv);
                if (MvinfoMatchesForward(mv, src) != 0)
                    cand[candSize++] = mv.V.FMv;
            }
            if (mvY > 0)
            {
                Ptr<MVInfo> mv = new Ptr<MVInfo>(ref s.BlkInfo[mvPos - s.BlkStride].Mv);
                if (MvinfoMatchesForward(mv, src) != 0)
                    cand[candSize++] = mv.V.FMv;
            }
            if (HasTopBlock(s, mvX << 2, mvY << 2, mvW << 2, 0, 4) != 0)
            {
                Ptr<MVInfo> mv = new Ptr<MVInfo>(ref s.BlkInfo[mvPos - s.BlkStride + mvW].Mv);
                if (MvinfoMatchesForward(mv, src) != 0)
                    cand[candSize++] = mv.V.FMv;
            }

            switch (candSize)
            {
                case 1:
                    fMv.X = cand[0].X;
                    fMv.Y = cand[0].Y;
                    break;
                case 2:
                    fMv.X = (short)(cand[0].X + cand[1].X >> 1);
                    fMv.Y = (short)(cand[0].Y + cand[1].Y >> 1);
                    break;
                case 3:
                    MvPred(new Ptr<MV>(ref fMv), cand[0], cand[1], cand[2]);
                    break;
                default:
                    fMv = new MV { X = 0, Y = 0 };
                    break;
            }
        }
        else
            fMv = new MV { X = 0, Y = 0 };

        dst.V.FMv.X = (short)(src.V.FMv.X + fMv.X);
        dst.V.FMv.Y = (short)(src.V.FMv.Y + fMv.Y);

        if (MvIsBackward(src.V.Mvref) != 0)
        {
            Span<MV> cand = [new MV { X = 0 }, default, default];
            int candSize = 0;
            if (mvX > 0)
            {
                Ptr<MVInfo> mv = new Ptr<MVInfo>(ref s.BlkInfo[mvPos - 1].Mv);
                if (MvinfoMatchesBackward(mv, src) != 0)
                    cand[candSize++] = mv.V.BMv;
            }
            if (mvY > 0)
            {
                Ptr<MVInfo> mv = new Ptr<MVInfo>(ref s.BlkInfo[mvPos - s.BlkStride].Mv);
                if (MvinfoMatchesBackward(mv, src) != 0)
                    cand[candSize++] = mv.V.BMv;
            }
            if (HasTopBlock(s, mvX << 2, mvY << 2, mvW << 2, 0, 4) != 0)
            {
                Ptr<MVInfo> mv = new Ptr<MVInfo>(ref s.BlkInfo[mvPos - s.BlkStride + mvW].Mv);
                if (MvinfoMatchesBackward(mv, src) != 0)
                    cand[candSize++] = mv.V.BMv;
            }

            switch (candSize)
            {
                case 1:
                    bMv.X = cand[0].X;
                    bMv.Y = cand[0].Y;
                    break;
                case 2:
                    bMv.X = (short)(cand[0].X + cand[1].X >> 1);
                    bMv.Y = (short)(cand[0].Y + cand[1].Y >> 1);
                    break;
                case 3:
                    MvPred(new Ptr<MV>(ref bMv), cand[0], cand[1], cand[2]);
                    break;
                default:
                    bMv = new MV { X = 0, Y = 0 };
                    break;
            }
        }
        else
            bMv = new MV { X = 0, Y = 0 };

        dst.V.BMv.X = (short)(src.V.BMv.X + bMv.X);
        dst.V.BMv.Y = (short)(src.V.BMv.Y + bMv.Y);
    }

    internal static void Reconstruct(RV60Context s, CUContext cu, int size)
    {
        int puSize = size >> 3;
        PUInfo pui = default;
        int imode = 0, mvX = 0, mvY = 0, mvPos = 0, count = 0, mvSize = 0;
        UniqueListMvinfo skipCand = s.Thread.Skip;
        Dimensions dim = default;
        MVInfo mv = default;

        pui.CuType = cu.CuType;
        pui.PuType = cu.PuType;

        if (cu.CuType == CU_INTRA && cu.PuType == PU_QUARTERS)
        {
            s.PuInfo[cu.PuPos] = pui;
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                    s.BlkInfo[cu.BlkPos + y * s.BlkStride + x].Imode = ReconstructIntra(s, cu, 4, y * 2 + x);
            }
            return;
        }

        switch (cu.CuType)
        {
            case CU_INTRA:
                imode = ReconstructIntra(s, cu, size, 0);
                for (int y = 0; y < size >> 2; y++)
                {
                    for (int x = 0; x < size >> 2; x++)
                        s.BlkInfo[cu.BlkPos + y * s.BlkStride + x].Imode = imode;
                }
                break;
            case CU_INTER_MV:
                mvX = cu.Xpos >> 2;
                mvY = cu.Ypos >> 2;
                mvPos = cu.BlkPos;
                count = PuTypeNumParts(cu.PuType);
                for (int partNo = 0; partNo < count; partNo++)
                {
                    MVInfo mv2 = default;
                    GetMvDimensions(new Ptr<Dimensions>(ref dim), cu.PuType, partNo, size);
                    PredictMv(s, new Ptr<MVInfo>(ref mv2), mvX, mvY, dim.W, cu.Mv.H(partNo));
                    for (int y = 0; y < dim.H; y++)
                    {
                        for (int x = 0; x < dim.W; x++)
                            s.BlkInfo[mvPos + y * s.BlkStride + x].Mv = mv2;
                    }
                    GetNextMv(s, new Ptr<Dimensions>(ref dim), cu.PuType, partNo, new Ptr<int>(ref mvPos), new Ptr<int>(ref mvX), new Ptr<int>(ref mvY));
                }
                break;
            default:
                skipCand.Size = 0;
                FillMvSkipCand(s, cu, skipCand, size);
                mv = skipCand.List[GetSkipMvIndex(cu.Mv[0].Mvref)];
                mvSize = size >> 2;
                for (int y = 0; y < mvSize; y++)
                {
                    for (int x = 0; x < mvSize; x++)
                        s.BlkInfo[cu.BlkPos + y * s.BlkStride + x].Mv = mv;
                }
                break;
        }

        for (int y = 0; y < puSize; y++)
        {
            for (int x = 0; x < puSize; x++)
                s.PuInfo[cu.PuPos + y * s.PuStride + x] = pui;
        }
    }

    internal static void ReadMv(BitCtx gb, Ptr<MV> mv)
    {
        mv.V.X = (short)GetInterleavedSeGolomb(gb);
        mv.V.Y = (short)GetInterleavedSeGolomb(gb);
    }

    internal static void ReadMvInfo(RV60Context s, BitCtx gb, HPtr<MVInfo> mvinfo, int size, int puType)
    {
        if (s.PictType != AV_PICTURE_TYPE_B)
        {
            if (s.TwoFRefs != 0 && GetBits1(gb) != 0)
                mvinfo.V.Mvref = MVREF_REF1;
            else
                mvinfo.V.Mvref = MVREF_REF0;
            ReadMv(gb, new Ptr<MV>(ref mvinfo.V.FMv));
            mvinfo.V.BMv.X = mvinfo.V.BMv.Y = 0;
        }
        else
        {
            if ((size <= 8 && (size != 8 || puType != PU_FULL)) || GetBits1(gb) != 0)
            {
                if (GetBits1(gb) == 0)
                {
                    mvinfo.V.Mvref = MVREF_REF0;
                    ReadMv(gb, new Ptr<MV>(ref mvinfo.V.FMv));
                    mvinfo.V.BMv.X = mvinfo.V.BMv.Y = 0;
                }
                else
                {
                    mvinfo.V.Mvref = MVREF_BREF;
                    mvinfo.V.FMv.X = mvinfo.V.FMv.Y = 0;
                    ReadMv(gb, new Ptr<MV>(ref mvinfo.V.BMv));
                }
            }
            else
            {
                mvinfo.V.Mvref = MVREF_REF0ANDBREF;
                ReadMv(gb, new Ptr<MV>(ref mvinfo.V.FMv));
                ReadMv(gb, new Ptr<MV>(ref mvinfo.V.BMv));
            }
        }
    }

    internal static int CheckPos(int x, int y, int cw, int ch, int w, int h, int dx, int dy, int e0, int e1, int e2, int e3)
    {
        int x2 = x + dx;
        int y2 = y + dy;
        return x2 - e0 >= 0 && x2 + cw + e1 <= w && y2 - e2 >= 0 && y2 + ch + e3 <= h ? 1 : 0;
    }

    internal static void Mc(RV60Context s, HPtr<HPtr<byte>> frameData, HPtr<int> frameLinesize, MpvFrame @ref, int x, int y, int w, int h, MV mv, int avg)
    {
        {
            int off = avg == 0 ? y * frameLinesize[0] + x : 0;
            int fw = s.Awidth;
            int fh = s.Aheight;
            int dx = mv.X >> 2;
            int cx = mv.X & 3;
            int dy = mv.Y >> 2;
            int cy = mv.Y & 3;

            if (CheckPos(x, y, w, h, fw, fh, dx, dy, Rv60Edge1[cx], Rv60Edge2[cx], Rv60Edge1[cy], Rv60Edge2[cy]) != 0)
                LumaMc(frameData[0] + off, frameLinesize[0], @ref.Data[0] + ((y + dy) * @ref.Linesize[0] + x + dx), @ref.Linesize[0], w, h, cx, cy);
            else
            {
                HPtr<byte> buf = s.Thread.Mcbuf.H();
                int xoff = x + dx - 2;
                int yoff = y + dy - 2;
                EmuEdge(buf, @ref.Data[0] + (yoff * @ref.Linesize[0] + xoff), 70, @ref.Linesize[0], w + 5, h + 5, xoff, yoff, fw, fh);

                LumaMc(frameData[0] + off, frameLinesize[0], buf + (140 + 2), 70, w, h, cx, cy);
            }
        }
        {
            int fw = s.Awidth >> 1;
            int fh = s.Aheight >> 1;
            int mvx = mv.X / 2;
            int mvy = mv.Y / 2;
            int dx = mvx >> 2;
            int cx = mvx & 3;
            int dy = mvy >> 2;
            int cy = mvy & 3;
            int cw = w >> 1;
            int ch = h >> 1;

            for (int plane = 1; plane < 3; plane++)
            {
                int off = avg == 0 ? (y >> 1) * frameLinesize[plane] + (x >> 1) : 0;
                if (CheckPos(x >> 1, y >> 1, cw, ch, fw, fh, dx, dy, 0, 1, 0, 1) != 0)
                    ChromaMc(frameData[plane] + off, frameLinesize[plane], @ref.Data[plane] + (((y >> 1) + dy) * @ref.Linesize[plane] + (x >> 1) + dx), @ref.Linesize[plane], cw, ch, cx, cy);
                else
                {
                    HPtr<byte> buf = s.Thread.Mcbuf.H();
                    EmuEdge(buf, @ref.Data[plane] + (((y >> 1) + dy) * @ref.Linesize[plane] + (x >> 1) + dx), 40, @ref.Linesize[plane], cw + 1, ch + 1, (x >> 1) + dx, (y >> 1) + dy, fw, fh);
                    ChromaMc(frameData[plane] + off, frameLinesize[plane], buf, 40, cw, ch, cx, cy);
                }
            }
        }
    }

    internal static void Avg(MpvFrame frame, HPtr<HPtr<byte>> prevFrameData, HPtr<int> prevFrameLinesize, int x, int y, int w, int h)
    {
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane == 0 ? 0 : 1;
            AvgPlane(frame.Data[plane] + ((y >> shift) * frame.Linesize[plane] + (x >> shift)), frame.Linesize[plane], prevFrameData[plane], prevFrameLinesize[plane], w >> shift, h >> shift);
        }
    }

    internal static int GetC4x4Set(int qp, int isIntra)
    {
        if (isIntra != 0)
            return Rv60QpToIdx[qp + 32];
        else
            return Rv60QpToIdx[qp];
    }

    internal static int Quant(int v, int q)
    {
        return v * q + 8 >> 4;
    }

    internal static int DecodeCoeff(BitCtx gb, CoeffVLCs vlcs, int inval, int val)
    {
        int escSym = 0;

        if (inval != val)
            return inval != 0 && GetBits1(gb) != 0 ? -inval : inval;

        escSym = GetVlc2(gb, vlcs.Esc, 9, 2);
        if (escSym > 23)
        {
            int escBits = escSym - 23;
            val += (int)((uint)(1 << escBits) + GetBits(gb, escBits) + 22u);
        }
        else
            val += escSym;

        return GetBits1(gb) != 0 ? -val : val;
    }

    internal static void Decode2x2Dc(BitCtx gb, CoeffVLCs vlcs, HPtr<short> coeffs, int stride, int block2, int dsc, int qDc, int qAc)
    {
        HPtr<byte> lx = default;
        if (dsc == 0)
            return;

        lx = Rv60DscToLx.H((dsc - 1) * 4);

        coeffs[0] = (short)Quant(DecodeCoeff(gb, vlcs, lx[0], 3), qDc);
        if (block2 == 0)
        {
            coeffs[1] = (short)Quant(DecodeCoeff(gb, vlcs, lx[1], 2), qAc);
            coeffs[stride] = (short)Quant(DecodeCoeff(gb, vlcs, lx[2], 2), qAc);
        }
        else
        {
            coeffs[stride] = (short)Quant(DecodeCoeff(gb, vlcs, lx[1], 2), qAc);
            coeffs[1] = (short)Quant(DecodeCoeff(gb, vlcs, lx[2], 2), qAc);
        }
        coeffs[stride + 1] = (short)Quant(DecodeCoeff(gb, vlcs, lx[3], 2), qAc);
    }

    internal static void Decode2x2(BitCtx gb, CoeffVLCs vlcs, HPtr<short> coeffs, int stride, int block2, int dsc, int qAc)
    {
        HPtr<byte> lx = default;
        if (dsc == 0)
            return;

        lx = Rv60DscToLx.H((dsc - 1) * 4);

        coeffs[0] = (short)Quant(DecodeCoeff(gb, vlcs, lx[0], 3), qAc);
        if (block2 == 0)
        {
            coeffs[1] = (short)Quant(DecodeCoeff(gb, vlcs, lx[1], 2), qAc);
            coeffs[stride] = (short)Quant(DecodeCoeff(gb, vlcs, lx[2], 2), qAc);
        }
        else
        {
            coeffs[stride] = (short)Quant(DecodeCoeff(gb, vlcs, lx[1], 2), qAc);
            coeffs[1] = (short)Quant(DecodeCoeff(gb, vlcs, lx[2], 2), qAc);
        }
        coeffs[stride + 1] = (short)Quant(DecodeCoeff(gb, vlcs, lx[3], 2), qAc);
    }

    internal static void Decode4x4BlockDc(BitCtx gb, CoeffVLCs vlcs, int isLuma, HPtr<short> coeffs, int stride, int qDc, int qAc)
    {
        int sym0 = GetVlc2(gb, vlcs.L0[(isLuma == 0 ? 1 : 0)], 9, 2);
        int grp0 = sym0 >> 3;

        if (grp0 != 0)
            Decode2x2Dc(gb, vlcs, coeffs, stride, 0, grp0, qDc, qAc);

        if ((sym0 & 4) != 0)
        {
            int grp = GetVlc2(gb, vlcs.L12[(isLuma == 0 ? 1 : 0)], 9, 2);
            Decode2x2(gb, vlcs, coeffs + 2, stride, 0, grp, qAc);
        }
        if ((sym0 & 2) != 0)
        {
            int grp = GetVlc2(gb, vlcs.L12[(isLuma == 0 ? 1 : 0)], 9, 2);
            Decode2x2(gb, vlcs, coeffs + 2 * stride, stride, 1, grp, qAc);
        }
        if ((sym0 & 1) != 0)
        {
            int grp = GetVlc2(gb, vlcs.L3[(isLuma == 0 ? 1 : 0)], 9, 2);
            Decode2x2(gb, vlcs, coeffs + (2 * stride + 2), stride, 0, grp, qAc);
        }
    }

    internal static void Decode4x4Block(BitCtx gb, CoeffVLCs vlcs, int isLuma, HPtr<short> coeffs, int stride, int qAc)
    {
        int sym0 = GetVlc2(gb, vlcs.L0[(isLuma == 0 ? 1 : 0)], 9, 2);
        int grp0 = sym0 >> 3;

        if (grp0 != 0)
            Decode2x2(gb, vlcs, coeffs, stride, 0, grp0, qAc);

        if ((sym0 & 4) != 0)
        {
            int grp = GetVlc2(gb, vlcs.L12[(isLuma == 0 ? 1 : 0)], 9, 2);
            Decode2x2(gb, vlcs, coeffs + 2, stride, 0, grp, qAc);
        }
        if ((sym0 & 2) != 0)
        {
            int grp = GetVlc2(gb, vlcs.L12[(isLuma == 0 ? 1 : 0)], 9, 2);
            Decode2x2(gb, vlcs, coeffs + 2 * stride, stride, 1, grp, qAc);
        }
        if ((sym0 & 1) != 0)
        {
            int grp = GetVlc2(gb, vlcs.L3[(isLuma == 0 ? 1 : 0)], 9, 2);
            Decode2x2(gb, vlcs, coeffs + (2 * stride + 2), stride, 0, grp, qAc);
        }
    }

    internal static void DecodeCu4x4in16x16(BitCtx gb, int isIntra, int qp, int selQp, HPtr<short> yCoeffs, HPtr<short> uCoeffs, HPtr<short> vCoeffs, int cbp)
    {
        int cbSet = GetC4x4Set(selQp, isIntra);
        CoeffVLCs vlc = CoeffVlcs(isIntra, cbSet);
        int qY = Rv60QuantsB[qp];
        int qCDc = Rv60QuantsB[Rv60ChromaQuantDc[qp]];
        int qCAc = Rv60QuantsB[Rv60ChromaQuantAc[qp]];

        yCoeffs.Clear(256);
        for (int i = 0; i < 16; i++)
        {
            if ((cbp >> i & 1) != 0)
                Decode4x4Block(gb, vlc, 1, yCoeffs + i * 16, 4, qY);
        }

        uCoeffs.Clear(64);
        for (int i = 0; i < 4; i++)
        {
            if ((cbp >> 16 + i & 1) != 0)
                Decode4x4BlockDc(gb, vlc, 0, uCoeffs + i * 16, 4, qCDc, qCAc);
        }

        vCoeffs.Clear(64);
        for (int i = 0; i < 4; i++)
        {
            if ((cbp >> 20 + i & 1) != 0)
                Decode4x4BlockDc(gb, vlc, 0, vCoeffs + i * 16, 4, qCDc, qCAc);
        }
    }

    internal static int DecodeCbp8(BitCtx gb, int subset, int qp)
    {
        int cbSet = Rv60QpToIdx[qp];
        return GetVlc2(gb, CbpVlc(cbSet, 0, subset), 9, 2);
    }

    internal static void DecodeCu8x8(BitCtx gb, int isIntra, int qp, int selQp, HPtr<short> yCoeffs, HPtr<short> uCoeffs, HPtr<short> vCoeffs, int ccbp, int mode4x4)
    {
        int cbSet = GetC4x4Set(selQp, isIntra);
        CoeffVLCs vlc = CoeffVlcs(isIntra, cbSet);
        int qY = Rv60QuantsB[qp];
        int qCDc = Rv60QuantsB[Rv60ChromaQuantDc[qp]];
        int qCAc = Rv60QuantsB[Rv60ChromaQuantAc[qp]];

        yCoeffs.Clear(64);
        for (int i = 0; i < 4; i++)
        {
            if ((ccbp >> i & 1) != 0)
            {
                int offset = 0, stride = 0;
                if (mode4x4 != 0)
                {
                    offset = i * 16;
                    stride = 4;
                }
                else
                {
                    offset = (i & 1) * 4 + (i & 2) * 2 * 8;
                    stride = 8;
                }
                Decode4x4Block(gb, vlc, 1, yCoeffs + offset, stride, qY);
            }
        }

        if ((ccbp >> 4 & 1) != 0)
        {
            uCoeffs.Clear(16);
            Decode4x4BlockDc(gb, vlc, 0, uCoeffs, 4, qCDc, qCAc);
        }

        if ((ccbp >> 5 & 1) != 0)
        {
            vCoeffs.Clear(16);
            Decode4x4BlockDc(gb, vlc, 0, vCoeffs, 4, qCDc, qCAc);
        }
    }

    internal static void DecodeCu16x16(BitCtx gb, int isIntra, int qp, int selQp, HPtr<short> yCoeffs, HPtr<short> uCoeffs, HPtr<short> vCoeffs, int ccbp)
    {
        int cbSet = GetC4x4Set(selQp, isIntra);
        CoeffVLCs vlc = CoeffVlcs(isIntra, cbSet);
        int qY = Rv60QuantsB[qp];
        int qCDc = Rv60QuantsB[Rv60ChromaQuantDc[qp]];
        int qCAc = Rv60QuantsB[Rv60ChromaQuantAc[qp]];

        yCoeffs.Clear(256);
        for (int i = 0; i < 16; i++)
        {
            if ((ccbp >> i & 1) != 0)
            {
                int off = (i & 3) * 4 + (i >> 2) * 4 * 16;
                Decode4x4Block(gb, vlc, 1, yCoeffs + off, 16, qY);
            }
        }

        uCoeffs.Clear(64);
        for (int i = 0; i < 4; i++)
        {
            if ((ccbp >> 16 + i & 1) != 0)
            {
                int off = (i & 1) * 4 + (i & 2) * 2 * 8;
                if (i == 0)
                    Decode4x4BlockDc(gb, vlc, 0, uCoeffs + off, 8, qCDc, qCAc);
                else
                    Decode4x4Block(gb, vlc, 0, uCoeffs + off, 8, qCAc);
            }
        }

        vCoeffs.Clear(64);
        for (int i = 0; i < 4; i++)
        {
            if ((ccbp >> 20 + i & 1) != 0)
            {
                int off = (i & 1) * 4 + (i & 2) * 2 * 8;
                if (i == 0)
                    Decode4x4BlockDc(gb, vlc, 0, vCoeffs + off, 8, qCDc, qCAc);
                else
                    Decode4x4Block(gb, vlc, 0, vCoeffs + off, 8, qCAc);
            }
        }
    }

    internal static int DecodeSuperCbp(BitCtx gb, int set, int subset)
    {
        int sym0 = GetVlc2(gb, CbpVlc(set, subset, 0), 9, 2);
        int sym1 = GetVlc2(gb, CbpVlc(set, subset, 1), 9, 2);
        int sym2 = GetVlc2(gb, CbpVlc(set, subset, 2), 9, 2);
        int sym3 = GetVlc2(gb, CbpVlc(set, subset, 3), 9, 2);
        return 0 + ((sym0 & 3) << 0) + ((sym0 & 12) << 2) + ((sym0 & 16) << 12) + ((sym0 & 32) << 15) + ((sym1 & 3) << 2) + ((sym1 & 12) << 4) + ((sym1 & 16) << 13) + ((sym1 & 32) << 16) + ((sym2 & 3) << 8) + ((sym2 & 12) << 10) + ((sym2 & 16) << 14) + ((sym2 & 32) << 17) + ((sym3 & 3) << 10) + ((sym3 & 12) << 12) + ((sym3 & 16) << 15) + ((sym3 & 32) << 18);
    }

    internal static int DecodeCbp16(BitCtx gb, int subset, int qp)
    {
        int cbSet = Rv60QpToIdx[qp];
        return DecodeSuperCbp(gb, cbSet, subset);
    }

    internal static int DecodeCuR(RV60Context s, MpvFrame frame, ThreadContext thread, BitCtx gb, int xpos, int ypos, int logSize, int qp, int selQp)
    {
        int size = 1 << logSize;
        bool split = false;
        int ret = 0, ttype = 0, count = 0, isIntra = 0, cuPos = 0, subset = 0, cbp8 = 0, imode = 0;
        bool splitI4x4 = false;
        int numClusters = 0, clCbp = 0, superCbp = 0, mvX = 0, mvY = 0, mvPos = 0;
        HPtr<short> yCoeffs = thread.Coeffs.H(), uCoeffs = thread.Coeffs.H(256), vCoeffs = thread.Coeffs.H(320);
        CUContext cu = s.Cu;

        if (xpos >= s.Awidth || ypos >= s.Aheight)
            return 0;

        split = xpos + size > s.Awidth || ypos + size > s.Aheight || (size > 8 && GetBits1(gb) != 0);
        thread.CuSplit[thread.CuSplitPos++] = (byte)(split ? 1 : 0);
        if (split)
        {
            size >>= 1;
            logSize -= 1;
            if ((ret = DecodeCuR(s, frame, thread, gb, xpos, ypos, logSize, qp, selQp)) < 0 || (ret = DecodeCuR(s, frame, thread, gb, xpos + size, ypos, logSize, qp, selQp)) < 0 || (ret = DecodeCuR(s, frame, thread, gb, xpos, ypos + size, logSize, qp, selQp)) < 0 || (ret = DecodeCuR(s, frame, thread, gb, xpos + size, ypos + size, logSize, qp, selQp)) < 0)
                return ret;
            return 0;
        }

        cu.Xpos = xpos;
        cu.Ypos = ypos;
        cu.PuPos = (xpos >> 3) + (ypos >> 3) * s.PuStride;
        cu.BlkPos = (xpos >> 2) + (ypos >> 2) * s.BlkStride;
        cu.CuType = (int)(s.PictType != AV_PICTURE_TYPE_I ? GetBits(gb, 2) : (uint)CU_INTRA);

        switch (cu.CuType)
        {
            case CU_INTRA:
                cu.PuType = size == 8 && GetBits1(gb) != 0 ? PU_QUARTERS : PU_FULL;
                if (cu.PuType == PU_QUARTERS)
                {
                    for (int i = 0; i < 4; i++)
                        cu.Imode[i] = ReadIntraMode(gb, cu.ImodeParam.H(i));
                }
                else if (size <= 32)
                    cu.Imode[0] = ReadIntraMode(gb, cu.ImodeParam.H());
                else
                    cu.Imode[0] = GetBits1(gb) != 0 ? INTRAMODE_PLANE64 : INTRAMODE_DC64;
                break;
            case CU_INTER_MV:
                cu.PuType = (int)GetBits(gb, size == 8 ? 2 : 3);
                count = PuTypeNumParts(cu.PuType);
                for (int i = 0; i < count; i++)
                    ReadMvInfo(s, gb, cu.Mv.H(i), size, cu.PuType);
                break;
            default:
                cu.PuType = PU_FULL;
                cu.Mv[0].Mvref = SkipMvRef[GetUnary(gb, 0, 3)];
                break;
        }

        Reconstruct(s, cu, size);

        splitI4x4 = cu.CuType == CU_INTRA && size == 8 && cu.PuType == PU_QUARTERS;

        switch (cu.CuType)
        {
            case CU_INTRA:
                imode = s.BlkInfo[cu.BlkPos].Imode;
                if (!splitI4x4)
                {
                    int off = ypos * frame.Linesize[0] + xpos;
                    PopulateIpred(s, cu, frame.Data[0], frame.Linesize[0], 0, 0, size, 1);
                    if (PredAngle(cu.Ipred, frame.Data[0] + off, frame.Linesize[0], size, imode, 1) < 0)
                        return ErrInvalidData;
                }
                for (int plane = 1; plane < 3; plane++)
                {
                    int off = (ypos >> 1) * frame.Linesize[plane] + (xpos >> 1);
                    PopulateIpred(s, cu, frame.Data[plane], frame.Linesize[plane], 0, 0, size >> 1, 0);
                    if (PredAngle(cu.Ipred, frame.Data[plane] + off, frame.Linesize[plane], size >> 1, imode, 0) < 0)
                        return ErrInvalidData;
                }
                break;
            default:
                mvX = xpos >> 2;
                mvY = ypos >> 2;
                mvPos = mvY * s.BlkStride + mvX;
                count = PuTypeNumParts(cu.PuType);
                for (int partNo = 0; partNo < count; partNo++)
                {
                    MVInfo mv = default;
                    Dimensions dim = default;
                    int bw = 0, bh = 0, bx = 0, by = 0;

                    mv = s.BlkInfo[mvPos].Mv;
                    GetMvDimensions(new Ptr<Dimensions>(ref dim), cu.PuType, partNo, size);
                    bw = dim.W << 2;
                    bh = dim.H << 2;
                    bx = mvX << 2;
                    by = mvY << 2;

                    if ((mv.Mvref & 2) == 0)
                    {
                        if (s.LastFrame[1].Data[0].IsNull)
                            return ErrInvalidData;
                    }
                    if ((mv.Mvref & 6) != 0)
                    {
                        if (s.LastFrame[2].Data[0].IsNull)
                            return ErrInvalidData;
                    }

                    switch (mv.Mvref)
                    {
                        case MVREF_REF0:
                            Mc(s, frame.Data.H(), frame.Linesize.H(), s.LastFrame[1], bx, by, bw, bh, mv.FMv, 0);
                            break;
                        case MVREF_REF1:
                            Mc(s, frame.Data.H(), frame.Linesize.H(), s.LastFrame[2], bx, by, bw, bh, mv.FMv, 0);
                            break;
                        case MVREF_BREF:
                            Mc(s, frame.Data.H(), frame.Linesize.H(), s.LastFrame[2], bx, by, bw, bh, mv.BMv, 0);
                            break;
                        case MVREF_REF0ANDBREF:
                            Mc(s, frame.Data.H(), frame.Linesize.H(), s.LastFrame[1], bx, by, bw, bh, mv.FMv, 0);
                            Mc(s, thread.AvgData.H(), thread.AvgLinesize.H(), s.LastFrame[2], bx, by, bw, bh, mv.BMv, 1);
                            Avg(frame, thread.AvgData.H(), thread.AvgLinesize.H(), bx, by, bw, bh);
                            break;
                        default:
                            break;
                    }
                    GetNextMv(s, new Ptr<Dimensions>(ref dim), cu.PuType, partNo, new Ptr<int>(ref mvPos), new Ptr<int>(ref mvX), new Ptr<int>(ref mvY));
                }
                break;
        }

        if (cu.CuType == CU_SKIP)
            ttype = TRANSFORM_NONE;
        else if (size >= 32)
            ttype = TRANSFORM_16X16;
        else if (size == 16)
            ttype = cu.CuType == CU_INTRA || cu.PuType == PU_FULL ? TRANSFORM_16X16 : TRANSFORM_4X4;
        else
            ttype = cu.PuType == PU_FULL ? TRANSFORM_8X8 : TRANSFORM_4X4;

        isIntra = cu.CuType == CU_INTRA ? 1 : 0;
        if (qp >= 32)
            return ErrInvalidData;
        cuPos = ((xpos & 63) >> 3) + ((ypos & 63) >> 3) * 8;

        switch (ttype)
        {
            case TRANSFORM_4X4:
                subset = isIntra != 0 ? 0 : 2;
                if (size == 16)
                {
                    int cbp16 = GetBits1(gb) != 0 ? DecodeCbp16(gb, subset, selQp) : 0;
                    if (cbp16 != 0)
                    {
                        DecodeCu4x4in16x16(gb, isIntra, qp, selQp, yCoeffs, uCoeffs, vCoeffs, cbp16);
                        for (int y = 0; y < 4; y++)
                        {
                            for (int x = 0; x < 4; x++)
                            {
                                int i = y * 4 + x;
                                if ((cbp16 >> i & 1) != 0)
                                {
                                    int off = (ypos + y * 4) * frame.Linesize[0] + xpos + x * 4;
                                    Rv60Idct4x4Add(yCoeffs + i * 16, frame.Data[0] + off, frame.Linesize[0]);
                                    thread.CodedBlk[cuPos + y / 2 * 8 + x / 2] = 1;
                                }
                            }
                        }
                        for (int y = 0; y < 2; y++)
                        {
                            for (int x = 0; x < 2; x++)
                            {
                                int i = y * 2 + x;
                                int xoff = (xpos >> 1) + x * 4;
                                int yoff = (ypos >> 1) + y * 4;
                                if ((cbp16 >> 16 + i & 1) != 0)
                                {
                                    int off = yoff * frame.Linesize[1] + xoff;
                                    Rv60Idct4x4Add(uCoeffs + i * 16, frame.Data[1] + off, frame.Linesize[1]);
                                    thread.CodedBlk[cuPos + y * 8 + x] = 1;
                                }
                                if ((cbp16 >> 20 + i & 1) != 0)
                                {
                                    int off = yoff * frame.Linesize[2] + xoff;
                                    Rv60Idct4x4Add(vCoeffs + i * 16, frame.Data[2] + off, frame.Linesize[2]);
                                    thread.CodedBlk[cuPos + y * 8 + x] = 1;
                                }
                            }
                        }
                    }
                }
                else
                {
                    cbp8 = DecodeCbp8(gb, subset, selQp);
                    if (cbp8 != 0)
                    {
                        thread.CodedBlk[cuPos] = 1;
                        DecodeCu8x8(gb, isIntra, qp, selQp, yCoeffs, uCoeffs, vCoeffs, cbp8, 1);
                    }
                    for (int i = 0; i < 4; i++)
                    {
                        int xoff = (i & 1) << 2;
                        int yoff = (i & 2) << 1;
                        if (splitI4x4)
                        {
                            int off = (ypos + yoff) * frame.Linesize[0] + xpos + xoff;
                            int imode2 = s.BlkInfo[cu.BlkPos + (i >> 1) * s.BlkStride + (i & 1)].Imode;
                            PopulateIpred(s, cu, frame.Data[0], frame.Linesize[0], xoff, yoff, 4, 1);
                            if (PredAngle(cu.Ipred, frame.Data[0] + off, frame.Linesize[0], 4, imode2, 1) < 0)
                                return ErrInvalidData;
                        }
                        if ((cbp8 >> i & 1) != 0)
                        {
                            int off = (ypos + yoff) * frame.Linesize[0] + xpos + xoff;
                            Rv60Idct4x4Add(yCoeffs + i * 16, frame.Data[0] + off, frame.Linesize[0]);
                        }
                    }
                    if ((cbp8 >> 4 & 1) != 0)
                    {
                        int off = (ypos >> 1) * frame.Linesize[1] + (xpos >> 1);
                        Rv60Idct4x4Add(uCoeffs, frame.Data[1] + off, frame.Linesize[1]);
                    }
                    if ((cbp8 >> 5 & 1) != 0)
                    {
                        int off = (ypos >> 1) * frame.Linesize[2] + (xpos >> 1);
                        Rv60Idct4x4Add(vCoeffs, frame.Data[2] + off, frame.Linesize[2]);
                    }
                }
                break;
            case TRANSFORM_8X8:
                subset = isIntra != 0 ? 1 : 3;
                cbp8 = DecodeCbp8(gb, subset, selQp);
                if (cbp8 != 0)
                {
                    thread.CodedBlk[cuPos] = 1;
                    DecodeCu8x8(gb, isIntra, qp, selQp, yCoeffs, uCoeffs, vCoeffs, cbp8, 0);
                    if ((cbp8 & 15) != 0)
                    {
                        int off = ypos * frame.Linesize[0] + xpos;
                        Rv60Idct8x8Add(yCoeffs, frame.Data[0] + off, frame.Linesize[0]);
                    }
                    if ((cbp8 >> 4 & 1) != 0)
                    {
                        int off = (ypos >> 1) * frame.Linesize[1] + (xpos >> 1);
                        Rv60Idct4x4Add(uCoeffs, frame.Data[1] + off, frame.Linesize[1]);
                    }
                    if ((cbp8 >> 5 & 1) != 0)
                    {
                        int off = (ypos >> 1) * frame.Linesize[2] + (xpos >> 1);
                        Rv60Idct4x4Add(vCoeffs, frame.Data[2] + off, frame.Linesize[2]);
                    }
                }
                break;
            case TRANSFORM_16X16:
                subset = isIntra != 0 ? 1 : 3;
                numClusters = size >> 4;
                clCbp = (int)GetBits(gb, numClusters * numClusters);
                for (int y = 0; y < numClusters; y++)
                {
                    for (int x = 0; x < numClusters; x++)
                    {
                        if ((clCbp >> y * numClusters + x & 1) == 0)
                            continue;
                        thread.CodedBlk[cuPos + y * 2 * 8 + x * 2 + 0] = 1;
                        thread.CodedBlk[cuPos + y * 2 * 8 + x * 2 + 1] = 1;
                        thread.CodedBlk[cuPos + y * 2 * 8 + x * 2 + 8] = 1;
                        thread.CodedBlk[cuPos + y * 2 * 8 + x * 2 + 9] = 1;
                        superCbp = DecodeCbp16(gb, subset, selQp);
                        if (superCbp != 0)
                        {
                            DecodeCu16x16(gb, isIntra, qp, selQp, yCoeffs, uCoeffs, vCoeffs, superCbp);
                            if ((superCbp & 65535) != 0)
                            {
                                int off = (ypos + y * 16) * frame.Linesize[0] + xpos + x * 16;
                                Rv60Idct16x16Add(yCoeffs, frame.Data[0] + off, frame.Linesize[0]);
                            }
                            if ((superCbp >> 16 & 15) != 0)
                            {
                                int off = ((ypos >> 1) + y * 8) * frame.Linesize[1] + (xpos >> 1) + x * 8;
                                Rv60Idct8x8Add(uCoeffs, frame.Data[1] + off, frame.Linesize[1]);
                            }
                            if ((superCbp >> 20 & 15) != 0)
                            {
                                int off = ((ypos >> 1) + y * 8) * frame.Linesize[2] + (xpos >> 1) + x * 8;
                                Rv60Idct8x8Add(vCoeffs, frame.Data[2] + off, frame.Linesize[2]);
                            }
                        }
                    }
                }
                break;
        }

        return 0;
    }

    internal static int DeblockGetPos(RV60Context s, int xpos, int ypos)
    {
        return (ypos >> 2) * s.DblkStride + (xpos >> 2);
    }

    internal static void DeblockSetStrength(RV60Context s, int xpos, int ypos, int size, int q, int strength)
    {
        int pos = DeblockGetPos(s, xpos, ypos);
        int dsize = size >> 2;
        int dval = (q << 2) + strength;

        for (int x = 0; x < dsize; x++)
        {
            s.TopStr[pos + x] = (byte)dval;
            s.TopStr[pos + (dsize - 1) * s.DblkStride + x] = (byte)dval;
        }

        for (int y = 0; y < dsize; y++)
        {
            s.LeftStr[pos + y * s.DblkStride] = (byte)dval;
            s.LeftStr[pos + y * s.DblkStride + dsize - 1] = (byte)dval;
        }
    }

    internal static int DeblockGetTopStrength(RV60Context s, int pos)
    {
        return s.TopStr[pos] & 3;
    }

    internal static int DeblockGetLeftStrength(RV60Context s, int pos)
    {
        return s.LeftStr[pos] & 3;
    }

    internal static void DeblockSetTopStrength(RV60Context s, int pos, int strength)
    {
        s.TopStr[pos] |= (byte)strength;
    }

    internal static void DeblockSetLeftStrength(RV60Context s, int pos, int strength)
    {
        s.LeftStr[pos] |= (byte)strength;
    }

    internal static void DeriveDeblockStrength(RV60Context s, int xpos, int ypos, int size)
    {
        int blkPos = (ypos >> 2) * s.BlkStride + (xpos >> 2);
        int dblkPos = DeblockGetPos(s, xpos, ypos);
        if (ypos > 0)
        {
            for (int i = 0; i < size; i++)
            {
                if (DeblockGetTopStrength(s, dblkPos - s.DblkStride + i) == 0 && MvinfoIsDeblockCand(new Ptr<MVInfo>(ref s.BlkInfo[blkPos + i].Mv), new Ptr<MVInfo>(ref s.BlkInfo[blkPos - s.BlkStride + i].Mv)) != 0)
                    DeblockSetTopStrength(s, dblkPos + i, 1);
            }
        }
        if (xpos > 0)
        {
            for (int i = 0; i < size; i++)
            {
                if (DeblockGetLeftStrength(s, dblkPos + i * s.DblkStride - 1) == 0 && MvinfoIsDeblockCand(new Ptr<MVInfo>(ref s.BlkInfo[blkPos + i * s.BlkStride].Mv), new Ptr<MVInfo>(ref s.BlkInfo[blkPos + i * s.BlkStride - 1].Mv)) != 0)
                    DeblockSetLeftStrength(s, dblkPos + i * s.DblkStride, 1);
            }
        }
    }

    internal static void FilterLumaEdge(HPtr<byte> dst, int step, int stride, int mode1, int mode2, int lim1, int lim2)
    {
        InlineArray4<short> diffQ1q0Buf = default;
        Span<short> diffQ1q0 = diffQ1q0Buf;
        InlineArray4<short> diffP1p0Buf = default;
        Span<short> diffP1p0 = diffP1p0Buf;
        int strP = 0, strQ = 0, msum = 0, maxprod = 0;
        bool weak = false;

        for (int i = 0; i < 4; i++)
        {
            diffQ1q0[i] = (short)(dst[i * stride - 2 * step] - dst[i * stride - step]);
            diffP1p0[i] = (short)(dst[i * stride + step] - dst[i * stride]);
        }

        strP = Abs(diffQ1q0[0] + diffQ1q0[1] + diffQ1q0[2] + diffQ1q0[3]) < lim2 ? 3 : 1;
        strQ = Abs(diffP1p0[0] + diffP1p0[1] + diffP1p0[2] + diffP1p0[3]) < lim2 ? 3 : 1;

        if (strP + strQ <= 2)
            return;

        msum = mode1 + mode2 + strQ + strP >> 1;
        if (strQ == 1 || strP == 1)
        {
            maxprod = 384;
            weak = true;
        }
        else
        {
            maxprod = 256;
            weak = false;
        }

        for (int y = 0; y < 4; y++)
        {
            int diffP0q0 = dst[0] - dst[-step];
            int result = lim1 * Abs(diffP0q0) & -128;
            if (diffP0q0 != 0 && result <= maxprod)
            {
                int diffQ1q2 = dst[-2 * step] - dst[-3 * step];
                int diffP1p2 = dst[step] - dst[2 * step];
                int delta = 0;
                if (weak)
                    delta = Clip(diffP0q0 + 1 >> 1, -(msum >> 1), msum >> 1);
                else
                {
                    int diffStrg = dst[-2 * step] - dst[step] + 4 * diffP0q0 + 4 >> 3;
                    delta = Clip(diffStrg, -msum, msum);
                }
                dst[-step] = ClipUInt8(dst[-step] + delta);
                dst[0] = ClipUInt8(dst[0] - delta);
                if (strP != 1 && Abs(diffQ1q2) <= lim2 >> 2)
                {
                    int diff = diffQ1q0[y] + diffQ1q2 - delta >> 1;
                    int deltaQ1 = weak ? Clip(diff, -(mode1 >> 1), mode1 >> 1) : Clip(diff, -mode1, mode1);
                    dst[-2 * step] = ClipUInt8(dst[-2 * step] - deltaQ1);
                }
                if (strQ != 1 && Abs(diffP1p2) <= lim2 >> 2)
                {
                    int diff = diffP1p0[y] + diffP1p2 + delta >> 1;
                    int deltaP1 = weak ? Clip(diff, -(mode2 >> 1), mode2 >> 1) : Clip(diff, -mode2, mode2);
                    dst[step] = ClipUInt8(dst[step] - deltaP1);
                }
            }
            dst += stride;
        }
    }

    internal static void FilterChromaEdge(HPtr<byte> dst, int step, int stride, int mode1, int mode2, int lim1, int lim2)
    {
        int diffQ = 4 * Abs(dst[-2 * step] - dst[-step]);
        int diffP = 4 * Abs(dst[step] - dst[0]);
        int strQ = Abs(diffQ) < lim2 ? 3 : 1;
        int strP = Abs(diffP) < lim2 ? 3 : 1;
        int msum = 0, maxprod = 0;
        bool weak = false;

        if (strP + strQ <= 2)
            return;

        msum = mode1 + mode2 + strQ + strP >> 1;
        if (strQ == 1 || strP == 1)
        {
            maxprod = 384;
            weak = true;
        }
        else
        {
            maxprod = 256;
            weak = false;
        }

        for (int y = 0; y < 2; y++)
        {
            int diffPq = dst[0] - dst[-step];
            int result = lim1 * Abs(diffPq) & -128;
            if (diffPq != 0 && result <= maxprod)
            {
                int delta = 0;
                if (weak)
                    delta = Clip(diffPq + 1 >> 1, -(msum >> 1), msum >> 1);
                else
                {
                    int diffStrg = dst[-2 * step] - dst[step] + 4 * diffPq + 4 >> 3;
                    delta = Clip(diffStrg, -msum, msum);
                }
                dst[-step] = ClipUInt8(dst[-step] + delta);
                dst[0] = ClipUInt8(dst[0] - delta);
            }
            dst += stride;
        }
    }

    internal static void DeblockEdgeVer(MpvFrame frame, int xpos, int ypos, int dblkL, int dblkR, int deblockChroma)
    {
        int qpL = dblkL >> 2;
        int strL = dblkL & 3;
        int qpR = dblkR >> 2;
        int strR = dblkR & 3;
        HPtr<byte> dlL = Rv60DeblockLimits.H(qpL * 4);
        HPtr<byte> dlR = Rv60DeblockLimits.H(qpR * 4);
        int modeL = strL != 0 ? dlL[strL - 1] : 0;
        int modeR = strR != 0 ? dlR[strR - 1] : 0;
        int lim1 = dlR[2];
        int lim2 = dlR[3] * 4;

        FilterLumaEdge(frame.Data[0] + (ypos * frame.Linesize[0] + xpos), 1, frame.Linesize[0], modeL, modeR, lim1, lim2);
        if ((strL | strR) >= 2 && deblockChroma != 0)
        {
            for (int plane = 1; plane < 3; plane++)
                FilterChromaEdge(frame.Data[plane] + ((ypos >> 1) * frame.Linesize[plane] + (xpos >> 1)), 1, frame.Linesize[plane], modeL, modeR, lim1, lim2);
        }
    }

    internal static void DeblockEdgeHor(MpvFrame frame, int xpos, int ypos, int dblkT, int dblkD, int deblockChroma)
    {
        int qpT = dblkT >> 2;
        int strT = dblkT & 3;
        int qpD = dblkD >> 2;
        int strD = dblkD & 3;
        HPtr<byte> dlT = Rv60DeblockLimits.H(qpT * 4);
        HPtr<byte> dlD = Rv60DeblockLimits.H(qpD * 4);
        int modeT = strT != 0 ? dlT[strT - 1] : 0;
        int modeD = strD != 0 ? dlD[strD - 1] : 0;
        int lim1 = dlD[2];
        int lim2 = dlD[3] * 4;

        FilterLumaEdge(frame.Data[0] + (ypos * frame.Linesize[0] + xpos), frame.Linesize[0], 1, modeT, modeD, lim1, lim2);
        if ((strT | strD) >= 2 && deblockChroma != 0)
        {
            for (int plane = 1; plane < 3; plane++)
                FilterChromaEdge(frame.Data[plane] + ((ypos >> 1) * frame.Linesize[plane] + (xpos >> 1)), frame.Linesize[plane], 1, modeT, modeD, lim1, lim2);
        }
    }

    internal static void Deblock8x8(RV60Context s, MpvFrame frame, int xpos, int ypos, int dblkpos)
    {
        if (xpos > 0)
        {
            if (ypos > 0)
            {
                int strL = s.LeftStr[dblkpos - s.DblkStride - 1];
                int strR = s.LeftStr[dblkpos - s.DblkStride];
                if (((strL | strR) & 3) != 0)
                    DeblockEdgeVer(frame, xpos, ypos - 4, strL, strR, s.DeblockChroma);
            }
            {
                int strL = s.LeftStr[dblkpos - 1];
                int strR = s.LeftStr[dblkpos];
                if (((strL | strR) & 3) != 0)
                    DeblockEdgeVer(frame, xpos, ypos, strL, strR, s.DeblockChroma);
            }
            if (ypos + 8 >= s.Aheight)
            {
                int strL = s.LeftStr[dblkpos + s.DblkStride - 1];
                int strR = s.LeftStr[dblkpos + s.DblkStride];
                if (((strL | strR) & 3) != 0)
                    DeblockEdgeVer(frame, xpos, ypos + 4, strL, strR, s.DeblockChroma);
            }
        }
        if (ypos > 0)
        {
            if (xpos > 0)
            {
                int strT = s.TopStr[dblkpos - s.DblkStride - 1];
                int strD = s.TopStr[dblkpos - 1];
                if (((strT | strD) & 3) != 0)
                    DeblockEdgeHor(frame, xpos - 4, ypos, strT, strD, s.DeblockChroma);
            }
            {
                int strT = s.TopStr[dblkpos - s.DblkStride];
                int strD = s.TopStr[dblkpos];
                if (((strT | strD) & 3) != 0)
                    DeblockEdgeHor(frame, xpos, ypos, strT, strD, s.DeblockChroma);
            }
            if (xpos + 8 >= s.Awidth)
            {
                int strT = s.TopStr[dblkpos - s.DblkStride + 1];
                int strD = s.TopStr[dblkpos + 1];
                if (((strT | strD) & 3) != 0)
                    DeblockEdgeHor(frame, xpos + 4, ypos, strT, strD, s.DeblockChroma);
            }
        }
    }

    internal static void Deblock(RV60Context s, MpvFrame frame, int xpos, int ypos, int size, int dpos)
    {
        for (int x = 0; x < size >> 3; x++)
            Deblock8x8(s, frame, xpos + x * 8, ypos, dpos + x * 2);

        for (int y = 1; y < size >> 3; y++)
            Deblock8x8(s, frame, xpos, ypos + y * 8, dpos + y * 2 * s.DblkStride);
    }

    internal static void DeblockCuR(RV60Context s, MpvFrame frame, ThreadContext thread, int xpos, int ypos, int logSize, int qp)
    {
        int puPos = 0, tsize = 0, ntiles = 0;
        int cuType = 0;

        if (xpos >= s.Awidth || ypos >= s.Aheight)
            return;

        if (thread.CuSplit[thread.CuSplitPos++] != 0)
        {
            int hsize = 1 << logSize - 1;
            logSize--;
            DeblockCuR(s, frame, thread, xpos, ypos, logSize, qp);
            DeblockCuR(s, frame, thread, xpos + hsize, ypos, logSize, qp);
            DeblockCuR(s, frame, thread, xpos, ypos + hsize, logSize, qp);
            DeblockCuR(s, frame, thread, xpos + hsize, ypos + hsize, logSize, qp);
            return;
        }

        puPos = (ypos >> 3) * s.PuStride + (xpos >> 3);
        cuType = s.PuInfo[puPos].CuType;
        switch (logSize)
        {
            case 3:
                tsize = 3;
                break;
            case 4:
                tsize = cuType != 0 && s.PuInfo[puPos].PuType != 0 ? 3 : 4;
                break;
            case 5:
            case 6:
                tsize = 4;
                break;
        }
        ntiles = 1 << logSize - tsize;

        for (int ty = 0; ty < ntiles; ty++)
        {
            for (int tx = 0; tx < ntiles; tx++)
            {
                int x = xpos + (tx << tsize);
                int y = ypos + (ty << tsize);
                int cuPos = ((y & 63) >> 3) * 8 + ((x & 63) >> 3);

                if (cuType == CU_INTRA)
                    DeblockSetStrength(s, x, y, 1 << tsize, qp, 2);
                else if (cuType != CU_SKIP && thread.CodedBlk[cuPos] != 0)
                    DeblockSetStrength(s, x, y, 1 << tsize, qp, 1);
                else
                {
                    DeblockSetStrength(s, x, y, 1 << tsize, qp, 0);
                    DeriveDeblockStrength(s, x, y, 1 << tsize - 2);
                }

                Deblock(s, frame, x, y, 1 << tsize, DeblockGetPos(s, x, y));
            }
        }
    }

    internal static int ReadQpOffset(BitCtx gb, int qpOffType)
    {
        int val = 0;

        switch (qpOffType)
        {
            case 0:
                return 0;
            case 1:
                val = ReadCode012(gb);
                return val != 2 ? val : -1;
            default:
                if (GetBits1(gb) == 0)
                    return 0;
                val = (int)GetBits(gb, 2);
                if ((val & 2) == 0)
                    return val + 1;
                else
                    return -((val & 1) + 1);
        }
    }

    internal static int CalcSelQp(int osvquant, int qp)
    {
        switch (osvquant)
        {
            case 0:
                return qp;
            case 1:
                return qp <= 25 ? qp + 5 : qp;
            default:
                if (qp <= 18)
                    return qp + 10;
                else if (qp <= 25)
                    return qp + 5;
                else
                    return qp;
        }
    }
}
