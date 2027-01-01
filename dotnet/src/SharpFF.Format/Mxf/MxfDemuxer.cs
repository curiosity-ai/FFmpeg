// Port of libavformat/mxfdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

public sealed partial class MxfDemuxer : Demuxer
{
    private const int MaxChunk = 32 << 20, MaxRunIn = 65536;

    private static readonly UInt128 s_partitionPack = new(0x060e2b3402050101, 0x0d01020101020000), s_essence = new(0x060e2b3401020101, 0x0d01030100000000),
        s_avidEssence = new(0x060e2b3401020101, 0x0e04030100000000), s_canopusEssence = new(0x060e2b340102010a, 0x0e0f030100000000),
        s_systemCp = new(0x060e2b3402050101, 0x0d01030104000000), s_systemGc = new(0x060e2b3402530101, 0x0d01030114000000), s_encryptedTriplet = new(0x060e2b3402040107, 0x0d010301027e0100);

    private readonly List<MxfPartition> _partitions = [];
    private readonly Dictionary<int, UInt128> _localTags = [];
    private readonly (List<MetaSet>? List, Dictionary<UInt128, MetaSet>? ByUid)[] _sets = new (List<MetaSet>?, Dictionary<UInt128, MetaSet>?)[(int)SetType.Count];
    private Dictionary<(UInt128, UInt128), MxfPackage>? _sourcePackages;
    private UInt128[] _packages = [], _containerData = [];
    private MxfPartition? _current;
    private IndexTable[] _tables = [];
    private MxfOp _op;
    private Klv _klv;
    private long _runIn, _footer, _lastForwardTell = long.MaxValue;
    private int _lastForwardPartition;
    private bool _parsingBackward, _eia608;
    private Aes? _aes;

    public override DemuxerFlags Flags => DemuxerFlags.SeekToPts | DemuxerFlags.NoGenSearch;

    public static int Probe(ReadOnlySpan<byte> b)
    {
        ReadOnlySpan<byte> key = [0x06, 0x0e, 0x2b, 0x34, 0x02, 0x05, 0x01, 0x01, 0x0d, 0x01, 0x02, 0x01, 0x01, 0x02];
        int end = Math.Min(b.Length, MaxRunIn + 1 + 14) - 14;
        for (int i = 0; i < end;)
        {
            if ((b[i + 13] - 1 & 0xF2) != 0) i += 10;
            else if (b.Slice(i).StartsWith(key)) return i == 0 ? 100 : 99;
            else i++;
        }
        return 0;
    }

    // ---------------------------------------------------------------- KLV

    /// <summary>klv_decode_ber_length: negative when invalid.</summary>
    private long ReadBer(out int bytes)
    {
        ulong size = IO.ReadByte();
        bytes = 1;
        if ((size & 0x80) == 0) return (long)size;
        int n = (int)size & 0x7f;
        if (n > 8) return -1;
        bytes = n + 1;
        for (size = 0; n > 0; n--) size = size << 8 | IO.ReadByte();
        return size > long.MaxValue ? -1 : (long)size;
    }

    /// <summary>klv_read_packet.</summary>
    private bool TryReadKlv(out Klv klv)
    {
        klv = default;
        uint key = IO.ReadU32BE();
        while (key != 0x060e2b34)
        {
            if (IO.Eof) return false;
            key = key << 8 | IO.ReadByte();
        }
        klv.Offset = IO.Position - 4;
        if (klv.Offset < _runIn) return false;
        Span<byte> k = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(k, key);
        if (IO.ReadExact(k[4..]) != 12) return false;
        klv.Key = BinaryPrimitives.ReadUInt128BigEndian(k);
        klv.Length = ReadBer(out int bytes);
        if (klv.Length < 0) return false;
        long pos = klv.Offset + 16 + bytes;
        if (pos > long.MaxValue - klv.Length) return false;
        klv.Next = pos + klv.Length;
        return true;
    }

