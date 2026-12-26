// Port of kvazaar src/sao.c, src/strategies/generic/sao-generic.c and the SAO parts of src/encoderstate.c (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Kvazaar;

internal enum SaoType : byte { None, Band, Edge }

/// <summary>Offsets of both chroma planes, or of luma in the first five.</summary>
[InlineArray(10)] internal struct SaoOffsets { private sbyte _first; }

/// <summary>Sample adaptive offset of a CTU, for luma or for both chroma planes.</summary>
internal struct SaoInfo
{
    public SaoType Type;
    public byte EdgeClass;
    public bool MergeLeft, MergeUp;
    public BytePair Band;
    /// <summary>Element 0 is not used by bands and 0 for edges; then the four bands or categories.</summary>
    public SaoOffsets Offsets;
}

internal sealed partial class CtuEncoder
{
    /// <summary>SAO and deblocking of a CTU end this many pixels before its right and bottom edges, because the rest needs the next CTU.</summary>
    private const int SaoDelay = 10, DeblockDelay = 8;
    private const int MaxSaoOffset = 7, SaoBufferStride = 96, SaoBufferStart = 11 * SaoBufferStride + 16;

    private readonly byte[] _saoBuffer = new byte[SaoBufferStride * 80];
    /// <summary>[plane * 20 + edge class * 5 + category].</summary>
    private readonly int[] _edgeSums = new int[2 * 4 * 5], _edgeCounts = new int[2 * 4 * 5];
    /// <summary>[plane * 32 + band].</summary>
    private readonly int[] _bandSums = new int[2 * 32], _bandCounts = new int[2 * 32];

    private static (int X, int Y) EdgeOffset(int edgeClass) => edgeClass switch { 0 => (-1, 0), 1 => (0, -1), 2 => (-1, -1), _ => (1, -1) };

    // ---- Pixels that later steps need before they change ----

