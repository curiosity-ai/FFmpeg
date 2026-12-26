// Port of libavutil/gain_map.c and libavcodec/gain_map.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;

namespace SharpFF.Util;

/// <summary>AVGainMapParams: how to apply an ISO 21496-1 gain map to a picture.</summary>
public sealed class GainMapParams
{
    /// <summary>AV_FRAME_DATA_GAIN_MAP_PARAMS.</summary>
    public const int FrameSideDataType = 38;
    /// <summary>AV_ISO21496_IDENTIFIER with the zero at its end.</summary>
    public static ReadOnlySpan<byte> Identifier => "urn:iso:std:iso:ts:21496:-1\0"u8;
    public const string XmpNamespace = "http://ns.adobe.com/hdr-gain-map/1.0/";
    private const int Fields = 5, StructSize = 148;

    public int Version, ChannelCount = 1;
    public bool UseBaseColorSpace;
    public Rational BaseHeadroom = new(0, 1), AlternateHeadroom = new(0, 1);
    /// <summary>Per channel: minimum, maximum, gamma, base offset, alternate offset.</summary>
    public readonly Rational[] Channels = [new(0, 1), new(0, 1), new(1, 1), new(1, 64), new(1, 64), new(0, 1), new(0, 1), new(1, 1), new(1, 64), new(1, 64), new(0, 1), new(0, 1), new(1, 1), new(1, 64), new(1, 64)];

    private static bool Signed(Rational q) => q.Den > 0;
    private static bool Unsigned(Rational q) => q.Num >= 0 && q.Den > 0;

    /// <summary>av_gain_map_params_validate.</summary>
    public bool IsValid()
    {
        if (Version != 0 || ChannelCount is not (1 or 3) || !Unsigned(BaseHeadroom) || !Unsigned(AlternateHeadroom)) return false;
        for (int c = 0; c < ChannelCount; c++)
        {
            var f = Channels.AsSpan(c * Fields, Fields);
            if (!Signed(f[0]) || !Signed(f[1]) || !Unsigned(f[2]) || f[2].Num == 0 || !Unsigned(f[3]) || !Unsigned(f[4]) || Rational.Compare(f[0], f[1]) > 0) return false;
        }
        return true;
    }

    private bool SameChannels => Channels.AsSpan(0, Fields).SequenceEqual(Channels.AsSpan(Fields, Fields)) && Channels.AsSpan(0, Fields).SequenceEqual(Channels.AsSpan(2 * Fields, Fields));

    /// <summary>av_gain_map_params_from_iso21496; null when the data is not valid.</summary>
    public static GainMapParams? FromIso(ReadOnlySpan<byte> d)
    {
        if (d.Length < 5) return null;
        int minimum = BinaryPrimitives.ReadUInt16BigEndian(d), writer = BinaryPrimitives.ReadUInt16BigEndian(d[2..]), flags = d[4];
        if (minimum > 0 || writer < minimum || writer == 0 && (flags & 0x3f) != 0) return null;
        var p = new GainMapParams { ChannelCount = (flags & 0x80) != 0 ? 3 : 1, UseBaseColorSpace = (flags & 0x40) != 0 };
        d = d[5..];
        if (d.Length < 16 + p.ChannelCount * Fields * 8) return null;
        bool ok = Read(ref d, false, out p.BaseHeadroom) && Read(ref d, false, out p.AlternateHeadroom);
        for (int i = 0; ok && i < p.ChannelCount * Fields; i++) ok = Read(ref d, i % Fields != 2, out p.Channels[i]);
        if (!ok) return null;
        for (int i = p.ChannelCount * Fields; i < p.Channels.Length; i++) p.Channels[i] = p.Channels[i - Fields];
        return p.IsValid() ? p : null;

        static bool Read(ref ReadOnlySpan<byte> d, bool signed, out Rational q)
        {
            uint num = BinaryPrimitives.ReadUInt32BigEndian(d), den = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
            d = d[8..];
            q = default;
            if (den == 0) return false;
            Rational.Reduce(out q, signed ? (int)num : num, den, int.MaxValue);
            return true;
        }
    }

