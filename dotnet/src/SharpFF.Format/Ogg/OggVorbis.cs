// Port of libavformat/ogg/demuxer/vorbis.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Vorbis;
using SharpFF.Format.LosslessAudio;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

/// <summary>Collects the three headers that Vorbis and Theora streams start with, and checks their order in later links.</summary>
internal class XiphHeaders
{
    internal enum Type { Data, Id, Comment, Setup, Reserved }

    public readonly byte[]?[] Packets = new byte[]?[3];
    private Type _last;

    public bool Complete => Packets[0] is not null && Packets[1] is not null && Packets[2] is not null;

    /// <summary>Packs the headers with Xiph lacing and forgets them.</summary>
    public byte[] Pack()
    {
        int n0 = Packets[0]!.Length, n1 = Packets[1]!.Length, n2 = Packets[2]!.Length;
        long size = 3L + n0 / 255 + n1 / 255 + n0 + n1 + n2;
        if (size > int.MaxValue / 2) throw SharpFFException.InvalidData("headers too large");
        var d = new byte[size];
        d[0] = 2;
        int o = 1;
        foreach (int n in (ReadOnlySpan<int>)[n0, n1])
        {
            d.AsSpan(o, n / 255).Fill(255);
            o += n / 255;
            d[o++] = (byte)(n % 255);
        }
        for (int i = 0; i < 3; i++)
        {
            Packets[i]!.CopyTo(d, o);
            o += Packets[i]!.Length;
            Packets[i] = null;
        }
        return d;
    }

    /// <summary>vorbis_check_packet_order / theora_check_packet_order: an incomplete or misordered set of headers is dropped.</summary>
    public bool CheckOrder(Type type)
    {
        string? error = null;
        switch (type)
        {
            case Type.Reserved: return true;
            case Type.Data:
                if (_last is Type.Id or Type.Comment) error = "data packet before the setup header";
                break;
            case Type.Id:
                if (_last is Type.Id or Type.Comment) error = "identification header before the setup header";
                break;
            case Type.Comment:
                if (_last != Type.Id) error = "comment header without identification header";
                break;
            case Type.Setup:
                if (_last != Type.Comment) error = "setup header without comment header";
                break;
        }
        if (error is not null) Log.Warn($"Invalid chained stream headers: {error}, discarding them");
        if (error is not null || type == Type.Id) Array.Clear(Packets);
        _last = error is not null && type != Type.Id ? Type.Data : type;
        return error is null;
    }
}

internal sealed class OggVorbis : OggMapping
{
    private sealed class Priv : XiphHeaders
    {
        public VorbisPacketParser? Parser;
        public long BosPagePos, LastPageGranule;
        public int TsOffset;
        public long EosPageDuration;
        /// <summary>Samples before time zero, trimmed after the priming packet.</summary>
        public int StartTrim;
        public bool InitialLinkStarted;
    }

    public override ReadOnlySpan<byte> Magic => "\u0001vorbis"u8;
    public override int HeaderCount => 3;
    public override int PrimingPackets => 1;

