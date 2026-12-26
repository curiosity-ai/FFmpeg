// Port of the options and their validation in libavcodec/ac3enc.c (LGPL-2.1-or-later).
using System.Globalization;
using SharpFF.Util;

namespace SharpFF.Codec.Ac3;

/// <summary>AC3EncOptions with the mix level codes of AC3EncodeContext.</summary>
internal sealed class Ac3EncoderOptions
{
    public const int None = -1, Auto = -1;
    private const double Minus3dB = 0.70710678118654752440, Minus45dB = 0.5946035575013605, Minus6dB = 0.5;

    public readonly int DialogueLevel, AudioServiceType, ChannelCoupling, CplStart, Cutoff;
    public readonly bool StereoRematrixing;
    public readonly long BitRate;
    public readonly bool AudioProductionInfo, ExtendedBsi1, ExtendedBsi2, Eac3MixingMetadata, Eac3InfoMetadata;
    public readonly int MixingLevel, RoomType, Copyright, Original, DolbySurroundMode, PreferredDownmix, DolbySurroundExMode, DolbyHeadphoneMode, AdConverterType;
    /// <summary>Codes written to the bitstream.</summary>
    public readonly int CenterMix, SurroundMix, LtRtCenter, LtRtSurround, LoRoCenter, LoRoSurround;

    public Ac3EncoderOptions(CodecOptions o, bool eac3, int channelMode, int channels)
    {
        bool hasCenter = (channelMode & 1) != 0 && channelMode != 1, hasSurround = (channelMode & 4) != 0;
        BitRate = o.TryGetValue("b", out var b) || o.TryGetValue("ab", out b) ? ParseSize(b) : 0;
        Cutoff = Int("cutoff", 0, 0, int.MaxValue);
        AudioServiceType = Int("audio_service_type", 0, 0, 8, "ma", "ef", "vi", "hi", "di", "co", "em", "vo", "ka");
        MixingLevel = Int("mixing_level", None, -1, 111);
        RoomType = Int("room_type", None, -1, 2, "notindicated", "large", "small");
        Copyright = Int("copyright", None, -1, 1);
        DialogueLevel = Int("dialnorm", -31, -31, -1);
        DolbySurroundMode = Int("dsur_mode", None, -1, 2, "notindicated", "off", "on");
        Original = Int("original", None, -1, 1);
        PreferredDownmix = Int("dmix_mode", None, -1, 3, "notindicated", "ltrt", "loro", "dplii");
        double ltrtC = Level("ltrt_cmixlev", -1, -1, 2), ltrtS = Level("ltrt_surmixlev", -1, -1, 2);
        double loroC = Level("loro_cmixlev", -1, -1, 2), loroS = Level("loro_surmixlev", -1, -1, 2);
        DolbySurroundExMode = Int("dsurex_mode", None, -1, 3, "notindicated", "off", "on", "dpliiz");
        DolbyHeadphoneMode = Int("dheadphone_mode", None, -1, 2, "notindicated", "off", "on");
        AdConverterType = Int("ad_conv_type", None, -1, 1, "standard", "hdcd");
        StereoRematrixing = Int("stereo_rematrixing", 1, 0, 1, "false", "true") != 0;
        ChannelCoupling = o.TryGetValue("channel_coupling", out var cc) && cc == "auto" ? Auto : Int("channel_coupling", Auto, -1, 1);
        CplStart = o.TryGetValue("cpl_start_band", out var cs) && cs == "auto" ? Auto : Int("cpl_start_band", Auto, -1, 15);

        // ac3_validate_metadata; running it again for per_frame_metadata changes nothing because options are fixed here
        if (channelMode > 2 && PreferredDownmix != None || hasCenter && (ltrtC >= 0 || loroC >= 0) || hasSurround && (ltrtS >= 0 || loroS >= 0))
            ExtendedBsi1 = Eac3MixingMetadata = true;
        if (eac3)
        {
            Eac3InfoMetadata = AudioServiceType != 0 || Copyright != None || Original != None ||
                channelMode == 2 && (DolbyHeadphoneMode != None || DolbySurroundMode != None) || channelMode >= 6 && DolbySurroundExMode != None;
            if (MixingLevel != None || RoomType != None || AdConverterType != None) AudioProductionInfo = Eac3InfoMetadata = true;
        }
        else
        {
            AudioProductionInfo = MixingLevel != None || RoomType != None;
            ExtendedBsi2 = channelMode >= 6 && DolbySurroundExMode != None || channelMode == 2 && DolbyHeadphoneMode != None || AdConverterType != None;
            if (hasCenter) CenterMix = Mix("center_mixlev", Level("center_mixlev", Minus45dB, 0, 1), [(float)Minus3dB, (float)Minus45dB, (float)Minus6dB], 1, 0);
            if (hasSurround) SurroundMix = Mix("surround_mixlev", Level("surround_mixlev", Minus6dB, 0, 1), [(float)Minus3dB, (float)Minus6dB, 0], 1, 0);
        }
        if (ExtendedBsi1)
        {
            if (PreferredDownmix == None) PreferredDownmix = 0;
            var levels = Ac3Tables.GainLevels[..8];
            if (!eac3 || hasCenter)
            {
                LtRtCenter = Mix("ltrt_cmixlev", ltrtC, levels, 5, 0);
                LoRoCenter = Mix("loro_cmixlev", loroC, levels, 5, 0);
            }
            if (!eac3 || hasSurround)
            {
                LtRtSurround = Mix("ltrt_surmixlev", ltrtS, levels, 6, 3);
                LoRoSurround = Mix("loro_surmixlev", loroS, levels, 6, 3);
            }
        }
        if (AudioServiceType == 8 && channels == 1 || AudioServiceType is 5 or 6 or 7 && channels > 1)
            throw SharpFFException.InvalidArgument("invalid audio service type for the specified number of channels");
        if (ExtendedBsi2 || Eac3InfoMetadata)
        {
            if (DolbyHeadphoneMode == None) DolbyHeadphoneMode = 0;
            if (DolbySurroundExMode == None) DolbySurroundExMode = 0;
            if (AdConverterType == None) AdConverterType = 0;
        }
        if (!eac3 || Eac3InfoMetadata)
        {
            if (Copyright == None) Copyright = 0;
            if (Original == None) Original = 1;
            if (DolbySurroundMode == None) DolbySurroundMode = 0;
        }
        if (AudioProductionInfo)
        {
            if (MixingLevel == None) throw SharpFFException.InvalidArgument("mixing_level must be set if room_type is set");
            if (MixingLevel < 80) throw SharpFFException.InvalidArgument("invalid mixing level. must be between 80dB and 111dB");
            if (RoomType == None) RoomType = 0;
        }

        int Int(string name, int def, int min, int max, params ReadOnlySpan<string> names)
        {
            if (!o.TryGetValue(name, out var s)) return def;
            int v = names.IndexOf(s);
            if (v < 0 && !int.TryParse(s, CultureInfo.InvariantCulture, out v) || v < min || v > max) throw SharpFFException.InvalidArgument($"invalid value '{s}' for {name}");
            return v;
        }
        double Level(string name, double def, double min, double max)
        {
            if (!o.TryGetValue(name, out var s)) return def;
            if (!double.TryParse(s, CultureInfo.InvariantCulture, out double v) || !(v >= min && v <= max)) throw SharpFFException.InvalidArgument($"invalid value '{s}' for {name}");
            return v;
        }
    }

