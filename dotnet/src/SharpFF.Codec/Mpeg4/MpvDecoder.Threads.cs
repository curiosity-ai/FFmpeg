// Replacement for the frame threading of libavcodec/h263dec.c and mpeg4videodec.c (LGPL-2.1-or-later).
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

// The calling thread reads the bitstream of each frame and records its macroblocks; the jobs do motion compensation, dequantisation
// and the transform. So everything that depends on the frames before (predictors, vectors, workaround detection) is exactly as
// without threads. A frame that needs error concealment, which can change any part of the picture, is finished by the calling thread.
internal abstract partial class MpvDecoder
{
    /// <summary>One recorded macroblock; its vectors and coefficients are in <see cref="FrameWork"/>.</summary>
    private struct MbRecord
    {
        public short X, Y;
        public byte QScale, Dir, Type, Flags;
        public sbyte Last0, Last1, Last2, Last3, Last4, Last5;
    }

    private const int FlagIntra = 1, FlagInterlaced = 2, FlagAcPred = 4, FlagMcSel = 8, FlagSelect = 16;

    /// <summary>The progress of a picture and the number of pictures and jobs that use it; counted by the calling thread only.</summary>
    protected sealed class SharedProgress
    {
        public readonly RowProgress Rows = new();
        public int Refs;
    }

    private sealed class FrameWork(MpvDecoder owner, MpvDecoder worker) : FrameJob
    {
        public readonly MpvDecoder Worker = worker;
        public MbRecord[] Mbs = [];
        public int[] Vectors = [];
        public short[] Coeffs = [];
        public int Count, VectorCount, CoeffCount;

        protected internal override void Run() => Worker.Replay(this);

        protected internal override void Finish() => Worker.CurPic!.Progress!.Rows.Complete();

        protected internal override void Collect()
        {
            owner.Release(Worker.CurPic);
            owner.Release(Worker.LastPic);
            owner.Release(Worker.NextPic);
            Worker.CurPic = Worker.LastPic = Worker.NextPic = null;
        }
    }

    private FrameWork[]? _works;
    private FrameWork? _recording;
    private int _nextWork;
    /// <summary>The picture being decoded, unless a job completes it.</summary>
    private Picture? _undone;
    private readonly Stack<SharedProgress> _progressPool = new();
    // a worker's view of its three pictures
    private Picture? _view0, _view1, _view2;

    protected void StartJobs(int count, Func<MpvDecoder> worker)
    {
        UseFrameThreads(count);
        _works = new FrameWork[FrameThreadCount];
        for (int i = 0; i < _works.Length; i++) _works[i] = new(this, worker());
    }

    private SharedProgress NewProgress()
    {
        if (!_progressPool.TryPop(out var p)) p = new();
        p.Rows.Reset();
        p.Refs = 1;
        return p;
    }

    private void ReleaseProgress(ref SharedProgress? p)
    {
        if (p is not null && --p.Refs == 0) _progressPool.Push(p);
        p = null;
    }

    private void Release(Picture? view)
    {
        if (view is null) return;
        view.F.Unref();
        view.B0 = view.B1 = view.B2 = [];
        ReleaseProgress(ref view.Progress);
    }

    private static Picture? View(ref Picture? view, Picture? p)
    {
        if (p is null) return null;
        var v = view ??= new();
        v.F.Ref(p.F);
        (v.B0, v.B1, v.B2, v.O0, v.O1, v.O2) = (p.B0, p.B1, p.B2, p.O0, p.O1, p.O2);
        v.Progress = p.Progress;
        v.Progress!.Refs++;
        return v;
    }

    /// <summary>As many packets are in flight as there are works, so the next one in turn is free.</summary>
    private void StartRecording()
    {
        var w = _recording = _works![_nextWork];
        w.Count = w.VectorCount = w.CoeffCount = 0;
        if (w.Mbs.Length < MbNum)
        {
            w.Mbs = new MbRecord[MbNum];
            w.Vectors = new int[16 * MbNum];
            w.Coeffs = new short[64 * MbNum];
        }
        var d = w.Worker;
        d.CurPic = View(ref d._view0, CurPic);
        d.LastPic = View(ref d._view1, LastPic);
        d.NextPic = View(ref d._view2, NextPic);
        d.CopyFrameState(this);
    }

    /// <summary>Everything that <see cref="ReconstructPixels"/> needs and that is the same for the whole frame.</summary>
    protected virtual void CopyFrameState(MpvDecoder s)
    {
        (Width, Height, MbWidth, MbHeight, MbStride, HEdgePos, VEdgePos, LineSize, UvLineSize)
            = (s.Width, s.Height, s.MbWidth, s.MbHeight, s.MbStride, s.HEdgePos, s.VEdgePos, s.LineSize, s.UvLineSize);
        (PictType, NoRounding, QuarterSample, WorkaroundBugs, Mpeg2UnquantIntra, UnquantInter, XvidTransform)
            = (s.PictType, s.NoRounding, s.QuarterSample, s.WorkaroundBugs, s.Mpeg2UnquantIntra, s.UnquantInter, s.XvidTransform);
        s.IntraMatrix.CopyTo(IntraMatrix, 0);
        s.InterMatrix.CopyTo(InterMatrix, 0);
        s.IntraRasterEnd.CopyTo(IntraRasterEnd, 0);
        s.InterRasterEnd.CopyTo(InterRasterEnd, 0);
    }

