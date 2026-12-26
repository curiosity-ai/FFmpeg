// Port of the calls of mask_edges in libavcodec/vp9block.c and of libavcodec/vp9lpf.c (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    /// <summary>Filter levels of the 8x8 blocks of a superblock row, 64 per superblock.</summary>
    private byte[] _lfLevel = [];
    /// <summary>Per superblock [plane type 2][column or row edges 2][row 8][16, 8, 4 wide, inner 4 wide].</summary>
    private byte[] _lfMask = [];
    /// <summary>First superblock of the row in these arrays, which only hold several rows with slice threads.</summary>
    private int _lfBase;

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
        Vp9LoopFilter.MaskEdges(mask[..64], 0, 0, row7, col7, w, h, 0, 0, _tx, skipInter);
        if ((_h.SsH | _h.SsV) != 0)
            Vp9LoopFilter.MaskEdges(mask[64..], _h.SsH, _h.SsV, row7, col7, w, h,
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
            _lf.FilterCols<P>(col, ssH, ssV, level, m[..32], _buf[p], d, _stride[p]);
            _lf.FilterRows<P>(row, ssH, ssV, level, m[32..], _buf[p], d, _stride[p]);
        }
    }
}