    private static bool IsEssence(UInt128 key) => MxfTables.Prefix(key, s_essence, 12) || MxfTables.Prefix(key, s_canopusEssence, 12) || MxfTables.Prefix(key, s_avidEssence, 12);

    private int FindStream(UInt128 key, int bodySid)
    {
        uint number = (uint)key;
        foreach (var st in Streams)
            if (Track(st) is { } t && (bodySid == 0 || t.BodySid == 0 || t.BodySid == bodySid) && t.Number == number) return st.Index;
        return Streams.Count == 1 && Streams[0].Tag is not null ? 0 : -1;
    }

    private int FindBodySid(long offset)
    {
        int a = -1, b = _partitions.Count;
        while (b - a > 1)
        {
            int m = a + b >> 1;
            if (_partitions[m].PackOffset <= offset) a = m;
            else b = m;
        }
        return a < 0 ? 0 : _partitions[a].BodySid;
    }

    // ---------------------------------------------------------------- header

    private bool SeekToPreviousPartition()
    {
        if (_current is null || _runIn + _current.Previous <= _lastForwardTell) return false;
        long offset = _current.PackOffset;
        IO.Seek(_runIn + _current.Previous);
        _current = null;
        if (!TryReadKlv(out var klv) || !IsPartitionPack(klv.Key) || klv.Offset >= offset) return false;
        try
        {
            ReadPack(klv, partition: true);
        }
        catch (SharpFFException)
        {
            return false;
        }
        return true;
    }

    /// <summary>mxf_parse_handle_essence: false ends the parsing of the header.</summary>
    private bool HandleEssence()
    {
        if (_parsingBackward) return SeekToPreviousPartition();
        if (_footer == 0) return false;
        _lastForwardTell = IO.Position;
        if (!IO.CanSeek || _runIn + _footer < 0) return false;
        IO.Seek(_runIn + _footer);
        _current = null;
        _parsingBackward = true;
        return true;
    }

    private static bool IsPartitionPack(UInt128 key) => MxfTables.Prefix(key, s_partitionPack, 13) && MxfTables.At(key, 13) is >= 2 and <= 4;

    private void ReadRandomIndexPack()
    {
        if (!IO.CanSeek) return;
        long size = IO.Length, max = Math.Min((size - _runIn) / 105 * 12 + 28, int.MaxValue);
        IO.Seek(Math.Max(size - 4, 0));
        uint length = IO.ReadU32BE();
        if (length >= 45 && length <= max)
        {
            IO.Seek(size - length);
            if (TryReadKlv(out var klv) && klv.Key == MxfTables.RandomIndexPackKey && klv.Next == size && klv.Length > 4 && (klv.Length - 4) % 12 == 0)
            {
                IO.Skip(klv.Length - 12);
                _footer = (long)IO.ReadU64BE();
                if (_runIn + _footer >= size) _footer = 0;
            }
        }
        IO.Seek(_runIn);
    }

