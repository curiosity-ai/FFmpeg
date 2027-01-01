// Slice threads of libavcodec/mpeg12dec.c: slice_decode_thread and ff_update_duplicate_context (LGPL-2.1-or-later).
using SharpFF.Codec.Threading;

namespace SharpFF.Codec.MpegVideo;

/// <summary>
/// Consecutive slices are collected and shared out in groups of whole rows; every thread has a decoder of its own for the state of a slice.
/// Unlike in C a damaged picture is the same as without threads: if a slice does not end where the next one starts, or runs into the rows
/// of another group, the slices are decoded once more, one after the other.
/// </summary>
internal sealed partial class Mpeg12Decoder : ISliceWork
{
    private struct SliceChunk
    {
        public int Pos, MbY;
        /// <summary>What DecodeSlice returned and the state it left.</summary>
        public int Result, ResyncX, ResyncY, X, Y;
    }

    private readonly SliceThreads? _sliceThreads;
    private readonly Mpeg12Decoder[] _sliceDecoders = [];
    private SliceChunk[] _chunks = [];
    private int[] _groupStart = [];
    private int _chunkCount, _groupCount;
    private byte[] _batchData = [];
    private int _batchOffset, _batchSize;
    /// <summary>The first row that belongs to another group, and whether a slice wanted to go there.</summary>
    private int _rowLimit = int.MaxValue;
    private bool _ranOver;
    /// <summary>A slice of the batch ran over. Then no slices up to the position _serialUntil are collected.</summary>
    private volatile bool _overrun;
    private int _serialUntil;

    /// <summary>
    /// Macroblocks with vectors out of the picture get their residual on top of what was in the buffer. That is kept here, in case the
    /// slices have to be decoded once more.
    /// </summary>
    private bool _recording;
    private readonly List<(int Y, int C)> _savedAt = [];
    private byte[] _saved = [];

    /// <summary>A decoder that only decodes slices for another one.</summary>
    private Mpeg12Decoder(Mpeg12Decoder o) : base(o.Par, o.Options) => (_codecTag, _idct, _skipIdct, _skipTop, _skipBottom) = (o._codecTag, o._idct, o._skipIdct, o._skipTop, o._skipBottom);

    /// <summary>ff_update_duplicate_context: everything that the slice layer reads.</summary>
    private void TakePictureState(Mpeg12Decoder o)
    {
        (Par.Profile, Par.Level) = (o.Par.Profile, o.Par.Level);
        (_mpeg2, _codedHeight, _mbWidth, _mbHeight, _mbStride) = (o._mpeg2, o._codedHeight, o._mbWidth, o._mbHeight, o._mbStride);
        (_progressiveSequence, _chromaFormat, _chromaXShift, _chromaYShift) = (o._progressiveSequence, o._chromaFormat, o._chromaXShift, o._chromaYShift);
        o._intraMatrix.CopyTo(_intraMatrix, 0);
        o._interMatrix.CopyTo(_interMatrix, 0);
        o._chromaIntraMatrix.CopyTo(_chromaIntraMatrix, 0);
        o._chromaInterMatrix.CopyTo(_chromaInterMatrix, 0);
        o._scan.CopyTo(_scan, 0);
        o._fullPel.CopyTo(_fullPel, 0);
        o._fCode.CopyTo(_fCode, 0);
        (_pictType, _intraDcPrecision, _pictureStructure, _firstField) = (o._pictType, o._intraDcPrecision, o._pictureStructure, o._firstField);
        (_topFieldFirst, _framePredFrameDct, _concealmentMv, _qScaleType) = (o._topFieldFirst, o._framePredFrameDct, o._concealmentMv, o._qScaleType);
        (_intraVlcFormat, _alternateScan, _progressiveFrame) = (o._intraVlcFormat, o._alternateScan, o._progressiveFrame);
        (_mbType, _mbSkipTable) = (o._mbType, o._mbSkipTable);
        (_dst, _lastRef, _nextRef, _curRef) = (o._dst, o._lastRef, o._nextRef, o._curRef);
        (_lineSize, _uvLineSize, _picLineSize, _picUvLineSize, _vEdgePos) = (o._lineSize, o._uvLineSize, o._picLineSize, o._picUvLineSize, o._vEdgePos);
    }

    private int SliceRow(byte b, uint code)
    {
        int y = (int)(code - SliceMin);
        if (_mpeg2 && _mbHeight > 2800 / 16) y += (b & 0xE0) << 2;
        return (y << (_pictureStructure != PictFrame ? 1 : 0)) + (_pictureStructure == PictBottom ? 1 : 0);
    }