    private static void ParseHeader(MediaStream st, ReadOnlySpan<byte> p)
    {
        if (p.Length != 30 || BinaryPrimitives.ReadInt32LittleEndian(p[7..]) != 0) throw SharpFFException.InvalidData("invalid Vorbis identification header");
        int channels = p[11], rate = BinaryPrimitives.ReadInt32LittleEndian(p[12..]);
        if (st.Par.ChannelLayout.Channels != 0 && channels != st.Par.ChannelLayout.Channels) throw SharpFFException.NotSupported("Channel change is not supported");
        if (channels != st.Par.ChannelLayout.Channels) st.Par.ChannelLayout = ChannelLayout.Unspecified(channels);
        st.Par.BitRate = BinaryPrimitives.ReadUInt32LittleEndian(p[20..]);
        int bs0 = p[28] & 15, bs1 = p[28] >> 4;
        if (bs0 > bs1 || bs0 < 6 || bs1 > 13 || p[29] != 1) throw SharpFFException.InvalidData("invalid Vorbis identification header");
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Audio, CodecId.Vorbis);
        if (rate <= 0) return;
        if (st.Par.SampleRate != 0 && rate != st.Par.SampleRate) throw SharpFFException.NotSupported("Sample rate change is not supported");
        st.Par.SampleRate = rate;
        OggDemuxer.SetPts(st, 1, (uint)rate);
    }

    private static bool UpdateMetadata(OggDemuxer d, int idx, OggStream os) =>
        os.PSize <= 8 || d.UpdateMetadata(d.Streams[idx], os, os.Buf.AsSpan(os.PStart + 7, os.PSize - 8));

    public override bool Header(OggDemuxer d, int idx, OggStream os)
    {
        var st = d.Streams[idx];
        int type = os.At()[0];
        var priv = (Priv)(os.Private ??= new Priv());
        priv.BosPagePos = -1;
        if ((type & 1) == 0) return priv.Parser is null ? throw SharpFFException.InvalidData("missing Vorbis headers") : false;
        if (type > 5)
        {
            Log.Verbose($"Ignoring packet with unknown type {type}");
            return true;
        }
        if (os.PSize < 1 || priv.Packets[type >> 1] is not null) throw SharpFFException.InvalidData("unexpected Vorbis header");
        if (type > 1 && priv.Packets[0] is null || type > 3 && priv.Packets[1] is null)
            return priv.Parser is null ? throw SharpFFException.InvalidData("missing Vorbis headers") : false;
        var pkt = priv.Packets[type >> 1] = os.Packet.ToArray();
        if (type == 1) ParseHeader(st, pkt);
        else if (type == 3)
        {
            if (UpdateMetadata(d, idx, os) && pkt.Length > 10)
            {
                ReplayGain.Export(st, st.Metadata);
                // drop all metadata we parsed and which is not required by libvorbis
                uint n = unchecked(7 + 4 + BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(7)) + 4 + 1);
                if (n >= 16 && n < (uint)os.PSize)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(pkt.AsSpan((int)n - 5), 0);
                    pkt[n - 1] = 1;
                    priv.Packets[1] = pkt[..(int)n];
                }
            }
        }
        else
        {
            if (priv.Parser is not null || st.Par.ExtraData.Length > 0) throw SharpFFException.InvalidData("repeated Vorbis headers");
            st.Par.ExtraData = priv.Pack();
            priv.Parser = VorbisPacketParser.Create(st.Par.ExtraData);
            if (priv.Parser is null)
            {
                st.Par.ExtraData = [];
                throw new SharpFFException(ErrorCode.Unknown, "invalid Vorbis setup header");
            }
        }
        return true;
    }

    /// <summary>
    /// vorbis_page_start_pts: timestamp of the current packet, the first one of its page, from the page granule and the durations of the
    /// packets that end on it. next is set to the duration of the next packet if it ends on this page.
    /// </summary>
    private static long PageStartPts(OggStream os, VorbisPacketParser vp, ref int next)
    {
        long duration = os.PDuration;
        int first = os.PStart + os.PSize, last = first, pos = first;
        for (int seg = os.SegPos; seg < os.SegCount; seg++)
        {
            pos += os.Segments[seg];
            if (os.Segments[seg] == 255 || pos == last) continue;
            int n = vp.PacketDuration(os.Buf.AsSpan(last, 1), out _);
            if (n < 0)
            {
                duration = os.Granule;
                break;
            }
            if (last == first) next = n;
            duration += n;
            last = pos;
        }
        vp.PacketDuration(os.At()[..1], out _); // back to the state after the current packet
        return unchecked(os.Granule - duration);
    }

    public override bool Packet(OggDemuxer d, int idx, OggStream os)
    {
        var priv = os.State<Priv>();
        var st = d.Streams[idx];
        if (os.PSize == 0 || priv.Parser is not { } vp) throw SharpFFException.InvalidData("invalid Vorbis packet");
        bool eos = (os.Flags & OggStream.FlagEos) != 0;
        // The page of the first data packet is identified by its position, which stays stable when probing rescans it
        if (priv.BosPagePos < 0) priv.BosPagePos = os.PagePos;
        bool bos = os.PageStart && os.PagePos == priv.BosPagePos;
        if (bos || os.PageStart && os.LastPts == FFConst.NoPts)
        {
            vp.Reset();
            priv.StartTrim = 0;
        }
        if (bos) priv.LastPageGranule = 0;
        // The priming packet returns no samples, so the packet after it carries the start trim
        os.StartTrimming = os.PagePos == priv.BosPagePos ? priv.StartTrim : 0;
        priv.StartTrim = 0;

        int duration = vp.PacketDuration(os.At()[..1], out int header);
        if (duration < 0)
        {
            os.PFlags |= PacketFlags.Corrupt;
            return false;
        }
        os.PDuration = (uint)duration;
        // Only shifts timestamps: the decoder discards the priming samples itself
        if (priv.TsOffset == 0) priv.TsOffset = duration;

        if (bos)
        {
            long firstPts = FFConst.NoPts, trim = 0;
            int overlap = 0;
            if (!eos && os.Granule > 0) firstPts = PageStartPts(os, vp, ref overlap);
            if (firstPts != FFConst.NoPts) trim = unchecked(-firstPts - duration);
            // Vorbis I A.2 limits the start trim to the overlap of the first two audio packets
            if (trim > 0 && trim <= overlap)
            {
                priv.StartTrim = (int)trim;
                os.LastPts = os.LastDts = firstPts;
                d.SetStartTime(idx, 0);
                // The packets of this page are indexed before zero, and the primer may start on an earlier page
                if (!priv.InitialLinkStarted) st.PacketIndex.Add(os.SyncPos, 0, 0, 0, IndexFlags.Keyframe);
            }
            else
            {
                if (os.LastPts != FFConst.NoPts)
                {
                    if (d.SetStartTime(idx, os.LastPts) && st.Duration != FFConst.NoPts) st.Duration -= st.StartTime;
                    os.LastPts -= priv.TsOffset;
                }
                if (os.LastDts != FFConst.NoPts) os.LastDts -= priv.TsOffset;
            }
            priv.InitialLinkStarted = true;
        }
        else if (os.PageStart && os.LastPts == FFConst.NoPts && !eos && os.Granule >= 0)
        {
            int next = 0;
            os.LastPts = os.LastDts = PageStartPts(os, vp, ref next);
        }

        // Broken files may have granule 0 on pages with audio data (ticket 3710)
        if (os.Granule == 0 && duration != 0) os.LastPts = os.LastDts = FFConst.NoPts;

        if (eos)
        {
            int samples = bos ? 0 : duration; // the priming packet returns none
            if (os.PageStart) priv.EosPageDuration = 0;
            if (os.SegPos != os.SegCount) priv.EosPageDuration += samples;
            else
            {
                long skip = unchecked(priv.EosPageDuration + samples - (os.Granule - priv.LastPageGranule));
                if (skip > 0) os.EndTrimming = (int)skip;
            }
        }
        else priv.LastPageGranule = os.Granule;

        // Headers of a chained stream are skipped, and attached as extradata to the first data packet that follows
        bool skipPacket = false;
        switch (header)
        {
            case 1:
                priv.CheckOrder(XiphHeaders.Type.Id);
                ParseHeader(st, os.Packet);
                priv.Packets[0] = os.Packet.ToArray();
                skipPacket = true;
                break;
            case 3:
                if (!priv.CheckOrder(XiphHeaders.Type.Comment)) return true;
                if (!UpdateMetadata(d, idx, os)) throw SharpFFException.InvalidData("invalid Vorbis comment header");
                priv.Packets[1] = os.Packet.ToArray();
                skipPacket = true;
                break;
            case 5:
                if (!priv.CheckOrder(XiphHeaders.Type.Setup)) return true;
                priv.Packets[2] = os.Packet.ToArray();
                skipPacket = true;
                break;
            default:
                priv.CheckOrder(header != 0 ? XiphHeaders.Type.Reserved : XiphHeaders.Type.Data);
                break;
        }
        if (priv.Complete)
        {
            os.NewExtraData = priv.Pack();
            priv.Parser = VorbisPacketParser.Create(os.NewExtraData) ?? throw SharpFFException.InvalidData("Failed to re-initialize Vorbis parser");
            priv.BosPagePos = -1; // set by the next packet
        }
        return skipPacket;
    }
}
