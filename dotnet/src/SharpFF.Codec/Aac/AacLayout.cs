// Port of the channel order handling of libavcodec/aac/aacdec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Aac;

internal enum ChannelPosition : byte { Off, Front, Side, Back, Lfe, Coupling }

/// <summary>One entry of a layout map: element type, element id and position.</summary>
internal record struct LayoutTag(ElementType Type, byte Id, ChannelPosition Position);

internal static class AacLayout
{
    private record struct Element(ulong AvPosition, LayoutTag Tag);
    private static readonly ulong s_22point2;

    static AacLayout()
    {
        ChannelLayout.TryParse("22.2", out var l);
        s_22point2 = l.Mask;
    }

    /// <summary>ff_aac_set_default_channel_config; returns the number of tags or -1.</summary>
    public static int DefaultConfig(Span<LayoutTag> map, int channelConfig, bool strict)
    {
        if (channelConfig is < 1 or > 14 or > 7 and < 11) return -1;
        int tags = AacTables.TagsPerConfig[channelConfig];
        for (int i = 0; i < tags; i++) map[i] = DefaultTag(channelConfig, i);
        // AAC specifies 7.1(wide) for 8-channel streams, but encoders use this configuration for 7.1: assume that was intended.
        if (channelConfig == 7 && !strict) map[2].Position = ChannelPosition.Back;
        return tags;
    }

    public static LayoutTag DefaultTag(int channelConfig, int i)
    {
        var e = AacTables.ChannelLayoutMap.Slice((channelConfig - 1) * 48 + i * 3, 3);
        return new((ElementType)e[0], e[1], (ChannelPosition)e[2]);
    }

    public static int CountChannels(ReadOnlySpan<LayoutTag> map)
    {
        int sum = 0;
        foreach (var t in map)
            if (t.Position is not (ChannelPosition.Off or ChannelPosition.Coupling)) sum += t.Type == ElementType.Cpe ? 2 : 1;
        return sum;
    }

    private static int CountPaired(ReadOnlySpan<LayoutTag> map, ChannelPosition pos, int current)
    {
        int count = 0;
        bool firstCpe = false, parity = false;
        for (int i = current; i < map.Length && map[i].Position == pos; i++)
        {
            if (map[i].Type == ElementType.Cpe)
            {
                if (parity)
                {
                    if (pos != ChannelPosition.Front || firstCpe) return -1;
                    parity = false;
                }
                count += 2;
                firstCpe = true;
            }
            else
            {
                count++;
                parity ^= pos != ChannelPosition.Lfe;
            }
        }
        return parity && pos == ChannelPosition.Front && firstCpe ? -1 : count;
    }

    /// <summary>assign_channels: false when no order can be derived.</summary>
    private static bool Assign(Span<Element> e, ReadOnlySpan<LayoutTag> map, ref ulong layout, int layer, ChannelPosition pos, ref int current)
    {
        int i = current, count = CountPaired(map, pos, i), j;
        if (count is < 0 or > 5) return true;
        var channels = AacTables.ChannelMap.Slice((layer * 4 + (int)pos - 1) * 6, 6);
        if (pos == ChannelPosition.Lfe)
        {
            for (j = 0; count > 0; count--, j++)
                if (!Single(e, map, ref layout, channels[j], ref i)) return false;
            current = i;
            return true;
        }
        if ((count & 1) != 0 && channels[0] != ChannelLayout.ChanUnused)
        {
            if (!Single(e, map, ref layout, channels[0], ref i)) return false;
            count--;
        }
        j = pos != ChannelPosition.Side && count <= 3 ? 3 : 1;
        for (; count >= 2; count -= 2, j += 2)
        {
            if (channels[j] == ChannelLayout.ChanNone || channels[j + 1] == ChannelLayout.ChanNone) return false;
            ulong left = 1UL << channels[j], right = 1UL << channels[j + 1];
            if (map[i].Type == ElementType.Cpe) e[i] = new(left | right, map[i] with { Position = pos });
            else
            {
                e[i] = new(left, new(ElementType.Sce, map[i].Id, pos));
                i++;
                e[i] = new(right, new(ElementType.Sce, i < map.Length ? map[i].Id : (byte)0, pos));
            }
            layout |= left | right;
            i++;
        }
        if (count != 0 && !Single(e, map, ref layout, channels[5], ref i)) return false;
        current = i;
        return true;

        static bool Single(Span<Element> e, ReadOnlySpan<LayoutTag> map, ref ulong layout, int channel, ref int i)
        {
            if (channel is ChannelLayout.ChanNone or ChannelLayout.ChanUnused || i >= map.Length) return false;
            ulong bit = 1UL << channel;
            e[i] = new(bit, map[i]);
            layout |= bit;
            i++;
            return true;
        }
    }

