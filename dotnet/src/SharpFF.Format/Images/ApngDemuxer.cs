// Port of libavformat/apngdec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Images;

internal sealed class ApngDemuxer : Demuxer
{
    private const uint Fctl = 0x6663544C, Fdat = 0x66644154, Iend = 0x49454E44, Actl = 0x6163544C;
    private int _maxFps, _defaultFps, _duration;
    private bool _ignoreLoop, _key;
    private uint _numPlay, _loop, _expected;
    private byte[] _buf = [];

    public override DemuxerFlags Flags => DemuxerFlags.GenericIndex;

    private uint BE(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32BigEndian(s);

    /// <summary>Length and tag of the chunk at the current position without consuming it; false at end of file.</summary>
    private bool PeekChunk(out uint len, out uint tag)
    {
        var p = IO.Peek(8);
        (len, tag) = p.Length < 8 ? (0, 0) : (BE(p), BE(p[4..]));
        return p.Length >= 8;
    }

    public override void ReadHeader()
    {
        _ignoreLoop = Options.GetBool("ignore_loop", 1) != 0;
        _maxFps = Options.GetInt("max_fps", 0, 0, int.MaxValue);
        _defaultFps = Options.GetInt("default_fps", 15, 0, int.MaxValue);
        if (IO.ReadU64BE() != 0x89504e470d0a1a0a || !PeekChunk(out uint len, out uint tag) || len != 13 || tag != 0x49484452)
            throw SharpFFException.InvalidData("not an APNG file");
        var extra = new List<byte>(IO.ReadBytes(25));
        if (extra.Count != 25) throw SharpFFException.InvalidData("truncated IHDR");
        var st = NewStream();
        st.SetTimeBase(1, 100000);
        var ihdr = extra.ToArray().AsSpan();
        (st.Par.CodecType, st.Par.CodecId, st.Par.Width, st.Par.Height) = (MediaType.Video, CodecId.Apng, (int)BE(ihdr[8..]), (int)BE(ihdr[12..]));
        if (st.Par.Width <= 0 || st.Par.Height <= 0) throw SharpFFException.InvalidArgument("invalid APNG size");
        bool found = false;
        while (true)
        {
            if (!PeekChunk(out len, out tag)) throw SharpFFException.InvalidData("APNG without fcTL");
            if (len > int.MaxValue - 12) throw SharpFFException.InvalidData("invalid chunk");
            if (tag == Fctl)
            {
                if (!found || len != 26) throw SharpFFException.InvalidData("unexpected fcTL");
                break;
            }
            if (IO.Length >= 0 && len + 12 > IO.Length - IO.Position) throw SharpFFException.InvalidData("truncated APNG header");
            var chunk = IO.ReadBytes((int)len + 12);
            if (chunk.Length != len + 12) throw SharpFFException.InvalidData("truncated APNG header");
            if (tag == Actl)
            {
                found = true;
                _numPlay = len >= 8 ? BE(chunk.AsSpan(12)) : 0;
            }
            extra.AddRange(chunk);
        }
        st.Par.ExtraData = [.. extra];
    }

    private void CheckSequence(uint n)
    {
        if (n != _expected) Log.Warn($"Invalid APNG sequence number {n}, expected {_expected}");
        _expected = n + 1;
    }

    private void ReadFctl(ReadOnlySpan<byte> d)
    {
        var st = Streams[0];
        uint seq = BE(d), w = BE(d[4..]), h = BE(d[8..]), x = BE(d[12..]), y = BE(d[16..]);
        int num = BinaryPrimitives.ReadUInt16BigEndian(d[20..]), den = BinaryPrimitives.ReadUInt16BigEndian(d[22..]);
        int dispose = d[24], blend = d[25];
        CheckSequence(seq);
        if (den == 0) den = 100;
        if (num == 0 || _maxFps != 0 && den / num > _maxFps) (num, den) = (1, _defaultFps & 0xFFFF);
        _duration = (int)MathUtil.RescaleQ(num, new(1, den), st.TimeBase);
        uint sw = (uint)st.Par.Width, sh = (uint)st.Par.Height;
        if (w != sw || h != sh || x != 0 || y != 0)
        {
            if (seq == 0 || x >= sw || w > sw - x || y >= sh || h > sh - y) throw SharpFFException.InvalidData("invalid fcTL rectangle");
            _key = false;
        }
        else
        {
            if (seq == 0 && dispose == 2) dispose = 1;
            _key = dispose == 1 || blend == 0;
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            if (!PeekChunk(out uint len, out uint tag)) return false;
            if (tag == Iend)
            {
                _loop++;
                if (_ignoreLoop || _numPlay >= 1 && _loop == _numPlay) return false;
                _expected = 0;
                IO.Seek(Streams[0].Par.ExtraData.Length + 8);
                pkt.StreamIndex = 0;
                return true; // C returns an empty packet here, which takes one frame duration
            }
            if (tag != Fctl) throw SharpFFException.NotSupported($"In-stream tag={tag:X8} len={len}");
            if (len != 26) throw SharpFFException.InvalidData("invalid fcTL size");
            long pos = IO.Position;
            int size = 0;
            Append(38, ref size, true);
            ReadFctl(_buf.AsSpan(8, 26));
            if (!PeekChunk(out len, out tag) || len > 0x7fffffff || tag is Fctl or Iend) throw SharpFFException.InvalidData("empty APNG frame");
            bool first = true;
            while (tag != 0 && tag is not (Fctl or Iend))
            {
                if (len > 0x7fffffff - 64) throw SharpFFException.InvalidData("invalid chunk");
                int at = size;
                Append((int)len + 12, ref size, tag == Fdat);
                if (tag == Fdat)
                {
                    if (len < 4) throw SharpFFException.InvalidData("invalid fdAT");
                    CheckSequence(BE(_buf.AsSpan(at + 8)));
                }
                first = false;
                if (!PeekChunk(out len, out tag)) break;
            }
            if (first) throw SharpFFException.InvalidData("empty APNG frame");
            pkt.CopyFrom(_buf.AsSpan(0, size));
            if (_key) pkt.Flags |= PacketFlags.Key;
            (pkt.StreamIndex, pkt.Duration, pkt.Position) = (0, _duration, pos);
            return true;
        }
    }

    private void Append(int n, ref int size, bool exact)
    {
        long left = IO.Length >= 0 ? IO.Length - IO.Position : n;
        if (left < n)
        {
            if (exact) throw SharpFFException.InvalidData("truncated APNG chunk");
            n = (int)left;
        }
        if (_buf.Length < size + (long)n) Array.Resize(ref _buf, (int)Math.Min(Math.Max(size + (long)n, _buf.Length * 2L), Array.MaxLength));
        int got = IO.ReadExact(_buf.AsSpan(size, n));
        if (exact && got != n) throw SharpFFException.InvalidData("truncated APNG chunk");
        size += got;
    }
}
