// Port of the prediction unit decoding in libavcodec/hevc/hevcdec.c and of mvs.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

internal sealed partial class HevcSlice
{
    private readonly MvField[] _mergeCand = new MvField[5];

    // ------------------------------------------------------------------ syntax

    private uint ReadMvd()
    {
        int x = Get(HevcTables.AbsMvdGreater0Flag), y = Get(HevcTables.AbsMvdGreater0Flag);
        if (x != 0) x += Get(HevcTables.AbsMvdGreater1Flag + 1);
        if (y != 0) y += Get(HevcTables.AbsMvdGreater1Flag + 1);
        x = ReadMvdComponent(x);
        y = ReadMvdComponent(y);
        return MvField.Pack(x, y);
    }

    private int ReadMvdComponent(int greater)
    {
        if (greater == 0) return 0;
        if (greater == 1) return _cc.BypassSign(-1);
        int ret = 2, k = 1;
        while (k < 31 && _cc.Bypass() != 0) ret += (int)(1U << k++);
        if (k == 31) return 0;
        while (k-- > 0) ret += _cc.Bypass() << k;
        return _cc.BypassSign(-ret);
    }

    private int ReadRefIdx(int count)
    {
        int i = 0, max = count - 1, maxCtx = Math.Min(max, 2);
        while (i < maxCtx && Flag(HevcTables.RefIdxL0 + i)) i++;
        if (i == 2)
            while (i < max && _cc.Bypass() != 0) i++;
        return i;
    }

    private int ReadMergeIdx()
    {
        int max = Sh.MaxNumMergeCand - 1;
        if (max <= 0) return 0;
        int i = Get(HevcTables.MergeIdx);
        if (i != 0)
            while (i < max && _cc.Bypass() != 0) i++;
        return i;
    }

    /// <summary>inter_pred_idc as list mask.</summary>
    private int ReadInterPredIdc(int w, int h)
    {
        if (w + h != 12 && Flag(HevcTables.InterPredIdc + _ctDepth)) return 3;
        return Flag(HevcTables.InterPredIdc + 4) ? 2 : 1;
    }

    private static uint AddMv(uint a, uint b) => MvField.Pack((short)a + (short)b, (int)((a >> 16) + (b >> 16)));

    // ------------------------------------------------------------------ candidates

    private int PuIndex(int x, int y) => (y >> Sps.Log2MinPuSize) * Sps.MinPuWidth + (x >> Sps.Log2MinPuSize);
    private bool IsInter(int pu) => (_mvInfo[pu] & 3) != 0;
    private MvField Field(int pu) => MvField.From(_mv[pu], _mvInfo[pu]);

    /// <summary>z_scan_block_avail.</summary>
    private bool ZScanAvailable(int xc, int yc, int xn, int yn)
    {
        var sps = Sps;
        if (yn >> sps.Log2CtbSize < yc >> sps.Log2CtbSize || xn >> sps.Log2CtbSize < xc >> sps.Log2CtbSize) return true;
        int log2 = sps.Log2MinTbSize, mask = sps.TbMask, stride = mask + 2;
        var z = Pps.MinTbAddrZs;
        return z[((yn >> log2 & mask) + 1) * stride + (xn >> log2 & mask) + 1] <= z[((yc >> log2 & mask) + 1) * stride + (xc >> log2 & mask) + 1];
    }

    private bool SameMer(int xn, int yn, int xp, int yp)
    {
        int l = Pps.Log2ParallelMergeLevel;
        return xn >> l == xp >> l && yn >> l == yp >> l;
    }

    /// <summary>compare_mv_ref_idx: unused lists are ignored.</summary>
    private bool SameMotion(int a, int b)
    {
        int ia = _mvInfo[a], ib = _mvInfo[b], pred = ia & 3;
        if (pred != (ib & 3)) return false;
        ulong diff = _mv[a] ^ _mv[b];
        int di = ia ^ ib;
        return ((pred & 1) == 0 || ((uint)diff == 0 && (di & 0xF0) == 0)) && ((pred & 2) == 0 || (diff >> 32 == 0 && (di & 0xF00) == 0));
    }

