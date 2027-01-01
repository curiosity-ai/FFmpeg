// Port of libavformat/ogg/demuxer/flac.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.LosslessAudio;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

internal sealed class OggFlac : OggMapping
{
    private const int StreamInfoSize = 34, StreamInfoOffset = 5 + 1 + 1 + 2 + 4 + 4;

    public override ReadOnlySpan<byte> Magic => "\u007fFLAC"u8;
    public override int HeaderCount => 2;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        if (os.At()[0] == 0xff) return false;
        var p = os.Packet;
        int type = p.IsEmpty ? 0 : p[0] & 0x7f;
        if (type == 0x7f)
        {
            if (p.Length - 1 < 4 + 4 + 4 + 4 + StreamInfoSize) throw SharpFFException.InvalidData("short FLAC header");
            if (p[5] != 1 || BinaryPrimitives.ReadUInt32BigEndian(p[13..]) != StreamInfoSize) throw new SharpFFException(ErrorCode.Failed, "invalid FLAC header");
            (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Audio, CodecId.Flac, ParseMode.Headers);
            st.Par.ExtraData = p.Slice(StreamInfoOffset, StreamInfoSize).ToArray();
            uint rate = BinaryPrimitives.ReadUInt32BigEndian(st.Par.ExtraData.AsSpan(10)) >> 12;
            if (rate == 0) throw SharpFFException.InvalidData("invalid FLAC sample rate");
            OggDemuxer.SetPts(st, 1, rate);
        }
        else if (type == 4) d.ReadComments(st, p.Length < 4 ? default : p[4..]);
        return true;
    }

    /// <summary>
    /// flac_frame_timestamp: times the first complete frame of the page from its ending granule. Frame numbers alone do not account for
    /// a granule origin other than zero.
    /// </summary>
    private static void FrameTimestamp(OggDemuxer d, OggStream os)
    {
        if (!d.IsSeekProbe || os.LastPts != FFConst.NoPts || os.Granule < 0) return;
        var parser = new FlacParser();
        long duration = 0;
        int pos = os.PStart, size = os.PSize, seg = os.SegPos;
        while (true)
        {
            if (size < 2) return;
            parser.ParseComplete(os.Buf.AsSpan(pos, size));
            if (parser.CodecPts == FFConst.NoPts || parser.Duration <= 0) return;
            duration += parser.Duration;
            pos += size;
            size = 0;
            for (; seg < os.SegCount; seg++)
            {
                size += os.Segments[seg];
                if (os.Segments[seg] < 255) break;
            }
            if (seg == os.SegCount) break;
            seg++;
        }
        if (os.Granule >= duration) os.LastPts = os.LastDts = os.Granule - duration;
    }

    public override bool Packet(OggDemuxer d, int idx, OggStream os)
    {
        var p = os.Packet;
        if (p.Length > 5 && p.StartsWith(Magic))
        {   // a later link: the decoder is still set up for the previous one
            if (p.Length >= StreamInfoOffset + StreamInfoSize) os.NewExtraData = p.Slice(StreamInfoOffset, StreamInfoSize).ToArray();
            return true;
        }
        if (p.Length > 0 && (p[0] & 0x7f) == 4)
        {
            if (!d.UpdateMetadata(d.Streams[idx], os, p.Length < 4 ? default : p[4..])) throw SharpFFException.InvalidData("invalid comments");
            return true;
        }
        FrameTimestamp(d, os);
        return false;
    }
}

internal sealed class OggOldFlac : OggMapping
{
    public override ReadOnlySpan<byte> Magic => "fLaC"u8;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Audio, CodecId.Flac);
        var parser = new FlacParser();
        parser.ParseComplete(os.Packet);
        if (parser.Par is not { SampleRate: > 0 } par) return true;
        OggDemuxer.SetPts(st, 1, (uint)par.SampleRate);
        return false;
    }
}
