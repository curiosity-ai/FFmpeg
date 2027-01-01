// Port of libavformat/av1dec.c, libavcodec/bsf/av1_frame_merge.c, libavcodec/bsf/av1_metadata.c (temporal delimiters and padding)
// (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec.Av1;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.MoreVideo;

/// <summary>AV1 open bitstream units.</summary>
internal static class Obu
{
    public const int SequenceHeader = 1, TemporalDelimiter = 2, FrameHeader = 3, TileGroup = 4, Metadata = 5, Frame = 6, RedundantFrameHeader = 7, TileList = 8, Padding = 15;
    /// <summary>MAX_OBU_HEADER_SIZE.</summary>
    public const int MaxHeaderSize = 10;

    /// <summary>The size field: up to 8 bytes; false when the data ends in it.</summary>
    private static bool ReadLeb128(ReadOnlySpan<byte> d, ref int pos, out long size)
    {
        size = 0;
        for (int i = 0; i < 8; i++)
        {
            if (pos >= d.Length) return false;
            byte b = d[pos++];
            size |= (long)(b & 127) << (i * 7);
            if ((b & 128) == 0) break;
        }
        return true;
    }

    /// <summary>
    /// parse_obu_header, or read_obu_with_size (<paramref name="sized"/>: the size field must be there, but not the payload).
    /// Returns the size with the header, or -1.
    /// </summary>
    public static int ReadHeader(ReadOnlySpan<byte> d, bool sized, out int type, out int start, out int size)
    {
        (type, start, size) = (0, 1, 0);
        if (d.IsEmpty || (d[0] & 0x80) != 0) return -1;
        type = d[0] >> 3 & 15;
        if ((d[0] & 4) != 0) start++;
        long n;
        if ((d[0] & 2) != 0)
        {
            if (!ReadLeb128(sized ? d[..Math.Min(d.Length, MaxHeaderSize)] : d, ref start, out n)) return -1;
        }
        else if (sized) return -1;
        else n = d.Length - start;
        if (start > d.Length || n < 0 || n + start > int.MaxValue || !sized && n + start > d.Length) return -1;
        size = (int)n;
        return size + start;
    }

    /// <summary>cbs_av1_read_unit and cbs_av1_write_obu: a checked unit with a size field and without superfluous zeros at its end.</summary>
    public static void Write(ObuBuffer o, Av1Rewriter cbs, ReadOnlySpan<byte> unit, int start)
    {
        var head = cbs.Rewrite(unit, start, out int rest);
        var data = unit[rest..];
        o.Add((byte)(unit[0] & 0x7c | 2));
        if ((unit[0] & 4) != 0) o.Add(unit[1]);
        for (uint n = (uint)(head.Length + data.Length); ; n >>= 7)
        {
            o.Add((byte)(n & 127 | (n > 127 ? 128u : 0)));
            if (n <= 127) break;
        }
        o.Add(head);
        o.Add(data);
    }

    /// <summary>What the writer has to say about the units, which are written already.</summary>
    public static void Check(Av1Rewriter writer, ReadOnlySpan<byte> d)
    {
        while (!d.IsEmpty)
        {
            int n = ReadHeader(d, false, out int type, out int start, out _);
            if (Av1Rewriter.IsKnown(type)) writer.Rewrite(d[..n], start, out _);
            d = d[n..];
        }
    }
}

/// <summary>Bytes of a packet under construction.</summary>
internal sealed class ObuBuffer
{
    private byte[] _data = new byte[4096];
    public int Length { get; private set; }
    public ReadOnlySpan<byte> Data => _data.AsSpan(0, Length);
    public void Clear() => Length = 0;
    public void Add(byte b)
    {
        if (Length == _data.Length) Array.Resize(ref _data, 2 * Length);
        _data[Length++] = b;
    }
    public void Add(ReadOnlySpan<byte> d)
    {
        if (d.Length > _data.Length - Length) Array.Resize(ref _data, checked(Math.Max(2 * Length, Length + d.Length)));
        d.CopyTo(_data.AsSpan(Length));
        Length += d.Length;
    }

    /// <summary>Moves the content to the packet, which keeps its properties.</summary>
    public void MoveTo(Packet pkt)
    {
        Data.CopyTo(pkt.Alloc(Length));
        Length = 0;
    }
}

