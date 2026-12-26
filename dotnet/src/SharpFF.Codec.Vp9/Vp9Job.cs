// Port of the two pass decoding of libavcodec/vp9.c (decode_tiles with s->pass, vp9_await_tile_progress) (LGPL-2.1-or-later).
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

// With frame threads the calling thread does the first pass of each frame, which reads the bitstream: every frame needs the
// probabilities that the one before has adapted, and only complete frames may become references. The jobs do the second pass,
// prediction, residuals and loop filter.
internal sealed partial class Vp9Decoder
{
    /// <summary>What the first pass leaves for the second one, per block.</summary>
    private struct Block
    {
        public int Mv0, Mv1, Mv2, Mv3, Mv4, Mv5, Mv6, Mv7;
        public short Row, Col, TileColStart;
        public byte Mode0, Mode1, Mode2, Mode3, UvMode, Bs, Tx, UvTx, SegId, Filter;
        public sbyte Ref0, Ref1;
        public bool IsIntra, Comp, Skip, HasCoeffs;
    }

    /// <summary>One frame between the passes.</summary>
    private sealed class Work
    {
        public readonly Header H = new();
        public Picture Cur = null!;
        public readonly Picture?[] Refs = new Picture?[3];
        public bool IntraFrame;
        public int W, H2, SbCols, SbRows, Cols, Rows;
        public readonly int[] ScaleX = new int[3], ScaleY = new int[3], StepX = new int[3], StepY = new int[3];
        public Block[] Blocks = new Block[1024];
        public int Count;
        /// <summary>Number of blocks up to the end of each superblock row.</summary>
        public int[] RowEnd = [];
        /// <summary>Coefficients of the blocks that have any, without gaps; all zero outside of the time between the passes.</summary>
        public readonly int[][] Coef = [[], [], []];
        public readonly ushort[][] Eob = [[], [], []];

        public void Release()
        {
            Cur.ReleaseHold();
            Cur = null!;
            foreach (ref var r in Refs.AsSpan())
            {
                r?.ReleaseHold();
                r = null;
            }
        }
    }

    private sealed class Job(Vp9Decoder owner) : FrameJob
    {
        public readonly List<Work> Works = [];
        private readonly Vp9Decoder _worker = new(owner.Par, new CodecOptions());

        protected internal override void Run()
        {
            foreach (var w in Works)
            {
                _worker.Reconstruct(w);
                w.Cur.Progress.Complete();
            }
        }

        protected internal override void Finish()
        {
            foreach (var w in Works)
            {
                w.Cur.Progress.Complete();
                w.Release();
                lock (owner._freeWorks) owner._freeWorks.Push(w);
            }
            Works.Clear();
        }
    }

    private Job[]? _jobs;
    private Job _job = null!;
    private int _nextJob;
    private readonly Stack<Work> _freeWorks = new();
    /// <summary>First pass: where the blocks go.</summary>
    private Work? _work;
    /// <summary>Start of the current block in <see cref="_coef"/>.</summary>
    private readonly int[] _coefBase = new int[3];
    /// <summary>Second pass: the pictures of <see cref="_refPlane"/>, which may not be complete yet.</summary>
    private Picture?[]? _awaited;

    private void StartJobs(int count)
    {
        UseFrameThreads(count);
        _jobs = new Job[FrameThreadCount];
        for (int i = 0; i < _jobs.Length; i++) _jobs[i] = new(this);
    }

    private void StartWork()
    {
        lock (_freeWorks) _freeWorks.TryPop(out _work);
        var w = _work ??= new();
        w.Count = 0;
        if (w.RowEnd.Length < _sbRows) w.RowEnd = new int[_sbRows];
        for (int p = 0; p < 3; p++)
        {
            int n = _sbCols * _sbRows * 4096 >> (p == 0 ? 0 : _h.SsH + _h.SsV);
            if (w.Coef[p].Length < n + 16)
            {
                w.Coef[p] = new int[n + 16];
                w.Eob[p] = new ushort[n / 16];
            }
            (_coef[p], _eob[p], _coefBase[p]) = (w.Coef[p], w.Eob[p], 0);
        }
    }

    /// <summary>The first pass failed: the frame is dropped.</summary>
    private void DropWork()
    {
        if (_work is not { } w) return;
        // the last block may be incomplete
        for (int p = 0; p < 3; p++) w.Coef[p].AsSpan(0, Math.Min(_coefBase[p] + 4096, w.Coef[p].Length)).Clear();
        lock (_freeWorks) _freeWorks.Push(w);
        _work = null;
    }

    private void QueueWork()
    {
        var w = _work!;
        _work = null;
        w.H.CopyFrom(_h);
        (w.Cur, w.IntraFrame) = (_cur!, _intraFrame);
        w.Cur.AddHold();
        (w.W, w.H2, w.SbCols, w.SbRows, w.Cols, w.Rows) = (_w, _h2, _sbCols, _sbRows, _cols, _rows);
        if (!_intraFrame)
            for (int i = 0; i < 3; i++)
            {
                w.Refs[i] = _refs[_h.RefIdx[i]];
                w.Refs[i]!.AddHold();
                (w.ScaleX[i], w.ScaleY[i], w.StepX[i], w.StepY[i]) = (_scaleX[i], _scaleY[i], _stepX[i], _stepY[i]);
            }
        _job.Works.Add(w);
    }

