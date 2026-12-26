// Port of libavcodec/mlp.c, mlp.h, mlp_parse.c and mlp_parse.h (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Mlp;

/// <summary>Tables, checksums and the major sync header shared by the MLP and TrueHD decoder, parser, demuxer and encoder.</summary>
public static class MlpCommon
{
    internal const int MaxSubstreams = 4, MaxChannels = 8, MaxMatrices = 8, MaxBlockSize = 160, MaxBlockSizePow2 = 256, MaxFirOrder = 8, MaxIirOrder = 4;
    internal const int SyncMlp = 0xbb, SyncTrueHd = 0xba;
    internal const int ParamPresence = 1, ParamHuffOffset = 2, ParamIir = 4, ParamFir = 8, ParamQuantStep = 16, ParamOutShift = 32, ParamMatrix = 64, ParamBlockSize = 128;

    /// <summary>{code, length} pairs of ff_mlp_huffman_tables[3][18][2].</summary>
    internal static ReadOnlySpan<byte> HuffmanTables =>
    [
        1, 9, 1, 8, 1, 7, 1, 6, 1, 5, 1, 4, 1, 3, 4, 3, 5, 3, 6, 3, 7, 3, 3, 3, 5, 4, 9, 5, 0x11, 6, 0x21, 7, 0x41, 8, 0x81, 9,
        1, 9, 1, 8, 1, 7, 1, 6, 1, 5, 1, 4, 1, 3, 2, 2, 3, 2, 3, 3, 5, 4, 9, 5, 0x11, 6, 0x21, 7, 0x41, 8, 0x81, 9, 0, 0, 0, 0,
        1, 9, 1, 8, 1, 7, 1, 6, 1, 5, 1, 4, 1, 3, 1, 1, 3, 3, 5, 4, 9, 5, 0x11, 6, 0x21, 7, 0x41, 8, 0x81, 9, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary>ff_mlp_ch_info: channel occupancy, group 1 and 2 channels, summary info.</summary>
    internal static ReadOnlySpan<byte> ChannelInfo =>
    [
        0x01, 1, 0, 0x1f, 0x03, 2, 0, 0x1b, 0x07, 2, 1, 0x1f, 0x0F, 2, 2, 0x19, 0x07, 2, 1, 0x03, 0x0F, 2, 2, 0x1f, 0x1F, 2, 3, 0x01, 0x07, 2, 1, 0x1a,
        0x0F, 2, 2, 0x1f, 0x1F, 2, 3, 0x18, 0x0F, 2, 2, 0x02, 0x1F, 2, 3, 0x1f, 0x3F, 2, 4, 0x00, 0x0F, 3, 1, 0x1f, 0x1F, 3, 2, 0x18, 0x0F, 3, 1, 0x02,
        0x1F, 3, 2, 0x1f, 0x3F, 3, 3, 0x00, 0x1F, 4, 1, 0x01, 0x1F, 4, 1, 0x18, 0x3F, 4, 2, 0x00,
    ];

    internal const ulong Fl = 1, Fr = 2, Fc = 4, Lfe = 8, Bl = 16, Br = 32, Bc = 256, Sl = 0x200, Sr = 0x400, Stereo = Fl | Fr, Surround = Stereo | Fc,
        L21 = Stereo | Bc, Quad = Stereo | Bl | Br, L40 = Surround | Bc, L50Back = Surround | Bl | Br, L51Back = L50Back | Lfe;

    internal static ReadOnlySpan<ulong> MlpLayout =>
    [
        Fc, Stereo, L21, Quad, Stereo | Lfe, L21 | Lfe, Quad | Lfe, Surround, L40, L50Back, Surround | Lfe, L40 | Lfe, L51Back, L40, L50Back, Surround | Lfe,
        L40 | Lfe, L51Back, Quad | Lfe, L50Back, L51Back, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];
    private static ReadOnlySpan<ulong> ThdLayout =>
        [Fl | Fr, Fc, Lfe, Sl | Sr, 0x1000 | 0x4000, 0x40 | 0x80, Bl | Br, Bc, 0x800, 0x200000000 | 0x400000000, 0x80000000 | 0x100000000, 0x2000, 0x800000000];

    private static readonly Crc s_crc63 = new(false, 8, 0x63), s_crc2D = new(false, 16, 0x2D);

    public static int SampleRate(int code) => code == 15 ? 0 : ((code & 8) != 0 ? 44100 : 48000) << (code & 7);

    internal static ulong TrueHdLayout(int map)
    {
        ulong l = 0;
        for (int i = 0; i < 13; i++) if ((map >> i & 1) != 0) l |= ThdLayout[i];
        return l;
    }

    /// <summary>layout_truehd.</summary>
    internal static int LayoutToMap(ulong layout)
    {
        int map = 0;
        for (int i = 0; i < 13; i++) if ((layout & ThdLayout[i]) == ThdLayout[i]) map |= 1 << i;
        return map;
    }

    public static ushort Checksum16(ReadOnlySpan<byte> d) => (ushort)(s_crc2D.Update(0, d[..^2]) ^ BinaryPrimitives.ReadUInt16LittleEndian(d[^2..]));
    /// <summary>ff_mlp_read_major_sync: the size of the header, 0 if it is invalid.</summary>
    public static int MajorSyncSize(ReadOnlySpan<byte> d, out int substreams)
    {
        bool ok = MlpHeader.TryParse(d, out var h);
        substreams = h.Substreams;
        return ok ? h.Size : 0;
    }
    internal static byte Checksum8(ReadOnlySpan<byte> d) => (byte)(s_crc63.Update(0x3c, d[..^1]) ^ d[^1]);

    internal static byte RestartChecksum(ReadOnlySpan<byte> buf, int bits)
    {
        int n = (bits + 2) / 8;
        int crc = (int)Crc.Crc8Ebu.Update((uint)(buf[0] & 0xC0), buf[..(n - 1)]) ^ buf[n - 1];
        for (int i = 0; i < ((bits + 2) & 7); i++)
        {
            crc <<= 1;
            if ((crc & 0x100) != 0) crc ^= 0x11D;
            crc ^= (buf[n] >> (7 - i)) & 1;
        }
        return (byte)crc;
    }

    internal static byte Parity(ReadOnlySpan<byte> d)
    {
        byte p = 0;
        foreach (byte b in d) p ^= b;
        return p;
    }

    internal static byte Xor32To8(uint v)
    {
        v ^= v >> 16;
        return (byte)(v ^ v >> 8);
    }
}

/// <summary>MLPHeaderInfo.</summary>
internal struct MlpHeader
{
    public int StreamType, Size, Bits1, Bits2, SampleRate1, SampleRate2, ChannelArrangement, Modifier0, Modifier1, Modifier2, Channels1, Channels2;
    public ulong LayoutMlp, Layout1, Layout2;
    public int AccessUnitSize, AccessUnitSizePow2, PeakBitRate, Substreams, ExtendedSubstreamInfo, SubstreamInfo;
    public bool IsVbr;

