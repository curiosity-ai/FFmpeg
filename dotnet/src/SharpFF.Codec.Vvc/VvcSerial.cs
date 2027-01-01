// Port of libavcodec/vvc/thread.c, the scheduling part, and of the end of ctu.c (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

internal sealed partial class EntryPoint
{
    /// <summary>The position of the CABAC data in the packet.</summary>
    public int DataStart, DataEnd;
}

internal sealed partial class VvcFrame
{
    /// <summary>
    /// The number of the picture from which on this one is complete for C. A damaged picture stays unfinished until its turn to be
    /// output; pictures that refer to it wait for it, which decides how far they get if they are damaged too.
    /// </summary>
    public int CompleteAt;
    /// <summary>
    /// FrameProgress: when each row of CTUs got its final motion vectors and samples. A time is twice the number of a picture, plus one
    /// if the samples of the picture that is output then count as well (<see cref="VvcDecoder"/>).
    /// </summary>
    public int[] MvTimes = [], PixelTimes = [];
    public int MvRows, PixelRows;

    /// <summary>From when on a picture can use the data at line <paramref name="y"/>.</summary>
    public int ReadyAt(bool pixels, int y)
    {
        var (times, rows, height) = (pixels ? PixelTimes : MvTimes, pixels ? PixelRows : MvRows, Pps.CtbHeight);
        int row = Math.Min(Math.Max(y, 0) >> Sps.CtbLog2SizeY, height - 1), complete = 2 * CompleteAt + (pixels ? 1 : 0);
        return row < rows ? times[row] : complete;
    }
}

/// <summary>
/// The tasks of thread.c in the order in which C runs them with one thread. C stops a damaged picture at the first error, and what
/// has been decoded by then follows from this order. Only used for damaged pictures and those that can refer to one.
/// </summary>
internal sealed partial class VvcDecoder
{
    private enum Stage : byte { Init, Parse, DeblockBs, Inter, Recon, Lmcs, DeblockV, DeblockH, Sao, Alf, Last }

    private struct CtuTask
    {
        public Stage Stage;
        public byte InterTarget;
        public Arr16<byte> Score;
    }

    private struct Listener
    {
        public int Time, Rs;
        public Stage Stage;
    }

    /// <summary>init, parse, others, inter: the lowest number first.</summary>
    private readonly Queue<int>[] _queues = [new(), new(), new()];
    private readonly List<Listener> _listeners = [];
    private CtuTask[] _tasks = [];
    private int[] _mvColumns = [], _pixelColumns = [];
    private readonly int[] _maxY = new int[2 * VVC_MAX_REF_ENTRIES];
    private Exception? _serialError;
    /// <summary>The time in the sense of <see cref="VvcFrame.MvTimes"/>.</summary>
    private int _time;
    /// <summary>The number of the picture that cannot have unfinished references.</summary>
    private int _allComplete;
    /// <summary>Exchanged with the buffers of a picture while it is decoded, so that their old content is still there after an error.</summary>
    private readonly RefBuffer?[] _spare = new RefBuffer?[4];
    private readonly List<RefBuffer>?[] _spares = new List<RefBuffer>?[4];

    private void RunFrame()
    {
        if (_frames < _allComplete)
        {
            RunSerial();
            return;
        }
        ExchangeBuffers(true);
        try { RunRows(); }
        catch
        {
            ExchangeBuffers(false);
            RestartFrame();
            RunSerial();
            throw; // not reached for an error that C has as well
        }
    }

    private void ExchangeBuffers(bool allocate)
    {
        var planes = _fc.Ref.Frame.Frame.Planes;
        for (int i = 0; i < planes.Length; i++)
        {
            if (planes[i].Buffer is not { } b) continue;
            if (allocate) _spare[i] = Spare(i, b.Array.Length);
            b.Exchange(_spare[i]!);
        }
        if (planes.Length > 0) _fc.Ref.Frame.Attach();
    }

    /// <summary>Some streams go back and forth between a few sizes.</summary>
    private RefBuffer Spare(int plane, int length)
    {
        if (_spare[plane] is { } last && last.Array.Length == length) return last;
        var kept = _spares[plane] ??= [];
        foreach (var b in kept)
            if (b.Array.Length == length) return b;
        if (kept.Count == 8) kept.RemoveAt(0);
        var spare = RefBuffer.Wrap(new byte[length]);
        kept.Add(spare);
        return spare;
    }