    /// <summary>av_gain_map_params_to_iso21496.</summary>
    public byte[] ToIso()
    {
        int channels = SameChannels ? 1 : ChannelCount;
        var d = new byte[5 + 16 + channels * Fields * 8];
        d[1] = d[3] = (byte)Version;
        d[4] = (byte)((channels == 3 ? 0x80 : 0) | (UseBaseColorSpace ? 0x40 : 0));
        int p = 5;
        Put(BaseHeadroom);
        Put(AlternateHeadroom);
        for (int i = 0; i < channels * Fields; i++) Put(Channels[i]);
        return d;

        void Put(Rational q)
        {
            BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(p), q.Num);
            BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(p + 4), q.Den);
            p += 8;
        }
    }

    /// <summary>The struct as C keeps it in side data.</summary>
    public byte[] ToSideData()
    {
        var d = new byte[StructSize];
        int p = 0;
        Put(Version);
        Put(UseBaseColorSpace ? 1 : 0);
        PutQ(BaseHeadroom);
        PutQ(AlternateHeadroom);
        foreach (var q in Channels) PutQ(q);
        Put(ChannelCount);
        return d;

        void Put(int v)
        {
            BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(p), v);
            p += 4;
        }
        void PutQ(Rational q)
        {
            Put(q.Num);
            Put(q.Den);
        }
    }

    public static GainMapParams? FromSideData(ReadOnlySpan<byte> d)
    {
        if (d.Length < StructSize) return null;
        var p = new GainMapParams { Version = I32(d, 0), UseBaseColorSpace = I32(d, 4) != 0, BaseHeadroom = Q(d, 8), AlternateHeadroom = Q(d, 16), ChannelCount = I32(d, 144) };
        for (int i = 0; i < p.Channels.Length; i++) p.Channels[i] = Q(d, 24 + 8 * i);
        return p;

        static int I32(ReadOnlySpan<byte> d, int p) => BinaryPrimitives.ReadInt32LittleEndian(d[p..]);
        static Rational Q(ReadOnlySpan<byte> d, int p) => new(I32(d, p), I32(d, p + 4));
    }

    /// <summary>ff_gain_map_params_check_xmp.</summary>
    public bool FitsXmp => IsValid() && (ChannelCount == 1 || SameChannels) && UseBaseColorSpace && Rational.Compare(AlternateHeadroom, BaseHeadroom) != 0;

    /// <summary>ff_gain_map_params_to_xmp; format is "%g" of C.</summary>
    public string ToXmp(Func<double, string> format)
    {
        var (sdr, hdr, min, max) = (Channels[3], Channels[4], BaseHeadroom, AlternateHeadroom);
        bool hdrBase = Rational.Compare(BaseHeadroom, AlternateHeadroom) > 0;
        if (hdrBase) (sdr, hdr, min, max) = (hdr, sdr, max, min);
        string G(Rational q) => format(q.ToDouble());
        return string.Create(CultureInfo.InvariantCulture, $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/" x:xmptk="XMP Core 5.5.0">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about=""
                 xmlns:hdrgm="{XmpNamespace}"
                 hdrgm:Version="1.0"
                 hdrgm:GainMapMin="{G(Channels[0])}"
                 hdrgm:GainMapMax="{G(Channels[1])}"
                 hdrgm:Gamma="{G(Channels[2])}"
                 hdrgm:OffsetSDR="{G(sdr)}"
                 hdrgm:OffsetHDR="{G(hdr)}"
                 hdrgm:HDRCapacityMin="{G(min)}"
                 hdrgm:HDRCapacityMax="{G(max)}"
                 hdrgm:BaseRenditionIsHDR="{(hdrBase ? "True" : "False")}"/>
              </rdf:RDF>
            </x:xmpmeta>
            """).Replace("\r", "");
    }
}