    private void StoreBlock(bool hasCoeffs)
    {
        var w = _work!;
        if (w.Count == w.Blocks.Length) Array.Resize(ref w.Blocks, 2 * w.Count);
        ref var b = ref w.Blocks[w.Count++];
        (b.Row, b.Col, b.TileColStart, b.Bs) = ((short)_row, (short)_col, (short)_tileColStart, (byte)_bs);
        (b.Tx, b.UvTx, b.SegId, b.Filter, b.UvMode) = ((byte)_tx, (byte)_uvTx, (byte)_segId, (byte)_filter, (byte)_uvMode);
        (b.Ref0, b.Ref1, b.IsIntra, b.Comp, b.Skip, b.HasCoeffs) = ((sbyte)_ref0, (sbyte)_ref1, _isIntra, _comp, _skip, hasCoeffs);
        var m = _mode;
        (b.Mode0, b.Mode1, b.Mode2, b.Mode3) = (m[0], m[1], m[2], m[3]);
        if (!_isIntra)
        {
            var v = _mv.AsSpan(0, 8);
            (b.Mv0, b.Mv1, b.Mv2, b.Mv3, b.Mv4, b.Mv5, b.Mv6, b.Mv7) = (v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]);
        }
        if (hasCoeffs) NextCoeffs();
    }

    private void NextCoeffs()
    {
        int n = 64 * _w4 * _h4;
        _coefBase[0] += n;
        _coefBase[1] += n >> _h.SsH + _h.SsV;
        _coefBase[2] += n >> _h.SsH + _h.SsV;
    }

    private void LoadBlock(in Block b)
    {
        (_row, _col, _tileColStart, _bs) = (b.Row, b.Col, b.TileColStart, b.Bs);
        (_w4, _h4) = (Vp9Tables.BwhTab[26 + 2 * _bs], Vp9Tables.BwhTab[27 + 2 * _bs]);
        (_tx, _uvTx, _segId, _filter, _uvMode) = (b.Tx, b.UvTx, b.SegId, b.Filter, b.UvMode);
        (_ref0, _ref1, _isIntra, _comp, _skip) = (b.Ref0, b.Ref1, b.IsIntra, b.Comp, b.Skip);
        var m = _mode;
        (m[0], m[1], m[2], m[3]) = (b.Mode0, b.Mode1, b.Mode2, b.Mode3);
        if (_isIntra) return;
        var v = _mv.AsSpan(0, 8);
        (v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]) = (b.Mv0, b.Mv1, b.Mv2, b.Mv3, b.Mv4, b.Mv5, b.Mv6, b.Mv7);
    }

    /// <summary>The second pass.</summary>
    private void Reconstruct(Work w)
    {
        _h.CopyFrom(w.H);
        (_cur, _intraFrame) = (w.Cur, w.IntraFrame);
        (_w, _h2, _cols, _rows, _sbRows) = (w.W, w.H2, w.Cols, w.Rows, w.SbRows);
        _size = _h.Bpp > 8 ? 2 : 1;
        SetSharpness();
        if (_sbCols != w.SbCols)
        {
            _sbCols = w.SbCols;
            AllocReconstruction();
        }
        w.ScaleX.CopyTo(_scaleX, 0);
        w.ScaleY.CopyTo(_scaleY, 0);
        w.StepX.CopyTo(_stepX, 0);
        w.StepY.CopyTo(_stepY, 0);
        for (int p = 0; p < 3; p++) (_coef[p], _eob[p], _coefBase[p]) = (w.Coef[p], w.Eob[p], 0);
        _awaited = w.Refs;
        SetupPlanes(w.Refs[0], w.Refs[1], w.Refs[2]);
        if (_h.Bpp == 8) Reconstruct<Px8>(w);
        else if (_h.Bpp == 10) Reconstruct<Px10>(w);
        else Reconstruct<Px12>(w);
        _cur = null;
    }

    private void Reconstruct<P>(Work w) where P : struct, IPixel
    {
        int i = 0;
        for (int sb = 0; sb < _sbRows; sb++)
        {
            Array.Clear(_lfMask);
            for (; i < w.RowEnd[sb]; i++)
            {
                ref readonly var b = ref w.Blocks[i];
                LoadBlock(in b);
                ReconstructBlock<P>(b.HasCoeffs);
                if (b.HasCoeffs) NextCoeffs();
            }
            EndSbRow<P>(8 * sb);
            // the loop filter of the next row changes up to 8 lines, also of subsampled planes
            w.Cur.Progress.Report(64 * (sb + 1) - 16);
        }
    }

    /// <summary>Waits for the lines above <paramref name="end"/> of a plane.</summary>
    private void AwaitReference(int rf, int end, int ssV) => _awaited![rf]!.Progress.Await(Math.Max(end << ssV, 1));
}
