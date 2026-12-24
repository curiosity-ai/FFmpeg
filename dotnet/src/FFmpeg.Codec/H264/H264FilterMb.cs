// Port of h264_filter_mb_fast_internal in libavcodec/h264_loopfilter.c and of libavcodec/x86/h264_deblock.asm, h264_loop_filter_strength (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

/// <summary>
/// Deblocking of a macroblock. The filter strengths of all edges are found at once as bit masks with one bit per 4x4 block in raster
/// order; only the edges between a frame and a field macroblock (MBAFF) are special.
/// </summary>
internal sealed partial class H264Slice
{
    /// <summary>First column and first row of the block masks.</summary>
    private const uint Column = 0x1111, Row = 0xF;

    /// <summary>The macroblock being filtered: plane positions and strides.</summary>
    private int _lfY, _lfCb, _lfCr, _lfLs, _lfUvls;

    /// <summary>The motion vectors of a macroblock in one list, and of the blocks to the left of and above each of its blocks.</summary>
    private struct MotionRows
    {
        public Vector256<short> Lo, Hi;
    }

    /// <summary>A value of two bits per block, strength 1 to 3, spread over the four bytes of an edge.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint RowStrength(uint two, uint one) => (((two & Row) * 0x204081 & 0x01010101) << 1) + ((one & Row) * 0x204081 & 0x01010101);

    /// <summary>Gathers the bits of the first column in the lowest four.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ColumnToRow(uint m) => (m & Column) * 0x1248 >> 12 & Row;

    private void FilterMb<P>(int mbType, int qp) where P : struct, IPixel
    {
        int xy = MbXy, topType = _topType, leftType = _leftType0;
        // strength of the inner edges and of those to inter macroblocks: 2 where "two" is set, 1 where "one" is
        uint twoV, twoH, oneV, oneH;
        bool dct8 = (mbType & Mb.Dct8x8) != 0, mixedTop = _frameMbaff && topType != 0 && ((mbType ^ topType) & Mb.Interlaced) != 0;
        if (_frameMbaff && leftType != 0 && ((mbType ^ leftType) & Mb.Interlaced) != 0)
        {
            FilterMbaffLeft<P>(mbType, qp, CodedBlocks(xy, mbType));
            leftType = 0;
        }
        if ((mbType & Mb.Intra) != 0) twoV = twoH = oneV = oneH = 0xFFFF;
        else
        {
            // C treats an 8x8 transform macroblock with the first three cbp bits set as fully coded
            if (dct8 && !_frameMbaff && _chromaIdc < 2 && !_pps.ChromaQpDiff && (_cbpTab[xy] & 7) == 7)
            {
                twoV = twoH = 0xFFFF;
                oneV = oneH = 0;
            }
            else
            {
                CodedEdges(mbType, out twoV, out twoH);
                MotionEdges(mbType, out oneV, out oneH);
                oneV &= ~twoV;
                if (mixedTop) oneH |= Row;
                oneH &= ~twoH;
            }
            // edges to unavailable macroblocks are left alone
            uint keepV = leftType != 0 ? 0xFFFF : ~Column, keepH = topType != 0 ? 0xFFFF : ~Row;
            if ((((twoV | oneV) & keepV) | ((twoH | oneH) & keepH) | (uint)((leftType | topType) & Mb.Intra)) == 0) return;
        }

        bool frame = PictureStructure == Pict.Frame;
        if (leftType != 0)
        {
            uint bs;
            if (((mbType | leftType) & Mb.Intra) != 0) bs = !frame || _frameMbaff || ((mbType | leftType) & Mb.Interlaced) == 0 ? 0x04040404u : 0x03030303u;
            else bs = RowStrength(ColumnToRow(twoV), ColumnToRow(oneV));
            if (bs != 0)
            {
                int q = _qscaleTab[xy - 1];
                FilterColumn<P>(0, bs, (qp + q + 1) >> 1, (ChromaQp0 + ChromaQp(_pps, 0, q) + 1) >> 1, (ChromaQp1 + ChromaQp(_pps, 1, q) + 1) >> 1);
            }
        }
        // only every other edge is one of the 8x8 transform
        uint inner = dct8 ? Column << 2 : 0xEEEE;
        if (((twoV | oneV) & inner) != 0)
        {
            for (int e = 1; e < 4; e++)
            {
                uint two = twoV >> e & Column, one = oneV >> e & Column;
                if ((two | one) == 0 || (dct8 && e != 2)) continue;
                FilterColumn<P>(e, RowStrength(ColumnToRow(two), ColumnToRow(one)), qp, ChromaQp0, ChromaQp1);
            }
        }
        if (mixedTop && (MbY & 1) == 0 && (topType & Mb.Interlaced) != 0) FilterTopFields<P>(mbType, qp, CodedBlocks(xy, mbType) & Row);
        else if (topType != 0)
        {
            uint bs;
            if (((mbType | topType) & Mb.Intra) != 0) bs = frame && ((mbType | topType) & Mb.Interlaced) == 0 ? 0x04040404u : 0x03030303u;
            else bs = RowStrength(twoH, oneH);
            if (bs != 0)
            {
                int q = _qscaleTab[_topMbXy];
                FilterRow<P>(0, bs, (qp + q + 1) >> 1, (ChromaQp0 + ChromaQp(_pps, 0, q) + 1) >> 1, (ChromaQp1 + ChromaQp(_pps, 1, q) + 1) >> 1, true);
            }
        }
        // in 4:2:2 the odd edges are chroma edges, too
        if (_chromaIdc == 2) dct8 = false;
        inner = dct8 ? Row << 8 : 0xFFF0;
        if (((twoH | oneH) & inner) == 0) return;
        bool dct = (mbType & Mb.Dct8x8) != 0;
        for (int e = 1; e < 4; e++)
        {
            uint two = twoH >> (4 * e) & Row, one = oneH >> (4 * e) & Row;
            if ((two | one) == 0 || (dct8 && e != 2)) continue;
            FilterRow<P>(e, RowStrength(two, one), qp, ChromaQp0, ChromaQp1, !dct || e == 2);
        }
    }