    /// <summary>sniff_channel_order: reorders the map to the native channel order; returns the layout mask, or 0.</summary>
    public static ulong Sniff(Span<LayoutTag> map)
    {
        Span<Element> e = stackalloc Element[map.Length + 1];
        ulong layout = 0;
        int i = 0, n;
        for (n = 0; n < 3 && i < map.Length; n++)
            if (!Assign(e, map, ref layout, n, ChannelPosition.Front, ref i) || !Assign(e, map, ref layout, n, ChannelPosition.Side, ref i) ||
                !Assign(e, map, ref layout, n, ChannelPosition.Back, ref i) || !Assign(e, map, ref layout, n, ChannelPosition.Lfe, ref i)) return 0;
        int total = Math.Min(i, map.Length);
        if (layout == s_22point2 && total >= 13)
        {
            ReadOnlySpan<byte> swaps = [2, 0, 2, 1, 6, 2, 4, 3, 6, 4, 7, 6, 9, 8, 11, 10, 12, 11];
            for (int k = 0; k < swaps.Length; k += 2) (e[swaps[k]], e[swaps[k + 1]]) = (e[swaps[k + 1]], e[swaps[k]]);
        }
        else
        {
            // stable sort by channel position
            for (n = total; n > 0;)
            {
                int next = 0;
                for (i = 1; i < n; i++)
                    if (e[i - 1].AvPosition > e[i].AvPosition)
                    {
                        (e[i - 1], e[i]) = (e[i], e[i - 1]);
                        next = i;
                    }
                n = next;
            }
        }
        for (i = 0; i < total; i++) map[i] = e[i].Tag;
        return layout;
    }

    /// <summary>aac_layout_changed.</summary>
    public static bool Changed(ReadOnlySpan<LayoutTag> old, ReadOnlySpan<LayoutTag> next, bool codedOrder)
    {
        if (old.Length != next.Length) return true;
        Span<LayoutTag> a = stackalloc LayoutTag[old.Length], b = stackalloc LayoutTag[old.Length];
        old.CopyTo(a);
        next.CopyTo(b);
        if (!codedOrder)
        {
            Sniff(a);
            Sniff(b);
        }
        // A unique SCE, CPE or LFE maps to element 0 of its type: only compare the tags of repeated types.
        Span<int> count = stackalloc int[8];
        count.Clear();
        foreach (var t in a) count[(int)t.Type]++;
        for (int i = 0; i < a.Length; i++)
            if (a[i].Type == b[i].Type && count[(int)a[i].Type] == 1 && (a[i].Type is ElementType.Sce or ElementType.Cpe or ElementType.Lfe)) a[i].Id = b[i].Id;
        return !a.SequenceEqual(b);
    }

    private static void ReadChannelMap(scoped Span<LayoutTag> map, ChannelPosition position, ref BitReader br)
    {
        foreach (ref var t in map)
        {
            var type = ElementType.Lfe;
            if (position == ChannelPosition.Coupling)
            {
                br.Skip(1);
                type = ElementType.Cce;
            }
            else if (position != ChannelPosition.Lfe) type = (ElementType)br.ReadBit1();
            t = new(type, (byte)br.Read(4), position);
        }
    }

    /// <summary>decode_pce: program configuration element; returns the number of tags.</summary>
    public static int ReadProgramConfig(in Mpeg4AudioConfig m4, scoped Span<LayoutTag> map, ref BitReader br, int alignReference)
    {
        br.Skip(2); // object type
        int index = (int)br.Read(4);
        if (m4.SamplingIndex != index) Log.Warn($"Sample rate index ({index}) in program config element does not match the sample rate index ({m4.SamplingIndex}) configured by the container.");
        int front = (int)br.Read(4), side = (int)br.Read(4), back = (int)br.Read(4), lfe = (int)br.Read(2), assoc = (int)br.Read(3), cc = (int)br.Read(4);
        if (br.ReadBit()) br.Skip(4); // mono_mixdown_tag
        if (br.ReadBit()) br.Skip(4); // stereo_mixdown_tag
        if (br.ReadBit()) br.Skip(3); // mixdown_coeff_index and pseudo_surround
        if (br.BitsLeft < 5 * (front + side + back + cc) + 4 * (lfe + assoc + cc)) throw SharpFFException.InvalidData("program configuration element is too long");
        int tags = 0;
        Add(map, ref br, front, ChannelPosition.Front);
        Add(map, ref br, side, ChannelPosition.Side);
        Add(map, ref br, back, ChannelPosition.Back);
        Add(map, ref br, lfe, ChannelPosition.Lfe);
        br.Skip(4 * assoc);
        Add(map, ref br, cc, ChannelPosition.Coupling);
        br.Skip(alignReference - br.Position & 7);

        int comment = (int)br.Read(8) * 8;
        if (br.BitsLeft < comment) throw SharpFFException.InvalidData("program configuration element is too long");
        int heights = front + side + back;
        if (comment >= 16 + heights * 2 && br.Peek(8) == 0xAC)
        {   // height extension: 0 = base, 1 = top, 2 = bottom
            br.Skip(8);
            Span<byte> height = stackalloc byte[heights];
            bool invalid = false;
            foreach (ref byte h in height)
            {
                h = (byte)br.Read(2);
                invalid |= h > 2;
            }
            if (!invalid)
            {
                Span<LayoutTag> old = stackalloc LayoutTag[tags];
                map[..tags].CopyTo(old);
                int n = 0;
                for (int layer = 0; layer < 3; layer++)
                {
                    for (int i = 0; i < heights; i++)
                        if (height[i] == layer) map[n++] = old[i];
                    if (layer != 0) continue;
                    // LFE and CC elements belong to the base layer
                    for (int i = heights; i < tags; i++) map[n++] = old[i];
                }
            }
            comment -= 8 + heights * 2;
        }
        br.Skip(comment);
        return tags;

        void Add(scoped Span<LayoutTag> map, ref BitReader br, int count, ChannelPosition position)
        {
            ReadChannelMap(map.Slice(tags, count), position, ref br);
            tags += count;
        }
    }
}