    private static uint MvScale(uint mv, int td, int tb)
    {
        td = Math.Clamp(td, -128, 127);
        tb = Math.Clamp(tb, -128, 127);
        int tx = (0x4000 + Math.Abs(td / 2)) / td;
        int f = Math.Clamp((tb * tx + 32) >> 6, -4096, 4095), x = f * (short)mv, y = f * ((int)mv >> 16);
        return MvField.Pack(Math.Clamp((x + 127 + (x < 0 ? 1 : 0)) >> 8, short.MinValue, short.MaxValue),
            Math.Clamp((y + 127 + (y < 0 ? 1 : 0)) >> 8, short.MinValue, short.MaxValue));
    }

    /// <summary>derive_temporal_colocated_mvs.</summary>
    private bool TemporalAt(HevcFrame col, int x, int y, int refIdx, int list, ref uint mv)
    {
        var sps = Sps;
        x &= ~15;
        y &= ~15;
        col.Progress.Await(y + 1);
        int pu = (y >> sps.Log2MinPuSize) * sps.MinPuWidth + (x >> sps.Log2MinPuSize);
        var motion = col.Motion!;
        int info = motion.Info[pu], pred = info & 3;
        if (pred == 0) return false;
        var rpl = Rpl!;
        int from;
        if (pred != 3) from = pred - 1;
        else
        {
            bool later = false;
            for (int j = 0; j < 32; j += 16)
                for (int i = 0; i < rpl.Count[j >> 4]; i++) later |= rpl.Poc[j + i] > Cur.Poc;
            from = !later ? list : Sh.CollocatedList == 1 ? 0 : 1;
        }
        var colRpl = col.GetRefList(x, y);
        int cur = list * 16 + refIdx, colRef = from * 16 + (info >> (4 + 4 * from) & 15);
        bool longTerm = rpl.LongTerm[cur];
        if (longTerm != colRpl.LongTerm[colRef]) return false;
        uint v = (uint)(motion.Mv[pu] >> (32 * from));
        int colDiff = col.Poc - colRpl.Poc[colRef], curDiff = Cur.Poc - rpl.Poc[cur];
        mv = longTerm || colDiff == curDiff || colDiff == 0 ? v : MvScale(v, colDiff, curDiff);
        return true;
    }

    /// <summary>temporal_luma_motion_vector.</summary>
    private bool TemporalMv(int x0, int y0, int w, int h, int refIdx, int list, out uint mv)
    {
        mv = 0;
        if (CollocatedRef is not { Motion: not null } col) return false;
        int x = x0 + w, y = y0 + h;
        if (y0 >> Sps.Log2CtbSize == y >> Sps.Log2CtbSize && y < Sps.Height && x < Sps.Width && TemporalAt(col, x, y, refIdx, list, ref mv)) return true;
        return TemporalAt(col, x0 + (w >> 1), y0 + (h >> 1), refIdx, list, ref mv);
    }

