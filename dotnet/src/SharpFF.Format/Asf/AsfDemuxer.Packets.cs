// Port of libavformat/asfdec_f.c (LGPL-2.1-or-later): packets, payload reassembly and seeking.
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Util;

namespace SharpFF.Format.Asf;

public sealed partial class AsfDemuxer
{
    private const int FrameHeaderSize = 6;

    private int _packetSizeLeft, _packetFlags, _packetProperty, _packetTimestamp, _segSizeType, _segments, _seq, _replicSize, _padSize;
    private bool _keyFrame, _tsIsPts;
    private uint _fragOffset, _fragSize;
    private long _fragTimestamp, _timeStart, _packetPos;
    private int _multiSize, _timeDelta, _streamIndex, _usesStdEcc, _indexRead;
    private AsfStream? _cur;

    /// <summary>DO_2BITS: a field of 0, 1, 2 or 4 bytes.</summary>
    private uint ReadVar(int bits, ref int rsize, uint def)
    {
        switch (bits & 3)
        {
            case 3: rsize += 4; return IO.ReadU32LE();
            case 2: rsize += 2; return IO.ReadU16LE();
            case 1: rsize++; return IO.ReadByte();
            default: return def;
        }
    }

    /// <summary>asf_get_packet: reads the header of the next data packet; false when it is damaged.</summary>
    private bool GetPacketHeader()
    {
        int rsize = 8, c, d;
        if (_usesStdEcc > 0)
        {   // resynchronise on the error correction data
            int off = _noResyncSearch ? 3 : 32768, e = -1;
            c = d = -1;
            while (off-- > 0)
            {
                c = d;
                d = e;
                e = IO.ReadByte();
                if (c == 0x82 && d == 0 && e == 0) break;
            }
            if (c != 0x82 && !IO.Eof) Log.Error($"ff asf bad header {c:x} at:{IO.Position}");
            if ((c & 0x8f) == 0x82)
            {
                if (d != 0 || e != 0) return false;
                c = IO.ReadByte();
                d = IO.ReadByte();
                rsize += 3;
            }
            else if (!IO.Eof) IO.Skip(-1);
        }
        else
        {
            c = IO.ReadByte();
            if ((c & 0x80) != 0)
            {
                rsize++;
                d = 0;
                int e = 0;
                if ((c & 0x60) == 0)
                {
                    d = IO.ReadByte();
                    e = IO.ReadByte();
                    IO.Skip((c & 0xF) - 2);
                    rsize += c & 0xF;
                    if (c == 0x92 && (d & 0xF) == 2 && _packetSize > 3 && _packetSize == _minPacketSize)
                    {   // a packet without payloads
                        (_segments, _packetSizeLeft, _padSize) = (0, 0, _packetSize - 3);
                        return true;
                    }
                }
                if (_usesStdEcc == 0) _usesStdEcc = c == 0x82 && d == 0 && e == 0 ? 1 : -1;
                c = IO.ReadByte();
            }
            else _usesStdEcc = -1;
            d = IO.ReadByte();
        }
        (_packetFlags, _packetProperty) = (c, d);
        uint length = ReadVar(c >> 5, ref rsize, (uint)_packetSize);
        ReadVar(c >> 1, ref rsize, 0); // sequence, ignored
        uint pad = ReadVar(c >> 3, ref rsize, 0);
        if (length is 0 or >= 1u << 29 || pad >= length) return false;
        _packetTimestamp = (int)IO.ReadU32LE();
        IO.ReadU16LE(); // duration
        if ((c & 1) != 0)
        {
            _segSizeType = IO.ReadByte();
            rsize++;
            _segments = _segSizeType & 0x3f;
        }
        else (_segments, _segSizeType) = (1, 0x80);
        if (rsize > length - pad)
        {
            _packetSizeLeft = 0;
            return false;
        }
        _packetSizeLeft = (int)(length - pad - (uint)rsize);
        if (length < _minPacketSize) pad += _minPacketSize - length;
        _padSize = (int)pad;
        return true;
    }

