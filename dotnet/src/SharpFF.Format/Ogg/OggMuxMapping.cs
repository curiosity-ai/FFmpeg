// Port of libavformat/ogg/muxer.h and ogg/muxer/{flac,opus,speex,theora,vorbis,vp8}.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Vorbis;
using SharpFF.Format.LosslessAudio;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

/// <summary>OGGPage.</summary>
internal sealed class OggPage
{
    public const int MaxSize = 65025;

    public long StartGranule, Granule;
    public int Stream, Flags, SegCount, Size;
    /// <summary>Holds header packets, which precede all data pages.</summary>
    public bool Header;
    public readonly byte[] Segments = new byte[255], Data = new byte[MaxSize];
}

/// <summary>Pre-roll kept before the start of a link cut mid-stream.</summary>
internal enum OggStartPreroll
{
    None,
    /// <summary>StartPrerollUs, for the decoder to converge.</summary>
    Duration,
    /// <summary>The last packet before the start: the granule of the first page trims the next one.</summary>
    Primer,
}

/// <summary>OGGStreamContext.</summary>
internal sealed class OggMuxStream(OggMuxMapping mapping)
{
    public readonly OggMuxMapping Mapping = mapping;
    public uint PageCounter, Serial;
    public readonly byte[]?[] Header = new byte[]?[3];
    /// <summary>The timestamp of a granule is its high part, above GranuleShift bits, plus its GranuleDeltaMask bits.</summary>
    public int GranuleShift;
    public long GranuleDeltaMask;
    /// <summary>Bits all clear on keyframes, 0 when no granule marks one.</summary>
    public long GranuleKeyMask;
    /// <summary>Added to the end timestamp of a packet when the mapping has no granules of its own.</summary>
    public int PacketGranuleOffset;
    /// <summary>Start trim of the input headers, the encoder priming.</summary>
    public int CodecStartTrim;
    public int PageCount;
    public OggPage Page = null!;
    public long LastGranule;
    public bool PacketSeen, Rebased, LinkStartPending;
    /// <summary>Input timestamp at which the current link starts presenting.</summary>
    public long LinkPtsOffset;
    /// <summary>End of the first packet of a later link, which the second one anchors to.</summary>
    public long LinkAnchor = FFConst.NoPts;
    /// <summary>End of the previous audio packet in its link.</summary>
    public long NextLinkPts = FFConst.NoPts;
    public long EndTrim;
    /// <summary>EndTrim comes from side data, not from a short duration.</summary>
    public bool EndTrimSignalled;
    /// <summary>No packet of the link is written yet.</summary>
    public bool StartPending;
    /// <summary>The header pages are held until the start trim of the link is written in them.</summary>
    public bool HeadersHeld;
    public long CodedStart = FFConst.NoPts, LastDroppedPts;
    /// <summary>Samples the input decoder still skips before the start.</summary>
    public long StartSkip;
    /// <summary>Positive start offset until a second packet arrives.</summary>
    public long StartOffset;
    public Packet? Primer;
    /// <summary>Start trim in the granule of the open first page, ended by the next packet.</summary>
    public long StartPageTrim;
    public int StartPrimerSegments, DroppedPackets;
    public long DroppedSamples;

    public long ToTimestamp(long granule) => (granule >> GranuleShift) + (granule & GranuleDeltaMask);
}

/// <summary>OGGMuxerMapping; one object per stream and link, which holds the state of the mapping.</summary>
internal abstract class OggMuxMapping
{
    public virtual bool OptionalExtraData => false;
    public virtual bool NewLinks => true;
    public virtual OggStartPreroll StartPreroll => OggStartPreroll.None;
    public virtual long StartPrerollUs => 0;
    public virtual int MaxStartTrim => 0;
    /// <summary>Builds the header packets, adjusting the time base when the codec sets its own.</summary>
    public abstract void Init(OggMuxer m, MediaStream st, OggMuxStream os);
    public virtual bool HasStartTrim => false;
    public virtual void SetStartTrim(OggMuxStream os, long trim) { }
    /// <summary>Why a new link cannot start with this packet, or null.</summary>
    public virtual string? NewLinkRefused(MediaStream st, Packet pkt, byte[]? newExtraData) => null;
    public virtual bool HasPacketGranule => false;
    public virtual long PacketGranule(OggMuxStream os, Packet pkt, long pts) => 0;
    /// <summary>The duration of packets can be read from their data; PacketSamples is then called on every packet, in order.</summary>
    public virtual bool HasPacketSamples => false;
    public virtual int PacketSamples(Packet pkt) => -1;

