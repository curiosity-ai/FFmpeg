// Port of libavcodec/vvc/intra.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Vvc;

internal static partial class Vvc
{
    internal static int IsCclm(int mode)
    {
        return mode == INTRA_LT_CCLM || mode == INTRA_L_CCLM || mode == INTRA_T_CCLM ? 1 : 0;
    }

    internal static int DeriveIlfnstPredModeIntra(VvcLocal lc, TransformBlock tb)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        int xTb = tb.X0 >> fc.Ps.Sps.MinCbLog2SizeY;
        int yTb = tb.Y0 >> fc.Ps.Sps.MinCbLog2SizeY;
        int xC = tb.X0 + (tb.TbWidth << sps.Hshift[1] >> 1) >> fc.Ps.Sps.MinCbLog2SizeY;
        int yC = tb.Y0 + (tb.TbHeight << sps.Vshift[1] >> 1) >> fc.Ps.Sps.MinCbLog2SizeY;
        int minCbWidth = fc.Ps.Pps.MinCbWidth;
        int intraMipFlag = fc.Tab.Imf[yTb * minCbWidth + xTb];
        int predModeIntra = tb.CIdx == 0 ? cu.IntraPredModeY : cu.IntraPredModeC;
        if (intraMipFlag != 0 && tb.CIdx == 0)
            predModeIntra = INTRA_PLANAR;
        else if (IsCclm(predModeIntra) != 0)
        {
            int intraMipFlagC = fc.Tab.Imf[yC * minCbWidth + xC];
            int cuPredMode = fc.Tab.Cpm[0][yC * minCbWidth + xC];
            if (intraMipFlagC != 0)
                predModeIntra = INTRA_PLANAR;
            else if (cuPredMode == MODE_IBC || cuPredMode == MODE_PLT)
                predModeIntra = INTRA_DC;
            else
                predModeIntra = fc.Tab.Ipm[yC * minCbWidth + xC];
        }
        predModeIntra = VvcWideAngleModeMapping(cu, tb.TbWidth, tb.TbHeight, tb.CIdx, predModeIntra);

