// Port of libavcodec/dca_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;
using static SharpFF.Codec.Dca.DcaConst;

namespace SharpFF.Codec.Dca;

internal sealed class DcaParser : Parser
{
    private readonly FrameCombiner _combine = new();
    private readonly DcaExss _exss = new();
    private ulong _state;
    private uint _last;
    private int _found, _size, _frameSize, _start, _srCode = -1, _profile = -99, _avctxRate;

    private static bool IsCore(ulong s) =>
        (s & 0xFFFFFFFFF0FF) == ((ulong)SyncCore14BLe << 16 | 0xF007) || (s & 0xFFFFFFFFFFF0) == ((ulong)SyncCore14BBe << 16 | 0x07F0) ||
        (s & 0xFFFFFFFF00FC) == ((ulong)SyncCoreLe << 16 | 0x00FC) || (s & 0xFFFFFFFFFC00) == ((ulong)SyncCoreBe << 16 | 0xFC00);
    private static bool IsExss(ulong s) => (uint)s == SyncSubstream;
    private static uint CoreMarker(ulong s) => (uint)(s >> 16);
    private static ulong Le(ulong s) => (s & 0xFF00FF00) >> 8 | (s & 0x00FF00FF) << 8;
    private static ulong S14(ulong s) => (s & 0x3FFF0000) >> 8 | (s & 0x00003FFF) >> 6;
    private static int CoreSize(ulong s) => (int)(s >> 4 & 0x3FFF) + 1;
    private static int ExssSize(ulong s) => (s & 0x2000000000) != 0 ? (int)(s >> 5 & 0xFFFFF) + 1 : (int)(s >> 13 & 0xFFFF) + 1;

    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        int i = 0, size = _size;
        ulong state = _state;
        if (_found == 0)
            for (; i < buf.Length; i++)
            {
                size++;
                state = state << 8 | buf[i];
                bool exss = IsExss(state);
                if ((exss || IsCore(state)) && (_last == 0 || _last == CoreMarker(state) || _last == SyncSubstream))
                {
                    if (_last == 0) _start = exss ? size - 4 : size - 6;
                    _last = exss ? (uint)state : CoreMarker(state);
                    _found = 1;
                    size = 0;
                    i++;
                    break;
                }
            }
        if (_found != 0)
            for (; i < buf.Length; i++)
            {
                size++;
                state = state << 8 | buf[i];
                if (_found == 1)
                {
                    int need = _last switch { SyncCoreBe or SyncCoreLe => 2, SyncSubstream => 6, _ => 4 };
                    if (size != need) continue;
                    _found = _last == SyncCoreBe ? 2 : 4;
                    _frameSize = _last switch
                    {
                        SyncCoreBe => CoreSize(state),
                        SyncCoreLe => CoreSize(Le(state)),
                        SyncCore14BBe => CoreSize(S14(state)),
                        SyncCore14BLe => CoreSize(S14(Le(state))),
                        _ => ExssSize(state),
                    };
                    continue;
                }
                if (_found == 2 && IsExss(state) && _frameSize <= size + 2)
                {
                    _frameSize = size + 2;
                    _found = 3;
                    continue;
                }
                if (_found == 3)
                {
                    if (size == _frameSize + 4)
                    {
                        _frameSize += ExssSize(state);
                        _found = 4;
                    }
                    continue;
                }
                if (_frameSize > size) continue;
                bool exss = IsExss(state);
                if ((exss || IsCore(state)) && (_last == CoreMarker(state) || _last == SyncSubstream))
                {
                    (_found, _state, _size) = (0, ulong.MaxValue, 0);
                    return exss ? i - 3 : i - 5;
                }
            }
        (_state, _size) = (state, size);
        return int.MaxValue;
    }

    /// <summary>The frame has a core and the profile is known already, perhaps better from the decoder.</summary>
    private bool _keepProfile;

    /// <summary>dca_parse_params.</summary>
    private bool ParseParams(ReadOnlySpan<byte> buf, out int duration, out int rate)
    {
        (duration, rate) = (0, 0);
        _keepProfile = false;
        if (buf.Length < DcaCoreHeader.Size) return false;
        ref var a = ref _exss.A;
        if (BinaryPrimitives.ReadUInt32BigEndian(buf) == SyncSubstream)
        {
            if (!TryExss(buf)) return false;
            if ((a.ExtensionMask & ExssLbr) != 0)
            {
                var gb = new BitReader(buf[a.LbrOffset..], a.LbrSize);
                if (gb.Read(32) != SyncLbr) return false;
                int type = (int)gb.Read(8);
                if (type == 2) _srCode = (int)gb.Read(8);
                else if (type != 1) return false;
                if ((uint)_srCode >= (uint)DcaTables.DcaSamplingFreqs.Length) return false;
                (rate, duration, _profile) = ((int)DcaTables.DcaSamplingFreqs[_srCode], 1024 << DcaTables.DcaFreqRanges[_srCode], ProfileExpress);
                return true;
            }
            if ((a.ExtensionMask & ExssXll) != 0)
            {
                var gb = new BitReader(buf[a.XllOffset..], a.XllSize);
                if (gb.Read(32) != SyncXll || gb.Read(4) != 0) return false;
                gb.Skip(8);
                gb.Skip((int)gb.Read(5) + 1);
                gb.Skip(4);
                int log2 = (int)gb.Read(4);
                log2 += (int)gb.Read(4);
                if (log2 > 24) return false;
                rate = a.MaxSampleRate;
                duration = (rate > 96000 ? 2 : 1) << log2;
                _profile = ProfileMa;
                return true;
            }
            return false;
        }
        if (!DcaCoreHeader.TryParse(buf, out var h)) return false;
        duration = h.PcmBlocks * 32;
        rate = h.SampleRate;
        if (_profile != -99)
        {
            _keepProfile = true;
            return true;
        }
        _profile = !h.ExtAudioPresent ? ProfileDts : h.ExtAudioType switch { 0 or 6 => ProfileEs, 2 => Profile9624, _ => ProfileDts };
        int size = MathUtil.Align(h.FrameSize, 4);
        if (buf.Length - 4 < size) return true;
        buf = buf[size..];
        if (BinaryPrimitives.ReadUInt32BigEndian(buf) != SyncSubstream || !TryExss(buf)) return true;
        if ((a.ExtensionMask & ExssXll) != 0) _profile = ProfileMa;
        else if ((a.ExtensionMask & (ExssXbr | ExssXxch | ExssX96)) != 0) _profile = ProfileHra;
        return true;
    }

    private bool TryExss(ReadOnlySpan<byte> buf)
    {
        try
        {
            _exss.Parse(buf, buf.Length);
            return true;
        }
        catch (SharpFFException) { return false; }
    }

    public override void Configure(CodecParameters par) => (_avctxRate, _profile) = (par.SampleRate, par.Profile);

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        Par?.Profile = -99; // nothing to write, unless this frame has a new one
        if (!ParseParams(frame, out int duration, out int rate) || rate == 0)
        {
            Duration = 0;
            return;
        }
        if (_avctxRate == 0) _avctxRate = rate;
        Duration = (int)MathUtil.Rescale(duration, _avctxRate, rate);
        var p = Par ??= new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Dts };
        (p.SampleRate, p.Profile) = (_avctxRate, _keepProfile ? -99 : _profile);
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        Par?.Profile = -99;
        int next = FindFrameEnd(input);
        frame = _combine.Combine(input, input.IsEmpty ? 0 : next, out int consumed);
        if (next == int.MaxValue && !input.IsEmpty) return consumed;
        if (next < 0) foreach (byte b in _combine.Pending) _state = _state << 8 | b; // ff_combine_frame keeps the overread bytes
        if (frame.Length > _start) frame = frame[_start..];
        _start = 0;
        if (!frame.IsEmpty) ParseComplete(frame);
        return consumed;
    }

    public override void Reset()
    {
        _combine.Reset();
        (_state, _found, _size, _start, _last) = (0, 0, 0, 0, 0);
    }
}
