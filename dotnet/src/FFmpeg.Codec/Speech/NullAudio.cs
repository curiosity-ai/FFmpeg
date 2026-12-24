// Port of the audio part of libavcodec/null.c (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec.Speech;

/// <summary>Takes packets and gives no frames.</summary>
internal sealed class NullAudioDecoder(CodecParameters par, CodecOptions options) : Decoder(par, options)
{
    protected override void Decode(Packet packet) { }
}

/// <summary>Takes frames and gives no packets.</summary>
internal sealed class NullAudioEncoder : Encoder
{
    public static readonly SampleFormat[] Formats =
    [
        SampleFormat.U8, SampleFormat.U8P, SampleFormat.S16, SampleFormat.S16P, SampleFormat.S32, SampleFormat.S32P,
        SampleFormat.S64, SampleFormat.S64P, SampleFormat.Flt, SampleFormat.FltP, SampleFormat.Dbl, SampleFormat.DblP,
    ];

    public NullAudioEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options) => Par.CodecId = CodecId.Anull;
    protected override void Encode(Frame frame) { }
}
