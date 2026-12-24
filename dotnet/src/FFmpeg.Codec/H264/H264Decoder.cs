// Port of libavcodec/h264dec.c and the frame-level half of h264_slice.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec.Threading;
using FFmpeg.Util;

namespace FFmpeg.Codec.H264;

/// <summary>H264Context: parameter sets, DPB, reference marking and output order.</summary>
internal sealed partial class H264Decoder : Decoder
{
    public const int MaxPictureCount = 36, MaxDpbFrames = 16;
    public const int RecoveredIdr = 1, RecoveredSei = 2, RecoveredHeuristic = 4;

    public readonly H264ParamSets Ps = new();
    public readonly H264Sei Sei = new();
    private H264Packet _pkt;
    public readonly H264Slice Slice;

    private readonly H264Picture[] _dpb = new H264Picture[MaxPictureCount];
    private readonly H264Picture _lastPicForEc = new();
    private Stack<PicTables> _tablePool = new();
    private readonly List<PicTables> _spareTables = [];
    /// <summary>The reference held by h->cur_pic, released when the next picture has been allocated.</summary>
    private PicTables? _curTables;
    public H264Picture? CurPic;
    private H264Picture? _nextOutputPic;

    public readonly H264Picture?[] ShortRef = new H264Picture?[34], LongRef = new H264Picture?[32];
    public readonly H264Picture?[] DelayedPic = new H264Picture?[MaxDpbFrames + 2 + 1];
    public int ShortRefCount, LongRefCount;
    public readonly H264Ref[] DefaultRef = new H264Ref[2];
    public readonly int[] LastPocs = new int[MaxDpbFrames];
    private int _nextOutputedPoc = int.MinValue;
    public readonly Mmco[] Mmcos = new Mmco[H264Slice.MaxMmco];
    public int NbMmco;
    public bool ExplicitRefMarking, MmcoReset;
    public H264Poc Poc;

    /// <summary>avctx->has_b_frames.</summary>
    public int HasBFrames { get => Par.VideoDelay; private set => Par.VideoDelay = value; }
    public override int NumReorderFrames => Ps.Sps?.NumReorderFrames ?? -1;
    public override int References => Ps.Sps?.RefFrameCount ?? 1;
    public override (int Width, int Height) CodedSize => Ps.Sps is { } s ? (16 * s.MbWidth, 16 * s.MbHeight) : default;
    public override (string Name, string Value)[] ExportedOptions =>
        [("is_avc", _isAvc ? "true" : "false"), ("nal_length_size", _nalLengthSize.ToString(System.Globalization.CultureInfo.InvariantCulture))];
    private readonly int _hasBFramesFromCaller;
    private readonly bool _outputCorrupt;
    private int _widthFromCaller, _heightFromCaller;
    private int _codedWidth, _codedHeight;
    private int _frameWidth, _frameHeight, _cropLeft, _cropRight, _cropTop, _cropBottom;
    public int MbWidth, MbHeight, MbNum, MbStride, BStride;
    public int ChromaFormatIdc = -1, BitDepth, PixelShift;
    public bool ContextInitialized;

    public int PictureStructure = Pict.Frame;
    public bool FirstField, Droppable, MbAffFrame, PictureIdr;
    private int _missingFields;
    public int CurrentSlice;
    public int FrameRecovered, RecoveryFrame = -1;
    private bool _validRecoveryPoint;
    public bool HasRecoveryPoint, NonGray;
    private bool _prevInterlaced = true;
    private bool _hasSlice;
    private int _nalUnitType;
    private bool _isAvc;
    private int _nalLengthSize;
    public int X264Build = -1;
    public bool BugDpNnz;

    // sps_history
    private readonly uint[] _spsSeen = new uint[H264ParamSets.MaxSps + 1];
    private int _spsCount, _spsMaxDepth;
    private uint _spsActiveCrc;
    private bool _spsCanReset = true;

    /// <summary>Tables of the current picture. Without threads this is always the same object.</summary>
    private H264PicContext _ctx = null!;

    // threads
    private readonly SliceThreads? _sliceThreads;
    /// <summary>The packets are only parsed here, <see cref="_job"/> does the rest.</summary>
    private readonly bool _deferred;
    private readonly H264Job[] _jobs;
    private H264Job _job;
    private int _nextJob;
    private readonly Stack<H264Slice> _slicePool = new();
    private readonly Stack<H264PicContext> _contextPool = new();
    private readonly Stack<H264Picture> _picturePool = new();
    /// <summary>The last picture for which a job was queued; its second field may be missing.</summary>
    private H264Picture? _openPic;
    /// <summary>A frame that is output with one field. The other one may still come, but must not change what was output.</summary>
    private Frame? _unpaired;

    // timing (guess_correct_pts)
    private long _lastPts = long.MinValue, _lastDts = long.MinValue;
    private long _faultyPts, _faultyDts;
    private Packet? _packet;
    private readonly bool _exportVectors, _exportQuantisers;

    public bool FieldPic => PictureStructure != Pict.Frame;
    public bool FieldOrMbaff => MbAffFrame || PictureStructure != Pict.Frame;

