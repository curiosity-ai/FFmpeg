// Port of the frame level of libavcodec/hevc/hevcdec.c and of refs.c (LGPL-2.1-or-later).
using FFmpeg.Codec.Threading;
using System.Security.Cryptography;
using FFmpeg.Util;

namespace FFmpeg.Codec.Hevc;

/// <summary>HEVCContext for the base layer: parameter sets, decoded picture buffer and output order.</summary>
internal sealed class HevcDecoder : Decoder
{
    private const int RecoveryUnspecified = int.MaxValue, RecoveryEnd = int.MinValue;
    private const int StCurrBef = 0, StCurrAft = 1, StFoll = 2, LtCurr = 3, LtFoll = 4;

    private sealed class RefSet
    {
        public readonly int[] Poc = new int[16];
        public readonly HevcFrame[] Ref = new HevcFrame[16];
        public int Count;
    }

    private readonly HevcParamSets _ps = new();
    private readonly HevcSei _sei = new();
    private readonly HevcSliceHeader _sh = new();
    /// <summary>One per packet in flight, used in turn; <see cref="_job"/> is the current one.</summary>
    private readonly HevcJob[] _jobs;
    private readonly SliceThreads? _sliceThreads;
    private int _nextJob;
    private HevcJob _job = null!;
    private HevcPacket _pkt = null!;
    private readonly Stack<HevcFrame> _framePool = new();
    private readonly HevcFrame[] _dpb = new HevcFrame[32];
    private readonly RefSet[] _rps = new RefSet[5];
    private readonly Stack<MotionTables> _motionPool = new();
    private HevcSps? _sps;
    private (int, int) _codedSize;
    public override (int Width, int Height) CodedSize => _codedSize;
    /// <summary>Multiview streams are decoded as their base layer.</summary>
    public override (string Name, string Value)[] ExportedOptions => [("view_ids_available", ""), ("view_pos_available", "")];
    private HevcPps? _pps;
    private HevcFrame? _cur, _collocatedRef;

    private bool _isNalff;
    private int _nalLengthSize;
    private readonly bool _outputCorrupt;
    private int _nalType, _temporalId, _firstNalType, _sliceIdx;
    private int _poc, _pocTid0, _recoveryPoc = RecoveryUnspecified;
    private bool _eos = true, _lastEos, _noRaslOutput, _skippingFrame, _sliceInitialized;
    private Packet? _packet;

    // guess_correct_pts
    private long _lastPts = long.MinValue, _lastDts = long.MinValue, _faultyPts, _faultyDts;