    public static OggMuxMapping? Create(CodecId id) => id switch
    {
        CodecId.Flac => new FlacMapping(), CodecId.Opus => new OpusMapping(), CodecId.Speex => new SpeexMapping(),
        CodecId.Theora => new TheoraMapping(), CodecId.Vorbis => new VorbisMapping(), CodecId.Vp8 => new Vp8Mapping(), _ => null,
    };

    /// <summary>ff_ogg_write_vorbiscomment; converts the metadata of the stream in place.</summary>
    protected static byte[] Comment(OggMuxer m, MediaStream st, ReadOnlySpan<byte> prefix, bool framing, List<Chapter>? chapters = null)
    {
        VorbisComment.ToNative(st.Metadata);
        var c = VorbisComment.Write(st.Metadata, m.BitExact ? "ffmpeg" : "Lavf", chapters);
        var d = new byte[prefix.Length + c.Length + (framing ? 1 : 0)];
        prefix.CopyTo(d);
        c.CopyTo(d, prefix.Length);
        if (framing) d[^1] = 1;
        return d;
    }

    /// <summary>ff_ogg_build_xiph_headers.</summary>
    protected static void XiphHeaders(OggMuxer m, MediaStream st, OggMuxStream os, int firstSize, ReadOnlySpan<byte> commentPrefix, bool framing)
    {
        Span<Range> h = stackalloc Range[3];
        var e = st.Par.ExtraData.AsSpan();
        if (!Xiph.SplitHeaders(e, firstSize, h) || e[h[0]].Length < firstSize) throw SharpFFException.InvalidData("Extradata corrupted");
        os.Header[0] = e[h[0]].ToArray();
        os.Header[2] = e[h[2]].ToArray();
        os.Header[1] = Comment(m, st, commentPrefix, framing);
    }

    private sealed class FlacMapping : OggMuxMapping
    {
        public override void Init(OggMuxer m, MediaStream st, OggMuxStream os)
        {
            if (st.Par.ExtraData.Length < 34) throw SharpFFException.InvalidArgument("Error writing FLAC headers");
            os.Header[0] = [0x7F, .. "FLAC"u8, 1, 0, 0, 1, .. "fLaC"u8, 0, 0, 0, 34, .. st.Par.ExtraData.AsSpan(0, 34)];
            var c = os.Header[1] = Comment(m, st, [0x84, 0, 0, 0], false);
            int n = c.Length - 4;
            (c[1], c[2], c[3]) = ((byte)(n >> 16), (byte)(n >> 8), (byte)n);
        }
    }

    private sealed class SpeexMapping : OggMuxMapping
    {
        public override bool NewLinks => false;

        public override void Init(OggMuxer m, MediaStream st, OggMuxStream os)
        {
            if (st.Par.ExtraData.Length < 80) throw SharpFFException.InvalidData("Error writing Speex headers");
            var h = os.Header[0] = st.Par.ExtraData[..80];
            h.AsSpan(68, 4).Clear(); // extra_headers
            os.Header[1] = Comment(m, st, default, false);
        }
    }

    private sealed class OpusMapping : OggMuxMapping
    {
        public override OggStartPreroll StartPreroll => OggStartPreroll.Duration;
        public override long StartPrerollUs => 400000; // OPUS_SEEK_PREROLL_US
        public override int MaxStartTrim => ushort.MaxValue;
        public override bool HasStartTrim => true;
        public override bool HasPacketSamples => true;

        public override void Init(OggMuxer m, MediaStream st, OggMuxStream os)
        {
            OggDemuxer.SetPts(st, 1, 48000);
            var e = st.Par.ExtraData;
            // The identification header is alone on the first page, which it must complete
            if (e.Length is < 19 or >= OggPage.MaxSize) throw SharpFFException.InvalidData("Error writing Opus headers");
            os.Header[0] = [.. e];
            os.Header[1] = Comment(m, st, "OpusTags"u8, false, m.Chapters);
            os.PacketGranuleOffset = os.CodecStartTrim = BinaryPrimitives.ReadUInt16LittleEndian(e.AsSpan(10));
        }

        public override int PacketSamples(Packet pkt) => OpusPacket.Samples(pkt.Data);

