// Port of the frame level of libavcodec/vvc/dec.c, thread.c and refs.c (LGPL-2.1-or-later).
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.MpegVideo;
using FFmpeg.Codec.H264;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.Vvc.Vvc;

namespace FFmpeg.Codec.Vvc;

internal sealed partial class VvcCtx
{
    /// <summary>alloc_frame: a free entry of the picture buffer, or null.</summary>
    public required Func<VvcFrame?> AllocFrame { get; init; }
}

internal sealed partial class VvcFrame
{
    /// <summary>Storage that is kept from picture to picture.</summary>
    public MvField[] DmvrBuffer = [];
    /// <summary>The picture that is output if <see cref="Grain"/> is set.</summary>
    public readonly Frame GrainFrame = new();
    public FilmGrain? Grain;
    public RefPicListTab[] RplBuffer = [], RplTabBuffer = [];
}

internal static partial class Vvc
{
    /// <summary>ff_vvc_unref_frame.</summary>
    internal static void VvcUnrefFrame(VvcFrameCtx fc, VvcFrame frame, int flags)
    {
        if (frame.InUse == 0) return;
        frame.Flags &= (byte)~flags;
        if ((frame.Flags & ~VVC_FRAME_FLAG_CORRUPT) == 0) frame.Flags = 0;
        if (frame.Flags != 0) return;
        frame.Frame.Frame.Unref();
        frame.GrainFrame.Unref();
        frame.Grain = null;
        frame.InUse = 0;
        frame.CollocatedRef = null!;
    }

    private static VvcFrame? GenerateMissingRef2(VvcCtx s, VvcFrameCtx fc, int poc)
    {
        if (s.AllocFrame() is not { } frame) return null;
        var sps = fc.Ps.Sps;
        int v = 1 << (sps.BitDepth - 1);
        for (int i = 0; i < 3 && !frame.Frame.Data[i].IsNull; i++)
            for (int y = 0; y < fc.Ps.Pps.Height >> sps.Vshift[i]; y++)
            {
                var row = (frame.Frame.Data[i] + y * frame.Frame.Linesize[i]).Span((fc.Ps.Pps.Width >> sps.Hshift[i]) << sps.PixelShift);
                if (sps.PixelShift == 0) row.Fill((byte)v);
                else for (int x = 0; x < row.Length; x += 2) (row[x], row[x + 1]) = ((byte)v, (byte)(v >> 8));
            }
        frame.Poc = poc;
        frame.Sequence = s.SeqDecode;
        frame.Flags = VVC_FRAME_FLAG_CORRUPT;
        return frame;
    }
}

/// <summary>VVC (H.266), single layer.</summary>
internal sealed class VvcDecoder : Decoder
{
    private readonly FramePool _framePool = new();
    private readonly VvcCbs _cbs = new();
    private readonly VvcPacket _pkt;
    private readonly VvcCtx _s;
    private readonly VvcFrameCtx _fc = new();
    private readonly VvcParamSets _ps = new();
    private readonly VvcSei _sei = new();
    private readonly VvcLocal _lc = new();
    private readonly bool _isNalff;
    private readonly int _nalLengthSize;
    private PtsCorrection _pts = new();
    private Packet? _packet;
    private SliceContext?[] _ctuSlice = [];
    private int _nbSlices, _temporalId, _pocTid0, _dspDepth;
    private bool _eos = true;
    private Frame? _output;
    // C decodes up to this many pictures at the same time and outputs their frames that much later: the frames then have
    // the decoding timestamp of a later packet, which decides the output timestamps of streams with bad timestamps.
    private readonly int _delay;
    private readonly Queue<Frame?> _delayed = new();
    private (int, int) _codedSize;
    public override (int Width, int Height) CodedSize => _codedSize;