    /// <summary>One bit for every block that has coefficients.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint CodedBlocks(int xy, int type)
    {
        // CAVLC stores the coefficients of 8x8 blocks per 4x4 block; the filter needs them per 8x8 block
        if ((type & Mb.Dct8x8) != 0 && !_pps.Cabac) return CodedQuarters(_cbpTab[xy]);
        return ~Vector128.Equals(Simd.Load16(_nnzTab, xy * 48), Vector128<byte>.Zero).ExtractMostSignificantBits() & 0xFFFF;
    }

    /// <summary>Marks the edges with coefficients on either side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CodedEdges(int mbType, out uint left, out uint above)
    {
        uint cur = CodedBlocks(MbXy, mbType), l = CodedBlocks(_leftXy0, _leftType0), t = CodedBlocks(_topMbXy, _topType);
        left = cur | (cur << 1 & 0xEEEE) | (l >> 3 & Column);
        above = cur | (cur << 4 & 0xFFF0) | t >> 12;
    }

    private static uint CodedQuarters(int cbp) =>
        ((uint)cbp >> 12 & 1) * 0x33 | ((uint)cbp >> 13 & 1) * 0xCC | ((uint)cbp >> 14 & 1) * 0x3300 | ((uint)cbp >> 15 & 1) * 0xCC00;

    /// <summary>
    /// The reference pictures of the four 8x8 blocks of the macroblock, of the two next to its upper edge and of the two next to its left
    /// edge, a byte each; 0xFF for none.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector128<byte> FilterReferences(int mbType, int list, sbyte[] rf)
    {
        int[] map = _ctx.Ref2Frm;
        int field = list * 64 + (_frameMbaff && MbField ? 20 : 2);
        ulong refs = ulong.MaxValue;
        if (Mb.UsesList(mbType, list))
        {
            int m = (SliceNum & 31) * 128 + field;
            var r = rf.AsSpan(4 * MbXy, 4);
            refs = refs << 32 | (byte)map[m + r[0]] | (uint)(byte)map[m + r[1]] << 8 | (uint)(byte)map[m + r[2]] << 16 | (uint)(byte)map[m + r[3]] << 24;
        }
        if (Mb.UsesList(_topType, list))
        {
            int m = (_sliceTab[_topMbXy] & 31) * 128 + field;
            var r = rf.AsSpan(4 * _topMbXy, 4);
            refs = refs & ~0xFFFF_0000_0000UL | (ulong)(byte)map[m + r[2]] << 32 | (ulong)(byte)map[m + r[3]] << 40;
        }
        if (Mb.UsesList(_leftType0, list))
        {
            int m = (_sliceTab[_leftXy0] & 31) * 128 + field;
            var r = rf.AsSpan(4 * _leftXy0, 4);
            refs = refs & 0xFFFF_FFFF_FFFFUL | (ulong)(byte)map[m + r[1]] << 48 | (ulong)(byte)map[m + r[3]] << 56;
        }
        return Vector128.CreateScalar(refs).AsByte();
    }

