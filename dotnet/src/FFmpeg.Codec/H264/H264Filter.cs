// Port of libavcodec/h264_loopfilter.c and the filter caches of h264_slice.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

internal sealed partial class H264Slice
{
    /// <summary>loop_filter for the macroblocks [startX, endX) of the current row (pair).</summary>
    private void LoopFilterRow(int startX, int endX)
    {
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
                if (FindFilterNeighbours(type)) continue;
                int qp = _qscaleTab[xy];
                ChromaQp0 = ChromaQp(_pps, 0, qp);
                ChromaQp1 = ChromaQp(_pps, 1, qp);
                (_lfY, _lfCb, _lfCr, _lfLs, _lfUvls) = (y, cb, cr, ls, uvls);
                // only MBAFF mixes frame and field macroblocks
                if (_frameMbaff && (((type ^ _topType) & Mb.Interlaced) != 0 && _topType != 0 || ((type ^ _leftType0) & Mb.Interlaced) != 0 && _leftType0 != 0))
                {
                    FillFilterCaches(type);
                    FilterMixedMb<P>(type, y, cb, cr, ls, uvls);
                }
                else FilterMb<P>(type, qp);
            }
        MbX = endX;
        MbY = row;
        ChromaQp0 = ChromaQp(_pps, 0, Qscale);
        ChromaQp1 = ChromaQp(_pps, 1, Qscale);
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

    /// <summary>Second half of fill_filter_caches, needed only next to macroblocks of the other kind in MBAFF pictures.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FillFilterCaches(int mbType)
    {
        int xy = MbXy, top = _topMbXy, l0 = _leftXy0;
        _cbp = _cbpTab[xy];
        if ((mbType & Mb.Intra) != 0) return;
        FillFilterMotion(mbType, 0);
        if (ListCount == 2) FillFilterMotion(mbType, 1);

        ReadOnlySpan<byte> n = _nnzTab.AsSpan(xy * 48, 16);
        var c = _nnzCache.AsSpan(0, 40);
        n.Slice(0, 4).CopyTo(c[(4 + 8)..]);
        n.Slice(4, 4).CopyTo(c[(4 + 16)..]);
        n.Slice(8, 4).CopyTo(c[(4 + 24)..]);
        n.Slice(12, 4).CopyTo(c[(4 + 32)..]);
        if (_topType != 0) _nnzTab.AsSpan(top * 48 + 12, 4).CopyTo(c[4..]);
        if (_leftType0 != 0)
        {
            n = _nnzTab.AsSpan(l0 * 48, 16);
            c[3 + 8] = n[3];
            c[3 + 16] = n[7];
            c[3 + 24] = n[11];
            c[3 + 32] = n[15];
        }
        if (!_pps.Cabac && _transform8x8) FixFilterNnz(mbType);
    }

    /// <summary>CAVLC stores the coefficients of 8x8 blocks per 4x4 block; the filter needs them per 8x8 block.</summary>
    private void FixFilterNnz(int mbType)
    {
        var c = _nnzCache.AsSpan(0, 40);
        if ((_topType & Mb.Dct8x8) != 0)
        {
            int v = _cbpTab[_topMbXy];
            c[4] = c[5] = (byte)((v & 0x4000) >> 12);
            c[6] = c[7] = (byte)((v & 0x8000) >> 12);
        }
        if ((_leftType0 & Mb.Dct8x8) != 0) c[3 + 8] = c[3 + 16] = (byte)((_cbpTab[_leftXy0] & 0x2000) >> 12);
        if ((_leftType1 & Mb.Dct8x8) != 0) c[3 + 24] = c[3 + 32] = (byte)((_cbpTab[_leftXy1] & 0x8000) >> 12);
        if ((mbType & Mb.Dct8x8) == 0) return;
        for (int i = 0; i < 4; i++)
        {
            int p = S0 + (i & 1) * 2 + (i >> 1) * 16;
            c[p] = c[p + 1] = c[p + 8] = c[p + 9] = (byte)((_cbp & (0x1000 << i)) >> 12);
        }
    }

