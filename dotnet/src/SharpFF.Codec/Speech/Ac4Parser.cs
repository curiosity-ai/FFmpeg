// Port of libavcodec/ac4_parser.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>Splits an AC-4 stream with sync frames into raw frames; reads the sample rate and duration from the table of contents.</summary>
internal sealed class Ac4Parser : Parser
{
    /// <summary>Distance in the stream between the stored prefix CRCs.</summary>
    private const int CrcStep = 256;
    /// <summary>A sync frame is at most 7 + 0xffffff + 2 bytes.</summary>
    private const int CrcZeroPowers = 25;
    private const int Slots = 4; // AV_PARSER_PTS_NB

    /// <summary>Frame duration in units of 1/5 sample, indexed by frame_rate_index.</summary>
    private static ReadOnlySpan<ushort> DurationX5 => [10010, 10000, 9600, 8008, 8000, 5005, 5000, 4800, 4004, 4000, 2400, 2002, 2000, 10240];

    private struct Toc { public int SampleRate, RateIndex, Sequence; public bool IFrame; }

    private readonly CodecParameters _par = new() { CodecType = MediaType.Audio, CodecId = CodecId.Ac4 };
    private byte[] _buf = [];
    private int _length, _pos, _out, _nextPhase, _versionOffset;
    private bool _versionDone;

    // The timestamps that ff_fetch_timestamp selects from, and the packet containing the current candidate, which may have left them.
    private readonly InputStamp[] _stamps = new InputStamp[Slots];
    private int _slot;
    private InputStamp _input, _packet;
    private (long Pts, long Dts, long Pos, long Offset) _stamp = (FFConst.NoPts, FFConst.NoPts, -1, 0);
    private long _frameOffset, _nextFrameOffset;
    private bool _started;

    // _crcSteps[i] is the CRC of the stream up to _crcOrigin + i * CrcStep, so that overlapping candidates do not read the same bytes repeatedly.
    private ushort[] _crcSteps = [];
    private int _crcCount;
    private long _crcOrigin;
    private ushort[]? _crcZeros;

    public override bool OwnsTimestamps => true;

    public override void BeginInput(in InputStamp stamp)
    {
        _input = stamp;
        if (!_started) (_started, _nextFrameOffset) = (true, stamp.Current);
        if (_stamps[_slot].Begin == stamp.Begin && _stamps[_slot].End == stamp.End) return;
        _slot = (_slot + 1) & (Slots - 1);
        _stamps[_slot] = stamp;
    }

    public override void Reset()
    {
        _length = _pos = _out = _nextPhase = _versionOffset = _crcCount = _slot = 0;
        _versionDone = _started = false;
        _frameOffset = _nextFrameOffset = 0;
        _packet = default;
        Array.Clear(_stamps);
    }

    /// <summary>Bits after the end are zero.</summary>
    private static int Bits(ReadOnlySpan<byte> b, ref int pos, int count)
    {
        int v = 0;
        for (; count > 0; count--, pos++) v = v << 1 | ((uint)(pos >> 3) < (uint)b.Length ? b[pos >> 3] >> (7 - (pos & 7)) & 1 : 0);
        return v;
    }

    /// <summary>ac4_toc() up to b_iframe_global, ETSI TS 103 190-1 clause 4.2.3.1. 1 on success, 0 if truncated, -1 for reserved values.</summary>
    private int ParseToc(out Toc toc, ReadOnlySpan<byte> b)
    {
        toc = default;
        if (b.IsEmpty) return 0;
        int pos = 0, end = b.Length * 8;
        if (_versionDone) pos = _versionOffset;
        else
        {
            if (Bits(b, ref pos, 2) == 3) // bitstream_version
            {
                if (_versionOffset != 0) pos = _versionOffset;
                do
                {
                    if (end - pos < 3)
                    {
                        _versionOffset = pos;
                        return 0;
                    }
                    pos += 2;
                } while (Bits(b, ref pos, 1) != 0);
            }
            (_versionOffset, _versionDone) = (pos, true);
        }
        toc.Sequence = Bits(b, ref pos, 10);
        if (Bits(b, ref pos, 1) != 0 && Bits(b, ref pos, 3) != 0) pos += 2; // b_wait_frames, wait_frames
        bool fs48 = Bits(b, ref pos, 1) != 0;
        toc.RateIndex = Bits(b, ref pos, 4);
        toc.IFrame = Bits(b, ref pos, 1) != 0;
        if (pos > end) return 0;
        if (toc.RateIndex >= DurationX5.Length || !fs48 && toc.RateIndex != 13) return -1;
        toc.SampleRate = fs48 ? 48000 : 44100;
        return 1;
    }

