// Port of libavcodec/vvc/intra_utils.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vvc;

internal static partial class Vvc
{
    internal static int VvcGetMipSizeId(int w, int h)
    {
        if (w == 4 && h == 4)
            return 0;
        if (w == 4 || h == 4 || (w == 8 && h == 8))
            return 1;
        return 2;
    }

    internal static int VvcNscaleDerive(int w, int h, int mode)
    {
        int sideSize = 0, nscale = 0;
        if (mode == INTRA_PLANAR || mode == INTRA_DC || mode == INTRA_HORZ || mode == INTRA_VERT)
            nscale = 31 - BitOperations.LeadingZeroCount((uint)(uint)(w | 1)) + (31 - BitOperations.LeadingZeroCount((uint)(uint)(h | 1))) - 2 >> 2;
        else
        {
            int intraPredAngle = VvcIntraPredAngleDerive(mode);
            int invAngle = VvcIntraInvAngleDerive(intraPredAngle);
            if (mode >= INTRA_VERT)
                sideSize = h;
            if (mode <= INTRA_HORZ)
                sideSize = w;
            nscale = Min(2, 31 - BitOperations.LeadingZeroCount((uint)(uint)(sideSize | 1)) - (31 - BitOperations.LeadingZeroCount((uint)(uint)(3 * invAngle - 2 | 1))) + 8);
        }
        return nscale;
    }

    internal static int VvcNeedPdpc(int w, int h, byte bdpcmFlag, int mode, int refIdx)
    {
        if (w >= 4 && h >= 4 && refIdx == 0 && bdpcmFlag == 0)
        {
            int nscale = 0;
            if (mode == INTRA_PLANAR || mode == INTRA_DC || mode == INTRA_HORZ || mode == INTRA_VERT)
                return 1;
            if (mode > INTRA_HORZ && mode < INTRA_VERT)
                return 0;
            nscale = VvcNscaleDerive(w, h, mode);
            return nscale >= 0 ? 1 : 0;
        }
        return 0;
    }

    /// <summary>
    /// How many samples from (x, y) to the right (or down) are reconstructed. C looks for the blocks in a list; here every luma block of
    /// 4x4 samples has a bit. Blocks that are narrower than that belong to one coding unit, whose samples outside are never asked for.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReconstructedRun(uint[] lines, int cIdx, int line, int lineShift, int pos, int posShift, int ctbMask)
    {
        uint done = lines[(cIdx > 0 ? 32 : 0) + ((line << lineShift & ctbMask) >> 2)] >> ((pos << posShift & ctbMask) >> 2);
        int blocks = BitOperations.TrailingZeroCount(~done);
        return blocks == 0 ? 0 : (blocks << 2 >> posShift) - ((pos << posShift & 3) >> posShift);
    }

    internal static int VvcGetTopAvailable(VvcLocal lc, int x, int y, int targetSize, int cIdx)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int hs = sps.Hshift[cIdx];
        int vs = sps.Vshift[cIdx];
        int log2CtbSizeV = sps.CtbLog2SizeY - vs;
        int endOfCtbX = (lc.Cu.X0 >> sps.CtbLog2SizeY) + 1 << sps.CtbLog2SizeY;
        int y0b = (int)ModUIntP2((uint)y, (uint)log2CtbSizeV);
        int maxX = Min(fc.Ps.Pps.Width, endOfCtbX) >> hs;

        if (y0b == 0)
        {
            if (lc.CtbUpFlag == 0)
                return 0;
            targetSize = Min(targetSize, (lc.EndOfTilesX >> hs) - x);
            if (sps.R.SpsEntropyCodingSyncEnabledFlag != 0)
                targetSize = Min(targetSize, (endOfCtbX >> hs) - x);
            return targetSize;
        }

        targetSize = Max(0, Min(targetSize, maxX - x));
        return targetSize == 0 ? 0 : Min(targetSize, ReconstructedRun(lc.DoneRows, cIdx, y - 1, vs, x, hs, sps.CtbSizeY - 1));
    }

    internal static int VvcGetLeftAvailable(VvcLocal lc, int x, int y, int targetSize, int cIdx)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int hs = sps.Hshift[cIdx];
        int vs = sps.Vshift[cIdx];
        int log2CtbSizeH = sps.CtbLog2SizeY - hs;
        int x0b = (int)ModUIntP2((uint)x, (uint)log2CtbSizeH);
        int endOfCtbY = (lc.Cu.Y0 >> sps.CtbLog2SizeY) + 1 << sps.CtbLog2SizeY;
        int maxY = Min(fc.Ps.Pps.Height, endOfCtbY) >> vs;

        if (x0b == 0 && lc.CtbLeftFlag == 0)
            return 0;

        targetSize = Max(0, Min(targetSize, maxY - y));
        if (x0b == 0)
            return targetSize;

        return targetSize == 0 ? 0 : Min(targetSize, ReconstructedRun(lc.DoneColumns, cIdx, x - 1, hs, y, vs, sps.CtbSizeY - 1));
    }

    internal static int VvcRefFilterFlagDerive(int mode)
    {
        return VvcRefFilterFlagDeriveModes.AsSpan().Contains(mode) ? 1 : 0;
    }

    internal static int VvcIntraPredAngleDerive(int predMode)
    {
        int sign = 1, idx = 0, intraPredAngle = 0;
        if (predMode > INTRA_DIAG)
            idx = predMode - INTRA_VERT;
        else if (predMode > 0)
            idx = INTRA_HORZ - predMode;
        else
            idx = INTRA_HORZ - 2 - predMode;
        if (idx < 0)
        {
            idx = -idx;
            sign = -1;
        }
        intraPredAngle = sign * VvcIntraPredAngleDeriveAngles[idx];
        return intraPredAngle;
    }

    internal static int VvcIntraInvAngleDerive(int intraPredAngle)
    {
        if (intraPredAngle > 0)
            return RoundedDiv(32 * 512, intraPredAngle);
        else
            return -RoundedDiv(32 * 512, -intraPredAngle);
    }

    /// <summary>8.4.5.2.7 Wide angle intra prediction mode mapping process</summary>
    internal static int VvcWideAngleModeMapping(CodingUnit cu, int tbWidth, int tbHeight, int cIdx, int predModeIntra)
    {
        int nw = 0, nh = 0, whRatio = 0, min = 0, max = 0;

        if (cu.IspSplitType == ISP_NO_SPLIT || cIdx != 0)
        {
            nw = tbWidth;
            nh = tbHeight;
        }
        else
        {
            nw = cu.CbWidth;
            nh = cu.CbHeight;
        }
        whRatio = Abs(31 - BitOperations.LeadingZeroCount((uint)(uint)(nw | 1)) - (31 - BitOperations.LeadingZeroCount((uint)(uint)(nh | 1))));
        max = whRatio > 1 ? 8 + 2 * whRatio : 8;
        min = whRatio > 1 ? 60 - 2 * whRatio : 60;

        if (nw > nh && predModeIntra >= 2 && predModeIntra < max)
            predModeIntra += 65;
        else if (nh > nw && predModeIntra <= 66 && predModeIntra > min)
            predModeIntra -= 67;
        return predModeIntra;
    }
}
