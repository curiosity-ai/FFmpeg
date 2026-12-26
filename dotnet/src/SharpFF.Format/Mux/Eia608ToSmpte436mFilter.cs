// Port of libavcodec/bsf/eia608_to_smpte436m.c and of the encoder in libavcodec/smpte_436m.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mux;

/// <summary>Wraps closed caption byte triples in caption distribution packets for the ancillary data of MXF (line 9, VANC frame, 8 bit luma).</summary>
internal sealed class Eia608ToSmpte436mFilter : PacketFilter
{
    private readonly Packet _in = new();
    private readonly Rational _tb, _rate;
    private readonly byte _rateByte;
    private readonly bool _split;
    private readonly long _creditStep, _creditDen;
    private long _credit, _nextPts = FFConst.NoPts;
    private int _pos, _frames, _sequence;
    private bool _delayed, _busy;

    public Eia608ToSmpte436mFilter(Rational timeBase, Rational? frameRate = null, bool split = false)
    {
        (_tb, _rate, _split) = (timeBase, frameRate ?? new(30000, 1001), split);
        _rateByte = (_rate.Num, _rate.Den) switch
        {
            (24000, 1001) => 0x1F, (24, 1) => 0x2F, (25, 1) => 0x3F, (30000, 1001) => 0x4F, (30, 1) => 0x5F, (50, 1) => 0x6F, (60000, 1001) => 0x7F, (60, 1) => 0x8F,
            _ => throw SharpFFException.InvalidArgument($"cdp_frame_rate not supported: {_rate.Num}/{_rate.Den}"),
        };
        (_creditStep, _creditDen) = (30000L * _rate.Den, 1001L * _rate.Num);
    }

    private long Ts(int frames) => _tb.Num <= 0 || _tb.Den <= 0 ? 0 : MathUtil.RescaleQ(frames, _rate.Invert(), _tb);

    /// <summary>split_cc_count.</summary>
    private int SplitCount(ReadOnlySpan<byte> d, int count)
    {
        for (int i = 0; i < count; i++) if ((d[i * 3] & 3) >= 2) return count;
        long limit;
        while (true)
        {
            _credit += _creditStep;
            limit = _credit / _creditDen;
            _credit -= limit * _creditDen;
            if (limit != 0) break;
            _frames++;
        }
        long first = 0, second = 0;
        for (int i = 0; i < count; i++)
        {
            if ((d[i * 3] & 4) == 0) continue;
            if (((d[i * 3] & 3) == 0 ? first++ : second++) == limit) return i;
        }
        return count;
    }

    public override bool Filter(Packet pkt)
    {
        _in.MoveFrom(pkt);
        (_pos, _frames, _busy) = (0, 0, true);
        _delayed = _nextPts != FFConst.NoPts && _in.Pts != FFConst.NoPts && _in.Pts < _nextPts;
        if (_delayed)
        {
            if (_in.Dts != FFConst.NoPts) _in.Dts += _nextPts - _in.Pts;
            _in.Pts = _nextPts;
        }
        else _credit = Math.Max(_creditDen - _creditStep, 0);
        _nextPts = FFConst.NoPts;
        return Next(pkt);
    }

    public override bool Next(Packet pkt)
    {
        if (!_busy) return false;
        ReadOnlySpan<byte> data = _in.Data[_pos..];
        int total = data.Length / 3, count = _split ? SplitCount(data, total) : total;
        if (count > 31) count = total = 31; // the payload has room for more
        int size = 9 + 3 * count + 4;
        pkt.CopyProps(_in);
        var o = pkt.Alloc(2 + 14 + (3 + size + 3 & ~3));
        o.Clear();
        o[1] = 1;
        o[3] = 9; // line
        (o[4], o[5]) = (1, 4); // wrapping type, sample coding
        BinaryPrimitives.WriteUInt16BigEndian(o[6..], (ushort)(3 + size));
        BinaryPrimitives.WriteInt32BigEndian(o[8..], o.Length - 16);
        BinaryPrimitives.WriteInt32BigEndian(o[12..], 1);
        (o[16], o[17], o[18]) = (0x61, 1, (byte)size);
        var p = o.Slice(19, size);
        (p[0], p[1], p[2], p[3], p[4]) = (0x96, 0x69, (byte)size, _rateByte, 0x43);
        BinaryPrimitives.WriteUInt16BigEndian(p[5..], (ushort)_sequence);
        (p[7], p[8]) = (0x72, (byte)(count | 0xE0));
        for (int i = 0; i < count; i++) (p[9 + 3 * i], p[10 + 3 * i], p[11 + 3 * i]) = ((byte)(data[3 * i] | 0xF8), data[3 * i + 1], data[3 * i + 2]);
        p[^4] = 0x74;
        BinaryPrimitives.WriteUInt16BigEndian(p[^3..], (ushort)_sequence);
        int sum = 0;
        foreach (byte b in p) sum += b;
        p[^1] = (byte)-sum;
        _sequence = _sequence + 1 & 0xFFFF;
        if (_split)
        {
            if (_in.Pts != FFConst.NoPts) pkt.Pts += Ts(_frames);
            if (_in.Dts != FFConst.NoPts) pkt.Dts += Ts(_frames);
            if (count < total || _frames != 0 || _delayed)
            {
                if (count < total || _frames != 0) pkt.Duration = Ts(1);
                _pos += count * 3;
                _frames++;
                if (_in.Pts != FFConst.NoPts) _nextPts = _in.Pts + Ts(_frames);
            }
        }
        if (count == total)
        {
            _busy = false;
            _in.Unref();
        }
        return true;
    }
}