    /// <summary>derive_spatial_merge_candidates, stopping at the wanted candidate.</summary>
    private MvField MergeCandidate(int x0, int y0, int w, int h, bool single, int partIdx, int mergeIdx)
    {
        var cand = _mergeCand;
        var sh = Sh;
        int n = 0;
        int a1 = -1, b1 = -1;
        if (!(!single && partIdx == 1 && _partMode is (Part.PNx2N or Part.PnLx2N or Part.PnRx2N)) &&
            !SameMer(x0 - 1, y0 + h - 1, x0, y0) && CandLeft)
        {
            int p = PuIndex(x0 - 1, y0 + h - 1);
            if (IsInter(p))
            {
                a1 = p;
                if (mergeIdx == 0) return Field(p);
                cand[n++] = Field(p);
            }
        }
        if (!(!single && partIdx == 1 && _partMode is (Part.P2NxN or Part.P2NxnU or Part.P2NxnD)) &&
            !SameMer(x0 + w - 1, y0 - 1, x0, y0) && CandUp)
        {
            int p = PuIndex(x0 + w - 1, y0 - 1);
            if (IsInter(p))
            {
                b1 = p;
                if (!(a1 >= 0 && SameMotion(p, a1)))
                {
                    if (mergeIdx == n) return Field(p);
                    cand[n++] = Field(p);
                }
            }
        }
        if (_candUpRightSap && x0 + w < Sps.Width)
        {
            int p = PuIndex(x0 + w, y0 - 1);
            if (IsInter(p) && ZScanAvailable(x0, y0, x0 + w, y0 - 1) && !SameMer(x0 + w, y0 - 1, x0, y0) && !(b1 >= 0 && SameMotion(p, b1)))
            {
                if (mergeIdx == n) return Field(p);
                cand[n++] = Field(p);
            }
        }
        if (CandBottomLeft && y0 + h < Sps.Height)
        {
            int p = PuIndex(x0 - 1, y0 + h);
            if (IsInter(p) && ZScanAvailable(x0, y0, x0 - 1, y0 + h) && !SameMer(x0 - 1, y0 + h, x0, y0) && !(a1 >= 0 && SameMotion(p, a1)))
            {
                if (mergeIdx == n) return Field(p);
                cand[n++] = Field(p);
            }
        }
        if (CandUpLeft && n != 4)
        {
            int p = PuIndex(x0 - 1, y0 - 1);
            if (IsInter(p) && !SameMer(x0 - 1, y0 - 1, x0, y0) && !(a1 >= 0 && SameMotion(p, a1)) && !(b1 >= 0 && SameMotion(p, b1)))
            {
                if (mergeIdx == n) return Field(p);
                cand[n++] = Field(p);
            }
        }
        bool b = sh.Type == SliceType.B;
        if (sh.TemporalMvp && n < sh.MaxNumMergeCand)
        {
            bool l0 = TemporalMv(x0, y0, w, h, 0, 0, out uint mv0), l1 = false;
            uint mv1 = 0;
            if (b) l1 = TemporalMv(x0, y0, w, h, 0, 1, out mv1);
            if (l0 || l1)
            {
                cand[n] = new() { Pred = (l0 ? 1 : 0) + (l1 ? 2 : 0), Mv0 = mv0, Mv1 = mv1 };
                if (mergeIdx == n) return cand[n];
                n++;
            }
        }
        int orig = n;
        var rpl = Rpl!;
        if (b && orig > 1 && orig < sh.MaxNumMergeCand)
            for (int k = 0; n < sh.MaxNumMergeCand && k < orig * (orig - 1); k++)
            {
                ref var c0 = ref cand[HevcTables.L0L1CandIdx[2 * k]];
                ref var c1 = ref cand[HevcTables.L0L1CandIdx[2 * k + 1]];
                if ((c0.Pred & 1) == 0 || (c1.Pred & 2) == 0 || (rpl.Poc[c0.Ref0] == rpl.Poc[16 + c1.Ref1] && c0.Mv0 == c1.Mv1)) continue;
                cand[n] = new() { Pred = 3, Mv0 = c0.Mv0, Mv1 = c1.Mv1, Ref0 = c0.Ref0, Ref1 = c1.Ref1 };
                if (mergeIdx == n) return cand[n];
                n++;
            }
        int zero = mergeIdx - n, refs = b ? Math.Min(sh.NbRefs[0], sh.NbRefs[1]) : sh.NbRefs[0];
        if (zero >= refs) zero = 0;
        return new() { Pred = b ? 3 : 1, Ref0 = zero, Ref1 = zero };
    }

    /// <summary>mv_mp_mode_mx: a neighbour using the same picture.</summary>
    private bool SamePicture(int pu, int list, int poc, ref uint mv)
    {
        int info = _mvInfo[pu];
        for (int k = 0; k < 2; k++)
        {
            int l = k ^ list;
            if ((info >> l & 1) == 0 || Rpl!.Poc[l * 16 + (info >> (4 + 4 * l) & 15)] != poc) continue;
            mv = (uint)(_mv[pu] >> (32 * l));
            return true;
        }
        return false;
    }

