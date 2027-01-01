// Port of the picture level control flow of libavcodec/h264_slice.c (h264_field_start, ff_h264_execute_decode_slices) (LGPL-2.1-or-later).
using SharpFF.Codec.Threading;
using SharpFF.Util;

namespace SharpFF.Codec.H264;

/// <summary>The macroblock tables of one picture that are not needed any more once it has been decoded.</summary>
internal sealed class H264PicContext
{
    // tables indexed by the biased mb_xy
    public readonly ushort[] SliceTable, CbpTable;
    public readonly byte[] NonZeroCount, ChromaPredModeTable, DirectTable, ListCounts;
    public readonly int[] Mb2bXy, Mb2brXy;
    /// <summary>Four values per macroblock, see <see cref="H264Slice.MarkMotion"/>.</summary>
    public readonly int[] WholeMotion;
    /// <summary>[((slice &amp; 31) * 2 + list) * 64 + 2 + ref]; MBAFF entries start at 20.</summary>
    public readonly int[] Ref2Frm = new int[32 * 2 * 64];
    public readonly int MbWidth, MbHeight, MbStride, BStride;
    public readonly H264ErrorResilience Er;
    /// <summary>-err_detect explode.</summary>
    public readonly bool Explode;
    /// <summary>-ec: FF_EC_GUESS_MVS (1), FF_EC_DEBLOCK (2), FF_EC_FAVOR_INTER (256).</summary>
    public readonly int Concealment;
    /// <summary>
    /// Damaged parts of a picture must be zero, as it depends on timing which buffer is recycled. Without threads they keep the content of
    /// the buffer, as in C.
    /// </summary>
    public readonly bool Threaded;
    private int _refs;

    public int MbBias => 2 * MbStride + 1;

    public H264PicContext(int mbWidth, int mbHeight, bool explode, int concealment, bool threaded)
    {
        (Explode, Concealment, Threaded) = (explode, concealment, threaded);
        (MbWidth, MbHeight, MbStride, BStride) = (mbWidth, mbHeight, mbWidth + 1, 4 * mbWidth);
        int n = MbStride * (MbHeight + 3) + 2;
        SliceTable = new ushort[n];
        SliceTable.AsSpan().Fill(0xFFFF);
        NonZeroCount = new byte[n * 48];
        CbpTable = new ushort[n];
        ChromaPredModeTable = new byte[n];
        DirectTable = new byte[n * 4];
        ListCounts = new byte[n];
        Mb2bXy = new int[n];
        WholeMotion = new int[4 * n];
        Mb2brXy = new int[n];
        for (int y = 0; y < MbHeight; y++)
            for (int x = 0; x < MbWidth; x++)
            {
                int xy = x + y * MbStride;
                Mb2bXy[xy + MbBias] = 4 * x + 4 * y * BStride;
                Mb2brXy[xy + MbBias] = 8 * (xy % (2 * MbStride));
            }
        Er = new(this);
    }

    public void AddRef() => Interlocked.Increment(ref _refs);
    public bool Release() => Interlocked.Decrement(ref _refs) == 0;

    /// <summary>Forgets the slices from macroblock <paramref name="start"/> of the frame or field on.</summary>
    public void StartFieldFrom(int structure, bool mbaff, int start)
    {
        int first = start / MbWidth * (mbaff ? 2 : 1);
        for (int row = first, x = start % MbWidth, step = structure == Pict.Frame ? 1 : 2, y = row * step + (structure == Pict.Bottom ? 1 : 0);
             y < MbHeight; y += step)
        {
            SliceTable.AsSpan(MbBias + y * MbStride + x, MbWidth - x).Fill(0xFFFF);
            if (++row >= first + (mbaff ? 2 : 1)) x = 0;
        }
    }

    /// <summary>Forgets the slices of a frame or field.</summary>
    public void StartField(int structure)
    {
        if (structure != Pict.Frame)
        {
            for (int i = structure == Pict.Bottom ? 1 : 0; i < MbHeight; i++)
                SliceTable.AsSpan(MbBias + i * MbStride, MbStride - (i + 1 == MbHeight ? 1 : 0)).Fill(0xFFFF);
        }
        else SliceTable.AsSpan(MbBias, MbHeight * MbStride - 1).Fill(0xFFFF);
    }
}

