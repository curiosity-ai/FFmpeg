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
    /// <summary>The labels of the channels of a custom layout ("FL@name"), if any.</summary>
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
        if (name.StartsWith("AMBI", StringComparison.Ordinal)) return Number(name.AsSpan(4), 0, out _) is >= 0 and <= ChanAmbisonicEnd - ChanAmbisonicBase and var a ? ChanAmbisonicBase + a : ChanNone;
        for (int i = 0; i < s_channels.Length; i++) if (s_channels[i].Name == name) return i;
        if (name.StartsWith("USR", StringComparison.Ordinal)) return Number(name.AsSpan(3), 0, out int used) is >= 0 and var u && used == name.Length - 3 ? u : ChanNone;
        return name switch { "UNSD" => ChanUnused, "UNK" => ChanUnknown, _ => ChanNone };
    }

    /// <summary>av_channel_layout_index_from_string: a channel by its name, its label or both ("FL@label"); -1 if absent.</summary>
    public int IndexOf(string name)
    {
        int at = name.IndexOf('@');
        if (Order == ChannelOrder.Custom && at >= 0)
        {
            string id = name[..Math.Min(at, 15)], label = name[(at + 1)..];
            int ch = ChannelFromName(id);
            if (ch == ChanNone && id.Length > 0) return -1;
            for (int i = 0; _names is not null && label.Length > 0 && i < Channels; i++) if (_names[i] == label && (ch == ChanNone || ch == _map![i])) return i;
        }
        return ChannelFromName(name) is >= 0 and var c ? IndexOf(c) : -1;
    }

    /// <summary>strtol with an int result; radix 0 as in C.</summary>
    private static int Number(ReadOnlySpan<char> s, int radix, out int used)
    {
        Span<byte> b = stackalloc byte[32];
        int n = 0;
        while (n < s.Length && n < b.Length && s[n] < 128) b[n] = (byte)s[n++];
        var t = b[..n];
        if (radix == 0) radix = Radix(t);
        return (int)CScan.Strtol(t, radix, out used);
    }

    private static int Radix(ReadOnlySpan<byte> s)
    {
        s = s.TrimStart(" \t\n\v\f\r+-"u8);
        return s.Length == 0 || s[0] != '0' ? 10 : s.Length > 2 && (s[1] | 0x20) == 'x' && char.IsAsciiHexDigit((char)s[2]) ? 16 : 8;
    }

    /// <summary>The simplest layout with these channels: av_channel_layout_retype(AV_CHANNEL_LAYOUT_RETYPE_FLAG_CANONICAL) of a custom one.</summary>
    public static ChannelLayout Canonical(params int[] ids) => Canonical(ids, null);

    private static ChannelLayout Canonical(int[] ids, string[]? names)
    {
        if (names is not null) return new(ChannelOrder.Custom, ids.Length, 0, ids, names);
        if (!ids.AsSpan().ContainsAnyExcept(ChanUnknown)) return Unspecified(ids.Length);
        if (MaskOf(ids) is { } m) return FromMask(m);
        int order = AmbisonicOrder(ids);
        return order >= 0 && ((order + 1) * (order + 1) == ids.Length ? 0 : MaskOf(ids.AsSpan((order + 1) * (order + 1)))) is { } extra ? Ambisonic(order, extra) : Custom(ids);
    }

    /// <summary>The mask of channels in native order, else null.</summary>
    private static ulong? MaskOf(ReadOnlySpan<int> ids)
    {
        ulong mask = 0;
        int previous = -1;
        foreach (int id in ids)
        {
            if (id <= previous || id >= 63) return null;
            mask |= 1UL << id;
            previous = id;
        }
        return mask;
    }

    /// <summary>av_channel_layout_ambisonic_order of a custom layout; -1 if it is none.</summary>
    private static int AmbisonicOrder(ReadOnlySpan<int> ids)
    {
        int n = 0;
        while (n < ids.Length && ids[n] == ChanAmbisonicBase + n) n++;
        foreach (int id in ids[n..]) if (id is >= ChanAmbisonicBase and <= ChanAmbisonicEnd) return -1;
        int order = (int)Math.Sqrt(n) - 1;
        return n > 0 && (order + 1) * (order + 1) == n ? order : -1;
    }

    /// <summary>parse_channel_list: "FL+FR" or "FL@label+FR".</summary>
    private static bool TryParseList(string s, out ChannelLayout layout)
    {
        layout = default;
        var parts = s.Split('+');
        if (parts[^1].Length == 0) parts = parts[..^1];
        if (parts.Length == 0) return false;
        var ids = new int[parts.Length];
        string[]? names = null;
        for (int i = 0; i < parts.Length; i++)
        {
            string name = parts[i].Trim(), label = "";
            if (name.IndexOf('@') is > 0 and var at) (name, label) = (name[..at].TrimEnd(), name[(at + 1)..].TrimStart());
            if ((ids[i] = ChannelFromName(name)) == ChanNone) return false;
            if (label.Length == 0) continue;
            if (names is null)
            {
                names = new string[parts.Length];
                Array.Fill(names, "");
            }
            names[i] = label[..Math.Min(label.Length, 15)];
        }
        layout = Canonical(ids, names);
        return true;
    }

    private static bool TryParseAmbisonic(string s, out ChannelLayout layout)
    {
        layout = default;
        int order = Number(s.AsSpan(10), 0, out int used);
        if (order is < 0 or > 46339) return false;
        string rest = s[(10 + used)..];
        if (rest.Length == 0)
        {
            layout = Ambisonic(order);
            return true;
        }
        if (rest[0] != '+' || !TryParse(rest[1..], out var extra)) return false;
        if (extra.Order == ChannelOrder.Native)
        {
            layout = Ambisonic(order, extra.Mask);
            return true;
        }
        int n = (order + 1) * (order + 1);
        if (extra.Channels > 65536 || n > 65536) return false;
        var ids = new int[n + extra.Channels];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = i < n ? ChanAmbisonicBase + i : extra.ChannelAt(i - n);
            if (i >= n && ids[i] is >= ChanAmbisonicBase and <= ChanAmbisonicEnd) return false;
        }
        string[]? names = null;
        if (extra._names is not null)
        {
            names = new string[ids.Length];
            names.AsSpan(0, n).Fill("");
            extra._names.CopyTo(names, n);
        }
        layout = new(ChannelOrder.Custom, ids.Length, 0, ids, names);
        return true;
    }

    /// <summary>av_channel_layout_from_string (names, "FL+FR", "0x3", "6c", "6 channels", "ambisonic N[+layout]").</summary>
    public static bool TryParse(string s, out ChannelLayout layout)
    {
        foreach (var (name, _, mask) in s_standard)
            if (name == s) { layout = FromMask(mask); return true; }
        if (s.StartsWith("ambisonic ", StringComparison.Ordinal)) return TryParseAmbisonic(s, out layout);
        // "2 channels (FC+LFE)", as Describe writes it
        int channels = Number(s, 10, out int used), open = s.IndexOf(" channels (", StringComparison.Ordinal);
        if (used > 0 && open == used)
        {
            int close = s.IndexOf(')');
            if (TryParseList(close < 0 ? s[(open + 11)..] : s[(open + 11)..close], out layout)) return channels == layout.Channels && close == s.Length - 1;
        }
        else if (TryParseList(s, out layout)) return true;
        layout = default;
        string end = s[used..];
        if (used > 0 && Mask64(s) is > 0 and var m) { layout = FromMask(m); return true; }
        if (channels <= 0) return false;
        if (end == "c") layout = Default(channels);
        if (layout.Order == ChannelOrder.Native && layout.Channels > 0) return true;
        layout = end is "C" or " channels" ? Unspecified(channels) : default;
        return layout.Channels > 0;
    }

    /// <summary>A channel mask in decimal, hexadecimal or octal notation, else 0.</summary>
    private static ulong Mask64(string s)
    {
        s = s.TrimStart(' ', '\t', '\n', '\v', '\f', '\r');
        if (s.StartsWith('+')) s = s[1..];
        if (s.Length == 0 || !char.IsAsciiDigit(s[0])) return 0;
        uint radix = s[0] != '0' ? 10u : s.Length > 1 && s[1] is 'x' or 'X' ? 16u : 8u;
        ulong v = 0;
        foreach (char c in s.AsSpan(radix == 16 ? 2 : 0))
        {
            if (!char.IsAsciiHexDigit(c) || Convert.ToUInt32(c.ToString(), 16) is var d && d >= radix || v > (ulong.MaxValue - d) / radix) return 0;
            v = v * radix + d;
        }
        return v;
    }

    /// <summary>av_channel_layout_describe.</summary>
    public string Describe()
    {
        switch (Order)
        {
            case ChannelOrder.Native:
                foreach (var (name, _, mask) in s_standard) if (mask == Mask) return name;
                break;
            case ChannelOrder.Custom:
                int known = AmbisonicOrder(_map) + 1;
                if (known * known == Channels) return $"ambisonic {known - 1}";
                if (known > 0) return $"ambisonic {known - 1}+{new ChannelLayout(ChannelOrder.Custom, Channels - known * known, 0, _map![(known * known)..], _names?[(known * known)..]).Describe()}";
                if (_names is null && MaskOf(_map) is > 0 and var m) return FromMask(m).Describe();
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
            if (_names is not null && _names[i].Length > 0) sb.Append('@').Append(_names[i]);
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
