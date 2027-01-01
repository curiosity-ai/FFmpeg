// Port of the raw DV demuxer of libavformat/dv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Dv;
using SharpFF.Util;

namespace SharpFF.Format.Dv;

/// <summary>Raw DV: a sequence of frames that hold video, PCM audio and time codes.</summary>
internal sealed class DvDemuxer : Demuxer
{
    private readonly byte[] _buf = new byte[DvProfile.MaxFrameSize];
    private DvPacketizer _dv = null!;

    public override DemuxerFlags Flags => DemuxerFlags.NoHeader; // audio streams are added as they are encountered

    public static int Probe(ReadOnlySpan<byte> d)
    {
        if (d.Length < 5) return 0;
        int markerPos = 0, matches = 0, secondary = 0;
        bool firstMatch = false;
        if (Second720pProfile(d) is not null)
        {
            matches = 1;
            firstMatch = true;
        }
        for (int i = 0; i < d.Length - 4; i++)
        {
            uint state = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(i, 4));
            if ((state & 0x0007f840) != 0x00070000) continue;
            // any section header, also with seq/chan num != 0, should appear around every 12000 bytes, at least 10 per frame
            if ((state & 0xff07ff7f) == 0x1f07003f)
            {
                secondary++;
                if ((state & 0xffffff7f) == 0x1f07003f)
                {
                    matches++;
                    if (i == 0) firstMatch = true;
                }
            }
            if (state is 0x003f0700 or 0xff3f0700) markerPos = i;
            if (state == 0xff3f0701 && i - markerPos == 80) matches++;
        }
        if (matches == 0 || d.Length / matches >= 1024 * 1024) return 0;
        return matches > 4 || firstMatch || secondary >= 10 && d.Length / secondary < 24000 ? 75 : 25;
    }

    /// <summary>dv_second_720p_picture_profile: channels 2-3 start a picture in 720p, but are part of a 1080 frame.</summary>
    private static DvProfile? Second720pProfile(ReadOnlySpan<byte> d)
    {
        if (d.Length < DvProfile.ProbeBytes || (BinaryPrimitives.ReadUInt32BigEndian(d) & 0xffffff7f) != 0x1f03003f || d[80 * 5 + 48] != DvProfile.VideoSource) return null;
        return DvProfile.Find(null, null, d, DvProfile.ProbeBytes) is { Height: 720 } p ? p : null;
    }

    public override void ReadHeader()
    {
        _dv = new DvPacketizer(NewStream);
        long markerPos = 0, start = IO.Position;
        uint state = IO.ReadU32BE();
        if ((state & 0xffffff7f) == 0x1f03003f)
        {
            IO.Seek(start);
            int n = IO.ReadExact(_buf.AsSpan(0, DvProfile.ProbeBytes));
            _dv.Profile = Second720pProfile(_buf.AsSpan(0, n));
            IO.Seek(_dv.Profile is not null ? start : start + 4);
        }
        if (_dv.Profile is null)
        {
            while ((state & 0xffffff7f) != 0x1f07003f)
            {
                if (IO.Eof) throw SharpFFException.InvalidData("Cannot find DV header.");
                if (state is 0x003f0700 or 0xff3f0700) markerPos = IO.Position;
                if (state == 0xff3f0701 && IO.Position - markerPos == 80)
                {
                    if (IO.Position >= 163) IO.Skip(-163); // C ignores that this can fail
                    state = IO.ReadU32BE();
                    break;
                }
                state = state << 8 | IO.ReadByte();
            }
            start = IO.Position - 4;
            BinaryPrimitives.WriteUInt32BigEndian(_buf, state);
            if (IO.ReadExact(_buf.AsSpan(4, DvProfile.ProbeBytes - 4)) < DvProfile.ProbeBytes - 4) throw SharpFFException.InvalidData("truncated DV header");
            IO.Seek(start);
            _dv.Profile = DvProfile.Find(null, null, _buf, DvProfile.ProbeBytes) ?? throw SharpFFException.InvalidData("Can't determine profile of DV input stream.");
        }
        var p = _dv.Profile;
        BitRate = p.BitRate;
        _dv.Video.Par.FrameRate = p.FrameRate;
        if (!IO.CanSeek) return;
        start = IO.Position;
        if (IO.ReadExact(_buf.AsSpan(0, 3 * 80)) == 3 * 80)
        {
            if (Timecode(_buf, p) is { } tc) Meta.Set(Metadata, "timecode", tc);
            else Log.Error("Detected timecode is invalid");
        }
        IO.Seek(start);
    }

    /// <summary>dv_extract_timecode and av_timecode_make_smpte_tc_string2.</summary>
    private static string? Timecode(ReadOnlySpan<byte> frame, DvProfile p)
    {
        // the standard copies of this DIF sequence first, then the legacy subcode blocks 0 and 6
        foreach (int at in (ReadOnlySpan<int>)[80 + 6 + 24, 160 + 6 + 24, 80 + 6 + 40, 160 + 6 + 40, 80 + 6, 160 + 6])
        {
            if (frame[at] != DvProfile.Timecode) continue;
            uint t = BinaryPrimitives.ReadUInt32BigEndian(frame[(at + 1)..]);
            bool drop = (t & 1 << 30) != 0 && p.LtcDivisor is not (25 or 50);
            int ff = Bcd(t >> 24 & 0x3f);
            if (p.FrameRate.Num > 30L * p.FrameRate.Den) ff <<= 1;
            return $"{Bcd(t & 0x3f):00}:{Bcd(t >> 8 & 0x7f):00}:{Bcd(t >> 16 & 0x7f):00}{(drop ? ';' : ':')}{ff:00}";
        }
        return null;

        static int Bcd(uint b) => (b & 15) > 9 || b >> 4 > 9 ? 0 : (int)((b & 15) + 10 * (b >> 4));
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (_dv.GetAudio(pkt)) return true;
        if (_dv.Profile is not { } p) throw SharpFFException.InvalidData("no DV profile");
        long position = IO.Position;
        // the rest of a truncated last frame keeps the data of the previous one, like in C
        if (IO.ReadExact(_buf.AsSpan(0, p.FrameSize)) <= 0) return false;
        _dv.Produce(pkt, _buf.AsSpan(0, p.FrameSize), position);
        return true;
    }

    public override bool Seek(int streamIndex, long ts, SeekFlags flags)
    {
        if (_dv.Profile is not { } p) return false;
        var video = _dv.Video.TimeBase;
        if (streamIndex != _dv.Video.Index) ts = MathUtil.RescaleQ(ts, Streams[streamIndex].TimeBase, video);
        long offset = p.FrameSize * MathUtil.RescaleQ(ts, video, p.TimeBase);
        long size = IO.Length - DataOffset;
        long max = (size - 1) / p.FrameSize * p.FrameSize;
        if (size >= 0 && offset > max) offset = max;
        else if (offset < 0) offset = 0;
        ts = MathUtil.RescaleQ(offset / p.FrameSize, p.TimeBase, video);
        IO.Seek(offset + DataOffset);
        _dv.Reset(ts);
        return true;
    }
}