    public H264Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        for (int i = 0; i < _dpb.Length; i++) _dpb[i] = new();
        Slice = new(this);
        Sei.Common.PreferPacket = Hdr.SideDataPreference.Parse(options);
        // An error must end the packet at once with -err_detect explode, before the next slice is parsed
        (_exportVectors, _exportQuantisers) = (SideDataExport.WantsVectors(options), SideDataExport.WantsQuantisers(options));
        // the tables of a picture are complete when it is output only without threads
        bool threads = !Explode && !_exportVectors && !_exportQuantisers;
        if (threads && options.FrameThreads) UseFrameThreads(options.Threads);
        else if (threads && options.SliceThreads && options.Threads > 1) _sliceThreads = new(options.Threads);
        _deferred = HasFrameThreads || _sliceThreads is not null;
        _jobs = new H264Job[FrameThreadCount];
        for (int i = 0; i < _jobs.Length; i++) _jobs[i] = new(this, _sliceThreads);
        _job = _jobs[0];
        _pkt = _job.Packet;
        _outputCorrupt = (options.TryGetValue("flags", out var flags) && flags.Contains("output_corrupt")) ||
            (options.TryGetValue("flags2", out var flags2) && flags2.Contains("showall"));
        _widthFromCaller = Par.Width;
        _heightFromCaller = Par.Height;
        _hasBFramesFromCaller = Par.VideoDelay;
        Par.PixelFormat = PixelFormat.None;
        Poc.PrevPocMsb = 1 << 16;
        Poc.PrevFrameNum = -1;
        LastPocs.AsSpan().Fill(int.MinValue);
        if (Par.ExtraData.Length > 0 && !H264ParseUtil.DecodeExtradata(Par.ExtraData, Ps, ref _isAvc, ref _nalLengthSize, Explode) && Explode)
            throw FFmpegException.InvalidData("Error decoding the extradata");
        FlushChange();
    }

    /// <summary>idr().</summary>
    private void Idr()
    {
        RemoveAllRefs();
        Poc.PrevFrameNum = Poc.PrevFrameNumOffset = 0;
        Poc.PrevPocMsb = 1 << 16;
        Poc.PrevPocLsb = -1;
        LastPocs.AsSpan().Fill(int.MinValue);
    }

    /// <summary>ff_h264_flush_change.</summary>
    private void FlushChange()
    {
        _nextOutputedPoc = int.MinValue;
        _prevInterlaced = true;
        Idr();
        Poc.PrevFrameNum = -1;
        if (CurPic is not null)
        {
            CurPic.Reference = 0;
            int j = 0;
            for (int i = 0; DelayedPic[i] is not null; i++)
                if (DelayedPic[i] != CurPic) DelayedPic[j++] = DelayedPic[i];
            DelayedPic[j] = null;
        }
        UnrefLastPic();
        FirstField = false;
        RecoveryFrame = -1;
        FrameRecovered = 0;
        CurrentSlice = 0;
        MmcoReset = true;
    }

    protected override void ResetState()
    {
        CloseOpenPicture();
        Array.Clear(DelayedPic);
        FlushChange();
        Sei.Reset();
        foreach (ref var p in _dpb.AsSpan()) Unref(ref p);
        _curTables?.Release();
        _curTables = null;
        CurPic = null;
        NonGray = false;
        ContextInitialized = false;
        _spsCanReset = true;
        _lastPts = _lastDts = long.MinValue;
        _faultyPts = _faultyDts = 0;
    }

    protected override void Dispose(bool disposing)
    {
        Array.Clear(DelayedPic);
        foreach (ref var p in _dpb.AsSpan()) Unref(ref p);
        UnrefLastPic();
        foreach (var j in _jobs) j.Packet.Dispose();
        _sliceThreads?.Dispose();
        base.Dispose(disposing);
    }

    protected override void Drain()
    {
        _packet = null;
        CloseOpenPicture();
        UnrefLastPic();
        while (SendNextDelayedFrame()) { }
    }

    protected override void Decode(Packet packet)
    {
        if (!_deferred)
        {
            DecodePacket(packet);
            return;
        }
        // as many packets are in flight as there are jobs, so the next one in turn has ended
        _job = _jobs[_nextJob];
        _nextJob = (_nextJob + 1) % _jobs.Length;
        _pkt = _job.Packet;
        _unpaired = null;
        try
        {
            DecodePacket(packet);
        }
        finally
        {
            if (!_job.IsEmpty)
            {
                if (HasFrameThreads)
                {
                    SubmitJob(_job);
                    if (_unpaired is not null) WaitForJobs();
                }
                else
                    try { _job.Run(); }
                    finally { _job.Finish(); }
            }
            _unpaired?.MakeWritable();
        }
    }

    private void DecodePacket(Packet packet)
    {
        _packet = packet;
        UnrefLastPic();
        ReadOnlySpan<byte> buf = packet.Data;
        if (buf.IsEmpty)
        {
            SendNextDelayedFrame();
            return;
        }
        if (packet.GetSideData(1) is { } extra) // AV_PKT_DATA_NEW_EXTRADATA
            H264ParseUtil.DecodeExtradata(extra, Ps, ref _isAvc, ref _nalLengthSize, Explode);
        if (_isAvc && buf.Length >= 9 && buf[0] == 1 && buf[2] == 0 && (buf[4] & 0xFC) == 0xFC && H264ParseUtil.IsAvccExtradata(buf))
        {
            if (!H264ParseUtil.DecodeExtradata(buf, Ps, ref _isAvc, ref _nalLengthSize, Explode)) throw FFmpegException.InvalidData("invalid avcC packet");
            return;
        }
        DecodeNalUnits(buf);
        if (CurPic is null && _nalUnitType == NalType.EndSequence)
        {
            SendNextDelayedFrame();
            return;
        }
        if (CurPic is null || !_hasSlice)
        {
            if (buf.Length >= 4 && buf[..4].SequenceEqual("Q264"u8)) return;
            throw FFmpegException.InvalidData("no frame!");
        }
        if (!FieldEnd(false)) throw FFmpegException.InvalidData("error in the reference picture marking");
        if (_nextOutputPic is not null) FinalizeFrame(_nextOutputPic);
        UnrefLastPic();
    }

    /// <summary>ff_er_frame_end, after the last slice of a frame or field.</summary>
    private void ConcealErrors(bool useReferences)
    {
        _undecoded = null;
        Slice.Capture();
        if (!useReferences) Slice.RefCount[0] = 0;
        var last = _lastPicForEc.InUse ? H264Ref.From(_lastPicForEc) : default;
        if (last.Parent is not null && FieldPic) last.AsField(PictureStructure);
        if (_deferred) _job.AddConcealment(CopySlice(), last, _lastPicForEc.Origin);
        else _ctx.Er.FrameEnd(Slice, CurPic!, PictureStructure, last);
    }

    /// <summary>The picture that has been started, until its slices have been queued.</summary>
    private H264Picture? _undecoded;

    /// <summary>Gives a picture without any valid slice a defined content.</summary>
    private void ClearUndecoded()
    {
        if (_undecoded is not { } p) return;
        _undecoded = null;
        if (!p.InUse) return;
        if (_deferred) _job.AddClear();
        else _ctx.Er.ClearMissing(p, PictureStructure);
    }

    private bool DecodeSpsNal(in H264Nal nal, ReadOnlySpan<byte> buf) =>
        H264ParseUtil.DecodeSpsNal(_pkt, nal, buf, Ps, Par.CodecTag);

    /// <summary>decode_nal_units.</summary>
    private void DecodeNalUnits(ReadOnlySpan<byte> buf)
    {
        bool idrCleared = false;
        _hasSlice = false;
        _nalUnitType = 0;
        CurrentSlice = 0;
        if (!FirstField)
        {
            CurPic = null;
            Sei.Reset();
        }
        if (_nalLengthSize == 4)
        {
            if (buf.Length > 8 && BinaryPrimitives.ReadUInt32BigEndian(buf) == 1 && BinaryPrimitives.ReadUInt32BigEndian(buf[5..]) > (uint)buf.Length)
                _isAvc = false;
            else if (buf.Length > 3 && BinaryPrimitives.ReadUInt32BigEndian(buf) is > 1 and var n && n <= (uint)buf.Length)
                _isAvc = true;
        }
        if (!_pkt.Split(buf, _isAvc, _nalLengthSize)) throw FFmpegException.InvalidData("Error splitting the input into NAL units");

        string? failed = null;
        for (int i = 0; i < _pkt.Count; i++)
        {
            ref var nal = ref _pkt.Nals[i];
            _nalUnitType = nal.Type;
            switch (nal.Type)
            {
                case NalType.IdrSlice:
                    if ((_pkt.Rbsp[nal.Offset + 1] & 0xFC) == 0x98)
                    {
                        _nextOutputedPoc = int.MinValue;
                        failed = "Invalid inter IDR frame";
                        goto end;
                    }
                    if (!idrCleared) Idr();
                    idrCleared = true;
                    HasRecoveryPoint = true;
                    goto case NalType.Slice;
                case NalType.Slice:
                case NalType.Dpa:
                {
                    _hasSlice = true;
                    if (nal.Type == NalType.Dpa) BugDpNnz = true;
                    int r = QueueDecodeSlice(nal);
                    if (r <= 0)
                    {
                        if (r < 0) Slice.RefCount[0] = Slice.RefCount[1] = 0;
                        if (r == 0 || !Explode) break;
                        failed = "decode_slice_header error";
                        goto end;
                    }
                    if (nal.Type == NalType.Dpa)
                        while (i + 1 < _pkt.Count && _pkt.Nals[i + 1].Type is NalType.Dpb or NalType.Dpc &&
                               Slice.AttachPartition(_pkt.Payload(_pkt.Nals[i + 1]), _pkt.Nals[i + 1].Type)) i++;
                    Slice.Capture();
                    if (_deferred) _job.AddSlice(CopySlice());
                    else if (!Slice.DecodeSlice(_ctx) && Explode)
                    {
                        failed = "error decoding a slice";
                        goto end;
                    }
                    break;
                }
                case NalType.Sei:
                {
                    var gb = _pkt.Payload(nal);
                    bool ok = Sei.Decode(ref gb, Ps);
                    HasRecoveryPoint |= Sei.RecoveryFrameCnt != -1;
                    if (ok || !Explode) break;
                    failed = "invalid SEI";
                    goto end;
                }
                case NalType.Sps:
                    DecodeSpsNal(nal, buf);
                    break;
                case NalType.Pps:
                {
                    var gb = _pkt.Payload(nal);
                    if (Ps.DecodePps(ref gb) || !Explode) break;
                    failed = "invalid picture parameter set";
                    goto end;
                }
            }
        }
    end:
        if (CurrentSlice != 0 && CurPic is not null) ConcealErrors(Slice.RefCount[0] != 0);
        ClearUndecoded();
        if (failed is not null) throw FFmpegException.InvalidData(failed);
    }

    /// <summary>ff_h264_field_end; false on an error that must not be ignored.</summary>
    private bool FieldEnd(bool inSetup)
    {
        bool ok = true;
        if (!Droppable)
        {
            ok = ExecuteRefPicMarking() || !Explode;
            Poc.PrevPocMsb = Poc.PocMsb;
            Poc.PrevPocLsb = Poc.PocLsb;
        }
        Poc.PrevFrameNumOffset = Poc.FrameNumOffset;
        Poc.PrevFrameNum = Poc.FrameNum;
        CurrentSlice = 0;
        if (!inSetup && CurPic is { NeedsGrain: true } cur && (!FieldPic || !FirstField))
        {
            if (_deferred) _job.AddGrain(cur);
            else cur.ApplyGrain();
        }
        return ok;
    }

    private long GuessPts(long pts, long dts)
    {
        if (dts != FFConst.NoPts)
        {
            if (dts <= _lastDts) _faultyDts++;
            _lastDts = dts;
        }
        else if (pts != FFConst.NoPts) _lastDts = pts;
        if (pts != FFConst.NoPts)
        {
            if (pts <= _lastPts) _faultyPts++;
            _lastPts = pts;
        }
        else if (dts != FFConst.NoPts) _lastPts = dts;
        return (_faultyPts <= _faultyDts || dts == FFConst.NoPts) && pts != FFConst.NoPts ? pts : dts;
    }

    /// <summary>finalize_frame and output_frame.</summary>
    private bool FinalizeFrame(H264Picture o)
    {
        if (o.Recovered == 0 && !_outputCorrupt) return false; // skip_gray defaults to 0
        var dst = NewFrame();
        if (o.FieldPoc[0] == int.MaxValue || o.FieldPoc[1] == int.MaxValue)
        {
            int field = o.FieldPoc[0] == int.MaxValue ? Pict.Bottom : Pict.Top;
            // The other jobs that use the picture must see it as they would without threads.
            if (_deferred) WaitForJobs();
            if (_deferred && !_job.IsEmpty) _job.AddRepeatField(o, field);
            else RepeatField(o, field);
            if (HasFrameThreads) _unpaired = dst;
        }
        dst.Ref(o.NeedsGrain ? o.GrainFrame : o.F);
        if (o.NeedsGrain) dst.CopyProps(o.F);
        if (Sei.StereoMode is { } mode) (dst.Metadata ??= [])["stereo_mode"] = mode;
        if (o.SeiRecoveryFrameCnt == 0) dst.Flags |= FrameFlags.Key;
        ApplyCropping(dst);
        dst.PktDts = _packet?.Dts ?? FFConst.NoPts;
        if ((dst.Flags & FrameFlags.Discard) == 0) dst.BestEffortTimestamp = GuessPts(dst.Pts, dst.PktDts);
        if (_exportVectors || _exportQuantisers) Export(o, dst);
        Output(dst);
        return true;
    }

    private void Export(H264Picture o, Frame f)
    {
        var t = o.Tables!;
        int bias = 2 * MbStride + 1;
        if (_exportQuantisers) SideDataExport.AddQuantisers(f, SideDataExport.H264, o.Pps!.InitQp, o.Pps.ChromaQpOffset0, o.Pps.ChromaQpOffset1, t.Qscale.AsSpan(bias), MbWidth, MbHeight, MbStride);
        if (_exportVectors) SideDataExport.AddVectors(f, t.MbType.AsSpan(bias), MbWidth, MbHeight, MbStride, t.Mv[0], t.Mv[1], BStride, 2, 2, Mb.L0, Mb.L1);
    }

    /// <summary>Copies the only field of a frame, <paramref name="structure"/>, into the lines of the other one.</summary>
    public static void RepeatField(H264Picture o, int structure)
    {
        int field = structure == Pict.Bottom ? 1 : 0;
        var d = PixelFormats.Get(o.F.PixelFormat);
        for (int p = 0; p < o.F.PlaneCount; p++)
        {
            int line = d.LineSize(p, o.F.Width);
            int rows = d.PlaneHeight(p, o.F.Height >> 1);
            for (int y = 0; y < rows; y++) o.F.Row(p, 2 * y + field, line).CopyTo(o.F.Row(p, 2 * y + (field ^ 1), line));
        }
    }

    private static void ApplyCropping(Frame f)
    {
        if ((f.CropLeft | f.CropRight | f.CropTop | f.CropBottom) == 0) return;
        var d = PixelFormats.Get(f.PixelFormat);
        if (f.CropLeft + f.CropRight < f.Width && f.CropTop + f.CropBottom < f.Height)
        {
            var planes = f.Planes;
            for (int p = 0; p < planes.Length; p++)
            {
                bool c = p is 1 or 2;
                planes[p].Offset += (f.CropTop >> (c ? d.Log2ChromaH : 0)) * planes[p].Stride +
                                    (f.CropLeft >> (c ? d.Log2ChromaW : 0)) * d.Comp[0].Step;
            }
            f.Width -= f.CropLeft + f.CropRight;
            f.Height -= f.CropTop + f.CropBottom;
        }
        f.CropLeft = f.CropRight = f.CropTop = f.CropBottom = 0;
    }

    private int SelectNext(out H264Picture best)
    {
        best = DelayedPic[0]!;
        int idx = 0;
        for (int i = 1; DelayedPic[i] is { } p && !p.F.IsKey && !p.MmcoReset; i++)
            if (p.Poc < best.Poc) (best, idx) = (p, i);
        return idx;
    }

    private void RemoveDelayed(int idx)
    {
        for (int i = idx; DelayedPic[i] is not null; i++) DelayedPic[i] = DelayedPic[i + 1];
    }

    /// <summary>send_next_delayed_frame; true if a frame was output.</summary>
    private bool SendNextDelayedFrame()
    {
        CurPic = null;
        FirstField = false;
        while (DelayedPic[0] is not null)
        {
            RemoveDelayed(SelectNext(out var o));
            FrameRecovered |= o.Recovered;
            o.Recovered |= FrameRecovered & RecoveredSei;
            o.Reference &= ~H264Picture.DelayedRef;
            if (FinalizeFrame(o)) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ frame setup

    private void ReleaseUnusedPictures(bool removeCurrent)
    {
        foreach (ref var p in _dpb.AsSpan())
            if (p.InUse && p.Reference == 0 && (removeCurrent || p != CurPic)) Unref(ref p);
    }

    // ------------------------------------------------------------------ objects shared with jobs

    /// <summary>Empties a slot of the DPB. If a job still uses the picture the slot gets another object.</summary>
    private void Unref(ref H264Picture slot)
    {
        if (!slot.InUse) return;
        if (!_deferred)
        {
            slot.Unref();
            return;
        }
        var p = slot;
        lock (_picturePool) slot = _picturePool.TryPop(out var free) ? free : new();
        p.Retire();
        ReleaseHold(p);
    }

    internal void ReleaseHold(H264Picture p)
    {
        if (!p.ReleaseHold()) return;
        p.Unref();
        lock (_picturePool) _picturePool.Push(p);
    }

    private void UnrefLastPic()
    {
        if (_lastPicForEc.Origin is { } o)
        {
            _lastPicForEc.Origin = null;
            ReleaseHold(o);
        }
        _lastPicForEc.Unref();
    }

    private void RefLastPic(H264Picture p)
    {
        _lastPicForEc.Ref(p);
        if (!_deferred) return;
        p.AddHold();
        _lastPicForEc.Origin = p;
    }

    private H264Slice CopySlice()
    {
        H264Slice? s;
        lock (_slicePool) _slicePool.TryPop(out s);
        s ??= new(this);
        s.PrepareTables();
        s.CopyFrom(Slice);
        return s;
    }

    internal void RecycleSlice(H264Slice s)
    {
        lock (_slicePool) _slicePool.Push(s);
    }

    /// <summary>Context for a new frame.</summary>
    private void NextContext()
    {
        if (!_deferred) return;
        if (_sliceThreads is not null && _ctx is not null && _ctx.MbWidth == MbWidth && _ctx.MbHeight == MbHeight) return;
        if (_ctx is not null) ReleaseContext(_ctx);
        lock (_contextPool)
            while (_contextPool.TryPop(out _ctx!))
                if (_ctx.MbWidth == MbWidth && _ctx.MbHeight == MbHeight) break;
        _ctx ??= new(MbWidth, MbHeight, Explode, _deferred);
        _ctx.AddRef();
    }

    internal void ReleaseContext(H264PicContext c)
    {
        if (!c.Release()) return;
        lock (_contextPool) _contextPool.Push(c);
    }

    /// <summary>
    /// Pictures must be completed even if one of their fields never arrives, or others would wait for it for ever. Without a
    /// <paramref name="job"/> it is done at once.
    /// </summary>
    private void CloseOpenPicture(H264Job? job = null)
    {
        if (_openPic is not { } p) return;
        _openPic = null;
        int missing = Pict.Frame & ~p.Started;
        if (missing == 0 || !p.InUse) return;
        if (!_deferred) RepeatField(p, p.Started);
        else if (job is not null) job.AddMissingField(p, missing);
        else
        {
            WaitForJobs();
            H264Job.CompleteField(p, missing);
        }
    }

    /// <summary>Starts decoding a frame or field whose first slice header has been parsed.</summary>
    private void StartPicture(bool newFrame)
    {
        var cur = CurPic!;
        _undecoded = cur;
        cur.Started |= PictureStructure;
        _openPic = cur;
        if (_deferred)
        {
            _job.AddPicture(cur, PictureStructure, newFrame, _ctx);
            return;
        }
        if (newFrame) _ctx.Er.FrameStart();
        _ctx.StartField(PictureStructure);
    }

    /// <summary>h264_frame_start and alloc_picture.</summary>
    private bool FrameStart(H264Picture? prev, bool gap)
    {
        CloseOpenPicture(_job);
        if (_deferred && gap) WaitForJobs();
        ReleaseUnusedPictures(true);
        CurPic = null;
        H264Picture? pic = null;
        foreach (var p in _dpb)
            if (!p.InUse)
            {
                pic = p;
                break;
            }
        if (pic is null)
        {
            return false;
        }
        if (prev is not null) pic.F.Ref(prev.F);
        else
        {
            pic.F.AllocVideo(Par.PixelFormat, _frameWidth, _frameHeight, pool: Pictures);
            var f = pic.F;
            f.Pts = _packet?.Pts ?? FFConst.NoPts;
            f.Flags |= PacketDiscardFlag;
            Sei.Common.AttachLcevc(f);
            if (_packet is not null) CopySideData(f, _packet);
            f.Duration = _packet?.Duration ?? 0;
            (f.PacketPosition, f.PacketSize) = (_packet?.Position ?? -1, _packet?.Size ?? -1);
            f.SampleAspectRatio = Par.SampleAspectRatio;
            (f.ColorRange, f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ChromaLocation) =
                (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
        }
        pic.NeedsGrain = prev is null && !ExportFilmGrain && Sei.Common.Grain?.Supports(pic.F.PixelFormat) == true;
        if (pic.NeedsGrain) pic.GrainFrame.AllocVideo(pic.F.PixelFormat, pic.F.Width, pic.F.Height, pool: Pictures);
        pic.Reference = Droppable ? 0 : PictureStructure;
        pic.FieldPicture = FieldPic;
        pic.FrameNum = Poc.FrameNum;
        pic.MmcoReset = pic.InvalidGap = false;
        pic.Recovered = 0;
        pic.SeiRecoveryFrameCnt = Sei.RecoveryFrameCnt;
        pic.F.Flags &= ~FrameFlags.Key;
        pic.F.PictureType = (PictureType)Slice.SliceType;
        (pic.F.CropLeft, pic.F.CropRight, pic.F.CropTop, pic.F.CropBottom) = (_cropLeft, _cropRight, _cropTop, _cropBottom);
        if (_deferred)
        {
            pic.Tables = PicTables.GetThreaded(_tablePool, _spareTables, MbStride, MbHeight, BStride, _sliceThreads is not null && !gap);
            pic.AddHold();
            pic.Progress[0].Reset();
            pic.Progress[1].Reset();
            if (gap)
            {
                pic.Complete(Pict.Frame);
                pic.Tables.Complete(Pict.Frame);
            }
        }
        else pic.Tables = PicTables.Get(_tablePool, MbStride, MbHeight, BStride);
        _curTables?.Release();
        _curTables = pic.Tables.AddRef();
        pic.Pps = Ps.Pps;
        pic.Started = gap ? Pict.Frame : 0;
        CurPic = pic;
        if (!gap) NextContext();
        // non-reference until decoding succeeded, so that it can be released after an error
        pic.Reference = 0;
        pic.FieldPoc[0] = pic.FieldPoc[1] = int.MaxValue;
        _nextOutputPic = null;
        MbAffFrame = Ps.Sps!.MbAff && PictureStructure == Pict.Frame;
        if (Sei.X264Build >= 0) X264Build = Sei.X264Build;
        return true;
    }

    private PixelFormat GetPixelFormat()
    {
        var s = Ps.Sps!;
        bool rgb = Par.ColorSpace == 0, full = Par.ColorRange == ColorRange.Jpeg;
        return (s.BitDepthLuma, s.ChromaFormatIdc) switch
        {
            (8, 3) => rgb ? PixelFormat.Gbrp : full ? PixelFormat.Yuvj444p : PixelFormat.Yuv444p,
            (8, 2) => full ? PixelFormat.Yuvj422p : PixelFormat.Yuv422p,
            (8, _) => full ? PixelFormat.Yuvj420p : PixelFormat.Yuv420p,
            (9, 3) => rgb ? PixelFormat.Gbrp9le : PixelFormat.Yuv444p9le,
            (9, 2) => PixelFormat.Yuv422p9le,
            (9, _) => PixelFormat.Yuv420p9le,
            (10, 3) => rgb ? PixelFormat.Gbrp10le : PixelFormat.Yuv444p10le,
            (10, 2) => PixelFormat.Yuv422p10le,
            (10, _) => PixelFormat.Yuv420p10le,
            (12, 3) => rgb ? PixelFormat.Gbrp12le : PixelFormat.Yuv444p12le,
            (12, 2) => PixelFormat.Yuv422p12le,
            (12, _) => PixelFormat.Yuv420p12le,
            (14, 3) => rgb ? PixelFormat.Gbrp14le : PixelFormat.Yuv444p14le,
            (14, 2) => PixelFormat.Yuv422p14le,
            (14, _) => PixelFormat.Yuv420p14le,
            _ => PixelFormat.None,
        };
    }

    private static PixelFormat NonJ(PixelFormat f) => f switch
    {
        PixelFormat.Yuvj420p => PixelFormat.Yuv420p,
        PixelFormat.Yuvj422p => PixelFormat.Yuv422p,
        PixelFormat.Yuvj444p => PixelFormat.Yuv444p,
        _ => f,
    };

    private void InitDimensions()
    {
        var s = Ps.Sps!;
        int cr = s.CropRight, cl = s.CropLeft, ct = s.CropTop, cb = s.CropBottom;
        int width = _frameWidth - (cr + cl), height = _frameHeight - (ct + cb);
        if (_widthFromCaller > 0 && _heightFromCaller > 0 && ct == 0 && cl == 0 &&
            MathUtil.Align(_widthFromCaller, 16) == MathUtil.Align(width, 16) &&
            MathUtil.Align(_heightFromCaller, 16) == MathUtil.Align(height, 16) &&
            _widthFromCaller <= width && _heightFromCaller <= height)
        {
            width = _widthFromCaller;
            height = _heightFromCaller;
            cr = _frameWidth - width;
            cb = _frameHeight - height;
        }
        else _widthFromCaller = _heightFromCaller = 0;
        (_codedWidth, _codedHeight, Par.Width, Par.Height) = (_frameWidth, _frameHeight, width, height);
        (_cropLeft, _cropRight, _cropTop, _cropBottom) = (cl, cr, ct, cb);
    }

    private void SliceHeaderInit()
    {
        var s = Ps.Sps!;
        Par.SampleAspectRatio = s.Sar;
        if (s.TimingInfoPresent)
        {
            long den = s.TimeScale;
            if ((uint)X264Build < 44u) den *= 2;
            Par.FrameRate = Rational.Reduce(den, s.NumUnitsInTick * 2L, 1 << 30);
        }
        FirstField = false;
        _prevInterlaced = true;
        AllocTables();
        BitDepth = s.BitDepthLuma;
        Par.BitsPerRawSample = BitDepth;
        ChromaFormatIdc = s.ChromaFormatIdc;
        PixelShift = BitDepth > 8 ? 1 : 0;
        Slice.ContextInit();
        ContextInitialized = true;
    }

    private void AllocTables()
    {
        if (_deferred) _spareTables.Clear();
        else _ctx = new(MbWidth, MbHeight, Explode, _deferred);
        _tablePool = new();
    }

    private void UpdateSpsDepth(H264Sps sps)
    {
        uint crc = sps.PayloadCrc;
        int count = _spsCount;
        bool canReset = _spsCanReset, known = count > _spsSeen.Length;
        int depth = HasBFrames;
        if (count != 0 && _spsActiveCrc == crc && !canReset) return;
        _spsCanReset = false;
        if (count != 0) _spsMaxDepth = Math.Max(_spsMaxDepth, depth);
        _spsActiveCrc = crc;
        for (int i = 0; i < count && !known; i++) known = _spsSeen[i] == crc;
        if (!known)
        {
            if (count < _spsSeen.Length) _spsSeen[count] = crc;
            _spsCount++;
        }
        if (canReset) depth = _hasBFramesFromCaller;
        if (!sps.BitstreamRestriction && (known || !canReset)) depth = Math.Max(depth, _spsMaxDepth);
        HasBFrames = depth;
    }

    private bool InitPs(bool firstSlice)
    {
        bool needsReinit = false;
        if (firstSlice) Ps.Pps = Ps.PpsList[Slice.PpsId];
        if (Ps.Sps != Ps.Pps!.Sps)
        {
            Ps.Sps = Ps.Pps.Sps;
            needsReinit = MbWidth != Ps.Sps.MbWidth || MbHeight != Ps.Sps.MbHeight || BitDepth != Ps.Sps.BitDepthLuma ||
                          ChromaFormatIdc != Ps.Sps.ChromaFormatIdc;
        }
        var sps = Ps.Sps;
        bool mustReinit = ContextInitialized &&
            (16 * sps.MbWidth != _codedWidth || 16 * sps.MbHeight != _codedHeight || BitDepth != sps.BitDepthLuma ||
             ChromaFormatIdc != sps.ChromaFormatIdc || MbWidth != sps.MbWidth || MbHeight != sps.MbHeight);
        if (Par.PixelFormat == PixelFormat.None || NonJ(Par.PixelFormat) != NonJ(GetPixelFormat())) mustReinit = true;
        if (firstSlice && (long)sps.Sar.Num * Par.SampleAspectRatio.Den != (long)Par.SampleAspectRatio.Num * sps.Sar.Den) mustReinit = true;

        Par.Profile = sps.Profile;
        Par.Level = sps.LevelIdc;
        MbWidth = sps.MbWidth;
        MbHeight = sps.MbHeight;
        MbNum = MbWidth * MbHeight;
        MbStride = MbWidth + 1;
        BStride = MbWidth * 4;
        _frameWidth = 16 * MbWidth;
        _frameHeight = 16 * MbHeight;
        InitDimensions();
        if (sps.VideoSignalTypePresent)
        {
            Par.ColorRange = sps.VideoFullRange > 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
            if (sps.ColourDescriptionPresent)
            {
                if (Par.ColorSpace != sps.Matrix) needsReinit = true;
                (Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace) = (sps.ColourPrimaries, sps.Transfer, sps.Matrix);
            }
        }
        if (Sei.AltTransferPresent && Sei.AltTransfer is >= 1 and <= 18 and not (2 or 3)) Par.ColorTransfer = Sei.AltTransfer;
        Par.ChromaLocation = sps.ChromaLocation;

        if (!ContextInitialized || mustReinit || needsReinit)
        {
            bool flush = ContextInitialized;
            ContextInitialized = false;
            if (!firstSlice) return false;
            if (flush) FlushChange();
            Par.PixelFormat = GetPixelFormat();
            if (Par.PixelFormat == PixelFormat.None) return false;
            SliceHeaderInit();
        }
        UpdateSpsDepth(sps);
        return true;
    }

    private bool ExportFrameProps()
    {
        var sps = Ps.Sps!;
        var cur = CurPic!;
        var o = cur.F;
        bool interlaced = false, tff = false;
        o.Flags &= ~FrameFlags.Interlaced;
        o.RepeatPict = 0;
        if (Sei.TimingPresent && !Sei.ProcessPictureTiming(sps))
        {
            if (Explode) return false;
            Sei.TimingPresent = false;
        }
        if (sps.PicStructPresent && Sei.TimingPresent)
        {
            switch (Sei.PicStruct)
            {
                case 1 or 2: interlaced = true; break;
                case 3 or 4: interlaced = FieldOrMbaff || _prevInterlaced; break;
                case 5 or 6: o.RepeatPict = 1; break;
                case 7: o.RepeatPict = 2; break;
                case 8: o.RepeatPict = 4; break;
            }
            if ((Sei.CtType & 3) != 0 && Sei.PicStruct <= 4) interlaced = (Sei.CtType & 2) != 0;
        }
        else interlaced = FieldOrMbaff;
        _prevInterlaced = interlaced;
        if (cur.FieldPoc[0] != cur.FieldPoc[1]) tff = cur.FieldPoc[0] < cur.FieldPoc[1];
        else if (sps.PicStructPresent && Sei.TimingPresent) tff = Sei.PicStruct is 3 or 5;
        else if (interlaced) tff = true;
        if (interlaced) o.Flags |= FrameFlags.Interlaced;
        if (tff) o.Flags |= FrameFlags.TopFieldFirst;
        Sei.Common.Attach(o);
        if (Sei.TimecodeCount > 0)
        {
            Span<uint> codes = stackalloc uint[Sei.TimecodeCount];
            for (int i = 0; i < codes.Length; i++)
            {
                var t = Sei.Timecodes[i];
                codes[i] = Hdr.S12mTimecode.Create(Par.FrameRate, t.Drop, t.Hours, t.Minutes, t.Seconds, t.Frame);
            }
            Hdr.S12mTimecode.Attach(o, codes, Par.FrameRate, Sei.Common.PreferPacket);
            Sei.TimecodeCount = 0;
        }
        if (Sei.Common.TakeGrain() is { } grain)
        {
            (cur.Grain, cur.GrainSeed) = (grain, cur.Poc + (_pocOffset << 5));
            if (ExportFilmGrain)
            {
                var source = new GrainSource(sps.BitDepthLuma, sps.BitDepthChroma, sps.VideoSignalTypePresent ? sps.VideoFullRange + 1 : 0);
                if (sps.ColourDescriptionPresent) source = source with { Primaries = sps.ColourPrimaries, Transfer = sps.Transfer, Matrix = sps.Matrix };
                (o.SideData ??= []).Add(grain.ToSideData(cur.GrainSeed, o.Width, o.Height, source));
            }
        }
        return true;
    }

    /// <summary>h264_select_output_frame.</summary>
    private void SelectOutputFrame()
    {
        var sps = Ps.Sps!;
        var cur = CurPic!;
        cur.MmcoReset = MmcoReset;
        MmcoReset = false;
        if (sps.BitstreamRestriction) HasBFrames = Math.Max(HasBFrames, sps.NumReorderFrames);
        int i;
        for (i = 0; ; i++)
        {
            if (i == MaxDpbFrames || cur.Poc < LastPocs[i])
            {
                if (i != 0) LastPocs[i - 1] = cur.Poc;
                break;
            }
            if (i != 0) LastPocs[i - 1] = LastPocs[i];
        }
        int outOfOrder = MaxDpbFrames - i;
        if (cur.F.PictureType == PictureType.B || (LastPocs[MaxDpbFrames - 2] > int.MinValue &&
            LastPocs[MaxDpbFrames - 1] - (long)LastPocs[MaxDpbFrames - 2] > 2)) outOfOrder = Math.Max(outOfOrder, 1);
        if (outOfOrder == MaxDpbFrames)
        {
            LastPocs.AsSpan(1).Fill(int.MinValue);
            LastPocs[0] = cur.Poc;
            cur.MmcoReset = true;
        }
        else if (HasBFrames < outOfOrder && !sps.BitstreamRestriction) HasBFrames = outOfOrder;

        int pics = 0;
        while (DelayedPic[pics] is not null) pics++;
        DelayedPic[pics++] = cur;
        if (cur.Reference == 0) cur.Reference = H264Picture.DelayedRef;
        int idx = SelectNext(out var o);
        if (pics == 1 && (o.F.IsKey || o.MmcoReset)) _nextOutputedPoc = int.MinValue;
        bool ooo = o.Poc < _nextOutputedPoc;
        if (ooo || pics > HasBFrames)
        {
            o.Reference &= ~H264Picture.DelayedRef;
            RemoveDelayed(idx);
        }
        if (!ooo && pics > HasBFrames)
        {
            _nextOutputPic = o;
            _nextOutputedPoc = idx == 0 && DelayedPic[0] is { } d && (d.F.IsKey || d.MmcoReset) ? int.MinValue : o.Poc;
            FrameRecovered |= o.Recovered;
            o.Recovered |= FrameRecovered & RecoveredSei;
            if (o.Recovered == 0)
            {
                if (_outputCorrupt) o.F.Flags |= FrameFlags.Corrupt;
                else _nextOutputPic = null;
            }
        }
    }

    private static void ColorFrame(Frame f, int depth)
    {
        var d = PixelFormats.Get(f.PixelFormat);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int line = d.LineSize(p, f.Width), rows = d.PlaneHeight(p, f.Height);
            for (int y = 0; y < rows; y++)
            {
                var row = f.Row(p, y, line);
                if (depth == 8) row.Fill(0x80);
                else for (int x = 0; x + 1 < line; x += 2) BinaryPrimitives.WriteUInt16LittleEndian(row[x..], (ushort)(1 << (depth - 1)));
            }
        }
    }

    /// <summary>idr_pic_id of the last IDR picture; only the film grain depends on it.</summary>
    private int _pocOffset;

    /// <summary>picture_intra_only of get_last_needed_nal.</summary>
    private bool IsIntraOnly()
    {
        for (int i = 0; i < _pkt.Count; i++)
        {
            if (_pkt.Nals[i].Type is not (NalType.Dpa or NalType.IdrSlice or NalType.Slice)) continue;
            var gb = _pkt.Payload(_pkt.Nals[i]);
            gb.UeLong();
            if (gb.UeLong() is not (2 or 4 or 7 or 9)) return false;
        }
        return true;
    }

    /// <summary>h264_field_start.</summary>
    private bool FieldStart(in H264Nal nal, bool firstSlice)
    {
        var sl = Slice;
        if (!InitPs(firstSlice)) return false;
        var sps = Ps.Sps!;
        if (sps.BitstreamRestriction && HasBFrames < sps.NumReorderFrames) HasBFrames = sps.NumReorderFrames;
        bool lastDroppable = Droppable;
        int lastStructure = PictureStructure;
        Droppable = nal.RefIdc == 0;
        PictureStructure = sl.PictureStructure;
        (Poc.FrameNum, Poc.PocLsb, Poc.DeltaPocBottom, Poc.DeltaPoc0, Poc.DeltaPoc1) =
            (sl.FrameNum, sl.PocLsb, sl.DeltaPocBottom, sl.DeltaPoc0, sl.DeltaPoc1);
        if (nal.Type == NalType.IdrSlice) _pocOffset = sl.IdrPicId;
        else if (IsIntraOnly()) _pocOffset = 0;
        int maxFrameNum = 1 << sps.Log2MaxFrameNum;

        if (Poc.FrameNum != Poc.PrevFrameNum)
        {
            int unwrap = Poc.PrevFrameNum;
            if (unwrap > Poc.FrameNum) unwrap -= maxFrameNum;
            if (Poc.FrameNum - unwrap > sps.RefFrameCount)
            {
                unwrap = Poc.FrameNum - sps.RefFrameCount - 1;
                if (unwrap < 0) unwrap += maxFrameNum;
                Poc.PrevFrameNum = unwrap;
            }
        }
        if (FirstField && CurPic is null) FirstField = false; // cannot happen in C
        if (FirstField && FieldPic && PictureStructure != lastStructure && CurPic!.FrameNum == Poc.FrameNum)
        {
            bool bad = !((lastStructure == Pict.Top && PictureStructure == Pict.Bottom) ||
                         (lastStructure == Pict.Bottom && PictureStructure == Pict.Top));
            if (bad || lastDroppable != Droppable)
            {
                PictureStructure = lastStructure;
                Droppable = lastDroppable;
                return false;
            }
        }

        while (Poc.FrameNum != Poc.PrevFrameNum && !FirstField && Poc.FrameNum != (Poc.PrevFrameNum + 1) % maxFrameNum)
        {
            var prev = ShortRefCount != 0 ? ShortRef[0] : null;
            if (!sps.GapsInFrameNumAllowed) LastPocs.AsSpan().Fill(int.MinValue);
            if (prev is not null && (prev.F.Width != _frameWidth || prev.F.Height != _frameHeight || prev.F.PixelFormat != Par.PixelFormat))
                prev = null;
            if (!FrameStart(prev, true))
            {
                FirstField = false;
                return false;
            }
            Poc.PrevFrameNum = (Poc.PrevFrameNum + 1) % maxFrameNum;
            CurPic!.FrameNum = Poc.PrevFrameNum;
            CurPic.InvalidGap = !sps.GapsInFrameNumAllowed;
            ExplicitRefMarking = false;
            if (!ExecuteRefPicMarking() && Explode) return false;
            if (ShortRefCount != 0)
            {
                var s0 = ShortRef[0]!;
                if (prev is not null)
                {
                    s0.Poc = prev.Poc + 2;
                    s0.FieldPoc[0] = s0.FieldPoc[1] = s0.Poc;
                    s0.Gray = prev.Gray;
                }
                else
                {
                    ColorFrame(s0.F, sps.BitDepthLuma);
                    if (FrameRecovered == 0) s0.Gray = true; // C leaves the frame undefined otherwise
                }
                s0.FrameNum = Poc.PrevFrameNum;
            }
        }

        if (FirstField)
        {
            if (!FieldPic || PictureStructure == lastStructure)
            {
                _missingFields++;
                CurPic = null;
                FirstField = FieldPic;
            }
            else
            {
                _missingFields = 0;
                if (CurPic!.FrameNum != Poc.FrameNum || (CurPic.Reference & H264Picture.DelayedRef) != 0) CurPic = null;
                else FirstField = false;
            }
        }
        else FirstField = FieldPic;

        if (!FieldPic || FirstField)
        {
            if (!FrameStart(null, false))
            {
                FirstField = false;
                return false;
            }
        }
        else ReleaseUnusedPictures(false);

        StartPicture(!FieldPic || FirstField);

        var cur = CurPic!;
        if (!Poc.Init(cur.FieldPoc, out cur.Poc, sps, PictureStructure, nal.RefIdc)) return false;
        sl.Mmcos.AsSpan(0, sl.NbMmco).CopyTo(Mmcos);
        NbMmco = sl.NbMmco;
        ExplicitRefMarking = sl.ExplicitRefMarking;
        PictureIdr = nal.Type == NalType.IdrSlice;

        if (Sei.RecoveryFrameCnt >= 0)
        {
            int cnt = Sei.RecoveryFrameCnt, mask = maxFrameNum - 1;
            if (Poc.FrameNum != cnt || sl.SliceTypeNos != H264Slice.TypeI) _validRecoveryPoint = true;
            if (RecoveryFrame < 0 || ((RecoveryFrame - Poc.FrameNum) & mask) > cnt)
            {
                RecoveryFrame = (Poc.FrameNum + cnt) & mask;
                if (!_validRecoveryPoint) RecoveryFrame = Poc.FrameNum;
            }
        }
        if (PictureIdr)
        {
            cur.F.Flags |= FrameFlags.Key;
            cur.Recovered |= RecoveredIdr;
            FrameRecovered |= RecoveredIdr;
        }
        if (RecoveryFrame == Poc.FrameNum && nal.RefIdc != 0)
        {
            RecoveryFrame = -1;
            cur.Recovered |= RecoveredSei;
        }
        cur.Recovered |= FrameRecovered;

        if (!FieldPic || !FirstField || _missingFields > 1)
        {
            if (!ExportFrameProps()) return false;
            SelectOutputFrame();
        }
        return true;
    }

    /// <summary>ff_h264_queue_decode_slice: 1 if the slice is to be decoded, 0 if skipped, -1 on error.</summary>
    private int QueueDecodeSlice(in H264Nal nal)
    {
        var sl = Slice;
        bool firstSlice = CurrentSlice == 0;
        sl.Gb = _pkt.Payload(nal);
        sl.DataPartitioning = sl.DpbAvailable = sl.DpcAvailable = false;
        if (!sl.ParseHeader(nal, firstSlice)) return -1;
        if (nal.Type == NalType.Dpa && !sl.ParseSliceId()) return -1;
        if (sl.RedundantPicCount > 0)
        {
            sl.RefCount[0] = sl.RefCount[1] = 0;
            return 0;
        }
        if (sl.FirstMbAddr == 0)
        {
            if (CurrentSlice != 0)
            {
                if (CurPic is not null && FieldPic && FirstField)
                {
                    // the slice header is that of the next field already
                    int refs = sl.RefCount[0];
                    ConcealErrors(false);
                    sl.RefCount[0] = refs;
                    if (!FieldEnd(true)) return -1;
                }
                else if (CurPic is not null && !FieldPic && !FirstField && _nalUnitType == NalType.IdrSlice)
                {
                    ClearUndecoded();
                    FieldEnd(true);
                    CurPic = null;
                }
                else return -1;
            }
            if (!FirstField) CurPic = null;
        }
        if (!firstSlice)
        {
            var pps = Ps.PpsList[sl.PpsId]!;
            if (Ps.Pps!.SpsId != pps.SpsId || Ps.Pps.Transform8x8Mode != pps.Transform8x8Mode || Ps.Sps != pps.Sps) return -1;
        }
        if (CurrentSlice == 0)
        {
            if (!FieldStart(nal, firstSlice)) return -1;
        }
        else if (PictureStructure != sl.PictureStructure || Droppable != (nal.RefIdc == 0) || CurPic is null) return -1;
        return SliceInit(nal) ? 1 : -1;
    }

    private void ImplicitWeightTable(H264Slice sl, int field)
    {
        var p = sl.Pwt;
        p.LumaFlag[0] = p.LumaFlag[1] = p.ChromaFlag[0] = p.ChromaFlag[1] = 0;
        int curPoc, start = 0, count0 = sl.RefCount[0], count1 = sl.RefCount[1];
        if (field < 0)
        {
            curPoc = !FieldPic ? CurPic!.Poc : CurPic!.FieldPoc[PictureStructure - 1];
            if (count0 == 1 && count1 == 1 && !MbAffFrame && sl.RefList[0].Poc + (long)sl.RefList[48].Poc == 2L * curPoc)
            {
                p.UseWeight = 0;
                p.UseWeightChroma = false;
                return;
            }
        }
        else
        {
            curPoc = CurPic!.FieldPoc[field];
            start = 16;
            count0 = 16 + 2 * count0;
            count1 = 16 + 2 * count1;
        }
        p.UseWeight = 2;
        p.UseWeightChroma = true;
        p.LumaLog2Denom = p.ChromaLog2Denom = 5;
        for (int r0 = start; r0 < count0; r0++)
        {
            long poc0 = sl.RefList[r0].Poc;
            for (int r1 = start; r1 < count1; r1++)
            {
                int w = 32;
                if (sl.RefList[r0].Parent!.LongRef == 0 && sl.RefList[48 + r1].Parent!.LongRef == 0)
                {
                    int td = ClipInt8(sl.RefList[48 + r1].Poc - poc0);
                    if (td != 0)
                    {
                        int tb = ClipInt8(curPoc - poc0);
                        int tx = (16384 + (Math.Abs(td) >> 1)) / td;
                        int dsf = (tb * tx + 32) >> 8;
                        if (dsf is >= -64 and <= 128) w = 64 - dsf;
                    }
                }
                int k = (r0 * 48 + r1) * 2;
                if (field < 0) p.Implicit[k] = p.Implicit[k + 1] = (short)w;
                else p.Implicit[k + field] = (short)w;
            }
        }
    }

    // the C callers pass the 64 bit difference through an int parameter
    internal static int ClipInt8(long v) => Math.Clamp((int)v, -128, 127);

    /// <summary>h264_slice_init.</summary>
    private bool SliceInit(in H264Nal nal)
    {
        var sl = Slice;
        if (PictureIdr && nal.Type != NalType.IdrSlice) return false;
        int shift = FieldOrMbaff ? 1 : 0;
        if ((uint)sl.FirstMbAddr >= (uint)MbNum || sl.FirstMbAddr << shift >= MbNum) return false;
        sl.ResyncMbX = sl.MbX = sl.FirstMbAddr % MbWidth;
        sl.ResyncMbY = sl.MbY = (sl.FirstMbAddr / MbWidth) << shift;
        if (PictureStructure == Pict.Bottom) sl.ResyncMbY = ++sl.MbY;
        if (sl.MbY >= MbHeight) return false;

        if (!BuildRefList(sl)) return false;
        bool isB = sl.SliceTypeNos == H264Slice.TypeB;
        if (Ps.Pps!.WeightedBipredIdc == 2 && isB)
        {
            ImplicitWeightTable(sl, -1);
            if (MbAffFrame)
            {
                ImplicitWeightTable(sl, 0);
                ImplicitWeightTable(sl, 1);
            }
        }
        if (isB && !sl.DirectSpatialMvPred) sl.DirectDistScaleFactor();
        sl.DirectRefListInit();

        sl.QpThresh = 15 - Math.Min(sl.AlphaC0Offset, sl.BetaOffset) -
                      Math.Max(0, Math.Max(Ps.Pps.ChromaQpOffset0, Ps.Pps.ChromaQpOffset1)) + 6 * (BitDepth - 8);
        if (CurrentSlice >= 0xFFFE) return false;
        sl.SliceNum = ++CurrentSlice;

        Span<int> ids = stackalloc int[16];
        for (int j = 0; j < 2; j++)
        {
            var map = sl.Ref2Frm.AsSpan(j * 64, 64);
            for (int i = 0; i < 16; i++)
            {
                ids[i] = 60;
                if (j < sl.ListCount && i < sl.RefCount[j] && sl.RefList[j * 48 + i].Parent?.Buffer0 is { } buf)
                {
                    for (int k = 0; k < ShortRefCount; k++)
                        if (ReferenceEquals(ShortRef[k]!.Buffer0, buf))
                        {
                            ids[i] = k;
                            break;
                        }
                    for (int k = 0; k < LongRefCount; k++)
                        if (LongRef[k] is { } l && ReferenceEquals(l.Buffer0, buf))
                        {
                            ids[i] = ShortRefCount + k;
                            break;
                        }
                }
            }
            map[0] = map[1] = -1;
            for (int i = 0; i < 16; i++) map[i + 2] = 4 * ids[i] + (sl.RefList[j * 48 + i].Reference & 3);
            map[18] = map[19] = -1;
            for (int i = 16; i < 48; i++) map[i + 4] = 4 * ids[(i - 16) >> 1] + (sl.RefList[j * 48 + i].Reference & 3);
        }

        bool gray = false;
        if (sl.SliceTypeNos == H264Slice.TypeI) NonGray = true;
        else
            for (int j = 0; j < sl.ListCount; j++)
                for (int i = 0; i < sl.RefCount[j]; i++) gray |= sl.RefList[j * 48 + i].Parent!.Gray;
        CurPic!.Gray = gray;
        return true;
    }
}
