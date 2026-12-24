// Port of the slice threading of libavcodec/vp9.c (decode_tiles_mt, loopfilter_proc) (LGPL-2.1-or-later).
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.Threading;
using FFmpeg.Util;

namespace FFmpeg.Codec.Vpx;

// With -thread_type slice the tile columns of a frame are decoded at the same time. C leaves the loop filter to the main thread;
// here each of its rows is one more job, which starts when all columns have passed the row and stays behind the row above.
internal sealed partial class Vp9Decoder : ISliceWork
{
    private SliceThreads? _sliceThreads;
    /// <summary>One per thread, with contexts, counters and scratch memory of its own; everything else belongs to this decoder.</summary>
    private Vp9Decoder[] _sliceDecoders = [];
    private RowProgress[] _colProgress = [], _filterProgress = [];

    /// <summary>A decoder for the blocks of <paramref name="main"/>.</summary>
    private Vp9Decoder(Vp9Decoder main) : base(main.Par, new CodecOptions())
    {
        (_prob, _coefProb, _intraPred, _tileRac) = (main._prob, main._coefProb, main._intraPred, main._tileRac);
        (_buf, _origin, _stride, _refPlane) = (main._buf, main._origin, main._stride, main._refPlane);
        (_scaleX, _scaleY, _stepX, _stepY) = (main._scaleX, main._scaleY, main._stepX, main._stepY);
        _aboveUvNnz = main._aboveUvNnz;
    }

    private void StartSlices(int count)
    {
        _sliceThreads = new(count);
        _sliceDecoders = new Vp9Decoder[count];
        for (int i = 0; i < count; i++) _sliceDecoders[i] = new(this);
    }

    private static void GrowProgress(ref RowProgress[] p, int n)
    {
        int old = p.Length;
        if (old < n) Array.Resize(ref p, n);
        for (int i = old; i < n; i++) p[i] = new();
        for (int i = 0; i < n; i++) p[i].Reset(0);
    }

    /// <summary>Takes over the state of the frame.</summary>
    private void TakeFrame(Vp9Decoder main)
    {
        _h = main._h;
        (_cur, _refSegMap, _refMvPair, _intraFrame) = (main._cur, main._refSegMap, main._refMvPair, main._intraFrame);
        (_w, _h2, _cols, _rows, _sbCols, _sbRows, _size) = (main._w, main._h2, main._cols, main._rows, main._sbCols, main._sbRows, main._size);
        (_abovePartition, _aboveMode, _aboveYNnz, _aboveSkip, _aboveTxfm) = (main._abovePartition, main._aboveMode, main._aboveYNnz, main._aboveSkip, main._aboveTxfm);
        (_aboveSegPred, _aboveIntra, _aboveComp, _aboveRef, _aboveFilter) = (main._aboveSegPred, main._aboveIntra, main._aboveComp, main._aboveRef, main._aboveFilter);
        (_aboveMv, _lfLevel, _lfMask) = (main._aboveMv, main._lfLevel, main._lfMask);
        _badReference = false;
        _counts.AsSpan().Clear();
        SetSharpness();
    }

    /// <summary>
    /// False if a tile is damaged. The frame must then be decoded again without threads, which stops at the first error: motion
    /// vectors and segment numbers of a broken frame are used for the next one.
    /// </summary>
    private bool TryDecodeTiles()
    {
        int cols = 1 << _h.Log2TileCols;
        GrowProgress(ref _colProgress, cols);
        GrowProgress(ref _filterProgress, _sbRows);
        if (_lfMask.Length < _sbCols * _sbRows * 128)
        {
            _lfLevel = new byte[_sbCols * _sbRows * 64];
            _lfMask = new byte[_sbCols * _sbRows * 128];
        }
        else _lfMask.AsSpan(0, _sbCols * _sbRows * 128).Clear();
        foreach (var d in _sliceDecoders) d.TakeFrame(this);
        try { _sliceThreads!.Execute(this, cols + _sbRows); }
        catch (Exception e) when (e is FFmpegException or ArgumentOutOfRangeException or IndexOutOfRangeException) { return false; }
        foreach (var d in _sliceDecoders)
        {
            _badReference |= d._badReference;
            System.Numerics.Tensors.TensorPrimitives.Add(_counts, d._counts, _counts);
        }
        return true;
    }

    void ISliceWork.RunSlice(int index, int thread)
    {
        var d = _sliceDecoders[thread];
        int cols = 1 << _h.Log2TileCols;
        if (index < cols)
        {
            try
            {
                if (_h.Bpp == 8) d.DecodeTileColumn<Px8>(index, _colProgress[index]);
                else if (_h.Bpp == 10) d.DecodeTileColumn<Px10>(index, _colProgress[index]);
                else d.DecodeTileColumn<Px12>(index, _colProgress[index]);
            }
            finally { _colProgress[index].Complete(); }
            return;
        }
        int sbRow = index - cols;
        try
        {
            if (_h.FilterLevel == 0) return;
            for (int i = 0; i < cols; i++) _colProgress[i].Await(sbRow + 1);
            var above = sbRow > 0 ? _filterProgress[sbRow - 1] : null;
            if (_h.Bpp == 8) d.FilterSbRow<Px8>(sbRow, above, _filterProgress[sbRow]);
            else if (_h.Bpp == 10) d.FilterSbRow<Px10>(sbRow, above, _filterProgress[sbRow]);
            else d.FilterSbRow<Px12>(sbRow, above, _filterProgress[sbRow]);
        }
        finally { _filterProgress[sbRow].Complete(); }
    }

    private void DecodeTileColumn<P>(int tileCol, RowProgress progress) where P : struct, IPixel
    {
        var (colStart, colEnd) = TileOffset(tileCol, _h.Log2TileCols, _sbCols);
        for (int tileRow = 0; tileRow < 1 << _h.Log2TileRows; tileRow++)
        {
            var (rowStart, rowEnd) = TileOffset(tileRow, _h.Log2TileRows, _sbRows);
            var c = _tileRac[(tileRow << _h.Log2TileCols) + tileCol];
            for (int row = rowStart; row < rowEnd; row += 8)
            {
                _lfBase = (row >> 3) * _sbCols;
                DecodeTileRow<P>(ref c, row, colStart, colEnd);
                SaveIntraRow<P>(row, colStart, Math.Min(colEnd, _cols));
                progress.Report((row >> 3) + 1);
            }
        }
    }

    private void FilterSbRow<P>(int sbRow, RowProgress? above, RowProgress progress) where P : struct, IPixel
    {
        _lfBase = sbRow * _sbCols;
        for (int sb = 0; sb < _sbCols; sb++)
        {
            above?.Await(Math.Min(sb + 2, _sbCols));
            FilterSb<P>(8 * sbRow, 8 * sb);
            progress.Report(sb + 1);
        }
    }
}
