// Port of libavcodec/aac_parser.c and the AAC parts of aac_ac3_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal sealed class AacParser : Parser
{
    private const int HeaderSize = AdtsHeader.Size;
    private const long RatesLcm = 28224000; // divisible by every ADTS sampling rate
    private readonly FrameCombiner _pc = new();
    private long _remaining, _durationRem;
    private ulong _state;
    private bool _needHeader, _spliced;
    private int _frames;
    private CodecParameters? _ctx; // read live: the frame size is only known once a frame was decoded

    public override void Configure(CodecParameters par) => _ctx = par;

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        IsKey = null;
        bool got = false;
        int end = int.MaxValue;
        while (_remaining <= input.Length)
        {
            if (_remaining != 0 && !_needHeader)
            {
                end = (int)_remaining;
                _remaining = 0;
                got = true;
                break;
            }
            int length = 0, i;
            for (i = (int)_remaining; i < input.Length; i++)
            {
                _state = _state << 8 | input[i];
                if ((length = Sync(_state)) != 0) break;
            }
            if (length <= 0) break;
            got = true;
            _state = 0;
            i -= HeaderSize - 1;
            _remaining = length;
            if (_pc.Pending.Length + i <= 0)
            {   // nothing precedes this frame
                _remaining += i;
                continue;
            }
            if (i < 0) _remaining += i;
            end = i;
            break;
        }
        bool flush = input.IsEmpty;
        frame = _pc.Combine(input, end, out int consumed);
        if (flush && frame.IsEmpty) frame = _pc.Combine(default, 0, out _);
        if (end == int.MaxValue && !flush)
        {
            _remaining -= Math.Min(_remaining, input.Length);
            return consumed;
        }
        if (got || flush && !frame.IsEmpty) Update(frame);
        return consumed;
    }

    private int Sync(ulong state)
    {
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(tmp, state);
        if (!AdtsHeader.TryParse(tmp[(8 - HeaderSize)..], out var h)) return 0;
        _needHeader = false;
        return h.FrameLength;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        IsKey = null;
        Update(frame);
    }

    private void Update(ReadOnlySpan<byte> frame)
    {
        // Because of backward compatible HE-AAC the sample rate, channel count and sample count of an ADTS header are not reliable.
        if (!AdtsHeader.TryParse(frame, out var h)) return;
        var par = Par ??= new() { CodecType = MediaType.Audio, CodecId = CodecId.Aac };
        if (par.Profile == -99) par.Profile = (int)h.ObjectType - 1;
        IsKey = true;
        SetSplicedDuration(h);
        par.BitRate += (h.BitRate - par.BitRate) / ++_frames;
    }

    /// <summary>set_spliced_adts_duration: duration of a frame that does not match the probed stream.</summary>
    private void SetSplicedDuration(in AdtsHeader h)
    {
        if (_ctx is not { FrameSize: > 0, SampleRate: > 0 } ctx) return;
        long num = (long)h.Samples * ctx.SampleRate;
        bool mismatch = num / h.FrameCount != (long)ctx.FrameSize * h.SampleRate;
        if (mismatch)
        {
            if (!_spliced) Log.Warn($"ADTS frame duration changed mid-stream to {h.Samples} samples at {h.SampleRate} Hz");
            num = num * (RatesLcm / h.SampleRate) + _durationRem;
            Duration = (int)(num / RatesLcm);
            _durationRem = num % RatesLcm;
        }
        else Duration = 0;
        _spliced = mismatch;
    }

    public override void Reset()
    {
        _pc.Reset();
        (_remaining, _state, _needHeader, _frames) = (0, 0, false, 0);
    }
}
