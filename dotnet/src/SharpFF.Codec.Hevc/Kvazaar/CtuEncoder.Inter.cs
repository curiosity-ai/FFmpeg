// Port of kvazaar src/inter.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Kvazaar;

/// <summary>A motion that a block can take over from its neighbours.</summary>
internal struct MergeCandidate
{
    public MvPair Mv;
    public BytePair Ref;
    public byte Dir;
}

/// <summary>The inter blocks around a block, as indexes into the array that they are in; -1 = not there.</summary>
internal struct Neighbours
{
    public CuInfo[] Cus;
    public int A0, A1, B0, B1, B2;
    /// <summary>The block at the same place of a reference picture.</summary>
    public CuInfo[]? ColocatedCus;
    public int Colocated;
}

internal sealed partial class CtuEncoder
{
    public const int MaxMergeCandidates = 5;

    // ---- Prediction ----

    private const int ExtendedStride = 96;
    private readonly byte[] _extended = new byte[ExtendedStride * 72 + 32];
    /// <summary>The first half of a prediction from two pictures, 64 per row.</summary>
    private readonly short[] _firstPrediction = new short[64 * 65];

    /// <summary>
    /// Finds a block of a reference picture with a margin around it for the filters. Outside of the picture the pixels at the border repeat.
    /// </summary>
    private byte[] ReferenceBlock(Picture picture, int plane, int x, int y, int width, int height, int before, int after, out int offset, out int stride)
    {
        byte[] pixels = picture.Plane(plane);
        stride = picture.PlaneStride(plane);
        int rows = picture.PlaneHeight(plane);
        if (x >= before && y >= before && x + width + after <= stride && y + height + after <= rows)
        {
            offset = y * stride + x;
            return pixels;
        }
        int fullWidth = width + before + after, left = Math.Clamp(before - x, 0, fullWidth), right = Math.Clamp(x + width + after - stride, 0, fullWidth);
        int inside = Math.Max(0, fullWidth - left - right);
        for (int i = 0; i < height + before + after; i++)
        {
            int row = Math.Clamp(y - before + i, 0, rows - 1) * stride;
            Span<byte> to = _extended.AsSpan(i * ExtendedStride, fullWidth);
            to[..left].Fill(pixels[row]);
            if (inside > 0) pixels.AsSpan(row + x - before + left, inside).CopyTo(to[left..]);
            to[(fullWidth - right)..].Fill(pixels[row + stride - 1]);
        }
        offset = before * ExtendedStride + before;
        stride = ExtendedStride;
        return _extended;
    }

    /// <summary>Predicts one plane of a block. The position is relative to the tile, in pixels of the plane, and the vector in units of its filters.</summary>
    private void PredictPlane(CodedPicture picture, int plane, int x, int y, int width, int height, Mv mv, byte[] to, int at, int stride)
    {
        bool luma = plane == 0;
        int bits = luma ? 2 : 3, fx = mv.X & (1 << bits) - 1, fy = mv.Y & (1 << bits) - 1, before = (fx | fy) == 0 ? 0 : luma ? 3 : 1;
        int tileX = luma ? Tile.X : Tile.X / 2, tileY = luma ? Tile.Y : Tile.Y / 2;
        byte[] from = ReferenceBlock(picture, plane, tileX + x + (mv.X >> bits), tileY + y + (mv.Y >> bits), width, height,
            before, before == 0 ? 0 : before + 1, out int offset, out int fromStride);
        if (before == 0) Pixels.Copy(from, offset, fromStride, to, at, stride, width, height);
        else _dsp.Predict(to, at, stride, from, offset, fromStride, width, height, fx, fy, luma);
    }

