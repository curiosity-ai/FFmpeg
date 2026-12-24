// Port of libavcodec/sipr_parser.c, g723_1_parser.c, g729_parser.c, cook_parser.c, sbc_parser.c, tak_parser.c, dolby_e_parser.c, xma_parser.c, dvaudio_parser.c, ftr_parser.c and ahx_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Speech;
using FFmpeg.Util;

namespace FFmpeg.Codec.Speech
{
    internal sealed class SiprParser : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private int _size = 37;

        public override bool IgnoresCompleteFrames => true;
        public override void Configure(CodecParameters par) => _size = par.BlockAlign is 20 or 19 or 29 or 37
            ? par.BlockAlign : par.BitRate > 12200 ? 20 : par.BitRate > 7500 ? 19 : par.BitRate > 5750 ? 29 : 37;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            frame = _combiner.Combine(input, Math.Min(_size, input.Length), out int consumed);
            return consumed;
        }
        public override void Reset() => _combiner.Reset();
    }

    /// <summary>Finds the duration of XMA2 packets, blocks of 2048 bytes.</summary>
    internal sealed class XmaParser : Parser
    {
        private int _skip;

        public override bool IgnoresCompleteFrames => true;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            frame = input;
            if (input.Length % 2048 != 0) return input.Length;
            int duration = 0;
            for (var b = input; !b.IsEmpty; b = b[2048..])
            {
                if (_skip == 0)
                {
                    duration += b[0] * 128;
                    _skip = b[3] + 1;
                }
                _skip--;
            }
            Duration = duration;
            IsKey = duration != 0;
            return input.Length;
        }

        public override void Reset() => _skip = 0;
    }

    /// <summary>AHX frames end where the four bytes that the first one starts with come again.</summary>
    internal sealed class AhxParser : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private uint _header, _state = uint.MaxValue;
        private int _size;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int next = input.IsEmpty ? 0 : int.MaxValue;
            for (int i = 0; i < input.Length; i++)
            {
                _state = _state << 8 | input[i];
                _size++;
                if (_size == 4 && _header == 0) _header = _state;
                if (_size <= 4 || _state != _header) continue;
                next = i - 3;
                _size = 0;
                break;
            }
            frame = _combiner.Combine(input, next, out int consumed);
            if (!frame.IsEmpty) Duration = 1152;
            return consumed;
        }

        public override void Reset()
        {
            _combiner.Reset();
            (_header, _state, _size) = (0, uint.MaxValue, 0);
        }
    }

    internal sealed class G7231Parser : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private int _channels = 1;
        internal static ReadOnlySpan<byte> FrameSizes => [24, 20, 4, 1];

        public override bool IgnoresCompleteFrames => true;
        public override void Configure(CodecParameters par) => _channels = Math.Clamp(par.ChannelLayout.Channels, 1, 2);

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int next = input.IsEmpty ? 0 : FrameSizes[input[0] & 3] * _channels;
            if (next > input.Length)
            {
                frame = default; // ff_combine_frame refuses it: the rest is dropped
                return input.Length;
            }
            frame = _combiner.Combine(input, next, out int consumed);
            if (!frame.IsEmpty) Duration = 240;
            return consumed;
        }
        public override void Reset() => _combiner.Reset();
    }

    internal sealed class G729Parser(bool kelvin) : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private int _block, _remaining, _duration;

        public override bool IgnoresCompleteFrames => true;
        public override void Configure(CodecParameters par)
        {
            if (_block != 0) return;
            int channels = par.ChannelLayout.Channels;
            _block = channels > 2 ? 0 : ((par.BitRate < 8000 ? 8 : 10) + (kelvin ? 1 : 0)) * channels;
            _duration = par.FrameSize;
        }

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            if (_block == 0)
            {
                frame = input;
                return input.Length;
            }
            if (_remaining == 0) _remaining = _block;
            int next = input.IsEmpty ? 0 : int.MaxValue;
            if (_remaining <= input.Length) (next, _remaining) = (_remaining, 0);
            else _remaining -= input.Length;
            frame = _combiner.Combine(input, next, out int consumed);
            if (!frame.IsEmpty) Duration = _duration;
            return consumed;
        }

        public override void Reset()
        {
            _combiner.Reset();
            _remaining = 0;
        }
    }

    /// <summary>Only sets the duration; packets pass unchanged.</summary>
    internal sealed class CookParser : Parser
    {
        private int _duration;
        public override void Configure(CodecParameters par)
        {
            if (_duration == 0 && par.ExtraData.Length >= 8 && par.ChannelLayout.Channels > 0)
                _duration = BinaryPrimitives.ReadUInt16BigEndian(par.ExtraData.AsSpan(4)) / par.ChannelLayout.Channels;
        }
        public override void ParseComplete(ReadOnlySpan<byte> frame) => Duration = _duration;
        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            Duration = _duration;
            frame = input;
            return input.Length;
        }
    }

    internal sealed class SbcParser : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private readonly byte[] _header = new byte[3];
        private int _headerSize, _buffered;

        private int Header(ReadOnlySpan<byte> d)
        {
            if (d.Length < 3) return -1;
            if (d[0] == 0xAD && d[1] == 0 && d[2] == 0)
            {
                Set(1, 16000, 120);
                return 57;
            }
            if (d[0] != 0x9C) return -2;
            int blocks = ((d[1] >> 4 & 3) + 1) << 2, mode = d[1] >> 2 & 3, subbands = ((d[1] & 1) + 1) << 2, channels = mode == 0 ? 1 : 2;
            Set(channels, (d[1] >> 6) switch { 0 => 16000, 1 => 32000, 2 => 44100, _ => 48000 }, subbands * blocks);
            return 4 + subbands * channels / 2 + ((mode == 1 ? 2 : 1) * blocks * d[2] + (mode == 3 ? subbands : 0) + 7) / 8;
        }

        private void Set(int channels, int rate, int samples)
        {
            Par ??= new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Sbc };
            (Par.ChannelLayout, Par.SampleRate, Par.FrameSize) = (ChannelLayout.Unspecified(channels), rate, samples);
            Duration = samples;
        }

        // next = buf_size: the header is not looked at
        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int next;
            if (_headerSize != 0)
            {
                Span<byte> h = _header.AsSpan(_headerSize);
                h.Clear();
                input[..Math.Min(input.Length, h.Length)].CopyTo(h);
                next = Header(_header) - _buffered;
                _headerSize = 0;
            }
            else if ((next = Header(input)) >= input.Length) next = -1;
            if (next < 0)
            {
                _headerSize = Math.Min(3, input.Length);
                input[.._headerSize].CopyTo(_header);
                _buffered = input.Length;
                next = input.IsEmpty ? 0 : int.MaxValue;
            }
            else if (next > input.Length)
            {
                frame = default;
                return input.Length;
            }
            frame = _combiner.Combine(input, next, out int consumed);
            return consumed;
        }

        public override void Reset()
        {
            _combiner.Reset();
            _headerSize = 0;
        }
    }

    /// <summary>libavcodec/ftr_parser.c</summary>
    /// <summary>Finds the duration of DV audio packets.</summary>
    internal sealed class DvAudioParser : Parser
    {
        private bool _pal;

        public override bool IgnoresCompleteFrames => true;
        public override void Configure(CodecParameters par) => _pal = par.BlockAlign == 8640;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            frame = input;
            if (input.Length >= 248)
                Duration = (input[244] & 0x3f) + (input[247] >> 3 & 7) switch { 0 => _pal ? 1896 : 1580, 1 => _pal ? 1742 : 1452, _ => _pal ? 1264 : 1053 };
            return input.Length;
        }
    }

    internal sealed class FtrParser : Parser
    {
        private readonly FrameCombiner _pc = new();
        private CodecParameters? _ctx;
        private ulong _state;
        private int _skip, _index;
        private bool _split;

        public override void Configure(CodecParameters par) => _ctx = par;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int end = input.IsEmpty ? 0 : int.MaxValue;
            Span<byte> h = stackalloc byte[8];
            for (int i = 0; i < input.Length; i++)
            {
                if (_skip > 0 && --_skip > 0) continue;
                if (_split)
                {
                    _split = false;
                    (end, Duration, IsKey) = (i, 1024, true);
                    break;
                }
                _state = _state << 8 | input[i];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(h, _state);
                if (!Aac.AdtsHeader.TryParse(h[1..], out var a)) continue;
                _skip = a.FrameLength - 6;
                _index += a.ChannelConfig == 7 ? 8 : a.ChannelConfig;
                if (_index >= (_ctx?.ChannelLayout.Channels ?? 0)) (_index, _split) = (0, true);
            }
            frame = _pc.Combine(input, end, out int consumed);
            return consumed;
        }
    }

    internal sealed class TakParser : Parser
    {
        private const int MaxHeader = 28;
        private readonly Tak _tak = new();
        private readonly GetBitContext _gb = new();
        private readonly Tak.TAKStreamInfo _first = new(), _next = new();
        private byte[] _buf = new byte[65536];
        private int _length, _index, _returned;
        private bool _started;

        public override void ParseComplete(ReadOnlySpan<byte> frame)
        {
            if (frame.IsEmpty) return;
            // C looks at the stream info of the parser, which complete frames never fill
            Duration = _first.last_frame_samples != 0 ? _first.last_frame_samples : _first.frame_samples;
        }

        private bool Header(int at, Tak.TAKStreamInfo ti)
        {
            var p = new PU8(_buf, at);
            return CLib.init_get_bits8(_gb, p, _length - at) >= 0 && _tak.ff_tak_decode_frame_header(null!, _gb, ti, 127) == 0
                && _tak.ff_tak_check_crc(p, (uint)CLib.get_bits_count(_gb) / 8) == 0;
        }

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            if (_returned > 0)
            {
                _buf.AsSpan(_returned, _length - _returned).CopyTo(_buf);
                _length -= _returned;
                _returned = 0;
            }
            int before = _length, needed = input.IsEmpty ? 8 : MaxHeader;
            if (_length + input.Length + 64 > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _length + input.Length + 64));
            input.CopyTo(_buf.AsSpan(_length));
            _length += input.Length;
            _buf.AsSpan(_length, 64).Clear();
            for (; _index + needed <= _length; _index++)
            {
                if (_buf[_index] != 0xFF || _buf[_index + 1] != 0xA0 || !Header(_index, _started ? _next : _first)) continue;
                if (!_started)
                {
                    _started = true;
                    Duration = _first.last_frame_samples != 0 ? _first.last_frame_samples : _first.frame_samples;
                    IsKey = (_first.flags & 2) != 0;
                    continue;
                }
                _started = false;
                return Take(_index, out frame);
            }
            if (!input.IsEmpty)
            {
                frame = default;
                return input.Length;
            }
            return Take(_length, out frame);

            int Take(int end, out ReadOnlySpan<byte> f)
            {
                _index = 0;
                f = _buf.AsSpan(0, _returned = end);
                if (end < before) _length = before;
                else _length = end;
                return Math.Max(0, end - before);
            }
        }

        public override void Reset()
        {
            _length = _index = _returned = 0;
            _started = false;
        }
    }

    internal sealed class DolbyEParser : Parser
    {
        private readonly DolbyE _dec = new();
        private readonly DolbyE.DBEContext _ctx = new();

        public override void ParseComplete(ReadOnlySpan<byte> frame)
        {
            var copy = PU8.Alloc(frame.Length + 64);
            frame.CopyTo(copy.A);
            if (_dec.ff_dolby_e_parse_header(_ctx, copy, frame.Length) < 0) return;
            Duration = 1792;
            var m = _ctx.metadata;
            Par ??= new CodecParameters { CodecType = MediaType.Audio, CodecId = CodecId.Dolby_e, SampleFormat = SampleFormat.FltP };
            Par.ChannelLayout = m.nb_channels switch
            {
                4 => ChannelLayout.FromMask(0x107), 6 => ChannelLayout.FromMask(0x60F), 8 => ChannelLayout.FromMask(0x63F), _ => ChannelLayout.Unspecified(m.nb_channels),
            };
            Par.SampleRate = m.sample_rate;
        }

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            ParseComplete(input);
            frame = input;
            return input.Length;
        }
    }
}