    /// <summary>validate_mix_level.</summary>
    private static int Mix(string name, double value, ReadOnlySpan<float> list, int def, int min)
    {
        const double Threshold = 0.01;
        float v = (float)value;
        int i = 0;
        while (i < list.Length && !(v < list[i] + Threshold && v > list[i] - Threshold)) i++;
        if (i < list.Length && i >= min) return i;
        if (v >= 0) Log.Warn($"requested {name} is not valid. using default value: {list[def].ToString("0.000", CultureInfo.InvariantCulture)}");
        return def;
    }

    /// <summary>Number with an optional SI suffix (av_strtod).</summary>
    private static long ParseSize(string s)
    {
        ReadOnlySpan<char> t = s;
        double mul = 1;
        if (t.EndsWith("B")) { t = t[..^1]; mul = 8; }
        bool binary = t.EndsWith("i");
        if (binary) t = t[..^1];
        int e = t.Length > 0 ? t[^1] switch { 'k' or 'K' => 1, 'M' => 2, 'G' => 3, _ => 0 } : 0;
        if (e > 0) t = t[..^1];
        if (!double.TryParse(t, CultureInfo.InvariantCulture, out double v) || !(v >= 0 && v < 1e12)) throw SharpFFException.InvalidArgument($"invalid bit rate '{s}'");
        return (long)Math.Round(v * mul * Math.Pow(binary ? 1024 : 1000, e));
    }
}