    public override void ReadHeader()
    {
        _eia608 = Options.GetBool("eia608_extract", 0) != 0;
        if (Options.TryGetValue("cryptokey", out var hex) && hex.Length == 32 && hex.All(char.IsAsciiHexDigit))
        {
            _aes = Aes.Create();
            _aes.Key = Convert.FromHexString(hex);
        }
        // mxf_read_sync on the header partition pack key
        Span<byte> key = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(key, s_partitionPack);
        int n = 0;
        for (; n < 14 && !IO.Eof; n++)
        {
            int b = IO.ReadByte();
            if (b == key[0]) n = 0;
            else if (b != key[n]) n = -1;
        }
        if (n != 14) throw Bad("could not find header partition pack key");
        _runIn = IO.Position - 14;
        if (_runIn is < 0 or > MaxRunIn) throw Bad("MXF run-in is too long");
        IO.Seek(_runIn);
        ReadRandomIndexPack();

        long essence = 0;
        while (!IO.Eof)
        {
            if (!TryReadKlv(out var klv) || klv.Key == MxfTables.RandomIndexPackKey)
            {
                if (_parsingBackward ? !SeekToPreviousPartition() : false) break;
                continue;
            }
            if (MxfTables.Match(klv.Key, s_encryptedTriplet, 16) || IsEssence(klv.Key) || MxfTables.Prefix(klv.Key, s_systemCp, 13) || MxfTables.Prefix(klv.Key, s_systemGc, 13))
            {
                if (_current is null) throw Bad("found essence prior to first PartitionPack");
                if (_current.FirstEssence.Offset == 0) _current.FirstEssence = klv;
                if (essence == 0) essence = klv.Offset;
                if (!HandleEssence()) break;
                continue;
            }
            if (IsPartitionPack(klv.Key) && _current is not null && _parsingBackward)
            {
                if (!SeekToPreviousPartition()) break;
                continue;
            }
            ReadMetadataKlv(klv);
        }
        if (essence == 0) throw Bad("no essence");
        IO.Seek(essence);
        ParseStructuralMetadata();
        foreach (var st in Streams) AddMissingIndexSegment(st);
        ComputeIndexTables();
        ComputeEssenceContainers();
        foreach (var st in Streams)
        {
            if (Track(st) is not { } t) continue;
            t.EditUnitsPerPacket = 1;
            if (t.Wrapping != Wrapping.Clip || st.Par.CodecType != MediaType.Audio || !IsPcm(st.Par.CodecId) || FindTable(t.IndexSid) is not { Segments: [{ EditUnitBytes: < 32 }] }) continue;
            t.EditUnitsPerPacket = Math.Max(1, t.EditRate.Num / t.EditRate.Den / 25);
        }
    }

    private static bool IsPcm(CodecId id) => id is >= CodecId.Pcm_s16le and < CodecId.Pcm_s24daud;

    private void AddMissingIndexSegment(MediaStream st)
    {
        if (Track(st) is not { Wrapping: Wrapping.Clip } t) return;
        if (_sets[(int)SetType.IndexTableSegment].List is { } l) foreach (var s in l) if (((IndexSegment)s).BodySid == t.BodySid) return;
        MxfPartition? p = null;
        foreach (var x in _partitions)
        {
            if (x.BodySid != t.BodySid) continue;
            if (p is not null) return;
            p = x;
        }
        if (p is null) return;
        long bytes = 0;
        if (st.Par.CodecType == MediaType.Audio && IsPcm(st.Par.CodecId)) bytes = AudioUtil.BitsPerSample(st.Par.CodecId) * st.Par.ChannelLayout.Channels >> 3;
        else if (st.Duration > 0 && p.FirstEssence.Length > 0 && p.FirstEssence.Length % st.Duration == 0) bytes = (int)(p.FirstEssence.Length / st.Duration);
        if (bytes <= 0) return;
        if (t.IndexSid == 0) t.IndexSid = t.BodySid;
        AddSet(SetType.IndexTableSegment, new IndexSegment { EditUnitBytes = (uint)bytes, Duration = st.Duration, EditRate = st.TimeBase.Invert(), IndexSid = t.IndexSid, BodySid = p.BodySid });
    }

    private void ComputeEssenceContainers()
    {
        for (int i = 0; i < _partitions.Count; i++)
        {
            var p = _partitions[i];
            if (p.BodySid == 0) continue;
            var w = Wrapping.Unknown;
            if (_op == MxfOp.OpAtom) w = Wrapping.Clip;
            else foreach (var st in Streams) if (Track(st) is { Wrapping: not Wrapping.Unknown } t && t.BodySid == p.BodySid) { w = t.Wrapping; break; }
            if (w == Wrapping.Clip) (p.EssenceOffset, p.EssenceLength) = (p.FirstEssence.Data, p.FirstEssence.Length);
            else
            {
                p.EssenceOffset = p.FirstEssence.Offset;
                if (i < _partitions.Count - 1) p.EssenceLength = Math.Max(0, _partitions[i + 1].PackOffset - _runIn - p.EssenceOffset);
            }
        }
    }

