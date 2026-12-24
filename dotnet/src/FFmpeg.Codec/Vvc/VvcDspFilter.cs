// Port of libavcodec/vvc/filter_template.c, h26x/h2656_deblock_template.c and h26x/h2656_sao_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.Vvc.Vvc;

namespace FFmpeg.Codec.Vvc;

/// <summary>Loop filters: deblocking, luma mapping, SAO and ALF.</summary>
internal sealed partial class VvcDsp<P>
{
    private const int ALF_DIR_VERT = 0, ALF_DIR_HORZ = 1, ALF_DIR_DIGA0 = 2, ALF_DIR_DIGA1 = 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Rd(Ptr<short> p, int i) => P.Depth > 12 ? (ushort)p[2 * i] | p[2 * i + 1] << 16 : p[i];

    private static void Wr(Ptr<short> p, int i, int v)
    {
        if (P.Depth > 12) (p[2 * i], p[2 * i + 1]) = ((short)v, (short)(v >> 16));
        else p[i] = (short)v;
    }

    internal override void LmcsMap(HPtr<byte> dst, int stride, int width, int height, VvcLmcs lmcs, bool inverse)
    {
        var curve = inverse ? lmcs.InvCurve : lmcs.FwdCurve;
        if (Simd512 && P.Depth == 10 && curve.Valid) LmcsAvx512(dst.A!, dst.O, stride, width, height, curve);
        else if (Simd256 && P.Depth == 10 && curve.Valid64) LmcsAvx2(dst.A!, dst.O, stride, width, height, curve, !inverse);
        else LmcsFilterLuma(new Pix<P>(dst), stride, width, height, inverse ? lmcs.InvLut : lmcs.FwdLut);
    }

    internal override void Filter(int chroma, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int width, int height, HPtr<short> filter,
        Ptr<short> clip, int vbPos)
    {
        if (Simd256)
        {
            if (chroma != 0) AlfFilterChromaAvx2(dst.A!, dst.O, dstStride, src.A!, src.O, srcStride, width, height, filter.Span(6), clip.Span(6), vbPos);
            else AlfFilterLumaAvx2(dst.A!, dst.O, dstStride, src.A!, src.O, srcStride, width, height, filter.Span(width * height * 3 / 4), clip.Span(width * height * 3 / 4), vbPos);
        }
        else if (chroma == 0) AlfFilterLuma(dst, dstStride, src, srcStride, width, height, filter, clip, vbPos);
        else AlfFilterChroma(dst, dstStride, src, srcStride, width, height, filter, clip, vbPos);
    }




    private void LoopFilterLumaStrong(Pix<P> pix, int xstride, int ystride,
        int tc, int tc2, int tc3,
        int noP, int noQ)
    {
        for (int d = 0; d < 4; d++) {
            int p3 = pix[-4 * xstride];
            int p2 = pix[-3 * xstride];
            int p1 = pix[-2 * xstride];
            int p0 = pix[-1 * xstride];
            int q0 = pix[0 * xstride];
            int q1 = pix[1 * xstride];
            int q2 = pix[2 * xstride];
            int q3 = pix[3 * xstride];
            if (noP == 0) {
                pix[-1 * xstride] = p0 + Math.Clamp(((p2 + 2 * p1 + 2 * p0 + 2 * q0 + q1 + 4) >> 3) - p0, -tc3, tc3);
                pix[-2 * xstride] = p1 + Math.Clamp(((p2 + p1 + p0 + q0 + 2) >> 2) - p1, -tc2, tc2);
                pix[-3 * xstride] = p2 + Math.Clamp(((2 * p3 + 3 * p2 + p1 + p0 + q0 + 4) >> 3) - p2, -tc, tc);
            }
            if (noQ == 0) {
                pix[0 * xstride] = q0 + Math.Clamp(((p1 + 2 * p0 + 2 * q0 + 2 * q1 + q2 + 4) >> 3) - q0, -tc3, tc3);
                pix[1 * xstride] = q1 + Math.Clamp(((p0 + q0 + q1 + q2 + 2) >> 2) - q1, -tc2, tc2);
                pix[2 * xstride] = q2 + Math.Clamp(((2 * q3 + 3 * q2 + q1 + q0 + p0 + 4) >> 3) - q2, -tc, tc);
            }
            pix += ystride;
        }
    }

    private void LoopFilterLumaWeak(Pix<P> pix, int xstride, int ystride,
        int tc, int beta, int noP, int noQ, int ndP, int ndQ)
    {
        int tc2 = tc >> 1;
        for (int d = 0; d < 4; d++) {
            int p2 = pix[-3 * xstride];
            int p1 = pix[-2 * xstride];
            int p0 = pix[-1 * xstride];
            int q0 = pix[0 * xstride];
            int q1 = pix[1 * xstride];
            int q2 = pix[2 * xstride];
            int delta0 = (9 * (q0 - p0) - 3 * (q1 - p1) + 8) >> 4;
            if (Math.Abs(delta0) < 10 * tc) {
                delta0 = Math.Clamp(delta0, -tc, tc);
                if (noP == 0)
                    pix[-1 * xstride] = Clip(p0 + delta0);
                if (noQ == 0)
                    pix[0 * xstride] = Clip(q0 - delta0);
                if (noP == 0 && ndP > 1) {
                    int deltap1 = Math.Clamp((((p2 + p0 + 1) >> 1) - p1 + delta0) >> 1, -tc2, tc2);
                    pix[-2 * xstride] = Clip(p1 + deltap1);
                }
                if (noQ == 0 && ndQ > 1) {
                    int deltaq1 = Math.Clamp((((q2 + q0 + 1) >> 1) - q1 - delta0) >> 1, -tc2, tc2);
                    pix[1 * xstride] = Clip(q1 + deltaq1);
                }
            }
            pix += ystride;
        }
    }

    private void LoopFilterChromaWeak(Pix<P> pix, int xstride, int ystride,
        int size, int tc, int noP, int noQ)
    {
        for (int d = 0; d < size; d++) {
            int delta0;
            int p1 = pix[-2 * xstride];
            int p0 = pix[-1 * xstride];
            int q0 = pix[0 * xstride];
            int q1 = pix[1 * xstride];
            delta0 = Math.Clamp((((q0 - p0) * 4) + p1 - q1 + 4) >> 3, -tc, tc);
            if (noP == 0)
                pix[-1 * xstride] = Clip(p0 + delta0);
            if (noQ == 0)
                pix[0 * xstride] = Clip(q0 - delta0);
            pix += ystride;
        }
    }


    private void LmcsFilterLuma(Pix<P> dst, int dstStride, int width, int height, HPtr<ushort> lut)
    {
        var table = lut.Span(65536);
        for (int y = 0; y < height; y++)
        {
            var row = new Span<byte>(dst.A, dst.O + y * dstStride, width * P.Size);
            if (P.Size == 1)
                for (int x = 0; x < row.Length; x++) row[x] = (byte)table[row[x]];
            else
                for (; row.Length >= 2; row = row[2..])
                    BinaryPrimitives.WriteUInt16LittleEndian(row, table[BinaryPrimitives.ReadUInt16LittleEndian(row)]);
        }
    }

    private int AlfClip(int curr, int v0, int v1, int clip)
    {
        return Math.Clamp(v0 - curr, -clip, clip) + Math.Clamp(v1 - curr, -clip, clip);
    }

