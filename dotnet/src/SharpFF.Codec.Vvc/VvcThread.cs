// Port of libavcodec/vvc/thread.c (LGPL-2.1-or-later).
using System.Runtime.ExceptionServices;
using SharpFF.Codec.Threading;
using SharpFF.Util;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

internal sealed partial class EntryPoint
{
    /// <summary>The CTUs that have been parsed or given up.</summary>
    public readonly RowProgress Parsed = new();
    /// <summary>The first CTU that could not be parsed.</summary>
    public int FailedAt;
}

internal sealed partial class VvcFrameCtx
{
    public VvcFrameCtx() => (DPB, Ps, Tab) = ([], new(), new());

    /// <summary>The same picture for another thread, with DSP functions of its own because they have scratch memory.</summary>
    public VvcFrameCtx(VvcFrameCtx main) => (DPB, Ps, Tab) = (main.DPB, main.Ps, main.Tab);

    public void TakePicture(VvcFrameCtx main, int depth)
    {
        (Frame, Ref, Slices, SaoMask, AlfMask) = (main.Frame, main.Ref, main.Slices, main.SaoMask, main.AlfMask);
        if (_depth == depth) return;
        _depth = depth;
        Vvcdsp = Vdsp = VvcDsp.Create(depth);
    }

    private int _depth;
}

/// <summary>
/// The stages of a picture. C runs them as tasks per CTU; here an entry point is one job, and so is every row of CTUs. A row job
/// starts a row as soon as it has been parsed and takes the filters of the rows above with it, which keeps the samples in the cache;
/// stage by stage it stays behind the job before it. Errors end the entry point or the stage of the CTU they occur in and nothing
/// else, but a damaged picture is then decoded again in the order of C (VvcSerial.cs), so that it does not depend on the number of threads.
/// </summary>
internal sealed partial class VvcDecoder : ISliceWork
{
    private const int StageCount = 8, FirstOrderedStage = 2, LmcsStage = 3;
    private SliceThreads _threads = null!;
    private VvcLocal[] _locals = [];
    private EntryPoint[] _ctuEp = [];
    private int[] _ctuIndex = [];
    private RowProgress[] _rows = [];
    private (SliceContext Slice, int Index)[] _jobs = [];
    private int _parseJobs, _rowsStarted, _ctusParsed;
    /// <summary>For the rows that are started between two CTUs of an entry point.</summary>
    private VvcLocal _rowLocal = null!;
    private readonly Lock _errorLock = new();
    private ExceptionDispatchInfo? _error;
    private long _errorOrder;

    private void InitThreads(int threads)
    {
        _threads = new(threads);
        _locals = new VvcLocal[threads];
        for (int i = 0; i < threads; i++) _locals[i] = new() { Fc = i == 0 ? _fc : new(_fc), Nctx = new() };
        _rowLocal = new(_locals[0]) { Fc = _fc, Nctx = new() };
    }

    /// <summary>run_init.</summary>
    private void PrepareFrame()
    {
        var fc = _fc;
        var sps = fc.Ps.Sps;
        foreach (var lc in _locals) lc.ReleaseUnits();

        (fc.SaoMask, fc.AlfMask) = (0, 0);
        _parseJobs = 0;
        for (int i = 0; i < _nbSlices; i++)
        {
            var sc = fc.Slices[i];
            var sh = sc.Sh.R;
            if (sps.R.SpsSaoEnabledFlag != 0) fc.SaoMask |= sh.ShSaoLumaUsedFlag | (sh.ShSaoChromaUsedFlag != 0 ? 6 : 0);
            if (sps.R.SpsAlfEnabledFlag != 0 && sh.ShAlfEnabledFlag != 0) fc.AlfMask |= 1 | sh.ShAlfCbEnabledFlag << 1 | sh.ShAlfCrEnabledFlag << 2;
            if (_jobs.Length < _parseJobs + sc.NbEps) Array.Resize(ref _jobs, (_parseJobs + sc.NbEps) * 2);
            for (int j = 0; j < sc.NbEps; j++)
            {
                _jobs[_parseJobs++] = (sc, j);
                sc.Eps[j].Parsed.Reset(0);
                sc.Eps[j].FailedAt = int.MaxValue;
            }
        }
    }

    private void RunRows()
    {
        var fc = _fc;
        var pps = fc.Ps.Pps;
        var sps = fc.Ps.Sps;
        PrepareFrame();
        for (int i = 1; i < _locals.Length; i++) _locals[i].Fc.TakePicture(fc, sps.BitDepth);

        int rows = pps.CtbHeight + 3;
        if (_rows.Length < rows)
        {
            int n = _rows.Length;
            Array.Resize(ref _rows, rows);
            for (int i = n; i < rows; i++) _rows[i] = new();
        }
        for (int i = 0; i < rows; i++) _rows[i].Reset(0);

        _error = null;
        (_rowsStarted, _ctusParsed) = (0, 0);
        _threads.Execute(this, _parseJobs + rows);
        _error?.Throw();
    }