/// <summary>av1_frame_merge: joins packets to temporal units.</summary>
internal sealed class Av1FrameMergeFilter : PacketFilter
{
    private const int MaxUnits = 516;

    /// <summary>C has separate contexts for input and output. They differ after errors, and then the writer reports what does not fit.</summary>
    private readonly Av1Rewriter _reader = new(Av1Pass.Read), _writer = new(Av1Pass.Write);
    private readonly ObuBuffer _unit = new();
    /// <summary>Properties of the output, and the next unit while Filter exchanges packets.</summary>
    private readonly Packet _props = new(), _next = new();
    private int _count;

    public override bool Filter(Packet pkt)
    {
        try
        {
            return Add(pkt);
        }
        catch (SharpFFException)
        {
            Reset();
            throw;
        }
    }

    private bool Add(Packet pkt)
    {
        var d = pkt.Data;
        if (d.IsEmpty) throw SharpFFException.InvalidData("AV1: no OBU in packet");
        int units = 0;
        bool delimiter = (d[0] >> 3 & 15) == Obu.TemporalDelimiter, second = false;
        for (var r = d; !r.IsEmpty; units++)
        {
            int n = Obu.ReadHeader(r, false, out int type, out _, out _);
            if (n < 0) throw SharpFFException.InvalidData("AV1: invalid OBU");
            Av1Rewriter.CheckHeader(r[..n]);
            second |= units > 0 && type == Obu.TemporalDelimiter;
            r = r[n..];
        }
        bool output = _count > 0 && delimiter;
        if (output)
        {
            _unit.MoveTo(_props);
            _next.MoveFrom(pkt);
            pkt.MoveFrom(_props);
            _writer.BeginWrite(_reader);
            _count = 0;
            d = _next.Data;
        }
        else if (_count == 0) _reader.BeginRead();
        bool first = _count == 0;
        while (!d.IsEmpty)
        {
            int n = Obu.ReadHeader(d, false, out int type, out int start, out _);
            if (Av1Rewriter.IsKnown(type)) Obu.Write(_unit, _reader, d[..n], start); // C drops the others here
            d = d[n..];
        }
        if (first && !delimiter) throw SharpFFException.InvalidData("AV1: missing temporal delimiter");
        if (second) throw SharpFFException.InvalidData("AV1: temporal delimiter in the middle of a packet");
        if ((_count += units) > MaxUnits) throw SharpFFException.InvalidData("AV1: too many OBUs in a temporal unit");
        if (output) Obu.Check(_writer, pkt.Data);
        // the first packet with a timestamp, or else the first one
        var p = output ? _next : pkt;
        if (first || p.Pts != FFConst.NoPts && _props.Pts == FFConst.NoPts) _props.MoveFrom(p);
        p = _next;
        p.Unref();
        return output;
    }

    public override bool Flush(Packet pkt)
    {
        if (_count == 0) return false;
        _unit.MoveTo(_props);
        pkt.MoveFrom(_props);
        _count = 0;
        _writer.BeginWrite(_reader);
        try
        {
            Obu.Check(_writer, pkt.Data);
        }
        catch (SharpFFException)
        {
            Reset();
            throw;
        }
        return true;
    }

    public void Reset()
    {
        _unit.Clear();
        _props.Unref();
        _next.Unref();
        _count = 0;
    }

    public override void Dispose() => Reset();
}

/// <summary>The part of av1_metadata that the obu muxer needs: temporal delimiters.</summary>
internal sealed class Av1MetadataFilter : PacketFilter
{
    private readonly Av1Rewriter _reader = new(Av1Pass.Read), _writer = new(Av1Pass.Write);
    private readonly ObuBuffer _unit = new();
    private readonly string? _td;
    private readonly bool _deletePadding;

    public override CodecParameters? OutputParameters { get; }

    public Av1MetadataFilter(CodecParameters par, string? td, bool deletePadding)
    {
        (_td, _deletePadding) = (td, deletePadding);
        ReadOnlySpan<byte> e = par.ExtraData;
        if (e.IsEmpty) return;
        if ((e[0] & 0x80) != 0) // av1C
        {
            if ((e[0] & 0x7f) != 1 || e.Length < 4) throw SharpFFException.InvalidData("invalid AV1 configuration record");
            e = e[4..];
        }
        Rewrite(e, false);
        OutputParameters = par.Clone();
        OutputParameters.ExtraData = _unit.Data.ToArray();
    }

