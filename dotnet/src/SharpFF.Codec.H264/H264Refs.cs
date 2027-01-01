// Port of libavcodec/h264_refs.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.H264;

internal sealed partial class H264Decoder
{
    private readonly H264Picture[] _sorted = new H264Picture[32];

    private static bool SplitFieldCopy(ref H264Ref dest, H264Picture src, int parity, int idAdd)
    {
        if ((src.Reference & parity) == 0) return false;
        dest = H264Ref.From(src);
        if (parity != Pict.Frame)
        {
            dest.AsField(parity);
            dest.PicId = dest.PicId * 2 + idAdd;
        }
        return true;
    }

    private static int BuildDefList(Span<H264Ref> def, ReadOnlySpan<H264Picture?> list, bool isLong, int sel)
    {
        int i0 = 0, i1 = 0, index = 0, len = list.Length;
        while (i0 < len || i1 < len)
        {
            while (i0 < len && !(list[i0] is { } a && (a.Reference & sel) != 0)) i0++;
            while (i1 < len && !(list[i1] is { } b && (b.Reference & (sel ^ 3)) != 0)) i1++;
            if (i0 < len && index < def.Length)
            {
                var p = list[i0]!;
                p.PicId = isLong ? i0 : p.FrameNum;
                SplitFieldCopy(ref def[index++], p, sel, 1);
                i0++;
            }
            if (i1 < len && index < def.Length)
            {
                var p = list[i1]!;
                p.PicId = isLong ? i1 : p.FrameNum;
                SplitFieldCopy(ref def[index++], p, sel ^ 3, 0);
                i1++;
            }
            if (index >= def.Length) break;
        }
        return index;
    }

    private static int AddSorted(Span<H264Picture> sorted, ReadOnlySpan<H264Picture?> src, int limit, bool dir)
    {
        int n = 0, worst = dir ? int.MinValue : int.MaxValue;
        while (n < sorted.Length)
        {
            int best = worst;
            foreach (var s in src)
            {
                int poc = s!.Poc;
                if (((poc > limit) ^ dir) && ((poc < best) ^ dir))
                {
                    best = poc;
                    sorted[n] = s;
                }
            }
            if (best == worst) break;
            limit = sorted[n++].Poc - (dir ? 1 : 0);
        }
        return n;
    }

    private bool MismatchesRef(H264Picture pic) =>
        CurPic!.F.Width != pic.F.Width || CurPic.F.Height != pic.F.Height || CurPic.F.PixelFormat != pic.F.PixelFormat;

    private void InitialiseRefList(H264Slice sl)
    {
        var shorts = ShortRef.AsSpan(0, ShortRefCount);
        if (sl.SliceTypeNos == H264Slice.TypeB)
        {
            int curPoc = FieldPic ? CurPic!.FieldPoc[PictureStructure == Pict.Bottom ? 1 : 0] : CurPic!.Poc;
            int len0 = 0, len1 = 0;
            for (int list = 0; list < 2; list++)
            {
                int len = AddSorted(_sorted, shorts, curPoc, list == 0);
                len += AddSorted(_sorted.AsSpan(len), shorts, curPoc, list != 0);
                var dst = sl.RefList.AsSpan(list * 48, 32);
                int n = BuildDefList(dst, _sorted.AsSpan(0, len), false, PictureStructure);
                n += BuildDefList(dst[n..], LongRef.AsSpan(0, 16), true, PictureStructure);
                dst[n..].Clear();
                if (list == 0) len0 = n;
                else len1 = n;
            }
            if (len0 == len1 && len1 > 1)
            {
                int i = 0;
                while (i < len0 && ReferenceEquals(sl.RefList[i].Parent!.Buffer0, sl.RefList[48 + i].Parent!.Buffer0)) i++;
                if (i == len0) (sl.RefList[48], sl.RefList[49]) = (sl.RefList[49], sl.RefList[48]);
            }
        }
        else
        {
            var dst = sl.RefList.AsSpan(0, 32);
            int n = BuildDefList(dst, shorts, false, PictureStructure);
            n += BuildDefList(dst[n..], LongRef.AsSpan(0, 16), true, PictureStructure);
            dst[n..].Clear();
        }
        for (int j = 0; j < (sl.SliceTypeNos == H264Slice.TypeB ? 2 : 1); j++)
            for (int i = 0; i < sl.RefCount[j]; i++)
                if (sl.RefList[j * 48 + i].Parent is { } p && MismatchesRef(p)) sl.RefList[j * 48 + i] = default;
        for (int i = 0; i < sl.ListCount; i++) DefaultRef[i] = sl.RefList[i * 48];
    }

