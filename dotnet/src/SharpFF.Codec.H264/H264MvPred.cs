// Port of libavcodec/h264_mvpred.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.H264;

internal sealed partial class H264Slice
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Rd32(ReadOnlySpan<byte> a, int i) => BinaryPrimitives.ReadInt32LittleEndian(a.Slice(i, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Wr32(Span<byte> a, int i, int v) => BinaryPrimitives.WriteInt32LittleEndian(a.Slice(i, 4), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy4(ReadOnlySpan<byte> s, int si, Span<byte> d, int di) => Wr32(d, di, Rd32(s, si));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int PredIntraMode(int n)
    {
        int i = Scan8[n & 63];
        int min = Math.Min(_intraModeCache[i - 1], _intraModeCache[i - 8]);
        return min < 0 ? 2 : min;
    }

    private void WriteBackIntraPredMode()
    {
        var d = _intraModeTable.AsSpan(_mb2br[MbXy], 7);
        ReadOnlySpan<sbyte> c = _intraModeCache;
        c.Slice(4 + 8 * 4, 4).CopyTo(d);
        d[6] = c[7 + 8 * 1];
        d[5] = c[7 + 8 * 2];
        d[4] = c[7 + 8 * 3];
    }

    private void WriteBackNonZeroCount()
    {
        var d = _nnzTab.AsSpan(MbXy * 48, 48);
        ReadOnlySpan<byte> c = _nnzCache;
        Copy4(c, 4 + 8 * 1, d, 0);
        Copy4(c, 4 + 8 * 2, d, 4);
        Copy4(c, 4 + 8 * 3, d, 8);
        Copy4(c, 4 + 8 * 4, d, 12);
        Copy4(c, 4 + 8 * 6, d, 16);
        Copy4(c, 4 + 8 * 7, d, 20);
        Copy4(c, 4 + 8 * 11, d, 32);
        Copy4(c, 4 + 8 * 12, d, 36);
        if (_chromaIdc >= 2)
        {
            Copy4(c, 4 + 8 * 8, d, 24);
            Copy4(c, 4 + 8 * 9, d, 28);
            Copy4(c, 4 + 8 * 13, d, 40);
            Copy4(c, 4 + 8 * 14, d, 44);
        }
    }

    private void WriteBackMotionList<C>(int bXy, int mbType, int list) where C : struct, IMbConfig
    {
        int stride = _bStride;
        var dst = (list == 0 ? _mv0 : _mv1).AsSpan(bXy, 3 * stride + 4);
        var src = _mvCache.AsSpan(list * 40 + S0, 28);
        src.Slice(0, 4).CopyTo(dst);
        src.Slice(8, 4).CopyTo(dst[stride..]);
        src.Slice(16, 4).CopyTo(dst[(2 * stride)..]);
        src.Slice(24, 4).CopyTo(dst[(3 * stride)..]);
        if (C.Cabac)
        {
            var d = (list == 0 ? _mvd0 : _mvd1).AsSpan(_mb2br[MbXy], 8);
            if ((mbType & Mb.Skip) != 0) d.Clear();
            else
            {
                ReadOnlySpan<ushort> s = _mvdCache.AsSpan(list * 40 + S0, 28);
                s.Slice(24, 4).CopyTo(d);
                d[6] = s[3];
                d[5] = s[3 + 8];
                d[4] = s[3 + 16];
            }
        }
        var r = (list == 0 ? _ref0 : _ref1).AsSpan(4 * MbXy, 4);
        ReadOnlySpan<sbyte> rc = _refCache.AsSpan(list * 40, 40);
        r[0] = rc[S0];
        r[1] = rc[S0 + 2];
        r[2] = rc[S0 + 16];
        r[3] = rc[S0 + 18];
    }

    private void WriteBackMotion<C>(int mbType) where C : struct, IMbConfig
    {
        int bXy = 4 * MbX + 4 * MbY * _bStride;
        if (Mb.UsesList(mbType, 0)) WriteBackMotionList<C>(bXy, mbType, 0);
        else
        {
            var r = _ref0.AsSpan(4 * MbXy, 4);
            r[0] = r[1] = r[2] = r[3] = ListNotUsed;
        }
        if (Mb.UsesList(mbType, 1)) WriteBackMotionList<C>(bXy, mbType, 1);
        if (C.Cabac && SliceTypeNos == TypeB && (mbType & Mb.T8x8) != 0)
        {
            var d = _directTab.AsSpan(4 * MbXy, 4);
            d[1] = (byte)(_subMbType[1] >> 1);
            d[2] = (byte)(_subMbType[2] >> 1);
            d[3] = (byte)(_subMbType[3] >> 1);
        }
    }

    private bool GetDct8x8Allowed()
    {
        int all = _subMbType[0] | _subMbType[1] | _subMbType[2] | _subMbType[3];
        int mask = Mb.T16x8 | Mb.T8x16 | Mb.T8x8 | (_sps.Direct8x8Inference ? 0 : Mb.Direct2);
        return (all & mask) == 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool FetchDiagonalMbaff(int list, int i, out int mv, out int r)
    {
        mv = r = 0;
        int b = list * 40;
        if (i < S0 + 8 || (i & 7) != 4 || _refCache[b + S0 - 1] == PartNotAvailable) return false;
        bool leftField = (_leftType0 & Mb.Interlaced) != 0;
        if (MbField == leftField) return false;
        _mvCache[b + S0 - 2] = 0;
        int xy, y4;
        if (!MbField)
        {
            xy = _leftXy0 + _mbStride;
            y4 = (MbY & 1) * 2 + (i >> 5);
        }
        else
        {
            xy = i >= 36 ? _leftXy1 : _leftXy0;
            y4 = (i >> 2) & 3;
        }
        if (!Mb.UsesList(_mbType[xy + (y4 >> 2) * _mbStride], list))
        {
            r = ListNotUsed;
            return true;
        }
        int m = (list == 0 ? _mv0 : _mv1)[_mb2b[xy] + 3 + y4 * _bStride];
        int rr = (list == 0 ? _ref0 : _ref1)[4 * xy + 1 + (y4 & ~1)];
        if (!MbField)
        {
            mv = Pack(m, (m >> 16) * 2);
            r = rr >> 1;
        }
        else
        {
            mv = Pack(m, (m >> 16) / 2);
            r = rr * 2;
        }
        _mvCache[b + S0 - 2] = mv;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FetchDiagonal(int list, int i, int width, out int mv)
    {
        int p = list * 40 + i - 8;
        int r = _refCache[p + width];
        if (r != PartNotAvailable)
        {
            mv = _mvCache[p + width];
            return r;
        }
        if (_frameMbaff && FetchDiagonalMbaff(list, i, out mv, out int rm)) return rm;
        mv = _mvCache[p - 1];
        return _refCache[p - 1];
    }

    /// <summary>pred_motion; <paramref name="i"/> is the cache index scan8[n].</summary>
    private int PredMotion(int i, int width, int list, int r)
    {
        int p = list * 40 + i;
        int top = _refCache[p - 8], left = _refCache[p - 1];
        int A = _mvCache[p - 1], B = _mvCache[p - 8];
        int diag = FetchDiagonal(list, i, width, out int c);
        int match = (diag == r ? 1 : 0) + (top == r ? 1 : 0) + (left == r ? 1 : 0);
        if (match == 1) return left == r ? A : top == r ? B : c;
        if (match == 0 && top == PartNotAvailable && diag == PartNotAvailable && left != PartNotAvailable) return A;
        return MidPredMv(A, B, c);
    }

    private int Pred16x8Motion(int n, int list, int r)
    {
        int p = list * 40 + S0;
        if (n == 0)
        {
            if (_refCache[p - 8] == r) return _mvCache[p - 8];
        }
        else if (_refCache[p + 16 - 1] == r) return _mvCache[p + 16 - 1];
        return PredMotion(n == 0 ? S0 : S0 + 16, 4, list, r);
    }

    private int Pred8x16Motion(int n, int list, int r)
    {
        int p = list * 40 + S0;
        if (n == 0)
        {
            if (_refCache[p - 1] == r) return _mvCache[p - 1];
        }
        else if (FetchDiagonal(list, S0 + 2, 2, out int c) == r) return c;
        return PredMotion(n == 0 ? S0 : S0 + 2, 2, list, r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FixMvMbaff(int type, ref int r, ref int mv)
    {
        if (MbField)
        {
            if ((type & Mb.Interlaced) == 0)
            {
                r <<= 1;
                mv = Pack(mv, (mv >> 16) / 2);
            }
        }
        else if ((type & Mb.Interlaced) != 0)
        {
            r >>= 1;
            mv = Pack(mv, (mv >> 16) * 2);
        }
    }

    private void PredPskipMotion<C>() where C : struct, IMbConfig
    {
        Fill4x4(_refCache, S0, 0);
        Fill4x4(_mvCache, S0, PskipMv<C>());
    }

    private int PskipMv<C>() where C : struct, IMbConfig
    {
        sbyte[] rf = _ref0;
        int[] mv = _mv0;
        int left, top, diag, A = 0, B = 0, c = 0, bs = _bStride;
        if (Mb.UsesList(_leftType0, 0))
        {
            int lb = H264Tables.LeftBlockOptions[_leftBlock];
            left = rf[4 * _leftXy0 + 1 + (lb & ~1)];
            A = mv[_mb2b[_leftXy0] + 3 + bs * lb];
            if (C.Mbaff) FixMvMbaff(_leftType0, ref left, ref A);
            if ((left | A) == 0) return 0;
        }
        else if (_leftType0 != 0) left = ListNotUsed;
        else return 0;

        if (Mb.UsesList(_topType, 0))
        {
            top = rf[4 * _topMbXy + 2];
            B = mv[_mb2b[_topMbXy] + 3 * bs];
            if (C.Mbaff) FixMvMbaff(_topType, ref top, ref B);
            if ((top | B) == 0) return 0;
        }
        else if (_topType != 0) top = ListNotUsed;
        else return 0;

        if (Mb.UsesList(_toprightType, 0))
        {
            diag = rf[4 * _toprightMbXy + 2];
            c = mv[_mb2b[_toprightMbXy] + 3 * bs];
            if (C.Mbaff) FixMvMbaff(_toprightType, ref diag, ref c);
        }
        else if (_toprightType != 0) diag = ListNotUsed;
        else if (Mb.UsesList(_topleftType, 0))
        {
            diag = rf[4 * _topleftMbXy + 1 + (_topleftPartition & 2)];
            c = mv[_mb2b[_topleftMbXy] + 3 + bs + (_topleftPartition & (2 * bs))];
            if (C.Mbaff) FixMvMbaff(_topleftType, ref diag, ref c);
        }
        else diag = _topleftType != 0 ? ListNotUsed : PartNotAvailable;

        int match = (diag == 0 ? 1 : 0) + (top == 0 ? 1 : 0) + (left == 0 ? 1 : 0);
        if (match == 1) return left == 0 ? A : top == 0 ? B : c;
        return MidPredMv(A, B, c);
    }

    /// <summary>fill_decode_neighbors.</summary>
    private void FillDecodeNeighbors<C>(int mbType) where C : struct, IMbConfig
    {
        int xy = MbXy, stride = _mbStride;
        int[] types = _mbType;
        _topleftPartition = -1;
        int topXy = xy - (stride << (MbField ? 1 : 0));
        int tl = topXy - 1, tr = topXy + 1, l0 = xy - 1, l1 = xy - 1;
        _leftBlock = 0;
        if (C.Mbaff)
        {
            bool leftField = (types[xy - 1] & Mb.Interlaced) != 0, currField = (mbType & Mb.Interlaced) != 0;
            if ((MbY & 1) != 0)
            {
                if (leftField != currField)
                {
                    l0 = l1 = xy - stride - 1;
                    if (currField)
                    {
                        l1 += stride;
                        _leftBlock = 3 * 32;
                    }
                    else
                    {
                        tl += stride;
                        _topleftPartition = 0;
                        _leftBlock = 1 * 32;
                    }
                }
            }
            else
            {
                if (currField)
                {
                    tl += (types[topXy - 1] & Mb.Interlaced) == 0 ? stride : 0;
                    tr += (types[topXy + 1] & Mb.Interlaced) == 0 ? stride : 0;
                    topXy += (types[topXy] & Mb.Interlaced) == 0 ? stride : 0;
                }
                if (leftField != currField)
                {
                    if (currField)
                    {
                        l1 += stride;
                        _leftBlock = 3 * 32;
                    }
                    else _leftBlock = 2 * 32;
                }
            }
        }
        _topleftMbXy = tl;
        _topMbXy = topXy;
        _toprightMbXy = tr;
        _leftXy0 = l0;
        _leftXy1 = l1;
        int tlType = types[tl], tType = types[topXy], trType = types[tr], lt0 = types[l0], lt1 = types[l1];
        ushort[] st = _sliceTab;
        int num = SliceNum;
        if (st[tl] != num)
        {
            tlType = 0;
            if (st[topXy] != num) tType = 0;
            if (st[l0] != num) lt0 = lt1 = 0;
        }
        if (st[tr] != num) trType = 0;
        (_topleftType, _topType, _toprightType, _leftType0, _leftType1) = (tlType, tType, trType, lt0, lt1);
    }

    private void FillIntraAvailability(int mbType)
    {
        int mask = _constrainedIntra ? Mb.Intra : -1;
        int topleft = 0xFFFF, top = 0xFFFF, left = 0xFFFF, topright = 0xEEEA;
        int tt = _topType, lt0 = _leftType0, lt1 = _leftType1;
        if ((tt & mask) == 0)
        {
            topleft = 0xB3FF;
            top = 0x33FF;
            topright = 0x26EA;
        }
        if (((mbType ^ lt0) & Mb.Interlaced) != 0)
        {
            if ((mbType & Mb.Interlaced) != 0)
            {
                if ((lt0 & mask) == 0)
                {
                    topleft &= 0xDFFF;
                    left &= 0x5FFF;
                }
                if ((lt1 & mask) == 0)
                {
                    topleft &= 0xFF5F;
                    left &= 0xFF5F;
                }
            }
            else if (!((_mbType[_leftXy0 + _mbStride] & mask) != 0 && (lt0 & mask) != 0))
            {
                topleft &= 0xDF5F;
                left &= 0x5F5F;
            }
        }
        else if ((lt0 & mask) == 0)
        {
            topleft &= 0xDF5F;
            left &= 0x5F5F;
        }
        if ((_topleftType & mask) == 0) topleft &= 0x7FFF;
        if ((_toprightType & mask) == 0) topright &= 0xFBFF;
        (_topleftSamples, _topSamples, _leftSamples, _toprightSamples) = (topleft, top, left, topright);

        if ((mbType & Mb.Intra4x4) == 0) return;
        sbyte[] c = _intraModeCache;
        if ((tt & Mb.Intra4x4) != 0) _intraModeTable.AsSpan(_mb2br[_topMbXy], 4).CopyTo(c.AsSpan(4));
        else c[4] = c[5] = c[6] = c[7] = (sbyte)((tt & mask) == 0 ? -1 : 2);
        var lb = H264Tables.LeftBlockOptions.Slice(_leftBlock, 16);
        for (int i = 0; i < 2; i++)
        {
            int lt = i == 0 ? lt0 : lt1, p = 3 + 8 + 16 * i;
            if ((lt & Mb.Intra4x4) != 0)
            {
                int m = _mb2br[i == 0 ? _leftXy0 : _leftXy1];
                c[p] = _intraModeTable[m + 6 - lb[2 * i]];
                c[p + 8] = _intraModeTable[m + 6 - lb[1 + 2 * i]];
            }
            else c[p] = c[p + 8] = (sbyte)((lt & mask) == 0 ? -1 : 2);
        }
    }

    private void FillNnzCache<C>(int mbType) where C : struct, IMbConfig
    {
        int nnzMask = -1, excluded = 64;
        bool intra = (mbType & Mb.Intra) != 0;
        if (DataPartitioning && _constrainedIntra && intra)
        {
            nnzMask = Mb.Intra;
            if (_bugDpNnz) excluded = 0;
        }
        var c = _nnzCache.AsSpan(0, 15 * 8);
        int idc = _chromaIdc;
        if ((_topType & nnzMask) != 0)
        {
            ReadOnlySpan<byte> n = _nnzTab.AsSpan(_topMbXy * 48, 48);
            Copy4(n, 12, c, 4);
            Copy4(n, idc >= 2 ? 28 : 20, c, 4 + 8 * 5);
            Copy4(n, idc >= 2 ? 44 : 36, c, 4 + 8 * 10);
        }
        else
        {
            int e = (C.Cabac && !intra ? 0 : _topType != 0 ? excluded : 64) * 0x01010101;
            Wr32(c, 4, e);
            Wr32(c, 4 + 8 * 5, e);
            Wr32(c, 4 + 8 * 10, e);
        }
        if (!C.Mbaff && idc < 2)
        {
            // one macroblock to the left, whose rows meet those of this one
            if ((_leftType0 & nnzMask) != 0)
            {
                ReadOnlySpan<byte> n = _nnzTab.AsSpan(_leftXy0 * 48, 48);
                c[3 + 8] = n[3];
                c[3 + 8 * 2] = n[7];
                c[3 + 8 * 3] = n[11];
                c[3 + 8 * 4] = n[15];
                c[3 + 8 * 6] = n[17];
                c[3 + 8 * 7] = n[21];
                c[3 + 8 * 11] = n[33];
                c[3 + 8 * 12] = n[37];
            }
            else
                c[3 + 8] = c[3 + 8 * 2] = c[3 + 8 * 3] = c[3 + 8 * 4] = c[3 + 8 * 6] = c[3 + 8 * 7] = c[3 + 8 * 11] = c[3 + 8 * 12] =
                    (byte)(C.Cabac && !intra ? 0 : _leftType0 != 0 ? excluded : 64);
            if (C.Cabac)
            {
                _topCbp = _topType != 0 ? _cbpTab[_topMbXy] : intra ? 0x7CF : 0x00F;
                int left = _leftType0 != 0 ? _cbpTab[_leftXy0] : intra ? 0x7CF : 0x00F;
                _leftCbp = _leftType0 != 0 ? (left & 0x7F0) | (left & 2) | (left >> 2 & 2) << 2 : left;
            }
            return;
        }
        FillLeftNnz<C>(nnzMask, excluded, intra);
    }

    /// <summary>The left part of <see cref="FillNnzCache"/> for MBAFF and for 4:2:2 and 4:4:4 video.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FillLeftNnz<C>(int nnzMask, int excluded, bool intra) where C : struct, IMbConfig
    {
        var c = _nnzCache.AsSpan(0, 15 * 8);
        int idc = _chromaIdc;
        var lb = H264Tables.LeftBlockOptions.Slice(_leftBlock, 16);
        for (int i = 0; i < 2; i++)
        {
            int lt = i == 0 ? _leftType0 : _leftType1, p = 3 + 8 + 16 * i;
            if ((lt & nnzMask) != 0)
            {
                ReadOnlySpan<byte> n = _nnzTab.AsSpan((i == 0 ? _leftXy0 : _leftXy1) * 48, 48);
                int a = lb[8 + 2 * i], b = lb[9 + 2 * i];
                c[p] = n[a];
                c[p + 8] = n[b];
                if (idc == 3)
                {
                    c[p + 40] = n[a + 16];
                    c[p + 48] = n[b + 16];
                    c[p + 80] = n[a + 32];
                    c[p + 88] = n[b + 32];
                }
                else if (idc == 2)
                {
                    c[p + 40] = n[a - 2 + 16];
                    c[p + 48] = n[b - 2 + 16];
                    c[p + 80] = n[a - 2 + 32];
                    c[p + 88] = n[b - 2 + 32];
                }
                else
                {
                    c[3 + 8 * 6 + 8 * i] = n[lb[12 + 2 * i]];
                    c[3 + 8 * 11 + 8 * i] = n[lb[13 + 2 * i]];
                }
            }
            else
            {
                byte e = (byte)(C.Cabac && !intra ? 0 : lt != 0 ? excluded : 64);
                c[p] = c[p + 8] = c[p + 40] = c[p + 48] = c[p + 80] = c[p + 88] = e;
            }
        }
        if (C.Cabac)
        {
            _topCbp = _topType != 0 ? _cbpTab[_topMbXy] : intra ? 0x7CF : 0x00F;
            if (_leftType0 != 0)
            {
                int c0 = _cbpTab[_leftXy0], c1 = _cbpTab[_leftXy1];
                _leftCbp = (c0 & 0x7F0) | ((c0 >> (lb[0] & ~1)) & 2) | (((c1 >> (lb[2] & ~1)) & 2) << 2);
            }
            else _leftCbp = intra ? 0x7CF : 0x00F;
        }
    }

    private void FillMotionCache<C>(int mbType, int list) where C : struct, IMbConfig
    {
        int bs = _bStride;
        var rc = _refCache.AsSpan(list * 40, 40);
        var mc = _mvCache.AsSpan(list * 40, 40);
        sbyte[] rf = list == 0 ? _ref0 : _ref1;
        int[] mv = list == 0 ? _mv0 : _mv1;
        int use = Mb.L0 << (2 * list);
        int topType = _topType, lt0 = _leftType0;

        if ((topType & use) != 0)
        {
            mv.AsSpan(_mb2b[_topMbXy] + 3 * bs, 4).CopyTo(mc.Slice(S0 - 8, 4));
            rc[S0 - 8] = rc[S0 - 7] = rf[4 * _topMbXy + 2];
            rc[S0 - 6] = rc[S0 - 5] = rf[4 * _topMbXy + 3];
        }
        else
        {
            mc.Slice(S0 - 8, 4).Clear();
            rc[S0 - 8] = rc[S0 - 7] = rc[S0 - 6] = rc[S0 - 5] = topType != 0 ? ListNotUsed : PartNotAvailable;
        }

        if (!C.Mbaff)
        {
            // one macroblock to the left, whose rows meet those of this one
            bool all = (mbType & (Mb.T16x8 | Mb.T8x8)) != 0;
            if ((lt0 & use) != 0)
            {
                int lx = _leftXy0;
                var r = rf.AsSpan(4 * lx, 4);
                var m = mv.AsSpan(_mb2b[lx] + 3, 3 * bs + 1);
                mc[S0 - 1] = m[0];
                rc[S0 - 1] = r[1];
                if (all)
                {
                    mc[S0 + 7] = m[bs];
                    mc[S0 + 15] = m[2 * bs];
                    mc[S0 + 23] = m[3 * bs];
                    rc[S0 + 7] = r[1];
                    rc[S0 + 15] = rc[S0 + 23] = r[3];
                }
            }
            else
            {
                mc[S0 - 1] = 0;
                rc[S0 - 1] = lt0 != 0 ? ListNotUsed : PartNotAvailable;
                if (all)
                {
                    mc[S0 + 7] = mc[S0 + 15] = mc[S0 + 23] = 0;
                    rc[S0 + 7] = rc[S0 + 15] = rc[S0 + 23] = lt0 != 0 ? ListNotUsed : PartNotAvailable;
                }
            }
        }
        else FillLeftMotionMbaff(mbType, list, use);

        if ((_toprightType & use) != 0)
        {
            mc[S0 - 4] = mv[_mb2b[_toprightMbXy] + 3 * bs];
            rc[S0 - 4] = rf[4 * _toprightMbXy + 2];
        }
        else
        {
            mc[S0 - 4] = 0;
            rc[S0 - 4] = _toprightType != 0 ? ListNotUsed : PartNotAvailable;
        }
        if (rc[S0 - 6] < 0 || rc[S0 - 4] < 0)
        {
            if ((_topleftType & use) != 0)
            {
                mc[S0 - 9] = mv[_mb2b[_topleftMbXy] + 3 + bs + (_topleftPartition & (2 * bs))];
                rc[S0 - 9] = rf[4 * _topleftMbXy + 1 + (_topleftPartition & 2)];
            }
            else
            {
                mc[S0 - 9] = 0;
                rc[S0 - 9] = _topleftType != 0 ? ListNotUsed : PartNotAvailable;
            }
        }

        if ((mbType & (Mb.Skip | Mb.Direct2)) != 0)
        {
            if (!C.Mbaff) return;
        }
        else
        {
            rc[S0 + 2] = rc[S0 + 2 + 16] = PartNotAvailable;
            mc[S0 + 2] = mc[S0 + 2 + 16] = 0;
            if (C.Cabac) FillMvdCache<C>(list, use);
        }
        if (C.Mbaff) MapMvs(list);
    }

    /// <summary>The left part of <see cref="FillMotionCache"/> for MBAFF.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FillLeftMotionMbaff(int mbType, int list, int use)
    {
        int bs = _bStride, lt0 = _leftType0, lt1 = _leftType1;
        var rc = _refCache.AsSpan(list * 40, 40);
        var mc = _mvCache.AsSpan(list * 40, 40);
        sbyte[] rf = list == 0 ? _ref0 : _ref1;
        int[] mv = list == 0 ? _mv0 : _mv1;
        var lb = H264Tables.LeftBlockOptions.Slice(_leftBlock, 16);
        if ((mbType & (Mb.T16x8 | Mb.T8x8)) != 0)
        {
            for (int i = 0; i < 2; i++)
            {
                int p = S0 - 1 + i * 16, lt = i == 0 ? lt0 : lt1;
                if ((lt & use) != 0)
                {
                    int lx = i == 0 ? _leftXy0 : _leftXy1;
                    int b = _mb2b[lx] + 3, b8 = 4 * lx + 1, a0 = lb[2 * i], a1 = lb[2 * i + 1];
                    mc[p] = mv[b + bs * a0];
                    mc[p + 8] = mv[b + bs * a1];
                    rc[p] = rf[b8 + (a0 & ~1)];
                    rc[p + 8] = rf[b8 + (a1 & ~1)];
                }
                else
                {
                    mc[p] = mc[p + 8] = 0;
                    rc[p] = rc[p + 8] = lt != 0 ? ListNotUsed : PartNotAvailable;
                }
            }
        }
        else if ((lt0 & use) != 0)
        {
            mc[S0 - 1] = mv[_mb2b[_leftXy0] + 3 + bs * lb[0]];
            rc[S0 - 1] = rf[4 * _leftXy0 + 1 + (lb[0] & ~1)];
        }
        else
        {
            mc[S0 - 1] = 0;
            rc[S0 - 1] = lt0 != 0 ? ListNotUsed : PartNotAvailable;
        }
    }

    private void FillMvdCache<C>(int list, int use) where C : struct, IMbConfig
    {
        var dc = _mvdCache.AsSpan(list * 40, 40);
        ushort[] mvd = list == 0 ? _mvd0 : _mvd1;
        var lb = H264Tables.LeftBlockOptions.Slice(_leftBlock, 16);
        int lt0 = _leftType0, lt1 = C.Mbaff ? _leftType1 : lt0, topType = _topType;
        if ((topType & use) != 0) mvd.AsSpan(_mb2br[_topMbXy], 4).CopyTo(dc.Slice(S0 - 8, 4));
        else dc.Slice(S0 - 8, 4).Clear();
        if (!C.Mbaff)
        {
            if ((lt0 & use) != 0)
            {
                var m = mvd.AsSpan(_mb2br[_leftXy0] + 3, 4);
                dc[S0 - 1] = m[3];
                dc[S0 + 7] = m[2];
                dc[S0 + 15] = m[1];
                dc[S0 + 23] = m[0];
            }
            else dc[S0 - 1] = dc[S0 + 7] = dc[S0 + 15] = dc[S0 + 23] = 0;
        }
        else
        {
            if ((lt0 & use) != 0)
            {
                int b = _mb2br[_leftXy0] + 6;
                dc[S0 - 1] = mvd[b - lb[0]];
                dc[S0 + 7] = mvd[b - lb[1]];
            }
            else dc[S0 - 1] = dc[S0 + 7] = 0;
            if ((lt1 & use) != 0)
            {
                int b = _mb2br[_leftXy1] + 6;
                dc[S0 + 15] = mvd[b - lb[2]];
                dc[S0 + 23] = mvd[b - lb[3]];
            }
            else dc[S0 + 15] = dc[S0 + 23] = 0;
        }
        dc[S0 + 2] = dc[S0 + 18] = 0;
        if (SliceTypeNos != TypeB) return;

        const byte Direct = Mb.Direct2 >> 1, Whole = Mb.T16x16 >> 1;
        Span<byte> c = _directCache;
        Wr32(c, S0, Whole * 0x01010101);
        Wr32(c, S0 + 8, Whole * 0x01010101);
        Wr32(c, S0 + 16, Whole * 0x01010101);
        Wr32(c, S0 + 24, Whole * 0x01010101);
        if ((topType & Mb.Direct2) != 0) Wr32(c, S0 - 8, unchecked((int)(Direct * 0x01010101u)));
        else if ((topType & Mb.T8x8) != 0)
        {
            c[S0 - 8] = _directTab[4 * _topMbXy + 2];
            c[S0 - 6] = _directTab[4 * _topMbXy + 3];
        }
        else Wr32(c, S0 - 8, Whole * 0x01010101);
        c[S0 - 1] = (lt0 & Mb.Direct2) != 0 ? Direct : (lt0 & Mb.T8x8) != 0 ? _directTab[4 * _leftXy0 + 1 + (lb[0] & ~1)] : Whole;
        c[S0 + 15] = (lt1 & Mb.Direct2) != 0 ? Direct : (lt1 & Mb.T8x8) != 0 ? _directTab[4 * _leftXy1 + 1 + (lb[2] & ~1)] : Whole;
    }

    private void MapMvs(int list)
    {
        MapF2F(list, S0 - 9, _topleftType);
        for (int i = 0; i < 4; i++) MapF2F(list, S0 - 8 + i, _topType);
        MapF2F(list, S0 - 4, _toprightType);
        MapF2F(list, S0 - 1, _leftType0);
        MapF2F(list, S0 + 7, _leftType0);
        MapF2F(list, S0 + 15, _leftType1);
        MapF2F(list, S0 + 23, _leftType1);
    }

    private void MapF2F(int list, int idx, int type)
    {
        idx += list * 40;
        if (_refCache[idx] < 0) return;
        int mv = _mvCache[idx], mvd = _mvdCache[idx];
        if (MbField)
        {
            if ((type & Mb.Interlaced) != 0) return;
            _refCache[idx] *= 2;
            _mvCache[idx] = Pack(mv, (mv >> 16) / 2);
            _mvdCache[idx] = (ushort)((mvd & 0xFF) | (mvd >> 9 << 8));
        }
        else
        {
            if ((type & Mb.Interlaced) == 0) return;
            _refCache[idx] >>= 1;
            _mvCache[idx] = Pack(mv, (mv >> 16) * 2);
            _mvdCache[idx] = (ushort)((mvd & 0xFF) | ((mvd >> 8 << 9) & 0xFF00));
        }
    }

    /// <summary>fill_decode_caches.</summary>
    private void FillDecodeCaches<C>(int mbType) where C : struct, IMbConfig
    {
        if ((mbType & Mb.Skip) == 0)
        {
            if ((mbType & Mb.Intra) != 0) FillIntraAvailability(mbType);
            FillNnzCache<C>(mbType);
        }
        if (Mb.IsInter(mbType) || ((mbType & Mb.Direct2) != 0 && DirectSpatialMvPred))
            for (int list = 0; list < ListCount; list++)
                if (Mb.UsesList(mbType, list)) FillMotionCache<C>(mbType, list);
        _neighborTransformSize = ((_topType & Mb.Dct8x8) != 0 ? 1 : 0) + ((_leftType0 & Mb.Dct8x8) != 0 ? 1 : 0);
    }

    /// <summary>decode_mb_skip.</summary>
    private void DecodeMbSkip<C>() where C : struct, IMbConfig
    {
        int mbType = MbField ? Mb.Interlaced : 0;
        _nnzTab.AsSpan(MbXy * 48, 48).Clear();
        if (SliceTypeNos == TypeB)
        {
            mbType |= Mb.L0L1 | Mb.Direct2 | Mb.Skip;
            if (DirectSpatialMvPred)
            {
                FillDecodeNeighbors<C>(mbType);
                FillDecodeCaches<C>(mbType);
            }
            PredDirectMotion(ref mbType);
            mbType |= Mb.Skip;
        }
        else
        {
            mbType |= Mb.T16x16 | Mb.P0L0 | Mb.P1L0 | Mb.Skip;
            FillDecodeNeighbors<C>(mbType);
            PredPskipMotion<C>();
        }
        WriteBackMotion<C>(mbType);
        _mbType[MbXy] = mbType;
        _qscaleTab[MbXy] = (byte)Qscale;
        _sliceTab[MbXy] = (ushort)SliceNum;
        _prevMbSkipped = true;
    }
}
