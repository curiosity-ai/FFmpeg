// Port of libavutil/iamf.{c,h} (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Format.Iamf;

public enum IamfParamType { MixGain, Demixing, ReconGain }

/// <summary>AVIAMFMixGain, AVIAMFDemixingInfo or AVIAMFReconGain.</summary>
public struct IamfSubblock
{
    public uint Duration;
    /// <summary>Mix gain: 0 step, 1 linear, 2 Bezier.</summary>
    public uint Animation;
    public Rational Start, End, Control, ControlTime;
    /// <summary>Demixing: dmixp_mode.</summary>
    public uint Mode;
    /// <summary>Recon gain: 6 layers of 12 channels.</summary>
    public byte[]? Gain;
}

/// <summary>AVIAMFParamDefinition. As side data it has the layout of the C struct (64 bit), with a zero class pointer.</summary>
public sealed class IamfParam(IamfParamType type, int subblocks)
{
    private const int HeaderSize = 48;
    public readonly IamfParamType Type = type;
    public uint Id, Rate, Duration, ConstantDuration;
    public readonly IamfSubblock[] Subblocks = new IamfSubblock[subblocks];

    private static int Size(IamfParamType t) => t switch { IamfParamType.MixGain => 48, IamfParamType.Demixing => 16, _ => 88 };

    public byte[] ToSideData()
    {
        int size = Size(Type);
        var r = new byte[HeaderSize + size * Subblocks.Length];
        void Put(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(at), v);
        void PutQ(int at, Rational q)
        {
            Put(at, (uint)q.Num);
            Put(at + 4, (uint)q.Den);
        }
        (r[8], r[16]) = (HeaderSize, (byte)size);
        Put(24, (uint)Subblocks.Length);
        Put(28, (uint)Type);
        Put(32, Id);
        Put(36, Rate);
        Put(40, Duration);
        Put(44, ConstantDuration);
        for (int i = 0, p = HeaderSize; i < Subblocks.Length; i++, p += size)
        {
            ref var s = ref Subblocks[i];
            Put(p + 8, s.Duration);
            if (Type == IamfParamType.MixGain)
            {
                Put(p + 12, s.Animation);
                PutQ(p + 16, s.Start);
                PutQ(p + 24, s.End);
                PutQ(p + 32, s.Control);
                PutQ(p + 40, s.ControlTime);
            }
            else if (Type == IamfParamType.Demixing) Put(p + 12, s.Mode);
            else s.Gain?.CopyTo(r, p + 12);
        }
        return r;
    }

    /// <summary>Null when the data is not what <see cref="ToSideData"/> writes.</summary>
    public static IamfParam? FromSideData(ReadOnlySpan<byte> d)
    {
        if (d.Length < HeaderSize) return null;
        static uint Get(ReadOnlySpan<byte> d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d[at..]);
        static Rational Q(ReadOnlySpan<byte> d, int at) => new((int)Get(d, at), (int)Get(d, at + 4));
        uint count = Get(d, 24), type = Get(d, 28);
        if (type > 2 || HeaderSize + (long)count * Size((IamfParamType)type) != d.Length) return null;
        var r = new IamfParam((IamfParamType)type, (int)count) { Id = Get(d, 32), Rate = Get(d, 36), Duration = Get(d, 40), ConstantDuration = Get(d, 44) };
        for (int i = 0; i < r.Subblocks.Length; i++)
        {
            var e = d.Slice(HeaderSize + i * Size(r.Type), Size(r.Type));
            r.Subblocks[i] = r.Type switch
            {
                IamfParamType.MixGain => new() { Duration = Get(e, 8), Animation = Get(e, 12), Start = Q(e, 16), End = Q(e, 24), Control = Q(e, 32), ControlTime = Q(e, 40) },
                IamfParamType.Demixing => new() { Duration = Get(e, 8), Mode = Get(e, 12) },
                _ => new() { Duration = Get(e, 8), Gain = e.Slice(12, 72).ToArray() },
            };
        }
        return r;
    }