    /// <summary>The state before the first CTU.</summary>
    private void RestartFrame()
    {
        InitTables();
        var mvs = _fc.Ref.TabDmvrMvf;
        if (!mvs.IsNull) mvs.A.AsSpan().Clear();
        for (int i = 0; i < _nbSlices; i++)
        {
            var sc = _fc.Slices[i];
            for (int j = 0; j < sc.NbEps; j++) StartEntryPoint(sc, sc.Eps[j]);
        }
    }

    /// <summary>ff_vvc_frame_submit and ff_vvc_frame_wait.</summary>
    private void RunSerial()
    {
        var pps = _fc.Ps.Pps;
        int width = pps.CtbWidth, height = pps.CtbHeight, count = width * height;
        PrepareFrame();
        if (_tasks.Length < count) _tasks = new CtuTask[count];
        if (_mvColumns.Length < height) (_mvColumns, _pixelColumns) = (new int[height], new int[height]);
        _tasks.AsSpan().Clear();
        _mvColumns.AsSpan().Clear();
        _pixelColumns.AsSpan().Clear();
        foreach (var q in _queues) q.Clear();
        _listeners.Clear();
        _serialError = null;
        var frame = _fc.Ref;
        (frame.MvRows, frame.PixelRows, frame.CompleteAt) = (0, 0, int.MaxValue / 2 - 1);
        if (frame.MvTimes.Length < height) (frame.MvTimes, frame.PixelTimes) = (new int[height], new int[height]);
        _time = 2 * _frames + 1;
        var lc = _locals[0];

        // frame_thread_init_score: the neighbours outside of the picture
        for (var stage = Stage.Parse; stage < Stage.Last; stage++)
        {
            for (int rx = -1; rx <= width; rx++)
            {
                StageDone(stage, rx, -1);
                StageDone(stage, rx, height);
            }
            for (int ry = 0; ry < height; ry++)
            {
                StageDone(stage, -1, ry);
                StageDone(stage, width, ry);
            }
        }
        for (int rs = 1; rs < count; rs++) _tasks[rs].Stage = Stage.Parse;
        AddScore(0, 0, Stage.Init);
        RunQueues(lc);

        // the references that were not finished yet: ff_vvc_report_progress and ff_vvc_report_frame_finished
        int completeAt = 0;
        while (_listeners.Count > 0)
        {
            _time = int.MaxValue;
            foreach (var l in _listeners) _time = Math.Min(_time, l.Time);
            if (_serialError is null) completeAt = _time >> 1;
            for (int i = 0; i < _listeners.Count;)
            {
                var l = _listeners[i];
                if (l.Time > _time)
                {
                    i++;
                    continue;
                }
                _listeners.RemoveAt(i);
                AddScore(l.Rs, l.Stage);
                RunQueues(lc);
            }
        }
        frame.CompleteAt = _serialError is null ? completeAt : _frames + _delay;
        _allComplete = Math.Max(_allComplete, frame.CompleteAt);
        if (_serialError is not null) throw _serialError;
    }

    private void RunQueues(VvcLocal lc)
    {
        while (_queues[0].TryDequeue(out int rs) || _queues[1].TryDequeue(out rs) || _queues[2].TryDequeue(out rs)) RunTask(lc, rs);
    }

    /// <summary>task_run.</summary>
    private void RunTask(VvcLocal lc, int rs)
    {
        ref var t = ref _tasks[rs];
        int width = _fc.Ps.Pps.CtbWidth, rx = rs % width, ry = rs / width;
        do
        {
            if (_serialError is null)
            {
                try
                {
                    RunSerialStage(lc, t.Stage, rs, rx, ry);
                    StageDone(t.Stage, rx, ry);
                }
                catch (Exception e) when (e is SharpFFException || IsDamage(e))
                {
                    _serialError = e;
                }
            }
            t.Stage++;
        }
        while (t.Stage < Stage.Last && HasTargetScore(rs, t.Stage, t.Score[(int)t.Stage] + 1));
        if (t.Stage != Stage.Last) AddScore(rs, t.Stage);
    }