    private static uint CrcApply(ReadOnlySpan<ushort> map, uint crc)
    {
        uint r = 0;
        for (int i = 0; crc != 0; i++, crc >>= 1)
            if ((crc & 1) != 0) r ^= map[i];
        return r;
    }

    /// <summary>The CRC after appending zero bytes, as in zlib crc32_combine().</summary>
    private uint CrcAppendZeros(uint crc, int len)
    {
        if (_crcZeros is null)
        {
            _crcZeros = new ushort[CrcZeroPowers * 16];
            for (int i = 0; i < 16; i++) _crcZeros[i] = (ushort)Crc.Crc16Ansi.Update(1u << i, [0]);
            for (int i = 16; i < _crcZeros.Length; i++) _crcZeros[i] = (ushort)CrcApply(_crcZeros.AsSpan((i & ~15) - 16, 16), _crcZeros[i - 16]);
        }
        for (int k = 0; len != 0; k++, len >>= 1)
            if ((len & 1) != 0) crc = CrcApply(_crcZeros.AsSpan(k * 16, 16), crc);
        return crc;
    }

    /// <summary>
    /// CRC of <paramref name="size"/> bytes at stream offset <paramref name="start"/>; <paramref name="data"/> begins at stream offset <paramref name="dataPos"/>.
    /// The CRC is linear, so the bytes between two stored prefixes contribute the difference of their CRCs.
    /// </summary>
    private uint CrcRange(ReadOnlySpan<byte> data, long dataPos, long start, int size)
    {
        long end = start + size;
        if (_crcCount == 0 || start < _crcOrigin || _crcOrigin + (long)(_crcCount - 1) * CrcStep < dataPos)
        {
            if (_crcSteps.Length == 0) _crcSteps = new ushort[64];
            (_crcSteps[0], _crcCount, _crcOrigin) = (0, 1, start);
        }
        // drop the prefixes before start, at most as many as are kept
        int first = (int)Math.Min((start - _crcOrigin) / CrcStep, _crcCount - 1);
        if (first != 0 && first >= _crcCount - first)
        {
            _crcCount -= first;
            _crcSteps.AsSpan(first, _crcCount).CopyTo(_crcSteps);
            _crcOrigin += (long)first * CrcStep;
        }
        first = (int)((start - _crcOrigin + CrcStep - 1) / CrcStep);
        int last = (int)((end - _crcOrigin) / CrcStep);
        int at = (int)(start - dataPos);
        if (first >= last) return Crc.Crc16Ansi.Update(0, data.Slice(at, size));
        if (last >= _crcCount)
        {
            if (_crcSteps.Length <= last) Array.Resize(ref _crcSteps, Math.Max(last + 1, _crcSteps.Length * 2));
            for (int i = _crcCount; i <= last; i++)
                _crcSteps[i] = (ushort)Crc.Crc16Ansi.Update(_crcSteps[i - 1], data.Slice((int)(_crcOrigin + (long)(i - 1) * CrcStep - dataPos), CrcStep));
            _crcCount = last + 1;
        }
        long midStart = _crcOrigin + (long)first * CrcStep, midEnd = _crcOrigin + (long)last * CrcStep;
        uint crc = Crc.Crc16Ansi.Update(0, data.Slice(at, (int)(midStart - start)));
        crc = CrcAppendZeros(crc ^ _crcSteps[first], (int)(midEnd - midStart)) ^ _crcSteps[last];
        return Crc.Crc16Ansi.Update(crc, data.Slice((int)(midEnd - dataPos), (int)(end - midEnd)));
    }