/// <summary>
/// What a packet leaves to be done after its headers have been parsed and the reference pictures have been managed: decoding slices,
/// concealing errors. Used with threads only; otherwise the decoder does these steps immediately.
/// </summary>
internal sealed class H264Job(H264Decoder owner, SliceThreads? slices) : FrameJob, ISliceWork
{
    private enum Step { Picture, Slice, Conceal, Clear, MissingField, RepeatField, Grain }

    private struct Item
    {
        public Step Step;
        public H264Picture? Pic;
        public int Structure;
        public bool NewFrame;
        public H264PicContext? Context;
        public H264Slice? Slice;
        public H264Ref LastRef;
    }

    public readonly H264Packet Packet = new();
    private Item[] _items = new Item[16];
    private readonly List<H264Picture> _held = [];
    private readonly List<PicTables> _heldTables = [];
    private int _count, _current;
    /// <summary>Index of the item that started the picture being decoded, or -1.</summary>
    private int _picture = -1;
    private bool _merged;
    private int _nextMb;
    /// <summary>See <see cref="H264Slice.SetResidue"/>.</summary>
    private readonly int[] _residue = new int[3 * 256 + 64];
    private bool _hasResidue;
    private int _cbp;

    // slices decoded in parallel
    private const int MaxBatch = 31; // see H264PicContext.Ref2Frm
    private H264Slice?[] _lanes = [];
    private readonly bool[] _sliceOk = new bool[MaxBatch];
    private int _batch;

    public bool IsEmpty => _count == 0;

    private ref Item Add(Step step)
    {
        if (_count == _items.Length) Array.Resize(ref _items, 2 * _count);
        ref var i = ref _items[_count++];
        i.Step = step;
        return ref i;
    }

    /// <summary>Keeps a picture and its motion data alive until the job has ended.</summary>
    private void Hold(H264Picture p)
    {
        if (_held.Contains(p)) return;
        p.AddHold();
        p.Tables!.AddHold();
        _held.Add(p);
        _heldTables.Add(p.Tables);
    }

    public void AddPicture(H264Picture pic, int structure, bool newFrame, H264PicContext context)
    {
        Hold(pic);
        context.AddRef();
        ref var i = ref Add(Step.Picture);
        (i.Pic, i.Structure, i.NewFrame, i.Context) = (pic, structure, newFrame, context);
    }

    private void HoldReferences(H264Slice s)
    {
        for (int list = 0; list < 2; list++)
            for (int i = 0; i < Math.Max(s.RefCount[list], 1); i++)
                if (s.RefList[list * 48 + i].Parent is { InUse: true, Tables: not null } p) Hold(p);
    }

    public void AddSlice(H264Slice s)
    {
        HoldReferences(s);
        Add(Step.Slice).Slice = s;
    }

    /// <param name="s">State of the last slice header.</param>
    /// <param name="last">Replaces the references if the last slice has none.</param>
    /// <param name="lastPicture">The picture of <paramref name="last"/>.</param>
    public void AddConcealment(H264Slice s, in H264Ref last, H264Picture? lastPicture)
    {
        // what is left from earlier slices may have been recycled
        for (int list = 0; list < 2; list++)
            if (s.RefList[list * 48].Parent is { InUse: false }) s.RefList[list * 48] = default;
        HoldReferences(s);
        ref var i = ref Add(Step.Conceal);
        i.Slice = s;
        i.LastRef = default;
        if (last.Parent is null || s.RefCount[0] != 0) return;
        i.LastRef = last;
        i.LastRef.Parent = lastPicture;
        Hold(lastPicture!);
    }

    /// <summary>The last picture has no slices.</summary>
    public void AddClear() => Add(Step.Clear);

