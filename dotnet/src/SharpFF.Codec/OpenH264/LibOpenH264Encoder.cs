// Port of libavcodec/libopenh264enc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Codec
{
    using OpenH264;

    static partial class Registration
    {
        static partial void RegisterOpenH264() => CodecRegistry.Add(new EncoderInfo("libopenh264", CodecId.H264,
            static (p, t, o) => new LibOpenH264Encoder(p, t, o), [PixelFormat.Yuv420p, PixelFormat.Yuvj420p])
        {
            ColorRanges = [ColorRange.Mpeg, ColorRange.Jpeg],
        });
    }
}

namespace SharpFF.Codec.OpenH264
{
    /// <summary>The encoder "libopenh264": the options of FFmpeg's wrapper around the port of the library.</summary>
    internal sealed class LibOpenH264Encoder : Encoder
    {
        private const int DefaultBitrate = 2000000;
        private const int Unknown = -99, ConstrainedBaseline = 66 | 1 << 9, Main = 77, High = 100;

        private readonly FrameEncoder _encoder;
        private readonly bool _globalHeader;
        private int _skipped;

        public LibOpenH264Encoder(CodecParameters par, Rational timeBase, CodecOptions options) : base(par, timeBase, options)
        {
            var reader = new OptionReader(options);
            long bitrate = reader.Long("b", 0, 0);
            long maxRate = reader.Long("maxrate", 0, 0, int.MaxValue);
            int coder = reader.Int("coder", -1, -1, 1, ("default", -1), ("cavlc", 0), ("cabac", 1), ("vlc", 0), ("ac", 1));
            var rate = (RateMode)reader.Int("rc_mode", 0, -1, 3, ("off", -1), ("quality", 0), ("bitrate", 1), ("buffer", 2), ("timestamp", 3));
            int gop = reader.Int("g", -1);
            int qmin = reader.Int("qmin", -1, -1, 69), qmax = reader.Int("qmax", -1, -1, 1024);
            int maxQp = qmax >= 0 ? Math.Clamp(qmax, 1, 51) : 51;
            int slices = reader.Int("slices", 0, 0), nalSize = reader.Int("max_nal_size", 0, 0);
            if (slices > 1 && nalSize != 0) throw SharpFFException.InvalidArgument($"Invalid combination -slices {slices} and -max_nal_size {nalSize}.");
            int profile = Profile(reader, coder);
            var (aspect, aspectWidth, aspectHeight) = AspectRatio(Par.SampleAspectRatio);

            var parameters = new Parameters
            {
                Width = Par.Width,
                Height = Par.Height,
                FrameRate = (float)(Par.FrameRate.Num > 0 && Par.FrameRate.Den > 0 ? Par.FrameRate.ToDouble() : 1.0 / timeBase.ToDouble()),
                Bitrate = (int)(bitrate > 0 ? bitrate : DefaultBitrate),
                MaxBitrate = (int)Math.Max(maxRate, bitrate),
                RateMode = rate,
                MaxQp = maxQp,
                MinQp = qmin >= 0 ? Math.Clamp(qmin, 1, maxQp) : 0,
                SkipFrames = reader.Bool("allow_skip_frames"),
                IntraPeriod = (uint)Math.Max(gop, 0),
                LoopFilter = reader.Int("loopfilter", 1, 0, 1) != 0,
                Cabac = profile != 66 && coder != 0,
                Profile = profile,
                SliceMode = nalSize != 0 ? SliceMode.Size : slices > 1 ? SliceMode.Fixed : SliceMode.Single,
                Slices = slices,
                MaxNalSize = nalSize,
                AspectRatio = aspect,
                AspectWidth = aspectWidth,
                AspectHeight = aspectHeight,
                FullRange = Par.ColorRange != ColorRange.Unspecified ? Par.ColorRange == ColorRange.Jpeg : Par.PixelFormat == PixelFormat.Yuvj420p,
                HasColour = Par.ColorSpace != 2 || Par.ColorPrimaries != 2 || Par.ColorTransfer != 2,
                Matrix = Par.ColorSpace,
                Primaries = Par.ColorPrimaries,
                Transfer = Par.ColorTransfer,
            };
            _encoder = new(new(parameters));
            if (options.TryGetValue("threads", out var threads) && threads is not ("auto" or "0" or "1") && parameters.SliceMode != SliceMode.Single)
            {
                // With several threads the library moves the borders of the slices by the time they took.
                Log.Warn("libopenh264: slices are coded by one thread, as with -threads 1");
            }

            _globalHeader = (reader.CodecFlags() & Flag.GlobalHeader) != 0;
            if (_globalHeader) Par.ExtraData = _encoder.EncodeHeaders().ToArray();
            Par.BitRate = bitrate;

            var cpb = new byte[40];
            BinaryPrimitives.WriteInt64LittleEndian(cpb, parameters.MaxBitrate);
            BinaryPrimitives.WriteInt64LittleEndian(cpb.AsSpan(16), parameters.Bitrate);
            BinaryPrimitives.WriteUInt64LittleEndian(cpb.AsSpan(32), ulong.MaxValue);
            Par.SideData.RemoveAll(static d => d.Type == PacketSideDataType.CpbProperties);
            Par.SideData.Add(new(PacketSideDataType.CpbProperties, cpb));
        }

