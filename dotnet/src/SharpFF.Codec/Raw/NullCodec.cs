// Port of libavcodec/null.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Raw;

/// <summary>vnull and anull: take everything and return nothing.</summary>
public sealed class NullDecoder(CodecParameters par, CodecOptions o) : Decoder(par, o)
{
    protected override void Decode(Packet pkt) { }
}

public sealed class NullEncoder : Encoder
{
    public NullEncoder(CodecId id, CodecParameters par, Rational tb, CodecOptions o) : base(par, tb, o) => Par.CodecId = id;

    protected override void Encode(Frame f) { }
}
