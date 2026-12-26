// Port of libavcodec/mpegaudio_parser.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.MpegAudio;

internal sealed class MpegAudioParser(CodecId initialId) : Parser
{
    private const uint SameHeaderMask = 0xffe00000 | 3 << 17 | 3 << 10 | 3 << 19;
    private readonly FrameCombiner _pc = new();
    private readonly CodecId _initial = initialId;
    private CodecId _codecId = initialId;
    private uint _state, _header;
    private int _frameSize, _headerCount;
    private bool _noBitrate;
    private long _contextBitRate;

    public override void Configure(CodecParameters par)
    {
        if (!_noBitrate) _contextBitRate = par.BitRate;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int next = int.MaxValue;
        bool flush = input.IsEmpty;
        for (int i = 0; i < input.Length;)
        {
            if (_frameSize != 0)
            {
                int inc = Math.Min(input.Length - i, _frameSize);
                i += inc;
                _frameSize -= inc;
                _state = 0;
                if (_frameSize != 0) continue;
                next = i;
                break;
            }
            while (i < input.Length)
            {
                _state = _state << 8 | input[i++];
                if (Header(i > 4)) break;
            }
        }
        frame = _pc.Combine(input, next, out int consumed);
        if (flush && frame.IsEmpty)
        {   // ff_combine_frame returns whatever is buffered at the end of the stream
            frame = _pc.Combine(default, 0, out _);
        }
        if (flush && (frame.Length >= 128 && frame.StartsWith("TAG"u8) || frame.Length >= 32 && frame.StartsWith("APETAGEX"u8))) frame = default;
        return consumed;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        for (int i = 0; i < frame.Length;)
        {
            _state = _state << 8 | frame[i++];
            Header(i > 4);
            _frameSize = 0;
        }
    }

    /// <summary>Checks the shift register for a frame header; true when one was found.</summary>
    private bool Header(bool countErrors)
    {
        if (MpaHeader.Decode(_state, out var h) != 0 || h.FrameSize < 4)
        {
            if (countErrors) _headerCount = -2;
            return false;
        }
        var id = _codecId == CodecId.Mp3adu ? CodecId.Mp3adu : h.CodecId;
        int threshold = _codecId != CodecId.None && _codecId != id ? 1 : 0;
        if ((_state & SameHeaderMask) != (_header & SameHeaderMask) && _header != 0) _headerCount = -3;
        _header = _state;
        _headerCount++;
        _frameSize = h.FrameSize - 4;
        if (_headerCount <= threshold) return true;
        var par = Par ??= new() { CodecType = MediaType.Audio };
        par.SampleRate = h.SampleRate;
        if (par.ChannelLayout.Channels != h.Channels) par.ChannelLayout = ChannelLayout.Default(h.Channels);
        Duration = h.Samples;
        par.CodecId = _codecId = id;
        if (_noBitrate || _contextBitRate == 0)
        {
            _noBitrate = true;
            par.BitRate += (h.BitRate - par.BitRate) / (_headerCount - threshold);
        }
        return true;
    }

    public override void Reset()
    {
        _pc.Reset();
        _codecId = _initial;
        (_state, _header, _frameSize, _headerCount) = (0, 0, 0, 0);
    }
}
