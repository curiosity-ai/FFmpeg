// Port of libavcodec/bsf/h264_mp4toannexb.c and libavcodec/bsf/hevc_mp4toannexb.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>Length prefixed H.264 NAL units with an avcC header to start codes, with the parameter sets in front of IDR pictures.</summary>
internal sealed class H264ToAnnexBFilter : PacketFilter
{
    private const int Slice = 1, Idr = 5, Sei = 6, Sps = 7, Pps = 8;
    private byte[] _sps = [], _pps = [];
    private int _spsSize, _ppsSize, _lengthSize;
    private bool _parsed, _newIdr, _spsSeen, _ppsSeen;
    private readonly Packet _in = new();

    public override CodecParameters? OutputParameters { get; }

    public H264ToAnnexBFilter(CodecParameters par)
    {
        var e = par.ExtraData;
        if (e.Length == 0 || NalUnits.HasStartCode(e)) return;
        var o = par.Clone();
        o.ExtraData = ParseExtradata(e);
        OutputParameters = o;
    }

    /// <summary>h264_extradata_to_annexb.</summary>
    private byte[] ParseExtradata(ReadOnlySpan<byte> e)
    {
        if (e.Length < 7) throw SharpFFException.InvalidData($"Invalid extradata size: {e.Length}");
        int length = (e[4] & 3) + 1, p = 6, count = e[5] & 0x1f, spsEnd = 0;
        var o = new List<byte>(e.Length + 16);
        for (int pass = 0; pass < 2; pass++)
        {
            for (; count > 0; count--)
            {
                int size = p + 2 <= e.Length ? BinaryPrimitives.ReadUInt16BigEndian(e[p..]) : throw Truncated();
                p += 2;
                if (e.Length - p < size + (pass == 0 ? 1 : 0)) throw Truncated();
                o.AddRange([0, 0, 0, 1]);
                o.AddRange(e.Slice(p, size));
                p += size;
            }
            if (pass != 0) break;
            spsEnd = o.Count;
            count = p < e.Length ? e[p++] : 0;
        }
        byte[] all = [.. o];
        if (spsEnd > 0) (_sps, _spsSize) = (all[..spsEnd], spsEnd);
        else Log.Warn("Warning: SPS NALU missing or invalid. The resulting stream may not play.");
        if (spsEnd < all.Length) (_pps, _ppsSize) = (all[spsEnd..], all.Length - spsEnd);
        else Log.Warn("Warning: PPS NALU missing or invalid. The resulting stream may not play.");
        (_lengthSize, _newIdr, _spsSeen, _ppsSeen, _parsed) = (length, true, false, false, true);
        return all;

        static SharpFFException Truncated() => SharpFFException.InvalidData("Global extradata truncated, corrupted stream or invalid MP4/AVCC bitstream");
    }

    /// <summary>Reads one length prefix and returns the unit; false at the end. C may read lengths from the zero padding.</summary>
    private bool NextUnit(ReadOnlySpan<byte> d, ref int p, out ReadOnlySpan<byte> unit)
    {
        unit = default;
        if (p >= d.Length) return false;
        uint size = 0;
        for (int i = 0; i < _lengthSize; i++) size = size << 8 | (p + i < d.Length ? d[p + i] : 0u);
        p += _lengthSize;
        if (size > (long)d.Length - p) throw SharpFFException.InvalidData("Invalid NAL unit size");
        unit = d.Slice(Math.Min(p, d.Length), (int)size);
        p += (int)size;
        return true;
    }

    /// <summary>h264_mp4toannexb_save_ps.</summary>
    private static void Save(ref byte[] set, ref int size, ReadOnlySpan<byte> unit, bool first)
    {
        int n = first ? 0 : size;
        size = n + 4 + unit.Length;
        if (set.Length < size) Array.Resize(ref set, size * 2);
        BinaryPrimitives.WriteUInt32BigEndian(set.AsSpan(n), 1);
        unit.CopyTo(set.AsSpan(n + 4));
    }