    /// <summary>av_opt_set for the options of the definition.</summary>
    internal bool Set(string key, string value)
    {
        switch (key)
        {
            case "parameter_id": Id = IamfOption.UInt(key, value); return true;
            case "parameter_rate": Rate = IamfOption.UInt(key, value); return true;
            case "duration": Duration = IamfOption.UInt(key, value); return true;
            case "constant_subblock_duration": ConstantDuration = IamfOption.UInt(key, value); return true;
            default: return false;
        }
    }

    /// <summary>av_opt_set for the options of a subblock.</summary>
    internal bool SetSubblock(int index, string key, string value)
    {
        ref var s = ref Subblocks[index];
        if (key == "subblock_duration") s.Duration = IamfOption.UInt(key, value, 1);
        else if (Type == IamfParamType.Demixing && key == "dmixp_mode") s.Mode = IamfOption.UInt(key, value, 0, 6);
        else return false;
        return true;
    }
}

/// <summary>AVIAMFLayer.</summary>
public sealed class IamfLayer
{
    public ChannelLayout Layout;
    /// <summary>Bit 0: there is recon gain.</summary>
    public uint Flags;
    public uint OutputGainFlags;
    public Rational OutputGain = new(0, 1);
    /// <summary>0 mono, 1 projection.</summary>
    public int AmbisonicsMode;
    public Rational[] DemixingMatrix = [];

    internal bool Set(string key, string value)
    {
        switch (key)
        {
            case "ch_layout": Layout = IamfOption.Layout(value); return true;
            case "flags": Flags = IamfOption.Flags(value, "recon_gain"); return true;
            case "output_gain_flags": OutputGainFlags = IamfOption.Flags(value, "TFR", "TFL", "BR", "BL", "FR", "FL"); return true;
            case "output_gain": OutputGain = IamfOption.Ratio(key, value, 128); return true;
            case "ambisonics_mode": AmbisonicsMode = IamfOption.Choice(key, value, 0, "mono", "projection"); return true;
            case "demixing_matrix": DemixingMatrix = value.Length == 0 ? [] : Array.ConvertAll(value.Split('|'), v => IamfOption.Ratio("demixing_matrix", v, 1)); return true;
            default: return false;
        }
    }
}

/// <summary>AVIAMFAudioElement.</summary>
public sealed class IamfAudioElement
{
    public List<IamfLayer> Layers { get; } = [];
    public IamfParam? Demixing, ReconGain;
    /// <summary>0 channels, 1 scene.</summary>
    public int Type;
    public uint DefaultW;

    internal bool Set(string key, string value)
    {
        if (key == "audio_element_type") Type = IamfOption.Choice(key, value, 0, "channel", "scene");
        else if (key == "default_w") DefaultW = IamfOption.UInt(key, value, 0, 10);
        else return false;
        return true;
    }
}

/// <summary>AVIAMFSubmixElement.</summary>
public sealed class IamfSubmixElement
{
    public uint AudioElementId;
    public IamfParam? Config;
    public Rational DefaultMixGain = new(0, 1);
    /// <summary>0 stereo, 1 binaural.</summary>
    public int HeadphonesMode;
    public Dictionary<string, string> Annotations = new(StringComparer.OrdinalIgnoreCase);

    internal bool Set(string key, string value)
    {
        switch (key)
        {
            case "headphones_rendering_mode": HeadphonesMode = IamfOption.Choice(key, value, 0, "stereo", "binaural"); return true;
            case "default_mix_gain": DefaultMixGain = IamfOption.Ratio(key, value, 128); return true;
            case "annotations": Annotations = IamfOption.Annotations(value); return true;
            default: return Config?.Set(key, value) == true;
        }
    }
}

/// <summary>AVIAMFSubmixLayout.</summary>
public sealed class IamfSubmixLayout
{
    public const int Loudspeakers = 2, Binaural = 3;
    public int Type = Loudspeakers;
    public ChannelLayout SoundSystem;
    public Rational IntegratedLoudness = new(0, 1), DigitalPeak = new(0, 1), TruePeak = new(0, 1), DialogueLoudness = new(0, 1), AlbumLoudness = new(0, 1);