    private void AlfFilterLuma(HPtr<byte> _dst, int dstStride, HPtr<byte> _src, int srcStride,
        int width, int height, HPtr<short> filter, Ptr<short> clip, int vbPos)
    {
        Pix<P> src    = new Pix<P>(_src);
        int shift     = 7;
        int offset    = 1 << ( shift - 1 );
        int vbAbove  = vbPos - 4;
        int vbBelow  = vbPos + 3;

        dstStride >>= P.Size - 1;
        srcStride >>= P.Size - 1;

        for (int y = 0; y < height; y += ALF_BLOCK_SIZE) {
            for (int x = 0; x < width; x += ALF_BLOCK_SIZE) {
                Pix<P> s0 = src + y * srcStride + x;
                Pix<P> s1 = s0 + srcStride;
                Pix<P> s2 = s0 - srcStride;
                Pix<P> s3 = s1 + srcStride;
                Pix<P> s4 = s2 - srcStride;
                Pix<P> s5 = s3 + srcStride;
                Pix<P> s6 = s4 - srcStride;

                for (int i = 0; i < ALF_BLOCK_SIZE; i++) {
                    Pix<P> dst = new Pix<P>(_dst) + (y + i) * dstStride + x;

                    Pix<P> p0 = s0 + i * srcStride;
                    Pix<P> p1 = s1 + i * srcStride;
                    Pix<P> p2 = s2 + i * srcStride;
                    Pix<P> p3 = s3 + i * srcStride;
                    Pix<P> p4 = s4 + i * srcStride;
                    Pix<P> p5 = s5 + i * srcStride;
                    Pix<P> p6 = s6 + i * srcStride;

                    bool isNearVbAbove = (y + i <  vbPos) && (y + i >= vbPos - 1);
                    bool isNearVbBelow = (y + i >= vbPos) && (y + i <= vbPos);
                    bool isNearVb = isNearVbAbove || isNearVbBelow;

                    if ((y + i < vbPos) && ((y + i) > vbAbove)) {
                        p1 = (y + i == vbPos - 1) ? p0 : p1;
                        p3 = (y + i >= vbPos - 2) ? p1 : p3;
                        p5 = (y + i >= vbPos - 3) ? p3 : p5;

                        p2 = (y + i == vbPos - 1) ? p0 : p2;
                        p4 = (y + i >= vbPos - 2) ? p2 : p4;
                        p6 = (y + i >= vbPos - 3) ? p4 : p6;
                    } else if ((y + i >= vbPos) && ((y + i) < vbBelow)) {
                        p2 = (y + i == vbPos    ) ? p0 : p2;
                        p4 = (y + i <= vbPos + 1) ? p2 : p4;
                        p6 = (y + i <= vbPos + 2) ? p4 : p6;

                        p1 = (y + i == vbPos    ) ? p0 : p1;
                        p3 = (y + i <= vbPos + 1) ? p1 : p3;
                        p5 = (y + i <= vbPos + 2) ? p3 : p5;
                    }

                    for (int j = 0; j < ALF_BLOCK_SIZE; j++) {
                        int sum = 0;
                        int curr = p0[0];

                        sum += filter[0]  * AlfClip(curr, p5[+0], p6[+0], Rd(clip, 0));
                        sum += filter[1]  * AlfClip(curr, p3[+1], p4[-1], Rd(clip, 1));
                        sum += filter[2]  * AlfClip(curr, p3[+0], p4[+0], Rd(clip, 2));
                        sum += filter[3]  * AlfClip(curr, p3[-1], p4[+1], Rd(clip, 3));
                        sum += filter[4]  * AlfClip(curr, p1[+2], p2[-2], Rd(clip, 4));
                        sum += filter[5]  * AlfClip(curr, p1[+1], p2[-1], Rd(clip, 5));
                        sum += filter[6]  * AlfClip(curr, p1[+0], p2[+0], Rd(clip, 6));
                        sum += filter[7]  * AlfClip(curr, p1[-1], p2[+1], Rd(clip, 7));
                        sum += filter[8]  * AlfClip(curr, p1[-2], p2[+2], Rd(clip, 8));
                        sum += filter[9]  * AlfClip(curr, p0[+3], p0[-3], Rd(clip, 9));
                        sum += filter[10] * AlfClip(curr, p0[+2], p0[-2], Rd(clip, 10));
                        sum += filter[11] * AlfClip(curr, p0[+1], p0[-1], Rd(clip, 11));

                        if (!isNearVb)
                            sum = (sum + offset) >> shift;
                        else
                            sum = (sum + (1 << ((shift + 3) - 1))) >> (shift + 3);
                        sum += curr;
                        dst[j] = Clip(sum);

                        p0++;
                        p1++;
                        p2++;
                        p3++;
                        p4++;
                        p5++;
                        p6++;
                    }
                }
                filter += ALF_NUM_COEFF_LUMA;
                clip += P.Depth > 12 ? 2 * ALF_NUM_COEFF_LUMA : ALF_NUM_COEFF_LUMA;
            }
        }
    }

    private void AlfFilterChroma(HPtr<byte> _dst, int dstStride, HPtr<byte> _src, int srcStride,
        int width, int height, HPtr<short> filter, Ptr<short> clip, int vbPos)
    {
        Pix<P> src   = new Pix<P>(_src);
        int shift    = 7;
        int offset   = 1 << ( shift - 1 );
        int vbAbove = vbPos - 2;
        int vbBelow = vbPos + 1;

        dstStride >>= P.Size - 1;
        srcStride >>= P.Size - 1;

        for (int y = 0; y < height; y += ALF_BLOCK_SIZE) {
            for (int x = 0; x < width; x += ALF_BLOCK_SIZE) {
                Pix<P> s0 = src + y * srcStride + x;
                Pix<P> s1 = s0 + srcStride;
                Pix<P> s2 = s0 - srcStride;
                Pix<P> s3 = s1 + srcStride;
                Pix<P> s4 = s2 - srcStride;

                for (int i = 0; i < ALF_BLOCK_SIZE; i++) {
                    Pix<P> dst = new Pix<P>(_dst) + (y + i) * dstStride + x;

                    Pix<P> p0 = s0 + i * srcStride;
                    Pix<P> p1 = s1 + i * srcStride;
                    Pix<P> p2 = s2 + i * srcStride;
                    Pix<P> p3 = s3 + i * srcStride;
                    Pix<P> p4 = s4 + i * srcStride;

                    bool isNearVbAbove = (y + i <  vbPos) && (y + i >= vbPos - 1);
                    bool isNearVbBelow = (y + i >= vbPos) && (y + i <= vbPos);
                    bool isNearVb = isNearVbAbove || isNearVbBelow;

                    if ((y + i < vbPos) && ((y + i) >= vbAbove)) {
                        p1 = (y + i == vbPos - 1) ? p0 : p1;
                        p3 = (y + i >= vbPos - 2) ? p1 : p3;

                        p2 = (y + i == vbPos - 1) ? p0 : p2;
                        p4 = (y + i >= vbPos - 2) ? p2 : p4;
                    } else if ((y + i >= vbPos) && ((y + i) <= vbBelow)) {
                        p2 = (y + i == vbPos    ) ? p0 : p2;
                        p4 = (y + i <= vbPos + 1) ? p2 : p4;

                        p1 = (y + i == vbPos    ) ? p0 : p1;
                        p3 = (y + i <= vbPos + 1) ? p1 : p3;
                    }

                    for (int j = 0; j < ALF_BLOCK_SIZE; j++) {
                        int sum = 0;
                        int curr = p0[0];

                        sum += filter[0]  * AlfClip(curr, p3[+0], p4[+0], Rd(clip, 0));
                        sum += filter[1]  * AlfClip(curr, p1[+1], p2[-1], Rd(clip, 1));
                        sum += filter[2]  * AlfClip(curr, p1[+0], p2[+0], Rd(clip, 2));
                        sum += filter[3]  * AlfClip(curr, p1[-1], p2[+1], Rd(clip, 3));
                        sum += filter[4]  * AlfClip(curr, p0[+2], p0[-2], Rd(clip, 4));
                        sum += filter[5]  * AlfClip(curr, p0[+1], p0[-1], Rd(clip, 5));

                        if (!isNearVb)
                            sum = (sum + offset) >> shift;
                        else
                            sum = (sum + (1 << ((shift + 3) - 1))) >> (shift + 3);
                        sum += curr;
                        dst[j] = Clip(sum);

                        p0++;
                        p1++;
                        p2++;
                        p3++;
                        p4++;
                    }
                }
            }
        }
    }

