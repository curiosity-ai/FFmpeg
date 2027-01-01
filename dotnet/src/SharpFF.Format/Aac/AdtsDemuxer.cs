// Port of libavformat/aacdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Format.Aac;

internal sealed class AdtsDemuxer : Demuxer
{
    private const int HeaderSize = AdtsHeader.Size;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int end = d.Length - 7, maxFrames = 0, firstFrames = 0, at2;
        for (int at = 0; at < end; at = at2 + 1)
        {
            // Only the first byte of a header can start a run of frames.
            int skip = d[at..end].IndexOf((byte)0xFF);
            if (skip < 0) break;
            at2 = at += skip;
            int frames;
            for (frames = 0; at2 < end; frames++)
            {
                if ((BinaryPrimitives.ReadUInt16BigEndian(d[at2..]) & 0xFFF6) != 0xFFF0)
                {
                    // Not an ADTS header, starting from a position other than the start of the buffer: probably a false positive.
                    if (at != 0) frames = 0;
                    break;
                }
                int size = (int)(BinaryPrimitives.ReadUInt32BigEndian(d[(at2 + 3)..]) >> 13 & 0x1FFF);
                if (size < 7) break;
                at2 += Math.Min(size, end - at2);
            }
            maxFrames = Math.Max(maxFrames, frames);
            if (at == 0) firstFrames = frames;
        }
        return firstFrames >= 3 ? 51 : maxFrames > 100 ? 50 : maxFrames >= 3 ? 25 : firstFrames >= 1 ? 1 : 0;
    }

    public override void ReadHeader()
    {
        var leading = new Dictionary<string, string>();
        var extra = Id3.ReadV2(IO, leading, LegacyId3);
        var st = NewStream();
        st.Par.CodecType = MediaType.Audio;
        st.Par.CodecId = CodecId.Aac;
        st.NeedParsing = ParseMode.FullRaw;
        if (IO.CanSeek)
        {
            long at = IO.Position;
            Id3.ReadV1(IO, Metadata);
            if (Metadata.Count == 0) Id3.ReadApe(IO, Metadata);
            IO.Seek(at);
        }
        if (!Resync()) throw new SharpFFException(ErrorCode.EndOfFile, "End of file");
        DataOffset = IO.Position;
        st.SetTimeBase(1, 28224000); // LCM of all possible ADTS sample rates
        Id3.ApplyLeading(extra, leading, this, NewStream);
    }

    /// <summary>Skips data until an ADTS frame is found; false at the end of the file.</summary>
    private bool Resync()
    {
        long start = IO.Position;
        while (IO.Position - start < ProbeSize)
        {
            var b = IO.Peek(2);
            if (b.Length < 2)
            {
                IO.Skip(b.Length);
                return false;
            }
            if (b[0] == 0xff && b[1] >> 4 == 0xf) return true;
            IO.Skip(1);
        }
        throw SharpFFException.InvalidData("no ADTS frame found");
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            var b = IO.Peek(Id3.V2HeaderSize);
            if (b.Length == 0) return false;
            if (b.Length < HeaderSize) throw SharpFFException.InvalidData("truncated ADTS header");
            if (b[0] != 0xff || b[1] >> 4 != 0xf)
            {
                // ID3 headers between frames
                if (b.Length < Id3.V2HeaderSize) throw SharpFFException.InvalidData("truncated ADTS data");
                if (Id3.IsV2(b)) Id3.ReadV2(IO, Metadata, LegacyId3);
                else
                {
                    IO.Skip(Id3.V2HeaderSize);
                    if (!Resync()) return false;
                }
                continue;
            }
            int size = (int)(BinaryPrimitives.ReadUInt32BigEndian(b[3..]) >> 13 & 0x1FFF);
            if (size < HeaderSize) throw SharpFFException.InvalidData("invalid ADTS frame size");
            if (!IO.ReadPacket(pkt, size)) return false;
            pkt.StreamIndex = 0;
            pkt.Flags |= PacketFlags.Key;
            return true;
        }
    }

    /// <summary>AVFMT_GENERIC_INDEX.</summary>
    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;
}
