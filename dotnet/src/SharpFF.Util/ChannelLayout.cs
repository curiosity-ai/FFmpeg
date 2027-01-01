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
    /// <summary>Names that a custom layout gives to its channels; null without any.</summary>
    private readonly string[]? _names;

    public ChannelOrder Order { get; }
    public int Channels { get; }
    /// <summary>Channel mask (native) or mask of the non-diegetic channels (ambisonic).</summary>
    public ulong Mask { get; }
    public ReadOnlySpan<int> Map => _map;

    private ChannelLayout(ChannelOrder order, int channels, ulong mask, int[]? map = null, string[]? names = null) =>
        (Order, Channels, Mask, _map, _names) = (order, channels, mask, map, names);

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
        if (name.StartsWith("AMBI", StringComparison.Ordinal)) return CScan.Strtol(name.AsSpan(4), out _) is var a && (int)a is >= 0 and <= ChanAmbisonicEnd - ChanAmbisonicBase ? ChanAmbisonicBase + (int)a : ChanNone;
        for (int i = 0; i < s_channels.Length; i++) if (s_channels[i].Name == name) return i;
        if (name.StartsWith("USR", StringComparison.Ordinal) && (int)CScan.Strtol(name.AsSpan(3), out int used) is var u && u >= 0 && used == name.Length - 3) return u;
        return name switch { "UNSD" => ChanUnused, "UNK" => ChanUnknown, _ => ChanNone };
    }

    /// <summary>masked_description: the mask of channels in ascending order, else -1.</summary>
    private static long MaskOf(ReadOnlySpan<int> map)
    {
        ulong mask = 0;
        foreach (int ch in map)
        {
            if (ch is < 0 or >= 63 || mask >= 1UL << ch) return -1;
            mask |= 1UL << ch;
        }
        return (long)mask;
    }

    /// <summary>av_channel_layout_ambisonic_order; -1 if the layout is not a complete one.</summary>
    private static int AmbisonicOrder(int channels)
    {
        int order = channels > 0 ? (int)Math.Sqrt(channels - 1) : -1;
        return channels > 0 && (order + 1) * (order + 1) == channels ? order : -1;
    }

    private static int AmbisonicOrder(ReadOnlySpan<int> map)
    {
        int n = 0;
        while (n < map.Length && map[n] == ChanAmbisonicBase + n) n++;
        foreach (int ch in map[n..]) if (ch is >= ChanAmbisonicBase and <= ChanAmbisonicEnd) return -1;
        return AmbisonicOrder(n);
    }

    /// <summary>av_channel_layout_retype with AV_CHANNEL_LAYOUT_RETYPE_FLAG_CANONICAL.</summary>
    private static ChannelLayout Canonical(int[] map, string[]? names)
    {
        if (names is not null) return new(ChannelOrder.Custom, map.Length, 0, map, names);
        if (!map.AsSpan().ContainsAnyExcept(ChanUnknown)) return Unspecified(map.Length);
        if (MaskOf(map) is var mask and > 0) return FromMask((ulong)mask);
        int order = AmbisonicOrder(map);
        if (order >= 0 && MaskOf(map.AsSpan((order + 1) * (order + 1))) is var extra and >= 0) return new(ChannelOrder.Ambisonic, map.Length, (ulong)extra);
        return Custom(map);
    }

    /// <summary>parse_channel_list: "FL+FR@name".</summary>
    private static bool TryParseList(string s, out ChannelLayout layout)
    {
        layout = default;
        if (s.Length == 0) return false;
        var parts = (s[^1] == '+' ? s[..^1] : s).Split('+');
        var ids = new int[parts.Length];
        string[]? names = null;
        for (int i = 0; i < parts.Length; i++)
        {
            string channel = parts[i].Trim(' ', '\t', '\n', '\r'), name = "";
            if (channel.IndexOf('@') is > 0 and var at) (channel, name) = (channel[..at].TrimEnd(), channel[(at + 1)..].TrimStart());
            if ((ids[i] = ChannelFromName(channel)) == ChanNone) return false;
            if (name.Length == 0) continue;
            if (names is null) Array.Fill(names = new string[parts.Length], "");
            names[i] = name.Length > 15 ? name[..15] : name;
        }
        layout = Canonical(ids, names);
        return true;
    }

    /// <summary>av_channel_layout_from_string (names, "FL+FR", "0x3", "6c", "6 channels", "ambisonic N[+layout]").</summary>
    public static bool TryParse(string s, out ChannelLayout layout)
    {
        foreach (var (name, _, mask) in s_standard)
            if (name == s) { layout = FromMask(mask); return true; }
        layout = default;
        if (s.StartsWith("ambisonic ", StringComparison.Ordinal))
        {
            int order = (int)CScan.Strtol(s.AsSpan(10), out int used), end = 10 + used;
            if (order < 0 || order + 1L > int.MaxValue / (order + 1L) || end < s.Length && s[end] != '+') return false;
            int ambi = (order + 1) * (order + 1);
            if (end == s.Length)
            {
                layout = Ambisonic(order);
                return true;
            }
            if (!TryParse(s[(end + 1)..], out var extra) || extra.Channels >= int.MaxValue - ambi) return false;
            if (extra.Order == ChannelOrder.Native)
            {
                layout = Ambisonic(order, extra.Mask);
                return true;
            }
            var map = new int[ambi + extra.Channels];
            for (int i = 0; i < ambi; i++) map[i] = ChanAmbisonicBase + i;
            for (int i = 0; i < extra.Channels; i++)
                if ((map[ambi + i] = extra.ChannelAt(i)) is >= ChanAmbisonicBase and <= ChanAmbisonicEnd) return false;
            string[]? names = extra._names is { } n ? [.. Enumerable.Repeat("", ambi), .. n] : null;
            layout = new(ChannelOrder.Custom, map.Length, 0, map, names);
            return true;
        }
        // "2 channels (FC+LFE)", as Describe writes it
        string list = s;
        int count = -1, open = s.IndexOf(" channels (", StringComparison.Ordinal), close = s.IndexOf(')');
        if (open > 0 && int.TryParse(s.AsSpan(0, open), out int named) && s.Length > open + 11 && s[open + 11] != ')') (count, list) = (named, s[(open + 11)..(close < 0 ? s.Length : close)]);
        if (TryParseList(list, out layout)) return count < 0 || count == layout.Channels && close == s.Length - 1;
        if (!s.Contains('-') && Mask64(s.AsSpan().TrimStart()) is > 0 and var m) { layout = FromMask(m); return true; }
        int p = 0;
        while (p < s.Length && (char.IsAsciiDigit(s[p]) || p == 0 && s[p] == '+')) p++;
        if (!int.TryParse(s.AsSpan(0, p), out int channels) || channels <= 0) return false;
        string unit = s[p..];
        if (unit == "c") layout = Default(channels);
        else if (unit is "C" or " channels") layout = Unspecified(channels);
        return unit is "C" or " channels" || unit == "c" && layout.Order == ChannelOrder.Native;

        static ulong Mask64(ReadOnlySpan<char> t)
        {
            if (t.StartsWith("+")) t = t[1..];
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return ulong.TryParse(t[2..], System.Globalization.NumberStyles.AllowHexSpecifier, null, out ulong x) ? x : 0;
            if (!t.StartsWith("0")) return ulong.TryParse(t, System.Globalization.NumberStyles.None, null, out ulong d) ? d : 0;
            ulong o = 0;
            foreach (char c in t)
            {
                if (c is < '0' or > '7' || o >> 61 != 0) return 0;
                o = o << 3 | (uint)(c - '0');
            }
            return o;
        }
    }

    /// <summary>av_channel_layout_describe.</summary>
    public string Describe()
    {
        int order = -1;
        switch (Order)
        {
            case ChannelOrder.Native:
                foreach (var (name, _, mask) in s_standard) if (mask == Mask) return name;
                break;
            case ChannelOrder.Unspecified: return $"{Channels} channels";
            case ChannelOrder.Ambisonic:
                order = AmbisonicOrder(Channels - BitOperations.PopCount(Mask));
                return Mask == 0 ? $"ambisonic {order}" : $"ambisonic {order}+{FromMask(Mask).Describe()}";
            case ChannelOrder.Custom:
                order = AmbisonicOrder(_map);
                if (order >= 0)
                {
                    int ambi = (order + 1) * (order + 1);
                    return ambi == Channels ? $"ambisonic {order}" : $"ambisonic {order}+{new ChannelLayout(ChannelOrder.Custom, Channels - ambi, 0, _map![ambi..], _names?[ambi..]).Describe()}";
                }
                if ((_names is null || _names.AsSpan().IndexOfAnyExcept("") < 0) && MaskOf(_map) is var m and > 0) return FromMask((ulong)m).Describe();
                break;
        }
        if (Channels == 0) return "0 channels";
        var sb = new StringBuilder();
        sb.Append(Channels).Append(" channels (");
        for (int i = 0; i < Channels; i++)
        {
            if (i > 0) sb.Append('+');
            sb.Append(ChannelName(ChannelAt(i)));
            if (_names?[i] is { Length: > 0 } name) sb.Append('@').Append(name);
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
