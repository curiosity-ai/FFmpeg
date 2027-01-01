// Port of libavcodec/av1dec.c without hardware acceleration (LGPL-2.1-or-later).
using SharpFF.Codec.Parsers;
using SharpFF.Util;

namespace SharpFF.Codec.Av1;

/// <summary>
/// The AV1 decoder of FFmpeg only parses the stream and leaves the pictures to a hardware accelerator. Without one, as here and in the
/// reference build, it refuses every frame with "Function not implemented". The stream parameters come from the parser.
/// </summary>
internal sealed class Av1Decoder : Decoder
{
    private readonly Av1Parser _parser = new();

    public Av1Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        _parser.Configure(Par);
        _parser.ParseComplete([]); // the extradata
        SetChromaLocation();
    }

    public override (int Width, int Height) CodedSize => _parser.SequenceSize;

    private void SetChromaLocation()
    {
        if (_parser.ChromaLocation is > 0 and var l) Par.ChromaLocation = l;
    }

    protected override void Decode(Packet packet)
    {
        if (!_parser.ParseComplete(packet.Data, out bool frame)) throw SharpFFException.InvalidData("Failed to read packet.");
        SetChromaLocation();
        if (frame) throw new SharpFFException(ErrorCode.NotImplemented, "Your platform doesn't support hardware accelerated AV1 decoding: Function not implemented");
    }
}