    // ---------------------------------------------------------------- index tables

    private IndexTable? FindTable(int sid)
    {
        foreach (var t in _tables) if (t.IndexSid == sid) return t;
        return null;
    }

    private void ComputeIndexTables()
    {
        if (_sets[(int)SetType.IndexTableSegment].List is not { } all) return;
        // mxf_get_sorted_table_segments: by container, index and start; of several with the same start the longest one
        var sorted = all.Cast<IndexSegment>().Where(static s => s.EditUnitBytes != 0 || s.Count != 0)
            .OrderBy(static s => s.BodySid).ThenBy(static s => s.IndexSid).ThenBy(static s => (int)s.Start).ThenByDescending(static s => (ulong)s.Duration).ToList();
        var seg = new List<IndexSegment>(sorted.Count);
        foreach (var s in sorted) if (seg.Count == 0 || seg[^1].BodySid != s.BodySid || seg[^1].IndexSid != s.IndexSid || (int)seg[^1].Start != (int)s.Start) seg.Add(s);
        if (seg.Count == 0) return;
        for (int i = 1; i < seg.Count; i++) if (seg[i].IndexSid == seg[i - 1].IndexSid && seg[i].BodySid != seg[i - 1].BodySid) throw Bad("found inconsistent BodySID");
        var tables = new List<IndexTable>();
        for (int i = 0; i < seg.Count;)
        {
            int n = i + 1;
            while (n < seg.Count && seg[n].IndexSid == seg[i].IndexSid) n++;
            var t = new IndexTable { IndexSid = seg[i].IndexSid, BodySid = seg[i].BodySid, Segments = [.. seg[i..n]] };
            tables.Add(t);
            i = n;
            ComputeFakeIndex(t);
            MxfTrack? track = null;
            foreach (var st in Streams)
                if (Track(st) is { } x && x.IndexSid == t.IndexSid)
                {
                    track = x;
                    break;
                }
            long offset = 0;
            foreach (var s in t.Segments)
            {
                if ((s.EditRate.Num == 0 || s.EditRate.Den == 0) && track is not null) s.EditRate = track.EditRate;
                s.Offset = offset;
                if (s.EditUnitBytes != 0 && ((ulong)s.Duration > (ulong)(long.MaxValue / s.EditUnitBytes) || s.EditUnitBytes * s.Duration > long.MaxValue - offset)) throw Bad("index table segment is too long");
                offset += s.EditUnitBytes * s.Duration;
                if (s.Duration != 0) continue;
                if (track is not null) s.Duration = track.Duration;
                break;
            }
        }
        _tables = [.. tables];
    }

    /// <summary>mxf_compute_ptses_fake_index.</summary>
    private static void ComputeFakeIndex(IndexTable t)
    {
        long total = 0;
        foreach (var s in t.Segments)
        {
            if (s.Count == 0 || (ulong)s.Duration > (ulong)(int.MaxValue - total) || s.Count != s.Duration && s.Count != s.Duration + 1 && s.Count != s.Duration * 2 + 1) return;
            total += s.Duration;
        }
        if (total <= 0) return;
        t.Pts = new long[total];
        Array.Fill(t.Pts, FFConst.NoPts);
        t.FakeIndex = new IndexEntry[total];
        t.Offsets = new sbyte[total];
        var flags = new bool[total];
        int max = -128, x = 0;
        foreach (var s in t.Segments)
        {
            int delta = s.Count == 2 * s.Duration + 1 ? 2 : 1, n = s.Count;
            if (s.Count == delta * s.Duration + 1) n--;
            for (int j = 0; j < n && x < total; j += delta, x++)
            {
                int offset = s.TemporalOffsets![j] / delta;
                long index = x + offset;
                flags[x] = (s.Flags[j] & 0x30) == 0;
                if (index < 0 || index >= total) continue;
                t.Offsets[x] = (sbyte)offset;
                t.Pts[index] = x;
                max = Math.Max(max, offset);
            }
        }
        for (int i = 0; i < total; i++)
        {
            t.FakeIndex[i].Timestamp = i;
            if (t.Pts[i] != FFConst.NoPts) t.FakeIndex[t.Pts[i]].Flags = flags[i] ? IndexFlags.Keyframe : 0;
        }
        t.FirstDts = -max;
    }

