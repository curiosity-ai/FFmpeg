// Port of libavcodec/vvc_parser.c (LGPL-2.1-or-later).
using SharpFF.Util;
using static SharpFF.Codec.Vvc.VvcSyntax;

namespace SharpFF.Codec.Vvc;

/// <summary>Splits an Annex B stream into picture units and joins these to access units.</summary>
internal sealed class VvcParser : Parser
{
    private readonly FrameCombiner _combiner = new();
    private readonly VvcCbs _cbs = new();
    private readonly VvcPacket _pkt;
    private byte[] _extradata = [], _au = [];
    private int _auSize, _nalLengthSize;
    private bool _parsedExtradata, _isNalff, _frameStartFound;
    private int _prevLayer = 255, _prevPoc = int.MaxValue, _prevTid0Poc = int.MaxValue;
    private ulong _state;

    public VvcParser()
    {
        _pkt = new(_cbs) { HeadersOnly = true };
        Par = new() { CodecType = MediaType.Video };
    }

    public override void Configure(CodecParameters par)
    {
        if (!_parsedExtradata) _extradata = par.ExtraData;
    }

    private void Start()
    {
        if (_parsedExtradata || _extradata.Length == 0) return;
        _parsedExtradata = true;
        try
        {
            _isNalff = _extradata[0] != 0;
            if (_isNalff ? _pkt.SplitVvcc(_extradata, out _nalLengthSize) : _pkt.Split(_extradata, false, 0)) _pkt.Parse();
        }
        catch (SharpFFException)
        {
            Log.Warn("Failed to parse extradata.");
        }
    }

