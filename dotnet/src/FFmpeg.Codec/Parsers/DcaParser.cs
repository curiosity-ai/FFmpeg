// Port of libavcodec/dca_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Parsers;

internal sealed class DcaParser : Parser
{
    private const int ProfileUnknown = -99, ProfileDts = 20, ProfileEs = 30, Profile9624 = 40, ProfileHdHra = 50, ProfileHdMa = 60, ProfileExpress = 70;

    private readonly FrameCombiner _combiner = new();
    private readonly DcaExssHeader _exss = new();
    private ulong _state = ulong.MaxValue;
    private uint _lastMarker;
    private int _found, _size, _frameSize, _startPos, _profile = ProfileUnknown, _contextRate;
    private uint _rateCode = uint.MaxValue;

    public override void Configure(CodecParameters par)
    {
        _contextRate = par.SampleRate;
        _profile = par.Profile;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int end = FindFrameEnd(input);
        frame = _combiner.Combine(input, end, out int consumed);
        if (end == int.MaxValue) return consumed;
        if (end < 0) foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
        if (frame.Length > _startPos) frame = frame[_startPos..];
        _startPos = 0;
        ParseComplete(frame);
        return consumed;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        if (!ParseParameters(frame, out int duration, out int rate) || rate == 0)
        {
            Duration = 0;
            return;
        }
        Par ??= new() { CodecType = MediaType.Audio, CodecId = CodecId.Dts };
        Par.Profile = _profile;
        if (_contextRate == 0) Par.SampleRate = _contextRate = rate;
        else Par.SampleRate = 0; // the context keeps its rate
        Duration = (int)MathUtil.Rescale(duration, _contextRate, rate);
    }

    public override void Reset()
    {
        _combiner.Reset();
        _state = ulong.MaxValue;
        (_lastMarker, _found, _size, _startPos) = (0, 0, 0, 0);
    }

    private static bool IsCore(ulong s) =>
        (s & 0xFFFFFFFFF0FF) == ((ulong)DcaCoreHeader.Core14Le << 16 | 0xF007) || (s & 0xFFFFFFFFFFF0) == ((ulong)DcaCoreHeader.Core14Be << 16 | 0x07F0) ||
        (s & 0xFFFFFFFF00FC) == ((ulong)DcaCoreHeader.CoreLe << 16 | 0x00FC) || (s & 0xFFFFFFFFFC00) == ((ulong)DcaCoreHeader.CoreBe << 16 | 0xFC00);

