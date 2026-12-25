// Port of libavcodec/h264_loopfilter.c and the filter caches of h264_slice.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

internal sealed partial class H264Slice
{
    /// <summary>loop_filter for the macroblocks [startX, endX) of the current row (pair).</summary>
    private void LoopFilterRow(int startX, int endX)
    {
        if (_runCount != 0) EndRun();
        if (DeblockingFilter == 0) return;
        switch (_bitDepth)
        {
            case 8: LoopFilterRow<Px8>(startX, endX); break;
            case 9: LoopFilterRow<Px9>(startX, endX); break;
            case 10: LoopFilterRow<Px10>(startX, endX); break;
            case 12: LoopFilterRow<Px12>(startX, endX); break;
            default: LoopFilterRow<Px14>(startX, endX); break;
        }
    }

    private void LoopFilterRow<P>(int startX, int endX) where P : struct, IPixel
    {
        int row = MbY, lastRow = MbY + (_frameMbaff ? 1 : 0), bd = 6 * (P.Depth - 8);
        _lfA = 52 + AlphaC0Offset - bd;
        _lfB = 52 + BetaOffset - bd;
        _edge.Key = -1;
        int blockH = _chromaIdc >= 2 ? 16 : 8, cw = _chromaIdc == 3 ? 16 : 8;
        for (int x = startX; x < endX; x++)
            for (int my = row; my <= lastRow; my++)
            {
                int xy = MbXy = x + my * _mbStride + _mbBias, type = _mbType[xy];
                if (_frameMbaff) MbField = (type & Mb.Interlaced) != 0;
                MbX = x;
                MbY = my;
                int ls = _ls, uvls = _uvls;
                int y = _yOff + (x * P.Size + my * ls) * 16;
                int cb = _cbOff + x * P.Size * cw + my * uvls * blockH, cr = _crOff + x * P.Size * cw + my * uvls * blockH;
                if (MbField)
                {
                    if ((my & 1) != 0)
                    {
                        y -= ls * 15;
                        cb -= uvls * (blockH - 1);
                        cr -= uvls * (blockH - 1);
                    }
                    ls *= 2;
                    uvls *= 2;
                }
                BackupBorder<P>(y, cb, cr, ls, uvls);
                if (HasMotionOfNeighbours(xy)) continue;
                if (FindFilterNeighbours(type)) continue;
                int qp = _qscaleTab[xy];
                ChromaQp0 = ChromaQp(_pps, 0, qp);
                ChromaQp1 = ChromaQp(_pps, 1, qp);
                (_lfY, _lfCb, _lfCr, _lfLs, _lfUvls) = (y, cb, cr, ls, uvls);
                FilterMb<P>(type, qp);
            }
        MbX = endX;
        MbY = row;
        ChromaQp0 = ChromaQp(_pps, 0, Qscale);
        ChromaQp1 = ChromaQp(_pps, 1, Qscale);
    }

    /// <summary>The motion of whole macroblocks, <see cref="H264PicContext.WholeMotion"/>.</summary>
    private int[] _wholeMotion = [];
    /// <summary>Whether the slice may mark macroblocks: only in frames without MBAFF.</summary>
    private bool _markMotion;

    /// <summary>
    /// Remembers the motion of a 16x16 macroblock without coefficients. If the macroblocks to the left of and above it have the same mark, the
    /// strength of all its edges is zero, which <see cref="HasMotionOfNeighbours"/> finds out without looking at any other table.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MarkMotion(int xy, int r0, int r1, int mv0, int mv1) =>
        Vector128.Create(mv0, mv1, (byte)r0 | (byte)r1 << 8, SliceNum).CopyTo(_wholeMotion.AsSpan(4 * xy));

    /// <summary>For all other macroblocks: the slice number 0 does not exist.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UnmarkMotion(int xy) => _wholeMotion[4 * xy + 3] = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasMotionOfNeighbours(int xy)
    {
        var m = _wholeMotion.AsSpan(4 * (xy - _mbStride), 4 * _mbStride + 4);
        if (m[^1] != SliceNum) return false;
        var cur = Vector128.Create(m[^4..]);
        return ((cur ^ Vector128.Create(m[^8..])) | (cur ^ Vector128.Create(m))) == Vector128<int>.Zero;
    }