    public override void Reset()
    {
        _combiner.Reset();
        _frameStartFound = false;
        _state = 0;
        _auSize = 0;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        Start();
        bool flush = input.IsEmpty;
        int end = flush ? 0 : FindFrameEnd(input);
        var unit = _combiner.Combine(input, end, out int consumed);
        if (end < 0)
            foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
        if (unit.IsEmpty)
        {
            frame = default;
            return consumed;
        }
        frame = ParseUnit(unit, out bool error);
        if (frame.IsEmpty && flush && !error) frame = TakeAu();
        return consumed;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        Start();
        ParseUnit(frame, out _);
    }

    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        ulong state = _state;
        for (int i = 0; i < buf.Length; i++)
        {
            state = state << 8 | buf[i];
            if ((state >> 24 & 0xFFFFFF) != 1)
            {
                // skip to the next possible start code
                if (i >= 5)
                {
                    int z = buf[(i - 4)..].IndexOf("\0\0\x01"u8);
                    int next = z < 0 ? buf.Length : i - 4 + z;
                    if (next - 6 > i)
                    {
                        i = next - 6;
                        state = 0;
                        for (int k = 7; k >= 0; k--) state = state << 8 | (i - k >= 0 ? buf[i - k] : (byte)0xFF);
                    }
                }
                continue;
            }
            int codeLen = (uint)(state >> 24) == 1 ? 4 : 3, nut = (int)(state >> 11) & 0x1F;
            bool found = false;
            if (nut is >= VVC_OPI_NUT and <= VVC_PREFIX_APS_NUT or VVC_AUD_NUT or VVC_PREFIX_SEI_NUT or 26 or 28 or 29)
            {
                found = _frameStartFound;
                _frameStartFound = false;
            }
            else if (nut == VVC_PH_NUT || (IsSlice(nut) && buf[i] >> 7 != 0))
            {
                found = _frameStartFound;
                _frameStartFound = !found;
            }
            if (!found) continue;
            _state = state;
            return i - (codeLen + 2);
        }
        _state = state;
        return int.MaxValue;
    }

    private static bool IsSlice(int nut) => nut is <= VVC_RASL_NUT or >= VVC_IDR_W_RADL and <= VVC_GDR_NUT;

    private ReadOnlySpan<byte> TakeAu()
    {
        int n = _auSize;
        _auSize = 0;
        return _au.AsSpan(0, n);
    }

    /// <summary>parse_nal_units: an access unit if <paramref name="buf"/> completes one.</summary>
    private ReadOnlySpan<byte> ParseUnit(ReadOnlySpan<byte> buf, out bool error)
    {
        error = true;
        H266RawSlice? slice = null;
        var type = PictureType.I;
        VvcUnit? first = null;
        try
        {
            if (!_pkt.Split(buf, _isNalff, _nalLengthSize)) return default;
            _pkt.Parse();
        }
        catch (Exception e) when (e is SharpFFException or IndexOutOfRangeException)
        {
            return default;
        }
        bool haveHeader = false;
        for (int i = 0; i < _pkt.Count; i++)
        {
            var u = _pkt.Units[i];
            if (slice is null && u.Type == VVC_PH_NUT) haveHeader = true;
            if (u.Slice is not { } s) continue;
            if (slice is null)
            {
                (slice, first) = (s, u);
                if (!haveHeader && s.Header.ShPictureHeaderInSliceHeaderFlag == 0) return default;
            }
            if (s.Header.ShSliceType == VVC_SLICE_TYPE_B) type = PictureType.B;
            else if (s.Header.ShSliceType == VVC_SLICE_TYPE_P && type == PictureType.I) type = PictureType.P;
        }
        if (slice is null) return default;
        if (_au.Length < _auSize + buf.Length) Array.Resize(ref _au, Math.Max(_au.Length * 2, _auSize + buf.Length));
        buf.CopyTo(_au.AsSpan(_auSize));
        _auSize += buf.Length;
        error = false;
        if (!IsAuStart(slice, first!)) return default;
        UpdateRecovery(first!.Type, slice.Ph);
        SetProperties(slice, first!, type);
        return TakeAu();
    }

    private bool IsAuStart(H266RawSlice slice, VvcUnit unit)
    {
        var ph = slice.Ph;
        int maxLsb = 1 << (slice.Sps.SpsLog2MaxPicOrderCntLsbMinus4 + 4), lsb = ph.PhPicOrderCntLsb, msb;
        if (ph.PhPocMsbCyclePresentFlag != 0) msb = ph.PhPocMsbCycleVal * maxLsb;
        else if (unit.Type is VVC_IDR_W_RADL or VVC_IDR_N_LP || _prevTid0Poc == int.MaxValue) msb = 0;
        else
        {
            int prevLsb = _prevTid0Poc & (maxLsb - 1);
            msb = _prevTid0Poc - prevLsb;
            if (lsb < prevLsb && prevLsb - lsb >= maxLsb / 2) msb += maxLsb;
            else if (lsb > prevLsb && lsb - prevLsb > maxLsb / 2) msb -= maxLsb;
        }
        int poc = msb + lsb;
        bool start = unit.LayerId <= _prevLayer || poc != _prevPoc;
        _prevLayer = unit.LayerId;
        _prevPoc = poc;
        if (unit.TemporalId == 0 && ph.PhNonRefPicFlag == 0 && unit.Type is not (VVC_RADL_NUT or VVC_RASL_NUT)) _prevTid0Poc = poc;
        return start;
    }

    private int _recovered = -1, _pictureRecovered = -1, _recoveryPoc;
    private bool _skipRasl;
    public override int FullPicture => _pictureRecovered;

    private void UpdateRecovery(int type, H266RawPictureHeader ph)
    {
        if (type is VVC_IDR_W_RADL or VVC_IDR_N_LP or VVC_CRA_NUT)
        {
            _skipRasl = type == VVC_CRA_NUT && _recovered < 0;
            _recovered = 1;
        }
        else if (type == VVC_GDR_NUT && _recovered < 0)
        {
            _recoveryPoc = (int)Math.Min(_prevPoc + (long)Math.Min((uint)ph.PhRecoveryPocCnt, int.MaxValue), int.MaxValue);
            _recovered = 0;
        }
        if (_recovered == 0 && _prevPoc >= _recoveryPoc) _recovered = 1;
        _pictureRecovered = _skipRasl && type == VVC_RASL_NUT ? 0 : _recovered;
    }

    /// <summary>set_parser_ctx.</summary>
    private void SetProperties(H266RawSlice slice, VvcUnit unit, PictureType type)
    {
        var sps = slice.Sps;
        var pps = slice.Pps;
        PictureType = type;
        IsKey = unit.Type is VVC_IDR_W_RADL or VVC_IDR_N_LP or VVC_CRA_NUT or VVC_GDR_NUT;
        var par = Par!;
        int c = sps.SpsChromaFormatIdc;
        par.Width = pps.PpsPicWidthInLumaSamples - (pps.PpsConfWinLeftOffset + pps.PpsConfWinRightOffset) * (c is 1 or 2 ? 2 : 1);
        par.Height = pps.PpsPicHeightInLumaSamples - (pps.PpsConfWinTopOffset + pps.PpsConfWinBottomOffset) * (c == 1 ? 2 : 1);
        (par.Profile, par.Level) = (sps.ProfileTierLevel.GeneralProfileIdc, sps.ProfileTierLevel.GeneralLevelIdc);
        (par.ColorSpace, par.ColorPrimaries, par.ColorTransfer) = (sps.Vui.VuiMatrixCoeffs, sps.Vui.VuiColourPrimaries, sps.Vui.VuiTransferCharacteristics);
        par.ColorRange = sps.Vui.VuiFullRangeFlag != 0 ? ColorRange.Jpeg : ColorRange.Mpeg;
        if (sps.SpsPtlDpbHrdParamsPresentFlag != 0 && sps.SpsTimingHrdParamsPresentFlag != 0)
        {
            uint num = sps.SpsGeneralTimingHrdParameters.NumUnitsInTick, den = sps.SpsGeneralTimingHrdParameters.TimeScale;
            if (num != 0 && den != 0) par.FrameRate = Rational.Reduce(den, num, 1 << 30);
        }
    }
}
