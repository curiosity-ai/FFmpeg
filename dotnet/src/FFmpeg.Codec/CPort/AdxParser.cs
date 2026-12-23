// Port of libavcodec/adx_parser.c (LGPL-2.1-or-later).
using FFmpeg.Codec.CPort;

namespace FFmpeg.Codec.CPort
{
    internal sealed class AdxParser : Parser
    {
        private const int BlockSize = 18, BlockSamples = 32;
        private readonly FrameCombiner _combiner = new();
        private int _channels, _headerSize, _blockSize, _remaining;
        private ulong _state = ulong.MaxValue;

        public override void Configure(CodecParameters par) => _channels = par.ChannelLayout.Channels;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int next = input.IsEmpty ? 0 : int.MaxValue;
            if (_headerSize == 0)
                for (int i = 0; i < input.Length; i++)
                {
                    _state = _state << 8 | input[i];
                    if ((_state & 0xFFFF0000FFFFFF00) != 0x8000000003120400) continue;
                    int channels = (int)(_state & 0xFF), size = (int)(_state >> 32 & 0xFFFF) + 4;
                    if (channels <= 0 || size < 8) continue;
                    (_headerSize, _blockSize, _remaining) = (size, BlockSize * channels, i - 7 + size + BlockSize * channels);
                    break;
                }
            if (_headerSize != 0 || _channels is > 0 and <= int.MaxValue / BlockSize)
            {
                if (_blockSize == 0) _blockSize = _channels * BlockSize;
                if (_remaining == 0) _remaining = _blockSize;
                if (_remaining <= input.Length) (next, _remaining) = (_remaining, 0);
                else _remaining -= input.Length;
            }
            frame = _combiner.Combine(input, next, out int consumed);
            if (!frame.IsEmpty) Duration = BlockSamples;
            return consumed;
        }

        public override void Reset()
        {
            _combiner.Reset();
            (_headerSize, _blockSize, _remaining, _state) = (0, 0, 0, ulong.MaxValue);
        }
    }
}

namespace FFmpeg.Codec
{
    internal static partial class Registration
    {
        static partial void ParseGameAudio() => ParserRegistry.Add(CodecId.Adpcm_adx, static () => new AdxParser());
    }
}
