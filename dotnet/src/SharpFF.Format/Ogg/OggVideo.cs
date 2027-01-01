// Ports of libavformat/ogg/demuxer/{theora,vp8,dirac}.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Dirac;
using SharpFF.Codec.LosslessVideo;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

internal sealed class OggTheora : OggMapping
{
    private sealed class Priv : XiphHeaders
    {
        public int GranuleShift;
        public uint Version;
    }

    public override ReadOnlySpan<byte> Magic => [0x80, (byte)'t', (byte)'h', (byte)'e', (byte)'o', (byte)'r', (byte)'a'];
    public override int HeaderCount => 3;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        int first = os.At()[0], type = first & 0x7f;
        if ((first & 0x80) == 0) return false;
        var priv = (Priv)(os.Private ??= new Priv());
        switch (first)
        {
            case 0x80: ParseId(st, priv, os.Packet); break;
            case 0x81 or 0x82:
                if (first == 0x81) d.ReadComments(st, os.PSize < 7 ? default : os.Packet[7..]);
                if (priv.Version == 0) throw SharpFFException.InvalidData("missing Theora identification header");
                break;
            default: throw SharpFFException.InvalidData($"Unknown header type {first:X}");
        }
        // The headers are dropped once packed, so a repeated one is ignored
        if (type > 0 && priv.Packets[0] is null || type > 1 && priv.Packets[1] is null) return true;
        priv.Packets[type] = os.Packet.ToArray();
        if (type == 2) st.Par.ExtraData = priv.Pack();
        return true;
    }

    private static void ParseId(MediaStream st, Priv priv, ReadOnlySpan<byte> p)
    {
        var gb = new BitReader(p);
        gb.Skip(7 * 8);
        priv.Version = gb.Read(24);
        if (priv.Version < 0x030100) throw new SharpFFException(ErrorCode.NotImplemented, $"Too old or unsupported Theora ({priv.Version:x})");
        int w = (int)gb.Read(16) << 4, h = (int)gb.Read(16) << 4;
        if (priv.Version >= 0x030400) gb.Skip(100);
        if (priv.Version >= 0x030200)
        {
            int w1 = (int)gb.Read(24), h1 = (int)gb.Read(24);
            if (w1 <= w && w1 > w - 16 && h1 <= h && h1 > h - 16) (w, h) = (w1, h1);
            gb.Skip(16);
        }
        (st.Par.Width, st.Par.Height) = (w, h);
        int den = (int)gb.Read(32), num = (int)gb.Read(32);
        if (num <= 0 || den <= 0)
        {
            Log.Warn("Invalid time base in theora stream, assuming 25 FPS");
            (num, den) = (1, 25);
        }
        OggDemuxer.SetPts(st, (uint)num, (uint)den);
        int sarNum = (int)gb.Read(24), sarDen = (int)gb.Read(24);
        st.SampleAspectRatio = new(sarNum, sarDen);
        if (priv.Version >= 0x030200) gb.Skip(38);
        if (priv.Version >= 0x304000) gb.Skip(2);
        priv.GranuleShift = (int)gb.Read(5);
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Theora, ParseMode.Headers);
    }

    public override long GranuleToPts(OggStream os, long granule, ref long dts)
    {
        if (os.Private is not Priv priv) return FFConst.NoPts;
        long i = (long)((ulong)granule >> priv.GranuleShift), p = granule & (1L << priv.GranuleShift) - 1;
        if (priv.Version < 0x030201) i++;
        if (p == 0) os.PFlags |= PacketFlags.Key;
        return dts = unchecked(i + p);
    }

    public override bool Packet(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var priv = os.Private as Priv;
        int first = os.PSize > 0 ? os.At()[0] : 0;
        var type = (first & 0x80) == 0 ? XiphHeaders.Type.Data : first <= 0x82 ? XiphHeaders.Type.Id + (first & 0x7f) : XiphHeaders.Type.Reserved;
        // A later link's headers are skipped and attached as extradata to the first data packet that follows
        if (priv is not null && type is not (XiphHeaders.Type.Data or XiphHeaders.Type.Reserved))
        {
            os.Replace = false;
            if (!priv.CheckOrder(type) && type != XiphHeaders.Type.Id) return true;
            priv.Packets[type - XiphHeaders.Type.Id] = os.Packet.ToArray();
            if (type == XiphHeaders.Type.Comment && os.PSize > 7 && !d.UpdateMetadata(st, os, os.Packet[7..]))
                Log.Warn("Invalid Theora comment header, metadata ignored");
            if (priv.Complete) os.NewExtraData = priv.Pack();
            return true;
        }
        priv?.CheckOrder(type);

        if (os.LastPts is 0 or FFConst.NoPts && (os.Flags & OggStream.FlagEos) == 0)
        {   // the first timestamp follows from the granule and the number of packets in the page
            int duration = 1;
            for (int seg = os.SegPos; seg < os.SegCount; seg++) if (os.Segments[seg] < 255) duration++;
            long dts = 0, pts = GranuleToPts(os, os.Granule, ref dts);
            if (pts != FFConst.NoPts) pts = OggDemuxer.Subtract(pts, duration);
            os.LastPts = os.LastDts = pts;
            if (pts != FFConst.NoPts && d.SetStartTime(idx, pts) && st.Duration > 0) st.Duration = OggDemuxer.Subtract(st.Duration, st.StartTime);
        }
        if (os.PSize > 0) os.PDuration = 1;
        return false;
    }
}

