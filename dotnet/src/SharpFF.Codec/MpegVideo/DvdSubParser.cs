// Port of libavcodec/dvdsub_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.MpegVideo;

/// <summary>Joins the PES packets of a DVD subpicture unit.</summary>
internal sealed class DvdSubParser : Parser
{
    private const int MaxSize = 1 << 24;
    private byte[] _packet = [];
    private int _length, _index;

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        frame = default;
        if (input.IsEmpty) return 0;
        if (_index == 0)
        {
            if (input.Length < 2 || input[0] == 0 && input[1] == 0 && input.Length < 6)
            {
                frame = input;
                return input.Length;
            }
            uint size = BinaryPrimitives.ReadUInt16BigEndian(input);
            if (size == 0) size = BinaryPrimitives.ReadUInt32BigEndian(input[2..]); // HD-DVD
            if (size > MaxSize)
            {   // C allocates up to 2 GiB; such a unit never completes in practice
                frame = size > int.MaxValue - 64 ? input : default;
                return input.Length;
            }
            _length = (int)size;
            if (_packet.Length < _length) _packet = new byte[_length];
        }
        if (input.Length > _length - _index)
        {   // erroneous size
            _index = 0;
            return input.Length;
        }
        input.CopyTo(_packet.AsSpan(_index));
        _index += input.Length;
        if (_index >= _length)
        {
            frame = _packet.AsSpan(0, _length);
            _index = 0;
        }
        return input.Length;
    }

    public override void Reset() => _index = 0;
}