    /// <summary>First half of fill_filter_caches; true if the macroblock needs no filtering.</summary>
    private bool FindFilterNeighbours(int mbType)
    {
        int xy = MbXy, stride = _mbStride, top = xy - (MbField ? 2 * stride : stride), l0 = xy - 1, l1 = xy - 1;
        int[] types = _mbType;
        if (_frameMbaff)
        {
            bool leftField = (types[xy - 1] & Mb.Interlaced) != 0, cur = (mbType & Mb.Interlaced) != 0;
            if ((MbY & 1) != 0)
            {
                if (leftField != cur) l0 -= stride;
            }
            else
            {
                if (cur && (types[top] & Mb.Interlaced) == 0) top += stride;
                if (leftField != cur) l1 += stride;
            }
        }
        _topMbXy = top;
        _leftXy0 = l0;
        _leftXy1 = l1;
        byte[] qt = _qscaleTab;
        int thresh = QpThresh, qp = qt[xy];
        if (qp <= thresh && (qp + qt[l0] + 1) >> 1 <= thresh && (qp + qt[top] + 1) >> 1 <= thresh)
        {
            if (!_frameMbaff) return true;
            if ((qp + qt[l1] + 1) >> 1 <= thresh && (MbY < 2 || (qp + qt[top - stride] + 1) >> 1 <= thresh)) return true;
        }
        int tt = types[top], lt0 = types[l0], lt1 = types[l1];
        if (DeblockingFilter == 2)
        {
            if (_sliceTab[top] != SliceNum) tt = 0;
            if (_sliceTab[l1] != SliceNum) lt0 = lt1 = 0;
        }
        else
        {
            if (_sliceTab[top] == 0xFFFF) tt = 0;
            if (_sliceTab[l1] == 0xFFFF) lt0 = lt1 = 0;
        }
        _topType = tt;
        _leftType0 = lt0;
        _leftType1 = lt1;
        return false;
    }

    private int _lfA, _lfB;

    private static uint Tc(int indexA, uint bs)
    {
        var t = H264Tables.Tc0.Slice(indexA * 4, 4);
        return (byte)t[(int)(bs & 3)] | (uint)(byte)t[(int)(bs >> 8 & 3)] << 8 | (uint)(byte)t[(int)(bs >> 16 & 3)] << 16 | (uint)(byte)t[(int)(bs >> 24 & 3)] << 24;
    }

    /// <summary>
    /// What the filters need to know about the quantisers of an edge: alpha and beta in bytes (of both chroma planes in one value), and
    /// the limits tc0 for the strengths 0 to 3, a byte each; one more for chroma.
    /// </summary>
    private struct EdgeLimits
    {
        public int Key;
        public uint Luma, LumaTc, Chroma, CbTc, CrTc;
    }

    /// <summary>The limits of the last edge. Most edges of a picture have the same quantisers.</summary>
    private EdgeLimits _edge;

