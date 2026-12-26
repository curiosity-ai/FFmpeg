// Port of libavformat/evcdec.c, libavformat/evc.c and libavcodec/bsf/evc_frame_merge.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Codec.Evc;
using SharpFF.Util;

namespace SharpFF.Format.MoreVideo;

/// <summary>evc_frame_merge: joins NAL units (with their lengths) to access units, or splits them.</summary>
internal sealed class EvcFrameMergeFilter : PacketFilter
{
    private readonly EvcUnits _units = new();
    private readonly ObuBuffer _unit = new();
    private readonly Packet _in = new(), _props = new();
    private int _pos;
    private bool _haveProps;

    public override bool Filter(Packet pkt)
    {
        _in.MoveFrom(pkt);
        _pos = 0;
        return Next(pkt);
    }

    public override bool Next(Packet pkt)
    {
        if (_pos == 0 && _in.Size > 0 && (!_haveProps || _in.Pts != FFConst.NoPts && _props.Pts == FFConst.NoPts)) CopyProps();
        while (_pos < _in.Size)
        {
            if (!_haveProps) CopyProps();
            var d = _in.Data[_pos..];
            if (d.Length < EvcNal.LengthSize) throw Fail();
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
            if (size == 0 || size > d.Length - EvcNal.LengthSize) throw Fail();
            int total = (int)size + EvcNal.LengthSize;
            int type;
            try { type = _units.Read(d[EvcNal.LengthSize..total]); }
            catch (SharpFFException)
            {
                Fail();
                throw;
            }
            _unit.Add(d[..total]);
            _pos += total;
            if (!_units.EndsAccessUnit(type)) continue;
            Output(pkt);
            return true;
        }
        _in.Unref();
        _pos = 0;
        return false;
    }

    public override bool Flush(Packet pkt)
    {
        if (_unit.Length == 0) return false;
        Output(pkt);
        return true;
    }

    private void CopyProps()
    {
        _props.CopyProps(_in);
        _haveProps = true;
    }

    private void Output(Packet pkt)
    {
        pkt.CopyProps(_props);
        _unit.MoveTo(pkt);
        _haveProps = false;
    }

    private SharpFFException Fail()
    {
        _in.Unref();
        _unit.Clear();
        (_pos, _haveProps) = (0, false);
        return SharpFFException.InvalidData("EVC: invalid NAL unit size");
    }

    public void Reset()
    {
        Fail();
        _units.Clear();
    }

    public override void Dispose() => Fail();
}

internal sealed class EvcDemuxer : Demuxer
{
    private readonly EvcFrameMergeFilter _merge = new();
    private bool _ended;
    private long _expected;

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex | DemuxerFlags.NoTimestamps;

    public static int Probe(ReadOnlySpan<byte> d)
    {
        bool sps = false, pps = false, idr = false;
        int others = 0;
        while (d.Length > EvcNal.LengthSize)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
            d = d[EvcNal.LengthSize..];
            if (size == 0 || size > d.Length) break;
            switch (EvcNal.Type(d))
            {
                case EvcNal.Sps: sps = true; break;
                case EvcNal.Pps: pps = true; break;
                case EvcNal.Idr: idr = true; break;
                case EvcNal.NonIdr: others++; break;
            }
            d = d[(int)size..];
        }
        return sps && pps && (idr || others > 3) ? 51 : 0;
    }

    public override void ReadHeader()
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId, st.NeedParsing) = (MediaType.Video, CodecId.Evc, ParseMode.Headers);
        st.AvgFrameRate = MoreVideoOptions.FrameRate(Options, 25);
        st.SetTimeBase(1, 1200000);
    }

    public override bool ReadPacket(Packet pkt)
    {
        // C keeps what it has after a seek
        if (IO.Position != _expected) _ended = false;
        while (true)
        {
            var head = IO.Peek(EvcNal.LengthSize);
            if (head.IsEmpty)
            {
                if (_ended) return false;
                _ended = true;
                pkt.Unref();
                if (!_merge.Flush(pkt)) return false;
                break;
            }
            if (head.Length < EvcNal.LengthSize) throw SharpFFException.InvalidData("EVC: truncated NAL unit length");
            uint size = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (size is 0 or > int.MaxValue - EvcNal.LengthSize) throw SharpFFException.InvalidData("EVC: invalid NAL unit length");
            if (!IO.ReadPacket(pkt, (int)size + EvcNal.LengthSize) || pkt.Size != size + EvcNal.LengthSize) throw SharpFFException.InvalidData("EVC: truncated NAL unit");
            if (_merge.Filter(pkt)) break;
        }
        _expected = IO.Position;
        pkt.StreamIndex = 0;
        return true;
    }
}

