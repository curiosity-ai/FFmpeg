// Port of libavutil/channel_layout.{c,h} (LGPL-2.1-or-later). Tables: ChannelLayout.g.cs.
using System.Numerics;
using System.Text;

namespace SharpFF.Util;

public enum ChannelOrder { Unspecified, Native, Custom, Ambisonic }

/// <summary>AVChannelLayout. Channels are AVChannel ids (0..63 native bits, 0x400+ ambisonic).</summary>
public readonly partial struct ChannelLayout : IEquatable<ChannelLayout>
{
    public const int ChanNone = -1, ChanUnused = 0x200, ChanUnknown = 0x300, ChanAmbisonicBase = 0x400, ChanAmbisonicEnd = 0x7ff;
    private readonly int[]? _map;

    public ChannelOrder Order { get; }
    public int Channels { get; }
    /// <summary>Channel mask (native) or mask of the non-diegetic channels (ambisonic).</summary>
    public ulong Mask { get; }
    public ReadOnlySpan<int> Map => _map;

    private ChannelLayout(ChannelOrder order, int channels, ulong mask, int[]? map = null) =>
        (Order, Channels, Mask, _map) = (order, channels, mask, map);

    public static readonly ChannelLayout Mono = FromMask(0x4);
    public static readonly ChannelLayout Stereo = FromMask(0x3);

    public static ChannelLayout FromMask(ulong mask) => new(ChannelOrder.Native, BitOperations.PopCount(mask), mask);
    public static ChannelLayout Unspecified(int channels) => new(ChannelOrder.Unspecified, channels, 0);
    public static ChannelLayout Custom(params int[] map) => new(ChannelOrder.Custom, map.Length, 0, map);
    public static ChannelLayout Ambisonic(int order, ulong extraMask = 0) =>
        new(ChannelOrder.Ambisonic, (order + 1) * (order + 1) + BitOperations.PopCount(extraMask), extraMask);

    /// <summary>av_channel_layout_default.</summary>
    public static ChannelLayout Default(int channels)
    {
        foreach (var (_, n, mask) in s_standard)
            if (n == channels) return FromMask(mask);
        return Unspecified(channels);
    }

    /// <summary>All standard native layouts in C table order.</summary>
    public static IEnumerable<(string Name, ChannelLayout Layout)> Standard => s_standard.Select(static e => (e.Name, FromMask(e.Mask)));

    /// <summary>av_channel_layout_channel_from_index.</summary>
    public int ChannelAt(int idx)
    {
        if ((uint)idx >= (uint)Channels) return ChanNone;
        switch (Order)
        {
            case ChannelOrder.Custom: return _map![idx];
            case ChannelOrder.Ambisonic:
                int ambi = Channels - BitOperations.PopCount(Mask);
                if (idx < ambi) return ChanAmbisonicBase + idx;
                idx -= ambi;
                break;
            case ChannelOrder.Unspecified: return ChanNone;
        }
        ulong m = Mask;
        while (idx-- > 0) m &= m - 1;
        return m == 0 ? ChanNone : BitOperations.TrailingZeroCount(m);
    }

    /// <summary>av_channel_layout_index_from_channel; -1 if absent.</summary>
    public int IndexOf(int channel)
    {
        switch (Order)
        {
            case ChannelOrder.Custom: return Array.IndexOf(_map!, channel);
            case ChannelOrder.Native or ChannelOrder.Ambisonic:
                int ambi = Channels - BitOperations.PopCount(Mask);
                if (Order == ChannelOrder.Ambisonic && channel >= ChanAmbisonicBase)
                    return channel - ChanAmbisonicBase < ambi ? channel - ChanAmbisonicBase : -1;
                if ((uint)channel > 63 || (Mask & 1UL << channel) == 0) return -1;
                return BitOperations.PopCount(Mask & ((1UL << channel) - 1)) + ambi;
            default: return -1;
        }
    }

    /// <summary>av_channel_name.</summary>
    public static string ChannelName(int ch) => ch switch
    {
        >= ChanAmbisonicBase and <= ChanAmbisonicEnd => $"AMBI{ch - ChanAmbisonicBase}",
        ChanNone => "NONE", ChanUnused => "UNSD", ChanUnknown => "UNK",
        _ => (uint)ch < 64 && s_channels[ch].Name is { } n ? n : $"USR{ch}",
    };

    /// <summary>av_channel_from_string; -1 when unknown.</summary>
    public static int ChannelFromName(string name)
    {
        for (int i = 0; i < s_channels.Length; i++) if (s_channels[i].Name == name) return i;
        if (name.StartsWith("AMBI") && int.TryParse(name.AsSpan(4), out int a) && a is >= 0 and <= ChanAmbisonicEnd - ChanAmbisonicBase) return ChanAmbisonicBase + a;
        if (name.StartsWith("USR") && int.TryParse(name.AsSpan(3), out int u) && u >= 0) return u;
        return name switch { "UNSD" => ChanUnused, "UNK" => ChanUnknown, _ => ChanNone };
    }

    /// <summary>av_channel_layout_from_string (names, "FL+FR", "0x3", "6c", "6 channels", "ambisonic N[+layout]").</summary>
    public static bool TryParse(string s, out ChannelLayout layout)
    {
        foreach (var (name, _, mask) in s_standard)
            if (name == s) { layout = FromMask(mask); return true; }
        layout = default;
        if (s.StartsWith("ambisonic "))
        {
            var rest = s.AsSpan(10);
            int plus = rest.IndexOf('+');
            if (!int.TryParse(plus < 0 ? rest : rest[..plus], out int order) || order < 0) return false;
            ulong extra = 0;
            if (plus >= 0)
            {
                if (!TryParse(rest[(plus + 1)..].ToString(), out var e) || e.Order != ChannelOrder.Native) return false;
                extra = e.Mask;
            }
            layout = Ambisonic(order, extra);
            return true;
        }
        // "2 channels (FC+LFE)", as Describe writes it
        string list = s;
        int count = -1, open = s.IndexOf(" channels (", StringComparison.Ordinal);
        if (open > 0 && s.EndsWith(')') && int.TryParse(s.AsSpan(0, open), out int named)) (count, list) = (named, s[(open + 11)..^1]);
        var parts = list.Split('+');
        var ids = Array.ConvertAll(parts, ChannelFromName);
        if (!ids.Contains(ChanNone))
        {
            if (count >= 0 && count != ids.Length) return false;
            ulong mask = 0;
            bool ordered = true;
            int prev = -1;
            foreach (int id in ids)
            {
                if (id <= prev || id > 63) { ordered = false; break; }
                mask |= 1UL << id;
                prev = id;
            }
            layout = ordered ? FromMask(mask) : Custom(ids);
            return true;
        }
        if (s.StartsWith("0x") && ulong.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out ulong hm) && hm != 0) { layout = FromMask(hm); return true; }
        if (ulong.TryParse(s, out ulong dm) && dm != 0) { layout = FromMask(dm); return true; }
        if (s.EndsWith(" channels") && int.TryParse(s.AsSpan(0, s.Length - 9), out int n) && n > 0) { layout = Unspecified(n); return true; }
        if (s.EndsWith('C') && int.TryParse(s.AsSpan(0, s.Length - 1), out n) && n > 0) { layout = Unspecified(n); return true; }
        if (s.EndsWith('c') && int.TryParse(s.AsSpan(0, s.Length - 1), out n) && n > 0) { layout = Default(n); return true; }
        return false;
    }

    /// <summary>av_channel_layout_describe.</summary>
    public string Describe()
    {
        switch (Order)
        {
            case ChannelOrder.Native:
                foreach (var (name, _, mask) in s_standard) if (mask == Mask) return name;
                break;
            case ChannelOrder.Unspecified: return $"{Channels} channels";
            case ChannelOrder.Ambisonic:
                int ambi = Channels - BitOperations.PopCount(Mask);
                int order = (int)Math.Sqrt(ambi) - 1;
                return Mask == 0 ? $"ambisonic {order}" : $"ambisonic {order}+{FromMask(Mask).Describe()}";
        }
        var sb = new StringBuilder();
        sb.Append(Channels).Append(" channels (");
        for (int i = 0; i < Channels; i++)
        {
            if (i > 0) sb.Append('+');
            sb.Append(ChannelName(ChannelAt(i)));
        }
        return sb.Append(')').ToString();
    }

    public override string ToString() => Describe();
    public bool Equals(ChannelLayout o)
    {
        if (Channels != o.Channels) return false;
        if (Order == o.Order) return Mask == o.Mask && Map.SequenceEqual(o.Map);
        if (Order == ChannelOrder.Unspecified || o.Order == ChannelOrder.Unspecified) return false;
        for (int i = 0; i < Channels; i++) if (ChannelAt(i) != o.ChannelAt(i)) return false;
        return true;
    }
    public override bool Equals(object? obj) => obj is ChannelLayout l && Equals(l);
    public override int GetHashCode() => Channels;
    public static bool operator ==(ChannelLayout a, ChannelLayout b) => a.Equals(b);
    public static bool operator !=(ChannelLayout a, ChannelLayout b) => !a.Equals(b);
}
