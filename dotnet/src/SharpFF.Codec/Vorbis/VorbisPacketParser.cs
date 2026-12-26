// Port of libavcodec/vorbis_parser.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Vorbis
{
    /// <summary>AVVorbisParseContext: determines packet durations from the block sizes of the setup header.</summary>
    public sealed class VorbisPacketParser
    {
        private readonly int[] _blockSize = new int[2];
        private readonly byte[] _modeBlockSize = new byte[64];
        private int _modeCount, _modeMask, _prevMask, _previousBlockSize;

        private VorbisPacketParser() { }

        /// <summary>av_vorbis_parse_init: null if the extradata is invalid.</summary>
        public static VorbisPacketParser? Create(ReadOnlySpan<byte> extraData)
        {
            Span<Range> h = stackalloc Range[3];
            if (!Xiph.SplitHeaders(extraData, 30, h)) return null;
            var s = new VorbisPacketParser();
            var id = extraData[h[0]];
            if (id.Length < 30 || !id.StartsWith("\u0001vorbis"u8) || (id[29] & 1) == 0) return null;
            (s._blockSize[0], s._blockSize[1]) = (1 << (id[28] & 15), 1 << (id[28] >> 4));
            if (!s.ParseSetup(extraData[h[2]])) return null;
            s._previousBlockSize = s._blockSize[s._modeBlockSize[0]];
            return s;
        }

        /// <summary>Searches the modes backwards from the framing bit, as the header is too expensive to parse.</summary>
        private bool ParseSetup(ReadOnlySpan<byte> d)
        {
            if (d.Length < 7 || !d.StartsWith("\u0005vorbis"u8)) return false;
            var reversed = new byte[d.Length + FFConst.InputPadding];
            for (int i = 0; i < d.Length; i++) reversed[i] = d[d.Length - 1 - i];
            var gb = new BitReader(reversed, d.Length);
            int framing = 0, count = 0, last = 0;
            while (gb.BitsLeft > 97)
                if (gb.Read(1) != 0)
                {
                    framing = gb.Position;
                    break;
                }
            if (framing == 0) return false;
            while (gb.BitsLeft >= 97)
            {
                if (gb.Read(8) > 63 || gb.Read(16) != 0 || gb.Read(16) != 0) break;
                gb.Skip(1);
                if (++count > 64) break;
                var ahead = gb;
                if (ahead.Read(6) + 1 == count) last = count;
            }
            if (last == 0) return false;
            _modeCount = last;
            _modeMask = ((1 << (last > 1 ? MathUtil.Log2((uint)last - 1) + 1 : 0)) - 1) << 1;
            _prevMask = (_modeMask | 1) + 1;
            for (int i = last - 1, pos = framing; i >= 0; i--, pos += 41) _modeBlockSize[i] = (byte)(reversed[(pos + 40) >> 3] >> (7 - (pos + 40 & 7)) & 1);
            return true;
        }

        /// <summary>av_vorbis_parse_frame_flags: samples of an audio packet, 0 for a header packet (its type in <paramref name="header"/>), -1 if invalid.</summary>
        public int PacketDuration(ReadOnlySpan<byte> d, out int header)
        {
            header = 0;
            if (d.IsEmpty) return 0;
            if ((d[0] & 1) != 0)
            {
                header = d[0];
                return 0;
            }
            int mode = _modeCount == 1 ? 0 : (d[0] & _modeMask) >> 1;
            if (mode >= _modeCount) return -1;
            int previous = _modeBlockSize[mode] != 0 ? _blockSize[(d[0] & _prevMask) != 0 ? 1 : 0] : _previousBlockSize;
            _previousBlockSize = _blockSize[_modeBlockSize[mode]];
            return (previous + _previousBlockSize) >> 2;
        }

        public void Reset() => _previousBlockSize = _blockSize[0];
    }

    /// <summary>The "vorbis" parser: sets the duration of complete packets.</summary>
    internal sealed class VorbisParser : Parser
    {
        private VorbisPacketParser? _s;
        private bool _initialized;

        public override void Configure(CodecParameters par)
        {
            if (_initialized || par.ExtraData.Length == 0) return;
            _initialized = true;
            _s = VorbisPacketParser.Create(par.ExtraData);
        }

        public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
        {
            ParseComplete(frame = input);
            return input.Length;
        }

        public override void ParseComplete(ReadOnlySpan<byte> frame)
        {
            if (_s is null) return;
            int n = _s.PacketDuration(frame, out int header);
            if (n >= 0 && header == 0) Duration = n;
        }
    }
}

namespace SharpFF.Codec
{
    internal static partial class Registration
    {
        static partial void ParseVorbis() => ParserRegistry.Add(CodecId.Vorbis, static () => new Vorbis.VorbisParser());
    }
}
