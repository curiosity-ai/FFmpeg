// Port of libavcodec/libkvazaar.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Text;
using FFmpeg.Codec.MpegEncode;
using FFmpeg.Util;

namespace FFmpeg.Codec
{
    using Kvazaar;

    static partial class Registration
    {
        static partial void RegisterKvazaar() => CodecRegistry.Add(new EncoderInfo("libkvazaar", CodecId.Hevc,
            static (p, t, o) => new LibKvazaarEncoder(p, t, o), [PixelFormat.Yuv420p])
        {
            ColorRanges = [ColorRange.Mpeg, ColorRange.Jpeg],
        });
    }
}

namespace FFmpeg.Codec.Kvazaar
{
    /// <summary>The encoder "libkvazaar": the options of FFmpeg's wrapper around the port of the library.</summary>
    internal sealed class LibKvazaarEncoder : Encoder
    {
        private const int QpToLambda = 118;

        private readonly KvazaarEncoder _encoder;
        private readonly int _width, _height;

        public LibKvazaarEncoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
        {
            (_width, _height) = (Par.Width, Par.Height);
            if (_width % 8 != 0 || _height % 8 != 0)
                throw new FFmpegException(ErrorCode.NotImplemented, $"Video dimensions are not a multiple of 8 ({_width}x{_height}).");
            var reader = new OptionReader(options);
            long bitrate = reader.Long("b", 0, 0);
            Rational rate = Par.FrameRate.Num > 0 && Par.FrameRate.Den > 0 ? Par.FrameRate : new(timeBase.Den, timeBase.Num);
            var cfg = new Config
            {
                Width = _width,
                Height = _height,
                FrameRateNum = rate.Num,
                FrameRateDen = rate.Den,
                TargetBitrate = (int)bitrate,
                SarWidth = Par.SampleAspectRatio.Num,
                SarHeight = Par.SampleAspectRatio.Den,
                RateAlgorithm = bitrate != 0 ? RateAlgorithm.Lambda : RateAlgorithm.None,
                FullRange = Par.ColorRange == ColorRange.Jpeg ? 1 : 0,
                ColorPrimaries = Par.ColorPrimaries,
                Transfer = Par.ColorTransfer,
                ColorMatrix = Par.ColorSpace,
            };
            if (Par.ChromaLocation != 0) cfg.ChromaLocation = (int)Par.ChromaLocation - 1;
            foreach (var (name, value) in ParseParameters(reader.Str("kvazaar-params")))
            {
                if (!cfg.Parse(name, value)) Log.Warn($"Invalid option: {name}={value}.");
            }
            if (cfg.Width != _width || cfg.Height != _height)
                throw FFmpegException.InvalidArgument("kvazaar-params cannot change the size of the video.");
            cfg.CheckSupported();
            _encoder = Open(cfg);
            if ((reader.CodecFlags() & Flag.GlobalHeader) != 0) Par.ExtraData = _encoder.ParameterSets();
            Par.BitRate = bitrate;
        }

        private static KvazaarEncoder Open(Config cfg)
        {
            try
            {
                if (cfg.Validate()) return new KvazaarEncoder(cfg);
            }
            catch (FFmpegException e) when (e.Code == ErrorCode.InvalidArgument)
            {
                Log.Error(e.Message);
            }
            throw new FFmpegException(ErrorCode.Bug, "Could not open kvazaar encoder.");
        }

        /// <summary>av_dict_parse_string. If any pair is not valid, none is used and nothing is said, as in C.</summary>
        private static List<(string Name, string Value)> ParseParameters(string? s)
        {
            var list = new List<(string Name, string Value)>();
            for (int pos = 0; s != null && pos < s.Length; pos++)
            {
                string name = Token(s, ref pos, '=');
                if (name.Length == 0 || pos++ >= s.Length) return [];
                string value = Token(s, ref pos, ',');
                if (value.Length == 0) return [];
                int old = list.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (old >= 0)
                {
                    // The last entry takes the place of the one that is replaced.
                    list[old] = list[^1];
                    list.RemoveAt(list.Count - 1);
                }
                list.Add((name, value));
            }
            return list;
        }

        /// <summary>av_get_token: text up to a separator, without surrounding blanks, with quotes and backslashes.</summary>
        private static string Token(string s, ref int pos, char separator)
        {
            while (pos < s.Length && s[pos] is ' ' or '\n' or '\t' or '\r') pos++;
            var text = new StringBuilder();
            int keep = 0;
            while (pos < s.Length && s[pos] != separator)
            {
                char c = s[pos++];
                if (c == '\\' && pos < s.Length)
                {
                    text.Append(s[pos++]);
                    keep = text.Length;
                }
                else if (c == '\'')
                {
                    while (pos < s.Length && s[pos] != '\'') text.Append(s[pos++]);
                    if (pos >= s.Length) continue;
                    pos++;
                    keep = text.Length;
                }
                else text.Append(c);
            }
            while (text.Length > keep && text[^1] is ' ' or '\n' or '\t' or '\r') text.Length--;
            return text.ToString();
        }

        protected override void Encode(Frame frame)
        {
            if (frame.Width != _width || frame.Height != _height)
            {
                throw new FFmpegException(ErrorCode.InvalidData, "Changing video dimensions during encoding is not supported. " +
                    $"(changed from {_width}x{_height} to {frame.Width}x{frame.Height})");
            }
            if (frame.PixelFormat != Par.PixelFormat)
            {
                throw new FFmpegException(ErrorCode.InvalidData, "Changing pixel format during encoding is not supported. " +
                    $"(changed from {Par.PixelFormat} to {frame.PixelFormat})");
            }
            Picture picture = _encoder.Pool.RentSource();
            for (int plane = 0; plane < 3; plane++)
            {
                FramePlane from = frame.Planes[plane];
                int stride = picture.PlaneStride(plane);
                byte[] to = picture.Plane(plane);
                ReadOnlySpan<byte> pixels = from.Buffer!.Span;
                for (int y = 0; y < picture.PlaneHeight(plane); y++) pixels.Slice(from.Offset + y * from.Stride, stride).CopyTo(to.AsSpan(y * stride));
            }
            picture.Pts = frame.Pts;
            Send(_encoder.Encode(picture));
        }

        protected override void Drain()
        {
            while (Send(_encoder.Encode(null)))
            {
            }
        }

        private bool Send(FrameState? f)
        {
            if (f == null) return false;
            Packet packet = NewPacket();
            packet.CopyFrom(f.Stream.Written);
            (packet.Pts, packet.Dts) = (f.Rec!.Pts, f.Rec.Dts);
            packet.Flags = f.NalType is >= NalType.BlaWLp and <= (NalType)23 ? PacketFlags.Key : PacketFlags.None;
            var stats = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(stats, f.Qp * QpToLambda);
            stats[4] = (byte)(f.SliceType switch { SliceType.I => PictureType.I, SliceType.P => PictureType.P, _ => PictureType.B });
            packet.SetSideData(PacketSideDataType.QualityStats, stats);
            Output(packet);
            return true;
        }
    }
}