    /// <summary>
    /// Whether the data starts with a valid sync frame, ETSI TS 103 190-1 annex G: its size, 0 if more data is needed, -1 if it does not.
    /// </summary>
    private int CheckFrame(ReadOnlySpan<byte> b, long pos, out int header, out int payload, out Toc toc)
    {
        (header, payload, toc) = (4, 0, default);
        if (b.Length < 2) return 0;
        if (b[0] != 0xAC || b[1] is not (0x40 or 0x41)) return -1;
        if (b.Length < 4) return 0;
        payload = BinaryPrimitives.ReadUInt16BigEndian(b[2..]);
        if (payload == 0xFFFF)
        {
            header = 7;
            if (b.Length < 7) return 0;
            payload = b[4] << 16 | b[5] << 8 | b[6];
        }
        if (payload == 0) return -1;
        int size = header + payload + (b[1] == 0x41 ? 2 : 0), ret = ParseToc(out toc, b[header..Math.Min(b.Length, header + payload)]);
        if (ret < 0) return -1;
        if (b.Length < size) return 0;
        if (ret == 0) return -1; // a complete raw frame always contains a complete table
        // the CRC covers frame_size() and raw_ac4_frame()
        return b[1] == 0x41 && CrcRange(b, pos, pos + 2, size - 2) != 0 ? -1 : size;
    }

