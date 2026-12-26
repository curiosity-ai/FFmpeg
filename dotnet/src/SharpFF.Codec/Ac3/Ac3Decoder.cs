// Port of the decoder glue of libavcodec/ac3dec.c and ac3dec_float.c (LGPL-2.1-or-later).
using SharpFF.Codec.Ac3;
using SharpFF.Util;

namespace SharpFF.Codec.Ac3
{
    /// <summary>The "ac3" and "eac3" decoders; both accept either format.</summary>
    internal sealed class Ac3Decoder : Decoder
    {
        private readonly Ac3Options _opt = new();
        private Ac3Core _core;
        private DownmixInfo _info;
        private bool _hasInfo;
        private SideData? _infoData, _matrixData;
        private int _matrix;

        public Ac3Decoder(CodecParameters par, CodecOptions options) : base(par, options)
        {
            if (options.TryGetValue("downmix", out var d))
            {
                if (!ChannelLayout.TryParse(d, out var l)) throw SharpFFException.InvalidArgument($"invalid channel layout '{d}'");
                _opt.DownmixChannels = l == ChannelLayout.Mono ? 1 : l == ChannelLayout.Stereo ? 2 : 0;
            }
            _opt.DrcScale = (float)Range("drc_scale", 1, 0, 6);
            _opt.TargetLevel = (int)Range("target_level", 0, -31, 0);
            _opt.HeavyCompression = Range("heavy_compr", 0, 0, 1) != 0;
            _opt.ConsistentNoise = Range("cons_noisegen", 0, 0, 1) != 0;
            _core = new(_opt) { Detect = Detect };
            Par.SampleFormat = SampleFormat.FltP;
            ApplyDownmix();

            double Range(string name, double value, double min, double max)
            {
                double v = options.GetDouble(name, value);
                return v >= min && v <= max ? v : throw SharpFFException.OutOfRange($"value {v} for option {name} out of range [{min} - {max}]");
            }
        }

        /// <summary>Zero (the C init code clears the defaults) until a header was read.</summary>
        public override (string Name, string Value)[] ExportedOptions
        {
            get
            {
                static string Level(double v) => ((float)v).ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
                if (!_hasInfo) return [("dmix_mode", "0"), ("ltrt_cmixlev", "0.000000"), ("ltrt_surmixlev", "0.000000"), ("loro_cmixlev", "0.000000"), ("loro_surmixlev", "0.000000")];
                return [("dmix_mode", ((int)_info.Preferred).ToString()), ("ltrt_cmixlev", Level(_info.CenterLtRt)), ("ltrt_surmixlev", Level(_info.SurroundLtRt)),
                    ("loro_cmixlev", Level(_info.Center)), ("loro_surmixlev", Level(_info.Surround))];
            }
        }

        /// <summary>ac3_downmix.</summary>
        private void ApplyDownmix()
        {
            if (_opt.DownmixChannels != 0 && Par.ChannelLayout.Channels > _opt.DownmixChannels)
                Par.ChannelLayout = _opt.DownmixChannels == 1 ? ChannelLayout.Mono : ChannelLayout.Stereo;
        }

        protected override void ResetState() => _core = new(_opt) { Detect = Detect };

        protected override void Decode(Packet packet)
        {
            int at = 0;
            while (at < packet.Size)
            {
                int used = _core.DecodeFrame(packet.PaddedData[at..], packet.Size - at, out bool got);
                if (got) OutputFrame(packet, at == 0);
                if (used <= 0) break;
                at += used;
            }
        }

        private void OutputFrame(Packet packet, bool first)
        {
            var c = _core;
            if (!c.Damaged)
            {
                Par.SampleRate = c.SampleRate;
                Par.BitRate = c.BitRate + c.PrevBitRate;
                Par.Profile = c.ExtensionTypeA == 1 ? 30 : -99; // AV_PROFILE_EAC3_DDP_ATMOS
            }
            if (Par.SampleRate == 0) throw SharpFFException.InvalidData("Could not determine the sample rate");
            Par.AudioServiceType = c.AudioServiceType;
            Par.ChannelLayout = ChannelLayout.FromMask(c.LayoutMask);
            ApplyDownmix();

            var f = NewFrame();
            int samples = c.NumBlocks * Ac3Core.BlockSize;
            f.AllocAudio(SampleFormat.FltP, Par.ChannelLayout, samples, Par.SampleRate);
            for (int ch = 0; ch < Par.ChannelLayout.Channels; ch++)
                Bytes.Write(c.Pcm.AsSpan(c.ExtendedMap[ch] * Ac3Core.FrameSamples, samples), f.AudioData(ch));

            if (c.MatrixEncoding is not 0 and var m)
            {
                if (m != _matrix) (_matrix, _matrixData) = (m, new(MatrixEncodingSideData, [(byte)m, 0, 0, 0]));
                (f.SideData ??= new(2)).Add(_matrixData!);
            }
            var info = c.GetDownmixInfo();
            if (info != _info) (_info, _infoData) = (info, null);
            _hasInfo = true;
            if (c.HasDownmixInfo)
            {
                _infoData ??= info.ToSideData();
                (f.SideData ??= new(2)).Add(_infoData);
            }
            if (first) SetTiming(f, packet);
            else f.Duration = packet.Duration;
            Output(f);
        }

        private const int MatrixEncodingSideData = 3; // AV_FRAME_DATA_MATRIXENCODING
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void RegisterAc3()
        {
            CodecRegistry.Add(new DecoderInfo("ac3", CodecId.Ac3, static (p, o) => new Ac3Decoder(p, o)));
            CodecRegistry.Add(new DecoderInfo("eac3", CodecId.Eac3, static (p, o) => new Ac3Decoder(p, o)));
            CodecRegistry.Add(Ac3Encoders.Info("ac3", CodecId.Ac3));
            CodecRegistry.Add(Ac3Encoders.Info("eac3", CodecId.Eac3));
        }

        static partial void ParseAc3()
        {
            ParserRegistry.Add(CodecId.Ac3, static () => new Ac3Parser(CodecId.Ac3));
            ParserRegistry.Add(CodecId.Eac3, static () => new Ac3Parser(CodecId.Eac3));
        }
    }
}