    /// <summary>mv_mp_mode_mx_lt: any neighbour with the same kind of reference, scaled.</summary>
    private bool ScaledPicture(int pu, int list, int poc, bool longTerm, ref uint mv)
    {
        int info = _mvInfo[pu];
        for (int k = 0; k < 2; k++)
        {
            int l = k ^ list, r = l * 16 + (info >> (4 + 4 * l) & 15);
            if ((info >> l & 1) == 0 || Rpl!.LongTerm[r] != longTerm) continue;
            mv = (uint)(_mv[pu] >> (32 * l));
            if (!longTerm && Rpl.Poc[r] != poc)
            {
                int diff = Cur.Poc - Rpl.Poc[r];
                mv = MvScale(mv, diff == 0 ? 1 : diff, Cur.Poc - poc);
            }
            return true;
        }
        return false;
    }

    /// <summary>ff_hevc_luma_mv_mvp_mode.</summary>
    private uint PredictMv(int x0, int y0, int w, int h, int refIdx, int mvpFlag, int list)
    {
        var sps = Sps;
        int poc = Rpl!.Poc[list * 16 + refIdx];
        bool longTerm = Rpl.LongTerm[list * 16 + refIdx];
        uint mvA = 0, mvB = 0;
        int a0 = -1, a1 = -1, b0 = -1, b1 = -1, b2 = -1;
        if (CandBottomLeft && y0 + h < sps.Height && IsInter(PuIndex(x0 - 1, y0 + h)) && ZScanAvailable(x0, y0, x0 - 1, y0 + h)) a0 = PuIndex(x0 - 1, y0 + h);
        if (CandLeft && IsInter(PuIndex(x0 - 1, y0 + h - 1))) a1 = PuIndex(x0 - 1, y0 + h - 1);
        bool scaled = a0 >= 0 || a1 >= 0;
        bool haveA = (a0 >= 0 && SamePicture(a0, list, poc, ref mvA)) || (a1 >= 0 && SamePicture(a1, list, poc, ref mvA)) ||
            (a0 >= 0 && ScaledPicture(a0, list, poc, longTerm, ref mvA)) || (a1 >= 0 && ScaledPicture(a1, list, poc, longTerm, ref mvA));

        if (_candUpRightSap && x0 + w < sps.Width && IsInter(PuIndex(x0 + w, y0 - 1)) && ZScanAvailable(x0, y0, x0 + w, y0 - 1)) b0 = PuIndex(x0 + w, y0 - 1);
        if (CandUp && IsInter(PuIndex(x0 + w - 1, y0 - 1))) b1 = PuIndex(x0 + w - 1, y0 - 1);
        if (CandUpLeft && IsInter(PuIndex(x0 - 1, y0 - 1))) b2 = PuIndex(x0 - 1, y0 - 1);
        bool haveB = (b0 >= 0 && SamePicture(b0, list, poc, ref mvB)) || (b1 >= 0 && SamePicture(b1, list, poc, ref mvB)) ||
            (b2 >= 0 && SamePicture(b2, list, poc, ref mvB));
        if (!scaled)
        {
            if (haveB)
            {
                haveA = true;
                mvA = mvB;
            }
            haveB = (b0 >= 0 && ScaledPicture(b0, list, poc, longTerm, ref mvB)) || (b1 >= 0 && ScaledPicture(b1, list, poc, longTerm, ref mvB)) ||
                (b2 >= 0 && ScaledPicture(b2, list, poc, longTerm, ref mvB));
        }
        int n = 0;
        if (haveA)
        {
            if (mvpFlag == 0) return mvA;
            n++;
        }
        if (haveB && (!haveA || mvA != mvB))
        {
            if (mvpFlag == n) return mvB;
            n++;
        }
        if (n < 2 && Sh.TemporalMvp && mvpFlag == n && TemporalMv(x0, y0, w, h, refIdx, list, out uint mv)) return mv;
        return 0;
    }

    // ------------------------------------------------------------------ prediction unit