    public override bool Filter(Packet pkt)
    {
        if (pkt.GetSideData(PacketSideDataType.NewExtradata) is { Length: > 0 } x && x[0] == 1)
        {
            ParseExtradata(x);
            pkt.SideData!.RemoveAll(static s => s.Type == PacketSideDataType.NewExtradata);
        }
        if (!_parsed) return true;
        _in.MoveFrom(pkt);
        try
        {
            ReadOnlySpan<byte> d = _in.Data;
            bool firstSps = true, firstPps = true;
            for (int p = 0; NextUnit(d, ref p, out var u);)
            {
                if (u.Length == 0) continue;
                if ((u[0] & 0x1f) == Sps) { Save(ref _sps, ref _spsSize, u, firstSps); firstSps = false; }
                else if ((u[0] & 0x1f) == Pps) { Save(ref _pps, ref _ppsSize, u, firstPps); firstPps = false; }
            }
            var state = (_newIdr, _spsSeen, _ppsSeen);
            long size = Convert(d, default, false);
            if (size > int.MaxValue - FFConst.InputPadding) throw SharpFFException.InvalidData("Packet too large");
            (_newIdr, _spsSeen, _ppsSeen) = state;
            Convert(d, pkt.Alloc((int)size), true);
            pkt.CopyProps(_in);
        }
        finally { _in.Unref(); }
        return true;
    }

    /// <summary>One of the two passes of h264_mp4toannexb_filter: measures or writes.</summary>
    private long Convert(ReadOnlySpan<byte> d, Span<byte> o, bool copy)
    {
        long n = 0;
        var (newIdr, spsSeen, ppsSeen) = (_newIdr, _spsSeen, _ppsSeen);
        for (int p = 0; NextUnit(d, ref p, out var u);)
        {
            if (u.Length == 0) continue;
            int type = u[0] & 0x1f, second = u.Length > 1 ? u[1] : p < d.Length ? d[p] : 0;
            if (type == Sps) spsSeen = newIdr = true;
            else if (type == Pps)
            {
                ppsSeen = newIdr = true;
                if (!spsSeen)
                {
                    if (_spsSize == 0) { if (copy) Log.Warn("SPS not present in the stream, nor in AVCC, stream may be unreadable"); }
                    else { Put(o, _sps.AsSpan(0, _spsSize), 0, copy, ref n); spsSeen = true; }
                }
            }
            if (!newIdr && type == Idr && (second & 0x80) != 0) newIdr = true;
            if (type == Sei && second == 0 && !spsSeen && !ppsSeen)
            {   // buffering period without parameter sets
                if (_spsSize != 0) { Put(o, _sps.AsSpan(0, _spsSize), 0, copy, ref n); spsSeen = true; }
                if (_ppsSize != 0) { Put(o, _pps.AsSpan(0, _ppsSize), 0, copy, ref n); ppsSeen = true; }
            }
            if (newIdr && type == Idr && !ppsSeen)
            {
                if (!spsSeen)
                {
                    if (_spsSize != 0) Put(o, _sps.AsSpan(0, _spsSize), 0, copy, ref n);
                    if (_ppsSize != 0) Put(o, _pps.AsSpan(0, _ppsSize), 0, copy, ref n);
                    newIdr = false;
                }
                else if (_ppsSize != 0) Put(o, _pps.AsSpan(0, _ppsSize), 0, copy, ref n);
                else if (copy) Log.Warn("PPS not present in the stream, nor in AVCC, stream may be unreadable");
            }
            Put(o, u, type is Sps or Pps || n == 0 ? 4 : 3, copy, ref n);
            if (type == Slice) (newIdr, spsSeen, ppsSeen) = (true, false, false);
        }
        (_newIdr, _spsSeen, _ppsSeen) = (newIdr, spsSeen, ppsSeen);
        return n;
    }