internal sealed class OggVp8 : OggMapping
{
    public override ReadOnlySpan<byte> Magic => "OVP80"u8;
    public override int HeaderCount => 1;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var p = os.Packet;
        if (p.Length < 7 || p[0] != 0x4f) return false;
        switch (p[5])
        {
            case 1:
                if (p.Length < 26 || p[6] != 1) throw SharpFFException.InvalidData("Invalid OggVP8 header packet");
                (st.Par.Width, st.Par.Height) = (BinaryPrimitives.ReadUInt16BigEndian(p[8..]), BinaryPrimitives.ReadUInt16BigEndian(p[10..]));
                st.SampleAspectRatio = new((int)(BinaryPrimitives.ReadUInt32BigEndian(p[12..]) >> 8), (int)(BinaryPrimitives.ReadUInt32BigEndian(p[15..]) >> 8));
                OggDemuxer.SetPts(st, BinaryPrimitives.ReadUInt32BigEndian(p[22..]), BinaryPrimitives.ReadUInt32BigEndian(p[18..]));
                (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Vp8, ParseMode.Headers);
                return true;
            case 2:
                if (p[6] != 0x20) throw SharpFFException.InvalidData("invalid OggVP8 comment header");
                d.ReadComments(st, p[7..]);
                return true;
            default: throw SharpFFException.InvalidData($"Unknown VP8 header type 0x{p[5]:X2}");
        }
    }

    public override long GranuleToPts(OggStream os, long granule, ref long dts)
    {
        // The granule of an invisible frame has the pts of the end of the next visible one
        long pts = (long)((ulong)granule >> 32) - ((granule >> 30 & 3) == 0 ? 1 : 0);
        if ((granule >> 3 & 0x07ffffff) == 0) os.PFlags |= PacketFlags.Key;
        return dts = pts;
    }

    public override bool Packet(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var p = os.At();
        if (os.LastPts is 0 or FFConst.NoPts && (os.Flags & OggStream.FlagEos) == 0)
        {
            int duration = p[0] >> 4 & 1, last = os.PSize, next = last;
            for (int seg = os.SegPos; seg < os.SegCount; seg++)
            {
                int n = os.Segments[seg];
                if (n < 255)
                {
                    duration += p[last] >> 4 & 1;
                    last = next + n;
                }
                next += n;
            }
            long dts = 0;
            os.LastPts = os.LastDts = GranuleToPts(os, os.Granule, ref dts) - duration;
            if (d.SetStartTime(idx, os.LastPts) && st.Duration is not (0 or FFConst.NoPts)) st.Duration -= st.StartTime;
        }
        if (os.PSize > 0) os.PDuration = (uint)(p[0] >> 4 & 1);
        return false;
    }
}

internal sealed class OggDirac : OggMapping
{
    public override ReadOnlySpan<byte> Magic => "BBCD\0"u8;
    public override int HeaderCount => 1;
    public override bool GranuleIsStart => true;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var par = st.Par;
        if (par.CodecId == CodecId.Dirac) return false;
        if (os.PSize < 13) throw SharpFFException.InvalidData("short Dirac header");
        var h = DiracSequenceHeader.Parse(new(os.At(13), 8 * (os.PSize - 13)));
        (par.CodecType, par.CodecId) = (MediaType.Video, CodecId.Dirac);
        (par.Width, par.Height, par.PixelFormat) = ((int)h.Width, (int)h.Height, h.PixelFormat);
        (par.ColorRange, par.ColorTransfer, par.ColorPrimaries, par.ColorSpace) = (h.ColorRange, h.ColorTransfer, h.ColorPrimaries, h.ColorSpace);
        (par.Profile, par.Level) = (h.Profile, h.Level);
        if (Ffv1Decoder.CheckSar(par.Width, par.Height, h.SampleAspectRatio)) st.SampleAspectRatio = h.SampleAspectRatio;
        // Dirac in Ogg always stores timestamps as though the video were interlaced
        OggDemuxer.SetPts(st, (uint)h.FrameRate.Den, 2 * (uint)h.FrameRate.Num);
        return true;
    }

    public override long GranuleToPts(OggStream os, long granule, ref long dts)
    {
        // The granule is signed, only for Dirac
        if ((granule >> 14 & 0xff00 | granule & 0xff) == 0) os.PFlags |= PacketFlags.Key;
        dts = granule >> 31;
        return dts + (granule >> 9 & 0x1fff);
    }
}

internal sealed class OggOldDirac : OggMapping
{
    public override ReadOnlySpan<byte> Magic => "KW-DIRAC"u8;
    public override int HeaderCount => 1;
    public override bool GranuleIsStart => true;

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        var p = os.At();
        if (p[0] != 'K') return false;
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Video, CodecId.Dirac);
        OggDemuxer.SetPts(st, BinaryPrimitives.ReadUInt32BigEndian(p[12..]), BinaryPrimitives.ReadUInt32BigEndian(p[8..]));
        return true;
    }

    public override long GranuleToPts(OggStream os, long granule, ref long dts)
    {
        long p = granule & 0x3fffffff;
        if (p == 0) os.PFlags |= PacketFlags.Key;
        return (long)((ulong)granule >> 30) + p;
    }
}
