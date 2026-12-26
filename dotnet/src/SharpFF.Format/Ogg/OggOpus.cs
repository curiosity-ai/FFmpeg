// Port of libavformat/ogg/demuxer/opus.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

internal sealed class OggOpus : OggMapping
{
    private sealed class Priv
    {
        public bool NeedComments;
        public int PreSkip;
        public long CurDts;
    }

    public override ReadOnlySpan<byte> Magic => "OpusHead"u8;
    public override int HeaderCount => 1;

    private static void ParseHead(MediaStream st, OggStream os, Priv priv)
    {
        var p = os.Packet;
        if (p.Length < 19 || (p[8] & 0xF0) != 0) throw SharpFFException.InvalidData("invalid OpusHead");
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Audio, CodecId.Opus);
        int channels = p[9];
        if (st.Par.ChannelLayout.Channels != 0 && channels != st.Par.ChannelLayout.Channels) throw SharpFFException.NotSupported("Channel change is not supported");
        if (channels != st.Par.ChannelLayout.Channels) st.Par.ChannelLayout = ChannelLayout.Unspecified(channels);
        priv.PreSkip = st.Par.InitialPadding = os.StartTrimming = BinaryPrimitives.ReadUInt16LittleEndian(p[10..]);
        st.Par.ExtraData = p.ToArray();
        st.Par.SampleRate = 48000;
        st.Par.SeekPreroll = 80 * 48;
        OggDemuxer.SetPts(st, 1, 48000);
        priv.NeedComments = true;
    }

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var priv = (Priv)(os.Private ??= new Priv());
        if ((os.Flags & OggStream.FlagBos) != 0)
        {
            ParseHead(st, os, priv);
            return true;
        }
        if (!priv.NeedComments) return false;
        if (!os.Packet.StartsWith("OpusTags"u8)) throw SharpFFException.InvalidData("missing OpusTags");
        d.ReadComments(st, os.Packet[8..]);
        priv.NeedComments = false;
        return true;
    }

    private static int PacketDuration(ReadOnlySpan<byte> d)
    {
        int config = d[0] >> 3, count = d[0] & 3;
        int size = config < 12 ? Math.Max(480, 960 * (config & 3)) : config < 16 ? 480 << (config & 1) : 120 << (config & 3);
        if (count == 3) return d.Length < 2 ? -1 : size * (d[1] & 0x3F);
        return count == 0 ? size : size * 2;
    }

    public override bool Packet(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var priv = os.State<Priv>();
        bool eos = (os.Flags & OggStream.FlagEos) != 0;
        if (os.PSize == 0) throw SharpFFException.InvalidData("empty Opus packet");
        if ((ulong)os.Granule > 1UL << 62) throw SharpFFException.InvalidData($"Unsupported huge granule pos {os.Granule}");
        var p = os.Packet;
        if (p.Length > 8 && p.StartsWith("OpusHead"u8))
        {
            ParseHead(st, os, priv);
            os.NewExtraData = p.ToArray(); // the decoder is still set up for the previous link
            return true;
        }
        if (p.Length > 8 && p.StartsWith("OpusTags"u8))
        {
            if (!d.UpdateMetadata(st, os, p[8..])) throw SharpFFException.InvalidData("invalid OpusTags");
            priv.NeedComments = false;
            return true;
        }

        if (os.LastPts is 0 or FFConst.NoPts && !eos)
        {
            int duration = PacketDuration(p);
            if (duration < 0)
            {
                os.PFlags |= PacketFlags.Corrupt;
                return false;
            }
            int last = os.PStart + os.PSize, pos = last;
            for (int seg = os.SegPos; seg < os.SegCount; seg++)
            {
                pos += os.Segments[seg];
                if (os.Segments[seg] == 255 || pos == last) continue;
                duration += Math.Max(0, PacketDuration(os.Buf.AsSpan(last, pos - last)));
                last = pos;
            }
            os.LastPts = os.LastDts = os.Granule - duration;
        }
        int n = PacketDuration(p);
        if (n < 0) throw SharpFFException.InvalidData("invalid Opus packet");
        os.PDuration = (uint)n;
        if (os.LastPts != FFConst.NoPts)
        {
            d.SetStartTime(idx, os.LastPts);
            priv.CurDts = os.LastDts = os.LastPts -= priv.PreSkip;
        }
        priv.CurDts += n;
        if (eos)
        {
            long skip = Math.Min(priv.CurDts - os.Granule + priv.PreSkip, n);
            if (skip > 0)
            {
                os.PDuration = skip < n ? (uint)(n - skip) : 1;
                os.EndTrimming = (int)skip;
            }
            if (os.SegPos == os.SegCount) os.PFlags |= PacketFlags.Eos;
        }
        return false;
    }
}