    private int PicNumExtract(int picNum, out int structure)
    {
        structure = PictureStructure;
        if (FieldPic)
        {
            if ((picNum & 1) == 0) structure ^= Pict.Frame;
            picNum >>= 1;
        }
        return picNum;
    }

    private static void FillMbaffRefList(H264Slice sl)
    {
        for (int list = 0; list < sl.ListCount; list++)
            for (int i = 0; i < sl.RefCount[list]; i++)
            {
                var f = sl.RefList[list * 48 + i];
                int st = f.Stride, uv = f.UvStride;
                f.Stride *= 2;
                f.UvStride *= 2;
                f.Reference = Pict.Top;
                f.Poc = f.Parent!.FieldPoc[0];
                sl.RefList[list * 48 + 16 + 2 * i] = f;
                f.Off0 += st;
                f.Off1 += uv;
                f.Off2 += uv;
                f.Reference = Pict.Bottom;
                f.Poc = f.Parent.FieldPoc[1];
                sl.RefList[list * 48 + 17 + 2 * i] = f;
            }
    }

    private bool UsableDefault(int list) =>
        DefaultRef[list].Parent is not null && !(!FieldPic && (DefaultRef[list].Reference & 3) != 3);

    /// <summary>ff_h264_build_ref_list.</summary>
    private bool BuildRefList(H264Slice sl)
    {
        InitialiseRefList(sl);
        for (int list = 0; list < sl.ListCount; list++)
        {
            int pred = sl.CurrPicNum;
            var rl = sl.RefList.AsSpan(list * 48, 48);
            for (int index = 0; index < sl.NbRefModifications[list]; index++)
            {
                var (op, val) = sl.RefModifications[list * 32 + index];
                H264Picture? r = null;
                int i, structure, picId = 0;
                if (op < 2)
                {
                    uint diff = val + 1;
                    if (diff > (uint)sl.MaxPicNum) return false;
                    pred = (op == 0 ? pred - (int)diff : pred + (int)diff) & (sl.MaxPicNum - 1);
                    int frameNum = PicNumExtract(pred, out structure);
                    for (i = ShortRefCount - 1; i >= 0; i--)
                    {
                        r = ShortRef[i];
                        if (r!.FrameNum == frameNum && (r.Reference & structure) != 0) break;
                    }
                    if (i >= 0) picId = pred;
                }
                else
                {
                    picId = (int)val;
                    int longIdx = PicNumExtract(picId, out structure);
                    if ((uint)longIdx > 31) return false;
                    r = LongRef[longIdx];
                    i = r is not null && (r.Reference & structure) != 0 ? 0 : -1;
                }
                if (i < 0 || MismatchesRef(r!))
                {
                    if (Explode) return false;
                    rl[index] = default;
                }
                else
                {
                    for (i = index; i + 1 < sl.RefCount[list]; i++)
                        if (rl[i].Parent is { } p && r!.LongRef == p.LongRef && picId == rl[i].PicId) break;
                    for (; i > index; i--) rl[i] = rl[i - 1];
                    rl[index] = H264Ref.From(r!);
                    if (FieldPic) rl[index].AsField(structure);
                }
            }
        }
        for (int list = 0; list < sl.ListCount; list++)
        {
            for (int index = 0; index < sl.RefCount[list]; index++)
            {
                ref var e = ref sl.RefList[list * 48 + index];
                if (e.Parent is null || (!FieldPic && (e.Reference & 3) != 3))
                {
                    if (Explode) return false;
                    LastPocs.AsSpan().Fill(int.MinValue);
                    if (!UsableDefault(list)) return false;
                    e = DefaultRef[list];
                }
                if (e.Parent!.Gray && NonGray && !_useGray)
                {
                    for (int j = 0; j < sl.ListCount; j++)
                    {
                        int list2 = (list + j) & 1;
                        if (UsableDefault(list2) && !DefaultRef[list2].Parent!.Gray)
                        {
                            e = DefaultRef[list2];
                            break;
                        }
                    }
                }
                if (!e.Parent!.InUse) return false;
            }
        }
        if (MbAffFrame) FillMbaffRefList(sl);
        return true;
    }

    private bool UnreferencePic(H264Picture pic, int mask)
    {
        if ((pic.Reference &= mask) != 0) return false;
        for (int i = 0; DelayedPic[i] is not null; i++)
            if (pic == DelayedPic[i])
            {
                pic.Reference = H264Picture.DelayedRef;
                break;
            }
        return true;
    }

    private int FindShort(int frameNum)
    {
        for (int i = 0; i < ShortRefCount; i++)
            if (ShortRef[i]!.FrameNum == frameNum) return i;
        return -1;
    }

