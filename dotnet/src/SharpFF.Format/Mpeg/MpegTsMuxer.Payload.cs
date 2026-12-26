// Port of the payload preparation of libavformat/mpegtsenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Format.Mpeg;

internal sealed partial class MpegTsMuxer
{
    private static ReadOnlySpan<byte> LongStartCode => [0, 0, 0, 1];
    private static ReadOnlySpan<byte> H264Aud => [9, 0xF0];
    private static ReadOnlySpan<byte> HevcAud => [35 << 1, 1, 0x50];

    /// <summary>check_h26x_startcode.</summary>
    private static void CheckStartCode(TsStream ts, ReadOnlySpan<byte> d)
    {
        if (d.Length >= 5 && (d.StartsWith(LongStartCode) || d.StartsWith(LongStartCode[1..]))) return;
        string name = CodecDescriptors.GetName(ts.Codec);
        if (!ts.HasPackets) throw SharpFFException.InvalidData($"{name} bitstream malformed, no startcode found, use the video bitstream filter '{name}_mp4toannexb' to fix it");
        Log.Warn($"{name} bitstream error, startcode missing, size {d.Length}");
    }

    /// <summary>mpegts_check_bitstream.</summary>
    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        ReadOnlySpan<byte> d = pkt.Data;
        var par = st.Par;
        if (par.CodecId is not (CodecId.H264 or CodecId.Hevc or CodecId.Vvc or CodecId.Lcevc) || d.Length < 5 || d.StartsWith(LongStartCode) ||
            d.StartsWith(LongStartCode[1..]) && !(par.ExtraData.Length > 0 && (par.CodecId == CodecId.Vvc ? (par.ExtraData[0] & 0xF8) == 0xF8 : par.ExtraData[0] == 1))) return null;
        if (par.CodecId == CodecId.Lcevc) return BitstreamFilters.Create("lcevc_metadata", [], par.Clone(), st.TimeBase);
        return par.CodecId == CodecId.H264 ? new H264ToAnnexBFilter(par) : par.CodecId == CodecId.Vvc ? new MoreVideo.VvcToAnnexBFilter(par, true) : new HevcToAnnexBFilter(par);
    }

    /// <summary>Annex B parameter sets to repeat in front of key frames, or empty.</summary>
    private static ReadOnlySpan<byte> ExtraData(TsStream ts, bool key)
    {
        var e = ts.St.Par.ExtraData;
        return key && !(e is [not 0, ..] or [_, not 0, ..] or [_, _, > 1, ..]) ? e : [];
    }

    private ReadOnlySpan<byte> PrefixAud(scoped ReadOnlySpan<byte> aud, ReadOnlySpan<byte> extra, ReadOnlySpan<byte> data)
    {
        var dst = Scratch(checked(4 + aud.Length + extra.Length + data.Length));
        LongStartCode.CopyTo(dst);
        aud.CopyTo(dst[4..]);
        extra.CopyTo(dst[(4 + aud.Length)..]);
        data.CopyTo(dst[(4 + aud.Length + extra.Length)..]);
        return dst;
    }

    /// <summary>All pictures start with an access unit delimiter, IDR pictures also with SPS and PPS.</summary>
    private ReadOnlySpan<byte> PrepareH264(TsStream ts, ReadOnlySpan<byte> buf, bool key)
    {
        CheckStartCode(ts, buf);
        var extra = ExtraData(ts, key);
        int p = 0, aud = -1, audEnd = 0, type;
        uint state = uint.MaxValue;
        do
        {
            p = StartCode.Find(buf, p, ref state);
            type = (int)(state & 0x1F);
            if (type == 7) extra = [];
            if (type == 9) (aud, audEnd) = (Math.Max(p - 4, 0), Math.Min(p + 1, buf.Length));
        }
        while (p < buf.Length && type is not (5 or 1) && (extra.Length > 0 || aud < 0));
        if (type != 5) extra = [];
        if (aud < 0) return PrefixAud(H264Aud, extra, buf);
        if (extra.Length == 0) return buf;
        // move the delimiter to the start of the frame and put the parameter sets after it
        var dst = Scratch(checked(buf.Length + 1 + extra.Length));
        int n = audEnd - aud;
        dst[0] = 0;
        buf[aud..audEnd].CopyTo(dst[1..]);
        extra.CopyTo(dst[(1 + n)..]);
        buf[..aud].CopyTo(dst[(1 + n + extra.Length)..]);
        buf[audEnd..].CopyTo(dst[(1 + audEnd + extra.Length)..]);
        return dst;
    }

    private ReadOnlySpan<byte> PrepareHevc(TsStream ts, ReadOnlySpan<byte> buf, bool key)
    {
        CheckStartCode(ts, buf);
        var extra = ExtraData(ts, key);
        int p = 0, type;
        uint state = uint.MaxValue;
        do
        {
            p = StartCode.Find(buf, p, ref state);
            type = (int)(state & 0x7E) >> 1;
            if (type == 32) extra = [];
        }
        while (p < buf.Length && type != 35 && type >= 32);
        if (type is < 16 or >= 24) extra = [];
        return type == 35 ? buf : PrefixAud(HevcAud, extra, buf);
    }

    private ReadOnlySpan<byte> PrepareVvc(TsStream ts, ReadOnlySpan<byte> buf, bool key)
    {
        CheckStartCode(ts, buf);
        var extra = ExtraData(ts, key);
        int p = 0, type;
        uint state = uint.MaxValue;
        do
        {
            p = StartCode.Find(buf, p, ref state);
            type = (int)(state >> 11 & 0x1F);
            if (type == 14) extra = [];
        }
        while (p < buf.Length && type != 20 && type >= 12);
        if (type >= 12) extra = [];
        return type == 20 ? buf : PrefixAud([0, 20 << 3 | 1, (byte)(key ? 0xA8 : 0x28)], extra, buf);
    }

    private static ReadOnlySpan<ushort> OpusDurations =>
        [480, 960, 1920, 2880, 480, 960, 1920, 2880, 480, 960, 1920, 2880, 480, 960, 480, 960,
         120, 240, 480, 960, 120, 240, 480, 960, 120, 240, 480, 960, 120, 240, 480, 960];

    /// <summary>Adds the Opus control header.</summary>
    private ReadOnlySpan<byte> PrepareOpus(TsStream ts, Packet pkt, out int samples)
    {
        var buf = pkt.Data;
        samples = 0;
        if (buf.Length < 2) throw SharpFFException.InvalidData("Opus packet too short");
        if (BinaryPrimitives.ReadUInt16BigEndian(buf) >> 5 == 0x3FF)
        {
            Log.Warn("Got MPEG-TS formatted Opus data, unhandled");
            return buf;
        }
        int frames = (buf[0] & 3) switch { 0 => 1, 3 => buf[1] & 63, _ => 2 };
        samples = frames * OpusDurations[buf[0] >> 3];
        if (samples > 5760)
        {
            Log.Warn("Opus packet duration > 120 ms, invalid");
            samples = 0;
        }
        int trimEnd = 0;
        if (pkt.GetSideData(PacketSideDataType.SkipSamples) is { Length: >= 10 } skip && ts.St.Par.SampleRate > 0)
            trimEnd = (int)(BinaryPrimitives.ReadUInt32LittleEndian(skip.AsSpan(4)) * 48000u / (uint)ts.St.Par.SampleRate);
        bool trimStart = ts.PendingTrim != 0;
        var dst = Scratch(buf.Length + 3 + buf.Length / 255 + (trimStart ? 2 : 0) + (trimEnd != 0 ? 2 : 0));
        dst[0] = 0x7F;
        dst[1] = (byte)(0xE0 | (trimStart ? 0x10 : 0) | (trimEnd != 0 ? 8 : 0));
        int i = 2, n = buf.Length, start = 0;
        for (; n >= 0; n -= 255) dst[i++] = (byte)Math.Min(n, 255);
        if (trimStart)
        {
            start = Math.Min(ts.PendingTrim, samples);
            BinaryPrimitives.WriteUInt16BigEndian(dst[i..], (ushort)start);
            i += 2;
            ts.PendingTrim -= start;
        }
        if (trimEnd != 0)
        {
            BinaryPrimitives.WriteUInt16BigEndian(dst[i..], (ushort)Math.Min(trimEnd, samples - start));
            i += 2;
        }
        buf.CopyTo(dst[i..]);
        return dst;
    }

    /// <summary>Body of the DVB AC-3 descriptor from the first frame header, or null when it is not valid.</summary>
    private static byte[]? ParseAc3(ReadOnlySpan<byte> d)
    {
        if (d.Length < 8 || d[0] != 0x0B || d[1] != 0x77) return null;
        int bsid = d[5] >> 3, mode = d[5] & 7, channels = d[6] >> 5;
        if (bsid > 10 || d[4] >> 6 == 3 || (d[4] & 0x3F) > 37) return null;
        int surround = channels == 2 ? d[6] >> 3 & 3 : 0;
        int count = channels switch { 0 => 1, 1 => 0, 2 => surround == 2 ? 3 : 2, _ => 4 };
        bool full = !(mode is 1 or 4 || mode == 7 && count == 0);
        return [0xC0, (byte)((full ? 0x40 : 0) | mode << 3 | count), (byte)bsid];
    }
}
