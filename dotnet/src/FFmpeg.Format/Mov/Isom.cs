// Port of libavformat/isom.c and mov_esds.c (LGPL-2.1-or-later). Tables: IsomTables.g.cs.
using System.Buffers.Binary;
using System.Collections.Frozen;
using FFmpeg.Codec;
using FFmpeg.Codec.Pcm;
using FFmpeg.Format.Riff;
using FFmpeg.Util;

namespace FFmpeg.Format.Mov;

internal static class Isom
{
    private static readonly string[] s_languages = IsomTables.Languages.Split(',');
    private static readonly FrozenDictionary<string, string> s_toBibl = MakeBibl();

    private static FrozenDictionary<string, string> MakeBibl()
    {
        var d = new Dictionary<string, string>();
        foreach (var c in IsomTables.Bibl.Split(',')) d[c] = c;
        foreach (var e in IsomTables.ToBibl.Split(',')) d[e[..e.IndexOf(':')]] = e[(e.IndexOf(':') + 1)..];
        return d.ToFrozenDictionary();
    }

    /// <summary>ff_convert_lang_to(AV_LANG_ISO639_2_BIBL), or null.</summary>
    internal static string? ToBibliographic(string lang) => s_toBibl.TryGetValue(lang, out var b) ? b : null;

    /// <summary>ff_mov_lang_to_iso639; empty when the code is unknown.</summary>
    internal static string Language(uint code)
    {
        if (code >= 0x400 && code != 0x7fff)
        {
            string s = string.Create(3, code, static (d, c) => { for (int i = 2; i >= 0; i--, c >>= 5) d[i] = (char)(0x60 + (c & 0x1f)); });
            return ToBibliographic(s) ?? s;
        }
        return code < s_languages.Length ? s_languages[code] : "";
    }

    internal static int ReadDescriptorLength(IOReader pb)
    {
        int len = 0;
        for (int n = 0; n < 4; n++)
        {
            int c = pb.ReadByte();
            len = len << 7 | c & 0x7f;
            if ((c & 0x80) == 0) break;
        }
        return len;
    }

    internal static (int Tag, int Length) ReadDescriptor(IOReader pb)
    {
        int tag = pb.ReadByte();
        return (tag, ReadDescriptorLength(pb));
    }

    /// <summary>ff_mp4_parse_es_descr.</summary>
    internal static int ParseEsDescriptor(IOReader pb)
    {
        int id = pb.ReadU16BE(), flags = pb.ReadByte();
        if ((flags & 0x80) != 0) pb.ReadU16BE();
        if ((flags & 0x40) != 0) pb.Skip(pb.ReadByte());
        if ((flags & 0x20) != 0) pb.ReadU16BE();
        return id;
    }

    /// <summary>ff_mp4_read_dec_config_descr.</summary>
    internal static void ReadDecoderConfig(MediaStream st, IOReader pb)
    {
        var par = st.Par;
        int oti = pb.ReadByte();
        pb.Skip(8); // stream type, buffer size, max rate
        par.BitRate = pb.ReadU32BE();
        var id = RiffTags.GetId(IsomTables.ObjectTypes, (uint)oti);
        if (id != CodecId.None) par.CodecId = id;
        var (tag, len) = ReadDescriptor(pb);
        if (tag != 5) return;
        if (oti is 0x69 or 0x6b) return; // no decSpecificInfo for MPEG-1/2 audio
        if (len == 0 || len > 1 << 30) throw FFmpegException.InvalidData("invalid decoder specific info size");
        par.ExtraData = RiffReader.ReadExtraData(pb, len);
        if (par.CodecId != CodecId.Aac) return;
        Mpeg4AudioConfig.Parse(par.ExtraData, true, out var cfg);
        if (cfg.Channels != par.ChannelLayout.Channels) par.ChannelLayout = ChannelLayout.Unspecified(cfg.Channels);
        if (cfg.ObjectType == 29 && cfg.SamplingIndex < 3) par.SampleRate = cfg.SamplingIndex switch { 0 => 44100, 1 => 48000, _ => 32000 };
        else par.SampleRate = cfg.ExtSampleRate != 0 ? cfg.ExtSampleRate : cfg.SampleRate;
        par.CodecId = cfg.ObjectType switch
        {
            Mpeg4AudioConfig.Ps or Mpeg4AudioConfig.L3 => CodecId.Mp3on4,
            Mpeg4AudioConfig.L1 => CodecId.Mp1,
            Mpeg4AudioConfig.L2 => CodecId.Mp2,
            Mpeg4AudioConfig.Als => CodecId.Mp4als,
            _ => CodecId.Aac,
        };
        switch (cfg.ObjectType)
        {
            case Mpeg4AudioConfig.AacMain or Mpeg4AudioConfig.AacLc or Mpeg4AudioConfig.AacSsr or Mpeg4AudioConfig.AacLtp or Mpeg4AudioConfig.ErAacLc
                or Mpeg4AudioConfig.ErAacLd or Mpeg4AudioConfig.ErAacEld or Mpeg4AudioConfig.Usac:
                par.FrameSize = cfg.OutputFrameLength;
                break;
            case Mpeg4AudioConfig.L1 or Mpeg4AudioConfig.L2:
                par.FrameSize = AudioUtil.FrameDuration(par, 0);
                par.ExtraData = [];
                break;
        }
    }

    /// <summary>ff_mov_read_esds.</summary>
    internal static void ReadEsds(MediaStream st, IOReader pb)
    {
        pb.ReadU32BE(); // version + flags
        if (ReadDescriptor(pb).Tag == 3) ParseEsDescriptor(pb);
        else pb.ReadU16BE();
        if (ReadDescriptor(pb).Tag == 4) ReadDecoderConfig(st, pb);
    }

    /// <summary>ff_mov_audio_sample_rate: the rate stored in the codec configuration, else the one of the container.</summary>
    internal static int AudioSampleRate(CodecParameters par)
    {
        ReadOnlySpan<byte> d = par.ExtraData;
        uint rate = 0;
        switch (par.CodecId)
        {
            case CodecId.Alac: if (d.Length >= 36) rate = BinaryPrimitives.ReadUInt32BigEndian(d[32..]); break;
            case CodecId.Flac: if (d.Length == 34) rate = (uint)(d[10] << 16 | d[11] << 8 | d[12]) >> 4; break;
            case CodecId.Vorbis:
                Span<Range> h = stackalloc Range[3];
                if (Xiph.SplitHeaders(d, 30, h) && d[h[0]] is { Length: >= 30 } id && id[..7].SequenceEqual("\u0001vorbis"u8))
                    rate = BinaryPrimitives.ReadUInt32LittleEndian(id[12..]);
                break;
        }
        return rate is > 0 and <= int.MaxValue ? (int)rate : par.SampleRate;
    }
}