    private static void Put(Span<byte> o, ReadOnlySpan<byte> unit, int startCode, bool copy, ref long n)
    {
        if (copy)
        {
            var t = o[(int)n..];
            if (startCode > 0)
            {
                t[..startCode].Clear();
                t[startCode - 1] = 1;
            }
            unit.CopyTo(t[startCode..]);
        }
        n += startCode + unit.Length;
    }

    public override void Dispose() => _in.Dispose();
}

/// <summary>Length prefixed HEVC NAL units with an hvcC header to start codes, with the missing headers in front of random access pictures.</summary>
internal sealed class HevcToAnnexBFilter : PacketFilter
{
    private const int BlaWLp = 16, RsvIrap23 = 23, RsvVcl31 = 31, Vps = 32, Sps = 33, Pps = 34, Aud = 35, SeiPrefix = 39, SeiSuffix = 40;
    private const int MaxNals = 2048, MaxChecks = 128;

    private sealed class Unit
    {
        /// <summary>With start code.</summary>
        public byte[] Data = [];
        public int Type;
        public bool Matched, Emit;
        public bool IsParameterSet => Type is >= Vps and <= Pps;
    }

    private Unit[] _units = [];
    private int _parameterSets, _lengthSize;
    private bool _parsed, _spsSeen;
    private uint _emitted;
    private readonly Packet _in = new();

    public override CodecParameters? OutputParameters { get; }

    public HevcToAnnexBFilter(CodecParameters par)
    {
        var e = par.ExtraData;
        if (e.Length < 23 || NalUnits.HasStartCode(e)) return;
        var o = par.Clone();
        o.ExtraData = ParseExtradata(e);
        OutputParameters = o;
    }

    /// <summary>hevc_extradata_to_annexb.</summary>
    private byte[] ParseExtradata(ReadOnlySpan<byte> e)
    {
        var units = new List<Unit>();
        int length = (e.Length > 21 ? e[21] & 3 : 0) + 1, arrays = e.Length > 22 ? e[22] : 0, p = 23;
        for (int i = 0; i < arrays; i++)
        {
            if (e.Length - p < 3) throw Invalid();
            int type = e[p] & 0x3f, count = BinaryPrimitives.ReadUInt16BigEndian(e[(p + 1)..]);
            p += 3;
            if (type is not (Vps or Sps or Pps or SeiPrefix or SeiSuffix)) throw SharpFFException.InvalidData($"Invalid NAL unit type in extradata: {type}");
            if (count > MaxNals - units.Count) throw SharpFFException.InvalidData($"Too many NAL units in extradata: exceeds {MaxNals}");
            for (; count > 0; count--)
            {
                if (e.Length - p < 2) throw Invalid();
                int size = BinaryPrimitives.ReadUInt16BigEndian(e[p..]);
                p += 2;
                if (size < 2 || size > e.Length - p) throw Invalid();
                units.Add(new() { Data = [0, 0, 0, 1, .. e.Slice(p, size)], Type = type, Emit = true });
                p += size;
            }
        }
        if (units.Count == 0) Log.Warn("No parameter sets in the extradata");
        (_units, _parameterSets, _lengthSize, _parsed) = ([.. units], units.Count(static u => u.IsParameterSet), length, true);
        // without units there is extradata of 0 bytes, which is not the same as none
        return units.Count == 0 ? new byte[0] : [.. units.SelectMany(static u => u.Data)];

        static SharpFFException Invalid() => SharpFFException.InvalidData("Invalid hvcC data");
    }

    private void EmitType(Span<byte> o, ref int n, int type)
    {
        uint bit = 1u << (type - Vps);
        if ((_emitted & bit) != 0) return;
        _emitted |= bit;
        foreach (var u in _units)
        {
            if (!u.Emit || u.Type != type) continue;
            u.Data.CopyTo(o[n..]);
            n += u.Data.Length;
            u.Emit = false;
            if (type == Sps) _spsSeen = true;
        }
    }

