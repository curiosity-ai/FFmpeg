// Port of libavcodec/mpeg4video_parser.c and h263_parser.c, and the registration of the H.263 family (LGPL-2.1-or-later).
using SharpFF.Codec.Mpeg4;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4
{
    /// <summary>Splits MPEG-4 part 2 elementary streams into video object planes.</summary>
    internal sealed class Mpeg4VideoParser : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private readonly Mpeg4Header _header;
        private uint _state = uint.MaxValue;
        private bool _found, _first = true;
        private byte[] _extraData = [];

        public Mpeg4VideoParser()
        {
            PictureType = PictureType.None;
            Par = new() { CodecType = MediaType.Video, CodecId = CodecId.Mpeg4 };
            _header = new Mpeg4Header(Par, 0);
        }

        public override void Configure(CodecParameters par)
        {
            _extraData = par.ExtraData;
            (Par!.Width, Par.Height) = (par.Width, par.Height);
        }

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int end = FindFrameEnd(input);
            frame = _combiner.Combine(input, end, out int consumed);
            if (end < 0) foreach (byte b in _combiner.Pending) _state = _state << 8 | b; // the overread bytes start the next frame
            if (!frame.IsEmpty) ParseComplete(frame);
            return consumed;
        }

        private int FindFrameEnd(ReadOnlySpan<byte> buf)
        {
            uint state = _state;
            int i = 0;
            if (!_found)
                for (; i < buf.Length; i++)
                {
                    state = state << 8 | buf[i];
                    if (state != 0x1B6) continue;
                    i++;
                    _found = true;
                    break;
                }
            if (_found)
            {
                if (buf.IsEmpty) return 0;
                for (; i < buf.Length; i++)
                {
                    state = state << 8 | buf[i];
                    if ((state & 0xFFFFFF00) != 0x100 || state is 0x1B7 or 0x1B8) continue;
                    _found = false;
                    _state = uint.MaxValue;
                    return i - 3;
                }
            }
            _state = state;
            return buf.IsEmpty ? 0 : int.MaxValue;
        }

        private int Header(ReadOnlySpan<byte> data, bool header)
        {
            var gb = new BitReader(data);
            return _header.Parse(ref gb, header, true);
        }

        public override void ParseComplete(ReadOnlySpan<byte> frame)
        {
            if (_first && _extraData.Length != 0) Header(_extraData, true);
            int ret = Header(frame, false);
            var par = Par!;
            CodecPts = ret >= 0 && par.FrameRate.Num > 0 ? MathUtil.RescaleQ(_header.Time, new(1, par.FrameRate.Num), new(1, 1200000)) : FFConst.NoPts;
            par.VideoDelay = _header.LowDelay ? 0 : 1;
            if (_header.Width != 0 && (par.Width == 0 || par.Height == 0)) (par.Width, par.Height) = (_header.Width, _header.Height);
            PictureType = _header.PictType;
            _first = false;
        }

        public override void Reset()
        {
            _combiner.Reset();
            _state = uint.MaxValue;
            _found = false;
        }
    }

    /// <summary>Splits H.263 elementary streams at picture start codes.</summary>
    internal sealed class H263Parser : Parser
    {
        private readonly FrameCombiner _combiner = new();
        private uint _state = uint.MaxValue;
        private bool _found;

        public H263Parser() => PictureType = PictureType.I;

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            int end = input.IsEmpty ? 0 : FindFrameEnd(input);
            frame = _combiner.Combine(input, end, out int consumed);
            if (end < 0) foreach (byte b in _combiner.Pending) _state = _state << 8 | b;
            return consumed;
        }

        private int FindFrameEnd(ReadOnlySpan<byte> buf)
        {
            uint state = _state;
            for (int i = 0; i < buf.Length; i++)
            {
                state = state << 8 | buf[i];
                if (state >> 10 != 0x20) continue;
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

        public override void Reset()
        {
            _combiner.Reset();
            _state = uint.MaxValue;
            _found = false;
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterMpeg4()
        {
            CodecRegistry.Add(new DecoderInfo("mpeg4", CodecId.Mpeg4, static (p, o) => new Mpeg4Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("h263", CodecId.H263, static (p, o) => new H263Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("h263p", CodecId.H263p, static (p, o) => new H263Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("h263i", CodecId.H263i, static (p, o) => new H263Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("flv", CodecId.Flv1, static (p, o) => new H263Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("msmpeg4v1", CodecId.Msmpeg4v1, static (p, o) => new MsMpeg4Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("msmpeg4v2", CodecId.Msmpeg4v2, static (p, o) => new MsMpeg4Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("msmpeg4", CodecId.Msmpeg4v3, static (p, o) => new MsMpeg4Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("dnxhd", CodecId.Dnxhd, static (p, o) => new Dnxhd.DnxhdDecoder(p, o)) { IndependentFrames = true });
            CodecRegistry.Add(new DecoderInfo("dvvideo", CodecId.Dvvideo, static (p, o) => new Dv.DvDecoder(p, o)) { IndependentFrames = true });
            CodecRegistry.Add(new DecoderInfo("wmv1", CodecId.Wmv1, static (p, o) => new MsMpeg4Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("wmv2", CodecId.Wmv2, static (p, o) => new Wmv2Decoder(p, o)));
        }

        static partial void ParseMpeg4()
        {
            ParserRegistry.Add(CodecId.Mpeg4, static () => new Mpeg4VideoParser());
            ParserRegistry.Add(CodecId.H263, static () => new H263Parser());
            Dnxhd.DnxhdParser.Register();
        }
    }
}
