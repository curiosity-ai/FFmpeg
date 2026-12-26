// Port of libavcodec/ac3_parser.c and the AC-3 parts of aac_ac3_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Ac3;

/// <summary>Splits AC-3 and E-AC-3; dependent substreams stay in the packet of the independent frame they follow.</summary>
internal sealed class Ac3Parser(CodecId id) : Parser
{
    private readonly FrameCombiner _pc = new();
    private long _remaining;
    private ulong _state;
    private bool _needHeader, _newFrame;
    private int _frames;
    private CodecId _id = id;

    public override void Configure(CodecParameters par)
    {
        if (par.CodecId is CodecId.Ac3 or CodecId.Eac3) _id = par.CodecId;
    }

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
                break;
            }
            int length = 0, i;
            ulong state = _state;
            for (i = (int)_remaining; i < input.Length; i++)
            {
                state = state << 8 | input[i];
                if ((ushort)(state >> 40) is 0x0B77 or 0x770B && (length = Sync(state)) != 0) break;
            }
            _state = state;
            if (length <= 0) break;
            got = true;
            _state = 0;
            i -= Ac3Header.Size - 1;
            _remaining = length;
            if (!_newFrame || _pc.Pending.Length + i <= 0)
            {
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
        if (tmp[1] == 0x77 && tmp[2] == 0x0B)
        {
            (tmp[1], tmp[2]) = (tmp[2], tmp[1]);
            (tmp[3], tmp[4]) = (tmp[4], tmp[3]);
            (tmp[5], tmp[6]) = (tmp[6], tmp[5]);
        }
        if (!Ac3Header.TryParse(tmp[(8 - Ac3Header.Size)..], out var h)) return 0;
        _newFrame = h.FrameType != Eac3FrameType.Dependent;
        _needHeader = _newFrame || h.FrameType != Eac3FrameType.Ac3Convert;
        return h.FrameSize;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        IsKey = null;
        Update(frame);
    }

    private void Update(ReadOnlySpan<byte> frame)
    {
        int offset = Ac3Header.FindSyncWord(frame, frame.Length);
        if (offset < 0) return;
        frame = frame[offset..];
        Ac3Header h = default;
        while (!frame.IsEmpty)
        {
            if (!Ac3Header.TryParse(frame, out h) || h.FrameSize > frame.Length) return;
            if (frame.Length == h.FrameSize)
            {
                // check for false positives, the sync word is not enough (section 6.1.2 of A/52)
                if (Crc.Crc16Ansi.Update(0, frame[2..]) != 0) return;
                break;
            }
            frame = frame[h.FrameSize..];
        }
        var par = Par ??= new() { CodecType = MediaType.Audio };
        par.SampleRate = h.SampleRate;
        if (h.BitstreamId > 10) _id = par.CodecId = CodecId.Eac3;
        Duration = h.NumBlocks * 256;
        par.AudioServiceType = h.BitstreamMode == 7 && h.Channels > 1 ? 8 : h.BitstreamMode;
        _frames++;
        if (_id == CodecId.Eac3) return;
        par.ChannelLayout = ChannelLayout.FromMask(h.ChannelLayout);
        par.BitRate += (h.BitRate - par.BitRate) / _frames;
    }

    public override void Reset()
    {
        _pc.Reset();
        (_remaining, _state, _needHeader, _newFrame, _frames) = (0, 0, false, false, 0);
    }
}
