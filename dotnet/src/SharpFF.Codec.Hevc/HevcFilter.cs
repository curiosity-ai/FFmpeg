// Port of libavcodec/hevc/filter.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

internal sealed partial class HevcSlice
{
    // ------------------------------------------------------------------ boundary strengths

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Far(uint a, uint b) =>
        (uint)((short)a - (short)b + 3) > 6 || (uint)(((int)a >> 16) - ((int)b >> 16) + 3) > 6;

    /// <summary>boundary_strength for two inter predicted blocks.</summary>
    private static byte Strength(RefPicLists rplC, ulong mvC, int infoC, ulong mvN, int infoN, RefPicLists rplN)
    {
        uint c0 = (uint)mvC, c1 = (uint)(mvC >> 32), n0 = (uint)mvN, n1 = (uint)(mvN >> 32);
        int predC = infoC & 3, predN = infoN & 3;
        if (predC != 3 && predN != 3)
        {
            bool l0C = (predC & 1) != 0, l0N = (predN & 1) != 0;
            int refC = rplC.Poc[l0C ? infoC >> 4 & 15 : 16 + (infoC >> 8 & 15)], refN = rplN.Poc[l0N ? infoN >> 4 & 15 : 16 + (infoN >> 8 & 15)];
            return refC != refN || Far(l0C ? c0 : c1, l0N ? n0 : n1) ? (byte)1 : (byte)0;
        }
        if (predC != predN) return 1;
        int rc0 = rplC.Poc[infoC >> 4 & 15], rc1 = rplC.Poc[16 + (infoC >> 8 & 15)];
        int rn0 = rplN.Poc[infoN >> 4 & 15], rn1 = rplN.Poc[16 + (infoN >> 8 & 15)];
        bool far;
        if (rc0 == rn0 && rc0 == rc1 && rn0 == rn1) far = (Far(n0, c0) || Far(n1, c1)) && (Far(n1, c0) || Far(n0, c1));
        else if (rn0 == rc0 && rn1 == rc1) far = Far(n0, c0) || Far(n1, c1);
        else if (rn1 == rc0 && rn0 == rc1) far = Far(n1, c0) || Far(n0, c1);
        else far = true;
        return far ? (byte)1 : (byte)0;
    }

    /// <summary>The tiles left of and above this one may not have been decoded yet.</summary>
    public bool ParallelTiles;

    private bool Filterable(int pos, int ctbMask, int sliceFlag, int tileFlag)
    {
        if (pos <= 0 || (pos & 7) != 0) return false;
        if (ParallelTiles && (pos & ctbMask) == 0 && (_boundaryFlags & tileFlag) != 0) return false;
        return (pos & ctbMask) != 0 ||
            !((!Sh.LoopFilterAcrossSlices && (_boundaryFlags & sliceFlag) != 0) || (!Pps.LoopFilterAcrossTiles && (_boundaryFlags & tileFlag) != 0));
    }

    /// <summary>
    /// Strengths along one transform edge: entries of block i are at pu + (i * 4 >> puShift) * puStep, those of the other side
    /// one PU (TU) before.
    /// </summary>
    private void EdgeStrengths(byte[] bs, int bsPos, int bsStep, int count, int x0, int y0, bool vertical, RefPicLists? rplN)
    {
        var sps = Sps;
        int log2Pu = sps.Log2MinPuSize, log2Tu = sps.Log2MinTbSize;
        int xn = vertical ? x0 - 1 : x0, yn = vertical ? y0 : y0 - 1;
        ulong[] mv = _mv;
        ushort[] info = _mvInfo;
        byte[] cbf = Pic.CbfLuma;
        var rpl = Rpl;
        for (int i = 0; i < count; i++, bsPos += bsStep)
        {
            int dx = vertical ? 0 : i * 4, dy = vertical ? i * 4 : 0;
            int pc = ((y0 + dy) >> log2Pu) * sps.MinPuWidth + ((x0 + dx) >> log2Pu), pn = ((yn + dy) >> log2Pu) * sps.MinPuWidth + ((xn + dx) >> log2Pu);
            int ic = info[pc], iN = info[pn];
            byte v;
            if ((ic & 3) == 0 || (iN & 3) == 0) v = 2;
            else if ((cbf[((y0 + dy) >> log2Tu) * sps.MinTbWidth + ((x0 + dx) >> log2Tu)] |
                      cbf[((yn + dy) >> log2Tu) * sps.MinTbWidth + ((xn + dx) >> log2Tu)]) != 0) v = 1;
            else if (rplN == rpl && ic == iN && mv[pc] == mv[pn]) v = 0;
            else v = Strength(rpl!, mv[pc], ic, mv[pn], iN, rplN!);
            bs[bsPos] = v;
        }
    }