    private void RemoveShortAt(int i)
    {
        ShortRefCount--;
        for (; i < ShortRefCount; i++) ShortRef[i] = ShortRef[i + 1];
        ShortRef[ShortRefCount] = null;
    }

    private bool RemoveShort(int frameNum, int mask)
    {
        int i = FindShort(frameNum);
        if (i < 0) return false;
        if (UnreferencePic(ShortRef[i]!, mask)) RemoveShortAt(i);
        return true;
    }

    private void RemoveLong(int i, int mask)
    {
        if (LongRef[i] is { } pic && UnreferencePic(pic, mask))
        {
            pic.LongRef = 0;
            LongRef[i] = null;
            LongRefCount--;
        }
    }

    /// <summary>ff_h264_remove_all_refs.</summary>
    private void RemoveAllRefs()
    {
        for (int i = 0; i < 16; i++) RemoveLong(i, 0);
        if (ShortRefCount != 0 && !_lastPicForEc.InUse) RefLastPic(ShortRef[0]!);
        for (int i = 0; i < ShortRefCount; i++)
        {
            UnreferencePic(ShortRef[i]!, 0);
            ShortRef[i] = null;
        }
        ShortRefCount = 0;
        Array.Clear(DefaultRef);
    }

    private void GenerateSlidingWindowMmcos()
    {
        NbMmco = 0;
        if (ShortRefCount != 0 && LongRefCount + ShortRefCount >= Ps.Sps!.RefFrameCount &&
            !(FieldPic && !FirstField && CurPic!.Reference != 0))
        {
            Mmcos[0].Opcode = Mmco.Short2Unused;
            Mmcos[0].ShortPicNum = ShortRef[ShortRefCount - 1]!.FrameNum;
            NbMmco = 1;
            if (FieldPic)
            {
                Mmcos[0].ShortPicNum *= 2;
                Mmcos[1].Opcode = Mmco.Short2Unused;
                Mmcos[1].ShortPicNum = Mmcos[0].ShortPicNum + 1;
                NbMmco = 2;
            }
        }
    }

    /// <summary>ff_h264_execute_ref_pic_marking. False on errors, which only affect the recovery heuristic without -err_detect explode.</summary>
    private bool ExecuteRefPicMarking()
    {
        if (Ps.Sps is not { } sps) return false;
        var cur = CurPic!;
        bool err = false, assigned = false;
        if (!ExplicitRefMarking) GenerateSlidingWindowMmcos();
        for (int i = 0; i < NbMmco; i++)
        {
            ref var m = ref Mmcos[i];
            switch (m.Opcode)
            {
                case Mmco.Short2Unused:
                case Mmco.Short2Long:
                {
                    int frameNum = PicNumExtract(m.ShortPicNum, out int structure);
                    int j = FindShort(frameNum);
                    if (j < 0)
                    {
                        if (m.Opcode != Mmco.Short2Long || LongRef[m.LongArg] is not { } lr || lr.FrameNum != frameNum) err = true;
                        continue;
                    }
                    var pic = ShortRef[j]!;
                    if (m.Opcode == Mmco.Short2Unused) RemoveShort(frameNum, structure ^ Pict.Frame);
                    else
                    {
                        if (LongRef[m.LongArg] != pic) RemoveLong(m.LongArg, 0);
                        RemoveShortAt(j);
                        LongRef[m.LongArg] = pic;
                        pic.LongRef = 1;
                        LongRefCount++;
                    }
                    break;
                }
                case Mmco.Long2Unused:
                {
                    int j = PicNumExtract(m.LongArg, out int structure);
                    RemoveLong(j, structure ^ Pict.Frame);
                    break;
                }
                case Mmco.Long:
                    if (ShortRefCount > 0 && ShortRef[0] == cur) RemoveShortAt(0);
                    if (cur.LongRef != 0)
                        for (int j = 0; j < LongRef.Length; j++)
                            if (LongRef[j] == cur) RemoveLong(j, 0);
                    if (LongRef[m.LongArg] != cur)
                    {
                        RemoveLong(m.LongArg, 0);
                        LongRef[m.LongArg] = cur;
                        cur.LongRef = 1;
                        LongRefCount++;
                    }
                    cur.Reference |= PictureStructure;
                    assigned = true;
                    break;
                case Mmco.SetMaxLong:
                    for (int j = m.LongArg; j < 16; j++) RemoveLong(j, 0);
                    break;
                case Mmco.Reset:
                    while (ShortRefCount != 0) RemoveShort(ShortRef[0]!.FrameNum, 0);
                    for (int j = 0; j < 16; j++) RemoveLong(j, 0);
                    Poc.FrameNum = cur.FrameNum = 0;
                    MmcoReset = true;
                    cur.MmcoReset = true;
                    LastPocs.AsSpan().Fill(int.MinValue);
                    break;
            }
        }
        if (!assigned)
        {
            if (ShortRefCount != 0 && ShortRef[0] == cur) cur.Reference |= PictureStructure;
            else if (cur.LongRef != 0) err = true;
            else
            {
                if (RemoveShort(cur.FrameNum, 0)) err = true;
                for (int i = ShortRefCount; i > 0; i--) ShortRef[i] = ShortRef[i - 1];
                ShortRef[0] = cur;
                ShortRefCount++;
                cur.Reference |= PictureStructure;
            }
        }
        if (LongRefCount + ShortRefCount > Math.Max(sps.RefFrameCount, 1))
        {
            err = true;
            if (LongRefCount != 0 && ShortRefCount == 0)
            {
                int i = 0;
                while (i < 15 && LongRef[i] is null) i++;
                RemoveLong(i, 0);
            }
            else RemoveShort(ShortRef[ShortRefCount - 1]!.FrameNum, 0);
        }
        for (int i = 0; i < ShortRefCount; i++)
        {
            var pic = ShortRef[i]!;
            if (pic.InvalidGap && ((cur.FrameNum - pic.FrameNum) & ((1 << sps.Log2MaxFrameNum) - 1)) > sps.RefFrameCount)
                RemoveShort(pic.FrameNum, 0);
        }

        // detect unmarked random access points
        int c0 = 0, c1 = 0;
        foreach (var pps in Ps.PpsList)
            if (pps is not null) (c0, c1) = (Math.Max(c0, pps.RefCount0), Math.Max(c1, pps.RefCount1));
        int field = PictureStructure != Pict.Frame ? 1 : 0;
        if (!err && LongRefCount == 0 &&
            (ShortRefCount <= 2 || (c0 <= 2 && c1 <= 1 && HasBFrames != 0) || (c0 <= 1 + field && c1 <= 1)) &&
            c0 <= 2 + field + (HasRecoveryPoint ? 0 : 2) && cur.F.PictureType == PictureType.I)
        {
            cur.Recovered |= RecoveredHeuristic;
            if (HasBFrames == 0) FrameRecovered |= RecoveredHeuristic;
        }
        return !err;
    }
}