    internal override void FilterCc(HPtr<byte> _dst, int dstStride, HPtr<byte> _luma, int lumaStride,
        int width, int height, int hs, int vs, HPtr<short> filter, int vbPos)
    {
        int stride = lumaStride >> P.Size - 1;
        int c0 = filter[0], c1 = filter[1], c2 = filter[2];
        int c3 = filter[3], c4 = filter[4], c5 = filter[5], c6 = filter[6];
        int centerCoeff = c0 + c1 + c2 + c3 + c4 + c5 + c6;

        dstStride >>= P.Size - 1;
        for (int y = 0; y < height; y++) {
            Pix<P> dst = new Pix<P>(_dst) + y * dstStride;
            Pix<P> s1 = new Pix<P>(_luma) + (y << vs) * stride;
            Pix<P> s0 = s1 - stride;
            Pix<P> s2 = s1 + stride;
            Pix<P> s3 = s1 + 2 * stride;
            int pos = y << vs;

            if (vs == 0 && (pos == vbPos || pos == vbPos + 1))
                continue;
            if (pos == vbPos - 2 || pos == vbPos + 1)
                s3 = s2;
            else if (pos == vbPos - 1 || pos == vbPos)
                s3 = s2 = s0 = s1;

            if (Simd256 && hs == 1)
            {
                AlfCcRowAvx2(dst.A, dst.O, s0.A, s0.O, s1.O, s2.O, s3.O, width, filter.Span(7), centerCoeff);
                continue;
            }

            for (int x = 0; x < width; x++) {
                int sx = x << hs;
                int sum = c0 * s0[sx] + c1 * s1[sx - 1] + c2 * s1[sx + 1] +
                          c3 * s2[sx - 1] + c4 * s2[sx] + c5 * s2[sx + 1] +
                          c6 * s3[sx] - centerCoeff * s1[sx];

                sum = Math.Clamp((sum + 64) >> 7, -(1 << (P.Depth - 1)), (1 << (P.Depth - 1)) - 1);
                dst[x] = Clip(sum + dst[x]);
            }
        }
    }

    private void AlfGetIdx(Ptr<int> classIdx, Ptr<int> transposeIdx, Ptr<int> sum, int ac)
    {
        ReadOnlySpan<int> argVar = [0, 1, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3, 4 ];

        int hv0, hv1, dirHv, d0, d1, dirD, hvd1, hvd0, sumHv, dir1;

        dirHv = sum[ALF_DIR_VERT] <= sum[ALF_DIR_HORZ] ? 1 : 0;
        hv1    = Math.Max(sum[ALF_DIR_VERT], sum[ALF_DIR_HORZ]);
        hv0    = Math.Min(sum[ALF_DIR_VERT], sum[ALF_DIR_HORZ]);

        dirD = sum[ALF_DIR_DIGA0] <= sum[ALF_DIR_DIGA1] ? 1 : 0;
        d1     = Math.Max(sum[ALF_DIR_DIGA0], sum[ALF_DIR_DIGA1]);
        d0     = Math.Min(sum[ALF_DIR_DIGA0], sum[ALF_DIR_DIGA1]);

        //promote to avoid overflow
        dir1 = (long)d1 * hv0 <= (long)hv1 * d0 ? 1 : 0;
        hvd1 = dir1 != 0 ? hv1 : d1;
        hvd0 = dir1 != 0 ? hv0 : d0;

        sumHv = sum[ALF_DIR_HORZ] + sum[ALF_DIR_VERT];
        classIdx[0] = argVar[ClipUintp2(sumHv * ac >> (P.Depth - 1), 4)];
        if (hvd1 * 2 > 9 * hvd0)
            classIdx[0] += ((dir1 << 1) + 2) * 5;
        else if (hvd1 > 2 * hvd0)
            classIdx[0] += ((dir1 << 1) + 1) * 5;

        transposeIdx[0] = dirD * 2 + dirHv;
    }

    internal override void Classify(Ptr<int> classIdx, Ptr<int> transposeIdx,
        HPtr<byte> _src, int _srcStride, int width, int height,
        int vbPos, Ptr<int> gradientTmp)
    {
        if (Simd256)
        {
            ClassifyAvx2(classIdx.Span(width * height >> 4), transposeIdx.Span(width * height >> 4), _src.A!, _src.O, _srcStride, width, height, vbPos);
            return;
        }
        Ptr<int> grad;

        int h = height + ALF_GRADIENT_BORDER * 2;
        int w = width  + ALF_GRADIENT_BORDER * 2;
        int size = (ALF_BLOCK_SIZE + ALF_GRADIENT_BORDER * 2) / ALF_GRADIENT_STEP;
        int gstride = (w / ALF_GRADIENT_STEP) * ALF_NUM_DIR;

        Pix<P> src           = new Pix<P>(_src);
        int srcStride = _srcStride >> P.Size - 1;
        src -= (ALF_GRADIENT_BORDER + 1) * srcStride + ALF_GRADIENT_BORDER;

        grad = gradientTmp;
        for (int y = 0; y < h; y += ALF_GRADIENT_STEP) {
            Pix<P> s0  = src + y * srcStride;
            Pix<P> s1  = s0 + srcStride;
            Pix<P> s2  = s1 + srcStride;
            Pix<P> s3  = s2 + srcStride;

            if (y == vbPos)          //above
                s3 = s2;
            else if (y == vbPos + ALF_GRADIENT_BORDER)
                s0 = s1;

            for (int x = 0; x < w; x += ALF_GRADIENT_STEP) {
                //two points a time
                Pix<P> a0  = s0 + x;
                Pix<P> p0  = s1 + x;
                Pix<P> b0  = s2 + x;
                int val0   = p0[0] << 1;

                Pix<P> a1  = s1 + x + 1;
                Pix<P> p1  = s2 + x + 1;
                Pix<P> b1  = s3 + x + 1;
                int val1   = p1[0] << 1;

                grad[ALF_DIR_VERT]  = Math.Abs(val0 - a0[0] - b0[0]) + Math.Abs(val1 - a1[0] - b1[0]);
                grad[ALF_DIR_HORZ]  = Math.Abs(val0 - p0[-1] - p0[+1]) + Math.Abs(val1 - p1[-1] - p1[+1]);
                grad[ALF_DIR_DIGA0] = Math.Abs(val0 - a0[-1] - b0[+1]) + Math.Abs(val1 - a1[-1] - b1[+1]);
                grad[ALF_DIR_DIGA1] = Math.Abs(val0 - a0[+1] - b0[-1]) + Math.Abs(val1 - a1[+1] - b1[-1]);
                grad += ALF_NUM_DIR;
            }
        }

        InlineArray4<int> sumBuf = default;
        Span<int> sum = sumBuf;
        for (int y = 0; y < height ; y += ALF_BLOCK_SIZE ) {
            int start = 0;
            int end   = (ALF_BLOCK_SIZE + ALF_GRADIENT_BORDER * 2) / ALF_GRADIENT_STEP;
            int ac    = 2;
            if (y + ALF_BLOCK_SIZE == vbPos) {
                end -= ALF_GRADIENT_BORDER / ALF_GRADIENT_STEP;
                ac = 3;
            } else if (y == vbPos) {
                start += ALF_GRADIENT_BORDER / ALF_GRADIENT_STEP;
                ac = 3;
            }
            for (int x = 0; x < width; x += ALF_BLOCK_SIZE) {
                int xg = x / ALF_GRADIENT_STEP;
                int yg = y / ALF_GRADIENT_STEP;
                sum.Clear();

                grad = gradientTmp + (yg + start) * gstride + xg * ALF_NUM_DIR;
                //todo: optimize this loop
                for (int i = start; i < end; i++) {
                    for (int j = 0; j < size; j++) {
                        sum[ALF_DIR_VERT]  += grad[ALF_DIR_VERT];
                        sum[ALF_DIR_HORZ]  += grad[ALF_DIR_HORZ];
                        sum[ALF_DIR_DIGA0] += grad[ALF_DIR_DIGA0];
                        sum[ALF_DIR_DIGA1] += grad[ALF_DIR_DIGA1];
                        grad += ALF_NUM_DIR;
                    }
                    grad += gstride - size * ALF_NUM_DIR;
                }
                AlfGetIdx(classIdx, transposeIdx, sum, ac);

                classIdx = classIdx + 1;
                transposeIdx = transposeIdx + 1;
            }
        }

    }

