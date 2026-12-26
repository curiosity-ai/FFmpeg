// Port of libavformat/h261dec.c and ipudec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.MoreVideo;

internal static class H261Probe
{
    private static ReadOnlySpan<byte> NextCif => [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 0, 16, 16, 16];
    private static ReadOnlySpan<byte> NextQcif => [1, 3, 16, 5, 16, 0, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16];

    /// <summary>h261_probe.</summary>
    public static int Probe(ReadOnlySpan<byte> d)
    {
        int valid = 0, invalid = 0, next = 0;
        bool cif = false;
        Span<byte> t = stackalloc byte[8];
        for (int i = 0; i < d.Length; i++)
        {
            int next8 = i + 1 < d.Length ? d[i + 1] : 0;
            if (d[i] != 0 || next8 == 0) continue;
            t.Clear();
            d.Slice(Math.Max(i - 1, 0), Math.Min(8, d.Length - Math.Max(i - 1, 0))).CopyTo(t);
            uint code = (uint)(BinaryPrimitives.ReadUInt64BigEndian(t) >> (24 + BitOperations.Log2((uint)next8)));
            if ((code & 0xffff0000) != 0x10000) continue;
            int gn = (int)(code >> 12 & 0xf);
            if (gn == 0) cif = (code & 8) != 0;
            if (gn != next) invalid++; else valid++;
            next = (cif ? NextCif : NextQcif)[gn];
        }
        return valid > 2 * invalid + 6 ? 50 : valid > 2 * invalid + 2 ? 25 : 0;
    }
}

internal sealed class IpuDemuxer() : RawEsDemuxer(MediaType.Video, CodecId.Ipu)
{
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    public static int Probe(ReadOnlySpan<byte> d) =>
        d.Length >= 16 && d[..4].SequenceEqual("ipum"u8) && BinaryPrimitives.ReadUInt32LittleEndian(d[4..]) != 0 && BinaryPrimitives.ReadUInt16LittleEndian(d[8..]) != 0 &&
        BinaryPrimitives.ReadUInt16LittleEndian(d[10..]) != 0 && BinaryPrimitives.ReadUInt32LittleEndian(d[12..]) != 0 ? 100 : 0;

    public override void ReadHeader()
    {
        var st = NewStream();
        IO.Skip(8);
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Ipu, ParseMode.FullRaw);
        (st.Par.Width, st.Par.Height) = (IO.ReadU16LE(), IO.ReadU16LE());
        st.StartTime = 0;
        st.Duration = st.FrameCount = IO.ReadU32LE();
        st.SetTimeBase(1, 25);
    }
}