        /// <summary>profile_idc from -profile, or else from -coder.</summary>
        private int Profile(OptionReader reader, int coder)
        {
            int profile = reader.Int("profile", Unknown, Unknown, 0xffff, ("constrained_baseline", ConstrainedBaseline), ("main", Main), ("high", High));
            if (profile == Unknown && Par.Profile != Unknown)
            {
                if (Par.Profile is ConstrainedBaseline or Main or High) profile = Par.Profile;
                else Log.Warn($"Unsupported avctx->profile: {Par.Profile}.");
            }
            if (profile == Unknown && coder >= 0) profile = coder == 0 ? ConstrainedBaseline : High;
            switch (profile)
            {
                case Main or High:
                    return profile;
                case ConstrainedBaseline or Unknown:
                    return 66;
                default:
                    Log.Warn("Unsupported profile, select EProfileIdc PRO_BASELINE in libopenh264.");
                    return 66;
            }
        }

        /// <summary>aspect_ratio_idc (table E-1; the library does not know its last three entries) and the ratio itself.</summary>
        private static (int Idc, int Width, int Height) AspectRatio(Rational sar)
        {
            if (sar.Num == 0 || sar.Den == 0) return default;
            sar = Rational.Reduce(sar.Num, sar.Den, 65535);
            ReadOnlySpan<byte> known = [1, 1, 12, 11, 10, 11, 16, 11, 40, 33, 24, 11, 20, 11, 32, 11, 80, 33, 18, 11, 15, 11, 64, 33, 160, 99];
            for (int i = 0; i < known.Length; i += 2)
            {
                if (sar.Num == known[i] && sar.Den == known[i + 1]) return (i / 2 + 1, 0, 0);
            }
            return (255, sar.Num, sar.Den);
        }

        protected override void Encode(Frame frame)
        {
            if (Par.Width < 16 || Par.Height < 16) throw new SharpFFException(ErrorCode.Failed, "EncodeFrame failed: width and height must be at least 16");
            if (frame.PictureType == PictureType.I) _encoder.ForceIdr();
            var result = _encoder.Encode(frame);
            if (result == FrameResult.Skipped)
            {
                _skipped++;
                return;
            }
            var packet = NewPacket();
            packet.CopyFrom(_globalHeader ? _encoder.Output[_encoder.HeaderSize..] : _encoder.Output);
            packet.Pts = packet.Dts = frame.Pts;
            packet.Duration = frame.Duration;
            packet.Flags = result == FrameResult.Idr ? PacketFlags.Key : PacketFlags.None;
            Output(packet);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _skipped > 0) Log.Warn($"{_skipped} frames skipped");
            _skipped = 0;
            base.Dispose(disposing);
        }
    }
}
