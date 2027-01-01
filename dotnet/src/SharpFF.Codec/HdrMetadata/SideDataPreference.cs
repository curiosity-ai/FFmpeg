// Port of the side data functions of libavcodec/decode.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.HdrMetadata;

/// <summary>Side data that comes both from the packet and from the bitstream: the option side_data_prefer_packet decides which is kept.</summary>
internal static class SideDataPreference
{
    /// <summary>The frame side data types, one bit each, for which the packet wins.</summary>
    public static ulong Parse(CodecOptions options)
    {
        if (!options.TryGetValue("side_data_prefer_packet", out var list) || list.Length == 0) return 0;
        if (list is "-1" or "all") return ulong.MaxValue;
        ulong mask = 0;
        foreach (string name in list.Split(','))
        {
            int i = Array.FindIndex(CPort.CLibBsf.SideDataNames, n => n.Name == name), type = i >= 0 ? CPort.CLibBsf.SideDataNames[i].Type : -1;
            if (i < 0 && !(int.TryParse(name, out type) && (uint)type < 44)) throw SharpFFException.InvalidArgument($"Unable to parse option value \"{name}\" for side_data_prefer_packet");
            int mapped = Decoder.FrameSideDataType(type);
            if (mapped >= 0) mask |= 1UL << mapped;
            else Log.Warn($"Side data type {name} has no frame side data counterpart");
        }
        return mask;
    }

    /// <summary>ff_frame_new_side_data: replaces data of the same type unless the packet is preferred. The last entry moves to the place of a removed one.</summary>
    public static void Add(Frame f, SideData d, ulong preferPacket)
    {
        var list = f.SideData ??= new(2);
        if (list.Exists(x => x.Type == d.Type))
        {
            if ((preferPacket >> d.Type & 1) != 0) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Type != d.Type) continue;
                list[i] = list[^1];
                list.RemoveAt(list.Count - 1);
            }
        }
        list.Add(d);
    }
}
