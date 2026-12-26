// Port of libavformat/vvcdec.c and libavcodec/bsf/vvc_mp4toannexb.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Format.MoreVideo;

internal static class VvcProbe
{
    private static bool ValidTemporalId(int plus1, int type) =>
        plus1 == 1 || plus1 != 0 && type is not (>= 7 and <= 11 or 13 or 12 or 14 or 15 or 21 or 22);

    public static int Probe(ReadOnlySpan<byte> buf)
    {
        uint code = uint.MaxValue;
        bool sps = false, pps = false, irap = false, validPps = false, validIrap = false;
        for (int i = 0; i < buf.Length - 1; i++)
        {
            code = (code << 8) + buf[i];
            if ((code & 0xffffff00) != 0x100) continue;
            int nal2 = buf[i + 1], type = nal2 >> 3;
            if ((code & 0x80) != 0 || (code & 0x3F) > 55 || !ValidTemporalId(nal2 & 7, type)) return 0;
            switch (type)
            {
                case 15: sps = true; break;
                case 16:
                    pps = true;
                    validPps |= sps;
                    break;
                case >= 7 and <= 10:
                    irap = true;
                    validIrap |= validPps;
                    break;
            }
        }
        return validIrap ? 51 : sps && pps && irap ? 25 : sps || pps || irap ? 12 : 0;
    }
}

/// <summary>Length prefixed VVC NAL units with a vvcC header to start codes, with the parameter sets in front of IRAP pictures.</summary>
internal sealed class VvcToAnnexBFilter : PacketFilter
{
    private readonly byte[] _headers = [];
    private readonly int _lengthSize;
    private readonly Packet _in = new();

    public override CodecParameters? OutputParameters { get; }

    /// <param name="automatic">Inserted by a muxer, which keeps the original parameters then (as in C).</param>
    public VvcToAnnexBFilter(CodecParameters par, bool automatic = false)
    {
        var e = par.ExtraData;
        if (e.Length < 23 || e is [0, 0, 1, ..] or [0, 0, 0, 1, ..]) return;
        _lengthSize = (e[0] >> 1 & 3) + 1;
        _headers = ParseExtradata(e);
        if (automatic) return;
        var o = par.Clone();
        o.ExtraData = _headers;
        OutputParameters = o;
    }

    /// <summary>Reads like bytestream2_get: zeros after the end.</summary>
    private static int Get(ReadOnlySpan<byte> e, ref int p, int n)
    {
        if (e.Length - p < n)
        {
            p = e.Length;
            return 0;
        }
        int v = 0;
        for (; n > 0; n--) v = v << 8 | e[p++];
        return v;
    }

    /// <summary>vvc_extradata_to_annexb.</summary>
    private static byte[] ParseExtradata(ReadOnlySpan<byte> e)
    {
        int p = 0;
        if ((Get(e, ref p, 1) & 1) != 0)
        {
            int sublayers = Get(e, ref p, 2) >> 4 & 7;
            Get(e, ref p, 1);
            int constraints = Get(e, ref p, 1) & 0x3F;
            for (int i = 0; i < 2 + Math.Max(constraints, 1); i++) Get(e, ref p, 1);
            if (sublayers > 1) Get(e, ref p, 1);
            for (int n = Get(e, ref p, 1); n > 0; n--) Get(e, ref p, 4);
            for (int i = 0; i < 3; i++) Get(e, ref p, 2);
        }
        var o = new List<byte>();
        for (int arrays = Get(e, ref p, 1); arrays > 0; arrays--)
        {
            int type = Get(e, ref p, 1) & 0x1F, count = type is 12 or 13 ? 1 : Get(e, ref p, 2);
            if (type is not (12 or 13 or 14 or 15 or 16 or 23 or 24)) throw SharpFFException.InvalidData($"Invalid NAL unit type in extradata: {type}");
            for (; count > 0; count--)
            {
                int size = Get(e, ref p, 2);
                if (size == 0 || size > e.Length - p) throw SharpFFException.InvalidData("Invalid vvcC data");
                o.AddRange([0, 0, 0, 1]);
                o.AddRange(e.Slice(p, size));
                p += size;
            }
        }
        if (o.Count == 0) Log.Warn("No parameter sets in the extradata");
        return [.. o];
    }

    private ReadOnlySpan<byte> Next(ReadOnlySpan<byte> d, ref int p)
    {
        if (d.Length - p < _lengthSize) throw SharpFFException.InvalidData("Truncated NAL unit size");
        uint size = 0;
        for (int i = 0; i < _lengthSize; i++) size = size << 8 | d[p++];
        if (size < 2 || size > (uint)(d.Length - p)) throw SharpFFException.InvalidData("Invalid NAL unit size");
        p += (int)size;
        return d.Slice(p - (int)size, (int)size);
    }

    public override bool Filter(Packet pkt)
    {
        if (_lengthSize == 0) return true;
        _in.MoveFrom(pkt);
        try
        {
            ReadOnlySpan<byte> d = _in.Data;
            bool irap = false, added = false;
            long total = 0;
            for (int p = 0; p < d.Length;)
            {
                var unit = Next(d, ref p);
                irap |= unit[1] >> 3 is >= 7 and <= 11;
                total += 4 + unit.Length;
            }
            if (irap) total += _headers.Length;
            if (total > int.MaxValue - FFConst.InputPadding) throw SharpFFException.InvalidData("Packet too large");
            var o = pkt.Alloc((int)total);
            int n = 0;
            for (int p = 0; p < d.Length;)
            {
                var unit = Next(d, ref p);
                if (irap && !added && unit[1] >> 3 != 20)
                {
                    _headers.CopyTo(o[n..]);
                    n += _headers.Length;
                    added = true;
                }
                BinaryPrimitives.WriteUInt32BigEndian(o[n..], 1);
                unit.CopyTo(o[(n + 4)..]);
                n += 4 + unit.Length;
            }
            pkt.CopyProps(_in);
        }
        finally { _in.Unref(); }
        return true;
    }
}