    /// <summary>mxf_absolute_bodysid_offset.</summary>
    private bool AbsoluteOffset(int bodySid, long offset, out long result, out MxfPartition? partition)
    {
        (result, partition) = (0, null);
        if (offset < 0) return false;
        int a = -1, b = _partitions.Count;
        while (b - a > 1)
        {
            int m0 = a + b >> 1, m = m0;
            while (m < b && _partitions[m].BodySid != bodySid) m++;
            if (m < b && _partitions[m].BodyOffset <= offset) a = m;
            else b = m0;
        }
        if (a < 0) return false;
        var p = _partitions[a];
        if (p.EssenceLength != 0 && p.EssenceLength <= offset - p.BodyOffset) return false;
        (result, partition) = (p.EssenceOffset + (offset - p.BodyOffset), p);
        return true;
    }

    private long EssenceEnd(int bodySid)
    {
        for (int i = _partitions.Count - 1; i >= 0; i--)
            if (_partitions[i] is { } p && p.BodySid == bodySid) return p.EssenceLength == 0 ? 0 : p.EssenceOffset + p.EssenceLength;
        return 0;
    }

    /// <summary>mxf_edit_unit_absolute_offset.</summary>
    private bool EditUnitOffset(IndexTable t, long unit, Rational rate, out long unitOut, out long offset, out MxfPartition? partition)
    {
        (unitOut, offset, partition) = (unit, -1, null);
        var segs = t.Segments;
        if (segs.Length == 0) return false;
        unit = MathUtil.RescaleQ(unit, segs[0].EditRate, rate);
        long first = segs[0].Start, end = SatAdd(segs[^1].Start, segs[^1].Duration);
        unit = Math.Max(Math.Min(unit, end), first);
        if (unit < 0) return false;
        long duration = end < 0 && first > 0 && end - first > 0 ? long.MinValue : end - first;
        int i = 0, dir = 0;
        if (duration > 0 && unit <= long.MaxValue / segs.Length) i = (int)Math.Max(0, Math.Min(segs.Length - 1, segs.Length * unit / duration));
        for (; i >= 0 && i < segs.Length; i += dir)
        {
            var s = segs[i];
            if (s.Start <= unit && unit < s.Start + s.Duration)
            {
                long index = unit - s.Start, pos = s.Offset;
                if (s.EditUnitBytes != 0)
                {
                    if (index > long.MaxValue / s.EditUnitBytes || s.EditUnitBytes * index > long.MaxValue - pos) return false;
                    pos += s.EditUnitBytes * index;
                }
                else
                {
                    if (s.Count == 2 * s.Duration + 1) index *= 2;
                    if (index < 0 || index >= s.Count) return false;
                    pos = s.StreamOffsets[index];
                }
                unitOut = MathUtil.RescaleQ(unit, rate, s.EditRate);
                bool ok = AbsoluteOffset(t.BodySid, pos, out long abs, out partition);
                if (ok) offset = abs;
                return ok;
            }
            if (dir == 0) dir = unit < s.Start ? -1 : 1;
        }
        return false;

        static long SatAdd(long a, long b)
        {
            long r = a + b;
            return ((a ^ r) & (b ^ r)) < 0 ? a < 0 ? long.MinValue : long.MaxValue : r;
        }
    }

    private bool NextTrackEditUnit(MxfTrack track, long offset, out long unit)
    {
        unit = 0;
        if (FindTable(track.IndexSid) is not { } t || track.Duration <= 0) return false;
        long a = -1, b = track.Duration;
        while (b - 1 > a)
        {
            long m = (long)((ulong)a + (ulong)b >> 1);
            if (!EditUnitOffset(t, m, track.EditRate, out _, out long o, out _)) return false;
            if (o < offset) a = m;
            else b = m;
        }
        unit = b;
        return true;
    }