    /// <summary>
    /// Decodes the slice at <paramref name="pos"/> and those that follow it directly; returns the position from which to search the next start
    /// code, or -1 if nothing has been decoded.
    /// </summary>
    private int DecodeSliceBatch(int pos, int size, int mbY)
    {
        if (pos <= _serialUntil) return -1;
        var data = _batchData.AsSpan(_batchOffset, size);
        (_batchSize, _chunkCount) = (size, 0);
        int rows = 0, last = -1;
        while (true)
        {
            if (_chunkCount == _chunks.Length) Array.Resize(ref _chunks, Math.Max(64, 2 * _chunkCount));
            _chunks[_chunkCount++] = new() { Pos = pos, MbY = mbY };
            if (mbY != last) rows++;
            last = mbY;
            uint code = uint.MaxValue;
            pos = StartCode.Find(data, pos, ref code);
            if (code is < SliceMin or > SliceMax || size - pos < 2) break;
            mbY = SliceRow(data[pos], code);
            if (mbY < last || mbY >= _mbHeight) break;
        }
        if (rows < 2) return -1;

        // more groups than threads, because their cost differs
        int wanted = Math.Min(rows, _sliceThreads!.Count * 3), row = 0;
        if (_groupStart.Length <= wanted) _groupStart = new int[wanted + 1];
        _groupCount = 0;
        for (int i = 0; i < _chunkCount; i++)
        {
            if (i > 0 && _chunks[i].MbY == _chunks[i - 1].MbY) continue;
            if (row++ >= (long)_groupCount * rows / wanted) _groupStart[_groupCount++] = i;
        }
        _groupStart[_groupCount] = _chunkCount;
        for (int i = 0; i < _sliceDecoders.Length; i++) _sliceDecoders[i].TakePictureState(this);
        _overrun = false;
        _recording = true;
        foreach (var d in _sliceDecoders) d._recording = true;
        _sliceThreads.Execute(this, _groupCount);
        _recording = false;
        _rowLimit = int.MaxValue;

        bool ok = !_overrun;
        for (int i = 0; ok && i < _chunkCount - 1; i++)
        {
            ref var c = ref _chunks[i];
            if (c.Result < 0) continue; // the next start code is searched from the beginning of the slice, as above
            uint code = uint.MaxValue;
            ok = StartCode.Find(data, c.Pos + c.Result, ref code) == _chunks[i + 1].Pos;
        }
        if (!ok)
        {
            RestoreMacroblocks();
            foreach (var d in _sliceDecoders) d.RestoreMacroblocks();
            _serialUntil = _chunks[_chunkCount - 1].Pos;
            return -1;
        }
        _savedAt.Clear();
        foreach (var d in _sliceDecoders) d._savedAt.Clear();
        for (int i = 0; i < _chunkCount; i++)
        {
            ref var c = ref _chunks[i];
            if (c.Result >= 0) AddSlice(c.ResyncX, c.ResyncY, c.X - 1, c.Y, true);
            else if (c.ResyncX >= 0 && c.ResyncY >= 0) AddSlice(c.ResyncX, c.ResyncY, c.X, c.Y, false);
        }
        ref var end = ref _chunks[_chunkCount - 1];
        return end.Pos + Math.Max(end.Result, 0);
    }

    private const int SavedSize = 3 * 256;

    private void SaveMacroblock()
    {
        int at = _savedAt.Count * SavedSize;
        if (_saved.Length < at + SavedSize) Array.Resize(ref _saved, Math.Max(16 * SavedSize, 2 * at));
        _savedAt.Add((_dest0, _dest1));
        CopyMacroblock(_saved.AsSpan(at, SavedSize), _dest0, _dest1, true);
    }

    /// <summary>The last one first, as a macroblock can be there twice.</summary>
    private void RestoreMacroblocks()
    {
        for (int i = _savedAt.Count - 1; i >= 0; i--)
            CopyMacroblock(_saved.AsSpan(i * SavedSize, SavedSize), _savedAt[i].Y, _savedAt[i].C, false);
        _savedAt.Clear();
    }

    private void CopyMacroblock(Span<byte> store, int y, int c, bool save)
    {
        Copy(_dst.Y, _dst.YOff + y, _picLineSize, 16, 16, store);
        int w = 16 >> _chromaXShift, h = 16 >> _chromaYShift;
        Copy(_dst.U, _dst.UOff + c, _picUvLineSize, w, h, store[256..]);
        Copy(_dst.V, _dst.VOff + c, _picUvLineSize, w, h, store[512..]);

        void Copy(byte[] plane, int pos, int stride, int width, int rows, Span<byte> s)
        {
            for (int i = 0; i < rows; i++)
            {
                Span<byte> a = plane.AsSpan(pos + i * stride, width), b = s.Slice(i * width, width);
                if (save) a.CopyTo(b); else b.CopyTo(a);
            }
        }
    }

    void ISliceWork.RunSlice(int index, int thread)
    {
        var d = thread == 0 ? this : _sliceDecoders[thread - 1];
        int first = _groupStart[index], end = _groupStart[index + 1];
        d._rowLimit = end < _chunkCount ? _chunks[end].MbY : int.MaxValue;
        var padded = _batchData.AsSpan(_batchOffset, _batchSize + Util.FFConst.InputPadding);
        for (int i = first; i < end; i++)
        {
            ref var c = ref _chunks[i];
            c.Result = d.TryDecodeSlice(padded[c.Pos..], _batchSize - c.Pos, c.MbY);
            (c.ResyncX, c.ResyncY, c.X, c.Y) = (d._resyncMbX, d._resyncMbY, d._mbX, d._mbY);
            if (!d._ranOver) continue;
            _overrun = true;
            d._ranOver = false;
        }
    }
}
