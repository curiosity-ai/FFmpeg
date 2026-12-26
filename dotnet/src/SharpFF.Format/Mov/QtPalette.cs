// Port of libavformat/qtpalette.c and ff_generate_avci_extradata (libavformat/demux_utils.c) (LGPL-2.1-or-later).
using SharpFF.Codec;

namespace SharpFF.Format.Mov;

internal static partial class QtPalette
{
    /// <summary>ff_get_qtpalette: reads depth and colour table of a video sample description; true when the palette was filled.</summary>
    internal static bool Read(CodecId codec, IOReader pb, out int depth, Span<uint> palette)
    {
        depth = pb.ReadU16BE();
        int bits = depth & 0x1F, tableId = pb.ReadU16BE();
        bool grey = (depth & 0x20) != 0;
        if (grey && codec == CodecId.Cinepak) return false;
        if (bits is not (1 or 2 or 4 or 8)) return false;

        int id = tableId;
        if (id is not (1 or 2 or 4 or 8 or 33 or 34 or 36 or 40 or 127)) id = bits | (grey && bits > 1 ? 32 : 0);
        int size = id == 127 ? 8 : 1 << (id & 31), count = Math.Min(1 << bits, size);
        if (tableId != 0 && id is > 33 and <= 40)
        {
            int c = 255, dec = 256 / (size - 1);
            for (int i = 0; i < count; i++)
            {
                palette[i] = 0xFFu << 24 | (uint)c * 0x10101u;
                c = Math.Max(c - dec, 0);
            }
        }
        else if (tableId != 0)
        {
            var t = id == 127 ? Default8 : size switch { 2 => Default2, 4 => Default4, 16 => Default16, _ => Default256 };
            for (int i = 0; i < count; i++) palette[i] = 0xFFu << 24 | (uint)t[i * 3] << 16 | (uint)t[i * 3 + 1] << 8 | t[i * 3 + 2];
        }
        else
        {   // the colour table is in the sample description
            uint start = pb.ReadU32BE();
            pb.ReadU16BE();
            uint end = pb.ReadU16BE();
            if (start <= 255 && end <= 255)
                for (uint i = start; i <= end; i++)
                {
                    pb.Skip(2);
                    uint r = (uint)pb.ReadU16BE() >> 8, g = (uint)pb.ReadU16BE() >> 8, b = (uint)pb.ReadU16BE() >> 8;
                    palette[(int)i] = 0xFFu << 24 | r << 16 | g << 8 | b;
                }
        }
        depth = bits;
        return true;
    }

    /// <summary>TAG_IS_AVCI.</summary>
    internal static bool IsAvci(uint tag) =>
        (tag & 0xffff) == ('a' | 'i' << 8) && (tag >> 16 & 0xff) is ('5' or '1') && tag >> 24 is ('p' or 'q' or '2' or '3' or '5' or '6');

    internal static byte[] AvciExtraData(int width, FieldOrder order)
    {
        bool p = order == FieldOrder.Progressive;
        return (width switch
        {
            1920 => p ? Avci100x1080p : Avci100x1080i,
            1440 => p ? Avci50x1080p : Avci50x1080i,
            1280 => Avci100x720p,
            960 => Avci50x720p,
            _ => default,
        }).ToArray();
    }
}