    private static long SampleCount(MediaStream st, MxfTrack t, long unit) => st.Par.CodecType != MediaType.Audio ? unit : MathUtil.RescaleQ(unit, st.TimeBase.Invert(), t.EditRate);

    /// <summary>mxf_set_current_edit_unit: the end of the packet that starts at <paramref name="offset"/>, or -1.</summary>
    private long SetCurrentEditUnit(MediaStream st, MxfTrack track, long offset, bool resync)
    {
        while (true)
        {
            long unit = MathUtil.RescaleQ(track.SampleCount, st.TimeBase, track.EditRate.Invert());
            if (FindTable(track.IndexSid) is not { } t || track.Wrapping == Wrapping.Unknown || unit > long.MaxValue - track.EditUnitsPerPacket) return -1;
            if (!EditUnitOffset(t, unit + track.EditUnitsPerPacket, track.EditRate, out _, out long next, out _) && (next = EssenceEnd(t.BodySid)) <= 0) return -1;
            if (next > offset) return next;
            if (!resync || !NextTrackEditUnit(track, offset + 1, out long unit2) || unit2 <= 0) return -1;
            track.SampleCount = SampleCount(st, track, unit2 - 1);
            resync = false;
        }
    }

    // ---------------------------------------------------------------- packets

    private void SetPts(MediaStream st, MxfTrack track, Packet pkt)
    {
        var par = st.Par;
        if (par.CodecType == MediaType.Video)
        {
            if (FindTable(track.IndexSid) is { } t && track.SampleCount >= 0 && track.SampleCount < t.Pts.Length)
            {
                pkt.Dts = track.SampleCount + t.FirstDts;
                pkt.Pts = t.Pts[track.SampleCount];
            }
            else if (track.IntraOnly) pkt.Pts = track.SampleCount;
            track.SampleCount++;
        }
        else if (par.CodecType == MediaType.Audio)
        {
            long bits = par.BitsPerCodedSample != 0 ? par.BitsPerCodedSample : AudioUtil.BitsPerSample(par.CodecId);
            int ch = par.ChannelLayout.Channels;
            pkt.Pts = track.SampleCount;
            if (ch <= 0 || bits <= 0 || ch * bits < 8) track.SampleCount = SampleCount(st, track, MathUtil.RescaleQ(track.SampleCount, st.TimeBase, track.EditRate.Invert()) + 1);
            else track.SampleCount += pkt.Size / (ch * bits / 8);
        }
        else
        {
            pkt.Dts = pkt.Pts = track.SampleCount++;
            pkt.Duration = 1;
        }
    }

    private void ReadAes3(MediaStream st, Packet pkt, long length)
    {
        if (length > 61444) throw Bad("D-10 AES3 packet is too large");
        if (!IO.ReadPacket(pkt, (int)length)) throw new SharpFFException(ErrorCode.EndOfFile, "end of file");
        int ch = st.Par.ChannelLayout.Channels, w = 0;
        if (ch > 8) throw Bad("too many channels in a D-10 packet");
        var d = pkt.Data;
        bool wide = st.Par.BitsPerCodedSample == 24;
        for (int r = 4; d.Length - r >= ch * 4; r += 32)
            for (int i = 0; i < ch; i++)
            {
                uint s = BinaryPrimitives.ReadUInt32LittleEndian(d[(r + 4 * i)..]);
                s >>= wide ? 4 : 12;
                d[w++] = (byte)s;
                d[w++] = (byte)(s >> 8);
                if (wide) d[w++] = (byte)(s >> 16);
            }
        pkt.Shrink(w);
    }