namespace FFmpeg.Codec
{
    internal static partial class Registration
    {
        static partial void ParseSpeech()
        {
            ParserRegistry.Add(CodecId.Sipr, static () => new SiprParser());
            ParserRegistry.Add(CodecId.G723_1, static () => new G7231Parser());
            ParserRegistry.Add(CodecId.G729, static () => new G729Parser(false));
            ParserRegistry.Add(CodecId.Acelp_kelvin, static () => new G729Parser(true));
        }

        static partial void ParseMiscAudio()
        {
            ParserRegistry.Add(CodecId.Dra, static () => new DraParser());
            ParserRegistry.Add(CodecId.Ac4, static () => new Ac4Parser());
            ParserRegistry.Add(CodecId.Dvaudio, static () => new DvAudioParser());
            ParserRegistry.Add(CodecId.Ftr, static () => new FtrParser());
            ParserRegistry.Add(CodecId.Xma2, static () => new XmaParser());
            ParserRegistry.Add(CodecId.Ahx, static () => new AhxParser());
            ParserRegistry.Add(CodecId.Cook, static () => new CookParser());
            ParserRegistry.Add(CodecId.Sbc, static () => new SbcParser());
            ParserRegistry.Add(CodecId.Tak, static () => new TakParser());
            ParserRegistry.Add(CodecId.Dolby_e, static () => new DolbyEParser());
        }
    }
}