    /// <summary>fill_filter_caches_inter.</summary>
    private void FillFilterMotion(int mbType, int list)
    {
        int bs = _bStride, field = _frameMbaff && MbField ? 20 : 2, b = list * 40, xy = MbXy;
        var rc = _refCache.AsSpan(b, 40);
        var mc = _mvCache.AsSpan(b, 40);
        sbyte[] rf = list == 0 ? _ref0 : _ref1;
        int[] mv = list == 0 ? _mv0 : _mv1;
        int[] r2f = _ctx.Ref2Frm;
        if (Mb.UsesList(_topType, list))
        {
            int m = ((_sliceTab[_topMbXy] & 31) * 2 + list) * 64 + field;
            mv.AsSpan(_mb2b[_topMbXy] + 3 * bs, 4).CopyTo(mc.Slice(S0 - 8, 4));
            rc[S0 - 8] = rc[S0 - 7] = (sbyte)r2f[m + rf[4 * _topMbXy + 2]];
            rc[S0 - 6] = rc[S0 - 5] = (sbyte)r2f[m + rf[4 * _topMbXy + 3]];
        }
        else
        {
            mc.Slice(S0 - 8, 4).Clear();
            rc.Slice(S0 - 8, 4).Fill(ListNotUsed);
        }
        if (((mbType ^ _leftType0) & Mb.Interlaced) == 0)
        {
            if (Mb.UsesList(_leftType0, list))
            {
                int m = ((_sliceTab[_leftXy0] & 31) * 2 + list) * 64 + field, bxy = _mb2b[_leftXy0] + 3;
                mc[S0 - 1] = mv[bxy];
                mc[S0 + 7] = mv[bxy + bs];
                mc[S0 + 15] = mv[bxy + 2 * bs];
                mc[S0 + 23] = mv[bxy + 3 * bs];
                rc[S0 - 1] = rc[S0 + 7] = (sbyte)r2f[m + rf[4 * _leftXy0 + 1]];
                rc[S0 + 15] = rc[S0 + 23] = (sbyte)r2f[m + rf[4 * _leftXy0 + 3]];
            }
            else
            {
                mc[S0 - 1] = mc[S0 + 7] = mc[S0 + 15] = mc[S0 + 23] = 0;
                rc[S0 - 1] = rc[S0 + 7] = rc[S0 + 15] = rc[S0 + 23] = ListNotUsed;
            }
        }
        if (!Mb.UsesList(mbType, list))
        {
            for (int i = S0; i < S0 + 32; i += 8)
            {
                mc.Slice(i, 4).Clear();
                rc.Slice(i, 4).Fill(ListNotUsed);
            }
            return;
        }
        int own = ((SliceNum & 31) * 2 + list) * 64 + field;
        for (int i = 0; i < 4; i++)
        {
            int p = S0 + (i & 1) * 2 + (i >> 1) * 16;
            rc[p] = rc[p + 1] = rc[p + 8] = rc[p + 9] = (sbyte)r2f[own + rf[4 * xy + i]];
        }
        int src = 4 * MbX + 4 * MbY * bs;
        for (int i = 0; i < 4; i++) mv.AsSpan(src + i * bs, 4).CopyTo(mc.Slice(S0 + 8 * i, 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MvDiffers(int a, int b, int limit) =>
        (uint)((short)a - (short)b + 3) >= 7u || Math.Abs((a >> 16) - (b >> 16)) >= limit;

    private bool CheckMv(int b, int bn, int limit)
    {
        sbyte[] rc = _refCache;
        int[] mc = _mvCache;
        bool v = rc[b] != rc[bn];
        if (!v && rc[b] != -1) v = MvDiffers(mc[b], mc[bn], limit);
        if (ListCount != 2) return v;
        if (!v) v = rc[40 + b] != rc[40 + bn] || MvDiffers(mc[40 + b], mc[40 + bn], limit);
        if (!v) return false;
        if (rc[b] != rc[40 + bn] || rc[40 + b] != rc[bn]) return true;
        return MvDiffers(mc[b], mc[40 + bn], limit) || MvDiffers(mc[40 + b], mc[bn], limit);
    }

    private int _lfA, _lfB;

    private static uint Tc(int indexA, uint bs)
    {
        var t = H264Tables.Tc0.Slice(indexA * 4, 4);
        return (byte)t[(int)(bs & 3)] | (uint)(byte)t[(int)(bs >> 8 & 3)] << 8 | (uint)(byte)t[(int)(bs >> 16 & 3)] << 16 | (uint)(byte)t[(int)(bs >> 24 & 3)] << 24;
    }

    /// <summary>filter_mb_edgev/h: bS values are packed in bytes; a first value of 4 selects the intra filter.</summary>
    private void EdgeLuma<P>(byte[] d, int o, int xs, int ys, uint bs, int qp) where P : struct, IPixel
    {
        int ia = qp + _lfA, alpha = H264Tables.Alpha[ia], beta = H264Tables.Beta[qp + _lfB];
        if (alpha == 0 || beta == 0) return;
        if (P.Size == 1)
        {
            if ((byte)bs < 4)
            {
                if (xs == 1) H264DeblockSimd.LumaH(d, o, ys, alpha, beta, Tc(ia, bs));
                else H264DeblockSimd.LumaV(d, o, xs, alpha, beta, Tc(ia, bs));
            }
            else if (xs == 1) H264DeblockSimd.LumaIntraH(d, o, ys, alpha, beta);
            else H264DeblockSimd.LumaIntraV(d, o, xs, alpha, beta);
            return;
        }
        if (P.Depth <= 12)
        {
            if ((byte)bs < 4)
            {
                if (xs == 2) H264DeblockHigh.LumaH(d, o, ys, alpha, beta, Tc(ia, bs), P.Depth);
                else H264DeblockHigh.LumaV(d, o, xs, alpha, beta, Tc(ia, bs), P.Depth);
            }
            else if (xs == 2) H264DeblockHigh.LumaIntraH(d, o, ys, alpha, beta, P.Depth);
            else H264DeblockHigh.LumaIntraV(d, o, xs, alpha, beta, P.Depth);
            return;
        }
        if ((byte)bs < 4) H264Deblock.Luma<P>(d, o, xs, ys, 4, alpha, beta, Tc(ia, bs));
        else H264Deblock.LumaIntra<P>(d, o, xs, ys, 16, alpha, beta);
    }

    /// <summary>The same edge of both chroma planes.</summary>
    private void EdgeChroma<P>(int cb, int cr, int xs, int ys, int n, uint bs, int qpCb, int qpCr) where P : struct, IPixel
    {
        if (P.Depth > 12)
        {
            EdgeChroma<P>(_cb, cb, xs, ys, n, bs, qpCb);
            EdgeChroma<P>(_cr, cr, xs, ys, n, bs, qpCr);
            return;
        }
        int ib = qpCb + _lfA, ir = qpCr + _lfA;
        uint ab = (uint)(H264Tables.Alpha[ib] | H264Tables.Beta[qpCb + _lfB] << 8 | H264Tables.Alpha[ir] << 16 | H264Tables.Beta[qpCr + _lfB] << 24);
        if (ab == 0) return;
        bool intra = (byte)bs >= 4;
        ulong tc = intra ? 0 : IncBytes(Tc(ib, bs)) | (ulong)IncBytes(Tc(ir, bs)) << 32;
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

    /// <summary>ff_h264_filter_mb next to a macroblock of the other kind (frame or field).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FilterMixedMb<P>(int mbType, int y, int cb, int cr, int ls, int uvls) where P : struct, IPixel
    {
        bool firstDone = false;
        if (_leftType0 != 0 && ((mbType ^ _leftType0) & Mb.Interlaced) != 0)
        {
            FilterMbaffLeft<P>(mbType, y, cb, cr, ls, uvls);
            firstDone = true;
        }
        FilterDir<P>(mbType, y, cb, cr, ls, uvls, firstDone, 0);
        FilterDir<P>(mbType, y, cb, cr, ls, uvls, false, 1);
    }

    /// <summary>Filters one edge in all planes.</summary>
    private void FilterEdge<P>(int dir, int edge, uint bs, int qp, int qpCb, int qpCr, int y, int cb, int cr, int ls, int uvls, bool lumaToo) where P : struct, IPixel
    {
        int s = P.Size;
        if (dir == 0)
        {
            EdgeLuma<P>(_y, y + 4 * edge * s, s, ls, bs, qp);
            if (_chromaIdc == 3)
            {
                EdgeLuma<P>(_cb, cb + 4 * edge * s, s, uvls, bs, qpCb);
                EdgeLuma<P>(_cr, cr + 4 * edge * s, s, uvls, bs, qpCr);
            }
            else if (_chromaIdc != 0 && (edge & 1) == 0)
            {
                int n = _chromaIdc == 2 ? 4 : 2;
                EdgeChroma<P>(cb + 2 * edge * s, cr + 2 * edge * s, s, uvls, n, bs, qpCb, qpCr);
            }
            return;
        }
        if (lumaToo) EdgeLuma<P>(_y, y + 4 * edge * ls, ls, s, bs, qp);
        if (_chromaIdc == 3)
        {
            EdgeLuma<P>(_cb, cb + 4 * edge * uvls, uvls, s, bs, qpCb);
            EdgeLuma<P>(_cr, cr + 4 * edge * uvls, uvls, s, bs, qpCr);
        }
        else if (_chromaIdc == 2 || (_chromaIdc == 1 && (edge & 1) == 0))
        {
            int step = (_chromaIdc == 2 ? 4 : 2) * edge * uvls;
            EdgeChroma<P>(cb + step, cr + step, uvls, s, 2, bs, qpCb, qpCr);
        }
    }

    /// <summary>The bS values of one edge; <paramref name="mode"/>: 0 compares motion per block, 1 once for the edge, 2 never.</summary>
    private uint EdgeStrength(int p, int step, int across, int mode, uint baseStrength, int limit)
    {
        byte[] nnz = _nnzCache;
        uint bs = 0;
        if (mode == 1 && CheckMv(p, p - across, limit)) baseStrength = 0x01010101;
        for (int i = 0; i < 4; i++, p += step)
        {
            if ((nnz[p] | nnz[p - across]) != 0) bs |= 2u << (8 * i);
            else if (mode == 0) bs |= (CheckMv(p, p - across, limit) ? 1u : 0u) << (8 * i);
            else bs |= baseStrength & (0xFFu << (8 * i));
        }
        return bs;
    }

    /// <summary>filter_mb_dir.</summary>
    private void FilterDir<P>(int mbType, int y, int cb, int cr, int ls, int uvls, bool firstDone, int dir) where P : struct, IPixel
    {
        ReadOnlySpan<byte> maskTab = [0, 3, 3, 3, 1, 1, 1, 1, 0, 3, 1, 1, 3, 3, 3, 3];
        int xy = MbXy, mbm = dir == 0 ? xy - 1 : _topMbXy, mbmType = dir == 0 ? _leftType0 : _topType;
        int maskEdge = maskTab[dir * 8 + ((mbType >> 3) & 7)];
        int edges = maskEdge == 3 && (_cbp & 15) == 0 && (mbType & Mb.Intra) == 0 ? 1 : 4;
        int par = Mb.T16x16 | (Mb.T8x16 >> dir), across = dir == 0 ? 1 : 8, step = dir == 0 ? 8 : 1;
        int limit = (mbType & Mb.Interlaced) != 0 ? 2 : 4;
        bool intra = (mbType & Mb.Intra) != 0, maskPar0 = (mbType & par) != 0;
        int qpY = _qscaleTab[xy];

        if (mbmType != 0 && !firstDone)
        {
            if (_frameMbaff && dir == 1 && (MbY & 1) == 0 && (mbmType & ~mbType & Mb.Interlaced) != 0)
                FilterTopFields<P>(mbType, y, cb, cr, ls, uvls);
            else
            {
                uint bs;
                if (((mbType | mbmType) & Mb.Intra) != 0)
                    bs = ((mbType | mbmType) & Mb.Interlaced) == 0 && !(PictureStructure != Pict.Frame)
                        || ((_frameMbaff || PictureStructure != Pict.Frame) && dir == 0) ? 0x04040404u : 0x03030303u;
                else if (dir != 0 && _frameMbaff && ((mbType ^ mbmType) & Mb.Interlaced) != 0) bs = EdgeStrength(S0, step, across, 2, 0x01010101, limit);
                else bs = EdgeStrength(S0, step, across, maskPar0 && (mbmType & par) != 0 ? 1 : 0, 0, limit);
                if (bs != 0)
                {
                    int qm = _qscaleTab[mbm];
                    FilterEdge<P>(dir, 0, bs, (qpY + qm + 1) >> 1, (ChromaQp0 + ChromaQp(_pps, 0, qm) + 1) >> 1, (ChromaQp1 + ChromaQp(_pps, 1, qm) + 1) >> 1,
                        y, cb, cr, ls, uvls, true);
                }
            }
        }
        bool dct8 = (mbType & Mb.Dct8x8) != 0;
        for (int edge = 1; edge < edges; edge++)
        {
            bool deblock = !(dct8 && (edge & 1) != 0);
            if (!deblock && (_chromaIdc != 2 || dir == 0)) continue;
            uint bs;
            if (intra) bs = 0x03030303;
            else
            {
                bs = EdgeStrength(S0 + edge * across, step, across, (edge & maskEdge) != 0 ? 2 : maskPar0 ? 1 : 0, 0, limit);
                if (bs == 0) continue;
            }
            FilterEdge<P>(dir, edge, bs, qpY, ChromaQp0, ChromaQp1, y, cb, cr, ls, uvls, deblock);
        }
    }

    /// <summary>The top edge of a frame macroblock below a field macroblock pair is filtered once per field.</summary>
    private void FilterTopFields<P>(int mbType, int y, int cb, int cr, int ls, int uvls) where P : struct, IPixel
    {
        int xy = MbXy, n = xy - 2 * _mbStride;
        for (int j = 0; j < 2; j++, n += _mbStride)
        {
            uint bs = 0;
            if (((mbType | _mbType[n]) & Mb.Intra) != 0) bs = 0x03030303;
            else
            {
                bool split = !_pps.Cabac && (_mbType[n] & Mb.Dct8x8) != 0;
                for (int i = 0; i < 4; i++)
                {
                    int other = split ? _cbpTab[n] & (i < 2 ? 0x4000 : 0x8000) : _nnzTab[n * 48 + 12 + i];
                    bs |= ((_nnzCache[S0 + i] | other) != 0 ? 2u : 1u) << (8 * i);
                }
            }
            int qn = _qscaleTab[n];
            FilterEdge<P>(1, 0, bs, (_qscaleTab[xy] + qn + 1) >> 1, (ChromaQp0 + ChromaQp(_pps, 0, qn) + 1) >> 1, (ChromaQp1 + ChromaQp(_pps, 1, qn) + 1) >> 1,
                y + j * ls, cb + j * uvls, cr + j * uvls, 2 * ls, 2 * uvls, true);
        }
    }

    private void EdgeLumaMbaff<P>(byte[] d, int o, int ys, uint bs, int qp) where P : struct, IPixel
    {
        int ia = qp + _lfA, alpha = H264Tables.Alpha[ia], beta = H264Tables.Beta[qp + _lfB];
        if (alpha == 0 || beta == 0) return;
        if ((byte)bs < 4) H264Deblock.Luma<P>(d, o, P.Size, ys, 2, alpha, beta, Tc(ia, bs));
        else H264Deblock.LumaIntra<P>(d, o, P.Size, ys, 8, alpha, beta);
    }

    /// <summary>The left edge between a frame and a field macroblock pair: eight bS values and two quantisers.</summary>
    private void FilterMbaffLeft<P>(int mbType, int y, int cb, int cr, int ls, int uvls) where P : struct, IPixel
    {
        ulong bs = 0;
        if ((mbType & Mb.Intra) != 0) bs = 0x0404040404040404;
        else
            for (int i = 0; i < 8; i++)
            {
                int j = MbField ? i >> 2 : i & 1, n = j == 0 ? _leftXy0 : _leftXy1, type = j == 0 ? _leftType0 : _leftType1;
                uint v = 4;
                if ((type & Mb.Intra) == 0)
                {
                    int off = MbField ? 3 + 4 * (i & 3) : 3 + 4 * ((MbY & 1) * 2 + (i >> 2));
                    int other = !_pps.Cabac && (type & Mb.Dct8x8) != 0
                        ? _cbpTab[n] & (((MbField ? (i & 2) != 0 : (MbY & 1) != 0) ? 8 : 2) << 12)
                        : _nnzTab[n * 48 + off];
                    v = (_nnzCache[12 + 8 * (i >> 1)] | other) != 0 ? 2u : 1u;
                }
                bs |= (ulong)v << (8 * i);
            }
        int q = _qscaleTab[MbXy], q0 = _qscaleTab[_leftXy0], q1 = _qscaleTab[_leftXy1];
        int c0 = ChromaQp(_pps, 0, q), c1 = ChromaQp(_pps, 1, q);
        int b0 = (c0 + ChromaQp(_pps, 0, q0) + 1) >> 1, b1 = (c0 + ChromaQp(_pps, 0, q1) + 1) >> 1;
        int r0 = (c1 + ChromaQp(_pps, 1, q0) + 1) >> 1, r1 = (c1 + ChromaQp(_pps, 1, q1) + 1) >> 1;
        q0 = (q + q0 + 1) >> 1;
        q1 = (q + q1 + 1) >> 1;
        uint sA, sB;
        int ch = _chromaIdc >= 2 ? 16 : 8, yB, cB;
        if (MbField)
        {
            (sA, sB) = ((uint)bs, (uint)(bs >> 32));
            yB = 8 * ls;
            cB = ch / 2 * uvls;
        }
        else
        {
            // even entries for the top field rows, odd ones for the bottom field rows
            sA = sB = 0;
            for (int i = 0; i < 4; i++)
            {
                sA |= (uint)(byte)(bs >> (16 * i)) << (8 * i);
                sB |= (uint)(byte)(bs >> (16 * i + 8)) << (8 * i);
            }
            yB = ls;
            cB = uvls;
            ls *= 2;
            uvls *= 2;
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