    private void ReadEia608(Packet pkt, long length)
    {
        int count = IO.ReadU16BE();
        for (int i = 0; i < count; i++)
        {
            if (length < 6) throw Bad("error reading s436m packet");
            int line = IO.ReadU16BE();
            IO.ReadByte();
            int coding = IO.ReadByte(), samples = IO.ReadU16BE();
            length -= 6 + 8 + samples;
            if (line is not (9 or 11) || coding is >= 7 and <= 9) continue;
            if (length < 0) throw Bad("error reading s436m packet");
            IO.Skip(8);
            int did = IO.ReadByte(), sdid = IO.ReadByte(), size = IO.ReadByte();
            if (did != 0x61 || sdid != 1) continue;
            if (IO.ReadU16BE() != 0x9669) throw Bad("invalid CDP identifier");
            int cdp = IO.ReadByte();
            IO.Skip(4);
            if (IO.ReadByte() != 0x72) throw Bad("invalid CDP data section");
            int cc = IO.ReadByte() & 0x1f;
            if (!IO.ReadPacket(pkt, cc * 3)) throw new SharpFFException(ErrorCode.EndOfFile, "end of file");
            if (cdp - 9 - 4 < cc * 3) throw Bad("wrong cdp size");
            IO.Seek(IO.Position + size - 9 - 4 - cc * 3);
            if (IO.ReadByte() != 0x74) throw Bad("invalid CDP footer section");
            IO.Skip(3);
            break;
        }
    }