    /// <summary>flush_extradata_before: the headers a unit of this type depends on.</summary>
    private void EmitBefore(Span<byte> o, ref int n, int type)
    {
        if (type is not (<= RsvVcl31 or Vps or Sps or Pps or SeiPrefix or SeiSuffix)) return;
        EmitType(o, ref n, Vps);
        if (type == Vps) return;
        EmitType(o, ref n, Sps);
        if (type == Sps || type == SeiPrefix && !_spsSeen) return;
        EmitType(o, ref n, Pps);
        if (type is Pps or SeiPrefix) return;
        EmitType(o, ref n, SeiPrefix);
        if (type == SeiSuffix) EmitType(o, ref n, SeiSuffix);
    }

    public override bool Filter(Packet pkt)
    {
        if (pkt.GetSideData(PacketSideDataType.NewExtradata) is { Length: >= 23 } x && (x[0] == 1 || x[0] == 0 && (x[1] != 0 || x[2] > 1)))
        {
            ParseExtradata(x);
            pkt.SideData!.RemoveAll(static s => s.Type == PacketSideDataType.NewExtradata);
        }
        if (!_parsed) return true;
        _in.MoveFrom(pkt);
        try
        {
            ReadOnlySpan<byte> d = _in.Data;
            long total = Scan(d, out bool irap, out bool sets);
            foreach (var u in _units)
            {
                u.Emit = irap && !(sets && u.Matched && u.IsParameterSet);
                if (u.Emit) total += u.Data.Length;
            }
            if (total > int.MaxValue - FFConst.InputPadding) throw SharpFFException.InvalidData("Packet too large");
            (_emitted, _spsSeen) = (0, false);
            var o = pkt.Alloc((int)total);
            int n = 0;
            for (int p = 0; p < d.Length;)
            {
                var unit = Unit1(d, ref p);
                int type = unit[0] >> 1 & 0x3f;
                if (irap) EmitBefore(o, ref n, type);
                if (type == Sps) _spsSeen = true;
                BinaryPrimitives.WriteUInt32BigEndian(o[n..], 1);
                unit.CopyTo(o[(n + 4)..]);
                n += 4 + unit.Length;
            }
            if (irap) EmitType(o, ref n, SeiSuffix);
            if (n < o.Length) o[n..].Clear();
            pkt.CopyProps(_in);
        }
        finally { _in.Unref(); }
        return true;
    }

    private ReadOnlySpan<byte> Unit1(ReadOnlySpan<byte> d, ref int p)
    {
        if (d.Length - p < _lengthSize) throw SharpFFException.InvalidData("Truncated NAL unit size");
        uint size = 0;
        for (int i = 0; i < _lengthSize; i++) size = size << 8 | d[p++];
        if (size < 2 || size > (uint)(d.Length - p)) throw SharpFFException.InvalidData("Invalid NAL unit size");
        p += (int)size;
        return d.Slice(p - (int)size, (int)size);
    }

    /// <summary>Size after the conversion, and which headers the packet repeats itself in front of its first IRAP unit.</summary>
    private long Scan(ReadOnlySpan<byte> d, out bool irap, out bool sets)
    {
        long size = 0;
        irap = sets = false;
        foreach (var u in _units) u.Matched = false;
        int unmatched = _parameterSets, checks = 0, level = 0;
        for (int p = 0; p < d.Length;)
        {
            var unit = Unit1(d, ref p);
            int type = unit[0] >> 1 & 0x3f;
            if (!irap && type == SeiPrefix) level = Pps - Vps;
            if (!irap && type is >= Vps and <= Pps)
            {
                sets = true;
                if (type - Vps >= level)
                {
                    level = type - Vps;
                    if (unmatched > 0 && checks++ < MaxChecks)
                        foreach (var u in _units)
                            if (!u.Matched && u.Type == type && u.Data.AsSpan(4).SequenceEqual(unit)) { u.Matched = true; unmatched--; }
                }
            }
            size += 4 + unit.Length;
            irap |= type is >= BlaWLp and <= RsvIrap23;
        }
        return size;
    }

    public override void Dispose() => _in.Dispose();
}