    /// <summary>asf_read_frame_header.</summary>
    private bool ReadFrameHeader()
    {
        int rsize = 1, num = IO.ReadByte();
        _segments--;
        _keyFrame = num >> 7 != 0;
        _streamIndex = _asfIdToAvId[num & 0x7f];
        var a = Track(num & 0x7f);
        _seq = (int)ReadVar(_packetProperty >> 4, ref rsize, 0);
        _fragOffset = ReadVar(_packetProperty >> 2, ref rsize, 0);
        _replicSize = (int)ReadVar(_packetProperty, ref rsize, 0);
        if (rsize + (long)_replicSize > _packetSizeLeft) return false;
        if (_replicSize >= 8)
        {
            long end = IO.Position + _replicSize;
            a.PacketObjSize = (int)IO.ReadU32LE();
            if (a.PacketObjSize is >= 1 << 24 or < 0)
            {
                a.PacketObjSize = 0;
                return false;
            }
            _fragTimestamp = IO.ReadU32LE();
            ReadPayloadExtensions(a, end);
            IO.Seek(end);
            rsize += _replicSize;
        }
        else if (_replicSize == 1)
        {   // compressed payloads: frag_offset holds the presentation time
            _timeStart = _fragOffset;
            _fragOffset = 0;
            _fragTimestamp = _packetTimestamp;
            _timeDelta = IO.ReadByte();
            rsize++;
        }
        else if (_replicSize != 0) return false;
        if ((_packetFlags & 1) != 0)
        {
            _fragSize = ReadVar(_segSizeType >> 6, ref rsize, 0);
            if (rsize > _packetSizeLeft) return false;
            if (_fragSize > (uint)(_packetSizeLeft - rsize))
            {
                if (_fragSize > (uint)(_packetSizeLeft - rsize + _padSize)) return false;
                int diff = (int)_fragSize - (_packetSizeLeft - rsize);
                _packetSizeLeft += diff;
                _padSize -= diff;
            }
        }
        else _fragSize = (uint)(_packetSizeLeft - rsize);
        if (_replicSize == 1)
        {
            _multiSize = (int)_fragSize;
            if (_multiSize > _packetSizeLeft) return false;
        }
        _packetSizeLeft -= rsize;
        return true;
    }

    private void ReadPayloadExtensions(AsfStream a, long end)
    {
        for (int i = 0; i < a.PayloadExtCount; i++)
        {
            var (type, size) = a.Payload[i];
            if (size == 0xFFFF) size = IO.ReadU16LE();
            long payEnd = IO.Position + size;
            if (payEnd > end) break;
            if (type == 0x54)
            {
                int num = IO.ReadByte(), den = IO.ReadByte();
                if (num > 0 && den > 0 && _streamIndex >= 0) Streams[_streamIndex].SampleAspectRatio = new(num, den);
            }
            else if (type == 0x2A)
            {
                IO.Skip(8);
                long ts0 = (long)IO.ReadU64LE();
                IO.ReadU64LE();
                _fragTimestamp = ts0 != -1 ? ts0 / 10000 : FFConst.NoPts;
                _tsIsPts = true;
            }
            IO.Seek(payEnd);
        }
    }

    /// <summary>set_packet_duration: the last packet of an audio stream ends with the file.</summary>
    private void SetPacketDuration(CodecParameters par, Packet pkt)
    {
        long ts = pkt.Pts != FFConst.NoPts ? pkt.Pts : pkt.Dts;
        if ((FormatFlags & FormatFlags.NoFillIn) != 0 || par.CodecType != MediaType.Audio || par.SampleRate <= 0 || _playEnd == 0 || ts == FFConst.NoPts || ts >= _playEnd) return;
        long left = _playEnd - ts;
        int samples = AudioUtil.FrameDuration(par, pkt.Size);
        if (samples > 0)
        {
            if (par.CodecId is CodecId.Wmav1 or CodecId.Wmav2 && par.FrameSize <= 1 && MathUtil.Rescale(samples, 1000, par.SampleRate) > left) pkt.Duration = left;
        }
        else if (_dataStreams == 1 && _segments < 1 && (_replicSize != 1 || _multiSize == 0) && _dataObjectSize != -1 &&
            IO.Position + _packetSizeLeft + _padSize >= _dataObjectOffset + _dataObjectSize) pkt.Duration = left;
    }

    private enum ParseResult { Packet, NeedHeader, Eof }

    private void SkipFragment(int n)
    {
        IO.Skip(n);
        _packetSizeLeft -= n;
    }

