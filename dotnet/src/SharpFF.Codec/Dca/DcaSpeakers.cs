// Port of the channel mask handling of libavcodec/dca_core.c and dca_xll.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using static SharpFF.Codec.Dca.DcaConst;

namespace SharpFF.Codec.Dca;

/// <summary>Reads the speaker masks of the extensions without decoding them; 0 when there is none or it is invalid.</summary>
internal static class DcaSpeakers
{
    /// <summary>parse_optional_info: the XXCH frame that a core frame carries.</summary>
    public static ReadOnlySpan<byte> FindXxch(ReadOnlySpan<byte> core)
    {
        for (int i = (core.Length & ~3) - 8; i >= 0; i -= 4)
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(core[i..]) != SyncXxch) continue;
            int size = (core[i + 4] >> 2) + 1;
            if (size >= 11 && size <= core.Length - i && SharpFF.Util.Crc.Crc16Ccitt.Update(0xffff, core.Slice(i + 4, size - 4)) == 0) return core[i..];
        }
        return default;
    }

    /// <summary>parse_xxch_frame and the start of parse_coding_header: the mask of the core and its extension.</summary>
    public static int XxchMask(ReadOnlySpan<byte> data, int coreMask)
    {
        var gb = new BitReader(data);
        if (gb.BitsLeft < 64 || gb.Read(32) != SyncXxch) return 0;
        int headerSize = (int)gb.Read(6) + 1;
        gb.Skip(1);
        int bits = (int)gb.Read(5) + 1;
        if (bits <= Cs || gb.Read(2) != 0) return 0;
        gb.Skip(14);
        int mask = (int)gb.Read(bits);
        if ((coreMask & 1 << Ls) != 0 && (mask & 1 << Lss) != 0) coreMask = coreMask & ~(1 << Ls) | 1 << Lss;
        if ((coreMask & 1 << Rs) != 0 && (mask & 1 << Rss) != 0) coreMask = coreMask & ~(1 << Rs) | 1 << Rss;
        if (mask != coreMask || headerSize * 8 < gb.Position || headerSize * 8 > gb.SizeInBits) return 0;
        gb.Skip(headerSize * 8 - gb.Position + 7);
        int channels = (int)gb.Read(3) + 1, extra = (int)gb.Read(bits - Cs) << Cs;
        return channels <= 2 && PopCount(extra) == channels && (extra & mask) == 0 && gb.BitsLeft >= 0 ? mask | extra : 0;
    }

    /// <summary>parse_common_header and chs_parse_header: the masks of all channel sets, and the storage resolution.</summary>
    public static int XllMask(ReadOnlySpan<byte> data, bool oneToOneMap, out int bitResolution)
    {
        bitResolution = 0;
        var gb = new BitReader(data);
        if (gb.BitsLeft < 64 || gb.Read(32) != SyncXll || gb.Read(4) != 0) return 0;
        int next = ((int)gb.Read(8) + 1) * 8;
        gb.Skip((int)gb.Read(5) + 1); // frame size
        int sets = (int)gb.Read(4) + 1;
        if (sets > 3) return 0;
        gb.Skip(4 + 4 + 5 + 2 + 1);
        int bits = (int)gb.Read(5) + 1, mask = 0, hierarchy = 0;
        for (int i = 0; i < sets; i++)
        {
            if (next < gb.Position || next > gb.SizeInBits - 32) return 0;
            gb.Skip(next - gb.Position);
            next += ((int)gb.Read(10) + 1) * 8;
            int channels = (int)gb.Read(4) + 1;
            gb.Skip(channels + 5);
            int storage = (int)gb.Read(5) + 1;
            if (i == 0) bitResolution = storage;
            gb.Skip(4 + 2 + 2);
            if (!oneToOneMap) return channels == 2 && sets == 1 ? LayoutStereo : 0;
            bool primary = gb.ReadBit(), coefficients = gb.ReadBit();
            if (primary != (i == 0)) return 0;
            if (coefficients) gb.Skip(1);
            int type = coefficients && primary ? (int)gb.Read(3) : 0;
            if (type >= DmixTypeCount) return 0;
            bool hierarchical = gb.ReadBit();
            if (coefficients) gb.Skip(9 * (primary ? DcaTables.DcaDmixPrimaryNch[type] * channels : hierarchy * (channels + 1)));
            if (!gb.ReadBit()) return 0;
            int set = (int)gb.Read(bits);
            if (PopCount(set) != channels || gb.BitsLeft < 0) return 0;
            mask |= set;
            if (hierarchical) hierarchy += channels;
        }
        return mask;
    }
}