    private static ReadOnlySpan<byte> AlfPermutation => [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
        9, 4, 10, 8, 1, 5, 11, 7, 3, 0, 2, 6,
        0, 3, 2, 1, 8, 7, 6, 5, 4, 9, 10, 11,
        9, 8, 10, 4, 3, 7, 11, 5, 1, 0, 2, 6,
    ];

    internal override void ReconCoeffAndClip(Ptr<short> coeff, Ptr<short> clip, Ptr<int> classIdx, Ptr<int> transposeIdx, int size,
        Ptr<short> coeffSet, Ptr<byte> clipIdxSet, Ptr<byte> classToFilt)
    {
        // 128 is possible in damaged streams and does not fit into 8 bits
        if (Simd256 && !coeffSet.Rest().Contains((short)128))
        {
            ReconAvx2(coeff.Span(12 * size), clip.Span(12 * size), classIdx.Span(size), transposeIdx.Span(size), coeffSet.Rest(), clipIdxSet.Span(25 * 12), classToFilt.Span(25));
            return;
        }
        Span<int> clipSet = [1 << P.Depth, 1 << (P.Depth - 3), 1 << (P.Depth - 5), 1 << (P.Depth - 7)];
        for (int i = 0, offset = 0; i < size; i++, offset += ALF_NUM_COEFF_LUMA)
        {
            int c = classIdx[i];
            var index = AlfPermutation.Slice(transposeIdx[i] * ALF_NUM_COEFF_LUMA, ALF_NUM_COEFF_LUMA);
            var srcCoeff = (coeffSet + classToFilt[c] * ALF_NUM_COEFF_LUMA).Span(ALF_NUM_COEFF_LUMA);
            var clipIdx = (clipIdxSet + c * ALF_NUM_COEFF_LUMA).Span(ALF_NUM_COEFF_LUMA);
            for (int j = 0; j < index.Length; j++)
            {
                int idx = index[j];
                coeff[offset + j] = srcCoeff[idx];
                Wr(clip, offset + j, clipSet[clipIdx[idx] & 3]);
            }
        }
    }

    internal override void GetClipFromIdx(Ptr<short> clip, Ptr<byte> clipIdx)
    {
        ReadOnlySpan<byte> offset = [0, 3, 5, 7];
        for (int i = 0; i < ALF_NUM_COEFF_CHROMA; i++) Wr(clip, i, 1 << (P.Depth - offset[clipIdx[i] & 3]));
    }