    /// <summary>The other field of a picture did not arrive.</summary>
    public void AddMissingField(H264Picture pic, int structure)
    {
        Hold(pic);
        ref var i = ref Add(Step.MissingField);
        (i.Pic, i.Structure) = (pic, structure);
    }

    /// <summary>The picture is complete and gets its film grain.</summary>
    public void AddGrain(H264Picture pic)
    {
        Hold(pic);
        Add(Step.Grain).Pic = pic;
    }

    /// <summary>Copies the only field of a frame into the lines of the other one.</summary>
    public void AddRepeatField(H264Picture pic, int structure)
    {
        Hold(pic);
        ref var i = ref Add(Step.RepeatField);
        (i.Pic, i.Structure) = (pic, structure);
    }

    // ------------------------------------------------------------------ worker

    protected internal override void Run()
    {
        while (_current < _count)
        {
            ref var i = ref _items[_current];
            switch (i.Step)
            {
                case Step.Picture:
                    EndPicture();
                    StartPicture(i);
                    _current++;
                    break;
                case Step.Slice:
                    int n = 1;
                    if (slices is not null)
                        while (n < MaxBatch && _current + n < _count && _items[_current + n].Step == Step.Slice) n++;
                    if (n < 2 || !DecodeParallel(n))
                        for (int j = 0; j < n; j++) DecodeSlice(_items[_current + j].Slice!);
                    _current += n;
                    break;
                case Step.Conceal:
                    if (_picture >= 0)
                    {
                        Merge();
                        i.Slice!.WaitForReferences = true;
                        i.Slice.SetResidue(_residue, _hasResidue, _cbp);
                        _items[_picture].Context!.Er.FrameEnd(i.Slice!, _items[_picture].Pic!, _items[_picture].Structure, i.LastRef);
                        _hasResidue = i.Slice.GetResidue(_residue);
                    }
                    _current++;
                    break;
                case Step.Clear:
                    if (_picture >= 0) _items[_picture].Context!.Er.ClearMissing(_items[_picture].Pic!, _items[_picture].Structure);
                    _current++;
                    break;
                case Step.MissingField:
                    EndPicture();
                    CompleteField(i.Pic!, i.Structure);
                    _current++;
                    break;
                case Step.Grain:
                    EndPicture();
                    i.Pic!.ApplyGrain();
                    _current++;
                    break;
                default:
                    EndPicture();
                    H264Decoder.RepeatField(i.Pic!, i.Structure);
                    _current++;
                    break;
            }
        }
        EndPicture();
    }

    public static void CompleteField(H264Picture pic, int structure)
    {
        // in C the lines are undefined until the frame is output, see H264Decoder.FinalizeFrame
        pic.Progress[2 - structure].Await(RowProgress.Done);
        H264Decoder.RepeatField(pic, structure ^ Pict.Frame);
        if (pic.Tables!.Predecessor is not null)
        {
            pic.Tables.MarkUnwritten(structure);
            pic.Tables.Merge(structure);
        }
        pic.Complete(structure);
        pic.Tables.Complete(structure);
    }

    private void StartPicture(in Item i)
    {
        _picture = _current;
        _merged = false;
        _nextMb = 0;
        // the fields of a frame share their context
        if (!i.NewFrame && i.Structure != Pict.Frame) i.Pic!.Progress[2 - i.Structure].Await(RowProgress.Done);
        if (i.NewFrame) i.Context!.Er.FrameStart();
        i.Context!.StartField(i.Structure);
        i.Pic!.Tables!.MarkUnwritten(i.Structure);
    }

    private void Merge()
    {
        if (_merged) return;
        _merged = true;
        ref var p = ref _items[_picture];
        p.Pic!.Tables!.Merge(p.Structure);
    }

    private void EndPicture()
    {
        if (_picture < 0) return;
        Merge();
        ref var p = ref _items[_picture];
        p.Pic!.Complete(p.Structure);
        p.Pic.Tables!.Complete(p.Structure);
        _picture = -1;
    }