    /// <summary>ff_hevc_deblocking_boundary_strengths.</summary>
    private void BoundaryStrengths(int x0, int y0, int log2)
    {
        var (sps, pic) = (Sps, Pic);
        int ctbMask = (1 << sps.Log2CtbSize) - 1, bsw = pic.BsWidth, count = 1 << (log2 - 2), pos = (y0 >> 2) * bsw + (x0 >> 2);
        if (Filterable(y0, ctbMask, UpperSlice, UpperTile))
            EdgeStrengths(pic.HorizontalBs, pos, 1, count, x0, y0, false, (_boundaryFlags & UpperSlice) != 0 ? Cur.GetRefList(x0, y0 - 1) : Rpl);
        if (Filterable(x0, ctbMask, LeftSlice, LeftTile))
            EdgeStrengths(pic.VerticalBs, pos, bsw, count, x0, y0, true, (_boundaryFlags & LeftSlice) != 0 ? Cur.GetRefList(x0 - 1, y0) : Rpl);

        // prediction unit edges inside the transform block
        int log2Pu = sps.Log2MinPuSize, stride = sps.MinPuWidth;
        ulong[] mv = _mv;
        ushort[] info = _mvInfo;
        if (log2 <= log2Pu || log2 < 4 || (info[(y0 >> log2Pu) * stride + (x0 >> log2Pu)] & 3) == 0) return;
        byte[] hbs = pic.HorizontalBs, vbs = pic.VerticalBs;
        if (_partMode == Part.P2Nx2N)
        {
            // one motion vector for the whole block; the entries at odd multiples of four samples are never set
            for (int j = 2; j < count; j += 2) hbs.AsSpan(pos + j * bsw, count).Clear();
            for (int j = 0; j < count; j++) vbs.AsSpan(pos + j * bsw + 2, count - 2).Clear();
            return;
        }
        var rpl = Rpl!;
        for (int j = 2; j < count; j += 2)
        {
            int row = ((y0 + j * 4) >> log2Pu) * stride, prev = ((y0 + j * 4 - 1) >> log2Pu) * stride;
            for (int i = 0; i < count; i++)
            {
                int x = (x0 + i * 4) >> log2Pu, a = row + x, b = prev + x;
                hbs[pos + j * bsw + i] = info[a] == info[b] && mv[a] == mv[b] ? (byte)0 : Strength(rpl, mv[a], info[a], mv[b], info[b], rpl);
            }
        }
        for (int j = 0; j < count; j++)
        {
            int row = ((y0 + j * 4) >> log2Pu) * stride;
            for (int i = 2; i < count; i += 2)
            {
                int a = row + ((x0 + i * 4) >> log2Pu), b = row + ((x0 + i * 4 - 1) >> log2Pu);
                vbs[pos + j * bsw + i] = info[a] == info[b] && mv[a] == mv[b] ? (byte)0 : Strength(rpl, mv[a], info[a], mv[b], info[b], rpl);
            }
        }
    }