    private void LoopFilterLumaLarge(Pix<P> pix, int xstride, int ystride, int tc,
        int noP, int noQ, int maxLenP, int maxLenQ)
    {
        for (int d = 0; d < 4; d++) {
            int p6 = pix[-7 * xstride];
            int p5 = pix[-6 * xstride];
            int p4 = pix[-5 * xstride];
            int p3 = pix[-4 * xstride];
            int p2 = pix[-3 * xstride];
            int p1 = pix[-2 * xstride];
            int p0 = pix[-1 * xstride];
            int q0 = pix[0 * xstride];
            int q1 = pix[1 * xstride];
            int q2 = pix[2 * xstride];
            int q3 = pix[3 * xstride];
            int q4 = pix[4 * xstride];
            int q5 = pix[5 * xstride];
            int q6 = pix[6 * xstride];
            int m;
            if (maxLenP == 5 && maxLenQ == 5)
                m = (p4 + p3 + 2 * (p2 + p1 + p0 + q0 + q1 + q2) + q3 + q4 + 8) >> 4;
            else if (maxLenP == maxLenQ)
                m = (p6 + p5 + p4 + p3 + p2 + p1 + 2 * (p0 + q0) + q1 + q2 + q3 + q4 + q5 + q6 + 8) >> 4;
            else if (maxLenP + maxLenQ == 12)
                m = (p5 + p4 + p3 + p2 + 2 * (p1 + p0 + q0 + q1) + q2 + q3 + q4 + q5 + 8) >> 4;
            else if (maxLenP + maxLenQ == 8)
                m = (p3 + p2 + p1 + p0 + q0 + q1 + q2 + q3 + 4) >> 3;
            else if (maxLenQ == 7)
                m = (2 * (p2 + p1 + p0 + q0) + p0 + p1 + q1 + q2 + q3 + q4 + q5 + q6 + 8) >> 4;
            else
                m = (p6 + p5 + p4 + p3 + p2 + p1 + 2 * (q2 + q1 + q0 + p0) + q0 + q1 + 8) >> 4;
            if (noP == 0) {
                int refp = (pix[(-(maxLenP) - 1) * xstride] + pix[(-(maxLenP - 1) - 1) * xstride] + 1) >> 1;
                if (maxLenP == 3) {
                    pix[-1 * xstride] = p0 + Math.Clamp(((m * 53 + refp * 11 + 32) >> 6) - p0, -(tc * 6 >> 1), (tc * 6 >> 1));
                    pix[-2 * xstride] = p1 + Math.Clamp(((m * 32 + refp * 32 + 32) >> 6) - p1, -(tc * 4 >> 1), (tc * 4 >> 1));
                    pix[-3 * xstride] = p2 + Math.Clamp(((m * 11 + refp * 53 + 32) >> 6) - p2, -(tc * 2 >> 1), (tc * 2 >> 1));
                } else if (maxLenP == 5) {
                    pix[-1 * xstride] = p0 + Math.Clamp(((m * 58 + refp *  6 + 32) >> 6) - p0, -(tc * 6 >> 1), (tc * 6 >> 1));
                    pix[-2 * xstride] = p1 + Math.Clamp(((m * 45 + refp * 19 + 32) >> 6) - p1, -(tc * 5 >> 1), (tc * 5 >> 1));
                    pix[-3 * xstride] = p2 + Math.Clamp(((m * 32 + refp * 32 + 32) >> 6) - p2, -(tc * 4 >> 1), (tc * 4 >> 1));
                    pix[-4 * xstride] = p3 + Math.Clamp(((m * 19 + refp * 45 + 32) >> 6) - p3, -(tc * 3 >> 1), (tc * 3 >> 1));
                    pix[-5 * xstride] = p4 + Math.Clamp(((m *  6 + refp * 58 + 32) >> 6) - p4, -(tc * 2 >> 1), (tc * 2 >> 1));
                } else {
                    pix[-1 * xstride] = p0 + Math.Clamp(((m * 59 + refp *  5 + 32) >> 6) - p0, -(tc * 6 >> 1), (tc * 6 >> 1));
                    pix[-2 * xstride] = p1 + Math.Clamp(((m * 50 + refp * 14 + 32) >> 6) - p1, -(tc * 5 >> 1), (tc * 5 >> 1));
                    pix[-3 * xstride] = p2 + Math.Clamp(((m * 41 + refp * 23 + 32) >> 6) - p2, -(tc * 4 >> 1), (tc * 4 >> 1));
                    pix[-4 * xstride] = p3 + Math.Clamp(((m * 32 + refp * 32 + 32) >> 6) - p3, -(tc * 3 >> 1), (tc * 3 >> 1));
                    pix[-5 * xstride] = p4 + Math.Clamp(((m * 23 + refp * 41 + 32) >> 6) - p4, -(tc * 2 >> 1), (tc * 2 >> 1));
                    pix[-6 * xstride] = p5 + Math.Clamp(((m * 14 + refp * 50 + 32) >> 6) - p5, -(tc * 1 >> 1), (tc * 1 >> 1));
                    pix[-7 * xstride] = p6 + Math.Clamp(((m *  5 + refp * 59 + 32) >> 6) - p6, -(tc * 1 >> 1), (tc * 1 >> 1));
                }
            }
            if (noQ == 0) {
                int refq = (pix[(maxLenQ) * xstride] + pix[(maxLenQ - 1) * xstride] + 1) >> 1;
                if (maxLenQ == 3) {
                    pix[0 * xstride] = q0 + Math.Clamp(((m * 53 + refq * 11 + 32) >> 6) - q0,  -(tc * 6 >> 1), (tc * 6 >> 1));
                    pix[1 * xstride] = q1 + Math.Clamp(((m * 32 + refq * 32 + 32) >> 6) - q1,  -(tc * 4 >> 1), (tc * 4 >> 1));
                    pix[2 * xstride] = q2 + Math.Clamp(((m * 11 + refq * 53 + 32) >> 6) - q2,  -(tc * 2 >> 1), (tc * 2 >> 1));
                } else if (maxLenQ == 5) {
                    pix[0 * xstride] = q0 + Math.Clamp(((m * 58 + refq *  6 + 32) >> 6) - q0, -(tc * 6 >> 1), (tc * 6 >> 1));
                    pix[1 * xstride] = q1 + Math.Clamp(((m * 45 + refq * 19 + 32) >> 6) - q1, -(tc * 5 >> 1), (tc * 5 >> 1));
                    pix[2 * xstride] = q2 + Math.Clamp(((m * 32 + refq * 32 + 32) >> 6) - q2, -(tc * 4 >> 1), (tc * 4 >> 1));
                    pix[3 * xstride] = q3 + Math.Clamp(((m * 19 + refq * 45 + 32) >> 6) - q3, -(tc * 3 >> 1), (tc * 3 >> 1));
                    pix[4 * xstride] = q4 + Math.Clamp(((m *  6 + refq * 58 + 32) >> 6) - q4, -(tc * 2 >> 1), (tc * 2 >> 1));
                } else {
                    pix[0 * xstride] = q0 + Math.Clamp(((m * 59 + refq *  5 + 32) >> 6) - q0, -(tc * 6 >> 1), (tc * 6 >> 1));
                    pix[1 * xstride] = q1 + Math.Clamp(((m * 50 + refq * 14 + 32) >> 6) - q1, -(tc * 5 >> 1), (tc * 5 >> 1));
                    pix[2 * xstride] = q2 + Math.Clamp(((m * 41 + refq * 23 + 32) >> 6) - q2, -(tc * 4 >> 1), (tc * 4 >> 1));
                    pix[3 * xstride] = q3 + Math.Clamp(((m * 32 + refq * 32 + 32) >> 6) - q3, -(tc * 3 >> 1), (tc * 3 >> 1));
                    pix[4 * xstride] = q4 + Math.Clamp(((m * 23 + refq * 41 + 32) >> 6) - q4, -(tc * 2 >> 1), (tc * 2 >> 1));
                    pix[5 * xstride] = q5 + Math.Clamp(((m * 14 + refq * 50 + 32) >> 6) - q5, -(tc * 1 >> 1), (tc * 1 >> 1));
                    pix[6 * xstride] = q6 + Math.Clamp(((m *  5 + refq * 59 + 32) >> 6) - q6, -(tc * 1 >> 1), (tc * 1 >> 1));
                }

            }
            pix += ystride;
        }
    }