    /// <summary>kvz_inter_recon_bipred for one plane: the average of two predictions.</summary>
    private void PredictPlaneTwice(CodedPicture first, CodedPicture second, int plane, int x, int y, int width, int height, in MvPair mv, byte[] to, int at, int stride)
    {
        bool luma = plane == 0;
        int bits = luma ? 2 : 3, mask = (1 << bits) - 1, before = luma ? 3 : 1;
        x += luma ? Tile.X : Tile.X / 2;
        y += luma ? Tile.Y : Tile.Y / 2;
        Mv a = mv[0], b = mv[1];
        if ((a.X & mask) + (a.Y & mask) + (b.X & mask) + (b.Y & mask) == 0)
        {
            AveragePlanes(first, second, plane, x + (a.X >> bits), y + (a.Y >> bits), x + (b.X >> bits), y + (b.Y >> bits), width, height, to, at, stride);
            return;
        }
        byte[] from = ReferenceBlock(first, plane, x + (a.X >> bits), y + (a.Y >> bits), width, height, before, before + 1, out int offset, out int fromStride);
        _dsp.PutPrediction(_firstPrediction, from, offset, fromStride, width, height, a.X & mask, a.Y & mask, luma);
        from = ReferenceBlock(second, plane, x + (b.X >> bits), y + (b.Y >> bits), width, height, before, before + 1, out offset, out fromStride);
        _dsp.PredictBi(to, at, stride, from, offset, fromStride, _firstPrediction, width, height, b.X & mask, b.Y & mask, luma);
    }

    /// <summary>The average of two blocks without fractions.</summary>
    private void AveragePlanes(CodedPicture first, CodedPicture second, int plane, int ax, int ay, int bx, int by, int width, int height, byte[] to, int at, int stride)
    {
        byte[] a = ReferenceBlock(first, plane, ax, ay, width, height, 0, 0, out int offsetA, out int strideA);
        if (a == _extended)
        {
            // The second block may need the same buffer.
            Pixels.Copy(a, offsetA, strideA, to, at, stride, width, height);
            (a, offsetA, strideA) = (to, at, stride);
        }
        byte[] b = ReferenceBlock(second, plane, bx, by, width, height, 0, 0, out int offsetB, out int strideB);
        Pixels.Average(a, offsetA, strideA, b, offsetB, strideB, to, at, stride, width, height);
    }

    private CodedPicture ReferencePicture(int list, int index) => Frame.Refs[Frame.RefLists[list][index]];

    /// <summary>kvz_inter_recon_cu: predicts all units of a block.</summary>
    private void PredictInter(Lcu lcu, int x, int y, int size, bool luma, bool chroma)
    {
        PartMode mode = lcu.At(x & 63, y & 63).PartMode;
        for (int i = 0; i < Pu.Count(mode); i++) PredictUnit(lcu, x, y, size, mode, luma, chroma, i);
    }

    /// <summary>kvz_inter_pred_pu.</summary>
    private void PredictUnit(Lcu lcu, int x, int y, int size, PartMode mode, bool luma, bool chroma, int index)
    {
        x = Pu.X(mode, size, x, index);
        y = Pu.Y(mode, size, y, index);
        int width = Pu.Width(mode, size, index), height = Pu.Height(mode, size, index);
        ref CuInfo pu = ref lcu.At(x & 63, y & 63);
        for (int plane = luma ? 0 : 1; plane < (chroma ? 3 : 1); plane++)
        {
            int shift = plane == 0 ? 0 : 1, stride = 64 >> shift, at = ((y & 63) >> shift) * stride + ((x & 63) >> shift);
            PredictMotion(pu, plane, x >> shift, y >> shift, width >> shift, height >> shift, lcu.Rec.Plane(plane), at, stride);
        }
    }

    private void PredictMotion(in CuInfo pu, int plane, int x, int y, int width, int height, byte[] to, int at, int stride)
    {
        if (pu.MvDir == 3)
        {
            PredictPlaneTwice(ReferencePicture(0, pu.Ref[0]), ReferencePicture(1, pu.Ref[1]), plane, x, y, width, height, pu.Mv, to, at, stride);
            return;
        }
        int list = pu.MvDir - 1;
        PredictPlane(ReferencePicture(list, pu.Ref[list]), plane, x, y, width, height, pu.Mv[list], to, at, stride);
    }

    // ---- Neighbours ----

    /// <summary>Whether the block below and left of a unit comes before it.</summary>
    private static bool IsBelowLeftCoded(int x, int y, int width, int height)
    {
        // For parts of a block this is the same as for a square block in the corner.
        int size = Math.Min(width & -width, height & -height);
        if (height != size) y += height - size;
        for (; size < 64; size *= 2)
        {
            bool right = (x & 2 * size - 1) != 0, below = (y & 2 * size - 1) != 0;
            if (right || !below) return !right;
            y -= size;
        }
        return false;
    }