    /// <summary>ff_mlp_read_major_sync; d starts at the sync word.</summary>
    public static bool TryParse(ReadOnlySpan<byte> d, out MlpHeader h)
    {
        h = default;
        if (d.Length < 28) return false;
        int size = 28;
        if (BinaryPrimitives.ReadUInt32BigEndian(d) == 0xf8726fba && (d[25] & 1) != 0) size += 2 + (d[26] >> 4) * 2;
        if (d.Length < size || MlpCommon.Checksum16(d[..(size - 2)]) != BinaryPrimitives.ReadUInt16LittleEndian(d[(size - 2)..])) return false;
        var gb = new BitReader(d[..size]);
        if (gb.Read(24) != 0xf8726f) return false;
        h.StreamType = (int)gb.Read(8);
        h.Size = size;
        int rate;
        if (h.StreamType == MlpCommon.SyncMlp)
        {
            ReadOnlySpan<byte> quants = [16, 20, 24, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
            h.Bits1 = quants[(int)gb.Read(4)];
            h.Bits2 = quants[(int)gb.Read(4)];
            rate = (int)gb.Read(4);
            h.SampleRate1 = MlpCommon.SampleRate(rate);
            h.SampleRate2 = MlpCommon.SampleRate((int)gb.Read(4));
            gb.Skip(11);
            h.ChannelArrangement = (int)gb.Read(5);
            h.LayoutMlp = MlpCommon.MlpLayout[h.ChannelArrangement];
        }
        else if (h.StreamType == MlpCommon.SyncTrueHd)
        {
            h.Bits1 = 24;
            rate = (int)gb.Read(4);
            h.SampleRate1 = MlpCommon.SampleRate(rate);
            gb.Skip(4);
            h.Modifier0 = (int)gb.Read(2);
            h.Modifier1 = (int)gb.Read(2);
            h.ChannelArrangement = (int)gb.Read(5);
            h.Layout1 = MlpCommon.TrueHdLayout(h.ChannelArrangement);
            h.Channels1 = System.Numerics.BitOperations.PopCount(h.Layout1);
            h.Modifier2 = (int)gb.Read(2);
            h.Layout2 = MlpCommon.TrueHdLayout((int)gb.Read(13));
            h.Channels2 = System.Numerics.BitOperations.PopCount(h.Layout2);
        }
        else return false;
        h.AccessUnitSize = 40 << (rate & 7);
        h.AccessUnitSizePow2 = 64 << (rate & 7);
        gb.Skip(48);
        h.IsVbr = gb.ReadBit();
        h.PeakBitRate = ((int)gb.Read(15) * h.SampleRate1 + 8) >> 4;
        h.Substreams = (int)gb.Read(4);
        gb.Skip(2);
        h.ExtendedSubstreamInfo = (int)gb.Read(2);
        h.SubstreamInfo = (int)gb.Read(8);
        return true;
    }
}
