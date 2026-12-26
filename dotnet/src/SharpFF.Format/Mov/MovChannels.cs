// Port of libavformat/mov_chan.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

/// <summary>The 'chan' and 'chnl' channel layout atoms.</summary>
internal static partial class MovChannels
{
    private const uint UseDescriptions = 0, UseBitmap = 1 << 16, UnknownLayout = 0xFFFF0000;

    /// <summary>av_channel_layout_retype(AV_CHANNEL_LAYOUT_RETYPE_FLAG_CANONICAL) for a custom map.</summary>
    internal static ChannelLayout Canonical(int[] map)
    {
        if (map.Length == 0) return default;
        if (!map.AsSpan().ContainsAnyExcept(ChannelLayout.ChanUnknown)) return ChannelLayout.Unspecified(map.Length);
        if (MaskFrom(map, 0) is > 0 and var m) return ChannelLayout.FromMask((ulong)m);
        int n = 0;
        while (n < map.Length && map[n] == ChannelLayout.ChanAmbisonicBase + n) n++;
        int order = (int)Math.Sqrt(Math.Max(n - 1, 0));
        if (n > 0 && (order + 1) * (order + 1) == n && MaskFrom(map, n) is >= 0 and var extra) return ChannelLayout.Ambisonic(order, (ulong)extra);
        return ChannelLayout.Custom(map);
    }

    private static long MaskFrom(ReadOnlySpan<int> map, int start)
    {
        ulong mask = 0;
        foreach (int ch in map[start..])
        {
            if (ch is < 0 or >= 63 || mask >= 1UL << ch) return -1;
            mask |= 1UL << ch;
        }
        return (long)mask;
    }

    private static ReadOnlySpan<int> FindMap(uint tag, ReadOnlySpan<int> map)
    {
        for (int i = 0; i < map.Length; i += 1 + (map[i] & 0xffff))
            if ((uint)map[i] == tag) return map.Slice(i + 1, map[i] & 0xffff);
        return default;
    }

    private static void Apply(ref ChannelLayout layout, uint tag, ulong omitted, ReadOnlySpan<int> table)
    {
        var map = FindMap(tag, table);
        if (map.IsEmpty) return;
        if (omitted >> map.Length != 0 || layout.Channels <= 0) throw SharpFFException.InvalidData("invalid omitted channel map");
        var ids = new int[layout.Channels];
        Array.Fill(ids, ChannelLayout.ChanUnknown);
        for (int i = 0, idx = 0; i < map.Length && idx < ids.Length; i++, omitted >>= 1)
            if ((omitted & 1) == 0) ids[idx++] = map[i] != ChannelLayout.ChanNone ? map[i] : ChannelLayout.ChanUnknown;
        layout = Canonical(ids);
    }

    private static int ChannelId(uint label) => label switch
    {
        0 => ChannelLayout.ChanUnused,
        <= 18 => (int)label - 1,
        35 => 31, 36 => 32, 37 => 35, 38 => 29, 39 => 30,
        _ => ChannelLayout.ChanUnknown,
    };

    private static uint Label(int ch) => ch switch
    {
        < 0 => 0,
        <= 17 => (uint)ch + 1,
        31 => 35, 32 => 36, 35 => 37, 29 => 38, 30 => 39,
        _ => 0,
    };

    private static bool Matches(in ChannelLayout layout, uint tag, ReadOnlySpan<int> table)
    {
        if ((tag & 0xffff) != layout.Channels) return false;
        var map = FindMap(tag, table);
        if (map.IsEmpty) return false;
        for (int i = 0; i < map.Length; i++) if (layout.ChannelAt(i) != map[i]) return false;
        return true;
    }

    /// <summary>ff_mov_get_channel_layout_tag; false when the layout cannot be stored.</summary>
    internal static bool GetLayoutTag(CodecParameters par, out uint tag, out uint bitmap, out uint[] descriptions)
    {
        bool wav = false;
        ReadOnlySpan<uint> layouts;
        switch (par.CodecId)
        {
            case CodecId.Aac: layouts = AacLayouts; break;
            case CodecId.Ac3: layouts = Ac3Layouts; break;
            case CodecId.Alac: layouts = AlacLayouts; break;
            case CodecId.Adpcm_ima_qt or CodecId.Mace3 or CodecId.Mace6 or CodecId.Pcm_alaw or CodecId.Pcm_mulaw or CodecId.Pcm_f32be or CodecId.Pcm_f32le
                or CodecId.Pcm_f64be or CodecId.Pcm_f64le or CodecId.Pcm_s16be or CodecId.Pcm_s16le or CodecId.Pcm_s24be or CodecId.Pcm_s24le
                or CodecId.Pcm_s32be or CodecId.Pcm_s32le or CodecId.Pcm_s8 or CodecId.Pcm_u8 or CodecId.Speex:
                layouts = WavLayouts; wav = true; break;
            default: layouts = default; break;
        }
        (tag, bitmap, descriptions) = (0, 0, []);
        foreach (uint t in layouts) if (Matches(par.ChannelLayout, t, LayoutMap)) { tag = t; break; }
        if (tag != 0) return true;
        if (par.ChannelLayout.Order == ChannelOrder.Native)
        {
            if (!wav) { tag = UnknownLayout; return true; } // the bitstream order is not the native one
            if (par.ChannelLayout.Mask < 0x40000)
            {
                tag = UseBitmap;
                bitmap = (uint)par.ChannelLayout.Mask;
                return true;
            }
        }
        else if (par.ChannelLayout.Order == ChannelOrder.Unspecified) return false;
        var d = new uint[par.ChannelLayout.Channels];
        for (int i = 0; i < d.Length; i++) if ((d[i] = Label(par.ChannelLayout.ChannelAt(i))) == 0) return false;
        descriptions = d;
        return true;
    }