    /// <summary>Whether the block above and right of a unit comes before it.</summary>
    private static bool IsAboveRightCoded(int x, int y, int width, int height)
    {
        int size = Math.Min(width & -width, height & -height);
        if (width != size) x += width - size;
        for (; size < 64; size *= 2)
        {
            bool right = (x & 2 * size - 1) != 0, below = (y & 2 * size - 1) != 0;
            if (!right || below) return !right;
            x -= size;
        }
        return true;
    }

    /// <summary>
    /// Finds the inter blocks around a unit, in the working copy or, without one, in the picture. The working copy also loses the vectors that
    /// are not used, as in C.
    /// </summary>
    private Neighbours FindNeighbours(int x, int y, int width, int height, Lcu? lcu)
    {
        var n = new Neighbours { A0 = -1, A1 = -1, B0 = -1, B1 = -1, B2 = -1, Colocated = -1 };
        int px = x & 63, py = y & 63, stride, origin;
        if (lcu != null) (n.Cus, stride, origin) = (lcu.Cu, Lcu.CuStride, Lcu.CuOffset);
        else
        {
            CuArray cus = _rec.Cus;
            (n.Cus, stride, origin) = (cus.Data, cus.Stride, (Tile.X + x - px >> 2) + (Tile.Y + y - py >> 2) * cus.Stride);
        }
        bool clear = lcu != null;
        if (x != 0)
        {
            n.A1 = Usable(n.Cus, origin + (px - 1 >> 2) + (py + height - 1 >> 2) * stride, clear);
            if (py + height < 64 && y + height < Tile.Height && IsBelowLeftCoded(x, y, width, height))
                n.A0 = Usable(n.Cus, origin + (px - 1 >> 2) + (py + height >> 2) * stride, clear);
        }
        if (y != 0)
        {
            if (x + width < Tile.Width && (px + width < 64 || py == 0) && IsAboveRightCoded(x, y, width, height))
                n.B0 = Usable(n.Cus, lcu != null && px + width >= 64 ? Lcu.TopRight : origin + (px + width >> 2) + (py - 1 >> 2) * stride, clear);
            n.B1 = Usable(n.Cus, origin + (px + width - 1 >> 2) + (py - 1 >> 2) * stride, clear);
            if (x != 0) n.B2 = Usable(n.Cus, origin + (px - 1 >> 2) + (py - 1 >> 2) * stride, clear);
        }
        return n;

        static int Usable(CuInfo[] cus, int index, bool clear)
        {
            ref CuInfo cu = ref cus[index];
            if (cu.Type != CuType.Inter) return -1;
            if (clear)
            {
                for (int i = 0; i < 2; i++)
                {
                    if ((cu.MvDir & 1 << i) != 0) continue;
                    cu.Mv[i] = default;
                    cu.Ref[i] = 255;
                }
            }
            return index;
        }
    }

    /// <summary>get_temporal_merge_candidates: the block below and right of this one, or else the one in its middle, in the first picture of L0.</summary>
    private void FindColocated(int x, int y, int width, int height, ref Neighbours n)
    {
        if (Frame.Refs.Count == 0 || Frame.RefCounts[0] == 0) return;
        CuArray cus = ReferencePicture(0, 0).Cus;
        n.ColocatedCus = cus.Data;
        int right = x + width, bottom = y + height;
        if (right < _control.Width && bottom < _control.Height && (bottom & 63) != 0)
        {
            int index = (right >> 4 << 2) + (bottom >> 4 << 2) * cus.Stride;
            if (cus.Data[index].Type == CuType.Inter)
            {
                n.Colocated = index;
                return;
            }
        }
        (x, y) = (x + width / 2, y + height / 2);
        if (x >= _control.Width || y >= _control.Height) return;
        int centre = (x >> 4 << 2) + (y >> 4 << 2) * cus.Stride;
        if (cus.Data[centre].Type == CuType.Inter) n.Colocated = centre;
    }

