// Port of libavcodec/h264_loopfilter.c and the filter caches of h264_slice.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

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
        if (_lfA != 52 + AlphaC0Offset - bd || _lfB != 52 + BetaOffset - bd) FindLimits(52 + AlphaC0Offset - bd, 52 + BetaOffset - bd);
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

    /// <summary>For each quantiser alpha and beta in bytes, and the limits tc0 for the strengths 0 to 3, a byte each; one more for chroma.</summary>
    private readonly uint[] _limits = new uint[128], _tcRows = new uint[128], _tcRowsChroma = new uint[128];

    /// <summary>Fills the tables above when the offsets <see cref="_lfA"/> and <see cref="_lfB"/> have changed.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FindLimits(int offsetA, int offsetB)
    {
        (_lfA, _lfB) = (offsetA, offsetB);
        for (int qp = 0; qp <= MaxQp; qp++)
        {
            _limits[qp] = H264Tables.Alpha[qp + offsetA] | (uint)H264Tables.Beta[qp + offsetB] << 8;
            _tcRows[qp] = Tc(qp + offsetA, 0x03020100);
            _tcRowsChroma[qp] = IncBytes(_tcRows[qp]);
        }
    }

    /// <summary>The largest quantiser, that of 14 bit video.</summary>
    private const int MaxQp = 51 + 6 * 6;

    /// <summary>The limits of the four strengths in <paramref name="bs"/> from a row of <see cref="_tcRows"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ChooseTc(uint row, uint bs)
    {
        if (Ssse3.IsSupported) return Ssse3.Shuffle(Vector128.CreateScalar(row).AsByte(), Vector128.CreateScalar(bs).AsByte()).AsUInt32().ToScalar();
        return row >> (int)(8 * (bs & 3)) & 0xFF | (row >> (int)(8 * (bs >> 8 & 3)) & 0xFF) << 8 | (row >> (int)(8 * (bs >> 16 & 3)) & 0xFF) << 16 | row >> (int)(8 * (bs >> 24 & 3)) << 24;
    }

    /// <summary>filter_mb_edgev/h: bS values are packed in bytes; a first value of 4 selects the intra filter.</summary>
    private void EdgeLuma<P>(byte[] d, int o, int xs, int ys, uint bs, int qp) where P : struct, IPixel
    {
        int limits = (int)_limits[qp & 127], alpha = limits & 0xFF, beta = limits >> 8;
        if (alpha == 0 || beta == 0) return;
        uint tc = _tcRows[qp & 127];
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

    /// <summary>The same edge of both chroma planes.</summary>
    private void EdgeChroma<P>(int cb, int cr, int xs, int ys, int n, uint bs, int qpCb, int qpCr) where P : struct, IPixel
    {
        if (P.Depth > 12)
        {
            EdgeChroma<P>(_cb, cb, xs, ys, n, bs, qpCb);
            EdgeChroma<P>(_cr, cr, xs, ys, n, bs, qpCr);
            return;
        }
        uint ab = LimitPair(qpCb, qpCr);
        if (ab == 0) return;
        bool intra = (byte)bs >= 4;
        ulong tc = intra ? 0 : ChooseTc(_tcRowsChroma[qpCb & 127], bs) | (ulong)ChooseTc(_tcRowsChroma[qpCr & 127], bs) << 32;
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
    private uint LimitPair(int qa, int qb) => _limits[qa & 127] | _limits[qb & 127] << 16;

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
        if (P.Size == 2 && P.Depth <= 12 && MbaffLeftInRange<P>())
        {
            HighMbaffLeft<P>(sA, sB, q0, q1, b0, b1, r0, r1);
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

    /// <summary>
    /// Whether the samples next to the left edge fit the sample depth. Damaged macroblocks may have others, which the vector code would clip even if
    /// it does not filter them.
    /// </summary>
    private bool MbaffLeftInRange<P>() where P : struct, IPixel
    {
        var bits = H264DeblockHigh.AllBits(_y, _lfY, _lfLs, 16);
        if (_chromaIdc != 0)
        {
            int rows = _chromaIdc == 1 ? 8 : 16;
            bits |= H264DeblockHigh.AllBits(_cb, _lfCb, _lfUvls, rows) | H264DeblockHigh.AllBits(_cr, _lfCr, _lfUvls, rows);
        }
        return (bits >>> P.Depth) == Vector128<ushort>.Zero;
    }

    /// <summary>The same for 9 to 12 bit samples: the strengths and the quantisers of each plane next to both macroblocks.</summary>
    private void HighMbaffLeft<P>(uint sA, uint sB, int q0, int q1, int b0, int b1, int r0, int r1) where P : struct, IPixel
    {
        bool intraA = (byte)sA >= 4, intraB = (byte)sB >= 4;
        for (int pass = 0; pass < 2; pass++)
        {
            // first the parts next to intra macroblocks, then the others; an alpha of zero switches the filter off
            bool intra = pass == 0;
            uint use = (intraA == intra ? 0xFFFFU : 0) | (intraB == intra ? 0xFFFF0000 : 0);
            if (use == 0) continue;
            HighMbaffLuma<P>(_y, _lfY, _lfLs, LimitPair(q0, q1) & use, TcPair(q0, q1, sA, sB), intra);
            if (_chromaIdc == 0) continue;
            uint limitsCb = LimitPair(b0, b1) & use, limitsCr = LimitPair(r0, r1) & use;
            ulong tcCb = TcPair(b0, b1, sA, sB), tcCr = TcPair(r0, r1, sA, sB);
            if (_chromaIdc == 3)
            {
                HighMbaffLuma<P>(_cb, _lfCb, _lfUvls, limitsCb, tcCb, intra);
                HighMbaffLuma<P>(_cr, _lfCr, _lfUvls, limitsCr, tcCr, intra);
                continue;
            }
            tcCb = IncBytes((uint)tcCb) | (ulong)IncBytes((uint)(tcCb >> 32)) << 32;
            tcCr = IncBytes((uint)tcCr) | (ulong)IncBytes((uint)(tcCr >> 32)) << 32;
            if (_chromaIdc == 1)
            {
                H264DeblockHigh.ChromaH(_cb, _lfCb, _cr, _lfCr, _lfUvls, H264DeblockHigh.Rows8(limitsCb, tcCb, limitsCr, tcCr, MbField), intra, P.Depth);
                continue;
            }
            H264DeblockHigh.ChromaH(_cb, _lfCb, _cb, _lfCb + 8 * _lfUvls, _lfUvls, H264DeblockHigh.Rows16(limitsCb, tcCb, MbField), intra, P.Depth);
            H264DeblockHigh.ChromaH(_cr, _lfCr, _cr, _lfCr + 8 * _lfUvls, _lfUvls, H264DeblockHigh.Rows16(limitsCr, tcCr, MbField), intra, P.Depth);
        }
    }

    private ulong TcPair(int qa, int qb, uint sA, uint sB) => Tc(qa + _lfA, sA) | (ulong)Tc(qb + _lfA, sB) << 32;

    private void HighMbaffLuma<P>(byte[] d, int o, int s, uint ab, ulong tc, bool intra) where P : struct, IPixel
    {
        var limits = H264DeblockHigh.Rows16(ab, tc, MbField);
        if (intra) H264DeblockHigh.LumaIntraH(d, o, s, limits, P.Depth);
        else H264DeblockHigh.LumaH(d, o, s, limits, P.Depth);
    }
}
