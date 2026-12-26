// Port of libavcodec/vvc/intra_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

/// <summary>Intra prediction, cross-component prediction and chroma residual scaling.</summary>
internal sealed partial class VvcDsp<P>
{
    private const int MAX_TB_SIZE = 64, MAX_PICK_POS = 4, TOP = 0, LEFT = 1, LUMA = 0;

    /// <summary>Reference samples of a block with room for negative indices.</summary>
    private sealed class EdgeParams
    {
        public Pix<P> Top, Left;
        public int FilterFlag;
        public readonly byte[] LeftArray = new byte[EdgeSize], FilteredLeftArray = new byte[EdgeSize], TopArray = new byte[EdgeSize], FilteredTopArray = new byte[EdgeSize];
        private const int EdgeSize = 2 * (6 * MAX_TB_SIZE + 5) + 64;
    }

    private readonly EdgeParams _edge = new();
    private readonly byte[] _dsy = new byte[2 * MAX_TB_SIZE * MAX_TB_SIZE + 64];

    private static void Extend(Pix<P> p, int v, int n)
    {
        if (n > 0) Splat(p, v, n);
    }

    private static void Splat(Pix<P> p, int v, int n)
    {
        var d = p.Bytes(n);
        if (P.Size == 1)
        {
            Simd.Fill(d, (byte)v);
            return;
        }
        var x = Vector256.Create((ushort)v).AsByte();
        for (; d.Length >= 32; d = d[32..]) x.CopyTo(d);
        if (d.Length >= 16)
        {
            x.GetLower().CopyTo(d);
            d = d[16..];
        }
        for (; d.Length >= 2; d = d[2..]) BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)v);
    }

    /// <summary>A column of samples as a row.</summary>
    private static void CopyColumn(Pix<P> src, int stride, Pix<P> dst, int n)
    {
        if (n <= 0) return;
        var d = dst.Bytes(n);
        byte[] a = src.A;
        int o = src.O;
        stride *= P.Size;
        if (P.Size == 1)
            for (int i = 0; i < d.Length; i++, o += stride) d[i] = a[o];
        else
            for (; d.Length >= 2; d = d[2..], o += stride) BinaryPrimitives.WriteUInt16LittleEndian(d, BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(a, o, 2)));
    }

    private void CclmLinearPred(VvcFrameCtx fc, int x0, int y0,
        int w, int h, Pix<P> pdsy, Ptr<int> a, Ptr<int> b, Ptr<int> k)
    {
        VvcSps sps = fc.Ps.Sps;
        for (int i = 0; i < VVC_MAX_SAMPLE_ARRAYS - 1; i++) {
            int cIdx = i + 1;
            int stride = fc.Frame.Linesize[cIdx] >> P.Size - 1;
            Pix<P> src = new Pix<P>(fc.Frame.Data[cIdx]) + (x0 >> sps.Hshift[cIdx]) + (y0 >> sps.Vshift[cIdx]) * stride;
            if (Simd256 && w >= 4)
            {
                CclmLinearAvx2(pdsy.A, src, stride, w, h, a[i], b[i], k[i]);
                continue;
            }
            for (int y = 0; y < h; y++) {
                for (int x = 0; x < w; x++) {
                    int dsy = pdsy[y * w + x];
                    int pred = ((dsy * a[i]) >> k[i]) + b[i];
                    src[x + stride * (y)] = Clip(pred);
                }
            }
        }
    }

    private void CclmGetParamsDefault(Ptr<int> a, Ptr<int> b, Ptr<int> k)
    {
        for (int i = 0; i < 2; i++) {
            a[i] = k[i] = 0;
            b[i] = 1 << (P.Depth - 1);
        }
    }

    private int CclmGetSelectPos(VvcLocal lc,
        int x, int y, int w, int h, int availT, int availL,
        Span<int> cnt, Span<int> pos)
    {
        int mode = lc.Cu.IntraPredModeC;
        int numIs4 = availT == 0 || availL == 0 || mode != INTRA_LT_CCLM ? 1 : 0;
        InlineArray2<int> numSampBuf = default;
        Span<int> numSamp = numSampBuf;

        if (mode == INTRA_LT_CCLM) {
            numSamp[TOP]  = availT != 0 ? w : 0;
            numSamp[LEFT] = availL != 0 ? h : 0;
        } else {
            numSamp[TOP] = (availT != 0 && mode == INTRA_T_CCLM) ? VvcGetTopAvailable(lc,  x, y, w + Math.Min(w, h), 1) : 0;
            numSamp[LEFT] = (availL != 0 && mode == INTRA_L_CCLM) ? VvcGetLeftAvailable(lc, x, y, h + Math.Min(w, h), 1) : 0;
        }
        if (numSamp[TOP] == 0 && numSamp[LEFT] == 0) {
            return 0;
        }
        for (int i = TOP; i <= LEFT; i++) {
            int start = numSamp[i] >> (2 + numIs4);
            int step  = Math.Max(1, numSamp[i] >> (1 + numIs4)) ;
            cnt[i] = Math.Min(numSamp[i], (1 + numIs4) << 1);
            for (int c = 0; c < cnt[i]; c++)
                pos[i * 4 + c] = start + c * step;
        }
        return 1;
    }

    private void CclmSelectLuma444(Pix<P> src, int step,
        int cnt, Span<int> pos,  Span<int> selLuma)
    {
        for (int i = 0; i < cnt; i++)
            selLuma[i] = src[pos[i] * step];
    }

    private void CclmSelectLuma(VvcFrameCtx fc,
        int x0, int y0, int availT, int availL, Span<int> cnt, Span<int> pos,
        Span<int> selLuma)
    {
        VvcSps sps = fc.Ps.Sps;

        bool bCtuBoundary = ZeroExtend(y0, sps.CtbLog2SizeY) == 0;
        int hs = sps.Hshift[1];
        int vs = sps.Vshift[1];
        int stride = fc.Frame.Linesize[0] >> P.Size - 1;

        if (hs == 0 && vs == 0) {
            Pix<P> src = new Pix<P>(fc.Frame.Data[0]) + x0 + y0 * stride;
            CclmSelectLuma444(src - availT * stride, 1, cnt[TOP], pos.Slice(TOP * 4, 4), selLuma);
            CclmSelectLuma444(src - availL, stride, cnt[LEFT], pos.Slice(LEFT * 4, 4), selLuma[cnt[TOP]..]);
        } else {
            // top
            if (vs != 0 && !bCtuBoundary) {
                Pix<P> source = new Pix<P>(fc.Frame.Data[0]) + x0 + (y0 - 2) * stride;
                for (int i = 0; i < cnt[TOP]; i++) {
                    int x = pos[TOP * 4 + i] << hs;
                    Pix<P> src = source + x;
                    bool hasLeft = x != 0 || availL != 0;
                    int l = hasLeft ? src[-1 + stride * (0)] : src[0 + stride * (0)];
                    if (sps.R.SpsChromaVerticalCollocatedFlag != 0) {
                        selLuma[i] = (src[0 + stride * (-1)] + l + 4 * src[0 + stride * (0)] + src[1 + stride * (0)] + src[0 + stride * (1)] + 4) >> 3;
                    } else {
                        int l1 = hasLeft ? src[-1 + stride * (1)] : src[0 + stride * (1)];
                        selLuma[i] = (l + l1 + 2 * (src[0 + stride * (0)] + src[0 + stride * (1)]) + src[1 + stride * (0)] + src[1 + stride * (1)] + 4) >> 3;
                    }
                }
            } else {
                Pix<P> source = new Pix<P>(fc.Frame.Data[0]) + x0 + (y0 - 1) * stride;
                for (int i = 0; i < cnt[TOP]; i++) {
                    int x = pos[TOP * 4 + i] << hs;
                    Pix<P> src = source + x;
                    bool hasLeft = x != 0 || availL != 0;
                    int l = hasLeft ? src[-1 + stride * (0)] : src[0 + stride * (0)];
                    selLuma[i] = (l + 2 * src[0 + stride * (0)] + src[1 + stride * (0)] + 2) >> 2;
                }
            }

            // left
            {
                Pix<P> left;
                Pix<P> source = new Pix<P>(fc.Frame.Data[0]) + x0 + y0 * stride - (1 + hs) * availL;
                left = source - availL;

                for (int i = 0; i < cnt[LEFT]; i++) {
                    int y = pos[LEFT * 4 + i] << vs;
                    int offset = y * stride;
                    Pix<P> l   = left + offset;
                    Pix<P> src = source + offset;
                    int pred;
                    if (vs == 0) {
                        pred = (l[0] + 2 * src[0 + stride * (0)] + src[1 + stride * (0)] + 2) >> 2;
                    } else {
                        if (sps.R.SpsChromaVerticalCollocatedFlag != 0) {
                            bool hasTop = y != 0 || availT != 0;
                            int t = hasTop ? src[0 + stride * (-1)] : src[0 + stride * (0)];
                            pred = (l[0] + t + 4 * src[0 + stride * (0)] + src[1 + stride * (0)] + src[0 + stride * (1)] + 4) >> 3;
                        } else {
                            pred = (l[0] + l[stride] + 2 * src[0 + stride * (0)] + 2 * src[0 + stride * (1)] + src[1 + stride * (0)] + src[1 + stride * (1)] + 4) >> 3;
                        }
                    }
                    selLuma[i + cnt[TOP]] = pred;
                }
            }
        }
    }

    private void CclmSelectChroma(VvcFrameCtx fc,
        int x, int y, Span<int> cnt, Span<int> pos,
        Span<int> sel)
    {
        for (int cIdx = 1; cIdx < VVC_MAX_SAMPLE_ARRAYS; cIdx++) {
            int stride = fc.Frame.Linesize[cIdx] >> P.Size - 1;

            //top
            Pix<P> src = new Pix<P>(fc.Frame.Data[cIdx]) + x + (y - 1)* stride;
            for (int i = 0; i < cnt[TOP]; i++) {
                sel[cIdx * 8 + i] = src[pos[TOP * 4 + i]];
            }

            //left
            src = new Pix<P>(fc.Frame.Data[cIdx]) + x - 1 + y * stride;
            for (int i = 0; i < cnt[LEFT]; i++) {
                sel[cIdx * 8 + i + cnt[TOP]] = src[pos[LEFT * 4 + i] * stride];
            }
        }
    }

    private int CclmSelectSamples(VvcLocal lc,
        int x0, int y0, int w, int h, int availT, int availL,
        Span<int> sel)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcSps sps   = fc.Ps.Sps;
        int x  = x0 >> sps.Hshift[1];
        int y  = y0 >> sps.Vshift[1];
        InlineArray2<int> cntBuf = default;
        Span<int> cnt = cntBuf;
        InlineArray8<int> posBuf = default;
        Span<int> pos = posBuf;


        if (CclmGetSelectPos(lc, x, y, w, h, availT, availL, cnt, pos) == 0)
            return 0;

        CclmSelectLuma(fc, x0, y0, availT, availL, cnt, pos, sel[..8]);
        CclmSelectChroma(fc, x, y, cnt, pos, sel);

        if (cnt[TOP] + cnt[LEFT] == 2) {
            for (int cIdx = 0; cIdx < VVC_MAX_SAMPLE_ARRAYS; cIdx++) {
                sel[cIdx * 8 + 3] = sel[cIdx * 8 + 0];
                sel[cIdx * 8 + 2] = sel[cIdx * 8 + 1];
                sel[cIdx * 8 + 0] = sel[cIdx * 8 + 1];
                sel[cIdx * 8 + 1] = sel[cIdx * 8 + 3];
            }
        }
        return 1;
    }

    private void CclmGetMinMax(
        Span<int> sel, Ptr<int> min, Ptr<int> max)
    {
        Span<int> minGrpIdx = [ 0, 2 ];
        Span<int> maxGrpIdx = [ 1, 3 ];

        if (sel[LUMA * 8 + minGrpIdx[0]] > sel[LUMA * 8 + minGrpIdx[1]])
            (minGrpIdx[0], minGrpIdx[1]) = (minGrpIdx[1], minGrpIdx[0]);
        if (sel[LUMA * 8 + maxGrpIdx[0]] > sel[LUMA * 8 + maxGrpIdx[1]])
            (maxGrpIdx[0], maxGrpIdx[1]) = (maxGrpIdx[1], maxGrpIdx[0]);
        if (sel[LUMA * 8 + minGrpIdx[0]] > sel[LUMA * 8 + maxGrpIdx[1]]) {
            (minGrpIdx[0], maxGrpIdx[0]) = (maxGrpIdx[0], minGrpIdx[0]);
            (minGrpIdx[1], maxGrpIdx[1]) = (maxGrpIdx[1], minGrpIdx[1]);
        }
        if (sel[LUMA * 8 + minGrpIdx[1]] > sel[LUMA * 8 + maxGrpIdx[0]])
            (minGrpIdx[1], maxGrpIdx[0]) = (maxGrpIdx[0], minGrpIdx[1]);
        for (int cIdx = 0; cIdx < VVC_MAX_SAMPLE_ARRAYS; cIdx++) {
            max[cIdx] = (sel[cIdx * 8 + maxGrpIdx[0]] + sel[cIdx * 8 + maxGrpIdx[1]] + 1) >> 1;
            min[cIdx] = (sel[cIdx * 8 + minGrpIdx[0]] + sel[cIdx * 8 + minGrpIdx[1]] + 1) >> 1;
        }
    }

    private void CclmGetParams(VvcLocal lc,
        int x0, int y0, int w, int h, int availT, int availL,
        Ptr<int> a, Ptr<int> b, Ptr<int> k)
    {
        Span<int> sel = stackalloc int[VVC_MAX_SAMPLE_ARRAYS * 8 + MAX_PICK_POS * 2];
        InlineArray3<int> maxBuf = default;
        Span<int> max = maxBuf;
        InlineArray3<int> minBuf = default;
        Span<int> min = minBuf;
        int diff;

        if (CclmSelectSamples(lc, x0, y0, w, h, availT, availL, sel) == 0) {
            CclmGetParamsDefault(a, b, k);
            return;
        }

        CclmGetMinMax(sel, min, max);

        diff = max[LUMA] - min[LUMA];
        if (diff == 0) {
            for (int i = 0; i < 2; i++) {
                a[i] = k[i] = 0;
                b[i] = min[i + 1];
            }
            return;
        }
        for (int i = 0; i < 2; i++) {
            ReadOnlySpan<int> divSigTable = [0, 7, 6, 5, 5, 4, 4, 3, 3, 2, 2, 1, 1, 1, 1, 0];
            int diffc = max[i + 1] - min[i + 1];
            int  x = Log2(diff);
            int  y, v, sign, add;
            int normDiff = ((diff << 4) >> x) & 15;
            x += (normDiff != 0) ? 1 : 0;
            y = Math.Abs(diffc) > 0 ? Log2(Math.Abs(diffc)) + 1 : 0;
            v = divSigTable[normDiff] | 8;
            add = (1 << y >> 1);
            a[i] = (diffc * v + add) >> y;
            k[i] = Math.Max(1, 3 + x -y);
            sign = Math.Sign(a[i]);
            a[i] = ((3 + x - y) < 1) ?  sign * 15 : a[i];
            b[i] = min[i + 1] - ((a[i] * min[0]) >> k[i]);
        }

    }

    private void CclmGetLumaRecPixels(VvcFrameCtx fc,
        int x0, int y0, int w, int h, int availT, int availL,
        Pix<P> pdsy)
    {
        int hs            = fc.Ps.Sps.Hshift[1];
        int vs            = fc.Ps.Sps.Vshift[1];
        int stride  = fc.Frame.Linesize[0] >> P.Size - 1;
        Pix<P> source     = new Pix<P>(fc.Frame.Data[0]) + x0 + y0 * stride;
        Pix<P> left       = source - availL;
        Pix<P> top        = source - availT * stride;

        VvcSps sps = fc.Ps.Sps;
        if (hs == 0 && vs == 0) {
            for (int i = 0; i < h; i++)
                (pdsy + i * w).CopyFrom(source + i * stride, w);
            return;
        }
        bool collocated = vs != 0 && sps.R.SpsChromaVerticalCollocatedFlag != 0;
        int columns = w;
        if (Simd256 && w >= 4 && (availT != 0 || !collocated)) {
            CclmLumaAvx2(source, stride, pdsy.A, w, h, vs != 0, collocated);
            if (availL != 0)
                return;
            columns = 1; // the one that has nothing to its left
        }
        for (int i = 0; i < h; i++) {
            Pix<P> src  = source;
            Pix<P> l = left;
            Pix<P> t = top;
            if (vs == 0) {
                for (int j = 0; j < columns; j++) {
                    int pred  = (l[0] + 2 * src[0 + stride * (0)] + src[1 + stride * (0)] + 2) >> 2;
                    pdsy[i * w + j] = pred;
                    src += 2;
                    l = src - 1;
                }

            } else {
                if (sps.R.SpsChromaVerticalCollocatedFlag != 0)  {
                    for (int j = 0; j < columns; j++) {
                        int pred  = (l[0] + t[0] + 4 * src[0 + stride * (0)] + src[1 + stride * (0)] + src[0 + stride * (1)] + 4) >> 3;
                        pdsy[i * w + j] = pred;
                        src += 2;
                        t += 2;
                        l = src - 1;
                    }
                } else {
                    for (int j = 0; j < columns; j++) {
                        int pred  = (l[0] + l[stride] + 2 * src[0 + stride * (0)] + 2 * src[0 + stride * (1)] + src[1 + stride * (0)] + src[1 + stride * (1)] + 4) >> 3;

                        pdsy[i * w + j] = pred;
                        src += 2;
                        l = src - 1;
                    }
                }
            }
            source += (stride << vs);
            left   += (stride << vs);
            top    = source - stride;
        }
    }

    private void CclmPredDefault(VvcFrameCtx fc,
        int x, int y, int w, int h, int availT, int availL)
    {
        for (int cIdx = 1; cIdx < VVC_MAX_SAMPLE_ARRAYS; cIdx++) {
            int stride = fc.Frame.Linesize[cIdx] >> P.Size - 1;
            Pix<P> dst = new Pix<P>(fc.Frame.Data[cIdx]) + x + y * stride;
            for (int i = 0; i < h; i++) {
                for (int j = 0; j < w; j++) {
                    dst[j] = 1 << (P.Depth - 1);
                }
                dst += stride;
            }
        }
    }

    //8.4.5.2.14 Specification of INTRA_LT_CCLM, INTRA_L_CCLM and INTRA_T_CCLM intra prediction mode
    internal override void IntraCclmPred(VvcLocal lc, int x0, int y0,
        int width, int height)
    {
        VvcFrameCtx fc     = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        int availT = VvcGetTopAvailable(lc, x0, y0, 1, 0);
        int availL = VvcGetLeftAvailable(lc, x0, y0, 1, 0);
        int hs = sps.Hshift[1];
        int vs = sps.Vshift[1];
        int x  = x0 >> hs;
        int y  = y0 >> vs;
        int w  = width >> hs;
        int h  = height >> vs;
        InlineArray2<int> aBuf = default;
        Span<int> a = aBuf;
        InlineArray2<int> bBuf = default;
        Span<int> b = bBuf;
        InlineArray2<int> kBuf = default;
        Span<int> k = kBuf;

        Pix<P> dsy = new Pix<P>(_dsy);
        if (availT == 0 && availL == 0) {
            CclmPredDefault(fc, x, y, w, h, availT, availL);
            return;
        }
        CclmGetLumaRecPixels(fc, x0, y0, w, h, availT, availL, dsy);
        CclmGetParams (lc, x0, y0, w, h, availT, availL, a, b, k);
        CclmLinearPred(fc, x0, y0, w, h, dsy, a, b, k);
    }

    private int LmcsSumSamples(Pix<P> start, int stride, int avail, int targetSize)
    {
        int size = Math.Min(avail, targetSize);
        int sum = 0;
        for (int i = 0; i < size; i++) {
            sum += start[0];
            start += stride;
        }
        sum += start[-stride] * (targetSize - size);
        return sum;
    }

    // 8.7.5.3 Picture reconstruction with luma dependent chroma residual scaling process for chroma samples
    private int LmcsDeriveChromaScale(VvcLocal lc, int x0, int y0)
    {
        VvcFrameCtx fc = lc.Fc;
        VvcLmcs lmcs = fc.Ps.Lmcs;
        int sizeY    = Math.Min((int)fc.Ps.Sps.CtbSizeY, 64);

        int x = x0 & ~(sizeY - 1);
        int y = y0 & ~(sizeY - 1);
        if (lc.Lmcs.XVpdu != x || lc.Lmcs.YVpdu != y) {
            int cnt = 0, luma = 0, i;
            Pix<P> src = new Pix<P>(fc.Frame.Data[LUMA] + y * fc.Frame.Linesize[LUMA] + (x << fc.Ps.Sps.PixelShift));
            int stride = fc.Frame.Linesize[LUMA] >> P.Size - 1;
            int availT = VvcGetTopAvailable(lc, x, y, 1, 0);
            int availL = VvcGetLeftAvailable(lc, x, y, 1, 0);
            if (availL != 0) {
                luma += LmcsSumSamples(src - 1, stride, fc.Ps.Pps.Height - y, sizeY);
                cnt = sizeY;
            }
            if (availT != 0) {
                luma += LmcsSumSamples(src - stride, 1, fc.Ps.Pps.Width - x, sizeY);
                cnt += sizeY;
            }
            if (cnt != 0)
                luma = (luma + (cnt >> 1)) >> Log2(cnt);
            else
                luma = 1 << (P.Depth - 1);

            for (i = lmcs.MinBinIdx; i <= lmcs.MaxBinIdx; i++) {
                if (luma < lmcs.Pivot[i + 1])
                    break;
            }
            i = Math.Min(i, LMCS_MAX_BIN_SIZE - 1);

            lc.Lmcs.ChromaScale = lmcs.ChromaScaleCoeff[i];
            lc.Lmcs.XVpdu = x;
            lc.Lmcs.YVpdu = y;
        }
        return lc.Lmcs.ChromaScale;
    }

    // 8.7.5.3 Picture reconstruction with luma dependent chroma residual scaling process for chroma samples
    internal override void LmcsScaleChroma(VvcLocal lc, Ptr<int> coeff,
        int width, int height, int x0Cu, int y0Cu)
    {
        int chromaScale = LmcsDeriveChromaScale(lc, x0Cu, y0Cu);

        if (Simd256 && width * height >= 8)
        {
            var c = coeff.Span(width * height);
            Vector256<int> scale = Vector256.Create(chromaScale), max = Vector256.Create((1 << P.Depth) - 1), min = ~max, round = Vector256.Create(1 << 10);
            for (; c.Length >= 8; c = c[8..])
            {
                var v = Vector256.Min(Vector256.Max(Vector256.Create((ReadOnlySpan<int>)c), min), max);
                var sign = v >> 31;
                v = (Vector256.Abs(v) * scale + round) >> 11;
                ((v ^ sign) - sign).CopyTo(c);
            }
            return;
        }
        for (int y = 0; y < height; y++) {
            for (int x = 0; x < width; x++) {
                int c = ClipIntp2(coeff[0], P.Depth);

                if (c > 0)
                    coeff[0] = (c * chromaScale + (1 << 10)) >> 11;
                else
                    coeff[0] = -((-c * chromaScale + (1 << 10)) >> 11);
                coeff = coeff + 1;
            }
        }
    }

    private void RefFilter(Pix<P> left, Pix<P> top,
        Pix<P> filteredLeft, Pix<P> filteredTop, int leftSize, int topSize,
        int unfilterLastOne)
    {
        filteredLeft[-1] = filteredTop[-1] = (left[0] +  2 * left[-1] + top[0] + 2 ) >> 2;
        if (Simd256) {
            SmoothAvx2(left, filteredLeft, leftSize - unfilterLastOne);
            SmoothAvx2(top, filteredTop, topSize - unfilterLastOne);
        } else {
            for (int i = 0; i < leftSize - unfilterLastOne; i++) {
                filteredLeft[i] = (left[i- 1] + 2 * left[i] + left[i + 1] + 2) >> 2;
            }
            for (int i = 0; i < topSize - unfilterLastOne; i++) {
                filteredTop[i] = (top[i-1] + 2 * top[i] + top[i + 1] + 2) >> 2;
            }
        }
        if (unfilterLastOne != 0) {
            filteredTop[topSize - 1] = top[topSize - 1];
            filteredLeft[leftSize - 1] = left[leftSize - 1];
        }
    }

    private void PrepareIntraEdgeParams(VvcLocal lc,
        EdgeParams edge, Pix<P> src, int stride,
        int x, int y, int w, int h, int cIdx, int isIntraMip,
        int mode, int refIdx, int needPdpc)
    {
        CodingUnit cu = lc.Cu;
        int refFilterFlag = isIntraMip != 0 ? 0 : VvcRefFilterFlagDerive(mode);
        int filterFlag = refIdx == 0 && w * h > 32 && cIdx == 0 &&
            cu.IspSplitType == ISP_NO_SPLIT && refFilterFlag != 0 ? 1 : 0;
        int candUpLeft      = lc.Na.CandUpLeft;
        Pix<P> left = new Pix<P>(edge.LeftArray) + MAX_TB_SIZE + 3;
        Pix<P> top = new Pix<P>(edge.TopArray) + MAX_TB_SIZE + 3;
        Pix<P> filteredLeft = new Pix<P>(edge.FilteredLeftArray) + MAX_TB_SIZE + 3;
        Pix<P> filteredTop = new Pix<P>(edge.FilteredTopArray) + MAX_TB_SIZE + 3;
        int refLine = refIdx == 3 ? -4 : (-1 - refIdx);
        int leftSize, topSize, unfilterLeftSize, unfilterTopSize;
        int leftAvailable, topAvailable;
        int refw = 0, refh = 0;
        int intraPredAngle = 0, invAngle = 0;

        if (isIntraMip != 0 || mode == INTRA_PLANAR) {
            leftSize = h + 1;
            topSize  = w + 1;
            unfilterLeftSize = leftSize + filterFlag;
            unfilterTopSize  = topSize  + filterFlag;
        } else if (mode == INTRA_DC) {
            unfilterLeftSize = leftSize = h;
            unfilterTopSize = topSize  = w;
        } else if (mode == INTRA_VERT) {
            //we may need 1 int to predict the top left.
            unfilterLeftSize = leftSize = needPdpc != 0 ? h : 1;
            unfilterTopSize = topSize  = w;
        } else if (mode == INTRA_HORZ) {
            unfilterLeftSize = leftSize = h;
            //even needPdpc == 0, we may need 1 int to predict the top left.
            unfilterTopSize = topSize = needPdpc != 0 ? w : 1;
        } else {
            if (cu.IspSplitType == ISP_NO_SPLIT || cIdx != 0) {
                refw = w * 2;
                refh = h * 2;
            } else {
                refw = cu.CbWidth + w;
                refh = cu.CbHeight + h;
            }
            intraPredAngle = VvcIntraPredAngleDerive(mode);
            invAngle = VvcIntraInvAngleDerive(intraPredAngle);
            unfilterTopSize = topSize  = refw;
            unfilterLeftSize = leftSize = refh;
        }

        leftAvailable = VvcGetLeftAvailable(lc, x, y, unfilterLeftSize, cIdx);
        CopyColumn(src + refLine, stride, left, leftAvailable);

        topAvailable = VvcGetTopAvailable(lc, x, y, unfilterTopSize, cIdx);
        top.CopyFrom(src + refLine * stride, topAvailable);

        for (int i = -1; i >= refLine; i--) {
            if (candUpLeft != 0) {
                left[i] = src[refLine + stride * (i)];
                top[i]  = src[i + stride * (refLine)];
            } else if (leftAvailable != 0) {
                left[i] = top[i] = left[0];
            } else if (topAvailable != 0) {
                left[i] = top[i] = top[0];
            } else {
                left[i] = top[i] = 1 << (P.Depth - 1);
            }
        }

        Extend(top + topAvailable, top[topAvailable-1], unfilterTopSize - topAvailable);
        Extend(left + leftAvailable, left[leftAvailable-1], unfilterLeftSize - leftAvailable);

        if (refFilterFlag != 0) {
            if (refIdx == 0 && w * h > 32 && cIdx == 0 && cu.IspSplitType == ISP_NO_SPLIT ) {
                int unfilterLastOne = leftSize == unfilterLeftSize ? 1 : 0;
                RefFilter(left, top, filteredLeft, filteredTop, unfilterLeftSize, unfilterTopSize, unfilterLastOne);
                left = filteredLeft;
                top  = filteredTop;
            }
        }
        if (isIntraMip == 0 && mode != INTRA_PLANAR && mode != INTRA_DC) {
            if (refFilterFlag != 0 || refIdx != 0 || cu.IspSplitType != ISP_NO_SPLIT) {
                edge.FilterFlag = 0;
            } else {
                int minDistVerHor = Math.Min(Math.Abs(mode - 50), Math.Abs(mode - 18));
                ReadOnlySpan<int> intraHorVerDistThres = [24, 14, 2, 0, 0];
                int ntbs = (Log2(w) + Log2(h)) >> 1;
                edge.FilterFlag = minDistVerHor > intraHorVerDistThres[ntbs - 2] ? 1 : 0;
            }

            if (mode != INTRA_VERT && mode != INTRA_HORZ) {
                if (mode >= INTRA_DIAG) {
                    if (intraPredAngle < 0) {
                        Pix<P> p = top - (refIdx + 1);
                        for (int j = -h; j < 0; j++) {
                            int idx = -1 - refIdx + Math.Min((j * invAngle + 256) >> 9, h);
                            p[j] = left[idx];
                        }
                    } else {
                        for (int i = refw; i <= refw + Math.Max(1, w/h) * refIdx + 1; i++)
                            top[i] = top[refw - 1];
                    }
                } else {
                    if (intraPredAngle < 0) {
                        Pix<P> p = left - (refIdx + 1);
                        for (int j = -w; j < 0; j++) {
                            int idx = -1 - refIdx + Math.Min((j * invAngle + 256) >> 9, w);
                            p[j] = top[idx];
                        }
                    } else {
                        for (int i = refh; i <= refh + Math.Max(1, h/w) * refIdx + 1; i++)
                            left[i] = left[refh - 1];
                    }
                }
            }
        }
        edge.Left = left;
        edge.Top  = top;
    }

    private void PredPdpc(Pix<P> src, Pix<P> top, Pix<P> left,
                                int w, int h, int stride, int mode)
    {
        if (Simd256) {
            PdpcAvx2(src, top, left, w, h, stride, mode);
            return;
        }
        int scale = (Log2(w) + Log2(h) - 2) >> 2;
        int nw    = Math.Min(w, 3 << scale);
        int nh    = Math.Min(h, 3 << scale);

        if (mode == INTRA_VERT) {
            for (int y = 0; y < h; y++) {
                int l = left[y] - left[-1];
                for (int x = 0; x < nw; x++) {
                    int wl = 32 >> ((x << 1) >> scale);
                    src[x + stride * (y)]    = Clip(src[x + stride * (y)] + ((wl * l + 32) >> 6));
                }
            }
        } else if (mode == INTRA_HORZ) {
            for (int y = 0; y < nh; y++) {
                int wt = 32 >> ((y << 1) >> scale);
                for (int x = 0; x < w; x++) {
                    int t = top[x] - top[-1];
                    src[x + stride * (y)]   = Clip(src[x + stride * (y)] + ((wt * t + 32) >> 6));
                }
            }
        } else {
            for (int y = 0; y < h; y++) {
                int wt  = y < nh ? 32 >> ((y << 1) >> scale) : 0;
                int end = wt != 0 ? w : nw;
                int l   = left[y];
                for (int x = 0; x < end; x++) {
                    int wl  = x < nw ? 32 >> ((x << 1) >> scale) : 0;
                    int val = src[x + stride * (y)];
                    src[x + stride * (y)]     = Clip(val + ((wl * (l - val) + wt * (top[x] - val) + 32) >> 6));
                }
            }
        }
    }

    //8.4.1 General decoding process for coding units coded in intra prediction mode
    internal override void IntraPred(VvcLocal lc, int x0, int y0,
        int width, int height, int cIdx)
    {
        VvcFrameCtx fc     = lc.Fc;
        VvcSps sps = fc.Ps.Sps;
        VvcPps pps = fc.Ps.Pps;
        CodingUnit cu = lc.Cu;
        int log2MinCbSize    = sps.MinCbLog2SizeY;
        int minCbWidth        = pps.MinCbWidth;
        int xCb                = x0 >> log2MinCbSize;
        int yCb                = y0 >> log2MinCbSize;

        int hshift = fc.Ps.Sps.Hshift[cIdx];
        int vshift = fc.Ps.Sps.Vshift[cIdx];
        int x = x0 >> hshift;
        int y = y0 >> vshift;
        int w = width >> hshift;
        int h = height >> vshift;
        int stride = fc.Frame.Linesize[cIdx] >> P.Size - 1;

        int predMode = cIdx != 0 ? cu.IntraPredModeC : cu.IntraPredModeY;
        int mode = VvcWideAngleModeMapping(cu, w, h, cIdx, predMode);

        int intraMipFlag  = fc.Tab.Imf[yCb * minCbWidth + xCb];
        int isIntraMip    = intraMipFlag != 0 && (cIdx == 0 || cu.MipChromaDirectFlag != 0) ? 1 : 0;
        int refIdx = cIdx != 0 ? 0 : cu.IntraLumaRefIdx;
        int needPdpc = VvcNeedPdpc(w, h, (byte)cu.BdpcmFlag[cIdx], mode, refIdx);


        Pix<P> src = new Pix<P>(fc.Frame.Data[cIdx]) + x + y * stride;
        EdgeParams edge = _edge;

        PrepareIntraEdgeParams(lc, edge, src, stride, x, y, w, h, cIdx, isIntraMip, mode, refIdx, needPdpc);

        if (isIntraMip != 0) {
            PredMip(src, edge.Top, edge.Left, w, h, stride, (intraMipFlag >> 2) & 0xF, (intraMipFlag >> 1) & 1);
        } else if (mode == INTRA_PLANAR) {
            PredPlanar(src, edge.Top, edge.Left, w, h, stride);
        } else if (mode == INTRA_DC) {
            PredDc(src, edge.Top, edge.Left, w, h, stride);
        } else if (mode == INTRA_VERT) {
            PredV(src, edge.Top, w, h, stride);
        } else if (mode == INTRA_HORZ) {
            PredH(src, edge.Left, w, h, stride);
        } else {
            if (mode >= INTRA_DIAG) {
                PredAngularV(src, edge.Top, edge.Left,
                                      w, h, stride, cIdx, mode, refIdx,
                                      edge.FilterFlag, needPdpc);
            } else {
                PredAngularH(src, edge.Top, edge.Left,
                                      w, h, stride, cIdx, mode, refIdx,
                                      edge.FilterFlag, needPdpc);
            }
        }
        if (needPdpc != 0) {
            //8.4.5.2.15 Position-dependent intra prediction sample filtering process
            if (isIntraMip == 0 && (mode == INTRA_PLANAR || mode == INTRA_DC ||
                mode == INTRA_VERT || mode == INTRA_HORZ)) {
                PredPdpc(src, edge.Top, edge.Left,
                                w, h, stride, mode);
            }
        }
    }

    //8.4.5.2.11 Specification of INTRA_PLANAR intra prediction mode
    private void PredPlanar(Pix<P> src, Pix<P> top,
        Pix<P> left, int w, int h, int stride)
    {
        if (Simd256 && w >= 4) {
            PlanarAvx2(src, top, left, w, h, stride);
            return;
        }
        int size    = w * h;
        int shift   = Log2(w) + Log2(h) + 1;
        int bottom  = left[h];
        int right   = top[w];
        Stack128<int> verticalBuf = default;
        Span<int> vertical = verticalBuf;
        Stack128<int> deltaBuf = default;
        Span<int> delta = deltaBuf;

        for (int x = 0; x < w; x++) {
            vertical[x] = top[x] * size;
            delta[x]    = (bottom - top[x]) * w;
        }

        for (int y = 0; y < h; y++) {
            int step = (right - left[y]) * h;
            int horizontal = left[y] * size + step;

            for (int x = 0; x < w; x++) {
                vertical[x] += delta[x];
                src[x] = (vertical[x] + horizontal + size) >> shift;
                horizontal += step;
            }
            src += stride;
        }
    }

    //8.4.5.2.3 MIP boundary sample downsampling process
    private void MipDownsampling(Span<int> reduced, int boundarySize,
        Pix<P> src, int nTbS)
    {
        int bDwn = nTbS / boundarySize;
        int log2 = Log2(bDwn);

        if (boundarySize == nTbS) {
            for (int i = 0; i < nTbS; i++)
                reduced[i] = src[i];
            return;
        }
        for (int i = 0; i < boundarySize; i++) {
            int r = src.PostInc();
            for (int j = 1; j < bDwn; j++)
                r += src.PostInc();
            reduced[i] = (r + (1 << (log2 - 1))) >> log2;
        }
    }

    private void MipReducedPred(Pix<P> src, int stride,
        int upHor, int upVer, int predSize, Span<int> reduced, int reducedSize,
        int ow, int temp0, HPtr<byte> matrix, int isTransposed)
    {
        src = src + (upHor - 1 + stride * (upVer - 1));
        for (int y = 0; y < predSize; y++) {
            for (int x = 0; x < predSize; x++) {
                int pred = 0;
                for (int i = 0; i < reducedSize; i++)
                    pred += reduced[i] * matrix[i];
                matrix += reducedSize;
                pred = ((pred + ow) >> 6) + temp0;
                pred = Math.Clamp(pred, 0, (1<<P.Depth) - 1);
                if (isTransposed != 0)
                    src[y * upHor + stride * (x * upVer)] = pred;
                else
                    src[x * upHor + stride * (y * upVer)] = pred;
            }
        }
    }

    private void MipUpsampling1d(Pix<P> dst, int dstStep, int dstStride, int dstHeight, int factor,
        Pix<P> boundary, int boundaryStep,  int predSize)
    {

        for (int i = 0; i < dstHeight; i++) {
            Pix<P> before = boundary;
            Pix<P> after  = dst - dstStep;
            Pix<P> d = dst;
            for (int j = 0; j < predSize; j++) {
                after += dstStep * factor;
                for (int k = 1; k < factor; k++) {
                    int mid = (factor - k) * before[0] + k * after[0];
                    d[0] = (mid + factor / 2) / factor;
                    d += dstStep;
                }
                before = after;
                d += dstStep;
            }
            boundary += boundaryStep;
            dst += dstStride;
        }
    }

    //8.4.5.2.2 Matrix-based intra sample prediction
    private void PredMip(Pix<P> src, Pix<P> top,
        Pix<P> left, int w, int h, int stride,
        int modeId, int isTransposed)
    {

        int sizeId = VvcGetMipSizeId(w, h);
        ReadOnlySpan<int> boundarySizes = [2, 4, 4];
        ReadOnlySpan<int> predSizes = [4, 4, 8];
        int boundarySize = boundarySizes[sizeId];
        int predSize     = predSizes[sizeId];
        int inSize = 2 * boundarySize - ((sizeId == 2) ? 1 : 0);
        int upHor = w / predSize;
        int upVer = h / predSize;

        InlineArray16<int> reducedBuf = default;
        Span<int> reduced = reducedBuf;
        Span<int> redT = isTransposed != 0 ? reduced[boundarySize..] : reduced, redL = isTransposed != 0 ? reduced : reduced[boundarySize..];
        int off = 1, ow = 0;
        int temp0;

        MipDownsampling(redT, boundarySize, top, w);
        MipDownsampling(redL, boundarySize, left, h);

        temp0 = reduced[0];
        if (sizeId != 2) {
            off = 0;
            ow = (1 << (P.Depth - 1)) - temp0;
        } else {
            ow = reduced[1] - temp0;
        }
        reduced[0] = ow;
        for (int i = 1; i < inSize; i++) {
            reduced[i] = reduced[i + off] - temp0;
            ow += reduced[i];
        }
        ow = 32 - 32 * ow;

        if (Simd256 && P.Depth <= 10) {
            MipAvx2(src, top, left, w, h, stride, sizeId, modeId, isTransposed != 0, reduced, inSize, ow, temp0);
            return;
        }
        var matrix = VvcGetMipMatrix(sizeId, modeId);
        MipReducedPred(src, stride, upHor, upVer, predSize, reduced, inSize, ow, temp0, matrix, isTransposed);
        if (upHor > 1 || upVer > 1) {
            if (upHor > 1)
                MipUpsampling1d(src + (0 + stride * (upVer - 1)), 1, upVer * stride, predSize, upHor, left + upVer - 1, upVer, predSize);
            if (upVer > 1)
                MipUpsampling1d(src, stride, 1, w, upVer, top, 1, predSize);
        }
    }

    private int PredDcVal(Pix<P> top, Pix<P> left,
        int w, int h)
    {
        int dcVal;
        int sum = 0;
        int offset = (w == h) ? (w << 1) : Math.Max(w, h);
        int shift = Log2(offset);
        offset >>= 1;
        if (w >= h) {
            for (int i = 0; i < w; i++)
                sum += top[i];
        }
        if (w <= h) {
            for (int i = 0; i < h; i++)
                sum += left[i];
        }
        dcVal = (sum + offset) >> shift;
        return dcVal;
    }

    //8.4.5.2.12 Specification of INTRA_DC intra prediction mode
    private void PredDc(Pix<P> src, Pix<P> top,
        Pix<P> left, int w, int h, int stride)
    {
        int dc      = PredDcVal(top, left, w, h);
        for (int y = 0; y < h; y++, src += stride) Splat(src, dc, w);
    }

    private void PredV(Pix<P> src, Pix<P> top,
        int w, int h, int stride)
    {
        for (int y = 0; y < h; y++) {
            src.CopyFrom(top, w);
            src += stride;
        }
    }

    private void PredH(Pix<P> src, Pix<P> left, int w, int h,
        int stride)
    {
        for (int y = 0; y < h; y++) {
            Splat(src, left[y], w);
            src += stride;
        }
    }

    //8.4.5.2.13 Specification of INTRA_ANGULAR2..INTRA_ANGULAR66 intra prediction modes
    private void PredAngularV(Pix<P> src, Pix<P> top, Pix<P> left,
        int w, int h, int stride, int cIdx, int mode,
        int refIdx, int filterFlag, int needPdpc)
    {
        if (Simd256 && w >= 4 && h >= 4) {
            AngularVAvx2(src, top, left, w, h, stride, cIdx, mode, refIdx, filterFlag != 0, needPdpc != 0);
            return;
        }
        top = top - (1 + refIdx);
        int intraPredAngle = VvcIntraPredAngleDerive(mode);
        int pos = (1 + refIdx) * intraPredAngle;
        int dp = intraPredAngle;
        int isLuma = cIdx == 0 ? 1 : 0;
        int nscale = 0, invAngle = 0;

        if (needPdpc != 0) {
            invAngle = VvcIntraInvAngleDerive(intraPredAngle);
            nscale = VvcNscaleDerive(w, h, mode);
        }

        for (int y = 0; y < h; y++) {
            int idx   = (pos >> 5) + refIdx;
            int fact = pos & 31;
            if (fact == 0 && (isLuma == 0 || filterFlag == 0)) {
                for (int x = 0; x < w; x++) {
                    Pix<P> p = top + x + idx + 1;
                    src[x + stride * (y)] = p[0];
                }
            } else {
                if (cIdx == 0) {
                    var f = VvcIntraLumaFilter.AsSpan((filterFlag * 32 + fact) * 4, 4);
                    for (int x = 0; x < w; x++) {
                        Pix<P> p = top + x + idx;
                        src[x + stride * (y)] = Clip((p[0] * f[0] + p[1] * f[1] + p[2] * f[2] + p[3] * f[3] + 32) >> 6);
                    }
                } else {
                    for (int x = 0; x < w; x++) {
                        Pix<P> p = top + x + idx;
                        src[x + stride * (y)] = (((32 - fact) * p[1] + fact * p[2] + 16) >> 5);
                    }
                }
            }
            if (needPdpc != 0) {
                int invAngleSum = 256 + invAngle;
                for (int x = 0; x < Math.Min(w, 3 << nscale); x++) {
                    int l   = left[y + (invAngleSum >> 9)];
                    int val = src[x + stride * (y)];
                    int wl    = 32 >> ((x << 1) >> nscale);
                    int pred  = val + (((l - val) * wl + 32) >> 6);
                    src[x + stride * (y)] = Clip(pred);
                    invAngleSum += invAngle;
                }
            }
            pos += dp;
        }
    }

    //8.4.5.2.13 Specification of INTRA_ANGULAR2..INTRA_ANGULAR66 intra prediction modes
    private void PredAngularH(Pix<P> src, Pix<P> top, Pix<P> left,
        int w, int h, int stride, int cIdx, int mode,
        int refIdx, int filterFlag, int needPdpc)
    {
        if (Simd256 && w >= 4 && h >= 4) {
            AngularHAvx2(src, top, left, w, h, stride, cIdx, mode, refIdx, filterFlag != 0, needPdpc != 0);
            return;
        }
        left = left - (1 + refIdx);
        int isLuma = cIdx == 0 ? 1 : 0;
        int intraPredAngle = VvcIntraPredAngleDerive(mode);
        int dp = intraPredAngle;
        int nscale = 0, invAngle = 0, invAngleSum = 0;

        if (needPdpc != 0) {
            invAngle = VvcIntraInvAngleDerive(intraPredAngle);
            invAngleSum = 256 + invAngle;
            nscale = VvcNscaleDerive(w, h, mode);
        }

        for (int y = 0; y < h; y++) {
            int pos = (1 + refIdx) * intraPredAngle;
            int wt = 0;
            if (needPdpc != 0)
                wt = (32 >> Math.Min(31, (y * 2) >> nscale));

            for (int x = 0; x < w; x++) {
                int idx  = (pos >> 5) + refIdx;
                int fact = pos & 31;
                Pix<P> p = left + y + idx;
                int pred;
                if (fact == 0 && (isLuma == 0 || filterFlag == 0)) {
                    pred = p[1];
                } else {
                    if (cIdx == 0) {
                        var f = VvcIntraLumaFilter.AsSpan((filterFlag * 32 + fact) * 4, 4);
                        pred = Clip((p[0] * f[0] + p[1] * f[1] + p[2] * f[2] + p[3] * f[3] + 32) >> 6);
                    } else {
                        pred = (((32 - fact) * p[1] + fact * p[2] + 16) >> 5);
                    }
                }
                if (needPdpc != 0) {
                    if (y < (3 << nscale)) {
                        int t = top[x + (invAngleSum >> 9)];
                        pred = Clip(pred + (((t - pred) * wt + 32) >> 6));
                    }
                }
                src[x + stride * (y)] = pred;
                pos += dp;
            }
            if (needPdpc != 0)
                invAngleSum += invAngle;
        }
    }


}