    public VvcDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _pkt = new(_cbs);
        _sei.Common.PreferPacket = Hdr.SideDataPreference.Parse(options);
        _delay = options.TryGetValue("flags", out var f0) && f0.Contains("low_delay") ? 1 : Math.Min(Environment.ProcessorCount, 16);
        _s = new() { AllocFrame = AllocFrame, GdrRecoveryPointPoc = INV_POC };
        _s.OutputCorrupt = (options.TryGetValue("flags", out var flags) && flags.Contains("output_corrupt")) ||
            (options.TryGetValue("flags2", out var flags2) && flags2.Contains("showall")) ? 1 : 0;
        foreach (var f in _fc.DPB) f.Frame = new();
        _lc.Fc = _fc;
        _lc.Rc = new();
        _lc.Nctx = new();
        var extra = Par.ExtraData;
        if (extra.Length == 0) return;
        bool ok = extra[0] != 0 ? _pkt.SplitVvcc(extra, out _nalLengthSize) : _pkt.Split(extra, false, 0);
        _isNalff = extra[0] != 0;
        if (!ok) throw FFmpegException.InvalidData("VVC extradata");
        _pkt.Parse();
    }

    protected override void ResetState()
    {
        DropDelayed();
        _sei.Reset();
        VvcFlushDpb(_fc);
        _ps.SpsIdUsed = 0;
        _eos = true;
        _pts = new();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DropDelayed();
            VvcFlushDpb(_fc);
            _sei.Hash.Dispose();
            _pkt.Dispose();
        }
        base.Dispose(disposing);
    }

    // ------------------------------------------------------------------ output

    private void DropDelayed()
    {
        while (_delayed.TryDequeue(out var f))
            if (f is not null) Recycle(f);
    }

    private void Emit(Frame o)
    {
        o.PktDts = _packet?.Dts ?? FFConst.NoPts;
        Hevc.HevcDecoder.ApplyCropping(o);
        if ((o.Flags & FrameFlags.Discard) == 0) o.BestEffortTimestamp = _pts.Guess(o.Pts, o.PktDts);
        Output(o);
    }

    /// <summary>ff_vvc_output_frame: the next frame in output order, or null.</summary>
    private Frame? OutputFrame(bool noOutputOfPriorPics, bool flush)
    {
        var s = _s;
        while (true)
        {
            VvcFrame? min = null;
            int count = 0;
            if (noOutputOfPriorPics)
                foreach (var f in _fc.DPB)
                    if ((f.Flags & VVC_FRAME_FLAG_BUMPING) == 0 && f.Poc != _fc.Ps.Ph.Poc && f.Sequence == s.SeqOutput) VvcUnrefFrame(_fc, f, VVC_FRAME_FLAG_OUTPUT);
            foreach (var f in _fc.DPB)
                if ((f.Flags & VVC_FRAME_FLAG_OUTPUT) != 0 && f.Sequence == s.SeqOutput)
                {
                    count++;
                    if (min is null || f.Poc < min.Poc) min = f;
                }
            if (!flush && s.SeqOutput == s.SeqDecode && _fc.Ps.Sps is { } sps && count <= sps.R.SpsDpbParams.DpbMaxNumReorderPics[sps.R.SpsMaxSublayersMinus1])
                return null;
            if (min is not null)
            {
                if ((min.Flags & VVC_FRAME_FLAG_CORRUPT) != 0) min.Frame.Frame.Flags |= FrameFlags.Corrupt;
                var o = NewFrame();
                o.Ref(min.Grain is null ? min.Frame.Frame : min.GrainFrame);
                VvcUnrefFrame(_fc, min, VVC_FRAME_FLAG_OUTPUT | (min.Flags & VVC_FRAME_FLAG_BUMPING));
                return o;
            }
            if (s.SeqOutput == s.SeqDecode) return null;
            s.SeqOutput = (ushort)((s.SeqOutput + 1) & 0xFF);
        }
    }

    protected override void Drain()
    {
        _packet = null;
        while (_delayed.TryDequeue(out var f))
            if (f is not null) Emit(f);
        while (OutputFrame(false, true) is { } o) Emit(o);
    }

    // ------------------------------------------------------------------ tables of a picture

    private static void Grow<T>(ref HPtr<T> p, int n)
    {
        if (p.IsNull || p.A!.Length < n) p = new T[n];
    }

    private static void Zero<T>(ref HPtr<T> p, int n)
    {
        if (p.IsNull || p.A!.Length < n) p = new T[n];
        else p.Clear(n);
    }

    private void InitTables()
    {
        var t = _fc.Tab;
        var sps = _fc.Ps.Sps;
        var pps = _fc.Ps.Pps;
        int ctus = (int)pps.CtbCount, ctbSize = 1 << sps.CtbLog2SizeY << sps.CtbLog2SizeY;
        if (t.Units.Length < ctus)
        {
            t.Units = Mem.NewArray<VvcCtuUnits>(ctus);
            t.Deblock = Mem.NewArray<DbParams>(ctus);
            t.Sao = Mem.NewArray<SaoParams>(ctus);
            t.Alf = Mem.NewArray<AlfParams>(ctus);
            _ctuSlice = new SliceContext?[ctus];
        }
        foreach (var u in t.Units) u.Head = null!;
        _ctuSlice.AsSpan().Clear();
        Grow(ref t.SliceIdx, ctus);
        t.SliceIdx.Fill(-1, ctus);
        Grow(ref t.Coeffs, ctus * ctbSize * 3);

        int cb = pps.MinCbWidth * pps.MinCbHeight, pu = pps.MinPuWidth * pps.MinPuHeight, tu = pps.MinTuWidth * pps.MinTuHeight;
        Zero(ref t.Imf, cb);
        Grow(ref t.Skip, cb);
        Grow(ref t.Ipm, cb);
        Grow(ref t.Qp[0], cb);
        Zero(ref t.Iaf, pu);
        Grow(ref t.Msf, pu);
        Grow(ref t.Mmi, pu);
        Grow(ref t.Mvf, pu);
        Zero(ref t.TuJointCbcrResidualFlag, tu);
        for (int i = 0; i < 2; i++)
        {
            Zero(ref t.CbWidth[i], cb);
            Grow(ref t.CqtDepth[i], cb);
            Grow(ref t.CbPosX[i], cb);
            Grow(ref t.CbPosY[i], cb);
            Grow(ref t.CbHeight[i], cb);
            Grow(ref t.CpMv[i], cb * MAX_CONTROL_POINTS);
            Grow(ref t.Cpm[i], cb);
            Grow(ref t.Pcmf[i], cb);
            Grow(ref t.TbWidth[i], tu);
            Grow(ref t.TbHeight[i], tu);
            Grow(ref t.MaxLenP[i], tu);
            Grow(ref t.MaxLenQ[i], tu);
            Grow(ref t.Qp[i + 1], tu);
            Zero(ref t.Msm[i], ((pps.Width + 31) >> 5) * ((pps.Height + 31) >> 5));
        }
        for (int i = 0; i < 3; i++) Zero(ref t.TuCodedFlag[i], tu);
        for (int i = 0; i < 6; i++) Zero(ref t.Bs[i], tu);
        Zero(ref t.Ispmf, ((pps.Width + 63) >> 6) * ((pps.Height + 63) >> 6));

        int ctbWidth = 1 << sps.CtbLog2SizeY;
        t.Sz.IbcBufferWidth = 2 * MAX_CTU_SIZE * MAX_CTU_SIZE / ctbWidth;
        for (int c = 0; c < (sps.R.SpsChromaFormatIdc != 0 ? 3 : 1); c++)
        {
            int w = pps.Width >> sps.Hshift[c], h = pps.Height >> sps.Vshift[c], ps = sps.PixelShift, border = c != 0 ? ALF_BORDER_CHROMA : ALF_BORDER_LUMA;
            Grow(ref t.SaoPixelBufferH[c], (w * 2 * pps.CtbHeight) << ps);
            Grow(ref t.SaoPixelBufferV[c], (h * 2 * pps.CtbWidth) << ps);
            for (int i = 0; i < 2; i++)
            {
                Grow(ref t.AlfPixelBufferH[c * 2 + i], (w * border * pps.CtbHeight) << ps);
                Grow(ref t.AlfPixelBufferV[c * 2 + i], h * ALF_PADDING_SIZE * pps.CtbWidth);
            }
            if (sps.R.SpsIbcEnabledFlag != 0)
                Zero(ref t.IbcVirBuf[c], t.Sz.IbcBufferWidth * ctbWidth * pps.CtbHeight << ps >> sps.Hshift[c] >> sps.Vshift[c]);
        }
    }

    // ------------------------------------------------------------------ start of a picture

    private VvcFrame? AllocFrame()
    {
        var sps = _fc.Ps.Sps;
        var pps = _fc.Ps.Pps;
        foreach (var frame in _fc.DPB)
        {
            if (frame.InUse != 0) continue;
            var v = frame.Frame.Frame;
            v.AllocVideo(sps.PixFmt, pps.Width, pps.Height, pool: _framePool);
            _sei.Common.AttachLcevc(v);
            SetTiming(v, _packet!);
            Images.ImageUtil.SetProps(v, Par);
            frame.Frame.Attach();
            frame.InUse = 1;
            frame.Flags = 0;
            (frame.Sps, frame.Pps) = (sps, pps);

            int slices = Math.Max(_pkt.Count, 1), ctus = (int)pps.CtbCount, mvf = ((pps.Width + 7) >> COL_MVF_LOG2) * ((pps.Height + 7) >> COL_MVF_LOG2);
            if (frame.RplBuffer.Length < slices) frame.RplBuffer = Mem.NewArray<RefPicListTab>(slices);
            foreach (var r in frame.RplBuffer) r.RefPicList[0].NbRefs = r.RefPicList[1].NbRefs = 0;
            (frame.Rpl, frame.NbRplElems) = (frame.RplBuffer, slices);
            if (frame.RplTabBuffer.Length < ctus) frame.RplTabBuffer = new RefPicListTab[ctus];
            frame.RplTab = frame.RplTabBuffer;
            frame.RplTab.AsSpan(0, ctus).Fill(frame.Rpl[0]);
            if (frame.DmvrBuffer.Length < mvf) frame.DmvrBuffer = new MvField[mvf];
            else frame.DmvrBuffer.AsSpan(0, mvf).Clear();
            frame.TabDmvrMvf = frame.DmvrBuffer;

            ref var win = ref frame.ScalingWin;
            win.LeftOffset = pps.R.PpsScalingWinLeftOffset * (1 << sps.Hshift[1]);
            win.RightOffset = pps.R.PpsScalingWinRightOffset * (1 << sps.Hshift[1]);
            win.TopOffset = pps.R.PpsScalingWinTopOffset * (1 << sps.Vshift[1]);
            win.BottomOffset = pps.R.PpsScalingWinBottomOffset * (1 << sps.Vshift[1]);
            frame.RefWidth = pps.R.PpsPicWidthInLumaSamples - win.LeftOffset - win.RightOffset;
            frame.RefHeight = pps.R.PpsPicHeightInLumaSamples - win.BottomOffset - win.TopOffset;
            if (_sei.FrameFieldPresent)
            {
                if (_sei.PictureStruct == 1) v.Flags |= FrameFlags.TopFieldFirst;
                if (_sei.PictureStruct != 0) v.Flags |= FrameFlags.Interlaced;
            }
            return frame;
        }
        return null;
    }

    private bool IsIdr => _s.VclUnitType is VVC_IDR_W_RADL or VVC_IDR_N_LP;

    private void SetPictType(Frame f)
    {
        if (IsIdr || _s.VclUnitType == VVC_CRA_NUT)
        {
            f.PictureType = PictureType.I;
            f.Flags |= FrameFlags.Key;
            return;
        }
        bool b = false, inter = false;
        if (_fc.Ps.Ph.R.PhInterSliceAllowedFlag != 0)
            for (int i = 0; i < _pkt.Count; i++)
                if (_pkt.Units[i].Slice is { } sl)
                {
                    inter |= sl.Header.ShSliceType != VVC_SLICE_TYPE_I;
                    b |= sl.Header.ShSliceType == VVC_SLICE_TYPE_B;
                }
        f.PictureType = !inter ? PictureType.I : b ? PictureType.B : PictureType.P;
    }

    /// <summary>ff_vvc_set_new_ref.</summary>
    private void SetNewRef()
    {
        var s = _s;
        var ph = _fc.Ps.Ph;
        var pps = _fc.Ps.Pps.R;
        var sps = _fc.Ps.Sps;
        foreach (var f in _fc.DPB)
            if (f.InUse != 0 && f.Sequence == s.SeqDecode && f.Poc == ph.Poc) throw FFmpegException.InvalidData("duplicate POC in a sequence");
        var r = AllocFrame() ?? throw FFmpegException.InvalidData("decoded picture buffer full");
        var v = r.Frame.Frame;
        SetPictType(v);
        _fc.Frame = r.Frame;
        _fc.Ref = r;
        if (s.NoOutputBeforeRecoveryFlag != 0 && (s.VclUnitType == VVC_RASL_NUT || s.GdrRecoveryPointPoc != INV_POC)) r.Flags = VVC_FRAME_FLAG_SHORT_REF;
        else if (ph.R.PhPicOutputFlag != 0) r.Flags = VVC_FRAME_FLAG_OUTPUT | VVC_FRAME_FLAG_SHORT_REF;
        if (ph.R.PhNonRefPicFlag == 0) r.Flags |= VVC_FRAME_FLAG_SHORT_REF;
        r.Poc = ph.Poc;
        r.Sequence = s.SeqDecode;
        v.CropLeft = pps.PpsConfWinLeftOffset << sps.Hshift[1];
        v.CropRight = pps.PpsConfWinRightOffset << sps.Hshift[1];
        v.CropTop = pps.PpsConfWinTopOffset << sps.Vshift[1];
        v.CropBottom = pps.PpsConfWinBottomOffset << sps.Vshift[1];
    }

    private void ExportParams()
    {
        var sps = _fc.Ps.Sps;
        var pps = _fc.Ps.Pps;
        var r = sps.R;
        _codedSize = (pps.Width, pps.Height);
        Par.PixelFormat = sps.PixFmt;
        Par.Width = pps.Width - ((pps.R.PpsConfWinLeftOffset + pps.R.PpsConfWinRightOffset) << sps.Hshift[1]);
        Par.Height = pps.Height - ((pps.R.PpsConfWinTopOffset + pps.R.PpsConfWinBottomOffset) << sps.Vshift[1]);
        Par.VideoDelay = r.SpsDpbParams.DpbMaxNumReorderPics[r.SpsMaxSublayersMinus1] != 0 ? 1 : 0;
        if (r.SpsVuiParametersPresentFlag == 0)
        {
            if (Par.ColorRange == ColorRange.Unspecified) Par.ColorRange = ColorRange.Mpeg; // in C the parser sets it, in the same context
            return;
        }
        var vui = r.Vui;
        Rational sar = new(0, 1);
        if (vui.VuiAspectRatioInfoPresentFlag != 0)
        {
            int idc = vui.VuiAspectRatioIdc;
            if (idc < Hevc.HevcParamSets.PixelAspect.Length) sar = new(Hevc.HevcParamSets.PixelAspect[idc].Item1, Hevc.HevcParamSets.PixelAspect[idc].Item2);
            else if (idc == 255) sar = new(vui.VuiSarWidth, vui.VuiSarHeight);
        }
        Par.SampleAspectRatio = sar;
        (Par.ColorPrimaries, Par.ColorTransfer, Par.ColorSpace, Par.ColorRange) = (2, 2, 2, ColorRange.Mpeg);
        if (vui.VuiColourDescriptionPresentFlag == 0) return;
        Par.ColorPrimaries = vui.VuiColourPrimaries is >= 1 and <= 12 and not 3 or 22 ? vui.VuiColourPrimaries : 2;
        Par.ColorTransfer = vui.VuiTransferCharacteristics is >= 1 and <= 18 and not 3 ? vui.VuiTransferCharacteristics : 2;
        Par.ColorSpace = vui.VuiMatrixCoeffs is <= 17 and not 3 ? vui.VuiMatrixCoeffs : 2;
        Par.ColorRange = vui.VuiFullRangeFlag != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
    }

    /// <summary>frame_setup.</summary>
    private void SetupFrame(SliceContext sc)
    {
        var s = _s;
        DecodeRecoveryFlag(s);
        int clvss = s.NoOutputBeforeRecoveryFlag != 0 && (IsIdr || s.VclUnitType is VVC_CRA_NUT or VVC_GDR_NUT) ? 1 : 0;
        Err(DecodePs(_ps, s, sc, clvss));
        _sei.NewFrame();
        Err(DecodeFramePs(_fc.Ps, _ps, sc, _pocTid0, clvss, s));
        Err(DecodeRecoveryPoc(s, _fc.Ps));
        if (IsIdr) VvcClearRefs(_fc);
        InitTables();
        if (_dspDepth != _fc.Ps.Sps.BitDepth)
        {
            _dspDepth = _fc.Ps.Sps.BitDepth;
            _fc.Vvcdsp = _fc.Vdsp = VvcDsp.Create(_dspDepth);
        }
        ExportParams();
    }

    /// <summary>frame_start.</summary>
    private void StartFrame(SliceContext sc)
    {
        var s = _s;
        var ph = _fc.Ps.Ph;
        if (_temporalId == 0 && ph.R.PhNonRefPicFlag == 0 && s.VclUnitType is not (VVC_RASL_NUT or VVC_RADL_NUT)) _pocTid0 = ph.Poc;
        for (int i = 0; i < _pkt.Count; i++)
            if (_pkt.Units[i] is { Type: VVC_PREFIX_SEI_NUT } u) _sei.Decode(_pkt.Rbsp, u.Offset, u.Size);
        try
        {
            SetNewRef();
            _sei.Common.Attach(_fc.Ref.Frame.Frame);
            if (_sei.Common.TakeGrain() is { } grain) StartGrain(_fc.Ref, grain);
            if (!IsIdr) VvcBumpFrame(s, _fc);
            _output = OutputFrame(sc.Sh.R.ShNoOutputOfPriorPicsFlag != 0, false);
            Err(VvcFrameRpl(s, _fc, sc));
        }
        catch
        {
            if (_fc.Ref is not null) VvcUnrefFrame(_fc, _fc.Ref, 0xFF);
            _fc.Ref = null!;
            throw;
        }
    }

    /// <summary>
    /// check_film_grain and the film grain part of ff_h2645_sei_to_frame. As C looks at the message after the latter has
    /// cleared it, only persistent film grain is applied.
    /// </summary>
    private void StartGrain(VvcFrame r, FilmGrain grain)
    {
        var (vui, f, depth) = (_fc.Ps.Sps.R.Vui, r.Frame.Frame, _fc.Ps.Sps.BitDepth);
        var source = new GrainSource(depth, depth, vui.VuiFullRangeFlag + 1, vui.VuiColourPrimaries, vui.VuiTransferCharacteristics, vui.VuiMatrixCoeffs);
        if (ExportFilmGrain) (f.SideData ??= []).Add(grain.ToSideData(r.Poc, f.Width, f.Height, source));
        else if (grain.Persistent && grain.Supports(f.PixelFormat) && grain.Matches(f, source))
        {
            r.Grain = grain;
            r.GrainFrame.AllocVideo(f.PixelFormat, f.Width, f.Height, pool: _framePool);
            r.GrainFrame.CopyProps(f);
        }
    }

    /// <summary>frame_end: film grain and the check of the picture hash.</summary>
    private void EndFrame()
    {
        var (r, pps) = (_fc.Ref, _fc.Ps.Pps);
        r.Grain?.Apply(r.GrainFrame, r.Frame.Frame, r.Poc);
        if ((Detect & ErrorDetection.CrcCheck) != 0 && _sei.Hash.Present && !_sei.Hash.Verify(r.Frame.Frame, pps.Width, pps.Height) && Explode)
            throw FFmpegException.InvalidData("the picture hash does not match");
    }

    // ------------------------------------------------------------------ slices

    private sbyte FindSymmetric(SliceContext sc, int lx, bool positive)
    {
        var refs = sc.Rpl[lx].Refs;
        int idx = -1, old = -1;
        for (int i = 0; i < sc.Sh.R.NumRefIdxActive[lx]; i++)
        {
            if (refs[i].IsLt != 0) continue;
            int diff = _fc.Ref.Poc - refs[i].Poc;
            if (positive ? diff > 0 && (idx < 0 || diff < old) : diff < 0 && (idx < 0 || diff > old)) (idx, old) = (i, diff);
        }
        return (sbyte)idx;
    }

    private void DecodeSlice(VvcUnit unit)
    {
        var s = _s;
        var fc = _fc;
        if (_nbSlices >= VVC_MAX_SLICES) throw FFmpegException.InvalidData("too many slices");
        if (_nbSlices >= fc.Slices.Length)
        {
            int n = fc.Slices.Length;
            Array.Resize(ref fc.Slices, n * 2 + 1);
            for (int i = n; i < fc.Slices.Length; i++) fc.Slices[i] = new() { SliceIdx = i };
        }
        var sc = fc.Slices[_nbSlices];
        var raw = unit.Slice!;
        bool first = _nbSlices == 0;
        sc.Ref = raw;
        s.VclUnitType = unit.Type;
        if (first) SetupFrame(sc);
        else if (raw.Ph != fc.Slices[0].Ref.Ph || raw.Pps != fc.Slices[0].Ref.Pps) throw FFmpegException.InvalidData("slice does not use the PH and PPS of the first slice");

        Err(VvcDecodeSh2(sc.Sh, fc.Ps, raw.Header));
        bool intra = raw.Header.ShSliceType == VVC_SLICE_TYPE_I;
        if (first) StartFrame(sc);
        else if (fc.Ref is null) throw FFmpegException.InvalidData("first slice in a frame missing");
        else if (!intra) Err(VvcSliceRpl(s, fc, sc));
        if (raw.Header.ShSliceType == VVC_SLICE_TYPE_B)
        {
            var sym = sc.Sh.RefIdxSym;
            (sym[0], sym[1]) = (FindSymmetric(sc, 0, true), FindSymmetric(sc, 1, false));
            if (sym[0] == -1 || sym[1] == -1) (sym[0], sym[1]) = (FindSymmetric(sc, 0, false), FindSymmetric(sc, 1, true));
        }
        InitEntryPoints(sc, unit);
        _nbSlices++;
    }

    /// <summary>slice_init_entry_points.</summary>
    private void InitEntryPoints(SliceContext sc, VvcUnit unit)
    {
        var sh = sc.Sh;
        int count = (int)sh.R.NumEntryPoints + 1, header = sc.Ref.HeaderSize;
        if (sc.Eps.Length < count)
        {
            int n = sc.Eps.Length;
            Array.Resize(ref sc.Eps, count);
            for (int i = n; i < count; i++) sc.Eps[i] = new();
        }
        sc.NbEps = count;
        int data = unit.Offset + header, size = unit.Size - header, pos = 0, ctu = 0;
        for (int i = 0; i < count; i++)
        {
            int left = size - pos, len = left;
            if (i + 1 < count)
            {
                int skipped = 0;
                long end = pos + (long)sh.R.ShEntryPointOffsetMinus1[i] + 1;
                while (skipped < unit.SkippedCount && unit.Skipped[skipped] <= pos + header) skipped++;
                while (skipped < unit.SkippedCount && unit.Skipped[skipped] <= end + header)
                {
                    end--;
                    skipped++;
                }
                len = (int)Math.Clamp(end - pos, 0, left);
            }
            var ep = sc.Eps[i];
            if (!ep.Cc.Init(_pkt.Rbsp, data + pos, data + pos + len)) throw FFmpegException.InvalidData("CABAC start");
            pos += len;
            ep.CtuStart = ctu;
            ep.CtuEnd = i + 1 == count ? (int)sh.NumCtusInCurrSlice : (int)sh.EntryPointStartCtu[i];
            foreach (var p in ep.Pp) p.Size = 0;
            for (int j = ep.CtuStart; j < ep.CtuEnd; j++)
            {
                int rs = (int)sh.CtbAddrInCurrSlice[j];
                _fc.Tab.SliceIdx[rs] = (short)sc.SliceIdx;
                _ctuSlice[rs] = sc;
            }
            ctu = ep.CtuEnd;
        }
    }

    // ------------------------------------------------------------------ packets

    private static void Err(int ret)
    {
        if (ret == ErrPatchWelcome) throw FFmpegException.NotSupported("VVC feature");
        Check(ret, "invalid VVC data");
    }

    protected override void Decode(Packet packet)
    {
        if (packet.Size == 0) return;
        _packet = packet;
        try
        {
            DecodeUnits(packet);
            if (_fc.Ref is null) return;
            RunFrame();
            EndFrame();
            _delayed.Enqueue(_output);
            _output = null;
            if (_delayed.Count >= _delay && _delayed.Dequeue() is { } o) Emit(o);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or NullReferenceException or OverflowException)
        {
            throw FFmpegException.InvalidData("damaged frame");
        }
        finally
        {
            if (_output is not null)
            {
                Recycle(_output);
                _output = null;
            }
        }
    }

    private void DecodeUnits(Packet packet)
    {
        _s.LastEos = _eos ? 1 : 0;
        _eos = false;
        _fc.Ref = null!;
        _nbSlices = 0;
        if (!_pkt.Split(packet.Data, _isNalff, _nalLengthSize)) throw FFmpegException.InvalidData("cannot split the packet");
        _pkt.Parse();
        for (int i = 0; i < _pkt.Count; i++)
        {
            var u = _pkt.Units[i];
            if (u.Type is VVC_EOB_NUT or VVC_EOS_NUT)
            {
                _s.LastEos = 1;
                continue;
            }
            _temporalId = u.TemporalId;
            if (u.LayerId > 0) throw FFmpegException.NotSupported("multilayer VVC");
            if (u.Slice is not null) DecodeSlice(u);
            else if (u.Aps is not null) DecodeAps(u.Aps);
            else if (u.Type == VVC_SUFFIX_SEI_NUT) _sei.Decode(_pkt.Rbsp, u.Offset, u.Size);
        }
    }

    /// <summary>ff_vvc_decode_aps.</summary>
    private void DecodeAps(H266RawAPS aps)
    {
        int id = aps.ApsAdaptationParameterSetId;
        switch (aps.ApsParamsType)
        {
            case VVC_ASP_TYPE_ALF:
                var alf = new VvcAlf();
                AlfDerive(alf, aps);
                _ps.AlfList[id] = alf;
                break;
            case VVC_ASP_TYPE_LMCS:
                _ps.LmcsList[id] = aps;
                break;
            case VVC_ASP_TYPE_SCALING:
                var sl = new VvcScalingList();
                ScalingDerive(sl, aps);
                _ps.ScalingList[id] = sl;
                break;
        }
    }

    // ------------------------------------------------------------------ the stages of thread.c, one after the other

    private void RunFrame()
    {
        var fc = _fc;
        var lc = _lc;
        var pps = fc.Ps.Pps;
        var sps = fc.Ps.Sps;
        lc.CuPool.Reset();
        lc.TuPool.Reset();
        lc.PalettePool.Reset();

        (fc.SaoMask, fc.AlfMask) = (0, 0);
        for (int i = 0; i < _nbSlices; i++)
        {
            var sh = fc.Slices[i].Sh.R;
            if (sps.R.SpsSaoEnabledFlag != 0) fc.SaoMask |= sh.ShSaoLumaUsedFlag | (sh.ShSaoChromaUsedFlag != 0 ? 6 : 0);
            if (sps.R.SpsAlfEnabledFlag != 0 && sh.ShAlfEnabledFlag != 0) fc.AlfMask |= 1 | sh.ShAlfCbEnabledFlag << 1 | sh.ShAlfCrEnabledFlag << 2;
        }

        bool wpp = sps.R.SpsEntropyCodingSyncEnabledFlag != 0;
        int width = pps.CtbWidth, height = pps.CtbHeight;
        for (int i = 0; i < _nbSlices; i++)
        {
            var sc = fc.Slices[i];
            lc.Sc = sc;
            for (int j = 0; j < sc.NbEps; j++)
            {
                var ep = sc.Eps[j];
                lc.Ep = ep;
                for (int k = ep.CtuStart; k < ep.CtuEnd; k++)
                {
                    int rs = (int)sc.Sh.CtbAddrInCurrSlice[k], rx = rs % width, ry = rs / width;
                    Err(VvcCodingTreeUnit(lc, k, rs, rx, ry));
                    if (wpp && rx == pps.CtbToColBd[rx] && j + 1 < sc.NbEps && ry + 1 != pps.CtbToRowBd[ry + 1])
                    {
                        var next = sc.Eps[j + 1];
                        ep.CabacState.CopyTo(next.CabacState, 0);
                        for (int c = 0; c < 3; c++)
                        {
                            next.Pp[c].Size = ep.Pp[c].Size;
                            ep.Pp[c].Entries.CopyTo(next.Pp[c].Entries, 0);
                        }
                        VvcEpInitStatCoeff(next, sps.BitDepth, sps.R.SpsPersistentRiceAdaptationEnabledFlag);
                    }
                }
            }
        }

        // Rows of CTUs close together for the cache: a stage that changes samples which an earlier stage of the next row still reads
        // runs one row behind it.
        for (int row = 0; row < height + 3; row++)
        {
            RunRow(lc, 0, row, width, height);
            RunRow(lc, 1, row, width, height);
            RunRow(lc, 2, row, width, height);
            RunRow(lc, 3, row - 1, width, height);
            RunRow(lc, 4, row - 1, width, height);
            RunRow(lc, 5, row - 1, width, height);
            RunRow(lc, 6, row - 2, width, height);
            RunRow(lc, 7, row - 3, width, height);
        }
    }

    private void RunRow(VvcLocal lc, int stage, int row, int width, int height)
    {
        if ((uint)row >= (uint)height) return;
        if (stage == 3)
        {
            // whole rows of samples, which the hardware can prefetch
            int log2 = _fc.Ps.Sps.CtbLog2SizeY;
            for (int rx = 0, end; rx < width; rx = end + 1)
            {
                for (end = rx; end < width && _ctuSlice[row * width + end] is { } sc && sc.Sh.R.ShLmcsUsedFlag != 0; end++) lc.Sc = sc;
                if (end > rx) VvcLmcsFilter(lc, rx << log2, row << log2, end - rx << log2);
            }
            return;
        }
        for (int rx = 0; rx < width; rx++) RunStage(lc, stage, row * width + rx, rx, row);
    }

    private void RunStage(VvcLocal lc, int stage, int rs, int rx, int ry)
    {
        if (_ctuSlice[rs] is not { } sc) return;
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