    /// <summary>encoder_state_recdata_to_bufs: keeps the borders of a CTU before deblocking for intra prediction.</summary>
    private void SaveSearchBorders(LcuPosition lcu)
    {
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane == 0 ? 0 : 1;
            byte[] rec = PlaneOf(_rec, plane, out int offset, out int stride);
            int x = lcu.Px >> shift, y = lcu.Py >> shift, width = lcu.Width >> shift, height = lcu.Height >> shift;
            TileBorders b = Tile.SearchBorders;
            rec.AsSpan(offset + (y + height - 1) * stride + x, width).CopyTo(b.Rows[plane].AsSpan(x + lcu.Y * b.RowStride(plane)));
            CopyColumn(rec, offset + y * stride + x + width - 1, stride, b.Columns[plane], y + lcu.X * b.ColumnStride(plane), height);
        }
    }

    private static void CopyColumn(byte[] src, int s, int stride, byte[] dst, int d, int count)
    {
        Span<byte> column = dst.AsSpan(d, count);
        for (int i = 0; i < column.Length; i++, s += stride) column[i] = src[s];
    }

    /// <summary>encoder_state_recdata_before_sao_to_bufs: keeps the row and the column that SAO of the next CTUs reads.</summary>
    private void SaveSaoBorders(LcuPosition lcu)
    {
        TileBorders b = Tile.SaoBorders;
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane == 0 ? 0 : 1;
            byte[] rec = PlaneOf(_rec, plane, out int offset, out int stride);
            if (lcu.Below)
            {
                int x = lcu.Px, y = lcu.Py + 64 - SaoDelay - 1, length = lcu.Width - DeblockDelay;
                if (!lcu.Right) length += DeblockDelay;
                if (lcu.Left)
                {
                    x -= DeblockDelay;
                    length += DeblockDelay;
                }
                rec.AsSpan(offset + (y >> shift) * stride + (x >> shift), length >> shift).CopyTo(b.Rows[plane].AsSpan((x >> shift) + lcu.Y * b.RowStride(plane)));
            }
            if (lcu.Right)
            {
                int x = lcu.Px + 64 - SaoDelay - 1, y = lcu.Py, length = lcu.Height - DeblockDelay;
                if (!lcu.Below) length += DeblockDelay;
                if (lcu.Above)
                {
                    y -= DeblockDelay;
                    length += DeblockDelay;
                }
                CopyColumn(rec, offset + (y >> shift) * stride + (x >> shift), stride, b.Columns[plane], (y >> shift) + lcu.X * b.ColumnStride(plane), length >> shift);
            }
        }
    }

    // ---- Search ----

    /// <summary>kvz_sao_search_lcu.</summary>
    private void SearchSao(LcuPosition lcu)
    {
        int stride = Tile.WidthInLcu, index = lcu.Y * stride + lcu.X;
        SaoInfo[] luma = Tile.SaoLuma, chroma = Tile.SaoChroma;
        bool hasTop = lcu.Y != 0, hasLeft = lcu.X != 0;
        Span<int> costLuma = [int.MaxValue, 0, 0], costChroma = [int.MaxValue, 0, 0];
        // Wrapping additions, as in C.
        SaoInfo bestLuma = SearchSaoMode(lcu, 0, 1, luma, index, hasTop, hasLeft, costLuma);
        SaoInfo bestChroma = SearchSaoMode(lcu, 1, 2, chroma, index, hasTop, hasLeft, costChroma);
        int none = costLuma[0] + costChroma[0], left = costLuma[1] + costChroma[1], top = costLuma[2] + costChroma[2];
        if (hasTop && top <= none)
        {
            bestLuma = luma[index - stride];
            bestChroma = chroma[index - stride];
            (bestLuma.MergeUp, bestLuma.MergeLeft) = (true, false);
        }
        if (hasLeft && left <= none && (!bestLuma.MergeUp || left < top))
        {
            bestLuma = luma[index - 1];
            bestChroma = chroma[index - 1];
            (bestLuma.MergeUp, bestLuma.MergeLeft) = (false, true);
        }
        luma[index] = bestLuma;
        chroma[index] = bestChroma;
    }

    /// <summary>sao_search_best_mode for luma or for both chroma planes; the costs are those of the result, of merging left and of merging up.</summary>
    private SaoInfo SearchSaoMode(LcuPosition lcu, int plane, int planes, SaoInfo[] infos, int index, bool hasTop, bool hasLeft, Span<int> costs)
    {
        bool edges = (_cfg.Sao & SaoModes.Edge) != 0, bands = (_cfg.Sao & SaoModes.Band) != 0;
        for (int i = 0; i < planes; i++) GatherSaoStatistics(lcu, plane + i, i, edges, bands);

        double mergeBits = 0;
        if (hasLeft) _searchCabac.AddBits(Ctx.SaoMerge, 0, ref mergeBits);
        if (hasTop) _searchCabac.AddBits(Ctx.SaoMerge, 0, ref mergeBits);
        double onBits = mergeBits, offBits = mergeBits;
        _searchCabac.AddBits(Ctx.SaoType, 1, ref onBits);
        _searchCabac.AddBits(Ctx.SaoType, 0, ref offBits);
        onBits += 1.0;

        SaoInfo edge = default, band = default;
        edge.Type = SaoType.Edge;
        band.Type = SaoType.Band;
        int edgeCost = edges ? SearchEdges(planes, onBits, ref edge) : int.MaxValue;
        int bandCost = bands ? SearchBands(planes, onBits, ref band) : int.MaxValue;
        SaoInfo best = edgeCost <= bandCost ? edge : band;
        costs[0] = Math.Min(edgeCost, bandCost);
        int nothing = RateCost((float)offBits);
        if (costs[0] >= nothing)
        {
            best.Type = SaoType.None;
            costs[0] = nothing;
        }

        for (int i = 0; i < 2; i++)
        {
            if (!(i == 0 ? hasLeft : hasTop)) continue;
            double bits = 0;
            _searchCabac.AddBits(Ctx.SaoMerge, i == 0 ? 1 : 0, ref bits);
            if (i == 1) _searchCabac.AddBits(Ctx.SaoMerge, 1, ref bits);
            ref SaoInfo candidate = ref infos[i == 0 ? index - 1 : index - Tile.WidthInLcu];
            costs[i + 1] = RateCost((float)bits) + SaoDistortion(candidate, planes);
        }
        return best;
    }

    private int RateCost(float bits) => (int)(bits * S.Lambda + 0.5);

    /// <summary>The change of the squared error: for n pixels with the sum e of errors, an offset h gives n * h * h - 2 * h * e.</summary>
    private int SaoDistortion(in SaoInfo info, int planes)
    {
        int sum = 0;
        if (info.Type == SaoType.None) return 0;
        for (int plane = 0; plane < planes; plane++)
        {
            for (int i = 0; i < 4; i++)
            {
                int offset = info.Offsets[plane * 5 + i + 1];
                bool edge = info.Type == SaoType.Edge;
                int at = edge ? (plane * 4 + info.EdgeClass) * 5 + i + 1 : plane * 32 + info.Band[plane] + i;
                sum += (edge ? _edgeCounts : _bandCounts)[at] * offset * offset - 2 * offset * (edge ? _edgeSums : _bandSums)[at];
            }
        }
        return sum;
    }

    private int SearchEdges(int planes, double onBits, ref SaoInfo best)
    {
        int bestCost = int.MaxValue;
        for (int edgeClass = 0; edgeClass < 4; edgeClass++)
        {
            SaoInfo info = default;
            (info.Type, info.EdgeClass) = (SaoType.Edge, (byte)edgeClass);
            double bits = onBits;
            for (int plane = 0; plane < planes; plane++)
            {
                for (int category = 1; category < 5; category++)
                {
                    int at = (plane * 4 + edgeClass) * 5 + category, count = _edgeCounts[at], offset = 0;
                    if (count != 0) offset = Math.Clamp((_edgeSums[at] + (count >> 1)) / count, -MaxSaoOffset, MaxSaoOffset);
                    // Offsets that sharpen the edge cannot be coded.
                    offset = category <= 2 ? Math.Max(offset, 0) : Math.Min(offset, 0);
                    info.Offsets[plane * 5 + category] = (sbyte)offset;
                    offset = Math.Abs(offset);
                    bits += offset is 0 or MaxSaoOffset ? offset + 1 : offset + 2;
                }
            }
            int cost = SaoDistortion(info, planes) + RateCost((float)(bits + 2.0));
            if (cost >= bestCost) continue;
            bestCost = cost;
            best = info;
        }
        return bestCost;
    }

    private int SearchBands(int planes, double onBits, ref SaoInfo info)
    {
        Span<int> distortions = stackalloc int[32], offsets = stackalloc int[32];
        double bits = onBits;
        for (int plane = 0; plane < planes; plane++)
        {
            for (int band = 0; band < 32; band++)
            {
                int count = _bandCounts[plane * 32 + band], sum = _bandSums[plane * 32 + band], offset = 0;
                if (count != 0) offset = Math.Clamp((sum + (count >> 1)) / count, -MaxSaoOffset, MaxSaoOffset);
                // C tries all smaller offsets but forgets to update the best distortion, so that the last one it tries, 1 or -1, wins.
                offset = Math.Sign(offset);
                offsets[band] = offset;
                distortions[band] = count * offset * offset - 2 * offset * sum;
            }
            int best = int.MaxValue, position = 0;
            for (int band = 0; band < 28; band++)
            {
                int distortion = distortions[band] + distortions[band + 1] + distortions[band + 2] + distortions[band + 3];
                if (distortion < best) (best, position) = (distortion, band);
            }
            info.Band[plane] = (byte)position;
            for (int i = 0; i < 4; i++)
            {
                int offset = offsets[position + i];
                info.Offsets[plane * 5 + i + 1] = (sbyte)offset;
                bits += offset == 0 ? 1 : Math.Abs(offset) + 3;
            }
        }
        return SaoDistortion(info, planes) + RateCost((float)(bits + 5.0 * planes));
    }

    /// <summary>Counts and sums up the errors by edge category and band. The pixels at the border of the CTU have no edges.</summary>
    private void GatherSaoStatistics(LcuPosition lcu, int plane, int slot, bool edges, bool bands)
    {
        int shift = plane == 0 ? 0 : 1, width = lcu.Width >> shift, height = lcu.Height >> shift;
        byte[] rec = PlaneOf(_rec, plane, out int offset, out int stride), source = PlaneOf(_source, plane, out _, out _);
        offset += (lcu.Py >> shift) * stride + (lcu.Px >> shift);
        if (edges)
        {
            for (int i = 0; i < 4; i++)
            {
                (int dx, int dy) = EdgeOffset(i);
                GatherEdges(source, rec, offset, stride, width, height, dy * stride + dx, _edgeSums.AsSpan(slot * 20 + i * 5, 5), _edgeCounts.AsSpan(slot * 20 + i * 5, 5));
            }
        }
        if (bands) GatherBands(source, rec, offset, stride, width, height, _bandSums.AsSpan(slot * 32, 32), _bandCounts.AsSpan(slot * 32, 32));
    }

    private static void GatherBands(byte[] source, byte[] rec, int offset, int stride, int width, int height, Span<int> sums, Span<int> counts)
    {
        // The error in the upper half and the count in the lower one.
        Span<long> both = stackalloc long[32];
        both.Clear();
        for (int y = 0; y < height; y++, offset += stride)
        {
            ReadOnlySpan<byte> s = source.AsSpan(offset, width), r = rec.AsSpan(offset, width);
            for (int x = 0; x < s.Length && x < r.Length; x++) both[r[x] >> 3] += ((long)(s[x] - r[x]) << 32) + 1;
        }
        for (int i = 0; i < 32; i++)
        {
            counts[i] = (int)both[i];
            sums[i] = (int)(both[i] - counts[i] >> 32);
        }
    }

    private static void GatherEdges(byte[] source, byte[] rec, int offset, int stride, int width, int height, int neighbour, Span<int> sums, Span<int> counts)
    {
        sums.Clear();
        counts.Clear();
        // How often the pixel is above its neighbours minus how often it is below, as bytes.
        for (int y = 1; y < height - 1; y++)
        {
            int at = offset + y * stride + 1, end = at + width - 2;
            for (; at < end; at += 16)
            {
                Vector128<byte> c = Simd.Load16(rec, at), s = Simd.Load16(source, at);
                Vector128<sbyte> sign = EdgeSign(c, Simd.Load16(rec, at + neighbour), Simd.Load16(rec, at - neighbour));
                if (at + 16 > end)
                {
                    // Sixteen stands for no category.
                    sign = Vector128.ConditionalSelect(Vector128.LessThan(Ramp, Vector128.Create((byte)(end - at))).AsSByte(), sign, Vector128.Create((sbyte)16));
                }
                Count(sign, -2, s, c, ref sums[1], ref counts[1]);
                Count(sign, -1, s, c, ref sums[2], ref counts[2]);
                Count(sign, 1, s, c, ref sums[3], ref counts[3]);
                Count(sign, 2, s, c, ref sums[4], ref counts[4]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Count(Vector128<sbyte> sign, int value, Vector128<byte> s, Vector128<byte> c, ref int sum, ref int count)
        {
            Vector128<byte> mask = Vector128.Equals(sign, Vector128.Create((sbyte)value)).AsByte();
            count += BitOperations.PopCount(mask.ExtractMostSignificantBits());
            sum += Sum(s & mask) - Sum(c & mask);
        }
    }

    private static Vector128<byte> Ramp => Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum(Vector128<byte> v)
    {
        if (Sse2.IsSupported)
        {
            Vector128<int> s = Sse2.SumAbsoluteDifferences(v, Vector128<byte>.Zero).AsInt32();
            return s.ToScalar() + s.GetElement(2);
        }
        return Vector128.Sum(Vector128.WidenLower(v) + Vector128.WidenUpper(v));
    }

    /// <summary>sign(c - a) + sign(c - b).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<sbyte> EdgeSign(Vector128<byte> c, Vector128<byte> a, Vector128<byte> b)
    {
        Vector128<byte> below = Vector128.Min(c, a), belowB = Vector128.Min(c, b);
        // Equals gives -1: c > a is where a is the minimum and different.
        Vector128<sbyte> signA = (Vector128.Equals(below, a) - Vector128.Equals(below, c)).AsSByte(), signB = (Vector128.Equals(belowB, b) - Vector128.Equals(belowB, c)).AsSByte();
        return -(signA + signB);
    }

    // ---- Reconstruction ----

    /// <summary>
    /// encoder_sao_reconstruct: filters what has its final neighbours, which are this CTU and the last pixels of those above and to the left,
    /// without their last pixels at the right and bottom.
    /// </summary>
    private void ReconstructSao(LcuPosition lcu)
    {
        for (int plane = 0; plane < 3; plane++) ReconstructSao(lcu, plane);
    }

    private void ReconstructSao(LcuPosition lcu, int plane)
    {
        int shift = plane == 0 ? 0 : 1, delay = SaoDelay >> shift, px = lcu.Px >> shift, py = lcu.Py >> shift;
        int left = lcu.Left ? -delay : 0, top = lcu.Above ? -delay : 0;
        int right = (lcu.Width >> shift) - (lcu.Right ? delay : 0), bottom = (lcu.Height >> shift) - (lcu.Below ? delay : 0);
        int borderLeft = lcu.Left ? 1 : 0, borderRight = lcu.Right ? 1 : 0, borderTop = lcu.Above ? 1 : 0, borderBottom = lcu.Below ? 1 : 0;
        byte[] rec = PlaneOf(_rec, plane, out int offset, out int stride), buffer = _saoBuffer;
        TileBorders b = Tile.SaoBorders;
        SaoInfo[] infos = plane == 0 ? Tile.SaoLuma : Tile.SaoChroma;
        int index = lcu.Y * Tile.WidthInLcu + lcu.X;

        // Nothing to do without SAO in all four parts.
        if (infos[index].Type == SaoType.None && (!lcu.Left || infos[index - 1].Type == SaoType.None) &&
            (!lcu.Above || infos[index - Tile.WidthInLcu].Type == SaoType.None && (!lcu.Left || infos[index - Tile.WidthInLcu - 1].Type == SaoType.None))) return;

        int width = right - left, height = bottom - top;
        if (lcu.Above)
        {
            b.Rows[plane].AsSpan(px + left - borderLeft + (lcu.Y - 1) * b.RowStride(plane), width + borderLeft + borderRight)
                .CopyTo(buffer.AsSpan(SaoBufferStart + (top - 1) * SaoBufferStride + left - borderLeft));
        }
        if (lcu.Left)
        {
            ReadOnlySpan<byte> column = b.Columns[plane].AsSpan((lcu.X - 1) * b.ColumnStride(plane) + py + top - borderTop, height + borderTop + borderBottom);
            for (int i = 0, d = SaoBufferStart + (top - borderTop) * SaoBufferStride + left - 1; i < column.Length; i++, d += SaoBufferStride) buffer[d] = column[i];
        }
        Pixels.Copy(rec, offset + (py + top) * stride + px + left, stride, buffer, SaoBufferStart + top * SaoBufferStride + left, SaoBufferStride, width + borderRight, height + borderBottom);

        for (int i = 0; i < 4; i++)
        {
            int x = (i & 1) == 0 ? left : 0, y = i < 2 ? top : 0, w = (i & 1) == 0 ? -left : right, h = i < 2 ? -top : bottom;
            if (w == 0 || h == 0) continue;
            ref SaoInfo info = ref infos[index - ((i & 1) == 0 ? 1 : 0) - (i < 2 ? Tile.WidthInLcu : 0)];
            if (info.Type != SaoType.None) ApplySao(info, plane, SaoBufferStart + y * SaoBufferStride + x, rec, offset + (py + y) * stride + px + x, stride, px + x, py + y, w, h);
        }
    }

    /// <summary>kvz_sao_reconstruct: x and y are in pixels of the plane.</summary>
    private void ApplySao(in SaoInfo info, int plane, int from, byte[] rec, int to, int stride, int x, int y, int width, int height)
    {
        int shift = plane == 0 ? 0 : 1, first = plane == 2 ? 5 : 0, neighbour = 0;
        bool edge = info.Type == SaoType.Edge;
        Span<byte> table = stackalloc byte[16];
        table.Clear();
        if (edge)
        {
            (int dx, int dy) = EdgeOffset(info.EdgeClass);
            neighbour = dy * SaoBufferStride + dx;
            if (dx != 0)
            {
                if (x + width + 1 > Tile.Width >> shift) width--;
                if (x == 0)
                {
                    from++;
                    to++;
                    width--;
                }
            }
            if (dy != 0)
            {
                if (y + height + 1 > Tile.Height >> shift) height--;
                if (y == 0)
                {
                    from += SaoBufferStride;
                    to += stride;
                    height--;
                }
            }
            ReadOnlySpan<byte> categories = [1, 2, 0, 3, 4];
            for (int i = 0; i < 5; i++) table[i] = categories[i] == 0 ? (byte)0 : (byte)info.Offsets[first + categories[i]];
        }
        else
        {
            for (int i = 0; i < 4; i++) table[i] = (byte)info.Offsets[first + i + 1];
        }
        Vector128<byte> offsets = Vector128.Create<byte>(table), flip = Vector128.Create((byte)0x80), band = Vector128.Create(info.Band[plane == 2 ? 1 : 0]);
        byte[] buffer = _saoBuffer;
        Span<byte> tail = stackalloc byte[16];
        for (int row = 0; row < height; row++, from += SaoBufferStride, to += stride)
        {
            for (int i = 0; i < width; i += 16)
            {
                Vector128<byte> c = Simd.Load16(buffer, from + i), index = edge
                    ? (EdgeSign(c, Simd.Load16(buffer, from + i + neighbour), Simd.Load16(buffer, from + i - neighbour)) + Vector128.Create((sbyte)2)).AsByte()
                    : (c >>> 3) - band;
                // Indexes from 16 on give 0 with both kinds of shuffle once they are clamped to 15.
                Vector128<byte> v = Vector128.AddSaturate((c ^ flip).AsSByte(), Lookup(offsets, Vector128.Min(index, Vector128.Create((byte)15))).AsSByte()).AsByte() ^ flip;
                if (i + 16 <= width) Simd.Store16(rec, to + i, v);
                else
                {
                    v.CopyTo(tail);
                    tail[..(width - i)].CopyTo(rec.AsSpan(to + i));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Lookup(Vector128<byte> table, Vector128<byte> index) => Ssse3.IsSupported ? Ssse3.Shuffle(table, index) : Vector128.Shuffle(table, index);

    // ---- Syntax ----

    private void EncodeSao(ref Cabac c, LcuPosition lcu)
    {
        int index = lcu.Y * Tile.WidthInLcu + lcu.X;
        ref SaoInfo luma = ref Tile.SaoLuma[index];
        ref SaoInfo chroma = ref Tile.SaoChroma[index];
        if (lcu.X > 0) c.EncodeBin(Ctx.SaoMerge, luma.MergeLeft);
        if (lcu.Y > 0 && !luma.MergeLeft) c.EncodeBin(Ctx.SaoMerge, luma.MergeUp);
        if (luma.MergeLeft || luma.MergeUp) return;
        EncodeSaoPlane(ref c, luma, 0);
        EncodeSaoPlane(ref c, chroma, 1);
        EncodeSaoPlane(ref c, chroma, 2);
    }

    private static void EncodeSaoPlane(ref Cabac c, in SaoInfo info, int plane)
    {
        int first = plane == 2 ? 6 : 1;
        if (plane != 2)
        {
            c.EncodeBin(Ctx.SaoType, info.Type != SaoType.None);
            if (info.Type != SaoType.None) c.EncodeBypass(info.Type == SaoType.Edge);
        }
        if (info.Type == SaoType.None) return;
        for (int i = 0; i < 4; i++)
        {
            // Truncated unary with a maximum of 7.
            int size = Math.Abs((int)info.Offsets[first + i]);
            for (int n = 0; n < size; n++) c.EncodeBypass(true);
            if (size < MaxSaoOffset) c.EncodeBypass(false);
        }
        if (info.Type == SaoType.Band)
        {
            for (int i = 0; i < 4; i++)
            {
                if (info.Offsets[first + i] != 0) c.EncodeBypass(info.Offsets[first + i] < 0);
            }
            c.EncodeBypass(info.Band[plane == 2 ? 1 : 0], 5);
        }
        else if (plane != 2) c.EncodeBypass(info.EdgeClass, 2);
    }
}