internal static class EvcConfig
{
    private const int Sps = 0, Pps = 1, Aps = 2, Sei = 3;

    /// <summary>ff_isom_write_evcc.</summary>
    public static void Write(IOWriter io, ReadOnlySpan<byte> d, bool complete)
    {
        if (d.Length < 8) throw SharpFFException.InvalidData("EVC extradata too short");
        if (d[0] == 1)
        {
            io.Write(d);
            return;
        }
        var arrays = new List<byte[]>?[4];
        int profile = 0, level = 0, format = 0, width = 0, height = 0, luma = 0, chroma = 0, count = 0;
        uint toolsHigh = 0, toolsLow = 0;
        while (d.Length > EvcNal.LengthSize)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(d);
            d = d[EvcNal.LengthSize..];
            if (size == 0 || size > d.Length) break;
            int type = EvcNal.Type(d);
            if (type < 0) throw SharpFFException.InvalidData("invalid EVC NAL unit type");
            int index = type switch { EvcNal.Sps => Sps, EvcNal.Pps => Pps, EvcNal.Aps => Aps, EvcNal.Sei => Sei, _ => -1 };
            if (index >= 0)
            {
                var unit = d[..(int)size];
                if (arrays[index] is null) count++;
                (arrays[index] ??= []).Add(unit.ToArray());
                if (index == Sps)
                {
                    if (unit.Length <= EvcNal.HeaderSize) throw SharpFFException.InvalidData("invalid EVC SPS");
                    var br = new BitReader(unit[EvcNal.HeaderSize..]);
                    if (br.ReadUe() >= 16) throw SharpFFException.InvalidData("invalid EVC SPS");
                    (profile, level, toolsHigh, toolsLow) = ((int)br.Read(8), (int)br.Read(8), br.Read(32), br.Read(32));
                    format = (int)br.ReadUe();
                    (width, height, luma, chroma) = ((int)br.ReadUe(), (int)br.ReadUe(), (int)br.ReadUe(), (int)br.ReadUe());
                    if ((uint)format > 3 || (uint)luma > 6 || (uint)chroma > 6) throw SharpFFException.InvalidData("invalid EVC SPS");
                }
            }
            d = d[(int)size..];
        }
        if (arrays[Sps] is not { Count: <= 16 }) throw SharpFFException.InvalidData("invalid number of EVC SPS");
        io.WriteByte(1);
        io.WriteByte((byte)profile);
        io.WriteByte((byte)level);
        io.WriteU32BE(toolsHigh);
        io.WriteU32BE(toolsLow);
        io.WriteByte((byte)(format << 6 | luma << 3 | chroma));
        io.WriteU16BE((ushort)width);
        io.WriteU16BE((ushort)height);
        io.WriteByte(3); // lengthSizeMinusOne
        io.WriteByte((byte)count);
        ReadOnlySpan<byte> types = [EvcNal.Sps, EvcNal.Pps, EvcNal.Aps, EvcNal.Sei];
        for (int i = 0; i < 4; i++)
        {
            if (arrays[i] is not { } a) continue;
            io.WriteByte((byte)((complete && i != Sei ? 0x80 : 0) | types[i]));
            io.WriteU16BE((ushort)a.Count);
            foreach (var u in a)
            {
                io.WriteU16BE((ushort)u.Length);
                io.Write(u.AsSpan(0, (ushort)u.Length));
            }
        }
    }
}