    private void RunSerialStage(VvcLocal lc, Stage stage, int rs, int rx, int ry)
    {
        var sc = _ctuSlice[rs]!;
        var ep = _ctuEp[rs];
        lc.Sc = sc;
        switch (stage)
        {
            case Stage.Init:
                for (int i = 0; i < _nbSlices; i++)
                {
                    var s = _fc.Slices[i];
                    for (int j = 0; j < s.NbEps; j++)
                    {
                        for (int k = s.Eps[j].CtuStart; k < s.Eps[j].CtuEnd; k++) CheckColocation((int)s.Sh.CtbAddrInCurrSlice[k]);
                        AddScore((int)s.Sh.CtbAddrInCurrSlice[s.Eps[j].CtuStart], Stage.Parse);
                    }
                }
                break;
            case Stage.Parse:
                lc.Ep = ep;
                Err(VvcCodingTreeUnit(lc, _ctuIndex[rs], rs, rx, ry));
                if (!HasDmvr(rs)) Progress(ry, false);
                break;
            case Stage.Inter:
                RunStage(lc, sc, 1, rs, rx, ry);
                if (HasDmvr(rs)) Progress(ry, false);
                break;
            case Stage.DeblockBs:
                RunStage(lc, sc, 0, rs, rx, ry);
                break;
            case Stage.Recon:
            case Stage.Lmcs:
            case Stage.DeblockV:
            case Stage.DeblockH:
            case Stage.Sao:
                RunStage(lc, sc, stage - Stage.Recon + 2, rs, rx, ry);
                break;
            default:
                RunStage(lc, sc, StageCount - 1, rs, rx, ry);
                Progress(ry, true);
                break;
        }
    }

    private bool HasDmvr(int rs)
    {
        if (_ctuSlice[rs]!.Sh.R.ShSliceType == VVC_SLICE_TYPE_I) return false;
        for (var cu = _fc.Tab.Units[rs].Head; cu is not null; cu = cu.Next)
            if (HasInterLuma(cu) != 0 && cu.Pu.DmvrFlag != 0) return true;
        return false;
    }

    /// <summary>report_frame_progress.</summary>
    private void Progress(int ry, bool pixels)
    {
        var columns = pixels ? _pixelColumns : _mvColumns;
        int width = _fc.Ps.Pps.CtbWidth, height = _fc.Ps.Pps.CtbHeight;
        if (++columns[ry] < width) return;
        var times = pixels ? _fc.Ref.PixelTimes : _fc.Ref.MvTimes;
        ref int y = ref pixels ? ref _fc.Ref.PixelRows : ref _fc.Ref.MvRows;
        while (y < height && columns[y] == width) times[y++] = _time;
    }

    // ------------------------------------------------------------------ scores

    private void AddScore(int rx, int ry, Stage stage)
    {
        int width = _fc.Ps.Pps.CtbWidth;
        if ((uint)rx < (uint)width && (uint)ry < (uint)_fc.Ps.Pps.CtbHeight) AddScore(ry * width + rx, stage);
    }

    private void AddScore(int rs, Stage stage)
    {
        int score = ++_tasks[rs].Score[(int)stage];
        if (HasTargetScore(rs, stage, score)) _queues[stage <= Stage.Parse ? 0 : stage == Stage.Inter ? 2 : 1].Enqueue(rs);
    }

    private bool IsFirstRow(int rx, int ry)
    {
        var pps = _fc.Ps.Pps;
        int rs = ry * pps.CtbWidth + rx;
        return ry == pps.CtbToRowBd[ry] || _fc.Tab.SliceIdx[rs] != _fc.Tab.SliceIdx[rs - pps.CtbWidth];
    }

    private bool HasTargetScore(int rs, Stage stage, int score)
    {
        int width = _fc.Ps.Pps.CtbWidth, target = stage switch
        {
            Stage.Init => 0,
            Stage.Parse => 2 + (_fc.Ps.Sps.R.SpsEntropyCodingSyncEnabledFlag != 0 && !IsFirstRow(rs % width, rs / width) ? 1 : 0) - (rs > 0 ? 1 : 0),
            Stage.Inter => _tasks[rs].InterTarget,
            Stage.DeblockV => 1,
            Stage.DeblockBs or Stage.Recon or Stage.DeblockH => 2,
            Stage.Lmcs => 3,
            Stage.Sao => 5,
            _ => 8,
        };
        return score == target + 1;
    }