    /// <summary>hls_prediction_unit.</summary>
    private void PredictionUnit(int x0, int y0, int w, int h, int log2Cb, int partIdx)
    {
        var (sps, sh) = (Sps, Sh);
        MvField cur = default;
        bool skip = _predMode == PredMode.Skip;
        if (!skip) _mergeFlag = Flag(HevcTables.MergeFlag);
        if (skip || _mergeFlag)
        {
            int idx = ReadMergeIdx();
            if (Pps.Log2ParallelMergeLevel > 2 && log2Cb == 3)
            {
                int xc = x0 & ~7, yc = y0 & ~7;
                SetNeighbourAvailable(xc, yc, 8, 8);
                cur = MergeCandidate(xc, yc, 8, 8, true, 0, idx);
            }
            else
            {
                SetNeighbourAvailable(x0, y0, w, h);
                cur = MergeCandidate(x0, y0, w, h, false, partIdx, idx);
            }
            if (cur.Pred == 3 && w + h == 12) cur.Pred = 1;
        }
        else
        {
            SetNeighbourAvailable(x0, y0, w, h);
            int pred = sh.Type == SliceType.B ? ReadInterPredIdc(w, h) : 1;
            cur.Pred = pred;
            if ((pred & 1) != 0)
            {
                if (sh.NbRefs[0] > 0) cur.Ref0 = ReadRefIdx(sh.NbRefs[0]);
                uint mvd = ReadMvd();
                cur.Mv0 = AddMv(PredictMv(x0, y0, w, h, cur.Ref0, Get(HevcTables.MvpLxFlag), 0), mvd);
            }
            if ((pred & 2) != 0)
            {
                if (sh.NbRefs[1] > 0) cur.Ref1 = ReadRefIdx(sh.NbRefs[1]);
                uint mvd = sh.MvdL1Zero && pred == 3 ? 0 : ReadMvd();
                cur.Mv1 = AddMv(PredictMv(x0, y0, w, h, cur.Ref1, Get(HevcTables.MvpLxFlag), 1), mvd);
            }
        }

        // store the motion
        int pw = w >> sps.Log2MinPuSize, ph = h >> sps.Log2MinPuSize, pu = PuIndex(x0, y0);
        ulong mvs = cur.Mvs;
        ushort info = cur.Info;
        for (int j = 0; j < ph; j++, pu += sps.MinPuWidth)
        {
            _mv.AsSpan(pu, pw).Fill(mvs);
            _mvInfo.AsSpan(pu, pw).Fill(info);
        }

        HevcFrame? ref0 = null, ref1 = null;
        if ((cur.Pred & 1) != 0 && (ref0 = Rpl!.Ref[cur.Ref0]) is not { InUse: true }) return;
        if ((cur.Pred & 2) != 0 && (ref1 = Rpl!.Ref[16 + cur.Ref1]) is not { InUse: true }) return;
        ref0?.Progress.Await(Math.Clamp(((int)cur.Mv0 >> 18) + y0 + h + 9, 1, sps.Height));
        ref1?.Progress.Await(Math.Clamp(((int)cur.Mv1 >> 18) + y0 + h + 9, 1, sps.Height));
        bool weighted = sh.Type == SliceType.P ? Pps.WeightedPred : Pps.WeightedBipred;
        for (int c = 0; c < (sps.ChromaFormatIdc != 0 ? 3 : 1); c++) PredictPlane(c, x0, y0, w, h, cur, ref0, ref1, weighted);
    }

    // ------------------------------------------------------------------ motion compensation

    private const int EmuStride = 176;
    private readonly byte[] _emu0 = new byte[EmuStride * 74], _emu1 = new byte[EmuStride * 74];
    private readonly short[] _predTmp = new short[64 * 65];

    /// <summary>Locates a reference block, copying it if the filter would reach outside of the picture.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte[] RefBlock(HevcFrame f, int c, int x, int y, int w, int h, byte[] emu, out int off, out int stride)
    {
        var sps = Sps;
        int pw = sps.Width, ph = sps.Height, before = 3;
        if (c != 0) (pw, ph, before) = (pw >> sps.HShift, ph >> sps.VShift, 1);
        int after = before + 1;
        if (x >= before && y >= before && x + w + after <= pw && y + h + after <= ph)
        {
            stride = f.Stride[c];
            off = f.Off[c] + y * stride + (x << sps.PixelShift);
            return f.Buf[c];
        }
        EmulatedEdge.Copy(emu, 0, EmuStride, f.Buf[c], f.Off[c], f.Stride[c], w + before + after, h + before + after,
            x - before, y - before, pw, ph, 1 << sps.PixelShift);
        stride = EmuStride;
        off = before * EmuStride + (before << sps.PixelShift);
        return emu;
    }