    /// <summary>
    /// Tiles decoded in parallel cannot look at the blocks of the tiles left and above. This adds the strengths of the edges between
    /// tiles, which depend only on the position, not on the transform block sizes.
    /// </summary>
    public void TileEdgeStrengths()
    {
        var (pps, sps) = (Pps, Sps);
        if (Sh.DisableDeblocking || !pps.LoopFilterAcrossTiles) return;
        int size = 1 << sps.Log2CtbSize, w = sps.CtbWidth, bsw = Pic.BsWidth;
        for (int rs = 0; rs < sps.CtbCount; rs++)
        {
            int xc = rs % w, yc = rs / w, x = xc << sps.Log2CtbSize, y = yc << sps.Log2CtbSize, tile = pps.TileId[pps.CtbAddrRsToTs[rs]];
            int pos = (y >> 2) * bsw + (x >> 2);
            if (yc > 0 && pps.TileId[pps.CtbAddrRsToTs[rs - w]] != tile)
                EdgeStrengths(Pic.HorizontalBs, pos, 1, Math.Min(size, sps.Width - x) >> 2, x, y, false, Rpl);
            if (xc > 0 && pps.TileId[pps.CtbAddrRsToTs[rs - 1]] != tile)
                EdgeStrengths(Pic.VerticalBs, pos, bsw, Math.Min(size, sps.Height - y) >> 2, x, y, true, Rpl);
        }
    }

    // ------------------------------------------------------------------ deblocking

    private int QpAt(int x, int y) => Pic.QpY[(y >> Sps.Log2MinCbSize) * Sps.MinCbWidth + (x >> Sps.Log2MinCbSize)];

    private int PcmAt(int x, int y)
    {
        if (x < 0 || y < 0) return 1;
        int xp = x >> Sps.Log2MinPuSize, yp = y >> Sps.Log2MinPuSize;
        return xp >= Sps.MinPuWidth || yp >= Sps.MinPuHeight || Pic.IsPcm[yp * Sps.MinPuWidth + xp] != 0 ? 1 : 0;
    }

    private static int Tc(int qp, int bs, int offset) =>
        bs == 0 ? 0 : HevcTables.Tc[Math.Clamp(qp + 2 * (bs - 1) + (offset & -2), 0, 53)];

    /// <summary>chroma_tc.</summary>
    private int ChromaTc(int qpY, int c, int offset)
    {
        int qpi = Math.Clamp(qpY + (c == 1 ? Pps.CbQpOffset : Pps.CrQpOffset), 0, 57);
        int qp = Sps.ChromaFormatIdc != 1 ? Math.Min(qpi, 51) : qpi < 30 ? qpi : qpi > 43 ? qpi - 6 : QpC[qpi - 30];
        return HevcTables.Tc[Math.Clamp(qp + 2 + offset, 0, 53)];
    }

