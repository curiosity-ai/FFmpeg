// Port of libavformat/dtsdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Codec;
using FFmpeg.Codec.Parsers;
using FFmpeg.Format.Misc;
using FFmpeg.Util;

namespace FFmpeg.Format.Misc
{
    internal sealed class DtsRawDemuxer : Demuxer
    {
        /// <summary>dts_probe.</summary>
        public static int Probe(ReadOnlySpan<byte> d)
        {
            uint state = uint.MaxValue;
            Span<int> markers = stackalloc int[64];
            markers.Clear();
            int exssMarkers = 0, exssNext = 0, diffs = 1;
            long diff = 0;
            for (int pos = Math.Min(4096, d.Length); pos < d.Length - 2; pos += 2)
            {
                state = state << 16 | BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
                if (pos >= 4)
                {
                    int a = BinaryPrimitives.ReadInt16LittleEndian(d[pos..]), b = BinaryPrimitives.ReadInt16LittleEndian(d[(pos - 4)..]);
                    if (a != 0 || b != 0)
                    {
                        diff += Math.Abs(a - b);
                        diffs++;
                    }
                }
                if (state == DcaCoreHeader.Substream)
                {
                    if (pos < exssNext || pos + 10 > d.Length) continue;
                    var r = new BitReader(d.Slice(pos - 2, 12));
                    r.Skip(42);
                    bool wide = r.ReadBit();
                    int header = (int)r.Read(wide ? 12 : 8) + 1, size = (int)r.Read(wide ? 20 : 16) + 1;
                    if ((header & 3) != 0 || (size & 3) != 0 || header < 16 || size < header || pos - 2 + header > d.Length) continue;
                    if (Crc.Crc16Ccitt.Update(0xffff, d.Slice(pos + 3, header - 5)) != 0) continue;
                    exssMarkers = pos == exssNext ? exssMarkers + 1 : Math.Max(1, exssMarkers - 1);
                    exssNext = pos + size;
                    continue;
                }
                int next = pos + 4 <= d.Length ? BinaryPrimitives.ReadUInt16BigEndian(d[(pos + 2)..]) : 0, marker;
                if (state == DcaCoreHeader.CoreBe && (next & 0xFC00) == 0xFC00) marker = 0;
                else if (state == DcaCoreHeader.CoreLe && (next & 0x00FC) == 0x00FC) marker = 1;
                else if (state == DcaCoreHeader.Core14Be && (next & 0xFFF0) == 0x07F0) marker = 2;
                else if (state == DcaCoreHeader.Core14Le && (next & 0xF0FF) == 0xF007) marker = 3;
                else continue;
                if (DcaCoreHeader.TryParse(d[(pos - 2)..], out var h)) markers[marker + 4 * h.SampleRateCode]++;
            }
            if (exssMarkers > 3) return 51;
            int sum = 0, max = 0;
            foreach (int m in markers) (sum, max) = (sum + m, Math.Max(max, m));
            return max > 3 && d.Length / max < 32 * 1024 && max * 4 > sum * 3 && diff / diffs > 600 ? 51 : 0;
        }

        public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

        public override void ReadHeader()
        {
            var st = NewStream();
            (st.Par.CodecType, st.Par.CodecId, st.NeedParsing, st.StartTime) = (MediaType.Audio, CodecId.Dts, ParseMode.FullRaw, 0);
        }

        public override bool ReadPacket(Packet pkt)
        {
            if (!IO.ReadPacket(pkt, Options.GetInt("raw_packet_size", 1024))) return false;
            pkt.StreamIndex = 0;
            pkt.Flags &= ~PacketFlags.Corrupt; // ff_raw_read_partial_packet does not flag the short last read
            return true;
        }
    }
}

namespace FFmpeg.Format
{
    internal static partial class Registration
    {
        static partial void RegisterMisc()
        {
            FormatRegistry.Add(new DemuxerInfo("dts", "dts", DtsRawDemuxer.Probe, static () => new DtsRawDemuxer()));
            FormatRegistry.Add(new DemuxerInfo("spdif", "", SpdifDemuxer.Probe, static () => new SpdifDemuxer()));
            FormatRegistry.Add(new DemuxerInfo("iv8", "", Iv8Demuxer.Probe, static () => new Iv8Demuxer()));
            FormatRegistry.Add(new DemuxerInfo("pva", "", PvaDemuxer.Probe, static () => new PvaDemuxer()));
        }
    }
}
