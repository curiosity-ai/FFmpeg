// Port of libavcodec/gsm_parser.c, amr_parser.c, cavs_parser.c, dvd_nav_parser.c and prores_parser.c, and the registration of this folder (LGPL-2.1-or-later).
using SharpFF.Codec.CPort;
using System.Buffers.Binary;
using SharpFF.Codec.MpegVideo;
using SharpFF.Codec.Parsers;
using SharpFF.Util;

namespace SharpFF.Codec.Parsers
{
    internal sealed class GsmParser(bool microsoft) : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private int _blockSize, _remaining;

        public override void Configure(CodecParameters par)
        {
            if (_blockSize == 0) _blockSize = !microsoft ? 33 : par.BlockAlign > 0 ? par.BlockAlign : 65;
        }

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            if (_remaining == 0) _remaining = _blockSize;
            int end = input.IsEmpty ? 0 : int.MaxValue;
            if (_remaining <= input.Length) (end, _remaining) = (_remaining, 0);
            else _remaining -= input.Length;
            frame = _combiner.Combine(input, end, out int consumed);
            if (!frame.IsEmpty) Duration = microsoft ? 320 : 160;
            return consumed;
        }

        public override void Reset()
        {
            _combiner.Reset();
            _remaining = 0;
        }
    }

    internal sealed class AmrParser(bool wide) : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private long _total, _blocks;
        private int _channels, _channel, _remaining = -1;

        private static ReadOnlySpan<byte> NarrowSizes => [13, 14, 16, 18, 20, 21, 27, 32, 6, 1, 1, 1, 1, 1, 1, 1];
        private static ReadOnlySpan<byte> WideSizes => [18, 24, 33, 37, 41, 47, 51, 59, 61, 6, 1, 1, 1, 1, 1, 1];

        public override void Configure(CodecParameters par) => _channels = Math.Max(par.ChannelLayout.Channels, 1);

        private void Describe()
        {
            Duration = wide ? 320 : 160;
            Par ??= new() { CodecType = MediaType.Audio, CodecId = wide ? CodecId.Amr_wb : CodecId.Amr_nb };
            if (_channels == 1) Par.ChannelLayout = ChannelLayout.Mono;
        }

        public override void ParseComplete(ReadOnlySpan<byte> frame) => Describe();

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int end = 0;
            if (!input.IsEmpty)
            {
                int offset = 0, ch = _channel;
                end = int.MaxValue;
                for (; ch < _channels; ch++)
                {
                    offset += _remaining >= 0 ? _remaining : (wide ? WideSizes : NarrowSizes)[input[offset] >> 3 & 15];
                    if (offset > input.Length || offset == input.Length && ch + 1 < _channels)
                    {
                        _remaining = offset - input.Length;
                        break;
                    }
                    _remaining = -1;
                }
                _channel = ch % _channels;
                if (_remaining < 0) end = offset;
            }
            frame = _combiner.Combine(input, end, out int consumed);
            if (frame.IsEmpty) return consumed;
            Describe();
            if (input.IsEmpty) return consumed; // the cut off frame at the end does not count
            _total += frame.Length;
            Par!.BitRate = _total / ++_blocks * 8 * 50;
            return consumed;
        }

        public override void Reset()
        {
            _combiner.Reset();
            (_channel, _remaining) = (0, -1);
        }
    }

    internal sealed class CavsParser : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private uint _state = uint.MaxValue;
        private bool _found;

        public CavsParser() => PictureType = PictureType.None;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int end = FindFrameEnd(input);
            frame = _combiner.Combine(input, end, out int consumed);
            if (end < 0) foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
            if (end != int.MaxValue) ParseComplete(frame);
            return consumed;
        }

        private int FindFrameEnd(ReadOnlySpan<byte> buf)
        {
            if (buf.IsEmpty) return 0;
            uint state = _state;
            for (int i = 0; i < buf.Length; i++)
            {
                state = state << 8 | buf[i];
                if (state is not (0x1B3 or 0x1B6) && (!_found || state != 0x1B0)) continue;
                if (!_found)
                {
                    _found = true;
                    continue;
                }
                _found = false;
                _state = uint.MaxValue;
                return i - 3;
            }
            _state = state;
            return int.MaxValue;
        }

        public override void ParseComplete(ReadOnlySpan<byte> d)
        {
            IsKey = false;
            PictureType = PictureType.None;
            while (true)
            {
                int at = d.IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
                if (at < 0 || at + 4 >= d.Length) return;
                byte code = d[at + 3];
                d = d[(at + 4)..];
                if (code == 0xB3) (IsKey, PictureType) = (true, PictureType.I);
                else if (code == 0xB0) ParseSequence(d);
            }
        }

        private void ParseSequence(ReadOnlySpan<byte> d)
        {
            var r = new BitReader(d);
            Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Cavs };
            Par.Profile = (int)r.Read(8);
            r.Skip(9);
            int width = (int)r.Read(14), height = (int)r.Read(14);
            if (width == 0 || height == 0) return;
            r.Skip(9);
            int rate = (int)r.Read(4);
            (Par.Width, Par.Height) = (width, height);
            Par.FrameRate = Mpeg12Data.FrameRates[rate is 0 or > 13 ? 1 : rate];
        }

        public override void Reset()
        {
            _combiner.Reset();
            (_state, _found) = (uint.MaxValue, false);
        }
    }

    /// <summary>Joins the PCI and DSI packets of a navigation pack.</summary>
    internal sealed class DvdNavParser : Parser
    {
        private const int PciSize = 980, DsiSize = 1018;
        private readonly byte[] _buffer = new byte[PciSize + DsiSize];
        private uint _lba = uint.MaxValue;
        private bool _hasPci;

        public DvdNavParser() => PictureType = PictureType.None;
        public override bool IgnoresCompleteFrames => true;

        public override int Parse(ReadOnlySpan<byte> d, out ReadOnlySpan<byte> frame)
        {
            frame = default;
            if (d.Length == PciSize && d[0] == 0)
            {
                uint start = BinaryPrimitives.ReadUInt32BigEndian(d[0x0D..]), end = BinaryPrimitives.ReadUInt32BigEndian(d[0x11..]);
                if (end > start)
                {
                    _lba = BinaryPrimitives.ReadUInt32BigEndian(d[1..]);
                    OverridePts = start;
                    Duration = (int)(end - start);
                    d.CopyTo(_buffer);
                    _hasPci = true;
                    return d.Length;
                }
            }
            else if (d.Length == DsiSize && d[0] == 1 && _hasPci && BinaryPrimitives.ReadUInt32BigEndian(d[5..]) == _lba)
            {
                d.CopyTo(_buffer.AsSpan(PciSize));
                frame = _buffer;
            }
            (_lba, _hasPci) = (uint.MaxValue, false);
            return d.Length;
        }

        public override void Reset() => (_lba, _hasPci) = (uint.MaxValue, false);
    }

    /// <summary>Only looks at complete frames.</summary>
    internal sealed class ProResParser : Parser
    {
        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            frame = input;
            ParseComplete(input);
            return input.Length;
        }

        public override void ParseComplete(ReadOnlySpan<byte> d)
        {
            if (d.Length < 28 || BinaryPrimitives.ReadUInt32BigEndian(d) != d.Length || !d.Slice(4, 4).SequenceEqual("icpf"u8) || BinaryPrimitives.ReadUInt16BigEndian(d[8..]) < 20) return;
            IsKey = true;
            Par ??= new() { CodecType = MediaType.Video, CodecId = CodecId.Prores };
            (Par.Width, Par.Height) = (BinaryPrimitives.ReadUInt16BigEndian(d[16..]), BinaryPrimitives.ReadUInt16BigEndian(d[18..]));
            int flags = d[20];
            Par.FieldOrder = (flags >> 2 & 3) switch { 0 => FieldOrder.Progressive, 1 => FieldOrder.TT, 2 => FieldOrder.BB, _ => Par.FieldOrder };
            // C also derives a pixel format here, but only AV_CODEC_PROP_ENHANCEMENT codecs use that of the parser
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void ParseMisc()
        {
            ParserRegistry.Add(CodecId.Av1, () => new Av1Parser());
            ParserRegistry.Add(CodecId.Lcevc, () => new LcevcParser());
            ParserRegistry.Add(CodecId.Adpcm_adx, () => new AdxParser());
            ParserRegistry.Add(CodecId.Gsm, () => new GsmParser(false));
            ParserRegistry.Add(CodecId.Gsm_ms, () => new GsmParser(true));
            ParserRegistry.Add(CodecId.Amr_nb, () => new AmrParser(false));
            ParserRegistry.Add(CodecId.Amr_wb, () => new AmrParser(true));
            ParserRegistry.Add(CodecId.Cavs, () => new CavsParser());
            ParserRegistry.Add(CodecId.Dvd_nav_packet, () => new DvdNavParser());
            ParserRegistry.Add(CodecId.Prores, () => new ProResParser());
        }
    }
}