    /// <summary>Loads the vectors of the macroblock (two rows each) and those of the neighbours of its blocks; zero for blocks that do not use the list.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LoadMotion(int mbType, int list, int[] mv, out MotionRows cur, out MotionRows left, out MotionRows above)
    {
        int bs = _bStride, p = 4 * MbX + 4 * MbY * bs;
        Vector128<int> r0 = default, r1 = default, r2 = default, r3 = default, t = default;
        bool own = Mb.UsesList(mbType, list);
        if (own)
        {
            var m = mv.AsSpan(p, 3 * bs + 4);
            r0 = Vector128.Create(m);
            r1 = Vector128.Create(m.Slice(bs));
            r2 = Vector128.Create(m.Slice(2 * bs));
            r3 = Vector128.Create(m.Slice(3 * bs));
        }
        if (Mb.UsesList(_topType, list)) t = Vector128.Create(new ReadOnlySpan<int>(mv, _mb2b[_topMbXy] + 3 * bs, 4));
        var lo = Vector256.Create(r0, r1);
        var hi = Vector256.Create(r2, r3);
        cur.Lo = lo.AsInt16();
        cur.Hi = hi.AsInt16();
        above.Lo = Vector256.Create(t, r0).AsInt16();
        above.Hi = Vector256.Create(r1, r2).AsInt16();
        if (Mb.UsesList(_leftType0, list))
        {
            var m = mv.AsSpan(p - 1, 3 * bs + 4);
            lo = Vector256.Create(Vector128.Create(m), Vector128.Create(m.Slice(bs)));
            hi = Vector256.Create(Vector128.Create(m.Slice(2 * bs)), Vector128.Create(m.Slice(3 * bs)));
            if (!own)
            {
                var first = Vector256.Create(-1, 0, 0, 0, -1, 0, 0, 0);
                lo &= first;
                hi &= first;
            }
            left.Lo = lo.AsInt16();
            left.Hi = hi.AsInt16();
        }
        else
        {
            left.Lo = FirstZero(lo);
            left.Hi = FirstZero(hi);
        }
    }

    /// <summary>Moves the vectors of two rows one block to the right.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> FirstZero(Vector256<int> v) =>
        (Vector256.Shuffle(v, Vector256.Create(0, 0, 1, 2, 4, 4, 5, 6)) & Vector256.Create(0, -1, -1, -1, 0, -1, -1, -1)).AsInt16();

    /// <summary>Not zero for the vectors that differ by <paramref name="limit"/> (four quarter samples, or two lines of a field) or more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Far(Vector256<short> a, Vector256<short> b, Vector256<ushort> limit) =>
        Vector256.Equals(Vector256.Min(Vector256.Abs(Vector256.SubtractSaturate(a, b)).AsUInt16(), limit), limit);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BlockMask(Vector256<ushort> lo, Vector256<ushort> hi) =>
        ~(Vector256.Equals(lo.AsInt32(), Vector256<int>.Zero).ExtractMostSignificantBits() | Vector256.Equals(hi.AsInt32(), Vector256<int>.Zero).ExtractMostSignificantBits() << 8) & 0xFFFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Differ(Vector128<byte> a, Vector128<byte> b) => ~Vector128.Equals(a, b).ExtractMostSignificantBits() & 0xFFFF;