    /// <summary>Number of bytes needed before <see cref="CheckFrame"/> can decide.</summary>
    private static int BytesNeeded(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4) return 4;
        int crc = b[1] == 0x41 ? 2 : 0, size = BinaryPrimitives.ReadUInt16BigEndian(b[2..]);
        if (size != 0xFFFF) return 4 + size + crc;
        return b.Length < 7 ? 7 : 7 + (b[4] << 16 | b[5] << 8 | b[6]) + crc;
    }

    private void SetFrameInfo(in Toc toc)
    {
        // ETSI TS 103 190-2 clause 5.11: a nonzero sequence_counter selects the length of frames with a fractional number of samples
        int phase = toc.Sequence != 0 ? toc.Sequence % 5 : _nextPhase, duration = DurationX5[toc.RateIndex];
        IsKey = toc.IFrame;
        Duration = (phase + 1) * duration / 5 - phase * duration / 5;
        _nextPhase = (phase + 1) % 5;
        _par.SampleRate = toc.SampleRate;
        Par = _par;
    }

    /// <summary>
    /// The sync frame at offset <paramref name="off"/> of the current input is the next one that may be returned; the offset is negative for bytes
    /// buffered by earlier calls. Includes ff_fetch_timestamp.
    /// </summary>
    private void SetFrameStart(int off)
    {
        long start = _input.Current + off;
        bool first = _frameOffset == 0 && _nextFrameOffset == 0, found = false;
        foreach (ref readonly var s in _stamps.AsSpan())
        {
            if (start < s.Begin || s.End == 0 || !(_frameOffset < s.Begin || first)) continue;
            found = true;
            if (start < s.End) _packet = s;
        }
        _stamp = (FFConst.NoPts, FFConst.NoPts, -1, 0);
        foreach (ref readonly var s in _stamps.AsSpan())
        {
            if (start < s.Begin || s.End == 0 || !(_frameOffset < s.Begin || first)) continue;
            _stamp = (s.Pts, s.Dts, s.Pos, _nextFrameOffset - s.Begin);
            if (start < s.End) break;
        }
        if (!found && start >= _packet.Begin && start < _packet.End && (_frameOffset < _packet.Begin || first))
            _stamp = (_packet.Pts, _packet.Dts, _packet.Pos, start - _packet.Begin);
    }

    /// <summary>The buffered sync frame candidate changes: its table has to be parsed anew.</summary>
    private void SkipBuffered(int size)
    {
        _pos += size;
        if (_pos == _length) _pos = _length = 0;
        (_versionOffset, _versionDone) = (0, false);
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        // container packets may contain raw frames without a sync header
        Clear();
        (_versionOffset, _versionDone) = (0, false);
        if (ParseToc(out var toc, frame) > 0) SetFrameInfo(toc);
    }

    private void Clear() => (IsKey, PictureType, Duration) = (null, PictureType.None, 0);

    private int Return(in Toc toc, long start, int used)
    {
        SetFrameInfo(toc);
        (FrameStart, FrameStamp) = (start, _stamp);
        (_frameOffset, _nextFrameOffset) = (start, _input.Current + used);
        return used;
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int i = 0, ret, header, payload;
        Toc toc;
        frame = default;
        Clear();
        // drop the frame returned by the previous call, keep the bytes after it
        if (_out != 0)
        {
            SkipBuffered(_out);
            _out = 0;
            if (_length != 0) SetFrameStart(_pos - _length);
        }
        while (true)
        {
            int size = _length - _pos;
            if (_length == 0)
            {
                if (input.IsEmpty)
                {
                    _crcCount = _nextPhase = 0;
                    return 0;
                }
                for (; i < input.Length - 1; i++)
                    if (input[i] == 0xAC && input[i + 1] is 0x40 or 0x41) break;
                if (i == input.Length - 1 && input[i] != 0xAC) i++;
                if (i == input.Length) return i;
                (_versionOffset, _versionDone) = (0, false);
                ret = CheckFrame(input[i..], _input.Current + i, out header, out payload, out toc);
                if (ret >= 0) SetFrameStart(i);
                if (ret > 0)
                {
                    frame = input.Slice(i + header, payload);
                    return Return(toc, _input.Current + i, i + ret);
                }
                if (ret < 0)
                {
                    i++;
                    continue;
                }
            }
            else
            {
                var held = _buf.AsSpan(_pos, size);
                // an incomplete frame at the end of the input is not parsed
                if (input.IsEmpty && BytesNeeded(held) > size) (ret, header, payload, toc) = (-1, 0, 0, default);
                else ret = CheckFrame(held, _input.Current + i - size, out header, out payload, out toc);
                if (ret > 0)
                {
                    frame = held.Slice(header, payload);
                    _out = ret;
                    return Return(toc, _input.Current + i - size, i);
                }
                // at the end of the input, an incomplete frame is treated as invalid so that the frames buffered after it are not lost
                if (ret < 0 || input.IsEmpty)
                {
                    int skip = _pos + 1;
                    while (skip < _length && !(_buf[skip] == 0xAC && (skip == _length - 1 || _buf[skip + 1] is 0x40 or 0x41))) skip++;
                    SkipBuffered(skip - _pos);
                    if (_length != 0) SetFrameStart(i - (_length - _pos));
                    continue;
                }
                if (i == input.Length) return i;
            }

            // the sync frame is incomplete: buffer at most up to its end
            int need = size != 0 ? BytesNeeded(_buf.AsSpan(_pos, size)) : BytesNeeded(input[i..]), count = Math.Min(need - size, input.Length - i);
            if (_pos != 0 && _pos >= size)
            {
                // the total copy stays linear in the input size and the buffer within twice the largest sync frame
                _buf.AsSpan(_pos, size).CopyTo(_buf);
                (_length, _pos) = (size, 0);
            }
            if (_buf.Length < _length + count) Array.Resize(ref _buf, Math.Max(_length + count, _buf.Length * 2));
            input.Slice(i, count).CopyTo(_buf.AsSpan(_length));
            _length += count;
            i += count;
        }
    }
}
