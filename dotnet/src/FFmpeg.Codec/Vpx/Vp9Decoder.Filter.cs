// Port of mask_edges in libavcodec/vp9block.c and of libavcodec/vp9lpf.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    /// <summary>Filter levels of the 8x8 blocks of a superblock row, 64 per superblock.</summary>
    private byte[] _lfLevel = [];
    /// <summary>Per superblock [plane type 2][column or row edges 2][row 8][16, 8, 4 wide, inner 4 wide].</summary>
    private byte[] _lfMask = [];
    /// <summary>First superblock of the row in these arrays, which only hold several rows with slice threads.</summary>
    private int _lfBase;

    private static void MaskEdges(Span<byte> mask, int ssH, int ssV, int row7, int col7, int w, int h, int colEnd, int rowEnd, int tx, bool skipInter)
    {
        // For chroma two subsampled blocks are filtered at once with the mode of the top left one, so the odd parts of blocks below
        // 16x16 are ignored.
        if (tx == 0 && (ssV | ssH) != 0)
        {
            if (h == ssV)
            {
                if ((row7 & 1) != 0) return;
                if (rowEnd == 0) h++;
            }
            if (w == ssH)
            {
                if ((col7 & 1) != 0) return;
                if (colEnd == 0) w++;
            }
        }
        var cols = mask[..32];
        var rows = mask.Slice(32, 32);
        int wideCol = ssH != 0 ? 0x01 : 0x11, wideRow = ssV != 0 ? 0x07 : 0x03;
        int t = 1 << col7, mCol = (t << w) - t;
        if (tx == 0 && !skipInter)
        {
            // 8 wide filters on 32 sample edges, else 4 wide ones
            int m8 = mCol & wideCol, m4 = mCol - m8;
            for (int y = row7; y < h + row7; y++)
            {
                int id = (y & wideRow) == 0 ? 1 : 2;
                cols[4 * y + 1] |= (byte)m8;
                cols[4 * y + 2] |= (byte)m4;
                // if the odd column at the right edge is not filtered, odd rows are not either (libvpx)
                rows[4 * y + id] |= (byte)((ssH & ssV) != 0 && (colEnd & 1) != 0 && (y & 1) != 0 ? (t << (w - 1)) - t : mCol);
                if (ssH == 0) cols[4 * y + 3] |= (byte)mCol;
                if (ssV == 0) rows[4 * y + 3] |= (byte)(ssH != 0 && (colEnd & 1) != 0 ? (t << (w - 1)) - t : mCol);
            }
        }
        else if (!skipInter)
        {
            ReadOnlySpan<byte> masks = [0xff, 0x55, 0x11, 0x01];
            int id = tx == 1 ? 1 : 0, l2 = tx + ssH - 1, mRow = mCol & masks[l2];
            // at odd chroma edges the 8 wide filter is used to stay inside of the picture
            if (ssH != 0 && tx > 1 && (w ^ (w - 1)) == 1)
            {
                int m16 = ((t << (w - 1)) - t) & masks[l2], m8 = mRow - m16;
                for (int y = row7; y < h + row7; y++)
                {
                    cols[4 * y] |= (byte)m16;
                    cols[4 * y + 1] |= (byte)m8;
                }
            }
            else
                for (int y = row7; y < h + row7; y++) cols[4 * y + id] |= (byte)mRow;

            int step = 1 << (tx + ssV - 1);
            if (ssV != 0 && tx > 1 && (h ^ (h - 1)) == 1)
            {
                int y = row7;
                for (; y < h + row7 - 1; y += step) rows[4 * y] |= (byte)mCol;
                if (y - row7 == h - 1) rows[4 * y + 1] |= (byte)mCol;
            }
            else
                for (int y = row7; y < h + row7; y += step) rows[4 * y + id] |= (byte)mCol;
        }
        else if (tx != 0)
        {
            rows[4 * row7 + (tx == 1 || h == ssV ? 1 : 0)] |= (byte)mCol;
            int id = tx == 1 || w == ssH ? 1 : 0;
            for (int y = row7; y < h + row7; y++) cols[4 * y + id] |= (byte)t;
        }
        else
        {
            int t8 = t & wideCol, t4 = t - t8;
            for (int y = row7; y < h + row7; y++)
            {
                cols[4 * y + 2] |= (byte)t4;
                cols[4 * y + 1] |= (byte)t8;
            }
            rows[4 * row7 + ((row7 & wideRow) == 0 ? 1 : 2)] |= (byte)mCol;
        }
    }

    private void SetFilterMasks()
    {
        int lvl = _h.LfLevel[_segId * 8 + (_isIntra ? 0 : _ref0 + 1) * 2 + (_mode[3] != ZeroMv ? 1 : 0)];
        if (lvl == 0) return;
        int sb = _lfBase + (_col >> 3), col7 = _col & 7, row7 = _row & 7;
        int w = Math.Min(_cols - _col, _w4), h = Math.Min(_rows - _row, _h4);
        bool skipInter = !_isIntra && _skip;
        var level = _lfLevel.AsSpan(sb * 64 + row7 * 8 + col7);
        for (int y = 0; y < _h4; y++) Simd.Fill(level.Slice(8 * y, _w4), (byte)lvl);
        var mask = _lfMask.AsSpan(sb * 128, 128);
        MaskEdges(mask[..64], 0, 0, row7, col7, w, h, 0, 0, _tx, skipInter);
        if ((_h.SsH | _h.SsV) != 0)
            MaskEdges(mask[64..], _h.SsH, _h.SsV, row7, col7, w, h,
                (_cols & 1) != 0 && _col + _w4 >= _cols ? _cols & 7 : 0,
                (_rows & 1) != 0 && _row + _h4 >= _rows ? _rows & 7 : 0, _uvTx, skipInter);
    }

    /// <summary>ff_vp9_loopfilter_sb.</summary>
    private void FilterSb<P>(int row, int col) where P : struct, IPixel
    {
        int sb = _lfBase + (col >> 3);
        var level = _lfLevel.AsSpan(sb * 64, 64);
        var mask = _lfMask.AsSpan(sb * 128, 128);
        for (int p = 0; p < 3; p++)
        {
            int ssH = p == 0 ? 0 : _h.SsH, ssV = p == 0 ? 0 : _h.SsV;
            var m = mask.Slice((ssH | ssV) * 64, 64);
            int d = _origin[p] + (row * 8 >> ssV) * _stride[p] + (col * 8 >> ssH) * P.Size;
            FilterCols<P>(col, ssH, ssV, level, m[..32], _buf[p], d, _stride[p]);
            FilterRows<P>(row, ssH, ssV, level, m[32..], _buf[p], d, _stride[p]);
        }
    }

    /// <summary>Filter for the first half of an edge.</summary>
    private static int Kind(int m16, int m8, int any, int x) =>
        (any & x) == 0 ? Vp9LoopFilter.None : (m16 & x) != 0 ? Vp9LoopFilter.Wide16 : (m8 & x) != 0 ? Vp9LoopFilter.Wide8 : Vp9LoopFilter.Wide4;

    /// <summary>Filter for the second half. The widest one is only used if the first half has it too, and excludes others then.</summary>
    private static int SecondKind(int first, int m16, int m8, int any, int x) => first == Vp9LoopFilter.Wide16
        ? (m16 & x) != 0 ? Vp9LoopFilter.Wide16 : Vp9LoopFilter.None
        : (any & x) == 0 ? Vp9LoopFilter.None : (m8 & x) != 0 ? Vp9LoopFilter.Wide8 : Vp9LoopFilter.Wide4;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FilterCols<P>(int col, int ssH, int ssV, ReadOnlySpan<byte> level, ReadOnlySpan<byte> mask, byte[] a, int d, int stride) where P : struct, IPixel
    {
        for (int y = 0; y < 8; y += 2 << ssV, d += 16 * stride)
        {
            var ma = mask.Slice(4 * y, 4);
            var mb = mask.Slice(4 * (y + 1 + ssV), 4);
            int anyA = ma[0] | ma[1] | ma[2], anyB = mb[1] | mb[2], innerA = ma[3], innerB = mb[3], all = anyA | anyB | innerA | innerB;
            int la = 8 * y, lb = 8 * (y + 1 + ssV);
            for (; all != 0; all &= all - 1)
            {
                int i = BitOperations.TrailingZeroCount(all), x = 1 << i;
                int o = d + (8 * i >> ssH) * P.Size, l = i >> ssH << ssH;
                if (((anyA | anyB) & x) != 0 && (col != 0 || x > 1))
                {
                    int kind = Kind(ma[0], ma[1], anyA, x);
                    _lf.Columns<P>(a, o, stride, kind, level[la + l], SecondKind(kind, mb[0], mb[1], anyB, x), level[lb + l]);
                }
                if (ssH == 0 && ((innerA | innerB) & x) != 0)
                    _lf.Columns<P>(a, o + 4 * P.Size, stride, Kind(0, 0, innerA, x), level[la + l], Kind(0, 0, innerB, x), level[lb + l]);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FilterRows<P>(int row, int ssH, int ssV, ReadOnlySpan<byte> level, ReadOnlySpan<byte> mask, byte[] a, int d, int stride) where P : struct, IPixel
    {
        for (int y = 0; y < 8; y++, d += 8 * stride >> ssV)
        {
            var m = mask.Slice(4 * y, 4);
            int any = m[0] | m[1] | m[2], inner = m[3], all = any | inner;
            int l = 8 * (y >> ssV << ssV), step = 1 + ssH;
            // two blocks at a time
            for (all = (all | all >> step) & (ssH == 0 ? 0x55 : 0x11); all != 0; all &= all - 1)
            {
                int i = BitOperations.TrailingZeroCount(all), x = 1 << i;
                int x2 = x << step, o = d + (8 * i >> ssH) * P.Size;
                if ((row | y) != 0 && (any & (x | x2)) != 0)
                {
                    int kind = Kind(m[0], m[1], any, x);
                    _lf.Rows<P>(a, o, stride, kind, level[l + i], SecondKind(kind, m[0], m[1], any, x2), level[l + i + step]);
                }
                if (ssV == 0 && (inner & (x | x2)) != 0)
                    _lf.Rows<P>(a, o + 4 * stride, stride, Kind(0, 0, inner, x), level[l + i], Kind(0, 0, inner, x2), level[l + i + step]);
            }
        }
    }
}
