// Port of libavcodec/h264_direct.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
namespace SharpFF.Codec.H264;

internal sealed partial class H264Slice
{
    private int GetScaleFactor(int poc, int poc1, int i)
    {
        int poc0 = RefList[i].Poc;
        int td = H264Decoder.ClipInt8(poc1 - (long)poc0);
        if (td == 0 || RefList[i].Parent!.LongRef != 0) return 256;
        int tb = H264Decoder.ClipInt8(poc - (long)poc0);
        int tx = (16384 + (Math.Abs(td) >> 1)) / td;
        return Math.Clamp((tb * tx + 32) >> 6, -1024, 1023);
    }

    /// <summary>ff_h264_direct_dist_scale_factor.</summary>
    public void DirectDistScaleFactor()
    {
        var h = _h;
        var cur = h.CurPic!;
        if (h.MbAffFrame)
            for (int f = 0; f < 2; f++)
            {
                int p = cur.FieldPoc[f], p1 = RefList[48].Parent!.FieldPoc[f];
                for (int i = 0; i < 2 * RefCount[0]; i++) _distScaleField[f * 32 + (i ^ f)] = GetScaleFactor(p, p1, i + 16);
            }
        int poc = h.FieldPic ? cur.FieldPoc[h.PictureStructure == Pict.Bottom ? 1 : 0] : cur.Poc;
        for (int i = 0; i < RefCount[0]; i++) _distScale[i] = GetScaleFactor(poc, RefList[48].Poc, i);
    }

    private void FillColmap(Span<int> map, int list, int field, int colField, bool mbafi)
    {
        var ref1 = RefList[48].Parent!;
        int start = mbafi ? 16 : 0, end = mbafi ? 16 + 2 * RefCount[0] : RefCount[0];
        bool interl = mbafi || _h.PictureStructure != Pict.Frame;
        map.Clear();
        for (int rfield = 0; rfield < 2; rfield++)
            for (int oldRef = 0; oldRef < ref1.RefCount[colField * 2 + list]; oldRef++)
            {
                int poc = ref1.RefPoc[colField * 64 + list * 32 + oldRef];
                if (!interl) poc |= 3;
                else if ((poc & 3) == 3) poc = (poc & ~3) + rfield + 1;
                for (int j = start; j < end; j++)
                    if (4 * RefList[j].Parent!.FrameNum + (RefList[j].Reference & 3) == poc)
                    {
                        int curRef = mbafi ? (j - 16) ^ field : j;
                        if (ref1.Mbaff && oldRef < 16) map[2 * oldRef + (rfield ^ field) + 16] = curRef;
                        if (rfield == field || !interl) map[oldRef] = curRef;
                        break;
                    }
            }
    }

    /// <summary>ff_h264_direct_ref_list_init.</summary>
    public void DirectRefListInit()
    {
        var h = _h;
        var cur = h.CurPic!;
        ref var ref1 = ref RefList[48];
        int sidx = (h.PictureStructure & 1) ^ 1, ref1sidx = (ref1.Reference & 1) ^ 1;
        for (int list = 0; list < ListCount; list++)
        {
            cur.RefCount[sidx * 2 + list] = RefCount[list];
            for (int j = 0; j < RefCount[list]; j++)
                cur.RefPoc[sidx * 64 + list * 32 + j] = 4 * RefList[list * 48 + j].Parent!.FrameNum + (RefList[list * 48 + j].Reference & 3);
        }
        if (h.PictureStructure == Pict.Frame)
        {
            cur.RefCount.AsSpan(0, 2).CopyTo(cur.RefCount.AsSpan(2));
            cur.RefPoc.AsSpan(0, 64).CopyTo(cur.RefPoc.AsSpan(64));
        }
        cur.Mbaff = h.MbAffFrame;
        _colFieldOff = 0;
        _colLongRef = ref1.Parent is { LongRef: not 0 };
        if (ListCount != 2 || RefCount[1] == 0) return;
        if (h.PictureStructure == Pict.Frame)
        {
            var colPoc = ref1.Parent!.FieldPoc;
            if (colPoc[0] == int.MaxValue && colPoc[1] == int.MaxValue) _colParity = 1;
            else _colParity = Math.Abs(colPoc[0] - (long)cur.Poc) >= Math.Abs(colPoc[1] - (long)cur.Poc) ? 1 : 0;
            ref1sidx = sidx = _colParity;
        }
        else if ((h.PictureStructure & ref1.Reference) == 0 && !ref1.Parent!.Mbaff) _colFieldOff = 2 * ref1.Reference - 3;
        if (SliceTypeNos != TypeB || DirectSpatialMvPred) return;
        for (int list = 0; list < 2; list++)
        {
            FillColmap(_mapCol.AsSpan(list * 48, 48), list, sidx, ref1sidx, false);
            if (h.MbAffFrame)
                for (int f = 0; f < 2; f++) FillColmap(_mapColField.AsSpan(f * 96 + list * 48, 48), list, f, f, true);
        }
    }

