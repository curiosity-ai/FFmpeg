// Port of libavcodec/dnxhd_parser.c, and the registration of DNxHD (LGPL-2.1-or-later).
namespace SharpFF.Codec.Dnxhd;

/// <summary>Splits raw DNxHD / DNxHR streams; the frame size follows from the compression id and the picture size.</summary>
internal sealed class DnxhdParser : Parser
{
    private readonly FrameCombiner _combiner = new();
    private ulong _state = ulong.MaxValue;
    private bool _found;
    private int _curByte, _remaining, _width, _height;

    public static void Register() => ParserRegistry.Add(CodecId.Dnxhd, static () => new DnxhdParser());

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int end = FindFrameEnd(input);
        frame = _combiner.Combine(input, input.IsEmpty ? 0 : end, out int consumed);
        return consumed;
    }

    private int FindFrameEnd(ReadOnlySpan<byte> buf)
    {
        int i = 0;
        ulong state = _state;
        if (!_found)
            while (i < buf.Length)
            {
                state = state << 8 | buf[i++];
                if (!DnxhdTables.IsPrefix(state >> 8 & 0xffffffffff)) continue;
                _found = true;
                _curByte = _remaining = 0;
                break;
            }
        if (_found && _remaining == 0)
        {
            for (; i < buf.Length; i++)
            {
                _curByte++;
                state = state << 8 | buf[i];
                if (_curByte == 24) _height = (int)(state >> 32) & 0xffff;
                else if (_curByte == 26) _width = (int)(state >> 32) & 0xffff;
                else if (_curByte == 42)
                {
                    int remaining = DnxhdTables.FrameSize((uint)(state >> 32), _width, _height);
                    if (remaining <= 0) continue;
                    remaining += i - 47;
                    if (buf.Length >= remaining) return Finish(remaining);
                    _remaining = remaining - buf.Length;
                    state = ulong.MaxValue;
                    _curByte += buf.Length - i;
                    break;
                }
            }
        }
        else if (_found)
        {
            if (_remaining <= buf.Length) return Finish(_remaining);
            _remaining -= buf.Length;
        }
        _state = state;
        return int.MaxValue;
    }

    private int Finish(int end)
    {
        _found = false;
        _state = ulong.MaxValue;
        _curByte = _remaining = 0;
        return end;
    }

    public override void Reset()
    {
        _combiner.Reset();
        Finish(0);
    }
}