    /// <summary>deblocking_filter_CTB.</summary>
    private void DeblockCtb(int x0, int y0)
    {
        var (sps, pps, pic, cur) = (Sps, Pps, Pic, Cur);
        int size = 1 << sps.Log2CtbSize, ctb = (y0 >> sps.Log2CtbSize) * sps.CtbWidth + (x0 >> sps.Log2CtbSize), bsw = pic.BsWidth;
        int curTc = pic.TcOffset[ctb], curBeta = pic.BetaOffset[ctb], leftTc = 0, leftBeta = 0;
        if (x0 != 0) (leftTc, leftBeta) = (pic.TcOffset[ctb - 1], pic.BetaOffset[ctb - 1]);
        bool pcm = (sps.PcmEnabled && sps.PcmLoopFilterDisabled) || pps.TransquantBypassEnable;
        int xEnd = Math.Min(x0 + size, sps.Width), yEnd = Math.Min(y0 + size, sps.Height), xEnd2 = xEnd != sps.Width ? xEnd - 8 : xEnd;
        byte[] vbs = pic.VerticalBs, hbs = pic.HorizontalBs, buf = cur.Buf[0];
        int stride = cur.Stride[0], ps = 1 << sps.PixelShift, noP = 0, noQ = 0;
        var beta = HevcTables.Beta;
        for (int y = y0; y < yEnd; y += 8)
        {
            int row = (y >> 2) * bsw, line = cur.Off[0] + y * stride;
            for (int x = x0 != 0 ? x0 : 8; x < xEnd; x += 8)
            {
                int bs0 = vbs[row + (x >> 2)], bs1 = vbs[row + bsw + (x >> 2)];
                if ((bs0 | bs1) == 0) continue;
                int qp = (QpAt(x - 1, y) + QpAt(x, y) + 1) >> 1;
                if (pcm)
                {
                    noP = PcmAt(x - 1, y) | PcmAt(x - 1, y + 4) << 1;
                    noQ = PcmAt(x, y) | PcmAt(x, y + 4) << 1;
                }
                Dsp.LumaVertical(buf, line + (x << sps.PixelShift), stride, beta[Math.Clamp(qp + curBeta, 0, 51)],
                    Tc(qp, bs0, curTc), Tc(qp, bs1, curTc), noP, noQ);
            }
            if (y == 0) continue;
            for (int x = x0 != 0 ? x0 - 8 : 0; x < xEnd2; x += 8)
            {
                int bs0 = hbs[row + (x >> 2)], bs1 = hbs[row + (x >> 2) + 1];
                if ((bs0 | bs1) == 0) continue;
                int qp = (QpAt(x, y - 1) + QpAt(x, y) + 1) >> 1, tc = x >= x0 ? curTc : leftTc;
                if (pcm)
                {
                    noP = PcmAt(x, y - 1) | PcmAt(x + 4, y - 1) << 1;
                    noQ = PcmAt(x, y) | PcmAt(x + 4, y) << 1;
                }
                Dsp.LumaHorizontal(buf, line + (x << sps.PixelShift), stride, beta[Math.Clamp(qp + (x >= x0 ? curBeta : leftBeta), 0, 51)],
                    Tc(qp, bs0, tc), Tc(qp, bs1, tc), noP, noQ);
            }
        }
        if (sps.ChromaFormatIdc == 0) return;
        int h = 1 << sps.HShift, v = 1 << sps.VShift;
        xEnd2 = xEnd != sps.Width ? xEnd - 8 * h : xEnd;
        for (int y = y0; y < yEnd; y += 8 * v)
        {
            int row = (y >> 2) * bsw;
            for (int x = x0 != 0 ? x0 : 8 * h; x < xEnd; x += 8 * h)
            {
                int bs0 = vbs[row + (x >> 2)], bs1 = vbs[row + v * bsw + (x >> 2)];
                if (((bs0 | bs1) & 2) == 0) continue;
                int qp0 = bs0 == 2 ? (QpAt(x - 1, y) + QpAt(x, y) + 1) >> 1 : 0;
                int qp1 = bs1 == 2 ? (QpAt(x - 1, y + 4 * v) + QpAt(x, y + 4 * v) + 1) >> 1 : 0;
                if (pcm)
                {
                    noP = PcmAt(x - 1, y) | PcmAt(x - 1, y + 4 * v) << 1;
                    noQ = PcmAt(x, y) | PcmAt(x, y + 4 * v) << 1;
                }
                for (int c = 1; c < 3; c++)
                    Dsp.ChromaVertical(cur.Buf[c], cur.Off[c] + (y >> sps.VShift) * cur.Stride[c] + (x >> sps.HShift) * ps, cur.Stride[c],
                        bs0 == 2 ? ChromaTc(qp0, c, curTc) : 0, bs1 == 2 ? ChromaTc(qp1, c, curTc) : 0, noP, noQ);
            }
            if (y == 0) continue;
            for (int x = x0 != 0 ? x0 - 8 * h : 0; x < xEnd2; x += 8 * h)
            {
                int bs0 = hbs[row + (x >> 2)], bs1 = hbs[row + (x >> 2) + h];
                if (((bs0 | bs1) & 2) == 0) continue;
                int off = x >= x0 ? curTc : leftTc;
                int qp0 = bs0 == 2 ? (QpAt(x, y - 1) + QpAt(x, y) + 1) >> 1 : 0;
                int qp1 = bs1 == 2 ? (QpAt(x + 4 * h, y - 1) + QpAt(x + 4 * h, y) + 1) >> 1 : 0;
                if (pcm)
                {
                    noP = PcmAt(x, y - 1) | PcmAt(x + 4 * h, y - 1) << 1;
                    noQ = PcmAt(x, y) | PcmAt(x + 4 * h, y) << 1;
                }
                for (int c = 1; c < 3; c++)
                    Dsp.ChromaHorizontal(cur.Buf[c], cur.Off[c] + (y >> sps.VShift) * cur.Stride[c] + (x >> sps.HShift) * ps, cur.Stride[c],
                        bs0 == 2 ? ChromaTc(qp0, c, off) : 0, bs1 == 2 ? ChromaTc(qp1, c, off) : 0, noP, noQ);
            }
        }
    }