    /// <summary>task_stage_done: the CTUs that wait for this one.</summary>
    private void StageDone(Stage stage, int x, int y)
    {
        switch (stage)
        {
            case Stage.Parse:
                AddScore(x, y + 1, Stage.DeblockBs);
                AddScore(x + 1, y, Stage.DeblockBs);
                if ((uint)x < (uint)_fc.Ps.Pps.CtbWidth && (uint)y < (uint)_fc.Ps.Pps.CtbHeight) ParseDone(x, y);
                break;
            case Stage.Recon:
                AddScore(x - 1, y + 1, Stage.Recon);
                AddScore(x + 1, y, Stage.Recon);
                AddScore(x - 1, y - 1, Stage.Lmcs);
                AddScore(x, y - 1, Stage.Lmcs);
                AddScore(x - 1, y, Stage.Lmcs);
                break;
            case Stage.DeblockV:
                AddScore(x + 1, y, Stage.DeblockV);
                AddScore(x - 1, y, Stage.DeblockH);
                break;
            case Stage.DeblockH:
                AddScore(x, y + 1, Stage.DeblockH);
                AddScore(x - 1, y - 1, Stage.Sao);
                AddScore(x, y - 1, Stage.Sao);
                AddScore(x - 1, y, Stage.Sao);
                AddScore(x + 1, y - 1, Stage.Sao);
                AddScore(x + 1, y, Stage.Sao);
                break;
            case Stage.Sao:
                AddScore(x - 1, y - 1, Stage.Alf);
                AddScore(x, y - 1, Stage.Alf);
                AddScore(x - 1, y, Stage.Alf);
                AddScore(x + 1, y - 1, Stage.Alf);
                AddScore(x - 1, y + 1, Stage.Alf);
                AddScore(x + 1, y, Stage.Alf);
                AddScore(x, y + 1, Stage.Alf);
                AddScore(x + 1, y + 1, Stage.Alf);
                break;
        }
    }

    /// <summary>schedule_next_parse and schedule_inter.</summary>
    private void ParseDone(int rx, int ry)
    {
        int width = _fc.Ps.Pps.CtbWidth, rs = ry * width + rx;
        var sc = _ctuSlice[rs]!;
        var ep = _ctuEp[rs];
        if (_fc.Ps.Sps.R.SpsEntropyCodingSyncEnabledFlag != 0)
        {
            bool below = ry + 1 < _fc.Ps.Pps.CtbHeight && !IsFirstRow(rx, ry + 1);
            int index = Array.IndexOf(sc.Eps, ep) + 1;
            if (below && rx == _fc.Ps.Pps.CtbToColBd[rx] && index < sc.NbEps) PassCabacState(ep, sc.Eps[index]);
            if (below) AddScore(rx, ry + 1, Stage.Parse);
        }
        if (_ctuIndex[rs] + 1 < ep.CtuEnd) AddScore((int)sc.Sh.CtbAddrInCurrSlice[_ctuIndex[rs] + 1], Stage.Parse);

        var sh = sc.Sh.R;
        if (sh.ShSliceType == VVC_SLICE_TYPE_I) return;
        FindMaxY(_locals[0], sc, rs);
        for (int lx = 0; lx < 2; lx++)
            for (int i = 0; i < sh.NumRefIdxActive[lx]; i++)
            {
                int y = _maxY[lx * VVC_MAX_REF_ENTRIES + i];
                if (y < 0 || sc.Rpl[lx].Refs[i].Ref is not { } r) continue;
                _tasks[rs].InterTarget++;
                Listen(r, true, y + LumaExtraAfter, rs, Stage.Inter);
            }
    }

    private const int LumaExtraAfter = 4;

    private void CheckColocation(int rs)
    {
        int width = _fc.Ps.Pps.CtbWidth, rx = rs % width;
        if ((_fc.Ps.Ph.R.PhTemporalMvpEnabledFlag != 0 || _fc.Ps.Sps.R.SpsSbtmvpEnabledFlag != 0)
            && _fc.Ref.CollocatedRef is { } col && rx == _fc.Ps.Pps.CtbToColBd[rx])
            Listen(col, false, rs / width << _fc.Ps.Sps.CtbLog2SizeY, rs, Stage.Parse);
        else AddScore(rs, Stage.Parse);
    }

    /// <summary>ff_vvc_add_progress_listener.</summary>
    private void Listen(VvcFrame r, bool pixels, int y, int rs, Stage stage)
    {
        int time = r.ReadyAt(pixels, y);
        if (time <= _time) AddScore(rs, stage);
        else _listeners.Add(new() { Time = time, Rs = rs, Stage = stage });
    }