internal sealed partial class H264Slice
{
    /// <summary>ff_h264_decode_ref_pic_list_reordering.</summary>
    private bool DecodeRefPicListReordering()
    {
        NbRefModifications[0] = NbRefModifications[1] = 0;
        for (int list = 0; list < ListCount; list++)
        {
            if (Gb.Get1() == 0) continue;
            for (int index = 0; ; index++)
            {
                uint op = (uint)Gb.Ue31();
                if (op == 3) break;
                if (index >= RefCount[list] || op > 2) return false;
                RefModifications[list * 32 + index] = ((int)op, Gb.UeLong());
                NbRefModifications[list]++;
            }
        }
        return true;
    }

    /// <summary>ff_h264_decode_ref_pic_marking.</summary>
    private bool DecodeRefPicMarking(int nalType)
    {
        NbMmco = 0;
        if (nalType == NalType.IdrSlice)
        {
            Gb.Skip(1);
            if (Gb.Get1() != 0)
            {
                Mmcos[0] = new() { Opcode = Mmco.Long };
                NbMmco = 1;
            }
            ExplicitRefMarking = true;
            return true;
        }
        ExplicitRefMarking = Gb.Get1() != 0;
        if (!ExplicitRefMarking) return true;
        int i;
        for (i = 0; i < Mmcos.Length; i++)
        {
            ref var m = ref Mmcos[i];
            uint op = (uint)Gb.Ue31();
            m.Opcode = (int)op;
            if (op is Mmco.Short2Unused or Mmco.Short2Long)
                m.ShortPicNum = (CurrPicNum - (int)Gb.UeLong() - 1) & (MaxPicNum - 1);
            if (op is Mmco.Short2Long or Mmco.Long2Unused or Mmco.Long or Mmco.SetMaxLong)
            {
                uint arg = (uint)Gb.Ue31();
                if (arg >= 32 || (arg >= 16 && !(op == Mmco.SetMaxLong && arg == 16) &&
                                  !(op == Mmco.Long2Unused && PictureStructure != Pict.Frame)))
                {
                    NbMmco = i;
                    return false;
                }
                m.LongArg = (int)arg;
            }
            if (op > Mmco.Long)
            {
                NbMmco = i;
                return false;
            }
            if (op == Mmco.End) break;
        }
        NbMmco = i;
        return true;
    }
}
