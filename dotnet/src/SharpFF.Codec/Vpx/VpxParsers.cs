// Port of libavcodec/vp8_parser.c, vp9_parser.c and vp3_parser.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.Vpx
{
    /// <summary>One VP8 frame per packet; reads the key flag, profile and size.</summary>
    internal sealed class Vp8Parser : Parser
    {
        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            ParseComplete(frame = input);
            return input.Length;
        }

        public override void ParseComplete(ReadOnlySpan<byte> d)
        {
            if (d.Length < 3) return;
            int profile = d[0] >> 1 & 7;
            if (profile > 3) return;
            Par ??= new() { CodecType = Util.MediaType.Video, CodecId = CodecId.Vp8 };
            Par.Profile = profile;
            IsKey = (d[0] & 1) == 0;
            PictureType = IsKey.Value ? Util.PictureType.I : Util.PictureType.P;
            Par.FieldOrder = FieldOrder.Progressive;
            if (!IsKey.Value || d.Length < 10 || !d.Slice(3, 3).SequenceEqual((ReadOnlySpan<byte>)[0x9d, 0x01, 0x2a])) return;
            Par.Width = (d[6] | d[7] << 8) & 0x3fff;
            Par.Height = (d[8] | d[9] << 8) & 0x3fff;
        }
    }

    /// <summary>One VP9 superframe per packet; reads the key flag and the profile.</summary>
    internal sealed class Vp9Parser : Parser
    {
        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            ParseComplete(frame = input);
            return input.Length;
        }

        public override void ParseComplete(ReadOnlySpan<byte> d)
        {
            if (d.IsEmpty) return;
            var br = new BitReader(d);
            br.Skip(2); // frame marker
            int profile = (int)br.Read(1);
            profile |= (int)br.Read(1) << 1;
            if (profile == 3) profile += (int)br.Read(1);
            if (profile > 3) return;
            Par ??= new() { CodecType = Util.MediaType.Video, CodecId = CodecId.Vp9 };
            Par.Profile = profile;
            IsKey = !br.ReadBit() && !br.ReadBit();
            PictureType = IsKey.Value ? Util.PictureType.I : Util.PictureType.P;
        }
    }

    /// <summary>One frame per packet; reads the picture type.</summary>
    internal sealed class Vp3Parser(int interFlag) : Parser
    {
        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            ParseComplete(frame = input);
            return input.Length;
        }

        public override void ParseComplete(ReadOnlySpan<byte> d)
        {
            if (!d.IsEmpty) PictureType = (d[0] & interFlag) != 0 ? Util.PictureType.P : Util.PictureType.I;
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterVpx()
        {
            CodecRegistry.Add(new DecoderInfo("vp7", CodecId.Vp7, static (p, o) => new Vpx.Vp8Decoder(p, o, vp7: true)));
            CodecRegistry.Add(new DecoderInfo("vp8", CodecId.Vp8, static (p, o) => new Vpx.Vp8Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("vp3", CodecId.Vp3, static (p, o) => new Vpx.Vp3Decoder(p, o, theora: false)));
            CodecRegistry.Add(new DecoderInfo("vp4", CodecId.Vp4, static (p, o) => new Vpx.Vp3Decoder(p, o, theora: false)));
            CodecRegistry.Add(new DecoderInfo("theora", CodecId.Theora, static (p, o) => new Vpx.Vp3Decoder(p, o, theora: true)));
        }

        static partial void ParseVpx()
        {
            ParserRegistry.Add(CodecId.Vp8, static () => new Vpx.Vp8Parser());
            ParserRegistry.Add(CodecId.Vp9, static () => new Vpx.Vp9Parser());
            ParserRegistry.Add(CodecId.Vp3, static () => new Vpx.Vp3Parser(0x80));
            ParserRegistry.Add(CodecId.Theora, static () => new Vpx.Vp3Parser(0x40));
            ParserRegistry.Add(CodecId.Vp6, static () => new Vpx.Vp3Parser(0x80));
            ParserRegistry.Add(CodecId.Vp6f, static () => new Vpx.Vp3Parser(0x80));
            ParserRegistry.Add(CodecId.Vp6a, static () => new Vpx.Vp3Parser(0x80));
        }
    }
}