    /// <summary>asf_parse_packet.</summary>
    private ParseResult ParsePayloads(Packet pkt)
    {
        while (true)
        {
            if (IO.Eof) return ParseResult.Eof;
            if (_packetSizeLeft < FrameHeaderSize || _segments < 1 && _timeStart == 0)
            {
                IO.Skip(_packetSizeLeft + _padSize);
                _packetPos = IO.Position;
                return _dataObjectSize != -1 && (ulong)(_packetPos - _dataObjectOffset) >= (ulong)_dataObjectSize ? ParseResult.Eof : ParseResult.NeedHeader;
            }
            if (_timeStart == 0)
            {
                if (!ReadFrameHeader())
                {
                    _timeStart = _segments = 0;
                    continue;
                }
                if (_streamIndex < 0 || Streams[_streamIndex].Discard || !_keyFrame && (Streams[_streamIndex].DiscardLevel >= 32 || Track(Streams[_streamIndex].Id).SkipToKey))
                {
                    _timeStart = 0;
                    SkipFragment((int)_fragSize);
                    continue;
                }
                _cur = Track(Streams[_streamIndex].Id);
                if (_fragOffset == 0) _cur.SkipToKey = false;
            }
            var a = _cur!;
            if (a.FragOffset == 0 && _fragOffset != 0)
            {   // the start of this object is missing
                SkipFragment((int)_fragSize);
                continue;
            }
            if (_replicSize == 1)
            {
                _fragTimestamp = _timeStart;
                _timeStart += _timeDelta;
                a.PacketObjSize = IO.ReadByte();
                _fragSize = (uint)a.PacketObjSize;
                _packetSizeLeft--;
                _multiSize--;
                if (_multiSize < a.PacketObjSize)
                {
                    _timeStart = 0;
                    SkipFragment(_multiSize);
                    continue;
                }
                _multiSize -= a.PacketObjSize;
            }
            var par = Streams[_streamIndex].Par;
            if (a.Pkt.Size != a.PacketObjSize || (uint)a.FragOffset + _fragSize > (uint)a.Pkt.Size) StartObject(a, par);
            _packetSizeLeft -= (int)_fragSize;
            if (_packetSizeLeft < 0) continue;
            if (_fragOffset >= a.Pkt.Size || _fragSize > a.Pkt.Size - _fragOffset) continue;
            if (_fragOffset != a.FragOffset && !a.PktClean)
            {
                a.Pkt.Data[a.FragOffset..].Clear();
                a.PktClean = true;
            }
            int read = IO.ReadExact(a.Pkt.Data.Slice((int)_fragOffset, (int)_fragSize));
            if (read != _fragSize)
            {
                if (_fragOffset + read == 0) return ParseResult.Eof;
                if (a.DsSpan > 1)
                {   // the scrambling is undone below, which needs the whole object
                    a.Pkt.Data.Slice((int)_fragOffset + read, (int)_fragSize - read).Clear();
                    read = (int)_fragSize;
                }
                else a.Pkt.Shrink((int)_fragOffset + read);
            }
            a.FragOffset += read;
            if (a.FragOffset != a.Pkt.Size) continue;
            if (par.CodecId == CodecId.Mpeg2video && a.Pkt.Size > 100 && !a.Pkt.Data.ContainsAnyExcept((byte)0))
            {
                a.FragOffset = 0;
                a.Pkt.Unref();
                continue;
            }
            if (a.DsSpan > 1) Descramble(a);
            SetPacketDuration(par, a.Pkt);
            a.FragOffset = 0;
            pkt.MoveFrom(a.Pkt);
            return ParseResult.Packet;
        }
    }

    private void StartObject(AsfStream a, CodecParameters par)
    {
        if (a.Pkt.Size > 0)
        {
            a.FragOffset = 0;
            Log.Verbose($"freeing incomplete packet size {a.Pkt.Size}, new {a.PacketObjSize}");
        }
        a.Pkt.Unref();
        a.Pkt.Alloc(a.PacketObjSize);
        a.Seq = (byte)_seq;
        if (_fragTimestamp != FFConst.NoPts)
        {
            if (_tsIsPts) a.Pkt.Pts = _fragTimestamp - _preroll; else a.Pkt.Dts = _fragTimestamp - _preroll;
        }
        a.Pkt.StreamIndex = _streamIndex;
        a.Pkt.Position = _packetPos;
        a.PktClean = false;
        if (a.PaletteChanged)
        {
            a.Pkt.SetSideData(PacketSideDataType.Palette, a.Palette!);
            a.PaletteChanged = false;
        }
        if (par.CodecType == MediaType.Audio) _keyFrame = true;
        if (_keyFrame) a.Pkt.Flags |= PacketFlags.Key;
    }

    private static void Descramble(AsfStream a)
    {
        int size = a.Pkt.Size, chunk = a.DsChunkSize;
        if (size != a.DsPacketSize * a.DsSpan)
        {
            Log.Error($"pkt.size != ds_packet_size * ds_span ({size} {a.DsPacketSize} {a.DsSpan})");
            return;
        }
        using var src = new Packet();
        src.Ref(a.Pkt);
        var dst = a.Pkt.Alloc(size); // keeps the properties
        for (int offset = 0; offset < size; offset += chunk)
        {
            int off = offset / chunk, row = off / a.DsSpan, col = off % a.DsSpan;
            src.Data.Slice((row + col * a.DsPacketSize / chunk) * chunk, chunk).CopyTo(dst[offset..]);
        }
    }