    // ------------------------------------------------------------------ the rows that a CTU needs

    /// <summary>ctu_get_pred.</summary>
    private void FindMaxY(VvcLocal lc, SliceContext sc, int rs)
    {
        _maxY.AsSpan().Fill(-1);
        for (var cu = _fc.Tab.Units[rs].Head; cu is not null; cu = cu.Next)
        {
            if (HasInterLuma(cu) == 0) continue;
            var pu = cu.Pu;
            if (pu.MergeGpmFlag != 0)
            {
                foreach (ref var mv in pu.GpmMv.AsSpan())
                {
                    int lx = mv.PredFlag - PF_L0, idx = mv.RefIdx[lx];
                    Raise(lx, idx, MaxY(lc, sc, sc.Rpl[lx].Refs[idx], cu.Y0, ref mv.Mv[lx], cu.CbHeight, 0));
                }
                continue;
            }
            int margin = pu.InterAffineFlag == 0 && pu.DmvrFlag != 0 ? 2 : 0, w = cu.CbWidth / pu.Mi.NumSbX, h = cu.CbHeight / pu.Mi.NumSbY;
            for (int sby = 0; sby < pu.Mi.NumSbY; sby++)
                for (int sbx = 0; sbx < pu.Mi.NumSbX; sbx++)
                {
                    int x0 = cu.X0 + sbx * w, y0 = cu.Y0 + sby * h;
                    var mv = VvcGetMvf(_fc, x0, y0)[0];
                    for (int lx = 0; lx < 2; lx++)
                    {
                        if ((mv.PredFlag & 1 << lx) == 0) continue;
                        var r = sc.Rpl[lx].Refs[mv.RefIdx[lx]];
                        int y = MaxY(lc, sc, r, y0, ref mv.Mv[lx], h, 0);
                        if (y < 0) continue;
                        y += margin;
                        if (pu.InterAffineFlag != 0) y = Math.Max(y, AffineChromaMaxY(lc, sc, r, ref mv, lx, sbx, sby, x0, y0, w, h));
                        Raise(lx, mv.RefIdx[lx], y);
                    }
                }
        }
    }

    private void Raise(int lx, int idx, int y)
    {
        ref int max = ref _maxY[lx * VVC_MAX_REF_ENTRIES + idx];
        max = Math.Max(max, y);
    }

    /// <summary>pred_get_y.</summary>
    private static int MaxY(VvcLocal lc, SliceContext sc, VvcRefPic refp, int y0, ref Mv mv, int height, int c)
    {
        if (refp.Ref is not { } r) return -1;
        int idx = sc.Sh.R.CurrSubpicIdx;
        bool subpic = idx <= r.Sps.R.SpsNumSubpicsMinus1;
        int top = subpic ? r.Pps.SubpicY[idx] : 0, bottom = subpic ? top + r.Pps.SubpicHeight[idx] : r.Pps.Height;
        long y = y0 + (mv.Y >> 4) + height;
        if (refp.IsScaled != 0)
        {
            int vs = lc.Fc.Ps.Sps.Vshift[c], dy = 0;
            ScaledRefYAndStep(lc, refp, ref mv, y0 >> vs, c, ref y, ref dy);
            y = ScaledRefEnd(y, height >> vs, dy) * (1 << vs);
        }
        return (int)(y < top ? top : y > bottom ? bottom : y);
    }

    /// <summary>pred_get_affine_chroma_y.</summary>
    private int AffineChromaMaxY(VvcLocal lc, SliceContext sc, VvcRefPic refp, ref MvField mvf, int lx, int sbx, int sby, int x0, int y0, int w, int h)
    {
        var sps = _fc.Ps.Sps;
        int hs = sps.Hshift[1], vs = sps.Vshift[1];
        if (refp.IsScaled == 0 || sps.R.SpsChromaFormatIdc == 0 || vs == 0 || (sby & (1 << vs) - 1) != 0 || (sbx & (1 << hs) - 1) != 0) return -1;
        var second = VvcGetMvf(_fc, x0 + hs * w, y0 + vs * h)[0];
        var mv = mvf.Mv[lx];
        mv.Y += second.Mv[lx].Y;
        VvcRoundMv(ref mv, 0, 1);
        return MaxY(lc, sc, refp, y0, ref mv, h << vs, 1);
    }
}