    private void LoopFilterLuma(HPtr<byte> _pix, int _xstride, int _ystride,
        Ptr<int> _beta, Ptr<int> _tc, Ptr<byte> _noP, Ptr<byte> _noQ,
        Ptr<byte> _maxLenP, Ptr<byte> _maxLenQ, int horCtuEdge)
    {
        int xstride = _xstride >> P.Size - 1;
        int ystride = _ystride >> P.Size - 1;

        for (int i = 0; i < 2; i++) {
            int tc = P.Depth < 10 ? (_tc[i] + (1 << (9 - P.Depth & 31))) >> (10 - P.Depth) : _tc[i] << (P.Depth - 10);
            if (tc != 0) {
                Pix<P> pix     = new Pix<P>(_pix) + i * 4 * ystride;
                int dp0  = Math.Abs(pix[-3 * xstride] - 2 * pix[-2 * xstride] + pix[-1 * xstride]);
                int dq0  = Math.Abs(pix[2 * xstride] - 2 * pix[1 * xstride] + pix[0 * xstride]);
                int dp3  = Math.Abs(pix[-3 * xstride + 3 * ystride] - 2 * pix[-2 * xstride + 3 * ystride] + pix[-1 * xstride + 3 * ystride]);
                int dq3  = Math.Abs(pix[2 * xstride + 3 * ystride] - 2 * pix[1 * xstride + 3 * ystride] + pix[0 * xstride + 3 * ystride]);
                int d0   = dp0 + dq0;
                int d3   = dp3 + dq3;
                int tc25 = ((tc * 5 + 1) >> 1);

                int noP = _noP[i];
                int noQ = _noQ[i];

                int maxLenP  = _maxLenP[i];
                int maxLenQ  = _maxLenQ[i];

                int largeP = (maxLenP > 3 && horCtuEdge == 0) ? 1 : 0;
                int largeQ = maxLenQ > 3 ? 1 : 0;

                int beta    = _beta[i] << P.Depth - 8;
                int beta3  = beta >> 3;
                int beta2  = beta >> 2;

                if (largeP != 0 || largeQ != 0) {
                    int dp0l = largeP != 0 ? ((dp0 + Math.Abs(pix[-6 * xstride] - 2 * pix[-5 * xstride] + pix[-4 * xstride]) + 1) >> 1) : dp0;
                    int dq0l = largeQ != 0 ? ((dq0 + Math.Abs(pix[5 * xstride] - 2 * pix[4 * xstride] + pix[3 * xstride]) + 1) >> 1) : dq0;
                    int dp3l = largeP != 0 ? ((dp3 + Math.Abs(pix[-6 * xstride + 3 * ystride] - 2 * pix[-5 * xstride + 3 * ystride] + pix[-4 * xstride + 3 * ystride]) + 1) >> 1) : dp3;
                    int dq3l = largeQ != 0 ? ((dq3 + Math.Abs(pix[5 * xstride + 3 * ystride] - 2 * pix[4 * xstride + 3 * ystride] + pix[3 * xstride + 3 * ystride]) + 1) >> 1) : dq3;
                    int d0l = dp0l + dq0l;
                    int d3l = dp3l + dq3l;
                    int beta53 = beta * 3 >> 5;
                    int beta4 = beta >> 4;
                    maxLenP = largeP != 0 ? maxLenP : 3;
                    maxLenQ = largeQ != 0 ? maxLenQ : 3;

                    if (d0l + d3l < beta) {
                        int sp0l = Math.Abs(pix[-4 * xstride] - pix[-1 * xstride]) + (maxLenP == 7 ? Math.Abs(pix[-8 * xstride] - pix[-7 * xstride] - pix[-6 * xstride] + pix[-5 * xstride]) : 0);
                        int sq0l = Math.Abs(pix[0 * xstride] - pix[3 * xstride]) + (maxLenQ == 7 ? Math.Abs(pix[4 * xstride] - pix[5 * xstride] - pix[6 * xstride] + pix[7 * xstride]) : 0);
                        int sp3l = Math.Abs(pix[-4 * xstride + 3 * ystride] - pix[-1 * xstride + 3 * ystride]) + (maxLenP == 7 ? Math.Abs(pix[-8 * xstride + 3 * ystride] - pix[-7 * xstride + 3 * ystride] - pix[-6 * xstride + 3 * ystride] + pix[-5 * xstride + 3 * ystride]) : 0);
                        int sq3l = Math.Abs(pix[0 * xstride + 3 * ystride] - pix[3 * xstride + 3 * ystride]) + (maxLenQ == 7 ? Math.Abs(pix[4 * xstride + 3 * ystride] - pix[5 * xstride + 3 * ystride] - pix[6 * xstride + 3 * ystride] + pix[7 * xstride + 3 * ystride]) : 0);
                        int sp0 = largeP != 0 ? ((sp0l + Math.Abs(pix[-4 * xstride] -   pix[(-(maxLenP) - 1) * xstride]) + 1) >> 1) : sp0l;
                        int sp3 = largeP != 0 ? ((sp3l + Math.Abs(pix[-4 * xstride + 3 * ystride] - pix[(-(maxLenP) - 1) * xstride + 3 * ystride]) + 1) >> 1) : sp3l;
                        int sq0 = largeQ != 0 ? ((sq0l + Math.Abs(pix[3 * xstride] -   pix[(maxLenQ) * xstride]) + 1) >> 1) : sq0l;
                        int sq3 = largeQ != 0 ? ((sq3l + Math.Abs(pix[3 * xstride + 3 * ystride] - pix[(maxLenQ) * xstride + 3 * ystride]) + 1) >> 1) : sq3l;
                        if (sp0 + sq0 < beta53 && Math.Abs(pix[-1 * xstride] - pix[0 * xstride]) < tc25 &&
                            sp3 + sq3 < beta53 && Math.Abs(pix[-1 * xstride + 3 * ystride] - pix[0 * xstride + 3 * ystride]) < tc25 &&
                            (d0l << 1) < beta4 && (d3l << 1) < beta4) {
                            LoopFilterLumaLarge(pix, xstride, ystride, tc, noP, noQ, maxLenP, maxLenQ);
                            continue;
                        }
                    }
                }
                if (d0 + d3 < beta) {
                    if (maxLenP > 2 && maxLenQ > 2 &&
                        Math.Abs(pix[-4 * xstride] - pix[-1 * xstride]) + Math.Abs(pix[3 * xstride] - pix[0 * xstride]) < beta3 && Math.Abs(pix[-1 * xstride] - pix[0 * xstride]) < tc25 &&
                        Math.Abs(pix[-4 * xstride + 3 * ystride] - pix[-1 * xstride + 3 * ystride]) + Math.Abs(pix[3 * xstride + 3 * ystride] - pix[0 * xstride + 3 * ystride]) < beta3 && Math.Abs(pix[-1 * xstride + 3 * ystride] - pix[0 * xstride + 3 * ystride]) < tc25 &&
                        (d0 << 1) < beta2 && (d3 << 1) < beta2) {
                        LoopFilterLumaStrong(pix, xstride, ystride, tc, tc << 1, tc * 3, noP, noQ);
                    } else {
                        int ndP = 1;
                        int ndQ = 1;
                        if (maxLenP > 1 && maxLenQ > 1) {
                            if (dp0 + dp3 < ((beta + (beta >> 1)) >> 3))
                                ndP = 2;
                            if (dq0 + dq3 < ((beta + (beta >> 1)) >> 3))
                                ndQ = 2;
                        }
                        LoopFilterLumaWeak(pix, xstride, ystride, tc, beta, noP, noQ, ndP, ndQ);
                    }
                }
            }
        }
    }

    private void LoopFilterChromaStrong(Pix<P> pix, int xstride, int ystride,
        int size, int tc, int noP, int noQ)
    {
        for (int d = 0; d < size; d++) {
            int p3 = pix[-4 * xstride];
            int p2 = pix[-3 * xstride];
            int p1 = pix[-2 * xstride];
            int p0 = pix[-1 * xstride];
            int q0 = pix[0 * xstride];
            int q1 = pix[1 * xstride];
            int q2 = pix[2 * xstride];
            int q3 = pix[3 * xstride];
            if (noP == 0) {
                pix[-1 * xstride] = Math.Clamp((p3 + p2 + p1 + 2 * p0 + q0 + q1 + q2 + 4) >> 3, p0 - tc, p0 + tc);
                pix[-2 * xstride] = Math.Clamp((2 * p3 + p2 + 2 * p1 + p0 + q0 + q1 + 4) >> 3, p1 - tc, p1 + tc);
                pix[-3 * xstride] = Math.Clamp((3 * p3 + 2 * p2 + p1 + p0 + q0 + 4) >> 3, p2 - tc, p2 + tc );
            }
            if (noQ == 0) {
                pix[0 * xstride] = Math.Clamp((p2 + p1 + p0 + 2 * q0 + q1 + q2 + q3 + 4) >> 3, q0 - tc, q0 + tc);
                pix[1 * xstride] = Math.Clamp((p1 + p0 + q0 + 2 * q1 + q2 + 2 * q3 + 4) >> 3, q1 - tc, q1 + tc);
                pix[2 * xstride] = Math.Clamp((p0 + q0 + q1 + 2 * q2 + 3 * q3 + 4) >> 3, q2 - tc, q2 + tc);
            }
            pix += ystride;
        }
    }

