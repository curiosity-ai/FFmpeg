// Port of the frame level of libavcodec/hevc/hevcdec.c and of refs.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec.Threading;
using System.Security.Cryptography;
using FFmpeg.Codec.H264;
using FFmpeg.Util;

namespace FFmpeg.Codec.Hevc;

/// <summary>HEVCContext: parameter sets, decoded picture buffers and output order of the base layer and a second view or alpha layer.</summary>
internal sealed class HevcDecoder : Decoder
{
    private const int RecoveryUnspecified = int.MaxValue, RecoveryEnd = int.MinValue;
    private const int StCurrBef = 0, StCurrAft = 1, StFoll = 2, LtCurr = 3, LtFoll = 4, InterLayer0 = 5, InterLayer1 = 6;

    private sealed class RefSet
    {
        public readonly int[] Poc = new int[16];
        public readonly HevcFrame[] Ref = new HevcFrame[16];
        public int Count;
    }

    /// <summary>HEVCLayerContext.</summary>
    private sealed class Layer
    {
        public readonly HevcFrame[] Dpb = new HevcFrame[32];
        public HevcFrame? Cur;
        /// <summary>tab_mvf_pool: a new one for every SPS. Lost blocks keep the motion of the picture that had the tables before.</summary>
        public Stack<MotionTables> MotionPool = new();
        public HevcSps? Sps;

        public Layer()
        {
            for (int i = 0; i < Dpb.Length; i++) Dpb[i] = new();
        }
    }

    private readonly HevcParamSets _ps = new();
    private readonly HevcSei _sei = new();
    private readonly HevcSliceHeader _sh = new();
    private readonly Layer[] _layers = [new(), new()];
    /// <summary>cur_layer; the layer of the current picture.</summary>
    private int _curLayer;
    /// <summary>Bit masks of the layers that are decoded and output.</summary>
    private int _activeDecode, _activeOutput;
    private HevcVps? _vps;
    private readonly int[] _viewIds = [];
    private int[] _viewIdsAvailable = [], _viewPosAvailable = [];
    /// <summary>One per packet in flight, used in turn; <see cref="_job"/> is the current one.</summary>
    private readonly HevcJob[] _jobs;
    private readonly SliceThreads? _sliceThreads;
    private int _nextJob;
    private HevcJob _job = null!;
    private HevcPacket _pkt = null!;
    private readonly Stack<HevcFrame> _freeFrames = new();
    private readonly RefSet[] _rps = new RefSet[7];
    private (int, int) _codedSize;
    public override (int Width, int Height) CodedSize => _codedSize;
    public override (string Name, string Value)[] ExportedOptions =>
        [("view_ids_available", string.Join(',', _viewIdsAvailable)), ("view_pos_available", string.Join(',', _viewPosAvailable))];
    public override bool HasViews => true;