    /// <summary>apply_mv_scaling_pocs: adapts a vector to another distance in time.</summary>
    private static Mv Scale(Mv mv, int distance, int mvDistance)
    {
        if (distance == mvDistance) return mv;
        distance = Math.Clamp(distance, -128, 127);
        mvDistance = Math.Clamp(mvDistance, -128, 127);
        int scale = Math.Clamp(distance * ((0x4000 + (Math.Abs(mvDistance) >> 1)) / mvDistance) + 32 >> 6, -4096, 4095);
        return new Mv(One(mv.X * scale), One(mv.Y * scale));

        static int One(int v) => Math.Clamp(v + 127 + (v < 0 ? 1 : 0) >> 8, short.MinValue, short.MaxValue);
    }

    /// <summary>add_temporal_candidate for the picture <paramref name="reference"/> of the list of references.</summary>
    private bool TemporalCandidate(int reference, in Neighbours n, int list, ref Mv mv)
    {
        if (n.Colocated < 0) return false;
        ref CuInfo cu = ref n.ColocatedCus![n.Colocated];
        CodedPicture picture = ReferencePicture(0, 0);
        // With references from the future it is L1, otherwise the same list.
        for (int i = 0; i < Frame.Refs.Count; i++)
        {
            if (Frame.Refs[i].Poc > Frame.Poc) list = 1;
        }
        if ((cu.MvDir & list + 1) == 0) list = 1 - list;
        mv = Scale(cu.Mv[list], Frame.Poc - Frame.Refs[reference].Poc, picture.Poc - picture.RefPocs[picture.RefLists[list][cu.Ref[list]]]);
        return true;
    }

    /// <summary>add_mvp_candidate: the vector of a neighbour, from the same picture or, with scaling, from any.</summary>
    private bool SpatialCandidate(in Neighbours n, int index, int reference, int list, bool scaling, ref Mv mv)
    {
        if (index < 0) return false;
        ref CuInfo cu = ref n.Cus[index];
        for (int i = 0; i < 2; i++, list = 1 - list)
        {
            if ((cu.MvDir & 1 << list) == 0) continue;
            int used = Frame.RefLists[list][cu.Ref[list]];
            if (scaling) mv = Scale(cu.Mv[list], Frame.Poc - Frame.Refs[reference].Poc, Frame.Poc - Frame.Refs[used].Poc);
            else if (used == reference) mv = cu.Mv[list];
            else continue;
            return true;
        }
        return false;
    }

    /// <summary>kvz_inter_get_mv_cand: the two predictors of the vector of a unit whose reference is known.</summary>
    private void GetMvCandidates(int x, int y, int width, int height, Span<Mv> two, in CuInfo cu, Lcu? lcu, int list)
    {
        Neighbours n = FindNeighbours(x, y, width, height, lcu);
        int reference = Frame.RefLists[list][cu.Ref[list]], count = 0;
        Mv mv = default;
        if (SpatialCandidate(n, n.A0, reference, list, false, ref mv) || SpatialCandidate(n, n.A1, reference, list, false, ref mv) ||
            SpatialCandidate(n, n.A0, reference, list, true, ref mv) || SpatialCandidate(n, n.A1, reference, list, true, ref mv)) two[count++] = mv;
        bool above = SpatialCandidate(n, n.B0, reference, list, false, ref mv) || SpatialCandidate(n, n.B1, reference, list, false, ref mv) ||
            SpatialCandidate(n, n.B2, reference, list, false, ref mv);
        if (above) two[count++] = mv;
        // Those above are only scaled if there is nothing to the left.
        bool search = n.A0 < 0 && n.A1 < 0 && (count != 2 || !above);
        if (search && (SpatialCandidate(n, n.B0, reference, list, true, ref mv) || SpatialCandidate(n, n.B1, reference, list, true, ref mv) ||
            SpatialCandidate(n, n.B2, reference, list, true, ref mv))) two[count++] = mv;
        if (count == 2 && two[0] == two[1]) count = 1;
        if (count < 2 && _cfg.Tmvp && Frame.Poc > 1 && Frame.Refs.Count > 0)
        {
            FindColocated(x, y, width, height, ref n);
            if (TemporalCandidate(reference, n, list, ref mv)) two[count++] = mv;
        }
        while (count < 2) two[count++] = default;
    }