        return predModeIntra;
    }

    /// <summary>8.7.4 Transformation process for scaled transform coefficients</summary>
    internal static void IlfnstTransform(VvcLocal lc, TransformBlock tb)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        CodingUnit cu = lc.Cu;
        int w = tb.TbWidth;
        int h = tb.TbHeight;
        int nLfnstOutSize = w >= 8 && h >= 8 ? 48 : 16;    // nLfnstOutSize
        int log2LfnstSize = w >= 8 && h >= 8 ? 3 : 2;    // log2LfnstSize
        int nLfnstSize = 1 << log2LfnstSize;    // nLfnstSize
        int nonZeroSize = (w == 8 && h == 8) || (w == 4 && h == 4) ? 8 : 16;    // nonZeroSize
        int predModeIntra = DeriveIlfnstPredModeIntra(lc, tb);
        bool transpose = predModeIntra > 34;
        InlineArray16<int> uBuf = default;
        Span<int> u = uBuf;
        Stack48<int> vBuf = default;
        Span<int> v = vBuf;

        for (int x = 0; x < nonZeroSize; x++)
        {
            int xc = VvcDiagScanX[2560 + 512 + x];
            int yc = VvcDiagScanY[2560 + 512 + x];
            u[x] = tb.Coeffs[w * yc + xc];
        }
        VvcInvLfnst1d(v.P(), u.P(), nonZeroSize, nLfnstOutSize, predModeIntra, cu.LfnstIdx, sps.Log2TransformRange);
        if (transpose)
        {
            HPtr<int> dst = tb.Coeffs;
            Ptr<int> src = v.P();
            if (nLfnstSize == 4)
            {
                for (int y = 0; y < 4; y++)
                {
                    dst[0] = src[0];
                    dst[1] = src[4];
                    dst[2] = src[8];
                    dst[3] = src[12];
                    src++;
                    dst += w;
                }
            }
            else
            {
                for (int y = 0; y < 8; y++)
                {
                    dst[0] = src[0];
                    dst[1] = src[8];
                    dst[2] = src[16];
                    dst[3] = src[24];
                    if (y < 4)
                    {
                        dst[4] = src[32];
                        dst[5] = src[36];
                        dst[6] = src[40];
                        dst[7] = src[44];
                    }
                    src++;
                    dst += w;
                }
            }
        }
        else
        {
            HPtr<int> dst = tb.Coeffs;
            Ptr<int> src = v.P();
            for (int y = 0; y < nLfnstSize; y++)
            {
                int size = y < 4 ? nLfnstSize : 4;
                dst.CopyFrom(src, size);
                src += size;
                dst += w;
            }
        }
        tb.MaxScanX = nLfnstSize - 1;
        tb.MaxScanY = nLfnstSize - 1;
    }

    /// <summary>part of 8.7.4 Transformation process for scaled transform coefficients</summary>
    internal static void DeriveTransformType(VvcFrameCtx fc, VvcLocal lc, TransformBlock tb, ref int trh, ref int trv)
    {
        CodingUnit cu = lc.Cu;
        VvcSps sps = fc.Ps.Sps;
        bool implicitMtsEnabled = false;
        if (tb.CIdx != 0 || (cu.IspSplitType != ISP_NO_SPLIT && cu.LfnstIdx != 0))
        {
            trh = trv = VVC_DCT2;
            return;
        }

        if (sps.R.SpsMtsEnabledFlag != 0)
        {
            if (cu.IspSplitType != ISP_NO_SPLIT || (cu.SbtFlag != 0 && Max(tb.TbWidth, tb.TbHeight) <= 32) || (sps.R.SpsExplicitMtsIntraEnabledFlag == 0 && cu.PredMode == MODE_INTRA && cu.LfnstIdx == 0 && cu.IntraMipFlag == 0))
                implicitMtsEnabled = true;
        }
        if (implicitMtsEnabled)
        {
            int w = tb.TbWidth;
            int h = tb.TbHeight;
            if (cu.SbtFlag != 0)
            {
                trh = cu.SbtHorizontalFlag != 0 || cu.SbtPosFlag != 0 ? VVC_DST7 : VVC_DCT8;
                trv = cu.SbtHorizontalFlag == 0 || cu.SbtPosFlag != 0 ? VVC_DST7 : VVC_DCT8;
            }
            else
            {
                trh = w >= 4 && w <= 16 ? VVC_DST7 : VVC_DCT2;
                trv = h >= 4 && h <= 16 ? VVC_DST7 : VVC_DCT2;
            }
            return;
        }
        trh = DeriveTransformTypeMtsToTrh[cu.MtsIdx];
        trv = DeriveTransformTypeMtsToTrv[cu.MtsIdx];
    }

    private static void SetBits(this Span<uint> lines, uint bits)
    {
        foreach (ref uint line in lines) line |= bits;
    }

    internal static int AddReconstructedArea(VvcLocal lc, int chType, int x0, int y0, int w, int h)
    {
        if (lc.NumRas[chType] >= (MAX_CTU_SIZE >> MIN_CU_LOG2) * (MAX_CTU_SIZE >> MIN_CU_LOG2))
            return ErrInvalidData;
        lc.NumRas[chType]++;

        int ctbMask = lc.Fc.Ps.Sps.CtbSizeY - 1, x = (x0 & ctbMask) >> 2, y = (y0 & ctbMask) >> 2;
        // the rightmost and the lowest block may not have all of their 4 samples
        int columns = ((x0 & 3) + w + 3) >> 2, rows = ((y0 & 3) + h + 3) >> 2;
        lc.DoneRows.AsSpan(32 * chType + y, rows).SetBits(uint.MaxValue >> 32 - columns << x);
        lc.DoneColumns.AsSpan(32 * chType + x, columns).SetBits(uint.MaxValue >> 32 - rows << y);
        return 0;
    }

    internal static void AddTuArea(TransformUnit tu, Ptr<int> x0, Ptr<int> y0, Ptr<int> w, Ptr<int> h)
    {
        x0[0] = tu.X0;
        y0[0] = tu.Y0;
        w[0] = tu.Width;
        h[0] = tu.Height;
    }

    internal static int GetLumaPredictUnit(CodingUnit cu, TransformUnit tu, int idx, Ptr<int> x0, Ptr<int> y0, Ptr<int> w, Ptr<int> h)
    {
        int hasLuma = 1;
        AddTuArea(tu, x0, y0, w, h);
        if (cu.IspSplitType == ISP_VER_SPLIT && tu.Width < MIN_ISP_PRED_WIDTH)
        {
            w[0] = MIN_ISP_PRED_WIDTH;
            hasLuma = idx % (MIN_ISP_PRED_WIDTH / tu.Width) == 0 ? 1 : 0;
        }
        return hasLuma;
    }

    internal static int GetChromaPredictUnit(CodingUnit cu, TransformUnit tu, int idx, Ptr<int> x0, Ptr<int> y0, Ptr<int> w, Ptr<int> h)
    {
        if (cu.IspSplitType == ISP_NO_SPLIT)
        {
            AddTuArea(tu, x0, y0, w, h);
            return 1;
        }
        if (idx == cu.NumIntraSubpartitions - 1)
        {
            x0[0] = cu.X0;
            y0[0] = cu.Y0;
            w[0] = cu.CbWidth;
            h[0] = cu.CbHeight;
            return 1;
        }
        return 0;
    }

    /// <summary>8.4.5.1 General decoding process for intra blocks</summary>
    internal static int PredictIntra(VvcLocal lc, TransformUnit tu, int idx, int targetChType)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        int treeType = cu.TreeType;
        int x0 = 0, y0 = 0, w = 0, h = 0, ret = 0;
        if (cu.PredMode != MODE_INTRA)
        {
            ret = AddReconstructedArea(lc, targetChType, tu.X0, tu.Y0, tu.Width, tu.Height);
            return ret;
        }
        if (targetChType == 0 && treeType != DUAL_TREE_CHROMA)
        {
            if (GetLumaPredictUnit(cu, tu, idx, new Ptr<int>(ref x0), new Ptr<int>(ref y0), new Ptr<int>(ref w), new Ptr<int>(ref h)) != 0)
            {
                VvcSetNeighbourAvailable(lc, x0, y0, w, h);
                fc.Vvcdsp.Intra.IntraPred(lc, x0, y0, w, h, 0);
                ret = AddReconstructedArea(lc, 0, x0, y0, w, h);
                if (ret < 0)
                    return ret;
            }
        }
        if (targetChType != 0 && treeType != DUAL_TREE_LUMA)
        {
            if (GetChromaPredictUnit(cu, tu, idx, new Ptr<int>(ref x0), new Ptr<int>(ref y0), new Ptr<int>(ref w), new Ptr<int>(ref h)) != 0)
            {
                VvcSetNeighbourAvailable(lc, x0, y0, w, h);
                if (IsCclm(cu.IntraPredModeC) != 0)
                    fc.Vvcdsp.Intra.IntraCclmPred(lc, x0, y0, w, h);
                else
                {
                    fc.Vvcdsp.Intra.IntraPred(lc, x0, y0, w, h, 1);
                    fc.Vvcdsp.Intra.IntraPred(lc, x0, y0, w, h, 2);
                }
                ret = AddReconstructedArea(lc, 1, x0, y0, w, h);
                if (ret < 0)
                    return ret;
            }
        }
        return 0;
    }

    internal static void ScaleClip(HPtr<int> coeff, int nzw, int w, int h, int shift, int log2TransformRange)
    {
        int add = 1 << shift - 1;
        for (int y = 0; y < h; y++)
        {
            HPtr<int> p = coeff + y * w;
            for (int x = 0; x < nzw; x++)
            {
                p[0] = ClipIntP2(p[0] + add >> shift, log2TransformRange);
                p++;
            }
            p.Clear(w - nzw);
        }
    }

    internal static void Scale(HPtr<int> @out, HPtr<int> @in, int w, int h, int shift)
    {
        int add = 1 << shift - 1;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                HPtr<int> o = @out + (y * w + x);
                HPtr<int> i = @in + (y * w + x);
                o[0] = i[0] + add >> shift;
            }
        }
    }

    /// <summary>part of 8.7.3 Scaling process for transform coefficients</summary>
    internal static void DeriveQp(VvcLocal lc, TransformUnit tu, TransformBlock tb)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        CodingUnit cu = lc.Cu;
        bool isJcbcr = tb.CIdx != 0 && tu.JointCbcrResidualFlag != 0 && tu.CodedFlag[1] != 0 && tu.CodedFlag[2] != 0;
        int idx = isJcbcr ? JCBCR : tb.CIdx;
        int qp = cu.Qp[idx] + (idx != 0 ? 0 : sps.QpBdOffset);
        ReadOnlySpan<int> actOffset = [-5, 1, 3, 1];
        int qpActOffset = cu.ActEnabledFlag != 0 ? actOffset[idx] : 0;

        if (tb.Ts != 0)
        {
            int qpPrimeTsMin = 4 + 6 * sps.R.SpsMinQpPrimeTs;

            tb.Qp = Clip(qp + qpActOffset, qpPrimeTsMin, 63 + sps.QpBdOffset);
            tb.RectNonTsFlag = 0;
            tb.BdShift = 10;
        }
        else
        {
            int logSum = tb.Log2TbWidth + tb.Log2TbHeight;
            int rectNonTsFlag = logSum & 1;

            tb.Qp = Clip(qp + qpActOffset, 0, 63 + sps.QpBdOffset);
            tb.RectNonTsFlag = rectNonTsFlag;
            tb.BdShift = sps.BitDepth + rectNonTsFlag + logSum / 2 + 10 - sps.Log2TransformRange + rsh.ShDepQuantUsedFlag;
        }
        tb.BdOffset = 1 << tb.BdShift >> 1;
    }

    /// <summary>8.7.3 Scaling process for transform coefficients</summary>
    internal static int DeriveScale(TransformBlock tb, int shDepQuantUsedFlag)
    {
        int addin = shDepQuantUsedFlag != 0 && tb.Ts == 0 ? 1 : 0;
        int qp = tb.Qp + addin;

        return LevelScale[tb.RectNonTsFlag * 6 + Rem6[qp]] << Div6[qp];
    }

    /// <summary>8.7.3 Scaling process for transform coefficients</summary>
    internal static Ptr<byte> DeriveScaleM(VvcLocal lc, TransformBlock tb, Ptr<byte> scaleM)
    {
        // Table 38 – Specification of the scaling matrix identifier variable id according to predMode, cIdx, nTbW, and nTbH
        ReadOnlySpan<byte> ids = [0, 2, 8, 14, 20, 26, 0, 3, 9, 15, 21, 21, 0, 4, 10, 16, 22, 22, 0, 5, 11, 17, 23, 27, 0, 6, 12, 18, 24, 24, 1, 7, 13, 19, 25, 25];
        VvcFrameParamSets ps = lc.Fc.Ps;
        VvcSps sps = ps.Sps;
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        CodingUnit cu = lc.Cu;
        VvcScalingList sl = ps.Sl;
        int id = ids[(cu.PredMode != MODE_INTRA ? 1 : 0) * 18 + tb.CIdx * 6 + Max(tb.Log2TbHeight, tb.Log2TbWidth) - 1];
        int log2MatrixSize = id < 2 ? 1 : id < 8 ? 2 : 3;
        Ptr<byte> p = scaleM;

        if (rsh.ShExplicitScalingListUsedFlag == 0 || tb.Ts != 0 || (sps.R.SpsScalingMatrixForLfnstDisabledFlag != 0 && cu.ApplyLfnstFlag[tb.CIdx] != 0) || (sps.R.SpsScalingMatrixForAlternativeColourSpaceDisabledFlag != 0 && sps.R.SpsScalingMatrixDesignatedColourSpaceFlag == cu.ActEnabledFlag))
            return VvcDefaultScaleM.H();

        if (sl == null)
            return VvcDefaultScaleM.H();

        for (int y = tb.MinScanY; y <= tb.MaxScanY; y++)
        {
            int off = y << log2MatrixSize >> tb.Log2TbHeight << log2MatrixSize;
            HPtr<byte> m = sl.ScalingMatrixRec.H(id * 64 + off);

            for (int x = tb.MinScanX; x <= tb.MaxScanX; x++)
                {
                p.V = m[x << log2MatrixSize >> tb.Log2TbWidth];
                p++;
            }
        }
        if (id >= SL_START_16x16 && tb.MinScanX == 0 && tb.MinScanY == 0)
            scaleM[0] = sl.ScalingMatrixDcRec[id - SL_START_16x16];

        return scaleM;
    }

    /// <summary>8.7.3 Scaling process for transform coefficients</summary>
    internal static int ScaleCoeff(TransformBlock tb, int coeff, int scale, int scaleM, int log2TransformRange)
    {
        long scaled = (long)coeff * (long)scale * (long)scaleM + (long)tb.BdOffset >> tb.BdShift;
        long max = (1L << log2TransformRange) - 1L;

        return (int)Clip(scaled, -max - 1L, max);
    }

    internal static void Dequant(VvcLocal lc, TransformUnit tu, TransformBlock tb)
    {
        H266RawSliceHeader rsh = lc.Sc.Sh.R;
        VvcSps sps = lc.Fc.Ps.Sps;
        DeriveQp(lc, tu, tb);
        int scale = DeriveScale(tb, rsh.ShDepQuantUsedFlag), columns = tb.MaxScanX + 1 - tb.MinScanX, range = sps.Log2TransformRange;
        var block = tb.Coeffs.Rest();
        if (rsh.ShExplicitScalingListUsedFlag == 0)
        {
            // the same factor for all coefficients
            for (int y = tb.MinScanY; y <= tb.MaxScanY; y++) DequantRow(tb, block.Slice(y * tb.TbWidth + tb.MinScanX, columns), scale, range);
            return;
        }
        Ptr<byte> matrix = DeriveScaleM(lc, tb, lc.ScaleTmp.P());
        for (int y = tb.MinScanY, k = 0; y <= tb.MaxScanY; y++)
        {
            var row = block.Slice(y * tb.TbWidth + tb.MinScanX, columns);
            for (int x = 0; x < row.Length; x++, k++)
                if (row[x] != 0) row[x] = ScaleCoeff(tb, row[x], scale, matrix[k], range);
        }
    }

    private static void DequantRow(TransformBlock tb, Span<int> row, int scale, int range)
    {
        const int flat = 16;
        long factor = (long)scale * flat, limit = (int.MaxValue - (long)tb.BdOffset) / factor;
        if (row.Length >= 8 && Vector256.IsHardwareAccelerated && limit > 0)
        {
            Vector256<int> f = Vector256.Create((int)factor), max = Vector256.Create((1 << range) - 1), lim = Vector256.Create((int)limit), offset = Vector256.Create((int)tb.BdOffset);
            while (row.Length >= 8)
            {
                var v = Vector256.Create((ReadOnlySpan<int>)row);
                if (Vector256.GreaterThanAny(Vector256.Abs(v), lim)) DequantScalar(tb, row[..8], scale, range);
                else Vector256.Min(Vector256.Max((v * f + offset) >> tb.BdShift, ~max), max).CopyTo(row);
                row = row[8..];
            }
        }
        DequantScalar(tb, row, scale, range);
    }

    private static void DequantScalar(TransformBlock tb, Span<int> row, int scale, int range)
    {
        for (int x = 0; x < row.Length; x++)
            if (row[x] != 0) row[x] = ScaleCoeff(tb, row[x], scale, 16, range);
    }

    internal static void Itx2d(VvcFrameCtx fc, TransformBlock tb, int trh, int trv)
    {
        VvcSps sps = fc.Ps.Sps;
        int w = tb.TbWidth;
        int h = tb.TbHeight;
        ulong nzw = (ulong)(tb.MaxScanX + 1);
        ulong nzh = (ulong)(tb.MaxScanY + 1);
        Span<int> shift = [7, 5 + sps.Log2TransformRange - sps.BitDepth];

        if (nzw == 1UL && nzh == 1UL && trh == VVC_DCT2 && trv == VVC_DCT2)
        {
            Span<int> add = [1 << shift[0] - 1, 1 << shift[1] - 1];
            int t = tb.Coeffs[0] * DCT_A + add[0] >> shift[0];
            int dc = t * DCT_A + add[1] >> shift[1];

            tb.Coeffs.Span(w * h).Fill(dc);

            return;
        }

        if (VvcItxSimd.Supports(w, h, sps.Log2TransformRange))
        {
            VvcItxSimd.Run(tb.Coeffs.A!, tb.Coeffs.O, tb.Log2TbWidth, tb.Log2TbHeight, trh, trv, (int)nzw, (int)nzh, shift[1]);
            return;
        }

        if (nzh == 1UL && trv == VVC_DCT2 && sps.Log2TransformRange <= 18)
        {
            for (int x = 0; (ulong)x < nzw; x++)
                tb.Coeffs[x] *= DCT_A;

            ScaleClip(tb.Coeffs, (int)nzw, w, 1, shift[0], sps.Log2TransformRange);

            fc.Vvcdsp.Itx.Itx1d(trh, tb.Log2TbWidth - 1, tb.Coeffs, 1, nzw);
            Scale(tb.Coeffs, tb.Coeffs, w, 1, shift[1]);
            for (int y = 1; y < h; y++)
                (tb.Coeffs + y * w).CopyFrom(tb.Coeffs, w);

            return;
        }

        if (nzw == 1UL && trh == VVC_DCT2 && sps.Log2TransformRange <= 18)
        {
            int add0 = 1 << shift[0] - 1;
            int add1 = 1 << shift[1] - 1;

            fc.Vvcdsp.Itx.Itx1d(trv, tb.Log2TbHeight - 1, tb.Coeffs, w, nzh);
            for (int y = 0; y < h; y++)
            {
                int scaled = tb.Coeffs[y * w] + add0 >> shift[0];
                int t = ClipIntP2(scaled, sps.Log2TransformRange);
                int dc = t * DCT_A + add1 >> shift[1];

                for (int x = 0; x < w; x++)
                    tb.Coeffs[y * w + x] = dc;
            }

            return;
        }

        if (h == 64 && sps.Log2TransformRange > 18)
        {
            for (int x = 0; (ulong)x < nzw; x++)
                VvcInvDct2_64Scaled(tb.Coeffs + x, w, nzh, shift[0], sps.Log2TransformRange);
        }
        else
        {
            for (int x = 0; (ulong)x < nzw; x++)
                fc.Vvcdsp.Itx.Itx1d(trv, tb.Log2TbHeight - 1, tb.Coeffs + x, w, nzh);
            ScaleClip(tb.Coeffs, (int)nzw, w, h, shift[0], sps.Log2TransformRange);
        }

        if (w == 64 && sps.Log2TransformRange > 18)
        {
            for (int y = 0; y < h; y++)
                VvcInvDct2_64Scaled(tb.Coeffs + y * w, 1, nzw, shift[1], 0);
        }
        else
        {
            for (int y = 0; y < h; y++)
                fc.Vvcdsp.Itx.Itx1d(trh, tb.Log2TbWidth - 1, tb.Coeffs + y * w, 1, nzw);
            Scale(tb.Coeffs, tb.Coeffs, w, h, shift[1]);
        }
    }

    internal static void Itx1d(VvcFrameCtx fc, TransformBlock tb, int trh, int trv)
    {
        VvcSps sps = fc.Ps.Sps;
        int w = tb.TbWidth;
        int h = tb.TbHeight;
        ulong nzw = (ulong)(tb.MaxScanX + 1);
        ulong nzh = (ulong)(tb.MaxScanY + 1);

        if ((w > 1 && nzw == 1UL && trh == VVC_DCT2) || (h > 1 && nzh == 1UL && trv == VVC_DCT2))
        {
            int shift = 6 + sps.Log2TransformRange - sps.BitDepth;
            int add = 1 << shift - 1;
            int dc = tb.Coeffs[0] * DCT_A + add >> shift;

            for (int i = 0; i < w * h; i++)
                tb.Coeffs[i] = dc;

            return;
        }

        if ((w == 64 || h == 64) && sps.Log2TransformRange > 18)
            VvcInvDct2_64Scaled(tb.Coeffs, 1, w > 1 ? nzw : nzh, 6 + sps.Log2TransformRange - sps.BitDepth, 0);
        else
        {
            if (w > 1)
                fc.Vvcdsp.Itx.Itx1d(trh, tb.Log2TbWidth - 1, tb.Coeffs, 1, nzw);
            else
                fc.Vvcdsp.Itx.Itx1d(trv, tb.Log2TbHeight - 1, tb.Coeffs, 1, nzh);
            Scale(tb.Coeffs, tb.Coeffs, w, h, 6 + sps.Log2TransformRange - sps.BitDepth);
        }
    }

    internal static void TransformBdpcm(TransformBlock tb, VvcLocal lc, CodingUnit cu)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        int mode = tb.CIdx != 0 ? cu.IntraPredModeC : cu.IntraPredModeY;
        int vertical = mode == INTRA_VERT ? 1 : 0;
        lc.Fc.Vvcdsp.Itx.TransformBdpcm(tb.Coeffs, tb.TbWidth, tb.TbHeight, vertical, sps.Log2TransformRange);
        if (vertical != 0)
            tb.MaxScanY = tb.TbHeight - 1;
        else
            tb.MaxScanX = tb.TbWidth - 1;
    }

    internal static void LmcsScaleChroma(VvcLocal lc, TransformUnit tu, TransformBlock tb, int targetChType)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSh sh = lc.Sc.Sh;
        CodingUnit cu = lc.Cu;
        int cIdx = tb.CIdx;
        bool chType = cIdx > 0;
        int w = tb.TbWidth;
        int h = tb.TbHeight;
        bool chromaScale = chType && sh.R.ShLmcsUsedFlag != 0 && fc.Ps.Ph.R.PhChromaResidualScaleFlag != 0 && w * h > 4;
        int hasJcbcr = tu.JointCbcrResidualFlag != 0 && cIdx != 0 ? 1 : 0;

        for (int j = 0; j < 1 + hasJcbcr; j++)
        {
            bool isJcbcr = j > 0;
            int jcbcrIdx = CB + tu.CodedFlag[1];
            TransformBlock jcbcr = tu.Tbs[jcbcrIdx - tu.Tbs[0].CIdx];
            HPtr<int> coeffs = (isJcbcr ? jcbcr.Coeffs : tb.Coeffs);

            if (j == 0 && hasJcbcr != 0)
            {
                int cSign = 1 - 2 * fc.Ps.Ph.R.PhJointCbcrSignFlag;
                int shift = tu.CodedFlag[1] ^ tu.CodedFlag[2];
                fc.Vvcdsp.Itx.PredResidualJoint(jcbcr.Coeffs, tb.Coeffs, w, h, cSign, shift);
            }
            if (chromaScale)
                fc.Vvcdsp.Intra.LmcsScaleChroma(lc, coeffs, w, h, cu.X0, cu.Y0);
        }
    }

    internal static void AddResidual(VvcLocal lc, TransformUnit tu, int targetChType)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;

        for (int i = 0; i < tu.NbTbs; i++)
        {
            TransformBlock tb = tu.Tbs[i];
            int cIdx = tb.CIdx;
            int chType = cIdx > 0 ? 1 : 0;
            int stride = fc.Frame.Linesize[cIdx];
            bool hasResidual = tb.HasCoeffs != 0 || cu.ActEnabledFlag != 0 || (cIdx != 0 && tu.JointCbcrResidualFlag != 0);
            HPtr<byte> dst = fc.Frame.Data[cIdx] + ((tb.Y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (tb.X0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));

            if (chType == targetChType && hasResidual)
                fc.Vvcdsp.Itx.AddResidual(dst, tb.Coeffs, tb.TbWidth, tb.TbHeight, stride);
        }
    }

    internal static void ItransformCoeffs(VvcLocal lc, TransformUnit tu, int targetChType)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        TransformBlock[] tbs = tu.Tbs;
        bool isActLuma = cu.ActEnabledFlag != 0 && targetChType == 0;

        for (int i = 0; i < tu.NbTbs; i++)
        {
            TransformBlock tb = tbs[i];
            int cIdx = tb.CIdx;
            int chType = cIdx > 0 ? 1 : 0;
            bool doItx = isActLuma || (cu.ActEnabledFlag == 0 && chType == targetChType);

            if (tb.HasCoeffs != 0 && doItx)
            {
                if (cu.BdpcmFlag[tb.CIdx] != 0)
                    TransformBdpcm(tb, lc, cu);
                Dequant(lc, tu, tb);
                if (tb.Ts == 0)
                {
                    int trh = 0, trv = 0;

                    if (cu.ApplyLfnstFlag[cIdx] != 0)
                        IlfnstTransform(lc, tb);
                    DeriveTransformType(fc, lc, tb, ref trh, ref trv);
                    if (tb.TbWidth > 1 && tb.TbHeight > 1)
                        Itx2d(fc, tb, trh, trv);
                    else
                        Itx1d(fc, tb, trh, trv);
                }
                LmcsScaleChroma(lc, tu, tb, targetChType);
            }
        }

        if (isActLuma)
            fc.Vvcdsp.Itx.AdaptiveColorTransform(tbs[0].Coeffs, tbs[1].Coeffs, tbs[2].Coeffs, tbs[0].TbWidth, tbs[0].TbHeight);

        AddResidual(lc, tu, targetChType);
    }

    internal static int Reconstruct(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        int start = cu.TreeType == DUAL_TREE_CHROMA ? 1 : 0;
        int end = fc.Ps.Sps.R.SpsChromaFormatIdc != 0 && cu.TreeType != DUAL_TREE_LUMA ? 1 : 0;
        int ret = 0;

        for (int chType = start; chType <= end; chType++)
        {
            TransformUnit tu = cu.Tus.Head;
            for (int i = 0; tu != null!; i++)
            {
                ret = PredictIntra(lc, tu, i, chType);
                if (ret < 0)
                    return ret;
                ItransformCoeffs(lc, tu, chType);
                tu = tu.Next;
            }
        }
        return 0;
    }

    internal static void IntraBlockCopy(VvcLocal lc, int cIdx)
    {
        CodingUnit cu = lc.Cu;
        PredictionUnit pu = cu.Pu;
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        Mv bv = pu.Mi.Mv[0];
        int hs = sps.Hshift[cIdx];
        int vs = sps.Vshift[cIdx];
        int ps = sps.PixelShift;
        int refX = (cu.X0 >> hs) + (bv.X >> 4 + hs) & (fc.Tab.Sz.IbcBufferWidth >> hs) - 1;
        int refY = (cu.Y0 >> vs) + (bv.Y >> 4 + vs) & (1 << sps.CtbLog2SizeY >> vs) - 1;
        int w = cu.CbWidth >> hs;
        int h = cu.CbHeight >> vs;
        int ibcBufWidth = fc.Tab.Sz.IbcBufferWidth >> hs;    // IbcBufWidthY and IbcBufWidthC
        int rw = Min(w, ibcBufWidth - refX);
        int ibcStride = ibcBufWidth << ps;
        int dstStride = fc.Frame.Linesize[cIdx];
        HPtr<byte> ibcBuf = fc.Tab.IbcVirBuf[cIdx] + ((refX << ps) + (refY + ((cu.Y0 & ~(sps.CtbSizeY - 1)) >> vs)) * ibcStride);
        HPtr<byte> dst = fc.Frame.Data[cIdx] + ((cu.Y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (cu.X0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));

        CopyCtb(dst, ibcBuf, rw << ps, h, dstStride, ibcStride);

        if (w > rw)
        {
            // wrap around, left part
            ibcBuf = fc.Tab.IbcVirBuf[cIdx] + ((0 << ps) + (refY + ((cu.Y0 & ~(sps.CtbSizeY - 1)) >> vs)) * ibcStride);
            dst += (rw << ps);
            CopyCtb(dst, ibcBuf, w - rw << ps, h, dstStride, ibcStride);
        }
    }

    internal static void VvcPredictIbc(VvcLocal lc)
    {
        H266RawSPS rsps = lc.Fc.Ps.Sps.R;

        IntraBlockCopy(lc, 0);
        if (lc.Cu.TreeType == SINGLE_TREE && rsps.SpsChromaFormatIdc != 0)
        {
            IntraBlockCopy(lc, CB);
            IntraBlockCopy(lc, CR);
        }
    }

    internal static void IbcFillVirBuf(VvcLocal lc, CodingUnit cu)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int start = 0, end = 0;

        VvcChannelRange(ref start, ref end, cu.TreeType, sps.R.SpsChromaFormatIdc);

        for (int cIdx = start; cIdx < end; cIdx++)
        {
            int hs = sps.Hshift[cIdx];
            int vs = sps.Vshift[cIdx];
            int ps = sps.PixelShift;
            int x = cu.X0 >> hs & (fc.Tab.Sz.IbcBufferWidth >> hs) - 1;
            int y = cu.Y0 >> vs & (1 << sps.CtbLog2SizeY >> vs) - 1;
            int srcStride = fc.Frame.Linesize[cIdx];
            int ibcStride = fc.Tab.Sz.IbcBufferWidth >> hs << ps;
            HPtr<byte> src = fc.Frame.Data[cIdx] + ((cu.Y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (cu.X0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));
            HPtr<byte> ibcBuf = fc.Tab.IbcVirBuf[cIdx] + ((x << ps) + (y + ((cu.Y0 & ~(sps.CtbSizeY - 1)) >> vs)) * ibcStride);

            CopyCtb(ibcBuf, src, cu.CbWidth >> hs << ps, cu.CbHeight >> vs, ibcStride, srcStride);
        }
    }

    internal static int VvcPaletteDeriveScale(VvcLocal lc, TransformUnit tu, TransformBlock tb)
    {
        VvcSps sps = lc.Fc.Ps.Sps;
        int qpPrimeTsMin = 4 + 6 * sps.R.SpsMinQpPrimeTs;
        int qp = 0;

        DeriveQp(lc, tu, tb);
        qp = Max(qpPrimeTsMin, tb.Qp);
        return LevelScale[Rem6[qp]] << Div6[qp];
    }

    /// <summary>8.4.5.3 Decoding process for palette mode</summary>
    internal static void VvcPredictPalette(VvcLocal lc)
    {
        VvcFrameCtx fc = lc.Fc;
        CodingUnit cu = lc.Cu;
        TransformUnit tu = cu.Tus.Head;
        VvcSps sps = fc.Ps.Sps;
        int ps = sps.PixelShift;

        for (int i = 0; i < tu.NbTbs; i++)
        {
            TransformBlock tb = tu.Tbs[i];
            int cIdx = tb.CIdx;
            int w = tb.TbWidth;
            int h = tb.TbHeight;
            int stride = fc.Frame.Linesize[cIdx];
            HPtr<byte> dst = fc.Frame.Data[cIdx] + ((cu.Y0 >> fc.Ps.Sps.Vshift[cIdx]) * fc.Frame.Linesize[cIdx] + (cu.X0 >> fc.Ps.Sps.Hshift[cIdx] << fc.Ps.Sps.PixelShift));

            PutPalette(dst, stride, tb.Coeffs, w, h, ps);
        }
    }

    internal static int VvcReconstruct(VvcLocal lc, int rs, int rx, int ry)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int xCtb = rx << sps.CtbLog2SizeY;
        int yCtb = ry << sps.CtbLog2SizeY;
        CodingUnit cu = fc.Tab.Units[rs].Head;
        int ret = 0;

        lc.NumRas[0] = lc.NumRas[1] = 0;
        lc.DoneRows.AsSpan().Clear();
        lc.DoneColumns.AsSpan().Clear();
        lc.Lmcs.XVpdu = -1;
        lc.Lmcs.YVpdu = -1;
        VvcDecodeNeighbour(lc, xCtb, yCtb, rx, ry, rs);
        while (cu != null)
        {
            lc.Cu = cu;

            if (cu.CiipFlag != 0)
                VvcPredictCiip(lc);
            else if (cu.PredMode == MODE_IBC)
                VvcPredictIbc(lc);
            else if (cu.PredMode == MODE_PLT)
                VvcPredictPalette(lc);
            if (cu.CodedFlag != 0)
                ret = Reconstruct(lc);
            else
            {
                if (cu.TreeType != DUAL_TREE_CHROMA)
                {
                    ret = AddReconstructedArea(lc, 0, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
                    if (ret < 0)
                        return ret;
                }
                if (sps.R.SpsChromaFormatIdc != 0 && cu.TreeType != DUAL_TREE_LUMA)
                {
                    ret = AddReconstructedArea(lc, CHROMA, cu.X0, cu.Y0, cu.CbWidth, cu.CbHeight);
                    if (ret < 0)
                        return ret;
                }
            }
            if (sps.R.SpsIbcEnabledFlag != 0)
                IbcFillVirBuf(lc, cu);
            cu = cu.Next;
        }

        return ret;
    }
}