    private static bool IsExss(ulong s) => (uint)s == DcaCoreHeader.Substream;
    private static ulong Le(ulong s) => (s & 0xFF00FF00) >> 8 | (s & 0x00FF00FF) << 8;
    private static ulong Pack14(ulong s) => (s & 0x3FFF0000) >> 8 | (s & 0x00003FFF) >> 6;
    private static int CoreSize(ulong s) => (int)(s >> 4 & 0x3FFF) + 1;
    private static int ExssSize(ulong s) => (s & 0x2000000000) != 0 ? (int)(s >> 5 & 0xFFFFF) + 1 : (int)(s >> 13 & 0xFFFF) + 1;

    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        ulong state = _state;
        int i = 0;
        if (_found == 0)
            for (; i < buf.Length; i++)
            {
                _size++;
                state = state << 8 | buf[i];
                bool exss = IsExss(state);
                if (!exss && !IsCore(state)) continue;
                if (_lastMarker != 0 && _lastMarker != (uint)(state >> 16) && _lastMarker != DcaCoreHeader.Substream) continue;
                if (_lastMarker == 0) _startPos = _size - (exss ? 4 : 6);
                _lastMarker = exss ? (uint)state : (uint)(state >> 16);
                (_found, _size) = (1, 0);
                i++;
                break;
            }
        if (_found != 0)
            for (; i < buf.Length; i++)
            {
                _size++;
                state = state << 8 | buf[i];
                if (_found == 1)
                {
                    switch (_lastMarker)
                    {
                        case DcaCoreHeader.CoreBe:
                            if (_size == 2) (_frameSize, _found) = (CoreSize(state), 2);
                            break;
                        case DcaCoreHeader.CoreLe:
                            if (_size == 2) (_frameSize, _found) = (CoreSize(Le(state)), 4);
                            break;
                        case DcaCoreHeader.Core14Be:
                            if (_size == 4) (_frameSize, _found) = (CoreSize(Pack14(state)), 4);
                            break;
                        case DcaCoreHeader.Core14Le:
                            if (_size == 4) (_frameSize, _found) = (CoreSize(Pack14(Le(state))), 4);
                            break;
                        default:
                            if (_size == 6) (_frameSize, _found) = (ExssSize(state), 4);
                            break;
                    }
                    continue;
                }
                if (_found == 2 && IsExss(state) && _frameSize <= _size + 2)
                {
                    (_frameSize, _found) = (_size + 2, 3);
                    continue;
                }
                if (_found == 3)
                {
                    if (_size == _frameSize + 4)
                    {
                        _frameSize += ExssSize(state);
                        _found = 4;
                    }
                    continue;
                }
                if (_frameSize > _size) continue;
                bool ext = IsExss(state);
                if ((ext || IsCore(state)) && (_lastMarker == (uint)(state >> 16) || _lastMarker == DcaCoreHeader.Substream))
                {
                    (_found, _size, _state) = (0, 0, ulong.MaxValue);
                    return ext ? i - 3 : i - 5;
                }
            }
        _state = state;
        return buf.IsEmpty ? 0 : int.MaxValue;
    }

    /// <summary>dca_parse_params.</summary>
    private bool ParseParameters(ReadOnlySpan<byte> d, out int duration, out int rate)
    {
        duration = rate = 0;
        if (d.Length < DcaCoreHeader.Size) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(d) == DcaCoreHeader.Substream)
        {
            if (!_exss.Parse(d)) return false;
            if ((_exss.ExtensionMask & DcaExssHeader.Lbr) != 0)
            {
                var r = new BitReader(d.Slice(_exss.LbrOffset, _exss.LbrSize));
                if (r.Read(32) != 0x0A801921) return false;
                switch (r.Read(8))
                {
                    case 2: _rateCode = r.Read(8); break;
                    case 1: break;
                    default: return false;
                }
                if (_rateCode >= 16) return false;
                rate = DcaExssHeader.SamplingFrequencies[(int)_rateCode];
                duration = 1024 << ((ReadOnlySpan<byte>)[0, 1, 2, 3, 4, 1, 2, 3, 4, 4, 0, 1, 2, 3, 4, 4])[(int)_rateCode];
                _profile = ProfileExpress;
                return true;
            }
            if ((_exss.ExtensionMask & DcaExssHeader.Xll) != 0)
            {
                var r = new BitReader(d.Slice(_exss.XllOffset, _exss.XllSize));
                if (r.Read(32) != 0x41A29547 || r.Read(4) != 0) return false;
                r.Skip(8);
                r.Skip((int)r.Read(5) + 1);
                r.Skip(4);
                int log2 = (int)r.Read(4) + (int)r.Read(4);
                if (log2 > 24) return false;
                rate = _exss.MaxSampleRate;
                duration = (rate > 96000 ? 2 : 1) << log2;
                _profile = ProfileHdMa;
                return true;
            }
            return false;
        }
        if (!DcaCoreHeader.TryParse(d, out var h)) return false;
        duration = h.PcmBlocks * 32;
        rate = DcaCoreHeader.SampleRates[h.SampleRateCode];
        if (_profile != ProfileUnknown) return true;
        _profile = !h.ExtAudio ? ProfileDts : h.ExtAudioType switch { 0 or 6 => ProfileEs, 2 => Profile9624, _ => ProfileDts };
        int size = h.FrameSize + 3 & ~3;
        if (d.Length - 4 < size) return true;
        d = d[size..];
        if (BinaryPrimitives.ReadUInt32BigEndian(d) != DcaCoreHeader.Substream || !_exss.Parse(d)) return true;
        if ((_exss.ExtensionMask & DcaExssHeader.Xll) != 0) _profile = ProfileHdMa;
        else if ((_exss.ExtensionMask & (DcaExssHeader.Xbr | DcaExssHeader.Xxch | DcaExssHeader.X96)) != 0) _profile = ProfileHdHra;
        return true;
    }
}
