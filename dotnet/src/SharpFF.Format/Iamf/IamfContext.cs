// Port of libavformat/iamf.{c,h} (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Iamf;

/// <summary>IAMFContext: the descriptors of an IAMF stream.</summary>
internal sealed class IamfContext
{
    public const int CodecConfigObu = 0, AudioElementObu = 1, MixPresentationObu = 2, ParameterBlockObu = 3, TemporalDelimiterObu = 4, AudioFrameObu = 5, AudioFrameId0Obu = 6, AudioFrameId17Obu = 23,
        SequenceHeaderObu = 31, MaxHeaderSize = 25;

    public sealed class CodecConfig
    {
        public uint Id, Tag, Samples;
        public CodecId Codec;
        public int RollDistance, SampleRate;
        public byte[] ExtraData = [];
    }

    public sealed class Element(uint id, uint config, IamfAudioElement info, int substreams)
    {
        public readonly uint Id = id, Config = config;
        public readonly IamfAudioElement Info = info;
        public readonly (uint Id, CodecParameters Par)[] Substreams = new (uint, CodecParameters)[substreams];
        public (int Substreams, int Coupled)[] Layers = [];
    }

    /// <summary>IAMFParamDefinition. Fixed: the definition has the durations, so blocks do not.</summary>
    public sealed record Definition(IamfParam Param, Element? Element, bool Fixed);

    public readonly List<CodecConfig> Configs = [];
    public readonly List<Element> Elements = [];
    public readonly List<(uint Id, IamfMixPresentation Mix)> Mixes = [];
    public readonly List<Definition> Definitions = [];

    public CodecConfig? Config(uint id) => Configs.FindLast(c => c.Id == id);
    public Definition? Parameter(uint id) => Definitions.Find(d => d.Param.Id == id);

    private static ChannelLayout L(string name) => ChannelLayout.TryParse(name, out var l) ? l : throw new InvalidOperationException(name);

    /// <summary>ff_iamf_scalable_ch_layouts.</summary>
    public static readonly ChannelLayout[] Scalable = [L("mono"), L("stereo"), L("5.1(side)"), L("5.1.2"), L("5.1.4"), L("7.1"), L("7.1.2"), L("7.1.4"), L("3.1.2"), L("binaural")];

    /// <summary>ff_iamf_expanded_scalable_ch_layouts.</summary>
    public static readonly ChannelLayout[] Expanded =
    [
        L("LFE"), L("SL+SR"), L("SL+SR"), L("BL+BR"), L("TFL+TFR"), L("TBL+TBR"), L("TFL+TFR+TBL+TBR"), L("3.0"), L("9.1.6"), L("stereo"), L("SL+SR"), L("TSL+TSR"), L("TFL+TFR+TBL+TBR+TSL+TSR"),
    ];

    /// <summary>ff_iamf_sound_system_map; the position is the id.</summary>
    public static readonly ChannelLayout[] SoundSystems =
    [
        L("stereo"), L("5.1(side)"), L("5.1.2"), L("5.1.4"), ChannelLayout.FromMask(0x2D03F | L("BFC").Mask), L("7.2.3"), L("9.1.4"), L("22.2"), L("7.1"), L("7.1.4"), L("7.1.2"),
        L("3.1.2"), L("mono"), L("9.1.6"),
    ];

    /// <summary>av_channel_layout_subset with all channels.</summary>
    public static ulong Mask(ChannelLayout l)
    {
        if (l.Order != ChannelOrder.Custom) return l.Order == ChannelOrder.Unspecified ? 0 : l.Mask;
        ulong m = 0;
        foreach (int c in l.Map) if (c is >= 0 and < 64) m |= 1UL << c;
        return m;
    }

    /// <summary>av_channel_layout_retype of a list of channels, if that loses nothing.</summary>
    public static ChannelLayout Native(int[] map)
    {
        ulong mask = 0;
        foreach (int c in map)
        {
            if (c is < 0 or > 63 || mask >> c != 0) return ChannelLayout.Custom(map);
            mask |= 1UL << c;
        }
        return ChannelLayout.FromMask(mask);
    }

    /// <summary>av_channel_layout_retype to AV_CHANNEL_ORDER_AMBISONIC.</summary>
    public static ChannelLayout Ambisonic(int[] map)
    {
        for (int i = 0; i < map.Length; i++) if (map[i] != ChannelLayout.ChanAmbisonicBase + i) return ChannelLayout.Custom(map);
        return ChannelLayout.Ambisonic((int)Math.Sqrt(map.Length) - 1);
    }

    /// <summary>Overwrites bits of a big endian bit string.</summary>
    public static void SetBits(Span<byte> d, int position, int count, int value)
    {
        for (int i = 0; i < count; i++)
        {
            int p = position + i, bit = 0x80 >> (p & 7);
            d[p >> 3] = (byte)((value >> (count - 1 - i) & 1) != 0 ? d[p >> 3] | bit : d[p >> 3] & ~bit);
        }
    }

    /// <summary>The number of bytes of ffio_write_leb.</summary>
    public static int LebSize(uint v) => (BitOperations.Log2(v | 1) + 7) / 7;
}

/// <summary>avio functions on the content of an OBU: zeros after the end.</summary>
internal ref struct ObuReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _d = data;
    public int Position { get; private set; }
    public readonly int Left => _d.Length - Position;
    /// <summary>A read went past the end.</summary>
    public bool Overrun { get; private set; }

    public int U8()
    {
        if (Position < _d.Length) return _d[Position++];
        Overrun = true;
        return 0;
    }

    public int U16() => U8() << 8 | U8();
    public int S16() => (short)U16();
    public uint U32() => (uint)(U16() << 16 | U16());
    public Rational Q8() => new(S16(), 256);
    /// <summary>avio_skip, which fails and stays where it is when the target is beyond the end of the buffer.</summary>
    public void Skip(uint n)
    {
        if (n <= Left) Position += (int)n;
    }
    public ReadOnlySpan<byte> Take(int n)
    {
        if (n > Left) throw SharpFFException.InvalidData("IAMF OBU is too short");
        Position += n;
        return _d.Slice(Position - n, n);
    }

    /// <summary>ffio_read_leb.</summary>
    public uint Leb()
    {
        uint r = 0;
        for (int i = 0; i < 8; i++)
        {
            uint b = (uint)U8();
            if (i <= 4) r |= (b & 127) << (i * 7);
            if ((b & 128) == 0) break;
        }
        return r;
    }

    /// <summary>label_string: at most 127 bytes are kept, and 128 are read.</summary>
    public string Label()
    {
        var d = _d[Position..];
        int n = d[..Math.Min(d.Length, 128)].IndexOf((byte)0);
        if (n < 0 && d.Length < 128) throw SharpFFException.InvalidData("unterminated IAMF label");
        if (n < 0) n = 127;
        Position += n + 1;
        return System.Text.Encoding.UTF8.GetString(d[..n]);
    }
}