    private void LoopFilterChromaStrongOneSide(Pix<P> pix, int xstride, int ystride,
        int size, int tc, int noP, int noQ)
    {
        for (int d = 0; d < size; d++) {
            int p1 = pix[-2 * xstride];
            int p0 = pix[-1 * xstride];
            int q0 = pix[0 * xstride];
            int q1 = pix[1 * xstride];
            int q2 = pix[2 * xstride];
            int q3 = pix[3 * xstride];
            if (noP == 0) {
                pix[-1 * xstride] = Math.Clamp((3 * p1 + 2 * p0 + q0 + q1 + q2 + 4) >> 3, p0 - tc, p0 + tc);
            }
            if (noQ == 0) {
                pix[0 * xstride] = Math.Clamp((2 * p1 + p0 + 2 * q0 + q1 + q2 + q3 + 4) >> 3, q0 - tc, q0 + tc);
                pix[1 * xstride] = Math.Clamp((p1 + p0 + q0 + 2 * q1 + q2 + 2 * q3 + 4) >> 3, q1 - tc, q1 + tc);
                pix[2 * xstride] = Math.Clamp((p0 + q0 + q1 + 2 * q2 + 3 * q3 + 4) >> 3, q2 - tc, q2 + tc);
            }
            pix += ystride;
        }
    }

    private void LoopFilterChroma(HPtr<byte> _pix, int  _xstride, int _ystride,
        Ptr<int> _beta, Ptr<int> _tc, Ptr<byte> _noP, Ptr<byte> _noQ,
        Ptr<byte> _maxLenP, Ptr<byte> _maxLenQ, int shift)
    {
        int xstride = _xstride >> P.Size - 1;
        int ystride = _ystride >> P.Size - 1;
        int size          = shift != 0 ? 2 : 4;
        int end           = 8 / size;         // 8 samples a loop

        for (int i = 0; i < end; i++) {
            int tc = P.Depth < 10 ? (_tc[i] + (1 << (9 - P.Depth & 31))) >> (10 - P.Depth) : _tc[i] << (P.Depth - 10);
            if (tc != 0) {
                Pix<P> pix         = new Pix<P>(_pix) + i * size * ystride;
                int noP = _noP[i];
                int noQ = _noQ[i];

                int beta     = _beta[i] << (P.Depth - 8);
                int beta3   = beta >> 3;
                int beta2   = beta >> 2;

                int tc25     = ((tc * 5 + 1) >> 1);

                int maxLenP  = _maxLenP[i];
                int maxLenQ  = _maxLenQ[i];

                if (maxLenP == 0 || maxLenQ == 0)
                    continue;

                if (maxLenQ == 3){
                    int p1n  = shift != 0 ? pix[-2 * xstride + ystride] : pix[-2 * xstride + 3 * ystride];
                    int p2n = maxLenP == 1 ? p1n : (shift != 0 ? pix[-3 * xstride + ystride] : pix[-3 * xstride + 3 * ystride]);
                    int p0n  = shift != 0 ? pix[-1 * xstride + ystride] : pix[-1 * xstride + 3 * ystride];
                    int q0n  = shift != 0 ? pix[0 * xstride + ystride] : pix[0 * xstride + 3 * ystride];
                    int q1n  = shift != 0 ? pix[1 * xstride + ystride] : pix[1 * xstride + 3 * ystride];
                    int q2n  = shift != 0 ? pix[2 * xstride + ystride] : pix[2 * xstride + 3 * ystride];
                    int p3   = maxLenP == 1 ? pix[-2 * xstride] : pix[-4 * xstride];
                    int p2   = maxLenP == 1 ? pix[-2 * xstride] : pix[-3 * xstride];
                    int p1   = pix[-2 * xstride];
                    int p0   = pix[-1 * xstride];
                    int dp0  = Math.Abs(p2 - 2 * p1 + p0);
                    int dq0  = Math.Abs(pix[2 * xstride] - 2 * pix[1 * xstride] + pix[0 * xstride]);

                    int dp1 = Math.Abs(p2n - 2 * p1n + p0n);
                    int dq1 = Math.Abs(q2n - 2 * q1n + q0n);
                    int d0  = dp0 + dq0;
                    int d1  = dp1 + dq1;

                    if (d0 + d1 < beta) {
                        int p3n = maxLenP == 1 ? p1n : (shift != 0 ? pix[-4 * xstride + ystride] : pix[-4 * xstride + 3 * ystride]);
                        int q3n = shift != 0 ? pix[3 * xstride + ystride] : pix[3 * xstride + 3 * ystride];
                        int dsam0 = (d0 << 1) < beta2 && (Math.Abs(p3 - p0) + Math.Abs(pix[0 * xstride] - pix[3 * xstride])     < beta3) &&
                            Math.Abs(p0 - pix[0 * xstride])   < tc25 ? 1 : 0;
                        int dsam1 = (d1 << 1) < beta2 && (Math.Abs(p3n - p0n) + Math.Abs(q0n - q3n) < beta3) &&
                            Math.Abs(p0n - q0n) < tc25 ? 1 : 0;
                        if (dsam0 == 0 || dsam1 == 0)
                            maxLenP = maxLenQ = 1;
                    } else {
                        maxLenP = maxLenQ = 1;
                    }
                }

                if (maxLenP == 3 && maxLenQ == 3)
                    LoopFilterChromaStrong(pix, xstride, ystride, size, tc, noP, noQ);
                else if (maxLenQ == 3)
                    LoopFilterChromaStrongOneSide(pix, xstride, ystride, size, tc, noP, noQ);
                else
                    LoopFilterChromaWeak(pix, xstride, ystride, size, tc, noP, noQ);
            }
        }
    }

    internal override void FilterChroma(int vertical, HPtr<byte> pix, int stride, ref DeblockEdge edge, int shift) =>
        LoopFilterChroma(pix, vertical != 0 ? P.Size : stride, vertical != 0 ? stride : P.Size,
            ((Span<int>)edge.Beta).P(), ((Span<int>)edge.Tc).P(), ((Span<byte>)edge.NoP).P(), ((Span<byte>)edge.NoQ).P(), ((Span<byte>)edge.MaxLenP).P(), ((Span<byte>)edge.MaxLenQ).P(), shift);

    internal override void FilterLuma(int vertical, HPtr<byte> pix, int stride, ref DeblockEdge edge, int horCtuEdge)
    {
        if (Simd256)
        {
            DeblockLumaSimd(pix, stride, vertical != 0, ref edge, horCtuEdge);
            return;
        }
        LoopFilterLuma(pix, vertical != 0 ? P.Size : stride, vertical != 0 ? stride : P.Size,
            ((Span<int>)edge.Beta).P(), ((Span<int>)edge.Tc).P(), ((Span<byte>)edge.NoP).P(), ((Span<byte>)edge.NoQ).P(), ((Span<byte>)edge.MaxLenP).P(), ((Span<byte>)edge.MaxLenQ).P(), horCtuEdge);
    }