    // ------------------------------------------------------------------ sample adaptive offset

    private const int SaoStride = 192;
    private readonly byte[] _saoTmp = new byte[(64 + 3) * SaoStride];

    private static void CopyColumn(byte[] dst, int d, int dStride, byte[] src, int s, int sStride, int h, int ps)
    {
        if (ps == 1)
            for (int y = 0; y < h; y++, d += dStride, s += sStride) dst[d] = src[s];
        else
            for (int y = 0; y < h; y++, d += dStride, s += sStride) (dst[d], dst[d + 1]) = (src[s], src[s + 1]);
    }

    /// <summary>copy_CTB_to_hv: keeps the outer lines of a CTB for its neighbours.</summary>
    private void SaveEdges(byte[] src, int off, int stride, int x, int y, int w, int h, int c, int xCtb, int yCtb)
    {
        int ps = 1 << Sps.PixelShift, pw = Sps.Width >> (c > 0 ? Sps.HShift : 0), ph = Sps.Height >> (c > 0 ? Sps.VShift : 0);
        byte[] bh = Pic.SaoH[c], bv = Pic.SaoV[c];
        src.AsSpan(off, w * ps).CopyTo(bh.AsSpan((2 * yCtb * pw + x) * ps));
        src.AsSpan(off + stride * (h - 1), w * ps).CopyTo(bh.AsSpan(((2 * yCtb + 1) * pw + x) * ps));
        CopyColumn(bv, (2 * xCtb * ph + y) * ps, ps, src, off, stride, h, ps);
        CopyColumn(bv, ((2 * xCtb + 1) * ph + y) * ps, ps, src, off + (w - 1) * ps, stride, h, ps);
    }

    /// <summary>restore_tqb_pixels.</summary>
    private void RestoreLossless(byte[] dst, int dOff, int dStride, byte[] src, int sOff, int sStride, int x0, int y0, int w, int h, int c)
    {
        var sps = Sps;
        if (!(Pps.TransquantBypassEnable || (sps.PcmLoopFilterDisabled && sps.PcmEnabled))) return;
        int log2 = sps.Log2MinPuSize, hs = c > 0 ? sps.HShift : 0, vs = c > 0 ? sps.VShift : 0, len = ((1 << log2) >> hs) << sps.PixelShift;
        // as in C, the block size is that of the plane although the units are luma samples
        for (int y = y0 >> log2; y < (y0 + h) >> log2; y++)
            for (int x = x0 >> log2; x < (x0 + w) >> log2; x++)
            {
                if (Pic.IsPcm[y * sps.MinPuWidth + x] == 0) continue;
                int row = ((y << log2) - y0) >> vs, col = (((x << log2) - x0) >> hs) << sps.PixelShift;
                for (int n = 0; n < (1 << log2) >> vs; n++)
                    src.AsSpan(sOff + (row + n) * sStride + col, len).CopyTo(dst.AsSpan(dOff + (row + n) * dStride + col));
            }
    }

