// Port of libavformat/ac3dec.c and the AC-3 parts of rawdec.c and rawenc.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Ac3;
using SharpFF.Format.Ac3;
using SharpFF.Util;

namespace SharpFF.Format.Ac3
{
    internal sealed class Ac3RawDemuxer(CodecId id) : Demuxer
    {
        /// <summary>ac3_eac3_probe.</summary>
        public static int Probe(ReadOnlySpan<byte> d, CodecId expected)
        {
            var id = CodecId.Ac3;
            int maxFrames = 0, firstFrames = 0;
            for (int at = 0; at < d.Length; at++)
            {
                bool swapped = at + 1 < d.Length && d[at] == 0x77 && d[at + 1] == 0x0B;
                if (at > 0 && !swapped && !(at + 1 < d.Length && d[at] == 0x0B && d[at + 1] == 0x77)) continue;
                int frames = 0;
                for (int p = at; p < d.Length; frames++)
                {
                    if (p + 1 < d.Length && d[p] == 1 && d[p + 1] == 0x10)
                    {
                        if (p + 16 > d.Length) break;
                        p += 16;
                    }
                    if (!FrameValid(d[p..], swapped, out int size, out bool eac3)) break;
                    if (eac3) id = CodecId.Eac3;
                    p += size;
                }
                maxFrames = Math.Max(maxFrames, frames);
                if (at == 0) firstFrames = frames;
            }
            return id != expected ? 0 : firstFrames >= 7 ? 52 : maxFrames > 200 ? 50 : maxFrames >= 4 ? 25 : maxFrames >= 1 ? 1 : 0;
        }

        private static bool FrameValid(ReadOnlySpan<byte> d, bool swapped, out int size, out bool eac3)
        {
            Span<byte> buf = stackalloc byte[swapped ? 4096 : 32];
            (size, eac3) = (0, false);
            if (swapped)
            {
                if (d.Length < 8) return false;
                Swap(d[..8], buf);
                if (!Ac3Header.TryParse(buf[..8], out var h)) return false;
                (size, eac3) = (h.FrameSize, h.BitstreamId > 10);
                if (size > d.Length) return false;
                Swap(d[..size], buf);
                return Crc.Crc16Ansi.Update(0, buf[2..size]) == 0;
            }
            if (!Ac3Header.TryParse(d[..Math.Min(d.Length, 32)], out var hdr)) return false;
            (size, eac3) = (hdr.FrameSize, hdr.BitstreamId > 10);
            return size <= d.Length && Crc.Crc16Ansi.Update(0, d[2..size]) == 0;
        }

        private static void Swap(ReadOnlySpan<byte> src, Span<byte> dst)
        {
            for (int i = 0; i + 1 < src.Length; i += 2) (dst[i], dst[i + 1]) = (src[i + 1], src[i]);
        }

        public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

        public override void ReadHeader()
        {
            var st = NewStream();
            st.Par.CodecType = MediaType.Audio;
            st.Par.CodecId = id;
            st.NeedParsing = ParseMode.FullRaw;
            st.StartTime = 0;
        }

        public override bool ReadPacket(Packet pkt)
        {
            if (!IO.ReadPacket(pkt, Options.GetInt("raw_packet_size", 1024, 1, int.MaxValue))) return false;
            pkt.StreamIndex = 0;
            pkt.Flags &= ~PacketFlags.Corrupt; // ff_raw_read_partial_packet does not flag the short last read
            return true;
        }
    }

    internal sealed class Ac3RawMuxer(CodecId id) : Muxer
    {
        public override void WriteHeader()
        {
            if (Streams.Count != 1 || Streams[0].Par.CodecId != id) throw SharpFFException.InvalidArgument($"the {CodecDescriptors.GetName(id)} muxer supports exactly one stream of that codec");
        }

        public override void WritePacket(Packet pkt) => IO.Write(pkt.Data);
    }
}

namespace SharpFF.Format
{
    internal static partial class Registration
    {
        static partial void RegisterAc3()
        {
            FormatRegistry.Add(new DemuxerInfo("ac3", "ac3", static d => Ac3RawDemuxer.Probe(d, CodecId.Ac3), static () => new Ac3RawDemuxer(CodecId.Ac3)));
            FormatRegistry.Add(new DemuxerInfo("eac3", "eac3,ec3", static d => Ac3RawDemuxer.Probe(d, CodecId.Eac3), static () => new Ac3RawDemuxer(CodecId.Eac3)));
            FormatRegistry.Add(new MuxerInfo("ac3", "ac3", CodecId.None, CodecId.Ac3, static () => new Ac3RawMuxer(CodecId.Ac3)));
            FormatRegistry.Add(new MuxerInfo("eac3", "eac3,ec3", CodecId.None, CodecId.Eac3, static () => new Ac3RawMuxer(CodecId.Eac3)));
        }
    }
}