    private void Record(FrameWork w)
    {
        // a macroblock that comes again overwrites pixels others may already use
        if (w.Count > 0 && (w.Count == MbNum || MbY * MbWidth + MbX <= w.Mbs[w.Count - 1].Y * MbWidth + w.Mbs[w.Count - 1].X))
        {
            StopRecording();
            ReconstructPixels();
            return;
        }
        ref var r = ref w.Mbs[w.Count++];
        (r.X, r.Y, r.QScale, r.Dir, r.Type) = ((short)MbX, (short)MbY, (byte)QScale, (byte)MvDir, (byte)MvType);
        int flags = (MbIntraFlag ? FlagIntra : 0) | (InterlacedDct ? FlagInterlaced : 0) | (AcPred ? FlagAcPred : 0) | (McSel ? FlagMcSel : 0);
        int[] last = BlockLastIndex;
        (r.Last0, r.Last1, r.Last2, r.Last3, r.Last4, r.Last5) = ((sbyte)last[0], (sbyte)last[1], (sbyte)last[2], (sbyte)last[3], (sbyte)last[4], (sbyte)last[5]);
        if (!MbIntraFlag)
        {
            for (int i = 0; i < 4; i++) flags |= FieldSelect[i] ? FlagSelect << i : 0;
            int n = VectorsPerDirection(MvType);
            for (int dir = 0; dir < 2; dir++)
            {
                if ((MvDir & DirForward << dir) == 0) continue;
                Mv.AsSpan(8 * dir, n).CopyTo(w.Vectors.AsSpan(w.VectorCount));
                w.VectorCount += n;
            }
        }
        r.Flags = (byte)flags;
        if (w.Coeffs.Length - w.CoeffCount < 6 * 64) Array.Resize(ref w.Coeffs, 2 * w.Coeffs.Length + 6 * 64);
        for (int i = 0; i < 6; i++)
        {
            int n = StoredCoeffs(last[i]);
            if (n == 1) w.Coeffs[w.CoeffCount] = Block[64 * i];
            else if (n != 0) Block.AsSpan(64 * i, 64).CopyTo(w.Coeffs.AsSpan(w.CoeffCount));
            w.CoeffCount += n;
        }
    }

    private static int VectorsPerDirection(int type) => type == Mv8x8 ? 8 : type == MvField ? 4 : 2;

    private int StoredCoeffs(int last) => MbIntraFlag ? last <= 0 && !AcPred ? 1 : 64 : last >= 0 ? 64 : 0;

    private void Replay(FrameWork w)
    {
        int vectors = 0, coeffs = 0, row = 0;
        var rows = CurPic!.Progress!.Rows;
        foreach (ref readonly var r in w.Mbs.AsSpan(0, w.Count))
        {
            if (r.Y != row) rows.Report((row = r.Y) - 1);
            (MbX, MbY, MvDir, MvType) = (r.X, r.Y, r.Dir, r.Type);
            SetQScale(r.QScale);
            int flags = r.Flags;
            (MbIntraFlag, InterlacedDct, AcPred, McSel) = ((flags & FlagIntra) != 0, (flags & FlagInterlaced) != 0, (flags & FlagAcPred) != 0, (flags & FlagMcSel) != 0);
            int[] last = BlockLastIndex;
            (last[0], last[1], last[2], last[3], last[4], last[5]) = (r.Last0, r.Last1, r.Last2, r.Last3, r.Last4, r.Last5);
            if (!MbIntraFlag)
            {
                for (int i = 0; i < 4; i++) FieldSelect[i] = (flags & FlagSelect << i) != 0;
                int n = VectorsPerDirection(MvType);
                for (int dir = 0; dir < 2; dir++)
                {
                    if ((MvDir & DirForward << dir) == 0) continue;
                    w.Vectors.AsSpan(vectors, n).CopyTo(Mv.AsSpan(8 * dir));
                    vectors += n;
                }
            }
            for (int i = 0; i < 6; i++)
            {
                int n = StoredCoeffs(last[i]);
                if (n == 1)
                {
                    var b = Block.AsSpan(64 * i, 64);
                    b.Clear();
                    b[0] = w.Coeffs[coeffs];
                }
                else if (n != 0) w.Coeffs.AsSpan(coeffs, 64).CopyTo(Block.AsSpan(64 * i));
                coeffs += n;
            }
            SetDest();
            ReconstructPixels();
        }
    }

    private void SetDest()
    {
        var p = CurPic!;
        Dest0 = p.O0 + MbY * 16 * LineSize + MbX * 16;
        Dest1 = p.O1 + MbY * 8 * UvLineSize + MbX * 8;
        Dest2 = p.O2 + MbY * 8 * UvLineSize + MbX * 8;
    }

    /// <summary>The rest of the frame is decoded by the calling thread, after what has been recorded.</summary>
    protected void StopRecording()
    {
        if (_recording is not { } w) return;
        _recording = null;
        WaitForJobs();
        w.Worker.Replay(w);
        w.Collect();
    }

    private void SubmitRecording()
    {
        var w = _recording!;
        _recording = null;
        _nextWork = (_nextWork + 1) % _works!.Length;
        SubmitJob(w);
    }

    /// <summary>Waits for the rows of a reference picture that the macroblock's vectors reach, with their interpolation and chroma.</summary>
    private void AwaitReference(int dir, Picture r)
    {
        if (r.Progress is not { } p) return;
        int row = MbHeight - 1;
        if (!McSel)
        {
            int n = VectorsPerDirection(MvType), max = int.MinValue;
            for (int i = 1; i < n; i += 2) max = Math.Max(max, Mv[8 * dir + i]);
            max >>= QuarterSample ? 2 : 1;
            if (MvType == MvField) max *= 2;
            row = Math.Clamp(MbY * 16 + 27 + max >> 4, 0, row);
        }
        p.Rows.Await(row);
    }
}