    /// <summary>Sets <see cref="_edge"/> for the quantisers of the three planes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetLimits(int qp, int qpCb, int qpCr)
    {
        int key = qp | qpCb << 8 | qpCr << 16;
        if (_edge.Key != key) FindLimits(key, qp, qpCb, qpCr);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FindLimits(int key, int qp, int qpCb, int qpCr)
    {
        _edge.Key = key;
        _edge.Luma = LimitsOf(qp);
        _edge.LumaTc = TcRow(qp + _lfA);
        _edge.Chroma = LimitPair(qpCb, qpCr);
        _edge.CbTc = IncBytes(TcRow(qpCb + _lfA));
        _edge.CrTc = IncBytes(TcRow(qpCr + _lfA));
    }

    private uint LimitsOf(int qp) => H264Tables.Alpha[qp + _lfA] | (uint)H264Tables.Beta[qp + _lfB] << 8;

    private static uint TcRow(int indexA) => Tc(indexA, 0x03020100);

    /// <summary>The limits of the four strengths in <paramref name="bs"/> from a row of <see cref="EdgeLimits"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ChooseTc(uint row, uint bs)
    {
        if (Ssse3.IsSupported) return Ssse3.Shuffle(Vector128.CreateScalar(row).AsByte(), Vector128.CreateScalar(bs).AsByte()).AsUInt32().ToScalar();
        return row >> (int)(8 * (bs & 3)) & 0xFF | (row >> (int)(8 * (bs >> 8 & 3)) & 0xFF) << 8 | (row >> (int)(8 * (bs >> 16 & 3)) & 0xFF) << 16 | row >> (int)(8 * (bs >> 24 & 3)) << 24;
    }

    /// <summary>filter_mb_edgev/h: bS values are packed in bytes; a first value of 4 selects the intra filter.</summary>
    /// <param name="limits">Alpha and beta in bytes.</param>
    /// <param name="tc">The limits tc0 of the strengths 0 to 3.</param>
    private void EdgeLuma<P>(byte[] d, int o, int xs, int ys, uint bs, uint limits, uint tc) where P : struct, IPixel
    {
        int alpha = (int)(limits & 0xFF), beta = (int)(limits >> 8);
        if (alpha == 0 || beta == 0) return;
        if (P.Size == 1)
        {
            if ((byte)bs < 4)
            {
                if (xs == 1) H264DeblockSimd.LumaH(d, o, ys, alpha, beta, ChooseTc(tc, bs));
                else H264DeblockSimd.LumaV(d, o, xs, alpha, beta, ChooseTc(tc, bs));
            }
            else if (xs == 1) H264DeblockSimd.LumaIntraH(d, o, ys, alpha, beta);
            else H264DeblockSimd.LumaIntraV(d, o, xs, alpha, beta);
            return;
        }
        if (P.Depth <= 12)
        {
            if ((byte)bs < 4)
            {
                if (xs == 2) H264DeblockHigh.LumaH(d, o, ys, alpha, beta, ChooseTc(tc, bs), P.Depth);
                else H264DeblockHigh.LumaV(d, o, xs, alpha, beta, ChooseTc(tc, bs), P.Depth);
            }
            else if (xs == 2) H264DeblockHigh.LumaIntraH(d, o, ys, alpha, beta, P.Depth);
            else H264DeblockHigh.LumaIntraV(d, o, xs, alpha, beta, P.Depth);
            return;
        }
        if ((byte)bs < 4) H264Deblock.Luma<P>(d, o, xs, ys, 4, alpha, beta, ChooseTc(tc, bs));
        else H264Deblock.LumaIntra<P>(d, o, xs, ys, 16, alpha, beta);
    }

    /// <summary>The same edge of both chroma planes in 4:4:4 video, which are filtered like luma.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EdgeChroma444<P>(int cb, int cr, int xs, int ys, uint bs, int qpCb, int qpCr) where P : struct, IPixel
    {
        EdgeLuma<P>(_cb, cb, xs, ys, bs, LimitsOf(qpCb), TcRow(qpCb + _lfA));
        EdgeLuma<P>(_cr, cr, xs, ys, bs, LimitsOf(qpCr), TcRow(qpCr + _lfA));
    }

    /// <summary>The same edge of both chroma planes, with the limits in <see cref="_edge"/>.</summary>
    private void EdgeChroma<P>(int cb, int cr, int xs, int ys, int n, uint bs, int qpCb, int qpCr) where P : struct, IPixel
    {
        if (P.Depth > 12)
        {
            EdgeChroma<P>(_cb, cb, xs, ys, n, bs, qpCb);
            EdgeChroma<P>(_cr, cr, xs, ys, n, bs, qpCr);
            return;
        }
        uint ab = _edge.Chroma;
        if (ab == 0) return;
        bool intra = (byte)bs >= 4;
        ulong tc = intra ? 0 : ChooseTc(_edge.CbTc, bs) | (ulong)ChooseTc(_edge.CrTc, bs) << 32;
        if (P.Size == 2)
        {
            if (xs == 2) H264DeblockHigh.ChromaH(_cb, cb, _cr, cr, ys, ab, tc, intra, n, P.Depth);
            else H264DeblockHigh.ChromaV(_cb, cb, _cr, cr, xs, ab, tc, intra, P.Depth);
        }
        else if (xs == 1) H264DeblockSimd.ChromaH(_cb, cb, _cr, cr, ys, ab, tc, intra, n);
        else H264DeblockSimd.ChromaV(_cb, cb, _cr, cr, xs, ab, tc, intra);
    }

    /// <summary>filter_mb_edgecv/ch with n samples per bS value.</summary>
    private void EdgeChroma<P>(byte[] d, int o, int xs, int ys, int n, uint bs, int qp) where P : struct, IPixel
    {
        int ia = qp + _lfA, alpha = H264Tables.Alpha[ia], beta = H264Tables.Beta[qp + _lfB];
        if (alpha == 0 || beta == 0) return;
        if ((byte)bs < 4) H264Deblock.Chroma<P>(d, o, xs, ys, n, alpha, beta, IncBytes(Tc(ia, bs)));
        else H264Deblock.ChromaIntra<P>(d, o, xs, ys, 4 * n, alpha, beta);
    }

    /// <summary>Adds one to each byte without carries (0xFF becomes 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint IncBytes(uint v) => ((v & 0x7F7F7F7F) + 0x01010101) ^ (v & 0x80808080);

    /// <summary>The top edge of a frame macroblock below a field macroblock pair is filtered once per field.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FilterTopFields<P>(int mbType, int qp, uint coded) where P : struct, IPixel
    {
        int n = MbXy - 2 * _mbStride, ls = _lfLs, uvls = _lfUvls;
        (_lfLs, _lfUvls) = (2 * ls, 2 * uvls);
        for (int j = 0; j < 2; j++, n += _mbStride)
        {
            uint bs = 0x03030303;
            if (((mbType | _mbType[n]) & Mb.Intra) == 0)
            {
                uint two = coded | CodedBlocks(n, _mbType[n]) >> 12;
                bs = RowStrength(two, ~two);
            }
            int q = _qscaleTab[n];
            FilterRow<P>(0, bs, (qp + q + 1) >> 1, (ChromaQp0 + ChromaQp(_pps, 0, q) + 1) >> 1, (ChromaQp1 + ChromaQp(_pps, 1, q) + 1) >> 1, true);
            _lfY += ls;
            _lfCb += uvls;
            _lfCr += uvls;
        }
        (_lfY, _lfCb, _lfCr, _lfLs, _lfUvls) = (_lfY - 2 * ls, _lfCb - 2 * uvls, _lfCr - 2 * uvls, ls, uvls);
    }

    private void EdgeLumaMbaff<P>(byte[] d, int o, int ys, uint bs, int qp) where P : struct, IPixel
    {
        int ia = qp + _lfA, alpha = H264Tables.Alpha[ia], beta = H264Tables.Beta[qp + _lfB];
        if (alpha == 0 || beta == 0) return;
        if ((byte)bs < 4) H264Deblock.Luma<P>(d, o, P.Size, ys, 2, alpha, beta, Tc(ia, bs));
        else H264Deblock.LumaIntra<P>(d, o, P.Size, ys, 8, alpha, beta);
    }

    /// <summary>The thresholds alpha and beta, in bytes, of a left edge that meets two macroblocks with the quantisers qa and qb.</summary>
    private uint LimitPair(int qa, int qb) =>
        (uint)(H264Tables.Alpha[qa + _lfA] | H264Tables.Beta[qa + _lfB] << 8 | H264Tables.Alpha[qb + _lfA] << 16 | H264Tables.Beta[qb + _lfB] << 24);

    /// <summary>The left edge between a frame and a field macroblock pair: eight bS values and two quantisers.</summary>
    /// <param name="coded">The blocks of the macroblock that have coefficients.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FilterMbaffLeft<P>(int mbType, int q, uint coded) where P : struct, IPixel
    {
        int y = _lfY, cb = _lfCb, cr = _lfCr, ls = _lfLs, uvls = _lfUvls;
        // bS values of the rows next to the first and the second macroblock of the pair
        uint sA = 0x04040404, sB = 0x04040404;
        if ((mbType & Mb.Intra) == 0)
        {
            uint left0 = ColumnToRow(CodedBlocks(_leftXy0, _leftType0) >> 3), left1 = ColumnToRow(CodedBlocks(_leftXy1, _leftType1) >> 3), own = ColumnToRow(coded);
            if (MbField)
            {
                // a row of blocks here spans two rows of a frame macroblock: the first macroblock meets the upper half
                uint a = left0 | (own & 1) * 3 | (own >> 1 & 1) * 12, b = left1 | (own >> 2 & 1) * 3 | (own >> 3) * 12;
                if ((_leftType0 & Mb.Intra) == 0) sA = RowStrength(a, ~a);
                if ((_leftType1 & Mb.Intra) == 0) sB = RowStrength(b, ~b);
            }
            else
            {
                int half = (MbY & 1) * 2;
                left0 >>= half;
                left1 >>= half;
                uint a = own | (left0 & 1) * 3 | (left0 >> 1 & 1) * 12, b = own | (left1 & 1) * 3 | (left1 >> 1 & 1) * 12;
                if ((_leftType0 & Mb.Intra) == 0) sA = RowStrength(a, ~a);
                if ((_leftType1 & Mb.Intra) == 0) sB = RowStrength(b, ~b);
            }
        }
        int q0 = _qscaleTab[_leftXy0], q1 = _qscaleTab[_leftXy1];
        int c0 = ChromaQp0, c1 = ChromaQp1;
        int b0 = (c0 + ChromaQp(_pps, 0, q0) + 1) >> 1, b1 = (c0 + ChromaQp(_pps, 0, q1) + 1) >> 1;
        int r0 = (c1 + ChromaQp(_pps, 1, q0) + 1) >> 1, r1 = (c1 + ChromaQp(_pps, 1, q1) + 1) >> 1;
        q0 = (q + q0 + 1) >> 1;
        q1 = (q + q1 + 1) >> 1;
        int ch = _chromaIdc >= 2 ? 16 : 8, yB, cB;
        if (MbField)
        {
            yB = 8 * ls;
            cB = ch / 2 * uvls;
        }
        else
        {
            yB = ls;
            cB = uvls;
            ls *= 2;
            uvls *= 2;
        }
        if (P.Size == 1 && _chromaIdc <= 1)
        {
            uint limits = LimitPair(q0, q1), limitsCb = LimitPair(b0, b1), limitsCr = LimitPair(r0, r1);
            bool intraA = (byte)sA >= 4, intraB = (byte)sB >= 4;
            ulong tc = Tc(q0 + _lfA, sA) | (ulong)Tc(q1 + _lfA, sB) << 32;
            ulong tcCb = IncBytes(Tc(b0 + _lfA, sA)) | (ulong)IncBytes(Tc(b1 + _lfA, sB)) << 32;
            ulong tcCr = IncBytes(Tc(r0 + _lfA, sA)) | (ulong)IncBytes(Tc(r1 + _lfA, sB)) << 32;
            for (int pass = 0; pass < 2; pass++)
            {
                // first the parts next to intra macroblocks, then the others; an alpha of zero switches the filter off
                bool intra = pass == 0;
                uint use = (intraA == intra ? 0xFFFFU : 0) | (intraB == intra ? 0xFFFF0000 : 0);
                if (use == 0) continue;
                H264DeblockSimd.LumaHalves(_y, y, y + yB, ls, limits & use, tc, intra);
                if (_chromaIdc != 0) H264DeblockSimd.ChromaHalves(_cb, cb, _cr, cr, cB, uvls, limitsCb & use, limitsCr & use, tcCb, tcCr, intra);
            }
            return;
        }
        EdgeLumaMbaff<P>(_y, y, ls, sA, q0);
        EdgeLumaMbaff<P>(_y, y + yB, ls, sB, q1);
        if (_chromaIdc == 0) return;
        if (_chromaIdc == 3)
        {
            EdgeLumaMbaff<P>(_cb, cb, uvls, sA, b0);
            EdgeLumaMbaff<P>(_cb, cb + cB, uvls, sB, b1);
            EdgeLumaMbaff<P>(_cr, cr, uvls, sA, r0);
            EdgeLumaMbaff<P>(_cr, cr + cB, uvls, sB, r1);
            return;
        }
        int m = ch / 8;
        EdgeChroma<P>(_cb, cb, P.Size, uvls, m, sA, b0);
        EdgeChroma<P>(_cb, cb + cB, P.Size, uvls, m, sB, b1);
        EdgeChroma<P>(_cr, cr, P.Size, uvls, m, sA, r0);
        EdgeChroma<P>(_cr, cr + cB, P.Size, uvls, m, sB, r1);
    }
}