    void ISliceWork.RunSlice(int index, int thread)
    {
        var lc = _locals[thread];
        if (index < _parseJobs)
        {
            var (sc, ep) = _jobs[index];
            try { ParseEntryPoint(lc, sc, ep, index); }
            finally { sc.Eps[ep].Parsed.Complete(); }
            return;
        }
        int row = index - _parseJobs;
        if (row >= _rowsStarted) RunRowJob(lc, row);
    }

    private void RunRowJob(VvcLocal lc, int row)
    {
        try { RunRowStages(lc, row); }
        finally { _rows[row].Complete(); }
    }

    /// <summary>
    /// With one thread the rows would wait for the whole picture, and then all that has been parsed is no longer in the cache.
    /// </summary>
    private void RunParsedRows(int width, int height)
    {
        for (; _rowsStarted < height; _rowsStarted++)
        {
            for (int rs = _rowsStarted * width, end = rs + width; rs < end; rs++)
                if (_ctuSlice[rs] is not null && _ctuEp[rs].Parsed.Value < _ctuIndex[rs] - _ctuEp[rs].CtuStart + 1) return;
            RunRowJob(_rowLocal, _rowsStarted);
            // C also gives the units of a CTU back once it is reconstructed
            if (_ctusParsed == (_rowsStarted + 1) * width) _locals[0].ReleaseUnits();
        }
    }

    /// <summary>The error that comes first with one thread is the one to report.</summary>
    private void Fail(Exception e, long order)
    {
        lock (_errorLock)
            if (_error is null || order < _errorOrder) (_error, _errorOrder) = (ExceptionDispatchInfo.Capture(e), order);
    }

    private void ParseEntryPoint(VvcLocal lc, SliceContext sc, int index, int order)
    {
        var fc = _fc;
        var pps = fc.Ps.Pps;
        var sps = fc.Ps.Sps;
        var ep = sc.Eps[index];
        int width = pps.CtbWidth;
        bool wpp = sps.R.SpsEntropyCodingSyncEnabledFlag != 0;
        lc.Sc = sc;
        lc.Ep = ep;
        EntryPoint? above = null;
        if (wpp && index > 0 && ep.CtuStart < ep.CtuEnd)
        {
            int ry = (int)sc.Sh.CtbAddrInCurrSlice[ep.CtuStart] / width;
            if (ry != pps.CtbToRowBd[ry]) above = sc.Eps[index - 1];
        }
        for (int k = ep.CtuStart; k < ep.CtuEnd; k++)
        {
            try
            {
                if (above is not null)
                {
                    int need = Math.Min(k - ep.CtuStart + 2, above.CtuEnd - above.CtuStart);
                    above.Parsed.Await(need);
                    if (above.FailedAt < above.CtuStart + need) throw SharpFFException.InvalidData("no CABAC state from the row above");
                }
                int rs = (int)sc.Sh.CtbAddrInCurrSlice[k], rx = rs % width, ry = rs / width;
                Err(VvcCodingTreeUnit(lc, k, rs, rx, ry));
                if (wpp && rx == pps.CtbToColBd[rx] && index + 1 < sc.NbEps && ry + 1 != pps.CtbToRowBd[ry + 1]) PassCabacState(ep, sc.Eps[index + 1]);
            }
            catch (Exception e)
            {
                ep.FailedAt = k;
                Fail(e, order);
                return;
            }
            ep.Parsed.Report(k - ep.CtuStart + 1);
            if (_locals.Length > 1) continue;
            _ctusParsed++;
            if (((int)sc.Sh.CtbAddrInCurrSlice[k] + 1) % width == 0) RunParsedRows(width, pps.CtbHeight);
        }
    }

    /// <summary>ep_init_wpp.</summary>
    private void PassCabacState(EntryPoint ep, EntryPoint next)
    {
        var sps = _fc.Ps.Sps;
        ep.CabacState.CopyTo(next.CabacState, 0);
        for (int c = 0; c < 3; c++)
        {
            next.Pp[c].Size = ep.Pp[c].Size;
            ep.Pp[c].Entries.CopyTo(next.Pp[c].Entries, 0);
        }
        VvcEpInitStatCoeff(next, sps.BitDepth, sps.R.SpsPersistentRiceAdaptationEnabledFlag);
    }

    private void AwaitParsed(int row, int width, int height)
    {
        if ((uint)row >= (uint)height) return;
        for (int rs = row * width, end = rs + width; rs < end; rs++)
            if (_ctuSlice[rs] is not null) _ctuEp[rs].Parsed.Await(_ctuIndex[rs] - _ctuEp[rs].CtuStart + 1);
    }

