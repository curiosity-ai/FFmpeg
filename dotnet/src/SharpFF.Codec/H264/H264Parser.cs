// Port of libavcodec/h264_parser.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.H264;

/// <summary>Splits an Annex B stream into access units (one field per unit for field pictures) and reads the first slice header.</summary>
public sealed class H264Parser : Parser
{
    private const int StructUnknown = 0;

    private readonly FrameCombiner _combiner = new();
    private readonly H264ParamSets _ps = new();
    private readonly H264Sei _sei = new();
    private readonly H264PredWeight _pwt = new();
    private readonly byte[] _history = new byte[16];
    private readonly int[] _fieldPoc = new int[2];
    private byte[] _rbsp = [];
    private byte[] _extradata = [];
    private H264Poc _poc;
    private int _picPoc;
    /// <summary>Of the last picture; Sps is null unless its slice header was complete.</summary>
    internal (H264Sps? Sps, H264Sei Sei, int Poc, int Structure, int FrameNum) Last => (_sliceRead ? _ps.Sps : null, _sei, _picPoc, _structure, _poc.FrameNum);
    /// <summary>More about it: whether the second field is in the same packet, with its POC or int.MaxValue, and whether memory_management_control_operation 5 is in the header.</summary>
    internal (bool IsIdr, bool IsReference, bool HasReset, bool HasSecondField, int SecondPoc) LastMarking => (_idr, _reference, _reset, _hasSecond, _secondPoc);
    internal H264ParamSets ParamSets => _ps;
    private bool _idr, _reference, _hasSecond;
    private int _secondPoc;
    private bool _sliceRead;
    private bool _reset;
    private int _historyCount;
    private uint _lastMb, _state = 7;
    private bool _frameStartFound, _gotFirst, _isAvc;
    /// <summary>picture_structure of the last picture is a frame, not a field.</summary>
    public bool IsFrame => _structure == Pict.Frame;
    private int _nalLengthSize, _structure, _lastFrameNum = int.MaxValue, _lastStructure = StructUnknown;

    private int _recovered = -1, _recoveryFrame = -1;
    public override int FullPicture => _recovered;

    /// <summary>update_recovery: whole from an IDR picture on, or from the reference picture that the last recovery point names.</summary>
    private void UpdateRecovery(int type, int refIdc, H264Sps sps)
    {
        int count = _sei.RecoveryFrameCnt, mask = (1 << sps.Log2MaxFrameNum) - 1, frame = _poc.FrameNum;
        if (type == NalType.IdrSlice)
        {
            (_recovered, _recoveryFrame) = (1, -1);
            return;
        }
        if (_recovered == 1) return;
        if (count >= 0 && (_recoveryFrame < 0 || (_recoveryFrame - frame & mask) > count)) (_recovered, _recoveryFrame) = (0, frame + count & mask);
        if (_recoveryFrame == frame && refIdc != 0) (_recovered, _recoveryFrame) = (1, -1);
    }

    /// <summary>Reads parameter sets like the decoder, which accepts or rejects other damaged ones than the parser.</summary>
    internal void ActAsDecoder(CodecOptions options, uint codecTag) => (_asDecoder, _codecTag, _ps.IgnoreCrop, _ps.Strict) = (true, codecTag, options.IgnoreCrop, options.Strict >= 1);
    private bool _asDecoder;
    private uint _codecTag;

    public H264Parser() => Par = new() { CodecType = MediaType.Video };

    public override void Configure(CodecParameters par)
    {
        if (!_gotFirst) _extradata = par.ExtraData;
    }

    private void Start()
    {
        if (_gotFirst) return;
        _gotFirst = true;
        if (_extradata.Length > 0) H264ParseUtil.DecodeExtradata(_extradata, _ps, ref _isAvc, ref _nalLengthSize);
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        Start();
        int end = input.IsEmpty ? 0 : FindFrameEnd(input);
        frame = _combiner.Combine(input, end, out int consumed);
        if (end < 0) FindFrameEnd(_combiner.Pending); // update the state
        if (!frame.IsEmpty) ParseNalUnits(frame, false);
        return consumed;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        Start();
        ParseNalUnits(frame, true);
    }