    private void PredictPlane(int c, int x0, int y0, int w, int h, in MvField m, HevcFrame? ref0, HevcFrame? ref1, bool weighted)
    {
        var (sps, sh, cur) = (Sps, Sh, Cur);
        int hs = 0, vs = 0;
        if (c != 0) (hs, vs) = (sps.HShift, sps.VShift);
        int xs = c == 0 ? 2 : 2 + hs, ys = c == 0 ? 2 : 2 + vs, fx = c == 0 ? 0 : 1 - hs, fy = c == 0 ? 0 : 1 - vs;
        x0 >>= hs;
        y0 >>= vs;
        w >>= hs;
        h >>= vs;
        byte[] dst = cur.Buf[c];
        int dStride = cur.Stride[c], dOff = cur.Off[c] + y0 * dStride + (x0 << sps.PixelShift);
        bool luma = c == 0;

        if (ref0 is not null && ref1 is not null)
        {
            int mx0 = (short)m.Mv0, my0 = (int)m.Mv0 >> 16, mx1 = (short)m.Mv1, my1 = (int)m.Mv1 >> 16;
            byte[] s0 = RefBlock(ref0, c, x0 + (mx0 >> xs), y0 + (my0 >> ys), w, h, _emu0, out int o0, out int st0);
            Dsp.PutPrediction(_predTmp, s0, o0, st0, w, h, (mx0 & ((1 << xs) - 1)) << fx, (my0 & ((1 << ys) - 1)) << fy, luma);
            byte[] s1 = RefBlock(ref1, c, x0 + (mx1 >> xs), y0 + (my1 >> ys), w, h, _emu1, out int o1, out int st1);
            int fx1 = (mx1 & ((1 << xs) - 1)) << fx, fy1 = (my1 & ((1 << ys) - 1)) << fy;
            if (!weighted) Dsp.PredictBi(dst, dOff, dStride, s1, o1, st1, _predTmp, w, h, fx1, fy1, luma);
            else
            {
                GetWeight(c, m.Ref0, out int denom, out int w0, out int of0);
                GetWeight(c, 16 + m.Ref1, out _, out int w1, out int of1);
                Dsp.PredictBiWeighted(dst, dOff, dStride, s1, o1, st1, _predTmp, w, h, fx1, fy1, luma, denom, w0, w1, of0 + of1);
            }
            return;
        }
        int list = ref0 is not null ? 0 : 1;
        uint mv = list == 0 ? m.Mv0 : m.Mv1;
        int mx = (short)mv, my = (int)mv >> 16;
        byte[] s = RefBlock((ref0 ?? ref1)!, c, x0 + (mx >> xs), y0 + (my >> ys), w, h, _emu0, out int off, out int stride);
        int px = (mx & ((1 << xs) - 1)) << fx, py = (my & ((1 << ys) - 1)) << fy;
        if (!weighted) Dsp.Predict(dst, dOff, dStride, s, off, stride, w, h, px, py, luma);
        else
        {
            GetWeight(c, list == 0 ? m.Ref0 : 16 + m.Ref1, out int denom, out int weight, out int offset);
            Dsp.PredictWeighted(dst, dOff, dStride, s, off, stride, w, h, px, py, luma, denom, weight, offset);
        }
    }

    private void GetWeight(int c, int k, out int denom, out int weight, out int offset)
    {
        var sh = Sh;
        (denom, weight, offset) = c == 0
            ? (sh.LumaLog2Denom, sh.LumaWeight[k], sh.LumaOffset[k])
            : (sh.ChromaLog2Denom, sh.ChromaWeight[2 * k + c - 1], sh.ChromaOffset[2 * k + c - 1]);
    }
}