    /// <summary>Marks the edges between blocks with different references or distant motion vectors.</summary>
    private void MotionEdges(int mbType, out uint left, out uint above)
    {
        var limit = Vector256.Create((mbType & Mb.Interlaced) != 0 ? 4u | 2u << 16 : 4u | 4u << 16).AsUInt16();
        Vector128<byte> own = Vector128.Create((byte)0, 0, 1, 1, 0, 0, 1, 1, 2, 2, 3, 3, 2, 2, 3, 3);
        Vector128<byte> toLeft = Vector128.Create((byte)6, 0, 0, 1, 6, 0, 0, 1, 7, 2, 2, 3, 7, 2, 2, 3);
        Vector128<byte> toAbove = Vector128.Create((byte)4, 4, 5, 5, 0, 0, 1, 1, 0, 0, 1, 1, 2, 2, 3, 3);

        LoadMotion(mbType, 0, _mv0, out var c0, out var l0, out var a0);
        var refs = FilterReferences(mbType, 0, _ref0);
        Vector128<byte> rc0 = Vector128.Shuffle(refs, own), rl0 = Vector128.Shuffle(refs, toLeft), ra0 = Vector128.Shuffle(refs, toAbove);
        Vector256<ushort> leftLo = Far(c0.Lo, l0.Lo, limit), leftHi = Far(c0.Hi, l0.Hi, limit), aboveLo = Far(c0.Lo, a0.Lo, limit), aboveHi = Far(c0.Hi, a0.Hi, limit);
        if (ListCount != 2)
        {
            left = Differ(rc0, rl0) | BlockMask(leftLo, leftHi);
            above = Differ(rc0, ra0) | BlockMask(aboveLo, aboveHi);
            return;
        }

        LoadMotion(mbType, 1, _mv1, out var c1, out var l1, out var a1);
        refs = FilterReferences(mbType, 1, _ref1);
        Vector128<byte> rc1 = Vector128.Shuffle(refs, own), rl1 = Vector128.Shuffle(refs, toLeft), ra1 = Vector128.Shuffle(refs, toAbove);
        left = Differ(rc0, rl0) | Differ(rc1, rl1) | BlockMask(leftLo | Far(c1.Lo, l1.Lo, limit), leftHi | Far(c1.Hi, l1.Hi, limit));
        above = Differ(rc0, ra0) | Differ(rc1, ra1) | BlockMask(aboveLo | Far(c1.Lo, a1.Lo, limit), aboveHi | Far(c1.Hi, a1.Hi, limit));
        // the two predictions may also match crosswise
        if (left != 0)
            left &= Differ(rc0, rl1) | Differ(rc1, rl0) | BlockMask(Far(c0.Lo, l1.Lo, limit) | Far(c1.Lo, l0.Lo, limit), Far(c0.Hi, l1.Hi, limit) | Far(c1.Hi, l0.Hi, limit));
        if (above != 0)
            above &= Differ(rc0, ra1) | Differ(rc1, ra0) | BlockMask(Far(c0.Lo, a1.Lo, limit) | Far(c1.Lo, a0.Lo, limit), Far(c0.Hi, a1.Hi, limit) | Far(c1.Hi, a0.Hi, limit));
    }

    /// <summary>Filters a vertical edge in all planes.</summary>
    private void FilterColumn<P>(int edge, uint bs, int qp, int qpCb, int qpCr) where P : struct, IPixel
    {
        int s = P.Size, uvls = _lfUvls;
        EdgeLuma<P>(_y, _lfY + 4 * edge * s, s, _lfLs, bs, qp);
        if (_chromaIdc == 3)
        {
            EdgeLuma<P>(_cb, _lfCb + 4 * edge * s, s, uvls, bs, qpCb);
            EdgeLuma<P>(_cr, _lfCr + 4 * edge * s, s, uvls, bs, qpCr);
        }
        else if (_chromaIdc != 0 && (edge & 1) == 0)
            EdgeChroma<P>(_lfCb + 2 * edge * s, _lfCr + 2 * edge * s, s, uvls, _chromaIdc == 2 ? 4 : 2, bs, qpCb, qpCr);
    }

    /// <summary>Filters a horizontal edge in all planes, or only in the chroma planes.</summary>
    private void FilterRow<P>(int edge, uint bs, int qp, int qpCb, int qpCr, bool luma) where P : struct, IPixel
    {
        int s = P.Size, uvls = _lfUvls;
        if (luma) EdgeLuma<P>(_y, _lfY + 4 * edge * _lfLs, _lfLs, s, bs, qp);
        if (_chromaIdc == 3)
        {
            EdgeLuma<P>(_cb, _lfCb + 4 * edge * uvls, uvls, s, bs, qpCb);
            EdgeLuma<P>(_cr, _lfCr + 4 * edge * uvls, uvls, s, bs, qpCr);
        }
        else if (_chromaIdc == 2 || (_chromaIdc == 1 && (edge & 1) == 0))
        {
            int step = (_chromaIdc == 2 ? 4 : 2) * edge * uvls;
            EdgeChroma<P>(_lfCb + step, _lfCr + step, uvls, s, 2, bs, qpCb, qpCr);
        }
    }
}