    public override void Reset()
    {
        _combiner.Reset();
        _state = 7;
        _frameStartFound = false;
        _historyCount = 0;
    }

    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        int nextAvc = _isAvc ? 0 : buf.Length, i;
        uint state = _state > 13 ? 7 : _state;
        for (i = 0; i < buf.Length; i++)
        {
            if (i >= nextAvc)
            {
                long size = 0;
                i = nextAvc;
                if (_nalLengthSize > buf.Length - i) return buf.Length;
                for (int j = 0; j < _nalLengthSize; j++) size = size << 8 | buf[i++];
                if (size == 0 || size > buf.Length - i) return buf.Length;
                nextAvc = i + (int)size;
                state = 5;
            }
            if (state == 7)
            {
                int z = buf[i..nextAvc].IndexOf((byte)0);
                i = z < 0 ? nextAvc : i + z;
                if (i < nextAvc) state = 2;
            }
            else if (state <= 2)
            {
                if (buf[i] == 1) state ^= 5;
                else if (buf[i] != 0) state = 7;
                else state >>= 1;
            }
            else if (state <= 5)
            {
                int type = buf[i] & 0x1F;
                if (type is NalType.Sei or NalType.Sps or NalType.Pps or NalType.Aud)
                {
                    if (_frameStartFound)
                    {
                        i++;
                        goto found;
                    }
                }
                else if (type is NalType.Slice or NalType.Dpa or NalType.IdrSlice)
                {
                    state += 8;
                    continue;
                }
                state = 7;
            }
            else
            {
                _history[_historyCount++] = buf[i];
                var gb = new H264Bits(_history, 0, 8 * _historyCount, false);
                uint last = _lastMb, mb = gb.UeLong();
                if (gb.Left <= 0 && _historyCount <= 5) continue;
                _lastMb = mb;
                if (!_frameStartFound) _frameStartFound = true;
                else if (mb <= last)
                {
                    i -= _historyCount - 1;
                    _historyCount = 0;
                    goto found;
                }
                _historyCount = 0;
                state = 7;
            }
        }
        _state = state;
        return _isAvc ? nextAvc : int.MaxValue;
    found:
        _state = 7;
        _frameStartFound = false;
        return _isAvc ? nextAvc : i - (int)(state & 5);
    }

    private static int FindStartCode(ReadOnlySpan<byte> buf, int pos, int nextAvc)
    {
        // avpriv_find_start_code over [pos, nextAvc + 1): position of the byte after 00 00 01
        int end = Math.Min(nextAvc, buf.Length);
        int i = pos < end ? buf[pos..end].IndexOf("\0\0\x01"u8) : -1;
        return i < 0 ? end : pos + i + 3;
    }

    private bool ParseNalUnits(ReadOnlySpan<byte> buf, bool complete)
    {
        PictureType = PictureType.I;
        IsKey = _sliceRead = false;
        _sei.Reset();
        _sei.FpaCancel = -1;
        _sei.X264Build = -1;
        if (_rbsp.Length < buf.Length + 256) _rbsp = new byte[buf.Length + buf.Length / 2 + 256];
        int pos = 0, nextAvc = _isAvc ? 0 : buf.Length;
        bool firstField = false;
        while (true)
        {
            if (pos >= nextAvc)
            {
                if (pos >= buf.Length - _nalLengthSize) break;
                int size = 0;
                for (int i = 0; i < _nalLengthSize; i++) size = size << 8 | buf[pos++];
                if (size <= 0 || size > buf.Length - pos) break;
                nextAvc = pos + size;
            }
            else
            {
                pos = FindStartCode(buf, pos, nextAvc);
                if (pos >= buf.Length) break;
                if (pos >= nextAvc) continue;
            }
            int length = nextAvc - pos, start = pos, state = buf[pos];
            if ((state & 0x1f) is NalType.Slice or NalType.IdrSlice or NalType.Dpa)
                length = Math.Min(length, (state & 0x1f) == NalType.IdrSlice || (state >> 5 & 3) == 0 ? 60 : 1000);
            int consumed = H264Packet.ExtractRbsp(buf.Slice(pos, length), _rbsp, out int unescaped);
            _rbsp.AsSpan(unescaped, 64).Clear();
            var unit = buf.Slice(pos, consumed);
            if (unescaped == consumed && !_asDecoder) // not copied in C: headers that run over their end continue in what follows
                buf.Slice(pos + consumed, Math.Min(buf.Length - pos - consumed, 64)).CopyTo(_rbsp.AsSpan(unescaped));
            if (consumed == length && length < nextAvc - pos) pos = _isAvc ? nextAvc : pos + consumed - 3;
            else pos += consumed;
            if (_asDecoder && (_rbsp[0] & 0x80) != 0) continue;
            int refIdc = _rbsp[0] >> 5 & 3, type = _rbsp[0] & 31;
            bool header = type is NalType.Sps or NalType.Pps or NalType.Sei;
            int bits = _asDecoder && header ? H264Packet.BitLength(_rbsp.AsSpan(0, unescaped), true) : unescaped * 8;
            var gb = new H264Bits(_rbsp, 1, Math.Max(bits - 8, 0), header);

            if (firstField)
            {
                if (type is NalType.Slice or NalType.IdrSlice or NalType.Dpa && IsSecondField(gb, type, refIdc, out int second))
                {
                    RepeatPict++;
                    (_hasSecond, _secondPoc) = (true, second);
                    bool known = !_reset && refIdc != 0 && !(_ps.Sps!.PicStructPresent && _sei.TimingPresent && (_sei.CtType & 3) == 1) &&
                        second != int.MaxValue && second != _picPoc;
                    Par!.FieldOrder = !known ? FieldOrder.Unknown : _structure == Pict.Top
                        ? _picPoc < second ? FieldOrder.TT : FieldOrder.TB
                        : _picPoc < second ? FieldOrder.BB : FieldOrder.BT;
                    break;
                }
                if (type is not (NalType.Sps or NalType.Pps)) continue;
            }
            switch (type)
            {
                case NalType.Sps:
                    if (_asDecoder) H264ParseUtil.DecodeSpsNal(gb, unit, _ps, _codecTag);
                    else _ps.DecodeSps(ref gb, false);
                    break;
                case NalType.Pps:
                    // size_bits is 0 in the C parser, which so never reads the extension
                    _ps.DecodePps(ref gb, _asDecoder);
                    break;
                case NalType.Sei:
                    _sei.Decode(ref gb, _ps);
                    break;
                case NalType.IdrSlice:
                    IsKey = true;
                    _poc.PrevFrameNum = _poc.PrevFrameNumOffset = _poc.PrevPocMsb = _poc.PrevPocLsb = 0;
                    goto case NalType.Slice;
                case NalType.Slice:
                case NalType.Dpa:
                    if (!ParseSliceHeader(ref gb, type, refIdc)) return false;
                    (_idr, _reference, _hasSecond) = (type == NalType.IdrSlice, refIdc != 0, false);
                    _sliceRead = true;
                    if (!complete || _structure == Pict.Frame) return true;
                    firstField = true;
                    break;
            }
        }
        return firstField;
    }

    /// <summary>parse_second_field; poc is int.MaxValue when unknown.</summary>
    private bool IsSecondField(H264Bits gb, int type, int refIdc, out int poc)
    {
        poc = int.MaxValue;
        if (gb.UeLong() != 0) return false;
        gb.Ue31();
        uint id = (uint)gb.Ue();
        if (id >= H264ParamSets.MaxPps || _ps.PpsList[id] is not { } pps) return false;
        var sps = pps.Sps;
        if (sps.ResidualColorTransform) gb.Skip(2);
        var state = _poc; // the state of the first field does not change
        state.FrameNum = gb.Get(sps.Log2MaxFrameNum);
        if (state.FrameNum != _poc.PrevFrameNum || sps.FrameMbsOnly != 0 || gb.Get1() == 0) return false;
        int structure = Pict.Top + gb.Get1();
        if (structure == _structure || gb.Left < 0) return false;
        if (type == NalType.IdrSlice)
        {
            state.PrevFrameNum = state.PrevFrameNumOffset = state.PrevPocMsb = state.PrevPocLsb = 0;
            gb.UeLong();
        }
        if (sps.PocType == 0) state.PocLsb = gb.Get(sps.Log2MaxPocLsb);
        if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero) state.DeltaPoc0 = gb.Se();
        Span<int> fieldPoc = [int.MaxValue, int.MaxValue];
        if (sps == _ps.Sps && gb.Left >= 0 && state.Init(fieldPoc, out int p, sps, structure, refIdc)) poc = p;
        return true;
    }

    private bool ParseSliceHeader(ref H264Bits gb, int nalType, int refIdc)
    {
        gb.UeLong();
        int sliceType = gb.Ue31();
        PictureType = (sliceType % 5) switch
        {
            0 => PictureType.P,
            1 => PictureType.B,
            2 => PictureType.I,
            3 => PictureType.SP,
            _ => PictureType.SI,
        };
        if (_sei.RecoveryFrameCnt >= 0) IsKey = true;
        uint id = (uint)gb.Ue();
        if (id >= H264ParamSets.MaxPps || _ps.PpsList[id] is not { } pps) return false;
        var sps = pps.Sps;
        (_ps.Pps, _ps.Sps) = (pps, sps);
        if (sps.RefFrameCount <= 1 && pps.RefCount0 <= 1 && PictureType == PictureType.I) IsKey = true;
        _poc.FrameNum = gb.Get(sps.Log2MaxFrameNum);
        UpdateRecovery(nalType, refIdc, sps);
        var par = Par!;
        par.Width = 16 * sps.MbWidth - (sps.CropRight + sps.CropLeft);
        par.Height = 16 * sps.MbHeight - (sps.CropTop + sps.CropBottom);
        if (par.Width <= 0 || par.Height <= 0) (par.Width, par.Height) = (16 * sps.MbWidth, 16 * sps.MbHeight);
        par.PixelFormat = (sps.BitDepthLuma, sps.ChromaFormatIdc) switch
        {
            (8, 3) => PixelFormat.Yuv444p,
            (8, 2) => PixelFormat.Yuv422p,
            (8, _) => PixelFormat.Yuv420p,
            (9, 3) => PixelFormat.Yuv444p9le,
            (9, 2) => PixelFormat.Yuv422p9le,
            (9, _) => PixelFormat.Yuv420p9le,
            (10, 3) => PixelFormat.Yuv444p10le,
            (10, 2) => PixelFormat.Yuv422p10le,
            (10, _) => PixelFormat.Yuv420p10le,
            _ => PixelFormat.None,
        };
        par.Profile = sps.Profile;
        par.Level = sps.LevelIdc;
        _structure = Pict.Frame;
        if (sps.FrameMbsOnly != 0) par.FieldOrder = FieldOrder.Progressive;
        else if (gb.Get1() != 0) _structure = Pict.Top + gb.Get1();
        if (nalType == NalType.IdrSlice) gb.UeLong();
        if (sps.PocType == 0)
        {
            _poc.PocLsb = gb.Get(sps.Log2MaxPocLsb);
            if (pps.PicOrderPresent == 1 && _structure == Pict.Frame) _poc.DeltaPocBottom = gb.Se();
        }
        if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero)
        {
            _poc.DeltaPoc0 = gb.Se();
            if (pps.PicOrderPresent == 1 && _structure == Pict.Frame) _poc.DeltaPoc1 = gb.Se();
        }
        _fieldPoc[0] = _fieldPoc[1] = int.MaxValue;
        if (!_poc.Init(_fieldPoc, out _picPoc, sps, _structure, refIdc)) return false;
        _reset = false;
        if (refIdc != 0 && nalType != NalType.IdrSlice && !ScanMmcoReset(ref gb, sps, pps, out _reset)) return false;
        _poc.PrevFrameNum = _reset ? 0 : _poc.FrameNum;
        _poc.PrevFrameNumOffset = _reset ? 0 : _poc.FrameNumOffset;
        if (refIdc != 0)
            (_poc.PrevPocMsb, _poc.PrevPocLsb) = !_reset ? (_poc.PocMsb, _poc.PocLsb) : (0, _structure == Pict.Bottom ? 0 : _fieldPoc[0]);

        if (_sei.TimingPresent && !_sei.ProcessPictureTiming(sps)) _sei.TimingPresent = false;
        bool timing = sps.PicStructPresent && _sei.TimingPresent;
        int frame = _structure == Pict.Frame ? 1 : 0;
        RepeatPict = !timing ? frame : _sei.PicStruct switch
        {
            1 or 2 => 0,
            0 or 3 or 4 => 1,
            5 or 6 => 2,
            7 => 3,
            8 => 5,
            _ => frame,
        };
        SetFieldOrder(sps, par, timing);
        if (sps.TimingInfoPresent)
        {
            long den = sps.TimeScale;
            if ((uint)_sei.X264Build < 44u) den *= 2;
            var r = Rational.Reduce(sps.NumUnitsInTick * 2L, den, 1 << 30);
            par.FrameRate = new(r.Den, r.Num);
        }
        return true;
    }

    private void SetFieldOrder(H264Sps sps, CodecParameters par, bool timing)
    {
        int f0 = _fieldPoc[0], f1 = _fieldPoc[1];
        if (_structure == Pict.Frame)
        {
            if (timing)
            {
                par.FieldOrder = _sei.PicStruct switch { 3 or 5 => FieldOrder.TT, 4 or 6 => FieldOrder.BB, _ => FieldOrder.Progressive };
                if (par.FieldOrder != FieldOrder.Progressive && f0 != f1) par.FieldOrder = f0 < f1 ? FieldOrder.TT : FieldOrder.BB;
            }
            else if (f0 != f1) par.FieldOrder = f0 < f1 ? FieldOrder.TT : FieldOrder.BB;
            else if (sps.MbAff) par.FieldOrder = FieldOrder.TT;
            return;
        }
        par.FieldOrder = _poc.FrameNum == _lastFrameNum && _lastStructure != StructUnknown && _lastStructure != _structure
            ? _lastStructure == Pict.Top ? FieldOrder.TT : FieldOrder.BB : FieldOrder.Unknown;
        _lastStructure = _structure;
        _lastFrameNum = _poc.FrameNum;
    }

    /// <summary>scan_mmco_reset: false on invalid data.</summary>
    private bool ScanMmcoReset(ref H264Bits gb, H264Sps sps, H264Pps pps, out bool reset)
    {
        reset = false;
        int nos = (int)PictureType & 3;
        if (pps.RedundantPicCntPresent) gb.Ue();
        if (nos == 3) gb.Get1();
        if (!H264ParseUtil.ParseRefCount(out int lists, out int c0, out int c1, ref gb, pps, nos, _structure)) return false;
        if (nos != 1)
            for (int list = 0; list < lists; list++)
            {
                if (gb.Get1() == 0) continue;
                for (int i = 0; ; i++)
                {
                    uint op = (uint)gb.Ue31();
                    if (op > 3) return false;
                    if (op == 3) break;
                    gb.UeLong();
                    if (i >= (list == 0 ? c0 : c1)) return false;
                }
            }
        if ((pps.WeightedPred != 0 && nos == 2) || (pps.WeightedBipredIdc == 1 && nos == 3)) _pwt.Parse(ref gb, sps, c0, c1, nos == 3, _structure == Pict.Frame);
        if (gb.Get1() == 0) return true;
        for (int i = 0; i < H264Bits.MaxMmco; i++)
        {
            if (gb.Left < 1) return false;
            uint op = (uint)gb.Ue31();
            if (op > 6) return false;
            if (op == 0) return true;
            if (op == 5)
            {
                reset = true;
                return true;
            }
            if (op is 1 or 3) gb.UeLong();
            if (op is 2 or 3 or 4 or 6) gb.Ue31();
        }
        return true;
    }
}