    public override bool Filter(Packet pkt)
    {
        Rewrite(pkt.Data, true);
        _unit.MoveTo(pkt);
        return true;
    }

    private void Rewrite(ReadOnlySpan<byte> d, bool insert)
    {
        for (var r = d; !r.IsEmpty;)
        {
            int n = Obu.ReadHeader(r, false, out _, out _, out _);
            if (n < 0) throw SharpFFException.InvalidData("AV1: invalid OBU");
            Av1Rewriter.CheckHeader(r[..n]);
            r = r[n..];
        }
        _unit.Clear();
        _reader.BeginRead();
        for (bool first = true; !d.IsEmpty; first = false)
        {
            int n = Obu.ReadHeader(d, false, out int type, out int start, out _);
            if (first && insert && _td == "insert" && type != Obu.TemporalDelimiter) _unit.Add([0x12, 0]);
            if (!Av1Rewriter.IsKnown(type)) _unit.Add(d[..n]); // not decomposed, and kept
            else if (!(type == Obu.Padding && _deletePadding || first && type == Obu.TemporalDelimiter && _td == "remove")) Obu.Write(_unit, _reader, d[..n], start);
            else _reader.Rewrite(d[..n], start, out _); // only read
            d = d[n..];
        }
        _writer.BeginWrite(_reader);
        Obu.Check(_writer, _unit.Data);
    }
}

/// <summary>The common part of the two raw AV1 demuxers.</summary>
internal abstract class Av1RawDemuxer : Demuxer
{
    protected readonly Av1FrameMergeFilter Merge = new();
    protected bool Ended;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoByteSeek | DemuxerFlags.NoTimestamps;

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Av1, ParseMode.Headers);
        st.AvgFrameRate = MoreVideoOptions.FrameRate(Options, 25);
        st.SetTimeBase(1, 1200000);
    }

    /// <summary>get_score; negative when more data is needed.</summary>
    protected static int Score(int type, ref bool sequence)
    {
        switch (type)
        {
            case Obu.SequenceHeader: sequence = true; return -1;
            case Obu.Frame or Obu.FrameHeader: return sequence ? 52 : 0;
            case Obu.Metadata or Obu.Padding: return -1;
            default: return 0;
        }
    }

    protected bool Finish(Packet pkt)
    {
        if (Ended) return false;
        Ended = true;
        pkt.Unref();
        return Merge.Flush(pkt);
    }
}

/// <summary>The length delimited format of annex B.</summary>
internal sealed class Av1AnnexBDemuxer : Av1RawDemuxer
{
    private uint _temporalSize, _frameSize;
    private long _pos, _expected;

