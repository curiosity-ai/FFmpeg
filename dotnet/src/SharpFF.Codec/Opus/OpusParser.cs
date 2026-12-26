// Port of libavcodec/opus/parser.c (LGPL-2.1-or-later).
using SharpFF.Codec.Opus;
using SharpFF.Util;

namespace SharpFF.Codec
{
    /// <summary>Finds the duration of packets and removes the control header of Opus in MPEG-TS.</summary>
    internal sealed class OpusParser : Parser
    {
        private readonly FrameCombiner _pc = new();
        private int _rate = 48000, _streams, _channels;
        private byte[] _extra = [];
        private bool _headParsed, _tsFraming, _startFound;
        private uint _state = uint.MaxValue;
        private OpusFrames _pkt;

        public override void Configure(CodecParameters par)
        {
            _rate = par.SampleRate > 0 ? par.SampleRate : 48000;
            _extra = par.ExtraData;
            _channels = par.ChannelLayout.Channels;
        }

        private bool ParseHead()
        {
            if (_extra.Length == 0 || _headParsed) return true;
            try
            {
                var h = OpusHead.Parse(_extra, _channels);
                _streams = h.Streams;
                Par = new() { CodecType = MediaType.Audio, CodecId = CodecId.Opus, SampleRate = _rate, ChannelLayout = h.Layout };
                return _headParsed = true;
            }
            catch (SharpFFException e)
            {
                Log.Error("Error parsing Ogg extradata: " + e.Message);
                return false;
            }
        }

        private bool SetDuration(ReadOnlySpan<byte> packet)
        {
            if (!OpusFrames.TryParse(packet, _streams > 1, ref _pkt))
            {
                Log.Error("Error parsing Opus packet header.");
                return false;
            }
            Duration = (int)MathUtil.Rescale(_pkt.Count * _pkt.FrameDuration, _rate, 48000);
            return true;
        }

        /// <summary>parse_opus_ts_header: the position of the payload relative to <paramref name="d"/>, or -1.</summary>
        private static int TsHeader(ReadOnlySpan<byte> d, int length, out int payload)
        {
            int at = 1, flags = Get(d);
            long size = 0;
            payload = 0;
            while (at < length + 1 && at < d.Length && d[at] == 0xff) { size += 255; at++; }
            size += Get(d);
            if ((flags & 0x10) != 0) Skip(d, 2);
            if ((flags & 0x08) != 0) Skip(d, 2);
            if ((flags & 0x04) != 0) Skip(d, Get(d));
            if (at - 1 + size > length) return -1;
            payload = (int)size;
            return at;

            int Get(ReadOnlySpan<byte> s) => at < length + 1 && at < s.Length ? s[at++] : 0;
            void Skip(ReadOnlySpan<byte> s, int n) => at = Math.Min(at + n, Math.Min(length + 1, s.Length));
        }

        private const int NotFound = int.MaxValue, Invalid = -1;

        private int FindFrameEnd(ReadOnlySpan<byte> buf, out int header)
        {
            header = 0;
            if (buf.IsEmpty) return 0;
            bool start = _startFound;
            uint state = _state;
            int payload = 0, at = 0;
            if (!_tsFraming && buf.Length > 2 && ((buf[0] << 8 | buf[1]) & 0xffe0) == 0x7fe0) _tsFraming = true;
            if (_tsFraming && !start)
                for (int i = 0; i < buf.Length - 2; i++)
                {
                    state = state << 8 | buf[i];
                    if ((state & 0xffe0) != 0x7fe0) continue;
                    // like C, the header is read from the start of the buffer
                    at = TsHeader(buf, buf.Length - i, out payload);
                    if (at < 0)
                    {
                        Log.Error("Error parsing Ogg TS header.");
                        return Invalid;
                    }
                    header = at;
                    start = true;
                    break;
                }
            if (!_tsFraming) payload = buf.Length;
            if (payload <= buf.Length && (!_tsFraming || start) && !SetDuration(buf.Slice(at, Math.Min(payload, buf.Length - at))))
            {
                _startFound = false;
                return Invalid;
            }
            if (!_tsFraming) return buf.Length;
            if (start && payload + header <= buf.Length)
            {
                _startFound = false;
                _state = uint.MaxValue;
                return payload + header;
            }
            _startFound = start;
            _state = state;
            return NotFound;
        }

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            frame = default;
            if (!ParseHead()) return input.Length;
            int next = FindFrameEnd(input, out int header);
            if (next == Invalid) return input.Length;
            if (!_tsFraming)
            {
                frame = input;
                return next;
            }
            frame = _pc.Combine(input, next, out int consumed);
            if (!frame.IsEmpty) frame = frame[Math.Min(header, frame.Length)..];
            return consumed;
        }

        public override void ParseComplete(ReadOnlySpan<byte> frame)
        {
            if (ParseHead() && !frame.IsEmpty) SetDuration(frame);
        }

        public override void Reset()
        {
            _pc.Reset();
            _startFound = false;
            _state = uint.MaxValue;
        }
    }

    internal static partial class Registration
    {
        static partial void ParseOpus() => ParserRegistry.Add(CodecId.Opus, static () => new OpusParser());
    }
}