    /// <summary>sao_filter_CTB.</summary>
    private void SaoCtb(int x, int y)
    {
        var (sps, pps, pic, cur) = (Sps, Pps, Pic, Cur);
        int log2 = sps.Log2CtbSize, xc = x >> log2, yc = y >> log2, cw = sps.CtbWidth, rs = yc * cw + xc;
        byte[] types = pic.SaoTypes;
        if ((types[rs * 3] | types[rs * 3 + 1] | types[rs * 3 + 2]) == 0) return;
        bool left = xc != 0, up = yc != 0, right = xc != cw - 1, down = yc != sps.CtbHeight - 1;
        bool lfase = pic.FilterSliceEdges[rs], noTile = pps.TilesEnabled && !pps.LoopFilterAcrossTiles;
        // edges whose neighbours must not be used
        SaoEdges e = default;
        (e.Left, e.Top, e.Right, e.Bottom) = (!left, !up, !right, !down);
        if (noTile || !lfase)
        {
            var sa = pic.SliceAddress;
            int[] toTs = pps.CtbAddrRsToTs, tile = pps.TileId;
            bool Slice(int d) => !lfase && sa[rs] != sa[rs + d];
            bool Tile(int d) => noTile && tile[toTs[rs]] != tile[toTs[rs + d]];
            bool lt = left && Tile(-1), rt = right && Tile(1), ut = up && Tile(-cw), dt = down && Tile(cw);
            e.Restore = true;
            e.V0 = left && (Slice(-1) || lt);
            e.V1 = right && (Slice(1) || rt);
            e.H0 = up && (Slice(-cw) || ut);
            e.H1 = down && (Slice(cw) || dt);
            e.D0 = left && up && (Slice(-cw - 1) || lt || ut);
            e.D1 = right && up && (Slice(-cw + 1) || rt || ut);
            e.D2 = right && down && (Slice(cw + 1) || rt || dt);
            e.D3 = left && down && (Slice(cw - 1) || lt || dt);
        }
        int ps = 1 << sps.PixelShift, sh = sps.PixelShift;
        byte[] tmp = _saoTmp;
        const int t0 = SaoStride + 64;
        for (int c = 0; c < (sps.ChromaFormatIdc != 0 ? 3 : 1); c++)
        {
            int k = rs * 3 + c, type = types[k];
            if (type is not (SaoType.Band or SaoType.Edge)) continue;
            int hs = c > 0 ? sps.HShift : 0, vs = c > 0 ? sps.VShift : 0, px = x >> hs, py = y >> vs, pw = sps.Width >> hs, ph = sps.Height >> vs;
            int w = Math.Min((1 << log2) >> hs, pw - px), h = Math.Min((1 << log2) >> vs, ph - py);
            byte[] buf = cur.Buf[c];
            int stride = cur.Stride[c], off = cur.Off[c] + py * stride + (px << sh);
            var val = pic.SaoOffset.AsSpan(k * 5, 5);
            if (type == SaoType.Edge)
            {
                byte[] sh0 = pic.SaoH[c], sv = pic.SaoV[c];
                if (up) FetchRow(rs - cw, t0 - SaoStride, off - stride, ((2 * yc - 1) * pw + px) << sh);
                if (down) FetchRow(rs + cw, t0 + h * SaoStride, off + h * stride, ((2 * yc + 2) * pw + px) << sh);
                if (left)
                {
                    if (types[k - 3] == SaoType.Applied) CopyColumn(tmp, t0 - ps, SaoStride, sv, ((2 * xc - 1) * ph + py) << sh, ps, h, ps);
                    else CopyColumn(tmp, t0 - ps, SaoStride, buf, off - ps, stride, h, ps);
                }
                if (right)
                {
                    int r = w << sh;
                    if (types[k + 3] == SaoType.Applied) CopyColumn(tmp, t0 + r, SaoStride, sv, ((2 * xc + 2) * ph + py) << sh, ps, h, ps);
                    else CopyColumn(tmp, t0 + r, SaoStride, buf, off + r, stride, h, ps);
                }

                // one line of the row above or below, from the picture or, if that is filtered already, from the saved lines
                void FetchRow(int ctb, int dst, int fromBuf, int fromSaved)
                {
                    if (left)
                    {
                        bool applied = types[(ctb - 1) * 3 + c] == SaoType.Applied;
                        CopyColumn(tmp, dst - ps, 0, applied ? sh0 : buf, (applied ? fromSaved : fromBuf) - ps, 0, 1, ps);
                    }
                    bool a = types[ctb * 3 + c] == SaoType.Applied;
                    (a ? sh0 : buf).AsSpan(a ? fromSaved : fromBuf, w << sh).CopyTo(tmp.AsSpan(dst));
                    if (!right) return;
                    a = types[(ctb + 1) * 3 + c] == SaoType.Applied;
                    CopyColumn(tmp, dst + (w << sh), 0, a ? sh0 : buf, (a ? fromSaved : fromBuf) + (w << sh), 0, 1, ps);
                }
            }
            BlockCopy.Copy(tmp, t0, SaoStride, buf, off, stride, w << sh, h);
            SaveEdges(buf, off, stride, px, py, w, h, c, xc, yc);
            if (type == SaoType.Band) Dsp.SaoBand(buf, off, stride, tmp, t0, SaoStride, val, pic.SaoBand[k], w, h);
            else
            {
                Dsp.SaoEdge(buf, off, stride, tmp, t0, SaoStride, val, pic.SaoEoClass[k], w, h);
                Dsp.SaoEdgeRestore(buf, off, stride, tmp, t0, SaoStride, val, pic.SaoEoClass[k], w, h, e);
            }
            RestoreLossless(buf, off, stride, tmp, t0, SaoStride, x, y, w, h, c);
            types[k] = SaoType.Applied;
        }
    }

