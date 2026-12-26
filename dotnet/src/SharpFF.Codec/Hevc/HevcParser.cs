// Port of libavcodec/hevc/parser.c (LGPL-2.1-or-later).
using SharpFF.Codec.H264;
using SharpFF.Util;

namespace SharpFF.Codec.Hevc;

/// <summary>Splits an Annex B stream into access units and reads the first slice header.</summary>
internal sealed class HevcParser : Parser
{
    private readonly FrameCombiner _combiner = new();
    private readonly HevcParamSets _ps = new();
    private readonly HevcSei _sei = new();
    private readonly HevcPacket _pkt = new() { HeadersOnly = true };
    private byte[] _extradata = [];
    private bool _parsedExtradata, _isNalff, _frameStartFound;
    private int _nalLengthSize, _pocTid0;
    private ulong _state = ulong.MaxValue;

    public HevcParser() => Par = new() { CodecType = MediaType.Video };

    public override void Configure(CodecParameters par)
    {
        if (!_parsedExtradata) _extradata = par.ExtraData;
    }

    private void Start()
    {
        if (_parsedExtradata || _extradata.Length == 0) return;
        _parsedExtradata = true;
        HevcParseUtil.DecodeExtradata(_extradata, _ps, _sei, ref _isNalff, ref _nalLengthSize, true);
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        Start();
        int end = input.IsEmpty ? 0 : FindFrameEnd(input);
        frame = _combiner.Combine(input, end, out int consumed);
        if (end < 0)
            foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
        if (!frame.IsEmpty) ParseNalUnits(frame);
        return consumed;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        Start();
        ParseNalUnits(frame);
    }

    public override void Reset()
    {
        _combiner.Reset();
        _state = ulong.MaxValue;
        _frameStartFound = false;
    }

    /// <summary>hevc_find_frame_end.</summary>
    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        ulong state = _state;
        int i = 0;
        while (i < buf.Length)
        {
            if (i >= 7)
            {
                // the start code ends three bytes before the current one
                int z = buf[(i - 5)..].IndexOf("\0\0\x01"u8);
                int next = z < 0 ? buf.Length : i + z;
                if (next > i)
                {
                    int from = Math.Max(i, Math.Min(next, buf.Length) - 8);
                    for (i = from; i < next && i < buf.Length; i++) state = state << 8 | buf[i];
                    if (i >= buf.Length) break;
                }
            }
            state = state << 8 | buf[i];
            if (Check(state, buf[i]))
            {
                _state = state;
                return (state >> 48 & 0xFF) == 0 ? i - 6 : i - 5;
            }
            i++;
        }
        _state = state;
        return int.MaxValue;
    }

    private bool Check(ulong state, byte last)
    {
        if ((state >> 24 & 0xFFFFFF) != 1) return false;
        int type = (int)(state >> 17) & 0x3F, layer = (int)(state >> 11) & 0x3F;
        if (layer > 0) return false;
        if (type is (>= NalUnit.Vps and <= NalUnit.Eob) or NalUnit.SeiPrefix or (>= 41 and <= 44) or (>= 48 and <= 55))
        {
            if (!_frameStartFound) return false;
        }
        else if (NalUnit.IsSlice(type))
        {
            if (last >> 7 == 0) return false;
            if (!_frameStartFound)
            {
                _frameStartFound = true;
                return false;
            }
        }
        else return false;
        _frameStartFound = false;
        return true;
    }

    private void ParseNalUnits(ReadOnlySpan<byte> buf)
    {
        PictureType = PictureType.I;
        IsKey = false;
        _sei.Reset();
        if (!_pkt.Split(buf, _isNalff, _nalLengthSize)) return;
        for (int i = 0; i < _pkt.Count; i++)
        {
            ref var nal = ref _pkt.Nals[i];
            if (nal.LayerId > 0) continue;
            var gb = _pkt.Payload(nal);
            switch (nal.Type)
            {
                case NalUnit.Vps: _ps.DecodeVps(gb, _pkt.Raw(nal)); break;
                case NalUnit.Sps: _ps.DecodeSps(gb, _pkt.Raw(nal), 0, true); break;
                case NalUnit.Pps: _ps.DecodePps(gb, _pkt.Raw(nal)); break;
                case NalUnit.SeiPrefix or NalUnit.SeiSuffix: _sei.Decode(gb, _ps, nal.Type == NalUnit.SeiPrefix); break;
                default:
                    if (!NalUnit.IsSlice(nal.Type)) break;
                    if (_sei.PictureStruct == HevcSei.StructDoubling) RepeatPict = 1;
                    else if (_sei.PictureStruct == HevcSei.StructTripling) RepeatPict = 2;
                    if (ParseSliceHeader(ref gb, nal)) return;
                    break;
            }
        }
    }

    /// <summary>hevc_parse_slice_header; false when the next slice has to be looked at.</summary>
    private bool ParseSliceHeader(ref H264Bits gb, in HevcNal nal)
    {
        var par = Par!;
        bool first = gb.Get1() != 0;
        // C stores the picture structure as field order: a top field counts as progressive
        if (_sei.PictureStruct is HevcSei.StructTop or HevcSei.StructBottom) par.FieldOrder = (FieldOrder)_sei.PictureStruct;
        if (NalUnit.IsIrap(nal.Type))
        {
            IsKey = true;
            gb.Skip(1);
        }
        uint id = (uint)gb.Ue();
        if (id >= HevcParamSets.MaxPps || _ps.Pps[id] is not { } pps) return true;
        var sps = pps.Sps;
        (par.Profile, par.Level) = (sps.ProfileIdc, sps.LevelIdc);
        if (HevcParamSets.FrameRate(sps) is { } rate) par.FrameRate = rate;
        if (!first)
        {
            bool dependent = pps.DependentSliceSegments && gb.Get1() != 0;
            if (gb.GetLong(HevcParamSets.CeilLog2(sps.CtbCount)) >= sps.CtbCount) return true;
            if (dependent) return false;
        }
        gb.Skip(pps.NumExtraSliceHeaderBits);
        int type = gb.Ue31();
        if ((uint)type > 2) return true;
        PictureType = type == SliceType.B ? PictureType.B : type == SliceType.P ? PictureType.P : PictureType.I;
        if (pps.OutputFlagPresent) gb.Skip(1);
        if (sps.SeparateColourPlane) gb.Skip(2);
        int poc = NalUnit.IsIdr(nal.Type) ? 0 : HevcParamSets.ComputePoc(sps.Log2MaxPocLsb, _pocTid0, gb.Get(sps.Log2MaxPocLsb), nal.Type);
        if (NalUnit.IsPrevTid0(nal.Type, nal.TemporalId)) _pocTid0 = poc;
        return true;
    }
}