        public override void SetStartTrim(OggMuxStream os, long trim)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(os.Header[0].AsSpan(10), unchecked((ushort)trim));
            os.PacketGranuleOffset = (int)trim;
        }
    }

    private sealed class VorbisMapping : OggMuxMapping
    {
        private VorbisPacketParser? _parser;
        /// <summary>A packet was parsed: the next count is exact.</summary>
        private bool _windowKnown;

        public override OggStartPreroll StartPreroll => OggStartPreroll.Primer;
        public override bool HasPacketSamples => true;

        public override void Init(OggMuxer m, MediaStream st, OggMuxStream os)
        {
            XiphHeaders(m, st, os, 30, "\u0003vorbis"u8, true);
            _parser = VorbisPacketParser.Create(st.Par.ExtraData);
            _parser?.Reset();
        }

        public override int PacketSamples(Packet pkt)
        {
            if (_parser is null) return -1;
            int n = _parser.PacketDuration(pkt.Data, out int header);
            if (header != 0) n = -1;
            // The window before the first packet is a guess: a longer duration tells a longer window
            if (!_windowKnown && pkt.Duration > n) n = -1;
            _windowKnown = true;
            return n;
        }
    }

    private sealed class TheoraMapping : OggMuxMapping
    {
        private int _revision;
        private long _lastKeyPts;

        public override void Init(OggMuxer m, MediaStream st, OggMuxStream os)
        {
            XiphHeaders(m, st, os, 42, [0x81, .. "theora"u8], false);
            var h = os.Header[0].AsSpan();
            uint den = BinaryPrimitives.ReadUInt32BigEndian(h[22..]), num = BinaryPrimitives.ReadUInt32BigEndian(h[26..]);
            if (st.TimeBase.Num != num || st.TimeBase.Den != den) OggDemuxer.SetPts(st, num, den);
            // KFGSHIFT is the width of the count of frames since the last keyframe in the granule
            os.GranuleShift = (h[40] & 3) << 3 | h[41] >> 5;
            os.GranuleKeyMask = os.GranuleDeltaMask = (1L << os.GranuleShift) - 1;
            _revision = h[9];
        }

        public override string? NewLinkRefused(MediaStream st, Packet pkt, byte[]? e)
        {
            if (e is null) return pkt.IsKey ? null : "New Theora links must start on a keyframe";
            Span<Range> r = stackalloc Range[3];
            if (!Xiph.SplitHeaders(e, 42, r) || e.AsSpan()[r[0]] is not { Length: >= 42 } h) return null;
            var tb = new Rational(BinaryPrimitives.ReadInt32BigEndian(h[26..]), BinaryPrimitives.ReadInt32BigEndian(h[22..]));
            return Rational.Compare(st.TimeBase, tb) != 0 ? "New Theora links cannot change the frame rate" : null;
        }

        public override bool HasPacketGranule => true;

        public override long PacketGranule(OggMuxStream os, Packet pkt, long pts)
        {
            if (_revision >= 1) pts += pkt.Duration;
            if (pkt.IsKey) _lastKeyPts = pts;
            int count = (int)(pts - _lastKeyPts);
            if (count >= 1L << os.GranuleShift)
            {
                _lastKeyPts += count;
                count = 0;
            }
            return _lastKeyPts << os.GranuleShift | (long)count;
        }
    }

    private sealed class Vp8Mapping : OggMuxMapping
    {
        public override bool OptionalExtraData => true;
        public override bool NewLinks => false;

        public override void Init(OggMuxer m, MediaStream st, OggMuxStream os)
        {
            var h = os.Header[0] = new byte[26];
            "OVP80"u8.CopyTo(h);
            h[5] = h[6] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(8), (ushort)st.Par.Width);
            BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(10), (ushort)st.Par.Height);
            var sar = st.SampleAspectRatio;
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(12), sar.Num << 8);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(15), sar.Den << 8);
            // OggVP8 requires pts to increase by 1 per visible frame
            if (st.RealFrameRate is { Num: > 0, Den: > 0 } r) OggDemuxer.SetPts(st, (uint)r.Den, (uint)r.Num);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(18), st.TimeBase.Den);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(22), st.TimeBase.Num);
            if (st.Metadata.Count > 0) os.Header[1] = Comment(m, st, [.. "OVP80"u8, 2, 0x20], false);
            // The timestamp, 2 bits of inverse count and 27 bits of distance to the last keyframe, 3 reserved bits
            os.GranuleShift = 32;
            os.GranuleKeyMask = 0x07ffffffL << 3;
        }

        public override bool HasPacketGranule => true;

        public override long PacketGranule(OggMuxStream os, Packet pkt, long pts)
        {
            bool visible = pkt.Size > 0 && (pkt.Data[0] >> 4 & 1) != 0;
            pts += pkt.Duration;
            long inv = os.LastGranule >> 30 & 3;
            inv = visible ? 3 : inv == 3 ? 0 : inv + 1;
            long dist = pkt.IsKey ? 0 : (os.LastGranule >> 3 & 0x07ffffff) + 1;
            return pts << 32 | inv << 30 | dist << 3;
        }
    }
}