    // ------------------------------------------------------------------ scheduling

    /// <summary>ff_hevc_hls_filter.</summary>
    private void HlsFilter(int x, int y, int size)
    {
        var sps = Sps;
        bool xEnd = x >= sps.Width - size, yEnd = y >= sps.Height - size;
        DeblockCtb(x, y);
        if (!sps.SaoEnabled)
        {
            if (xEnd) Report(yEnd ? sps.Height : y + size - 4);
            return;
        }
        // horizontal chroma edges in the last columns are filtered with the next CTB
        int xSao = x - (size == 16 && sps.HShift != 0 ? 2 * size : size);
        if (y != 0 && xSao >= 0) SaoCtb(xSao, y - size);
        if (xSao >= 0 && yEnd) SaoCtb(xSao, y);
        if (y != 0 && xEnd)
            for (int x0 = Math.Max(xSao + size, 0); x0 <= x; x0 += size) SaoCtb(x0, y - size);
        if (xEnd && yEnd)
            for (int x0 = Math.Max(xSao + size, 0); x0 <= x; x0 += size) SaoCtb(x0, y);
        if (xEnd) Report(yEnd ? sps.Height : y);
    }

    /// <summary>The first <paramref name="rows"/> lines are final and may be used by other pictures.</summary>
    private void Report(int rows) => Cur.Progress.Report(Math.Min(rows, ReportLimit));

    /// <summary>ff_hevc_hls_filters: called after every CTB, filters the one up and left of it.</summary>
    private void HlsFilters(int x, int y, int size)
    {
        bool xEnd = x >= Sps.Width - size, yEnd = y >= Sps.Height - size;
        if (y != 0 && x != 0) HlsFilter(x - size, y - size, size);
        if (y != 0 && xEnd) HlsFilter(x, y - size, size);
        if (x != 0 && yEnd) HlsFilter(x - size, y, size);
    }
}

/// <summary>Sides of a CTB without neighbours, and (V, H, D) those the edge offset must not look across.</summary>
internal struct SaoEdges
{
    public bool Left, Top, Right, Bottom, Restore;
    public bool V0, V1, H0, H1, D0, D1, D2, D3;
}
