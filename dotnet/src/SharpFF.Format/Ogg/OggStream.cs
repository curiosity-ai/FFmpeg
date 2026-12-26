// Port of libavformat/ogg/demuxer.h (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Ogg;

/// <summary>struct ogg_stream.</summary>
internal sealed class OggStream
{
    public const int FlagCont = 1, FlagBos = 2, FlagEos = 4;
    public const long NoGranule = -1;
    private const int InitialSize = OggDemuxer.MaxPageSize;

    public byte[] Buf = new byte[InitialSize + FFConst.InputPadding];
    public int BufPos, PStart, PSize;
    public PacketFlags PFlags;
    public uint PDuration;
    public uint Serial;
    /// <summary>All granules are the unsigned values of C in a long.</summary>
    public long Granule, StartGranule = NoGranule;
    public long LastPts, LastDts;
    /// <summary>File offsets of: the first page of the current packet, the current page, and the first page needed to read the last timed page again.</summary>
    public long SyncPos, PagePos, ReplayPos;
    public int Flags;
    public OggMapping? Mapping;
    /// <summary>-1 before the first packet, then whether headers are expected.</summary>
    public int Header = -1;
    public int SegCount, SegPos;
    /// <summary>First segment not discarded after a seek.</summary>
    public int FirstSeg;
    public byte[] Segments = new byte[255];
    /// <summary>The packet goes on in the next page.</summary>
    public bool Incomplete;
    /// <summary>The current packet is the first one starting in the page / the last one completed in it.</summary>
    public bool PageStart, PageEnd;
    public bool KeyframeSeek;
    /// <summary>Timestamp the last seek gave the stream in the generic layer, until it returns a packet.</summary>
    public long LandDts = FFConst.NoPts;
    public int GotStart;
    /// <summary>No packet was timed yet since a read that began at the start of the stream.</summary>
    public bool AtStart = true;
    public bool GotData;
    public int HeaderCount;
    public int StartTrimming, EndTrimming;
    /// <summary>Set after a chained link replaced this stream.</summary>
    public bool Replace;
    public byte[]? NewMetadata, NewExtraData;
    public object? Private;

    /// <summary>The packet, with everything after it in the buffer (at least the input padding).</summary>
    public ReadOnlySpan<byte> At(int offset = 0) => Buf.AsSpan(PStart + offset);
    public ReadOnlySpan<byte> Packet => Buf.AsSpan(PStart, PSize);
    public T State<T>() where T : class => (T)Private!;

    /// <summary>buf_realloc; moves the unread data to the front of the buffer where that is cheap.</summary>
    public void Reserve(int size)
    {
        int capacity = Buf.Length - FFConst.InputPadding;
        if (capacity - BufPos >= size) return;
        if (PStart > capacity / 2)
        {
            Buf.AsSpan(PStart, BufPos - PStart).CopyTo(Buf);
            BufPos -= PStart;
            PStart = 0;
            if (capacity - BufPos >= size) return;
        }
        if (capacity > int.MaxValue / 4) throw SharpFFException.InvalidData("Ogg packet too large");
        Array.Resize(ref Buf, 2 * capacity + FFConst.InputPadding);
    }

    /// <summary>One stream of ogg_save: the returned copy keeps the buffers, this stream goes on with new ones.</summary>
    public OggStream Save()
    {
        var old = (OggStream)MemberwiseClone();
        Buf = new byte[old.Buf.Length];
        old.Buf.AsSpan(0, BufPos).CopyTo(Buf);
        Segments = (byte[])old.Segments.Clone();
        NewMetadata = NewExtraData = null;
        return old;
    }

    /// <summary>One stream of ogg_reset.</summary>
    public void Reset(bool atStart)
    {
        BufPos = PStart = PSize = 0;
        Granule = -1;
        LastPts = atStart ? 0 : FFConst.NoPts;
        LastDts = FFConst.NoPts;
        SyncPos = -1;
        PagePos = ReplayPos = 0;
        SegCount = SegPos = 0;
        Incomplete = GotData = false;
        AtStart = atStart;
        StartTrimming = EndTrimming = 0;
        NewMetadata = NewExtraData = null;
    }
}

/// <summary>struct ogg_codec: how a codec is mapped into Ogg. Errors are exceptions.</summary>
internal abstract class OggMapping
{
    public abstract ReadOnlySpan<byte> Magic { get; }
    /// <summary>False when the packet is not a header.</summary>
    public abstract bool Header(OggDemuxer d, int idx, OggStream os);
    /// <summary>Returns true for a header of a chained bitstream, which is skipped.</summary>
    public virtual bool Packet(OggDemuxer d, int idx, OggStream os) => false;
    /// <summary>Translates a granule into a timestamp; dts only changes when it is known.</summary>
    public virtual long GranuleToPts(OggStream os, long granule, ref long dts) => dts = granule;
    /// <summary>The granule is the start time of the packet instead of its end time.</summary>
    public virtual bool GranuleIsStart => false;
    public virtual int HeaderCount => 0;
    /// <summary>Packets the decoder takes after a seek before it outputs anything (0 or 1).</summary>
    public virtual int PrimingPackets => 0;
}