    private bool _parametersOnly;
    public override bool ParametersOnly { set => _parametersOnly = value; }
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
        if (options.TryGetValue("view_ids", out var views) && views.Length > 0)
            _viewIds = [.. views.Split(',').Select(v => int.TryParse(v, out int id) && id >= -1 ? id : throw FFmpegException.InvalidArgument($"invalid view_ids '{views}'"))];
        _ps.Detect = Detect;
        _sei.Common.PreferPacket = HdrMetadata.SideDataPreference.Parse(options);
        Par.PixelFormat = PixelFormat.None;
        if (Par.ExtraData.Length > 0) DecodeExtradata(Par.ExtraData, true);
        if (_sei.RefDisplaysInfo is { } displays) _refDisplays = new(FrameReferenceDisplays, displays);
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
                ExportMultilayer(sps.Vps!);
                break;
            }
        ExportSeiParams();
    }

    protected override void ResetState()
    {
        foreach (var l in _layers)
        {
            foreach (var f in l.Dpb) Unref(f, ~0);
            l.Cur = null;
        }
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
        foreach (var l in _layers)
            foreach (var f in l.Dpb) Unref(f, ~0);
        foreach (var j in _jobs) j.Packet.Dispose();
        _sliceThreads?.Dispose();
        _md5?.Dispose();
        base.Dispose(disposing);
    }

    protected override void Drain()
    {
        _packet = null;
        OutputFrames(_activeDecode, _activeOutput, 0, 0, false);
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

    /// <summary>export_multilayer.</summary>
    private void ExportMultilayer(HevcVps vps)
    {
        _viewIdsAvailable = _viewPosAvailable = [];
        if (vps.NbLayers < 2 && vps.ViewId[0] == 0) return;
        _viewIdsAvailable = vps.ViewId[..vps.NbLayers];
        if (_sei.RefDisplay is not null) _viewPosAvailable = [.. _viewIdsAvailable.Select(ViewPosition)];
    }

    private int ViewPosition(int viewId) => _sei.RefDisplay is var (left, right) ? viewId == left ? 1 : viewId == right ? 2 : 3 : 3;

    /// <summary>map_to_alpha_format; None if there is no such format.</summary>
    private static PixelFormat AlphaFormat(PixelFormat f) => f switch
    {
        PixelFormat.Yuv420p or PixelFormat.Yuvj420p => PixelFormat.Yuva420p,
        PixelFormat.Yuv420p10le => PixelFormat.Yuva420p10le,
        PixelFormat.Yuv444p => PixelFormat.Yuva444p,
        PixelFormat.Yuv422p => PixelFormat.Yuva422p,
        PixelFormat.Yuv444p10le => PixelFormat.Yuva444p10le,
        PixelFormat.Yuv422p10le => PixelFormat.Yuva422p10le,
        PixelFormat.Yuv444p12le => PixelFormat.Yuva444p12le,
        PixelFormat.Yuv422p12le => PixelFormat.Yuva422p12le,
        _ => PixelFormat.None,
    };

    /// <summary>get_format and setup_multilayer. False if a requested view does not exist.</summary>
    private bool SetupMultilayer(HevcSps sps)
    {
        var vps = sps.Vps!;
        ExportMultilayer(vps);
        var requested = SelectViews is null ? _viewIds : SelectViews(_viewIdsAvailable, _viewPosAvailable);
        (_activeDecode, _activeOutput) = (1, 1);
        if (vps.IsAlphaVideo)
        {
            var alpha = AlphaFormat(sps.PixFmt);
            if (alpha == PixelFormat.None) return true;
            Par.PixelFormat = alpha;
            _activeDecode = 3;
            return true;
        }
        if (requested.Length == 0) return true;
        int output = 0;
        if (requested is [-1]) output = (1 << vps.NbLayers) - 1;
        else
            foreach (int id in requested)
            {
                int layer = vps.ViewId.AsSpan(0, vps.NbLayers).IndexOf(id);
                if (id < 0 || layer < 0) return false;
                output |= 1 << layer;
            }
        (_activeDecode, _activeOutput) = (output > 1 ? 3 : 1, output);
        return true;
    }

    /// <summary>export_stream_params_from_slice: the parameter sets that the first slice uses, without decoding it.</summary>
    private bool ExportParamsFromSlice(in HevcNal nal)
    {
        if (!NalUnit.IsSlice(nal.Type) || nal.LayerId != 0) return false;
        var gb = _pkt.Payload(nal);
        gb.Get1(); // first_slice_segment_in_pic_flag
        if (nal.Type >= NalUnit.BlaWLp) gb.Get1(); // no_output_of_prior_pics_flag
        uint id = gb.UeLong();
        if (id >= (uint)_ps.Pps.Length || _ps.Pps[id] is not { } pps) return false;
        ExportStreamParams(pps.Sps);
        if (pps.Sps.Vps!.IsAlphaVideo && AlphaFormat(pps.Sps.PixFmt) is not PixelFormat.None and var alpha) Par.PixelFormat = alpha;
        return true;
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
        foreach (var l in _layers) l.Cur = null;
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
        bool exported = false;
        for (int i = 0; i < _pkt.Count; i++)
        {
            if (_parametersOnly && _pkt.Nals[i].Type is not (NalUnit.Vps or NalUnit.Sps or NalUnit.Pps or NalUnit.SeiPrefix or NalUnit.SeiSuffix))
            {
                if (!exported) exported = ExportParamsFromSlice(_pkt.Nals[i]);
                continue;
            }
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
        if (exported) ExportSeiParams();
        for (int i = 0; i < _layers.Length; i++)
        {
            if (_layers[i].Cur is not { } cur) continue;
            bool ok = true;
            if ((Detect & ErrorDetection.CrcCheck) != 0 && _sei.HashIsMd5 && _job[i].Active)
            {
                _job[i].Run();
                ok = VerifyMd5(cur.F);
            }
            if (!ok && Explode) throw FFmpegException.InvalidData("Mismatching checksum of the picture");
            _sei.HashIsMd5 = false;
        }
    }

    /// <summary>verify_md5.</summary>
    private bool VerifyMd5(Frame f)
    {
        var desc = PixelFormats.Get(f.PixelFormat);
        bool ok = f.PlaneCount <= 3; // C compares an alpha plane with memory that is no hash
        Span<byte> digest = stackalloc byte[16];
        _md5 ??= IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        for (int p = 0; p < Math.Min(f.PlaneCount, 3); p++)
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
                return NalUnit.IsSlice(nal.Type) ? DecodeSlice(nal) : 0;
        }
    }

    /// <summary>decode_slice.</summary>
    private int DecodeSlice(in HevcNal nal)
    {
        int layer = _vps?.LayerIndex(nal.LayerId) ?? 0;
        if (layer < 0 || (nal.LayerId > 0 && (_activeDecode & 1 << layer) == 0)) return 0;
        var gb = _pkt.Payload(nal);
        if (_skippingFrame && gb.Peek(1) == 0) return 0;
        int ret = _sh.Parse(ref gb, _ps, _pps, nal.Type, nal.LayerId, _lastEos, _sliceInitialized, _pocTid0);
        _sliceInitialized = false;
        if (ret < 0) return ret;
        if (nal.Type is (NalUnit.RaslR or NalUnit.RaslN) && _noRaslOutput)
        {
            if (_sh.FirstSliceInPic) _skippingFrame = true;
            return 0;
        }
        if (_sh.FirstSliceInPic) _skippingFrame = false;
        _curLayer = layer;
        var l = _layers[layer];
        if (_sh.FirstSliceInPic)
        {
            if (l.Cur is not null) return Err.InvalidData;
            ret = FrameStart(l);
            if (ret < 0) return ret;
        }
        else if (l.Cur is null || l.Cur != _cur) return Err.InvalidData;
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
        var work = _job[_curLayer];
        work.AddSlice(pps, sh, cur.RefPicList, _collocatedRef, nal, _packet!.Data);
        return Explode && !work.DecodePending() ? Err.InvalidData : 0;
    }

    // ------------------------------------------------------------------ frame set-up

    /// <summary>hevc_frame_start.</summary>
    private int FrameStart(Layer l)
    {
        var pps = _ps.Pps[_sh.PpsId]!;
        var sps = pps.Sps;
        bool idr = NalUnit.IsIdr(_nalType), bla = NalUnit.IsBla(_nalType), irap = NalUnit.IsIrap(_nalType);
        bool isBase = l == _layers[0], newSequence = isBase && (idr || bla || _lastEos);
        var (prevDecode, prevOutput) = (_activeDecode, _activeOutput);
        if (!isBase)
        {
            if (sps.Vps != _vps)
            {
                l.Sps = null;
                return Err.InvalidData;
            }
            if (_vps!.IsAlphaVideo && _layers[0].Cur is null) return Err.InvalidData;
        }
        _pps = pps;
        if (!isBase && l.Sps != sps)
        {
            int check = CheckLayerSps(sps);
            if (check < 0) return check;
            ClearRefs(l);
            (l.Sps, l.MotionPool) = (sps, new());
        }
        if (isBase && l.Sps != sps)
        {
            _layers[1].Sps = null;
            ClearRefs(l);
            l.Sps = null;
            if (sps.BitDepthChroma != sps.BitDepth || !HevcDsp.Supports(sps.BitDepth)) return Err.PatchWelcome;
            (l.Sps, _vps, l.MotionPool) = (sps, sps.Vps, new());
            ExportStreamParams(sps);
            if (!SetupMultilayer(sps))
            {
                l.Sps = null;
                return Err.Other;
            }
            newSequence = true;
        }
        if (idr) ClearRefs(l);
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
        if (newSequence) OutputFrames(prevDecode, prevOutput, 0, 0, _sh.NoOutputOfPriorPics);
        ExportSeiParams();
        _sei.AltTransferPresent = false;

        int ret = SetNewRef(l, irap);
        if (ret < 0 || (ret = FrameRps(l, irap)) < 0)
        {
            if (l.Cur is not null) Unref(l.Cur, ~0);
            l.Cur = _cur = _collocatedRef = null;
            return ret;
        }
        var work = _job[_curLayer];
        work.Begin(_cur!, sps.BitDepth);
        for (int i = 0; i < _rps.Length; i++)
            if (i is not (StFoll or LtFoll))
                for (int j = 0; j < _rps[i].Count; j++) work.Hold(_rps[i].Ref[j]);
        var f = _cur!.F;
        f.IsKey = irap;
        _sei.Common.Attach(f, irap && _noRaslOutput);
        AttachMore(f);
        var grain = _sei.Common.TakeGrain();
        if (grain is not null || _sei.Common.HasAomGrain) StartGrain(_cur, sps, grain);
        f.PictureType = _sh.Type switch { SliceType.B => PictureType.B, SliceType.P => PictureType.P, _ => PictureType.I };
        ref readonly var layer = ref sps.TemporalLayer[sps.MaxSubLayers - 1];
        OutputFrames(_activeDecode, _activeOutput, layer.NumReorderPics, layer.MaxDecPicBuffering, false);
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
                codes[i] = HdrMetadata.S12mTimecode.Create(Par.FrameRate, t.Drop, t.Hours, t.Minutes, t.Seconds, t.Frame);
            }
            HdrMetadata.S12mTimecode.Attach(f, codes, Par.FrameRate, _sei.Common.PreferPacket);
            _sei.TimecodeCount = 0;
        }
        _sei.Common.AttachDynamicHdr(f);
        if (_rpu is not null) (f.SideData ??= []).Add(new(HdrMetadata.DoviRpu.RpuBuffer, _rpu));
        _rpu = null;
        if (_dovi?.CreateMetadata() is { } metadata) (f.SideData ??= []).Add(new(HdrMetadata.DoviRpu.Metadata, metadata));
        _sei.Common.AttachVivid(f);
    }

    private HdrMetadata.DoviRpu? _dovi;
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

    /// <summary>The second layer has to have the format of the base layer, apart from the range.</summary>
    private int CheckLayerSps(HevcSps sps)
    {
        if (_layers[0].Sps is not { } b) return Err.InvalidData;
        var fmt = sps.PixFmt;
        if (b.PixFmt == PixelFormat.Yuvj420p && fmt == PixelFormat.Yuv420p && !sps.VideoSignalTypePresent) fmt = b.PixFmt;
        if (_vps!.IsAlphaVideo && b.PixFmt == PixelFormat.Yuv420p && fmt == PixelFormat.Yuvj420p) fmt = b.PixFmt;
        return fmt != b.PixFmt || sps.Width != b.Width || sps.Height != b.Height ? Err.Other : 0;
    }

    /// <summary>The film grain part of hevc_frame_start and ff_h2645_sei_to_frame.</summary>
    private void StartGrain(HevcFrame r, HevcSps sps, FilmGrain? grain)
    {
        var f = r.F;
        var source = new GrainSource(sps.BitDepth, sps.BitDepthChroma, sps.VideoSignalTypePresent ? sps.FullRange ? 2 : 1 : 0);
        if (sps.ColourDescriptionPresent) source = source with { Primaries = sps.ColourPrimaries, Transfer = sps.Transfer, Matrix = sps.Matrix };
        if (ExportFilmGrain)
        {
            if (grain is not null) (f.SideData ??= []).Add(grain.ToSideData(r.Poc, f.Width, f.Height, source));
            _sei.Common.AttachAomGrain(f);
        }
        else if (GrainModel.Select(f, grain, source, _sei.Common.AomGrain) is { } model)
        {
            r.Grain = model;
            r.GrainFrame.AllocVideo(f.PixelFormat, f.Width, f.Height, pool: Pictures);
            r.GrainFrame.CopyProps(f); // without the picture type, as in C
        }
    }

    private void Unref(HevcFrame f, int flags)
    {
        f.Flags &= ~flags;
        if ((f.Flags & ~HevcFrame.FlagCorrupt) == 0) f.Flags = 0;
        if (f.Flags != 0 || !f.InUse) return;
        // a job may still need the picture, so the slot gets another object
        foreach (var l in _layers)
        {
            int slot = Array.IndexOf(l.Dpb, f);
            if (slot < 0) continue;
            lock (_freeFrames) l.Dpb[slot] = _freeFrames.TryPop(out var free) ? free : new();
            break;
        }
        Release(f);
    }

    /// <summary>Drops one reference; also called by the workers.</summary>
    internal void Release(HevcFrame f)
    {
        if (!f.Release()) return;
        f.InUse = false;
        f.F.Unref();
        f.GrainFrame.Unref();
        f.Grain = null;
        f.Pps = null;
        f.RefPicList = null;
        f.Motion?.Release();
        f.Motion = null;
        lock (_freeFrames) _freeFrames.Push(f);
    }

    private void ClearRefs(Layer l)
    {
        foreach (var f in l.Dpb) Unref(f, HevcFrame.FlagShortRef | HevcFrame.FlagLongRef);
    }

    private HevcFrame? AllocFrame(Layer l)
    {
        var sps = l.Sps!;
        var vps = sps.Vps!;
        foreach (var f in l.Dpb)
        {
            if (f.InUse) continue;
            var v = f.F;
            v.AllocVideo(Par.PixelFormat, sps.Width, sps.Height, pool: Pictures);
            v.Pts = _packet?.Pts ?? FFConst.NoPts;
            v.Duration = _packet?.Duration ?? 0;
            (v.PacketPosition, v.PacketSize) = (_packet?.Position ?? -1, _packet?.Size ?? -1);
            v.SampleAspectRatio = Par.SampleAspectRatio;
            (v.ColorRange, v.ColorPrimaries, v.ColorTransfer, v.ColorSpace, v.ChromaLocation) =
                (Par.ColorRange, Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ChromaLocation);
            v.Flags |= PacketDiscardFlag;
            _sei.Common.AttachLcevc(v);
            if (!_vps!.IsAlphaVideo && (vps.NbLayers > 1 || vps.ViewId[_curLayer] != 0)) AddViewSideData(v, vps.ViewId[_curLayer]);
            if (_packet is not null) CopySideData(v, _packet);
            if (_sei.PictureStruct == HevcSei.StructTop) v.Flags |= FrameFlags.TopFieldFirst;
            if (_sei.PictureStruct is HevcSei.StructTop or HevcSei.StructBottom) v.Flags |= FrameFlags.Interlaced;
            if (_vps!.IsAlphaVideo)
            {
                if (l != _layers[0])
                {
                    var alpha = _layers[0].Cur!.F.Planes[3];
                    v.SetPlane(0, alpha with { Buffer = alpha.Buffer!.AddRef() });
                }
            }
            if (_refDisplays is not null) (v.SideData ??= []).Add(_refDisplays);
            f.SetPlanes();
            f.Motion = MotionTables.Get(l.MotionPool, sps.MinPuWidth * sps.MinPuHeight, sps.CtbCount);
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

    private const int FrameStereo3d = 2, FrameViewId = 29, FrameReferenceDisplays = 30;
    /// <summary>The displays of the extradata are attached to every frame.</summary>
    private readonly SideData? _refDisplays;

    private void AddViewSideData(Frame f, int viewId)
    {
        var id = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(id, viewId);
        (f.SideData ??= []).Add(new(FrameViewId, id));
        if (_sei.RefDisplay is null) return;
        var stereo = new byte[36];
        stereo[0] = 3; // frame sequence
        stereo[8] = (byte)ViewPosition(viewId);
        f.SideData.Add(new(FrameStereo3d, stereo));
    }

    /// <summary>ff_hevc_set_new_ref.</summary>
    private int SetNewRef(Layer l, bool irap)
    {
        foreach (var f in l.Dpb)
            if (f.InUse && f.Poc == _poc) return Err.InvalidData;
        if (AllocFrame(l) is not { } r) return Err.Other;
        _cur = l.Cur = r;
        r.BaseLayerSlot = l != _layers[0] && _layers[0].Cur is { } b ? Array.IndexOf(_layers[0].Dpb, b) : -1;
        _collocatedRef = null;
        bool noOutput = !irap && _poc < _recoveryPoc && Recovering && !_outputCorrupt;
        r.Flags = HevcFrame.FlagShortRef | (_sh.PicOutput && !noOutput ? HevcFrame.FlagOutput : 0);
        r.Poc = _poc;
        var w = l.Sps!.OutputWindow;
        (r.F.CropLeft, r.F.CropRight, r.F.CropTop, r.F.CropBottom) = (w.Left, w.Right, w.Top, w.Bottom);
        return 0;
    }

    // ------------------------------------------------------------------ output

    /// <summary>ff_hevc_output_frames.</summary>
    private void OutputFrames(int activeDecode, int activeOutput, int maxOutput, int maxDpb, bool discard)
    {
        while (true)
        {
            int output = 0, minLayer = 0;
            bool full = false;
            HevcFrame? min = null;
            for (int layer = 0; layer < _layers.Length; layer++)
            {
                if ((activeDecode & 1 << layer) == 0) continue;
                int dpb = 0;
                foreach (var f in _layers[layer].Dpb)
                {
                    if (f.Flags == 0) continue;
                    dpb++;
                    if ((f.Flags & HevcFrame.FlagOutput) == 0) continue;
                    // access units are counted, not frames
                    if (f.BaseLayerSlot < 0 || (_layers[0].Dpb[f.BaseLayerSlot].Flags & HevcFrame.FlagOutput) == 0) output++;
                    if (min is null || f.Poc < min.Poc) (min, minLayer) = (f, layer);
                }
                full |= dpb > maxDpb;
            }
            if (min is null || !(output > maxOutput || full && output != 0)) return;
            if (!discard && (activeOutput & 1 << minLayer) != 0) Emit(min);
            Unref(min, HevcFrame.FlagOutput);
        }
    }

    private void Emit(HevcFrame f)
    {
        var src = f.Grain is null ? f.F : f.GrainFrame;
        if ((f.Flags & HevcFrame.FlagCorrupt) != 0) src.Flags |= FrameFlags.Corrupt;
        var dst = NewFrame();
        dst.Ref(src);
        dst.ApplyCropping(AlignedCropping);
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

    // ------------------------------------------------------------------ reference pictures

    private static void MarkRef(HevcFrame f, int flag) => f.Flags = (f.Flags & ~(HevcFrame.FlagLongRef | HevcFrame.FlagShortRef)) | flag;

    private HevcFrame? FindRef(Layer l, int poc, bool useMsb)
    {
        int mask = useMsb ? ~0 : (1 << l.Sps!.Log2MaxPocLsb) - 1;
        foreach (var f in l.Dpb)
            if (f.InUse && (f.Poc & mask) == poc && (useMsb || f.Poc != _poc)) return f;
        return null;
    }

    /// <summary>generate_missing_ref.</summary>
    private HevcFrame? GenerateMissingRef(Layer l, int poc)
    {
        if (AllocFrame(l) is not { } f) return null;
        var sps = l.Sps!;
        int v = 1 << (sps.BitDepth - 1);
        for (int p = 0; p < Math.Min(f.F.PlaneCount, 3); p++)
        {
            var plane = f.F.Planes[p];
            var d = PixelFormats.Get(f.F.PixelFormat);
            var span = plane.Buffer!.Array.AsSpan(plane.Offset, plane.Stride * d.PlaneHeight(p, sps.Height));
            if (sps.PixelShift == 0) span.Fill((byte)v);
            else
                for (int i = 0; i < span.Length; i += 2) (span[i], span[i + 1]) = ((byte)v, (byte)(v >> 8));
        }
        if (HasFrameThreads) f.Motion!.Info.AsSpan().Clear(); // C keeps those of an earlier picture; with threads it depends on timing which one
        f.Progress.Complete();
        f.Poc = poc;
        f.Flags = HevcFrame.FlagUnavailable;
        return f;
    }

    private int AddCandidateRef(Layer l, int list, int poc, int flag, bool useMsb, bool irap)
    {
        var rps = _rps[list];
        var f = FindRef(l, poc, useMsb);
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
        f ??= GenerateMissingRef(l, poc);
        if (f is null) return Err.Other;
        rps.Poc[rps.Count] = f.Poc;
        rps.Ref[rps.Count++] = f;
        MarkRef(f, flag);
        return 0;
    }

    /// <summary>ff_hevc_frame_rps.</summary>
    private int FrameRps(Layer l, bool irap)
    {
        foreach (var f in l.Dpb)
            if ((f.Flags & HevcFrame.FlagUnavailable) != 0) Unref(f, ~0);
        foreach (var f in l.Dpb)
            if (f != _cur) MarkRef(f, 0);
        foreach (var r in _rps) r.Count = 0;
        int ret = 0;
        if (_sh.ShortRps is { } st)
        {
            for (int i = 0; i < st.NumDelta && ret >= 0; i++)
            {
                int list = (st.Used >> i & 1) == 0 ? StFoll : i < st.NumNegative ? StCurrBef : StCurrAft;
                ret = AddCandidateRef(l, list, _poc + st.DeltaPoc[i], HevcFrame.FlagShortRef, true, irap);
            }
            var lt = _sh.LongRps;
            for (int i = 0; i < lt.Count && ret >= 0; i++)
                ret = AddCandidateRef(l, lt.Used[i] ? LtCurr : LtFoll, lt.Poc[i], HevcFrame.FlagLongRef, lt.MsbPresent[i], irap);
        }
        // with at most two layers only the first inter-layer list is used
        if (ret >= 0 && _sh.InterLayerPred && _layers[0].Cur is { } inter)
            ret = AddCandidateRef(_layers[0], InterLayer0, inter.Poc, HevcFrame.FlagShortRef, true, irap);
        foreach (var f in l.Dpb) Unref(f, 0);
        return ret;
    }

    /// <summary>ff_hevc_slice_rpl.</summary>
    private int SliceRpl()
    {
        var (sh, cur) = (_sh, _cur!);
        var motion = cur.Motion!;
        if (_sliceIdx >= _pkt.Count) return Err.InvalidData;
        motion.SetListCount(_sliceIdx + 1);
        _job[_curLayer].AddListIndex(_pps!, sh, _sliceIdx);
        var rpl = cur.RefPicList = motion.Rpl[_sliceIdx];
        if (_rps[StCurrBef].Count + _rps[StCurrAft].Count + _rps[LtCurr].Count + _rps[InterLayer0].Count + _rps[InterLayer1].Count == 0) return Err.InvalidData;

        Span<int> poc = stackalloc int[16];
        Span<int> source = stackalloc int[16]; // set * 16 + index
        for (int list = 0; list < (sh.Type == SliceType.B ? 2 : 1); list++)
        {
            int n = 0;
            ReadOnlySpan<int> order = list == 0 ? [StCurrBef, InterLayer0, StCurrAft, LtCurr, InterLayer1] : [StCurrAft, InterLayer1, StCurrBef, LtCurr, InterLayer0];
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
                rpl.LongTerm[k] = source[idx] >> 4 is LtCurr or InterLayer0 or InterLayer1;
                rpl.Count[list] = i + 1;
            }
            rpl.Count[list] = count;
            if (sh.CollocatedList == list && sh.CollocatedRefIdx < count) _collocatedRef = rpl.Ref[list * 16 + sh.CollocatedRefIdx];
        }
        return 0;
    }
}