    private void DecodeSlice(H264Slice s)
    {
        ref var p = ref _items[_picture];
        // Other pictures may use rows only if nothing can change them any more. This needs slices in order and without gaps.
        bool report = _nextMb >= 0 && s.FirstMbAddr == _nextMb;
        s.ReportTo = report ? p.Pic : null;
        s.WaitForReferences = true;
        s.SetResidue(_residue, _hasResidue, _cbp);
        s.DecodeSlice(p.Context!);
        _hasResidue = s.GetResidue(_residue);
        _cbp = s.LastCbp;
        s.ReportTo = null;
        _nextMb = report ? s.EndAddress : -1;
        // The entries of the damaged macroblock are still markers, but the loop filter of other slices may look at them.
        if (s.EndAddress < 0) Merge();
        if (_nextMb < 0) return;
        int w = p.Context!.MbWidth, rows = p.Context.MbHeight >> (s.IsMbaff || p.Structure != Pict.Frame ? 1 : 0), size = s.IsMbaff ? 32 : 16;
        p.Pic!.Report(p.Structure, _nextMb >= w * rows ? size * rows : _nextMb / w * size - 8);
    }

    // ------------------------------------------------------------------ slice threads

    /// <summary>
    /// Decodes slices in parallel, then filters the edges between them. If the slices do not exactly follow each other the picture is
    /// damaged; then false is returned, and everything has to be done again in order.
    /// </summary>
    private bool DecodeParallel(int count)
    {
        ref var p = ref _items[_picture];
        for (int j = 0; j < count; j++)
        {
            var s = _items[_current + j].Slice!;
            if (s.DataPartitioning || (j > 0 && s.FirstMbAddr <= _items[_current + j - 1].Slice!.FirstMbAddr)) return false;
        }
        var first = _items[_current].Slice!;
        int start = first.FirstMbAddr;
        if (_nextMb < 0 || _nextMb > start || _hasResidue) return false;
        if (_lanes.Length == 0) _lanes = new H264Slice?[slices!.Count];
        _batch = _current;
        slices!.Execute(this, count);
        for (int j = 0; j < count; j++)
        {
            var s = _items[_current + j].Slice!;
            bool ok = _sliceOk[j] && s.EndAddress >= 0;
            if (ok && j + 1 < count)
            {
                ok = s.EndAddress == _items[_current + j + 1].Slice!.FirstMbAddr;
            }
            if (ok) continue;
            p.Context!.StartFieldFrom(p.Structure, first.IsMbaff, start);
            p.Pic!.Tables!.MarkUnwritten(p.Structure, first.IsMbaff, start, true);
            _nextMb = -1;
            return false;
        }
        for (int j = 0; j < count; j++) _items[_current + j].Slice!.FinishParallel(p.Context!);
        _nextMb = _items[_current + count - 1].Slice!.EndAddress;
        return true;
    }

    void ISliceWork.RunSlice(int index, int thread)
    {
        _sliceOk[index] = false;
        var s = _items[_batch + index].Slice!;
        var lane = _lanes[thread] ??= new(owner);
        lane.PrepareTables();
        lane.CopyFrom(s);
        lane.SetResidue(_residue, false);
        lane.DecodeUnfiltered(_items[_picture].Context!, s);
        _sliceOk[index] = !lane.HasResidue; // the next slice would need it
    }

    // ------------------------------------------------------------------ clean-up

    protected internal override void Finish()
    {
        for (int k = 0; k < _count; k++)
        {
            ref var i = ref _items[k];
            // completes also what an exception has skipped
            if (i.Step is Step.Picture or Step.MissingField)
            {
                i.Pic!.Complete(i.Structure);
                i.Pic.Tables!.Complete(i.Structure);
            }
            if (i.Context is not null) owner.ReleaseContext(i.Context);
            if (i.Slice is not null) owner.RecycleSlice(i.Slice);
            i = default;
        }
        for (int k = 0; k < _held.Count; k++)
        {
            _heldTables[k].ReleaseHold();
            owner.ReleaseHold(_held[k]);
        }
        _held.Clear();
        _heldTables.Clear();
        _count = _current = 0;
        _picture = -1;
        if (slices is null) _hasResidue = false;
    }
}
