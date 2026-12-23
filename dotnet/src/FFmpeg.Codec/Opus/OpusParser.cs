// Port of libavcodec/opus/parser.c for packets without MPEG-TS framing (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec
{
    internal sealed class OpusParser : Parser
    {
        private int _rate = 48000;

        public override void Configure(CodecParameters par) => _rate = par.SampleRate > 0 ? par.SampleRate : 48000;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            ParseComplete(frame = input);
            return input.Length;
        }

        public override void ParseComplete(ReadOnlySpan<byte> frame)
        {
            int n = OpusPacket.Samples(frame);
            if (n >= 0) Duration = (int)MathUtil.Rescale(n, _rate, 48000);
        }
    }

    internal static partial class Registration
    {
        static partial void ParseOpus() => ParserRegistry.Add(CodecId.Opus, static () => new OpusParser());
    }
}