    internal override int LadfLevel(int vertical, HPtr<byte> _pix, int stride)
    {
        var pix = new Pix<P>(_pix);
        int xstride = (vertical != 0 ? P.Size : stride) >> P.Size - 1, ystride = (vertical != 0 ? stride : P.Size) >> P.Size - 1;
        return (pix[-xstride] + pix[-xstride + 3 * ystride] + pix[0] + pix[3 * ystride]) >> 2;
    }

    internal override void BandFilter(int tab, HPtr<byte> _dst, HPtr<byte> _src,
                                      int strideDst, int strideSrc,
                                      HPtr<short> saoOffsetVal, int saoLeftClass,
                                      int width, int height)
    {
        Pix<P> dst = new Pix<P>(_dst);
        Pix<P> src = new Pix<P>(_src);
        Stack32<int> offsetTableBuf = default;
        Span<int> offsetTable = offsetTableBuf;
        if (Simd256)
        {
            SaoBandAvx2(_dst.A!, _dst.O, strideDst, _src.A!, _src.O, strideSrc, saoOffsetVal.Span(5), saoLeftClass, width, height);
            return;
        }
        int k, y, x;
        int shift  = P.Depth - 5;

        strideDst >>= P.Size - 1;
        strideSrc >>= P.Size - 1;

        for (k = 0; k < 4; k++)
            offsetTable[(k + saoLeftClass) & 31] = saoOffsetVal[k + 1];
        for (y = 0; y < height; y++) {
            for (x = 0; x < width; x++)
                dst[x] = Clip(src[x] + offsetTable[(src[x] >> shift) & 31]);
            dst += strideDst;
            src += strideSrc;
        }
    }

    internal override void EdgeFilter(int tab, HPtr<byte> _dst, HPtr<byte> _src, int strideDst, HPtr<short> saoOffsetVal, int eo, int width, int height)
    {
        Pix<P> dst = new Pix<P>(_dst), src = new Pix<P>(_src);
        const int StrideBytes = 2 * MAX_PB_SIZE + 64;
        int strideSrc = StrideBytes >> P.Size - 1;
        strideDst >>= P.Size - 1;
        int step = eo switch { 0 => 1, 1 => strideSrc, 2 => strideSrc + 1, _ => strideSrc - 1 };
        ReadOnlySpan<byte> edgeIdx = [1, 2, 0, 3, 4];
        InlineArray5<int> offsetsBuf = default;
        Span<int> offsets = offsetsBuf;
        for (int i = 0; i < 5; i++) offsets[i] = saoOffsetVal[edgeIdx[i]];
        if (Simd256)
        {
            SaoEdgeAvx2(_dst.A!, _dst.O, strideDst << P.Size - 1, _src.A!, _src.O, StrideBytes, step * P.Size, offsets, width, height);
            return;
        }
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int c = src[x], a = src[x - step], b = src[x + step];
                int d = (c > a ? 1 : 0) - (c < a ? 1 : 0) + (c > b ? 1 : 0) - (c < b ? 1 : 0);
                dst[x] = Clip(c + offsets[2 + d]);
            }
            src += strideSrc;
            dst += strideDst;
        }
    }

    internal override void EdgeRestore(int restore, HPtr<byte> _dst, HPtr<byte> _src,
                                        int strideDst, int strideSrc, SaoParams sao,
                                        Ptr<int> borders, int _width, int _height,
                                        int cIdx, Ptr<byte> vertEdge,
                                        Ptr<byte> horizEdge, Ptr<byte> diagEdge)
    {
        int x, y;
        Pix<P> dst = new Pix<P>(_dst);
        Pix<P> src = new Pix<P>(_src);
        HPtr<short> saoOffsetVal = sao.OffsetVal.H(cIdx * 5);
        int saoEoClass    = sao.EoClass[cIdx];
        int initX = 0, initY = 0, width = _width, height = _height;

        strideDst >>= P.Size - 1;
        strideSrc >>= P.Size - 1;

        if (saoEoClass != SAO_EO_VERT) {
            if (borders[0] != 0) {
                int offsetVal = saoOffsetVal[0];
                for (y = 0; y < height; y++) {
                    dst[y * strideDst] = Clip(src[y * strideSrc] + offsetVal);
                }
                initX = 1;
            }
            if (borders[2] != 0) {
                int offsetVal = saoOffsetVal[0];
                int offset     = width - 1;
                for (x = 0; x < height; x++) {
                    dst[x * strideDst + offset] = Clip(src[x * strideSrc + offset] + offsetVal);
                }
                width--;
            }
        }
        if (saoEoClass != SAO_EO_HORIZ) {
            if (borders[1] != 0) {
                int offsetVal = saoOffsetVal[0];
                for (x = initX; x < width; x++)
                    dst[x] = Clip(src[x] + offsetVal);
                initY = 1;
            }
            if (borders[3] != 0) {
                int offsetVal   = saoOffsetVal[0];
                int yStrideDst = strideDst * (height - 1);
                int yStrideSrc = strideSrc * (height - 1);
                for (x = initX; x < width; x++)
                    dst[x + yStrideDst] = Clip(src[x + yStrideSrc] + offsetVal);
                height--;
            }
        }

        if (restore != 0)
        {
            int saveUpperLeft  = diagEdge[0] == 0 && saoEoClass == SAO_EO_135D && borders[0] == 0 && borders[1] == 0 ? 1 : 0;
            int saveUpperRight = diagEdge[1] == 0 && saoEoClass == SAO_EO_45D  && borders[1] == 0 && borders[2] == 0 ? 1 : 0;
            int saveLowerRight = diagEdge[2] == 0 && saoEoClass == SAO_EO_135D && borders[2] == 0 && borders[3] == 0 ? 1 : 0;
            int saveLowerLeft  = diagEdge[3] == 0 && saoEoClass == SAO_EO_45D  && borders[0] == 0 && borders[3] == 0 ? 1 : 0;

            // Restore pixels that can't be modified
            if (vertEdge[0] != 0 && saoEoClass != SAO_EO_VERT) {
                for(y = initY+saveUpperLeft; y< height-saveLowerLeft; y++)
                    dst[y*strideDst] = src[y*strideSrc];
            }
            if (vertEdge[1] != 0 && saoEoClass != SAO_EO_VERT) {
                for(y = initY+saveUpperRight; y< height-saveLowerRight; y++)
                    dst[y*strideDst+width-1] = src[y*strideSrc+width-1];
            }

            if (horizEdge[0] != 0 && saoEoClass != SAO_EO_HORIZ) {
                for(x = initX+saveUpperLeft; x < width-saveUpperRight; x++)
                    dst[x] = src[x];
            }
            if (horizEdge[1] != 0 && saoEoClass != SAO_EO_HORIZ) {
                for(x = initX+saveLowerLeft; x < width-saveLowerRight; x++)
                    dst[(height-1)*strideDst+x] = src[(height-1)*strideSrc+x];
            }
            if (diagEdge[0] != 0 && saoEoClass == SAO_EO_135D)
                dst[0] = src[0];
            if (diagEdge[1] != 0 && saoEoClass == SAO_EO_45D)
                dst[width-1] = src[width-1];
            if (diagEdge[2] != 0 && saoEoClass == SAO_EO_135D)
                dst[strideDst*(height-1)+width-1] = src[strideSrc*(height-1)+width-1];
            if (diagEdge[3] != 0 && saoEoClass == SAO_EO_45D)
                dst[strideDst*(height-1)] = src[strideSrc*(height-1)];

        }
    }


}