    private struct Colocated
    {
        public int MbXy, B8Stride, B4Stride, Type0, Type1;
    }

    /// <summary>The colocated macroblock selection shared by both direct modes.</summary>
    private Colocated FindColocated(PicTables tab, bool fieldPicture, ref int mbType, ref int subMbType, bool isB8x8, bool temporal)
    {
        var c = new Colocated { MbXy = MbXy, B8Stride = 2, B4Stride = _bStride };
        int colField = 0;
        int add16 = temporal ? Mb.P0L0 | Mb.P0L1 | Mb.Direct2 : Mb.Direct2;
        int addL = temporal ? Mb.L0L1 : 0;
        if (fieldPicture || (tab.MbType[MbXy] & Mb.Interlaced) != 0)
        {
            if ((mbType & Mb.Interlaced) == 0)
            {
                c.MbXy = MbX + ((MbY & ~1) + _colParity) * _mbStride + _mbBias;
                c.B8Stride = 0;
            }
            else c.MbXy += _mbStride * _colFieldOff;
            colField = Mb.Interlaced;
        }
        else if ((mbType & Mb.Interlaced) != 0)
        {
            c.MbXy = MbX + (MbY & ~1) * _mbStride + _mbBias;
            c.Type0 = tab.MbType[c.MbXy];
            c.Type1 = tab.MbType[c.MbXy + _mbStride];
            c.B8Stride = 2 + 4 * _mbStride;
            c.B4Stride *= 6;
            if (((c.Type0 ^ c.Type1) & Mb.Interlaced) != 0)
            {
                c.Type0 &= ~Mb.Interlaced;
                c.Type1 &= ~Mb.Interlaced;
            }
            subMbType = temporal ? Mb.T16x16 | Mb.P0L0 | Mb.P0L1 | Mb.Direct2 : subMbType | Mb.T16x16 | Mb.Direct2;
            if ((c.Type0 & Mb.T16x16OrIntra) != 0 && (c.Type1 & Mb.T16x16OrIntra) != 0 && !isB8x8)
                mbType |= Mb.T16x8 | Mb.Direct2 | addL;
            else mbType |= Mb.T8x8 | addL;
            return c;
        }
        c.Type0 = c.Type1 = tab.MbType[c.MbXy] | colField;
        subMbType = temporal ? Mb.T16x16 | Mb.P0L0 | Mb.P0L1 | Mb.Direct2 : subMbType | Mb.T16x16 | Mb.Direct2;
        if (!isB8x8 && (c.Type0 & Mb.T16x16OrIntra) != 0) mbType |= Mb.T16x16 | add16;
        else if (!isB8x8 && (c.Type0 & (Mb.T16x8 | Mb.T8x16)) != 0) mbType |= Mb.Direct2 | addL | (c.Type0 & (Mb.T16x8 | Mb.T8x16));
        else
        {
            if (!_sps.Direct8x8Inference) subMbType += Mb.T8x8 - Mb.T16x16;
            mbType |= Mb.T8x8 | addL;
        }
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSmallMv(int mv) => (uint)((short)mv + 1) <= 2 && (uint)((mv >> 16) + 1) <= 2;

    private void FillDirect8x8(int i8, int ref0, int ref1, int mv0, int mv1)
    {
        int p = Scan8[i8 * 4];
        FillRect(_refCache, p, 2, 2, (sbyte)ref0);
        FillRect(_refCache, 40 + p, 2, 2, (sbyte)ref1);
        FillRect(_mvCache, p, 2, 2, mv0);
        FillRect(_mvCache, 40 + p, 2, 2, mv1);
    }

    /// <summary>The reference that the neighbours of a macroblock suggest for a list, -1 for none, and the predicted vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SpatialReference(ReadOnlySpan<sbyte> refs, ReadOnlySpan<int> mvs, out int mv)
    {
        int left = refs[S0 - 1], top = refs[S0 - 8], refc = refs[S0 - 8 + 4], c = mvs[S0 - 8 + 4];
        if (refc == PartNotAvailable)
        {
            refc = refs[S0 - 8 - 1];
            c = mvs[S0 - 8 - 1];
        }
        int r = (int)Math.Min((uint)left, Math.Min((uint)top, (uint)refc));
        mv = 0;
        if (r < 0) return -1;
        int A = mvs[S0 - 1], B = mvs[S0 - 8];
        int match = (left == r ? 1 : 0) + (top == r ? 1 : 0) + (refc == r ? 1 : 0);
        mv = match > 1 ? MidPredMv(A, B, c) : left == r ? A : top == r ? B : c;
        return r;
    }

    private void PredSpatialDirect(ref int mbType)
    {
        bool isB8x8 = (mbType & Mb.T8x8) != 0;
        int r0 = SpatialReference(_refCache.AsSpan(0, 40), _mvCache.AsSpan(0, 40), out int mv0);
        int r1 = SpatialReference(_refCache.AsSpan(40, 40), _mvCache.AsSpan(40, 40), out int mv1);
        int lists = (r0 < 0 ? 0 : Mb.L0) | (r1 < 0 ? 0 : Mb.L0 << 2), subMbType = lists;
        if (!isB8x8) mbType &= ~Mb.L0L1 | lists;
        if (r0 < 0 && r1 < 0)
        {
            r0 = r1 = 0;
            if (!isB8x8) mbType |= Mb.L0L1;
            subMbType |= Mb.L0L1;
        }
        if (!isB8x8 && (mv0 | mv1) == 0)
        {
            Fill4x4(_refCache, S0, r0);
            Fill4x4(_refCache, 40 + S0, r1);
            Fill4x4(_mvCache, S0, 0);
            Fill4x4(_mvCache, 40 + S0, 0);
            mbType = (mbType & ~Mb.PartMask) | Mb.T16x16 | Mb.Direct2;
            return;
        }

        var refPic = RefList[48].Parent!;
        if (WaitForReferences) AwaitColocated(refPic);
        var tab = refPic.Tables!;
        var col = FindColocated(tab, refPic.FieldPicture, ref mbType, ref subMbType, isB8x8, false);
        int[] mvA = tab.Mv[0], mvB = tab.Mv[1];
        sbyte[] refA = tab.RefIndex[0], refB = tab.RefIndex[1];
        int b4 = _mb2b[col.MbXy], b8 = 4 * col.MbXy;
        if (col.B8Stride == 0 && (MbY & 1) != 0)
        {
            b8 += 2;
            b4 += 2 * col.B4Stride;
        }
        bool longRef = _colLongRef;
        if (((mbType ^ col.Type0) & Mb.Interlaced) != 0)
        {
            int n = 0;
            for (int i8 = 0; i8 < 4; i8++)
            {
                if (isB8x8 && (_subMbType[i8] & Mb.Direct2) == 0) continue;
                _subMbType[i8] = (ushort)subMbType;
                int x8 = i8 & 1, y8 = i8 >> 1, xy8 = b8 + x8 + y8 * col.B8Stride, xy4 = b4 + x8 * 3 + y8 * col.B4Stride;
                int a = mv0, b = mv1;
                if (((y8 == 0 ? col.Type0 : col.Type1) & Mb.Intra) == 0 && !longRef &&
                    ((refA[xy8] == 0 && IsSmallMv(mvA[xy4])) || (refA[xy8] < 0 && refB[xy8] == 0 && IsSmallMv(mvB[xy4]))))
                {
                    if (r0 <= 0) a = 0;
                    if (r1 <= 0) b = 0;
                    n++;
                }
                FillDirect8x8(i8, r0, r1, a, b);
            }
            if (!isB8x8 && (n & 3) == 0) mbType = (mbType & ~Mb.PartMask) | Mb.T16x16 | Mb.Direct2;
        }
        else if ((mbType & Mb.T16x16) != 0)
        {
            int a = mv0, b = mv1;
            Fill4x4(_refCache, S0, r0);
            Fill4x4(_refCache, 40 + S0, r1);
            if ((col.Type0 & Mb.Intra) == 0 && !longRef &&
                ((refA[b8] == 0 && IsSmallMv(mvA[b4])) ||
                 (refA[b8] < 0 && refB[b8] == 0 && IsSmallMv(mvB[b4]) && (uint)_x264Build > 33u)))
            {
                if (r0 <= 0) a = 0;
                if (r1 <= 0) b = 0;
            }
            Fill4x4(_mvCache, S0, a);
            Fill4x4(_mvCache, 40 + S0, b);
        }
        else
        {
            int n = 0;
            for (int i8 = 0; i8 < 4; i8++)
            {
                if (isB8x8 && (_subMbType[i8] & Mb.Direct2) == 0) continue;
                int x8 = i8 & 1, y8 = i8 >> 1;
                _subMbType[i8] = (ushort)subMbType;
                FillDirect8x8(i8, r0, r1, mv0, mv1);
                int l0 = refA[b8 + i8];
                if ((col.Type0 & Mb.Intra) != 0 || longRef ||
                    !(l0 == 0 || (l0 < 0 && refB[b8 + i8] == 0 && (uint)_x264Build > 33u))) continue;
                int[] l1mv = l0 == 0 ? mvA : mvB;
                if ((subMbType & Mb.T16x16) != 0)
                {
                    if (IsSmallMv(l1mv[b4 + x8 * 3 + y8 * 3 * col.B4Stride]))
                    {
                        if (r0 == 0) FillRect(_mvCache, Scan8[i8 * 4], 2, 2, 0);
                        if (r1 == 0) FillRect(_mvCache, 40 + Scan8[i8 * 4], 2, 2, 0);
                        n += 4;
                    }
                }
                else
                {
                    int m = 0;
                    for (int i4 = 0; i4 < 4; i4++)
                        if (IsSmallMv(l1mv[b4 + x8 * 2 + (i4 & 1) + (y8 * 2 + (i4 >> 1)) * col.B4Stride]))
                        {
                            if (r0 == 0) _mvCache[Scan8[i8 * 4 + i4]] = 0;
                            if (r1 == 0) _mvCache[40 + Scan8[i8 * 4 + i4]] = 0;
                            m++;
                        }
                    if ((m & 3) == 0) _subMbType[i8] = (ushort)(_subMbType[i8] + Mb.T16x16 - Mb.T8x8);
                    n += m;
                }
            }
            if (!isB8x8 && (n & 15) == 0) mbType = (mbType & ~Mb.PartMask) | Mb.T16x16 | Mb.Direct2;
        }
    }

    private void PredTemporalDirect(ref int mbType)
    {
        bool isB8x8 = (mbType & Mb.T8x8) != 0;
        int subMbType = 0;
        var refPic = RefList[48].Parent!;
        if (WaitForReferences) AwaitColocated(refPic);
        var tab = refPic.Tables!;
        var col = FindColocated(tab, refPic.FieldPicture, ref mbType, ref subMbType, isB8x8, true);
        int[] mvA = tab.Mv[0], mvB = tab.Mv[1];
        sbyte[] refA = tab.RefIndex[0], refB = tab.RefIndex[1];
        int b4 = _mb2b[col.MbXy], b8 = 4 * col.MbXy;
        if (col.B8Stride == 0 && (MbY & 1) != 0)
        {
            b8 += 2;
            b4 += 2 * col.B4Stride;
        }
        ReadOnlySpan<int> map = _mapCol, dist = _distScale;
        if (_frameMbaff && (mbType & Mb.Interlaced) != 0)
        {
            map = _mapColField.AsSpan((MbY & 1) * 96, 96);
            dist = _distScaleField.AsSpan((MbY & 1) * 32, 32);
        }
        int refOffset = (refPic.Mbaff ? 16 : 0) & (col.Type0 >> 3);

        if (((mbType ^ col.Type0) & Mb.Interlaced) != 0)
        {
            int yShift = (mbType & Mb.Interlaced) != 0 ? 0 : 2;
            for (int i8 = 0; i8 < 4; i8++)
            {
                if (isB8x8 && (_subMbType[i8] & Mb.Direct2) == 0) continue;
                _subMbType[i8] = (ushort)subMbType;
                int x8 = i8 & 1, y8 = i8 >> 1;
                if (((y8 == 0 ? col.Type0 : col.Type1) & Mb.Intra) != 0)
                {
                    FillDirect8x8(i8, 0, 0, 0, 0);
                    continue;
                }
                int xy8 = b8 + x8 + y8 * col.B8Stride;
                int ref0 = refA[xy8];
                int[] l1mv = mvA;
                if (ref0 >= 0) ref0 = map[ref0 + refOffset];
                else
                {
                    ref0 = map[48 + Math.Max(refB[xy8] + refOffset, 0)];
                    l1mv = mvB;
                }
                int scale = dist[ref0], mc = l1mv[b4 + x8 * 3 + y8 * col.B4Stride];
                int myCol = (mc >> 16) * (1 << yShift) / 2;
                int mx = (scale * (short)mc + 128) >> 8, my = (scale * myCol + 128) >> 8;
                FillDirect8x8(i8, ref0, 0, Pack(mx, my), Pack(mx - (short)mc, my - myCol));
            }
            return;
        }

        if ((mbType & Mb.T16x16) != 0)
        {
            int r = 0, mv0 = 0, mv1 = 0;
            if ((col.Type0 & Mb.Intra) == 0)
            {
                bool l0 = refA[b8] >= 0;
                r = l0 ? map[refA[b8] + refOffset] : map[48 + Math.Max(refB[b8] + refOffset, 0)];
                int scale = dist[r], mc = l0 ? mvA[b4] : mvB[b4];
                int mx = (scale * (short)mc + 128) >> 8, my = (scale * (mc >> 16) + 128) >> 8;
                mv0 = Pack(mx, my);
                mv1 = Pack(mx - (short)mc, my - (mc >> 16));
            }
            Fill4x4(_refCache, S0, r);
            Fill4x4(_refCache, 40 + S0, 0);
            Fill4x4(_mvCache, S0, mv0);
            Fill4x4(_mvCache, 40 + S0, mv1);
            return;
        }
        for (int i8 = 0; i8 < 4; i8++)
        {
            if (isB8x8 && (_subMbType[i8] & Mb.Direct2) == 0) continue;
            int x8 = i8 & 1, y8 = i8 >> 1;
            _subMbType[i8] = (ushort)subMbType;
            if ((col.Type0 & Mb.Intra) != 0)
            {
                FillDirect8x8(i8, 0, 0, 0, 0);
                continue;
            }
            int ref0 = refA[b8 + i8];
            int[] l1mv = mvA;
            if (ref0 >= 0) ref0 = map[ref0 + refOffset];
            else
            {
                ref0 = map[48 + Math.Max(refB[b8 + i8] + refOffset, 0)];
                l1mv = mvB;
            }
            int scale = dist[ref0], p = Scan8[i8 * 4];
            FillRect(_refCache, p, 2, 2, (sbyte)ref0);
            FillRect(_refCache, 40 + p, 2, 2, 0);
            if ((subMbType & Mb.T16x16) != 0)
            {
                int mc = l1mv[b4 + x8 * 3 + y8 * 3 * col.B4Stride];
                int mx = (scale * (short)mc + 128) >> 8, my = (scale * (mc >> 16) + 128) >> 8;
                FillRect(_mvCache, p, 2, 2, Pack(mx, my));
                FillRect(_mvCache, 40 + p, 2, 2, Pack(mx - (short)mc, my - (mc >> 16)));
            }
            else
                for (int i4 = 0; i4 < 4; i4++)
                {
                    int mc = l1mv[b4 + x8 * 2 + (i4 & 1) + (y8 * 2 + (i4 >> 1)) * col.B4Stride];
                    int mx = (scale * (short)mc + 128) >> 8, my = (scale * (mc >> 16) + 128) >> 8;
                    _mvCache[Scan8[i8 * 4 + i4]] = Pack(mx, my);
                    _mvCache[40 + Scan8[i8 * 4 + i4]] = Pack(mx - (short)mc, my - (mc >> 16));
                }
        }
    }

    /// <summary>ff_h264_pred_direct_motion.</summary>
    private void PredDirectMotion(ref int mbType)
    {
        if (DirectSpatialMvPred) PredSpatialDirect(ref mbType);
        else PredTemporalDirect(ref mbType);
    }
}