    public override bool ReadPacket(Packet pkt)
    {
        while (true)
        {
            var r = ParsePayloads(pkt);
            if (r != ParseResult.NeedHeader) return r == ParseResult.Packet;
            GetPacketHeader();
            _timeStart = 0;
        }
    }

    // ---------------------------------------------------------------- seeking

    private void ResetHeader()
    {
        _packetSizeLeft = _packetFlags = _packetProperty = _packetTimestamp = _segSizeType = _segments = _seq = _replicSize = _padSize = 0;
        _keyFrame = false;
        _fragOffset = _fragSize = 0;
        _fragTimestamp = _timeStart = 0;
        _multiSize = _timeDelta = 0;
        foreach (var a in _streams)
        {
            if (a is null) continue;
            a.Pkt.Unref();
            a.PacketObjSize = a.FragOffset = a.Seq = 0;
        }
        _cur = null;
    }

    private void SkipToKey()
    {
        for (int i = 0; i < MaxStreamId; i++)
            if (_asfIdToAvId[i] is >= 0 and var j && Streams[j].Par.CodecType == MediaType.Video) Track(i).SkipToKey = true;
    }

    protected override bool HasReadTimestamp => true;

    protected override long ReadTimestamp(int streamIndex, ref long ppos, long limit)
    {
        long pos = ppos;
        var start = new long[MaxStreamId];
        start.AsSpan().Fill(pos);
        if (_packetSize > 0) pos = (pos + _packetSize - 1 - _dataOffset) / _packetSize * _packetSize + _dataOffset;
        ppos = pos;
        if (pos < 0) return FFConst.NoPts;
        IO.Seek(pos);
        FlushReader();
        ResetHeader();
        using var pkt = new Packet();
        while (ReadFrame(pkt))
        {
            long pts = pkt.Dts;
            if (pkt.IsKey)
            {
                var st = Streams[pkt.StreamIndex];
                pos = pkt.Position;
                AddIndexEntry(st, pos, pts, pkt.Size, (int)(pos - start[st.Id] + 1), IndexFlags.Keyframe);
                start[st.Id] = pos + 1;
                if (st.Index == streamIndex)
                {
                    ppos = pos;
                    return pts;
                }
            }
            pkt.Unref();
        }
        return FFConst.NoPts;
    }

    /// <summary>asf_build_simple_index; false on errors.</summary>
    private bool BuildSimpleIndex(int streamIndex)
    {
        long current = IO.Position;
        try
        {
            IO.Seek(_dataObjectOffset + _dataObjectSize);
            while (true)
            {
                var g = IO.ReadGuid();
                if (IO.Eof) return false;
                if (g == AsfGuids.SimpleIndexHeader) break;
                long size = (long)IO.ReadU64LE();
                if (size < 24 || IO.Eof) return true;
                if (size > long.MaxValue / 2) return false;
                IO.Skip(size - 24);
            }
            IO.ReadU64LE();
            IO.ReadGuid();
            if (IO.Eof) return false;
            long interval = (long)IO.ReadU64LE(), last = -1;
            IO.ReadU32LE();
            int count = (int)IO.ReadU32LE();
            for (int i = 0; i < count; i++)
            {
                int number = (int)IO.ReadU32LE();
                IO.ReadU16LE();
                long pos = _dataOffset + _packetSize * (long)number, pts = Math.Max(MathUtil.Rescale(interval, i, 10000) - _preroll, 0);
                if (IO.Eof) return false;
                if (pos == last) continue;
                AddIndexEntry(Streams[streamIndex], pos, pts, _packetSize, 0, IndexFlags.Keyframe);
                last = pos;
            }
            _indexRead = count > 1 ? 1 : 0;
            return true;
        }
        finally
        {
            IO.Seek(current);
        }
    }

    public override bool Seek(int streamIndex, long pts, SeekFlags flags)
    {
        if (_packetSize <= 0) return false;
        if (pts == 0)
        {   // this fixes the case of audio-only files whose index starts late
            ResetHeader();
            IO.Seek(_dataOffset);
            return true;
        }
        if (_indexRead == 0 && !BuildSimpleIndex(streamIndex)) _indexRead = -1;
        var index = Streams[streamIndex].PacketIndex;
        if (_indexRead > 0 && index.Search(pts, flags) is >= 0 and var i)
        {
            if (index[i].Pos < 0) return false;
            IO.Seek(index[i].Pos);
            ResetHeader();
            SkipToKey();
            return true;
        }
        if (!SeekBinary(streamIndex, pts, flags)) return false;
        ResetHeader();
        SkipToKey();
        return true;
    }
}