    /// <summary>
    /// A stage that changes samples which an earlier stage of the next row still reads runs one row behind it.
    /// </summary>
    private void RunRowStages(VvcLocal lc, int row)
    {
        int width = _fc.Ps.Pps.CtbWidth, height = _fc.Ps.Pps.CtbHeight;
        AwaitParsed(row - 1, width, height);
        AwaitParsed(row, width, height);
        RunRow(lc, 0, row, row, width, height);
        // stage 2 also runs stage 1, whose samples are then still in the cache
        RunRow(lc, 2, row, row, width, height);
        RunRow(lc, 3, row, row - 1, width, height);
        RunRow(lc, 4, row, row - 1, width, height);
        RunRow(lc, 5, row, row - 1, width, height);
        RunRow(lc, 6, row, row - 2, width, height);
        RunRow(lc, 7, row, row - 3, width, height);
    }

    private void RunRow(VvcLocal lc, int stage, int job, int row, int width, int height)
    {
        if ((uint)row >= (uint)height) return;
        var above = stage >= FirstOrderedStage && job > 0 ? _rows[job - 1] : null;
        if (stage == LmcsStage)
        {
            above?.Await((stage + 1) * width);
            try { RunLmcs(lc, row, width); }
            catch (Exception e) { Fail(e, _parseJobs + ((long)job * StageCount + stage) * width); }
            _rows[job].Report((stage + 1) * width);
            return;
        }
        for (int rx = 0; rx < width; rx++)
        {
            above?.Await(stage * width + Math.Min(rx + 2, width));
            int rs = row * width + rx;
            if (_ctuSlice[rs] is { } sc && _ctuIndex[rs] < _ctuEp[rs].FailedAt)
            {
                if (stage == 2)
                {
                    try { RunStage(lc, sc, 1, rs, rx, row); }
                    catch (Exception e) { Fail(e, _parseJobs + ((long)job * StageCount + 1) * width + rx); }
                }
                try { RunStage(lc, sc, stage, rs, rx, row); }
                catch (Exception e) { Fail(e, _parseJobs + ((long)job * StageCount + stage) * width + rx); }
            }
            _rows[job].Report(stage * width + rx + 1);
        }
    }

    /// <summary>Whole rows of samples, which the hardware can prefetch.</summary>
    private void RunLmcs(VvcLocal lc, int row, int width)
    {
        int log2 = _fc.Ps.Sps.CtbLog2SizeY;
        for (int rx = 0, end; rx < width; rx = end + 1)
        {
            for (end = rx; end < width; end++)
            {
                int rs = row * width + end;
                if (_ctuSlice[rs] is not { } sc || sc.Sh.R.ShLmcsUsedFlag == 0 || _ctuIndex[rs] >= _ctuEp[rs].FailedAt) break;
                lc.Sc = sc;
            }
            if (end > rx) VvcLmcsFilter(lc, rx << log2, row << log2, end - rx << log2);
        }
    }

    private void RunStage(VvcLocal lc, SliceContext sc, int stage, int rs, int rx, int ry)
    {
        var fc = _fc;
        int log2 = fc.Ps.Sps.CtbLog2SizeY, x0 = rx << log2, y0 = ry << log2;
        bool deblock = sc.Sh.R.ShDeblockingFilterDisabledFlag == 0;
        lc.Sc = sc;
        switch (stage)
        {
            case 0:
                if (deblock) VvcDeblockBs(lc, rx, ry, rs);
                break;
            case 1: Err(VvcPredictInter(lc, rs)); break;
            case 2: Err(VvcReconstruct(lc, rs, rx, ry)); break;
            case LmcsStage: VvcLmcsFilter(lc, x0, y0, 1 << log2); break;
            case 4:
                if (!deblock) break;
                VvcDecodeNeighbour(lc, x0, y0, rx, ry, rs);
                VvcDeblockVertical(lc, x0, y0, rs);
                break;
            case 5:
                if (deblock)
                {
                    VvcDecodeNeighbour(lc, x0, y0, rx, ry, rs);
                    VvcDeblockHorizontal(lc, x0, y0, rs);
                }
                if (fc.SaoMask != 0) VvcSaoCopyCtbToHv(lc, rx, ry, ry == fc.Ps.Pps.CtbHeight - 1 ? 1 : 0);
                break;
            case 6:
                if (fc.SaoMask != 0)
                {
                    VvcDecodeNeighbour(lc, x0, y0, rx, ry, rs);
                    VvcSaoFilter(lc, x0, y0);
                }
                if (fc.AlfMask != 0) VvcAlfCopyCtuToHv(lc, x0, y0);
                break;
            default:
                if (fc.AlfMask == 0) break;
                VvcDecodeNeighbour(lc, x0, y0, rx, ry, rs);
                VvcAlfFilter(lc, x0, y0);
                break;
        }
    }
}