    private void Decrypt(Packet pkt, Klv klv)
    {
        long end = IO.Position + klv.Length, size = ReadBer(out _);
        if (size < 0) throw Bad("bad encrypted triplet");
        IO.Skip(size); // crypto context
        ReadBer(out _);
        ulong plain = IO.ReadU64BE();
        ReadBer(out _);
        klv.Key = IO.ReadUid();
        if (!MxfTables.Prefix(klv.Key, s_essence, 12)) throw Bad("encrypted triplet without an essence key");
        int index = FindStream(klv.Key, FindBodySid(klv.Offset));
        if (index < 0) throw Bad("encrypted triplet of an unknown track");
        ReadBer(out _);
        ulong original = IO.ReadU64BE();
        if (original < plain) throw Bad("bad encrypted triplet size");
        size = ReadBer(out _);
        if (size < 32 || (ulong)(size - 32) < original || original > int.MaxValue) throw Bad("bad encrypted triplet size");
        Span<byte> iv = stackalloc byte[16], check = stackalloc byte[16];
        if (IO.ReadExact(iv) != 16 || IO.ReadExact(check) != 16) throw new SharpFFException(ErrorCode.EndOfFile, "end of file");
        check.CopyTo(iv = stackalloc byte[16]); // CBC: the previous ciphertext block
        size -= 32;
        if (size > int.MaxValue) throw Bad("bad encrypted triplet size");
        if (!IO.ReadPacket(pkt, (int)size)) throw new SharpFFException(ErrorCode.EndOfFile, "end of file");
        if ((ulong)pkt.Size < plain) throw Bad("truncated encrypted triplet");
        if (_aes is not null)
        {
            var data = pkt.Data[(int)plain..];
            data = data[..(data.Length & ~15)];
            if (!data.IsEmpty)
            {
                var copy = System.Buffers.ArrayPool<byte>.Shared.Rent(data.Length);
                data.CopyTo(copy);
                _aes.DecryptCbc(copy.AsSpan(0, data.Length), iv, data, PaddingMode.None);
                System.Buffers.ArrayPool<byte>.Shared.Return(copy);
            }
        }
        pkt.Shrink((int)Math.Min(original, (ulong)pkt.Size));
        pkt.StreamIndex = index;
        IO.Skip(Math.Max(0, end - IO.Position));
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            long pos = IO.Position, max;
            Klv klv;
            if (pos < _klv.Data || pos >= _klv.Next)
            {
                _klv = default;
                if (!TryReadKlv(out klv))
                {
                    if (IO.Eof) return false;
                    throw Bad("invalid KLV packet");
                }
                max = klv.Length;
                pos = klv.Data;
                if (MxfTables.Match(klv.Key, s_encryptedTriplet, 16))
                {
                    Decrypt(pkt, klv);
                    return true;
                }
            }
            else
            {
                klv = _klv;
                max = klv.Next - pos;
            }
            int index = IsEssence(klv.Key) ? FindStream(klv.Key, FindBodySid(klv.Offset)) : -1;
            if (index < 0 || Streams[index].Discard)
            {
                IO.Skip(max);
                _klv = default;
                continue;
            }
            var st = Streams[index];
            var track = Track(st)!;
            long next = SetCurrentEditUnit(st, track, pos, true);
            if (track.Wrapping != Wrapping.Frame)
            {
                long size;
                if (next <= 0)
                {
                    // no way to packetize the source: let the parser do it
                    if (klv.Data == pos && max > MaxChunk) st.NeedParsing = ParseMode.Full;
                    size = Math.Min(max, MaxChunk);
                }
                else size = Math.Min(next - pos, max);
                if (size <= 0 && next > 0)
                {
                    _klv = default;
                    throw Bad("bad size");
                }
                _klv = klv;
                klv.Offset = pos;
                klv.Length = size;
                klv.Next = pos + size;
            }
            try
            {
                if (((uint)klv.Key >> 8) == 0x060110) ReadAes3(st, pkt, klv.Length);
                else if (_eia608 && st.Par.CodecId == CodecId.Eia_608) ReadEia608(pkt, klv.Length);
                else if (klv.Length > int.MaxValue) throw Bad("KLV packet is too large");
                else if (!IO.ReadPacket(pkt, (int)klv.Length))
                {
                    _klv = default;
                    return false;
                }
            }
            catch (SharpFFException)
            {
                _klv = default;
                throw;
            }
            pkt.StreamIndex = index;
            pkt.Position = klv.Offset;
            SetPts(st, track, pkt);
            IO.Seek(klv.Next);
            return true;
        }
    }

    public override bool Seek(int stream, long time, SeekFlags flags)
    {
        var st = Streams[stream];
        if (Track(st) is not { } source) return true;
        if (st.Par.CodecType == MediaType.Audio) time = MathUtil.RescaleQ(time, st.TimeBase, source.EditRate.Invert());
        if (_tables.Length == 0) return false;
        var t = _tables[0];
        if (t.IndexSid != source.IndexSid)
        {
            // only the first index table is supported
            var other = Streams.Find(s => Track(s) is { } x && x.IndexSid == t.IndexSid);
            if (other is null) return false;
            time = MathUtil.RescaleQ(time, Track(other)!.EditRate, source.EditRate);
            (source, st) = (Track(other)!, other);
        }
        time = Math.Max(time, 0);
        if (t.FakeIndex is { } fake)
        {
            if ((flags & (SeekFlags.Any | SeekFlags.Backward)) == SeekFlags.Backward && t.Pts[0] != FFConst.NoPts && time < t.Pts[0] && (fake[t.Pts[0]].Flags & IndexFlags.Keyframe) != 0) time = t.Pts[0];
            if ((time = StreamIndex.Search(fake, time, flags)) < 0) return false;
            time += t.Offsets[time];
        }
        else time = Math.Min(time, source.Duration - 1);
        if (!EditUnitOffset(t, time, source.EditRate, out time, out long pos, out var partition)) return false;
        UpdateCurDts(st, time);
        if (source.Wrapping == Wrapping.Clip)
        {
            var klv = partition!.FirstEssence;
            if (pos < klv.Data || pos >= klv.Next) return false;
            _klv = klv;
        }
        else _klv = default;
        IO.Seek(pos);
        foreach (var s in Streams)
        {
            if (Track(s) is not { } x) continue;
            long unit = time;
            if (s != st && NextTrackEditUnit(x, pos, out long u)) unit = u;
            x.SampleCount = SampleCount(s, x, unit);
        }
        return true;
    }

    public override void Dispose()
    {
        _aes?.Dispose();
        base.Dispose();
    }
}