    public HevcDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        for (int i = 0; i < _dpb.Length; i++) _dpb[i] = new();
        // An error must end the packet at once with -err_detect explode, before the next slice is parsed
        // and a checksum needs the finished picture.
        bool threads = (Detect & (ErrorDetection.Explode | ErrorDetection.CrcCheck)) == 0;
        if (threads && options.FrameThreads) UseFrameThreads(options.Threads);
        else if (threads && options.SliceThreads && options.Threads > 1) _sliceThreads = new(options.Threads);
        _jobs = new HevcJob[FrameThreadCount];
        for (int i = 0; i < _jobs.Length; i++) _jobs[i] = new(this, _sliceThreads, HasFrameThreads || _sliceThreads is not null);
        for (int i = 0; i < _rps.Length; i++) _rps[i] = new();
        _outputCorrupt = (options.TryGetValue("flags", out var flags) && flags.Contains("output_corrupt")) ||
            (options.TryGetValue("flags2", out var flags2) && flags2.Contains("showall"));
        _ps.Detect = Detect;
        _sei.Common.PreferPacket = Hdr.SideDataPreference.Parse(options);
        Par.PixelFormat = PixelFormat.None;
        if (Par.ExtraData.Length > 0) DecodeExtradata(Par.ExtraData, true);
    }

    private bool Recovering => _recoveryPoc is not (RecoveryUnspecified or RecoveryEnd);

    /// <summary>hevc_decode_extradata: the first SPS already determines the stream parameters.</summary>
    private void DecodeExtradata(byte[] data, bool first)
    {
        if (!HevcParseUtil.DecodeExtradata(data, _ps, _sei, ref _isNalff, ref _nalLengthSize, false))
            throw FFmpegException.InvalidData("Invalid extradata");
        foreach (var sps in _ps.Sps)
            if (first && sps is not null)
            {
                ExportStreamParams(sps);
                break;
            }
        ExportSeiParams();
    }

    protected override void ResetState()
    {
        for (int i = 0; i < _dpb.Length; i++) Unref(_dpb[i], ~0);
        _cur = _collocatedRef = null;
        _eos = true;
        _skippingFrame = false;
        _lastPts = _lastDts = long.MinValue;
        _faultyPts = _faultyDts = 0;
        _sei.Reset();
        _dovi?.Flush();
        _rpu = null;
    }

    protected override void Dispose(bool disposing)
    {
        for (int i = 0; i < _dpb.Length; i++) Unref(_dpb[i], ~0);
        foreach (var j in _jobs) j.Packet.Dispose();
        _sliceThreads?.Dispose();
        _md5?.Dispose();
        base.Dispose(disposing);
    }

    protected override void Drain()
    {
        _packet = null;
        OutputFrames(0, 0, false);
    }

    protected override void Decode(Packet packet)
    {
        _packet = packet;
        if (packet.GetSideData(1) is { Length: > 0 } extra) DecodeExtradata(extra, false);
        if (packet.GetSideData(PacketSideDataType.DoviConf) is { } dovi) (_dovi ??= new()).Configure(dovi);
        // as many packets are in flight as there are jobs, so the next one in turn has ended
        _job = _jobs[_nextJob];
        _nextJob = (_nextJob + 1) % _jobs.Length;
        _pkt = _job.Packet;
        try
        {
            DecodeNalUnits(packet.Data);
        }
        finally
        {
            if (_job.HasPicture)
            {
                if (HasFrameThreads) SubmitJob(_job);
                else
                    try { _job.Run(); }
                    finally { _job.Finish(); }
            }
        }
    }

    // ------------------------------------------------------------------ stream parameters

    /// <summary>export_stream_params.</summary>
    private void ExportStreamParams(HevcSps sps)
    {
        _codedSize = (sps.Width, sps.Height);
        Par.PixelFormat = sps.PixFmt;
        (Par.Width, Par.Height) = (sps.DisplayWidth, sps.DisplayHeight);
        Par.VideoDelay = sps.TemporalLayer[sps.MaxSubLayers - 1].NumReorderPics;
        (Par.Profile, Par.Level) = (sps.ProfileIdc, sps.LevelIdc);
        Par.SampleAspectRatio = sps.Sar;
        Par.ColorRange = sps.VideoSignalTypePresent && sps.FullRange ? ColorRange.Jpeg : ColorRange.Mpeg;
        (Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace) =
            sps.ColourDescriptionPresent ? (sps.ColourPrimaries, sps.Transfer, sps.Matrix) : (2, 2, 2);
        Par.ChromaLocation = sps.ChromaFormatIdc == 1 ? sps.ChromaLocation : 0;
        if (HevcParamSets.FrameRate(sps) is { } rate) Par.FrameRate = rate;
    }

    /// <summary>export_stream_params_from_sei.</summary>
    private void ExportSeiParams()
    {
        if (_sei.AltTransferPresent && _sei.AltTransfer is >= 0 and <= 18 and not 2) Par.ColorTransfer = _sei.AltTransfer;
    }

    // ------------------------------------------------------------------ packets and NAL units

    /// <summary>decode_nal_units.</summary>
    private void DecodeNalUnits(ReadOnlySpan<byte> buf)
    {
        _cur = _collocatedRef = null;
        _lastEos = _eos;
        _eos = false;
        _sliceInitialized = false;
        if (_lastEos) ResetRecoveryPoint();
        if (!_pkt.Split(buf, _isNalff, _nalLengthSize)) throw FFmpegException.InvalidData("Error splitting the input into NAL units");
        bool atStart = true;
        for (int i = 0; i < _pkt.Count; i++)
        {
            if (_pkt.Nals[i].Type is not (NalUnit.Eob or NalUnit.Eos)) atStart = false;
            else if (atStart)
            {
                _lastEos = true;
                ResetRecoveryPoint();
            }
            else _eos = true;
        }
        FindRpu(buf);
        for (int i = 0; i < _pkt.Count; i++)
        {
            int ret;
            try
            {
                ret = DecodeNalUnit(_pkt.Nals[i]);
            }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or OverflowException)
            {
                ret = Err.InvalidData; // damaged slice data
            }
            if (ret < 0 && (ret != Err.InvalidData || Explode))
                throw FFmpegException.InvalidData(ret == Err.PatchWelcome ? "unsupported HEVC feature" : "Error parsing NAL unit");
        }
        if (_cur is null) return;
        bool ok = true;
        if ((Detect & ErrorDetection.CrcCheck) != 0 && _sei.HashIsMd5 && _job.HasPicture)
        {
            _job.Run();
            ok = VerifyMd5(_cur.F);
        }
        if (!ok && Explode) throw FFmpegException.InvalidData("Mismatching checksum of the picture");
        _sei.HashIsMd5 = false;
    }

    /// <summary>verify_md5.</summary>
    private bool VerifyMd5(Frame f)
    {
        var desc = PixelFormats.Get(f.PixelFormat);
        bool ok = true;
        Span<byte> digest = stackalloc byte[16];
        _md5 ??= IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            bool chroma = p is 1 or 2;
            int w = (chroma ? f.Width >> desc.Log2ChromaW : f.Width) << (desc.Comp[0].Depth > 8 ? 1 : 0);
            int h = chroma ? f.Height >> desc.Log2ChromaH : f.Height;
            for (int y = 0; y < h; y++) _md5.AppendData(f.Row(p, y, w));
            _md5.GetHashAndReset(digest);
            ok &= digest.SequenceEqual(_sei.Md5.AsSpan(p * 16, 16));
        }
        return ok;
    }

    private IncrementalHash? _md5;

    private void ResetRecoveryPoint()
    {
        _recoveryPoc = RecoveryUnspecified;
        _sei.HasRecoveryPoc = false;
    }

    private int DecodeNalUnit(in HevcNal nal)
    {
        _nalType = nal.Type;
        _temporalId = nal.TemporalId;
        switch (nal.Type)
        {
            case NalUnit.Vps: return _ps.DecodeVps(_pkt.Payload(nal), _pkt.Raw(nal));
            case NalUnit.Sps: return _ps.DecodeSps(_pkt.Payload(nal), _pkt.Raw(nal), nal.LayerId, false);
            case NalUnit.Pps: return _ps.DecodePps(_pkt.Payload(nal), _pkt.Raw(nal));
            case NalUnit.SeiPrefix or NalUnit.SeiSuffix:
                return _sei.Decode(_pkt.Payload(nal), _ps, nal.Type == NalUnit.SeiPrefix) ? 0 : Err.InvalidData;
            default:
                return NalUnit.IsSlice(nal.Type) && nal.LayerId == 0 ? DecodeSlice(nal) : 0;
        }
    }

    /// <summary>decode_slice.</summary>
    private int DecodeSlice(in HevcNal nal)
    {
        var gb = _pkt.Payload(nal);
        if (_skippingFrame && gb.Peek(1) == 0) return 0;
        int ret = _sh.Parse(ref gb, _ps, _pps, nal.Type, _lastEos, _sliceInitialized, _pocTid0);
        _sliceInitialized = false;
        if (ret < 0) return ret;
        if (nal.Type is (NalUnit.RaslR or NalUnit.RaslN) && _noRaslOutput)
        {
            if (_sh.FirstSliceInPic) _skippingFrame = true;
            return 0;
        }
        if (_sh.FirstSliceInPic) _skippingFrame = false;
        if (_sh.FirstSliceInPic)
        {
            if (_cur is not null) return Err.InvalidData;
            ret = FrameStart();
            if (ret < 0)
            {
                if (_cur is not null) Unref(_cur, ~0);
                _cur = _collocatedRef = null;
                return ret;
            }
        }
        else if (_cur is null) return Err.InvalidData;
        if (nal.Type != _firstNalType) return Err.InvalidData;
        return DecodeSliceData(nal);
    }

    /// <summary>decode_slice_data.</summary>
    private int DecodeSliceData(in HevcNal nal)
    {
        var (pps, sh, cur) = (_pps!, _sh, _cur!);
        if (!sh.FirstSliceInPic && !sh.Dependent) _sliceIdx++;
        if (!sh.Dependent && sh.Type != SliceType.I)
        {
            int ret = SliceRpl();
            if (ret < 0) return ret;
        }
        _sliceInitialized = true;
        if (pps.Sps.ProfileIdc == 9 || pps.CurrPicRef) return Err.PatchWelcome; // SCC
        _job.AddSlice(pps, sh, cur.RefPicList, _collocatedRef, nal, _packet!.Data);
        return Explode && !_job.DecodePending() ? Err.InvalidData : 0;
    }

    // ------------------------------------------------------------------ frame set-up

    /// <summary>hevc_frame_start.</summary>
    private int FrameStart()
    {
        var pps = _ps.Pps[_sh.PpsId]!;
        var sps = pps.Sps;
        bool idr = NalUnit.IsIdr(_nalType), bla = NalUnit.IsBla(_nalType), irap = NalUnit.IsIrap(_nalType);
        bool newSequence = idr || bla || _lastEos;
        _pps = pps;
        if (_sps != sps)
        {
            ClearRefs();
            _sps = null;
            if (sps.BitDepthChroma != sps.BitDepth || !HevcDsp.Supports(sps.BitDepth)) return Err.PatchWelcome;
            _sps = sps;
            ExportStreamParams(sps);
            newSequence = true;
        }
        if (idr) ClearRefs();
        _sliceIdx = 0;
        _firstNalType = _nalType;
        _poc = _sh.Poc;
        if (irap)
        {
            _noRaslOutput = idr || bla || (_nalType == NalUnit.Cra && _lastEos);
            _recoveryPoc = RecoveryEnd;
        }
        if (_recoveryPoc != RecoveryEnd && _sei.HasRecoveryPoc)
        {
            if (_recoveryPoc == RecoveryUnspecified) _recoveryPoc = _poc + _sei.RecoveryPocCnt;
            else if (_poc >= _recoveryPoc) _recoveryPoc = RecoveryEnd;
        }
        if (NalUnit.IsPrevTid0(_nalType, _temporalId)) _pocTid0 = _poc;
        if (newSequence) OutputFrames(0, 0, _sh.NoOutputOfPriorPics);
        ExportSeiParams();
        _sei.AltTransferPresent = false;

        int ret = SetNewRef(irap);
        if (ret < 0 || (ret = FrameRps(irap)) < 0) return ret;
        _job.Begin(_cur!, sps.BitDepth);
        for (int i = 0; i < _rps.Length; i++)
            if (i is StCurrBef or StCurrAft or LtCurr)
                for (int j = 0; j < _rps[i].Count; j++) _job.Hold(_rps[i].Ref[j]);
        var f = _cur!.F;
        f.IsKey = irap;
        f.PictureType = _sh.Type switch { SliceType.B => PictureType.B, SliceType.P => PictureType.P, _ => PictureType.I };
        _sei.Common.Attach(f, irap && _noRaslOutput);
        AttachMore(f);
        ref readonly var layer = ref sps.TemporalLayer[sps.MaxSubLayers - 1];
        OutputFrames(layer.NumReorderPics, layer.MaxDecPicBuffering, false);
        return 0;
    }

    /// <summary>The rest of set_side_data: time codes, dynamic HDR and Dolby Vision.</summary>
    private void AttachMore(Frame f)
    {
        if (_sei.TimecodePresent)
        {
            Span<uint> codes = stackalloc uint[_sei.TimecodeCount];
            for (int i = 0; i < codes.Length; i++)
            {
                var t = _sei.Timecodes[i];
                codes[i] = Hdr.S12mTimecode.Create(Par.FrameRate, t.Drop, t.Hours, t.Minutes, t.Seconds, t.Frame);
            }
            Hdr.S12mTimecode.Attach(f, codes, Par.FrameRate, _sei.Common.PreferPacket);
            _sei.TimecodeCount = 0;
        }
        _sei.Common.AttachDynamicHdr(f);
        if (_rpu is not null) (f.SideData ??= []).Add(new(Hdr.DoviRpu.RpuBuffer, _rpu));
        _rpu = null;
        if (_dovi?.CreateMetadata() is { } metadata) (f.SideData ??= []).Add(new(Hdr.DoviRpu.Metadata, metadata));
        _sei.Common.AttachVivid(f);
    }

    private Hdr.DoviRpu? _dovi;
    private byte[]? _rpu;

    /// <summary>Dolby Vision data is a unit of type 62 at the end of the access unit.</summary>
    private void FindRpu(ReadOnlySpan<byte> buf)
    {
        for (int i = _pkt.Count - 1; i > 0; i--)
        {
            ref readonly var n = ref _pkt.Nals[i];
            if (n.Type != 62 || n.Size <= 2 || n.LayerId != 0 || n.TemporalId != 0) continue;
            if (_rpu is not null) Log.Warn("Multiple Dolby Vision RPUs found in one AU. Skipping previous.");
            _rpu = buf.Slice(n.RawOffset + 2, n.RawSize - 2).ToArray();
            if (_dovi is null)
            {
                _dovi = new();
                if (Par.SideData.Find(static s => s.Type == PacketSideDataType.DoviConf) is { } conf) _dovi.Configure(conf.Data);
            }
            if (!_dovi.Parse(_pkt.Rbsp.AsSpan(n.Offset + 2, n.Size - 2)))
            {
                _rpu = null;
                Log.Warn("Error parsing DOVI NAL unit.");
            }
            return;
        }
    }

    private void Unref(HevcFrame f, int flags)
    {
        f.Flags &= ~flags;
        if ((f.Flags & ~HevcFrame.FlagCorrupt) == 0) f.Flags = 0;
        if (f.Flags != 0 || !f.InUse) return;
        // a job may still need the picture, so the slot gets another object
        lock (_framePool) _dpb[Array.IndexOf(_dpb, f)] = _framePool.TryPop(out var free) ? free : new();
        Release(f);
    }

    /// <summary>Drops one reference; also called by the workers.</summary>
    internal void Release(HevcFrame f)
    {
        if (!f.Release()) return;
        f.InUse = false;
        f.F.Unref();
        f.Pps = null;
        f.RefPicList = null;
        if (f.Motion is not null)
            lock (_motionPool) _motionPool.Push(f.Motion);
        f.Motion = null;
        lock (_framePool) _framePool.Push(f);
    }

    private void ClearRefs()
    {
        for (int i = 0; i < _dpb.Length; i++) Unref(_dpb[i], HevcFrame.FlagShortRef | HevcFrame.FlagLongRef);
    }

    private HevcFrame? AllocFrame()
    {
        var sps = _sps!;
        foreach (var f in _dpb)
        {
            if (f.InUse) continue;
            var v = f.F;
            v.AllocVideo(sps.PixFmt, sps.Width, sps.Height);
            v.Pts = _packet?.Pts ?? FFConst.NoPts;
            v.Duration = _packet?.Duration ?? 0;
            (v.PacketPosition, v.PacketSize) = (_packet?.Position ?? -1, _packet?.Size ?? -1);
            v.SampleAspectRatio = Par.SampleAspectRatio;
            (v.ColorRange, v.ColorPrimaries, v.ColorTransfer, v.ColorSpace, v.ChromaLocation) =
                (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
            v.Flags |= PacketDiscardFlag;
            _sei.Common.AttachLcevc(v);
            if (_packet is not null) CopySideData(v, _packet);
            if (_sei.PictureStruct == HevcSei.StructTop) v.Flags |= FrameFlags.TopFieldFirst;
            if (_sei.PictureStruct is HevcSei.StructTop or HevcSei.StructBottom) v.Flags |= FrameFlags.Interlaced;
            f.SetPlanes();
            f.Motion = MotionTables.Get(_motionPool, sps.MinPuWidth * sps.MinPuHeight, sps.CtbCount);
            f.Motion.RplTab.AsSpan().Clear();
            f.Motion.SetListCount(1);
            f.Pps = _pps;
            f.InUse = true;
            f.Progress.Reset();
            f.AddRef();
            return f;
        }
        return null;
    }

    /// <summary>ff_hevc_set_new_ref.</summary>
    private int SetNewRef(bool irap)
    {
        foreach (var f in _dpb)
            if (f.InUse && f.Poc == _poc) return Err.InvalidData;
        if (AllocFrame() is not { } r) return Err.Other;
        _cur = r;
        _collocatedRef = null;
        bool noOutput = !irap && _poc < _recoveryPoc && Recovering && !_outputCorrupt;
        r.Flags = HevcFrame.FlagShortRef | (_sh.PicOutput && !noOutput ? HevcFrame.FlagOutput : 0);
        r.Poc = _poc;
        var w = _sps!.OutputWindow;
        (r.F.CropLeft, r.F.CropRight, r.F.CropTop, r.F.CropBottom) = (w.Left, w.Right, w.Top, w.Bottom);
        return 0;
    }

    // ------------------------------------------------------------------ output

    /// <summary>ff_hevc_output_frames.</summary>
    private void OutputFrames(int maxOutput, int maxDpb, bool discard)
    {
        while (true)
        {
            int output = 0, dpb = 0;
            HevcFrame? min = null;
            foreach (var f in _dpb)
            {
                if ((f.Flags & HevcFrame.FlagOutput) != 0)
                {
                    output++;
                    if (min is null || f.Poc < min.Poc) min = f;
                }
                if (f.Flags != 0) dpb++;
            }
            if (min is null || !(output > maxOutput || dpb > maxDpb)) return;
            if (!discard) Emit(min);
            Unref(min, HevcFrame.FlagOutput);
        }
    }

    private void Emit(HevcFrame f)
    {
        if ((f.Flags & HevcFrame.FlagCorrupt) != 0) f.F.Flags |= FrameFlags.Corrupt;
        var dst = NewFrame();
        dst.Ref(f.F);
        ApplyCropping(dst);
        dst.PktDts = _packet?.Dts ?? FFConst.NoPts;
        if ((dst.Flags & FrameFlags.Discard) == 0) dst.BestEffortTimestamp = GuessPts(dst.Pts, dst.PktDts);
        Output(dst);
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

    internal static void ApplyCropping(Frame f)
    {
        if ((f.CropLeft | f.CropRight | f.CropTop | f.CropBottom) == 0) return;
        var d = PixelFormats.Get(f.PixelFormat);
        if (f.CropLeft + f.CropRight < f.Width && f.CropTop + f.CropBottom < f.Height)
        {
            var planes = f.Planes;
            for (int p = 0; p < planes.Length; p++)
            {
                bool c = p is 1 or 2;
                planes[p].Offset += (f.CropTop >> (c ? d.Log2ChromaH : 0)) * planes[p].Stride + (f.CropLeft >> (c ? d.Log2ChromaW : 0)) * d.Comp[0].Step;
            }
            f.Width -= f.CropLeft + f.CropRight;
            f.Height -= f.CropTop + f.CropBottom;
        }
        f.CropLeft = f.CropRight = f.CropTop = f.CropBottom = 0;
    }

    // ------------------------------------------------------------------ reference pictures

    private static void MarkRef(HevcFrame f, int flag) => f.Flags = (f.Flags & ~(HevcFrame.FlagLongRef | HevcFrame.FlagShortRef)) | flag;

    private HevcFrame? FindRef(int poc, bool useMsb)
    {
        int mask = useMsb ? ~0 : (1 << _sps!.Log2MaxPocLsb) - 1;
        foreach (var f in _dpb)
            if (f.InUse && (f.Poc & mask) == poc && (useMsb || f.Poc != _poc)) return f;
        return null;
    }

    /// <summary>generate_missing_ref.</summary>
    private HevcFrame? GenerateMissingRef(int poc)
    {
        if (AllocFrame() is not { } f) return null;
        var sps = _sps!;
        int v = 1 << (sps.BitDepth - 1);
        for (int p = 0; p < f.F.PlaneCount; p++)
        {
            var plane = f.F.Planes[p];
            var d = PixelFormats.Get(f.F.PixelFormat);
            var span = plane.Buffer!.Array.AsSpan(plane.Offset, plane.Stride * d.PlaneHeight(p, sps.Height));
            if (sps.PixelShift == 0) span.Fill((byte)v);
            else
                for (int i = 0; i < span.Length; i += 2) (span[i], span[i + 1]) = ((byte)v, (byte)(v >> 8));
        }
        f.Motion!.Info.AsSpan().Clear();
        f.Progress.Complete();
        f.Poc = poc;
        f.Flags = HevcFrame.FlagUnavailable;
        return f;
    }

    private int AddCandidateRef(int list, int poc, int flag, bool useMsb, bool irap)
    {
        var rps = _rps[list];
        var f = FindRef(poc, useMsb);
        if (f == _cur || rps.Count >= HevcParamSets.MaxRefs) return Err.InvalidData;
        if (!irap && list is not (StFoll or LtFoll))
        {
            bool corrupt = f is null || (f.Flags & (HevcFrame.FlagCorrupt | HevcFrame.FlagUnavailable)) != 0;
            if (corrupt && !Recovering)
            {
                if (!_outputCorrupt) return Err.InvalidData;
                _cur!.Flags |= HevcFrame.FlagCorrupt;
            }
        }
        f ??= GenerateMissingRef(poc);
        if (f is null) return Err.Other;
        rps.Poc[rps.Count] = f.Poc;
        rps.Ref[rps.Count++] = f;
        MarkRef(f, flag);
        return 0;
    }

    /// <summary>ff_hevc_frame_rps.</summary>
    private int FrameRps(bool irap)
    {
        for (int i = 0; i < _dpb.Length; i++)
            if ((_dpb[i].Flags & HevcFrame.FlagUnavailable) != 0) Unref(_dpb[i], ~0);
        foreach (var f in _dpb)
            if (f != _cur) MarkRef(f, 0);
        foreach (var r in _rps) r.Count = 0;
        int ret = 0;
        if (_sh.ShortRps is { } st)
        {
            for (int i = 0; i < st.NumDelta && ret >= 0; i++)
            {
                int list = (st.Used >> i & 1) == 0 ? StFoll : i < st.NumNegative ? StCurrBef : StCurrAft;
                ret = AddCandidateRef(list, _poc + st.DeltaPoc[i], HevcFrame.FlagShortRef, true, irap);
            }
            var lt = _sh.LongRps;
            for (int i = 0; i < lt.Count && ret >= 0; i++)
                ret = AddCandidateRef(lt.Used[i] ? LtCurr : LtFoll, lt.Poc[i], HevcFrame.FlagLongRef, lt.MsbPresent[i], irap);
        }
        for (int i = 0; i < _dpb.Length; i++) Unref(_dpb[i], 0);
        return ret;
    }

    /// <summary>ff_hevc_slice_rpl.</summary>
    private int SliceRpl()
    {
        var (sh, cur) = (_sh, _cur!);
        var motion = cur.Motion!;
        if (_sliceIdx >= _pkt.Count) return Err.InvalidData;
        motion.SetListCount(_sliceIdx + 1);
        _job.AddListIndex(_pps!, sh, _sliceIdx);
        var rpl = cur.RefPicList = motion.Rpl[_sliceIdx];
        if (_rps[StCurrBef].Count + _rps[StCurrAft].Count + _rps[LtCurr].Count == 0) return Err.InvalidData;

        Span<int> poc = stackalloc int[16];
        Span<int> source = stackalloc int[16]; // set * 16 + index
        for (int list = 0; list < (sh.Type == SliceType.B ? 2 : 1); list++)
        {
            int n = 0;
            ReadOnlySpan<int> order = list == 0 ? [StCurrBef, StCurrAft, LtCurr] : [StCurrAft, StCurrBef, LtCurr];
            while (n < sh.NbRefs[list])
                foreach (int set in order)
                    for (int j = 0; j < _rps[set].Count && n < HevcParamSets.MaxRefs; j++)
                    {
                        poc[n] = _rps[set].Poc[j];
                        source[n++] = set * 16 + j;
                    }
            int count = Math.Min(n, sh.NbRefs[list]);
            for (int i = 0; i < count; i++)
            {
                int idx = sh.RplModification[list] ? sh.ListEntry[list * 16 + i] : i, k = list * 16 + i;
                if (idx >= n) return Err.InvalidData;
                rpl.Poc[k] = poc[idx];
                rpl.Ref[k] = _rps[source[idx] >> 4].Ref[source[idx] & 15];
                rpl.LongTerm[k] = source[idx] >> 4 == LtCurr;
                rpl.Count[list] = i + 1;
            }
            rpl.Count[list] = count;
            if (sh.CollocatedList == list && sh.CollocatedRefIdx < count) _collocatedRef = rpl.Ref[list * 16 + sh.CollocatedRefIdx];
        }
        return 0;
    }
}