    /// <summary>leb: the bytes read, 0 at the end of the data (when that is allowed), or -1.</summary>
    private static int Leb(ReadOnlySpan<byte> d, bool eof, out uint value)
    {
        value = 0;
        for (int i = 0; ; )
        {
            if (i >= d.Length) return eof && i == 0 ? 0 : -1;
            uint b = d[i], bits = b & 127;
            if (i <= 3 || i == 4 && bits < 16) value |= bits << (i * 7);
            else if (bits != 0) return -1;
            bool more = (b & 128) != 0;
            if (++i == 8 && more) return -1;
            if (!more) return i;
        }
    }

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int n = Leb(d, true, out uint temporal);
        if (n <= 0) return 0;
        d = d[n..];
        n = Leb(d, false, out uint frame);
        if (n < 0 || (long)frame + n > temporal) return 0;
        d = d[n..];
        n = Leb(d, false, out uint unit);
        if (n < 0 || (long)unit + n >= frame || unit > d.Length - n) return 0;
        // the first unit is a temporal delimiter
        if (Obu.ReadHeader(d.Slice(n, (int)unit), false, out int type, out _, out int size) < 0 || type != Obu.TemporalDelimiter || size > 0) return 0;
        bool sequence = false;
        do
        {
            frame -= unit + (uint)n;
            d = d[(n + (int)unit)..];
            if (frame == 0) return 0;
            n = Leb(d, false, out unit);
            if (n < 0 || (long)unit + n > frame || unit > d.Length - n) return 0;
            if (Obu.ReadHeader(d.Slice(n, (int)unit), false, out type, out _, out _) < 0) return 0;
            int score = Score(type, ref sequence);
            if (score >= 0) return score;
        }
        while (true);
    }

    private int Leb(bool eof, out uint value)
    {
        int n = Leb(IO.Peek(8), eof, out value);
        if (n < 0) throw SharpFFException.InvalidData("AV1: invalid length");
        IO.Skip(n);
        return n;
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (IO.Position != _expected)
        {
            Merge.Reset();
            _temporalSize = _frameSize = 0;
            _pos = IO.Position;
            Ended = false;
        }
        long pos = _pos;
        while (true)
        {
            bool eof = IO.Peek(1).IsEmpty;
            if (eof)
            {
                if ((_temporalSize | _frameSize) != 0)
                {
                    _temporalSize = _frameSize = 0; // C reports the error for ever, the caller stops at the first
                    Ended = true;
                    throw SharpFFException.InvalidData("AV1: truncated temporal unit");
                }
                if (!Finish(pkt)) return false;
                break;
            }
            if (_temporalSize == 0)
            {
                _pos = IO.Position;
                Leb(true, out _temporalSize);
            }
            int n;
            if (_frameSize == 0)
            {
                n = Leb(false, out _frameSize);
                if ((long)_frameSize + n > _temporalSize) throw SharpFFException.InvalidData("AV1: invalid frame unit size");
                _temporalSize -= (uint)n;
            }
            n = Leb(false, out uint size);
            if ((long)size + n > _frameSize) throw SharpFFException.InvalidData("AV1: invalid OBU size");
            if (size > int.MaxValue || !IO.ReadPacket(pkt, (int)size) || pkt.Size != size) throw SharpFFException.InvalidData("AV1: truncated OBU");
            _temporalSize -= size + (uint)n;
            _frameSize -= size + (uint)n;
            if (Merge.Filter(pkt)) break;
        }
        _expected = IO.Position;
        pkt.StreamIndex = 0;
        pkt.Position = pos;
        return true;
    }
}

/// <summary>The low overhead format: units with size fields.</summary>
internal sealed class ObuDemuxer : Av1RawDemuxer
{
    private long _expected;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        int n = Obu.ReadHeader(d, true, out int type, out _, out int size);
        if (n < 0 || type != Obu.TemporalDelimiter || size != 0) return 0;
        bool sequence = false;
        while (true)
        {
            d = d[Math.Min(n, d.Length)..];
            n = Obu.ReadHeader(d, true, out type, out _, out size);
            if (n < 0 || size <= 0) return 0;
            int score = Score(type, ref sequence);
            if (score >= 0) return score;
            if (n >= d.Length) return DemuxerInfo.Undecided;
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        if (IO.Position != _expected)
        {
            Merge.Reset();
            Ended = false;
        }
        do
        {
            var head = IO.Peek(Obu.MaxHeaderSize);
            if (head.IsEmpty)
            {
                if (!Finish(pkt)) return false;
                break;
            }
            int n = Obu.ReadHeader(head, true, out _, out _, out _);
            if (n < 0) throw SharpFFException.InvalidData("Failed to read obu");
            if (!IO.ReadPacket(pkt, n) || pkt.Size != n) throw SharpFFException.InvalidData("Failed to get packet for obu");
        }
        while (!Merge.Filter(pkt));
        _expected = IO.Position;
        pkt.StreamIndex = 0;
        return true;
    }
}

internal static class MoreVideoOptions
{
    /// <summary>The "framerate" option of raw video demuxers.</summary>
    public static Rational FrameRate(IReadOnlyDictionary<string, string> options, int def)
    {
        if (!options.TryGetValue("framerate", out var s)) return new(def, 1);
        int slash = s.IndexOf('/');
        return slash > 0 ? Rational.Reduce(int.Parse(s.AsSpan(0, slash)), int.Parse(s.AsSpan(slash + 1))) : Rational.FromDouble(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture), 1001000);
    }
}

/// <summary>ff_obu_muxer: always with temporal delimiters.</summary>
internal sealed class ObuMuxer : Muxer
{
    public override PacketFilter? CheckBitstream(MediaStream st, Packet pkt, out bool done)
    {
        done = true;
        return new Av1MetadataFilter(st.Par, "insert", false);
    }

    public override void WriteHeader()
    {
        if (Streams.Count != 1 || Streams[0].Par.CodecId != CodecId.Av1) throw SharpFFException.InvalidArgument("obu muxer supports only one AV1 stream");
    }

    public override void WritePacket(Packet pkt) => IO.Write(pkt.Data);
}