    internal bool Set(string key, string value)
    {
        switch (key)
        {
            case "layout_type": Type = IamfOption.Choice(key, value, Loudspeakers, "loudspeakers", "binaural"); return true;
            case "sound_system": SoundSystem = IamfOption.Layout(value); return true;
            case "integrated_loudness": IntegratedLoudness = IamfOption.Ratio(key, value, 128); return true;
            case "digital_peak": DigitalPeak = IamfOption.Ratio(key, value, 128); return true;
            case "true_peak": TruePeak = IamfOption.Ratio(key, value, 128); return true;
            case "dialog_anchored_loudness": DialogueLoudness = IamfOption.Ratio(key, value, 128); return true;
            case "album_anchored_loudness": AlbumLoudness = IamfOption.Ratio(key, value, 128); return true;
            default: return false;
        }
    }
}

/// <summary>AVIAMFSubmix.</summary>
public sealed class IamfSubmix
{
    public List<IamfSubmixElement> Elements { get; } = [];
    public List<IamfSubmixLayout> Layouts { get; } = [];
    public IamfParam? Output;
    public Rational DefaultMixGain = new(0, 1);

    internal bool Set(string key, string value)
    {
        if (key != "default_mix_gain") return Output?.Set(key, value) == true;
        DefaultMixGain = IamfOption.Ratio(key, value, 128);
        return true;
    }
}

/// <summary>AVIAMFMixPresentation.</summary>
public sealed class IamfMixPresentation
{
    public List<IamfSubmix> Submixes { get; } = [];
    public Dictionary<string, string> Annotations = new(StringComparer.OrdinalIgnoreCase);

    internal bool Set(string key, string value)
    {
        if (key != "annotations") return false;
        Annotations = IamfOption.Annotations(value);
        return true;
    }
}

/// <summary>Values of AVOption strings.</summary>
internal static class IamfOption
{
    public static double Number(string key, string s, double min, double max)
    {
        double v = ParseUtils.Number(s);
        return v >= min && v <= max ? v : throw SharpFFException.InvalidArgument($"Value {v} for parameter '{key}' out of range [{min} - {max}]");
    }

    public static uint UInt(string key, string s, uint min = 0, uint max = uint.MaxValue) => (uint)Number(key, s, min, max);

    public static Rational Ratio(string key, string s, int limit)
    {
        int split = s.AsSpan().IndexOfAny('/', ':');
        Rational r;
        if (split > 0 && int.TryParse(s.AsSpan(0, split), out int num) && int.TryParse(s.AsSpan(split + 1), out int den)) r = new(num, den);
        else
        {
            double v = ParseUtils.Number(s);
            r = v == (int)v ? new((int)v, 1) : Rational.FromDouble(v, 1 << 24);
        }
        double d = r.ToDouble();
        return d >= (key == "control_point_relative_time" ? 0 : -limit) && d <= limit ? r : throw SharpFFException.InvalidArgument($"Value {d} for parameter '{key}' out of range [{-limit} - {limit}]");
    }

    public static int Choice(string key, string s, int first, params ReadOnlySpan<string> names)
    {
        int i = names.IndexOf(s);
        return i >= 0 ? first + i : (int)Number(key, s, first, first + names.Length - 1);
    }

    /// <summary>The name at position n stands for bit n.</summary>
    public static uint Flags(string s, params ReadOnlySpan<string> names)
    {
        uint r = 0;
        for (int p = 0; p < s.Length;)
        {
            bool minus = s[p] == '-';
            if (s[p] is '+' or '-') p++;
            int end = s.AsSpan(p).IndexOfAny('+', '-');
            string name = end < 0 ? s[p..] : s.Substring(p, end);
            p += name.Length;
            int i = names.IndexOf(name);
            uint bit = i >= 0 ? 1u << i : (uint)Number("flags", name, 0, (1u << names.Length) - 1);
            r = minus ? r & ~bit : r | bit;
        }
        return r;
    }

    public static ChannelLayout Layout(string s) => ChannelLayout.TryParse(s, out var l) ? l : throw SharpFFException.InvalidArgument($"Unable to parse \"{s}\" as channel layout");

    public static Dictionary<string, string> Annotations(string s)
    {
        var r = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in OptionText.Dictionary(s)) r[k] = v;
        return r;
    }
}
