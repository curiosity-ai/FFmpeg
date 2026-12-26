// Port of libavcodec/ffv1_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;

namespace SharpFF.Codec.LosslessVideo;

/// <summary>Packets are whole frames; only the key frame flag, the first range coded bit, is read.</summary>
internal sealed class Ffv1Parser : Parser
{
    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        ParseComplete(input);
        frame = input;
        return input.Length;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        if (frame.Length >= 2) IsKey = BinaryPrimitives.ReadUInt16BigEndian(frame) >= 0x7F80;
    }
}