    private static bool IsSameMotion(in Neighbours n, int a, int b)
    {
        if (b < 0) return false;
        ref CuInfo p = ref n.Cus[a], q = ref n.Cus[b];
        if (p.MvDir != q.MvDir) return false;
        for (int i = 0; i < 2; i++)
        {
            if ((p.MvDir & 1 << i) != 0 && (p.Mv[i] != q.Mv[i] || p.Ref[i] != q.Ref[i])) return false;
        }
        return true;
    }

    /// <summary>kvz_inter_get_merge_cand. Returns the number of candidates.</summary>
    private int GetMergeCandidates(int x, int y, int width, int height, bool useLeft, bool useAbove, Span<MergeCandidate> all, Lcu lcu)
    {
        int count = 0, maximum = _cfg.MaxMerge;
        Neighbours n = FindNeighbours(x, y, width, height, lcu);
        if (!useLeft) n.A1 = -1;
        if (!useAbove) n.B1 = -1;
        Add(n, n.A1, -1, -1, all, ref count, maximum);
        Add(n, n.B1, n.A1, -1, all, ref count, maximum);
        Add(n, n.B0, n.B1, -1, all, ref count, maximum);
        Add(n, n.A0, n.A1, -1, all, ref count, maximum);
        if (count < 4) Add(n, n.B2, n.A1, n.B1, all, ref count, maximum);

        bool two = Frame.SliceType == SliceType.B;
        if (_cfg.Tmvp && count < maximum && Frame.Refs.Count > 0)
        {
            FindColocated(x, y, width, height, ref n);
            ref MergeCandidate c = ref all[count];
            c = default;
            for (int list = 0; list < (two ? 2 : 1); list++)
            {
                Mv mv = default;
                if (!TemporalCandidate(Frame.RefLists[list][0], n, list, ref mv)) continue;
                c.Mv[list] = mv;
                c.Dir |= (byte)(1 << list);
            }
            if (c.Dir != 0) count++;
        }
        if (two && count < maximum) CombineCandidates(all, ref count, maximum);

        int references = Frame.Refs.Count;
        if (two)
        {
            int before = 0;
            for (int i = 0; i < Frame.Refs.Count; i++) before += Frame.Refs[i].Poc < Frame.Poc ? 1 : 0;
            references = Math.Min(before, references - before);
        }
        for (int zero = 0; count != maximum; zero++, count++)
        {
            ref MergeCandidate c = ref all[count];
            c = default;
            c.Ref[0] = c.Ref[1] = (byte)(zero >= references - 1 ? 0 : zero);
            c.Dir = (byte)(two ? 3 : 1);
        }
        return count;

        static void Add(in Neighbours n, int index, int other1, int other2, Span<MergeCandidate> all, ref int count, int maximum)
        {
            if (index < 0 || count >= maximum || IsSameMotion(n, index, other1) || IsSameMotion(n, index, other2)) return;
            ref CuInfo cu = ref n.Cus[index];
            ref MergeCandidate c = ref all[count++];
            (c.Mv, c.Ref, c.Dir) = (cu.Mv, cu.Ref, cu.MvDir);
        }
    }

    /// <summary>Combines the L0 part of a candidate with the L1 part of another one.</summary>
    private void CombineCandidates(Span<MergeCandidate> all, ref int count, int maximum)
    {
        ReadOnlySpan<byte> first = [0, 1, 0, 2, 1, 2, 0, 3, 1, 3, 2, 3], second = [1, 0, 2, 0, 2, 1, 3, 0, 3, 1, 3, 2];
        int given = count;
        for (int k = 0; k < given * (given - 1) && count != maximum; k++)
        {
            int i = first[k], j = second[k];
            if (i >= count || j >= count) break;
            ref MergeCandidate a = ref all[i], b = ref all[j];
            if ((a.Dir & 1) == 0 || (b.Dir & 2) == 0) continue;
            if (Frame.RefLists[0][a.Ref[0]] == Frame.RefLists[1][b.Ref[1]] && a.Mv[0] == b.Mv[1]) continue;
            ref MergeCandidate c = ref all[count++];
            c.Dir = 3;
            (c.Mv[0], c.Ref[0]) = (a.Mv[0], a.Ref[0]);
            (c.Mv[1], c.Ref[1]) = (b.Mv[1], b.Ref[1]);
        }
    }
}