    /// <summary>ff_mov_read_chan.</summary>
    internal static void ReadChan(IOReader pb, ref ChannelLayout layout, long size, uint maxDescriptions)
    {
        if (size < 12) throw SharpFFException.InvalidData("chan atom too short");
        uint tag = pb.ReadU32BE(), bitmap = pb.ReadU32BE(), num = pb.ReadU32BE();
        if (size < 12 + num * 20L) return;
        if (tag == UseDescriptions)
        {
            int channels = layout.Channels;
            if (maxDescriptions != 0 && (num > maxDescriptions || channels != 0 && num != channels)) return;
            if (maxDescriptions != 0 && channels == 0 && num <= int.MaxValue) channels = (int)num;
            if (num == 0 || num < channels) throw SharpFFException.InvalidData($"got {num} channel descriptions when at least {channels} were needed");
            if (num > channels)
            {
                Log.Warn($"got {num} channel descriptions when number of channels is {channels}");
                num = (uint)channels;
            }
            if (channels <= 0) throw SharpFFException.InvalidArgument("no channels");
            if (pb.Length >= 0 && num * 20L > pb.Length - pb.Position + 20) throw SharpFFException.InvalidData("reached EOF while reading channel layout");
            var map = new int[num];
            for (int i = 0; i < map.Length; i++)
            {
                if (pb.Eof) throw SharpFFException.InvalidData("reached EOF while reading channel layout");
                map[i] = ChannelId(pb.ReadU32BE());
                pb.Skip(16);
                size -= 20;
            }
            layout = Canonical(map);
        }
        else if (tag == UseBitmap)
        {
            if (layout.Channels == 0 || BitOperations.PopCount(bitmap) == layout.Channels)
            {
                if (bitmap < 0x40000) layout = bitmap == 0 ? default : ChannelLayout.FromMask(bitmap);
            }
            else Log.Warn($"ignoring channel layout bitmap with {BitOperations.PopCount(bitmap)} channels because number of channels is {layout.Channels}");
        }
        else if ((tag & 0xffff) != 0)
        {
            int n = (int)(tag & 0xffff);
            if (layout.Channels == 0) layout = ChannelLayout.Unspecified(n);
            if (n == layout.Channels) Apply(ref layout, tag, 0, LayoutMap);
            else Log.Warn($"ignoring layout tag with {n} channels because number of channels is {layout.Channels}");
        }
        pb.Skip(size - 12);
    }

    /// <summary>ff_mov_get_channel_config_from_layout: the ISO/IEC 23001-8 configuration, or 0.</summary>
    internal static int ConfigFromLayout(in ChannelLayout layout)
    {
        var t = IsoLayoutMap;
        for (int i = 0; i < t.Length; i += 1 + (t[i] & 0xffff))
            if (Matches(layout, (uint)t[i], t)) return t[i] >> 16;
        return 0;
    }

    /// <summary>ff_mov_get_channel_positions_from_layout; null when a channel has no position.</summary>
    internal static byte[]? PositionsFromLayout(in ChannelLayout layout)
    {
        var p = new byte[layout.Channels];
        for (int i = 0; i < p.Length; i++)
        {
            int ch = layout.ChannelAt(i), j = ch == ChannelLayout.ChanNone ? -1 : IsoPositions.IndexOf(ch);
            if (j < 0) return null;
            p[i] = (byte)j;
        }
        return p;
    }

    /// <summary>ff_mov_read_chnl.</summary>
    internal static void ReadChnl(IOReader pb, ref ChannelLayout layout, int version)
    {
        int structure = pb.ReadByte(), baseCount = 0;
        if (version == 1)
        {
            structure >>= 4;
            baseCount = pb.ReadByte();
        }
        if ((structure & 1) == 0) return;
        int config = pb.ReadByte();
        if (config == 0)
        {
            int channels = layout.Channels;
            if (version == 1)
            {
                channels = pb.ReadByte();
                if (baseCount < channels) throw SharpFFException.InvalidData("invalid chnl channel count");
            }
            if (channels <= 0) throw SharpFFException.InvalidArgument("no channels");
            var map = new int[channels];
            for (int i = 0; i < channels; i++)
            {
                if (pb.Eof) throw SharpFFException.InvalidData("reached EOF while reading channel layout");
                int pos = pb.ReadByte();
                if (pos == 126) pb.Skip(3);
                int ch = pos >= IsoPositions.Length ? ChannelLayout.ChanNone : IsoPositions[pos];
                map[i] = ch == ChannelLayout.ChanNone ? ChannelLayout.ChanUnknown : ch;
            }
            layout = Canonical(map);
            return;
        }
        ulong omitted = 0;
        int present = 1, order = 0;
        if (version == 1)
        {
            int b = pb.ReadByte();
            present = b & 1;
            order = b >> 1 & 7;
        }
        if (present != 0) omitted = pb.ReadU64BE();
        if (order != 0) return;
        int omittedCount = BitOperations.PopCount(omitted);
        if (layout.Channels <= 0 || layout.Channels > ushort.MaxValue - omittedCount) throw SharpFFException.InvalidData("invalid channel count");
        Apply(ref layout, (uint)(config << 16 | layout.Channels + omittedCount), omitted, IsoLayoutMap);
    }
}
