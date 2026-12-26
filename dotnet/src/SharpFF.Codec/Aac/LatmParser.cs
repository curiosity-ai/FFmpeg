// Port of libavcodec/latm_parser.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.Aac;

internal sealed class LatmParser : Parser
{
    private readonly FrameCombiner _pc = new();
    private uint _state = uint.MaxValue;
    private bool _found;
    private int _count;

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int end = FindEnd(input);
        frame = _pc.Combine(input, end, out int consumed);
        return consumed;
    }

    /// <summary>latm_find_frame_end</summary>
    private int FindEnd(ReadOnlySpan<byte> input)
    {
        for (int i = 0; !_found && i < input.Length; i++)
        {
            _state = _state << 8 | input[i];
            if ((_state & 0xffe000) != 0x56e000) continue;
            _count = -i - 1;
            _found = true;
        }
        if (input.IsEmpty) return 0;
        if (_found)
        {
            int end = (int)(_state & 0x1fff) - _count;
            if (end <= input.Length)
            {
                _found = false;
                _state = uint.MaxValue;
                return end;
            }
        }
        _count += input.Length;
        return int.MaxValue;
    }

    public override void Reset()
    {
        _pc.Reset();
        (_state, _found, _count) = (uint.MaxValue, false, 0);
    }
}
