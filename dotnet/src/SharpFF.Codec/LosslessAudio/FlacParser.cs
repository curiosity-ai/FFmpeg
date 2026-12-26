// Port of libavcodec/flac_parser.c (LGPL-2.1-or-later).
// The C ring buffer is a linear buffer here; its capacity is still tracked because one error check depends on it.
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

public sealed class FlacParser : Parser
{
    private const int MaxSequentialHeaders = 4, MinHeaders = 10, AvgFrameSize = 8192;
    private const int BaseScore = 10, ChangedPenalty = 7, CrcFailPenalty = 50, NotPenalizedYet = 100000, NotScoredYet = -100000;
    private const int MaxHeaderSize = 16;
    private static ReadOnlySpan<byte> ZeroPad => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    [InlineArray(MaxSequentialHeaders)]
    private struct Penalties { private int _0; }

    private sealed class Header
    {
        public int Offset, MaxScore;
        public Penalties LinkPenalty;
        public FlacFrameInfo Info;
        public Header? Next, Prev, BestChild;
    }

    private Header? _headers, _best;
    private readonly Stack<Header> _free = new();
    private int _found, _buffered;
    private bool _bestValid, _endPadded, _lastValid;
    private FlacFrameInfo _last;
    private readonly CodecParameters _par = new();

    // fifo: valid data is _buf[_start.._end]; _capacity is the size the C ring buffer would have
    private byte[] _buf = new byte[(MinHeaders + 3) * AvgFrameSize + 256];
    private int _start, _end, _capacity = (MinHeaders + 3) * AvgFrameSize;
    private bool _fixedBlockStream; // STREAMINFO declares min == max block size

    public FlacParser() => Par = _par;

    private int FifoSize => _end - _start;

    /// <summary>Bytes from a fifo offset on; at least MaxHeaderSize+1 readable bytes follow any valid offset.</summary>
    private ReadOnlySpan<byte> At(int offset) => _buf.AsSpan(_start + offset);

    private void FifoWrite(ReadOnlySpan<byte> src)
    {
        if (_capacity - FifoSize < src.Length) _capacity += Math.Max(FifoSize, src.Length);
        if (_buf.Length - _end < src.Length + 64)
        {
            int size = FifoSize;
            byte[] nb = size + src.Length + 64 > _buf.Length / 2 ? new byte[Math.Max(_buf.Length * 2, (size + src.Length) * 2 + 64)] : _buf;
            _buf.AsSpan(_start, size).CopyTo(nb);
            (_buf, _start, _end) = (nb, 0, size);
        }
        src.CopyTo(_buf.AsSpan(_end));
        _end += src.Length;
    }

    /// <summary>Tells the sync search about the container's STREAMINFO (flac_blocking_strategy_matches).</summary>
    public override void Configure(CodecParameters par)
    {
        (_par.ChannelLayout, _par.SampleRate) = (par.ChannelLayout, par.SampleRate);
        _fixedBlockStream = false;
        var si = Flac.FindStreamInfo(par.ExtraData);
        if (si.IsEmpty) return;
        int min = si[0] << 8 | si[1], max = si[2] << 8 | si[3];
        _fixedBlockStream = min != 0 && min == max;
    }

    private static bool HeaderIsValid(ReadOnlySpan<byte> buf, out FlacFrameInfo fi)
    {
        if (Flac.DecodeFrameHeader(buf, out fi, out int n) is not null || n >= buf.Length) return false;
        int b = buf[n], type = b >> 1 & 0x3F;
        return (b & 0x80) == 0 && type is 0 or 1 or >= 8 and <= 12 or >= 32;
    }

    private Header NewHeader()
    {
        var h = _free.TryPop(out var f) ? f : new Header();
        h.Offset = h.MaxScore = 0;
        h.Next = h.Prev = h.BestChild = null;
        ((Span<int>)h.LinkPenalty).Fill(NotPenalizedYet);
        return h;
    }

    private void Free(Header h)
    {
        h.Next = h.Prev = h.BestChild = null;
        if (_free.Count < 64) _free.Push(h);
        _buffered--;
    }

    /// <summary>find_new_headers: returns the number of headers in the list.</summary>
    private int FindNewHeaders(int searchStart)
    {
        _found = 0;
        int searchEnd = FifoSize - (MaxHeaderSize - 1); // exclusive: a header needs 16 bytes
        Header? tail = _headers;
        int count = 0;
        if (tail is not null)
        {
            count = 1;
            while (tail.Next is { } n) { tail = n; count++; }
        }
        int pos = searchStart;
        while (pos < searchEnd)
        {
            int hit = _buf.AsSpan(_start + pos, searchEnd - pos).IndexOf((byte)0xFF);
            if (hit < 0) break;
            pos += hit;
            if ((At(pos)[1] & 0xFE) == 0xF8 && HeaderIsValid(At(pos), out var fi) && !(_fixedBlockStream && fi.IsVarSize))
            {
                var h = NewHeader();
                (h.Info, h.Offset, h.Prev) = (fi, pos, tail);
                if (tail is null) _headers = h; else tail.Next = h;
                tail = h;
                _found++;
                count++;
            }
            pos++;
        }
        return count;
    }

    private static int InfoMismatch(in FlacFrameInfo a, in FlacFrameInfo b)
    {
        int d = 0;
        if (a.SampleRate != b.SampleRate) d += ChangedPenalty;
        if (a.Bps != b.Bps) d += ChangedPenalty;
        if (a.IsVarSize != b.IsVarSize) d += BaseScore;
        if (a.Channels != b.Channels) d += ChangedPenalty;
        return d;
    }

    private int HeaderMismatch(Header header, Header child)
    {
        ref FlacFrameInfo hi = ref header.Info, ci = ref child.Info;
        int deduction = InfoMismatch(hi, ci);
        bool expected = false, checkCrc;
        if (ci.FrameOrSampleNum - hi.FrameOrSampleNum != hi.BlockSize && ci.FrameOrSampleNum != hi.FrameOrSampleNum + 1)
        {
            // frames in the middle are probably valid and this one follows them
            long frameNum = hi.FrameOrSampleNum, sampleNum = frameNum;
            for (var c = header; c != child; c = c.Next!)
                foreach (int pen in c.LinkPenalty)
                    if (pen < CrcFailPenalty)
                    {
                        frameNum++;
                        sampleNum += c.Info.BlockSize;
                        break;
                    }
            if (frameNum == ci.FrameOrSampleNum || sampleNum == ci.FrameOrSampleNum) expected = deduction == 0;
            deduction += ChangedPenalty;
        }

        if (_last.IsVarSize == hi.IsVarSize && _last.FrameOrSampleNum + (_last.IsVarSize ? _last.BlockSize : 1) == hi.FrameOrSampleNum) checkCrc = false;
        else checkCrc = deduction == 0 && !expected;

        if (checkCrc || deduction != 0 && !expected)
        {
            uint crc = 1;
            bool inverted = false;
            int i = 0;
            for (var c = header.Next; i < MaxSequentialHeaders && c != child; i++) c = c!.Next;
            if (header.LinkPenalty[i] < CrcFailPenalty || header.LinkPenalty[i] == NotPenalizedYet)
            {
                Header start = header, end = child;
                if (i > 0 && header.LinkPenalty[i - 1] >= CrcFailPenalty)
                {
                    while (start.Next != child) start = start.Next!;
                    inverted = true;
                }
                else if (i > 0 && header.Next!.LinkPenalty[i - 1] >= CrcFailPenalty)
                {
                    end = header.Next;
                    inverted = true;
                }
                crc = Crc.Crc16Ansi.Update(0, At(start.Offset)[..(end.Offset - start.Offset)]);
            }
            if ((crc == 0) == inverted) deduction += CrcFailPenalty;
        }
        return deduction;
    }

    private int Score(Header h)
    {
        if (h.MaxScore != NotScoredYet) return h.MaxScore;
        int baseScore = BaseScore;
        if (_lastValid) baseScore -= InfoMismatch(_last, h.Info);
        h.MaxScore = baseScore;
        var child = h.Next;
        for (int dist = 0; dist < MaxSequentialHeaders && child is not null; dist++)
        {
            if (h.LinkPenalty[dist] == NotPenalizedYet) h.LinkPenalty[dist] = HeaderMismatch(h, child);
            int cs = Score(child) - h.LinkPenalty[dist];
            if (BaseScore + cs > h.MaxScore)
            {
                h.BestChild = child;
                h.MaxScore = baseScore + cs;
            }
            child = child.Next;
        }
        return h.MaxScore;
    }

    private void ScoreSequences()
    {
        Header? last = null;
        int best = NotScoredYet;
        for (var c = _headers; c is not null; c = c.Next)
        {
            c.MaxScore = NotScoredYet;
            last = c;
        }
        for (var c = last; c is not null; c = c.Prev)
            if (Score(c) >= best)
            {
                _best = c;
                best = c.MaxScore;
            }
    }

    /// <summary>
    /// End of the returned frame relative to the start of the input of that Parse call; negative when more had been read before
    /// (the index flac_parse returns).
    /// </summary>
    public int FrameEnd { get; private set; }

    private ReadOnlySpan<byte> GetBestHeader()
    {
        var h = _best!;
        int size = (h.BestChild?.Offset ?? FifoSize) - h.Offset;
        Flac.SetChannelLayout(_par, h.Info.Channels);
        _par.SampleRate = h.Info.SampleRate;
        Duration = h.Info.BlockSize;
        IsKey = true;
        if (h.Info.IsVarSize) CodecPts = h.Info.FrameOrSampleNum;
        else if (h.BestChild is not null) CodecPts = h.Info.FrameOrSampleNum * h.Info.BlockSize;
        _bestValid = false;
        _lastValid = true;
        _last = h.Info;
        FrameEnd = h.BestChild is { } child ? child.Offset - FifoSize : 0;
        return At(h.Offset)[..size];
    }

    public override int Parse(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> frame)
    {
        int readStart = 0, readEnd = 0;
        CodecPts = FFConst.NoPts;
        if (_bestValid && _buffered >= MinHeaders) { frame = GetBestHeader(); return 0; }

        // remove the frame returned by the last call
        if (_best is { BestChild: { } bestChild })
        {
            for (var c = _headers!; c != bestChild;) { var t = c.Next!; Free(c); c = t; }
            _start += bestChild.Offset;
            for (var c = bestChild.Next; c is not null; c = c.Next) c.Offset -= bestChild.Offset;
            bestChild.Offset = 0;
            bestChild.Prev = null;
            _headers = bestChild;
            if (_buffered >= MinHeaders)
            {
                _best = bestChild;
                frame = GetBestHeader();
                return 0;
            }
            _best = null;
        }
        else if (_best is { } b)
        {
            // no end frame; probably end of file
            for (var c = _headers!; c != b;) { var t = c.Next!; Free(c); c = t; }
            _headers = b.Next;
            if (_headers is not null) _headers.Prev = null;
            _best = null;
            Free(b);
            if (_endPadded)
            {
                // anything still queued is a false sync inside the final frame that was just returned
                for (var c = _headers; c is not null;) { var t = c.Next; Free(c); c = t; }
                _headers = null;
                _start = _end;
            }
        }

        bool eof = input.IsEmpty;
        while (!eof && readEnd < input.Length && _buffered < MinHeaders || eof && !_endPadded)
        {
            if (eof) _endPadded = true;
            else readEnd += Math.Min(input.Length - readEnd, (MinHeaders - _buffered + 1) * AvgFrameSize);

            // less than one valid header for 20 average frames: this is not a flac file
            if (_capacity == FifoSize && FifoSize / AvgFrameSize > _buffered * 20) goto none;

            int written = eof ? MaxHeaderSize : readEnd - readStart;
            if (eof) FifoWrite(ZeroPad);
            else FifoWrite(input[readStart..readEnd]);

            _buffered = FindNewHeaders(Math.Max(0, FifoSize - (written + MaxHeaderSize - 1)));
            if (!_endPadded && _buffered < MinHeaders)
            {
                if (readEnd >= input.Length) goto none;
                readStart = readEnd;
                continue;
            }
            if (_endPadded || _found > 0) ScoreSequences();
            if (_endPadded) _end -= MaxHeaderSize;
        }

        for (var c = _headers; c is not null; c = c.Next)
            if (_best is null || c.MaxScore > _best.MaxScore) _best = c;
        // only accept a bad header if there is no other option to continue
        if (_best is { MaxScore: <= 0 } && (eof || readEnd != 0 || _buffered < MinHeaders)) _best = null;

        if (_best is not null)
        {
            _bestValid = true;
            if (_best.Offset > 0)
            {
                // junk before the first good header
                Duration = 0;
                IsKey = true;
                frame = At(0)[.._best.Offset];
                FrameEnd = eof ? _best.Offset - FifoSize : readEnd;
                return readEnd;
            }
            if (eof) { frame = GetBestHeader(); return 0; }
        }
    none:
        frame = default;
        return readEnd;
    }

    public override void ParseComplete(ReadOnlySpan<byte> frame)
    {
        IsKey = true;
        Span<byte> tmp = stackalloc byte[MaxHeaderSize + 1];
        frame[..Math.Min(frame.Length, tmp.Length)].CopyTo(tmp);
        CodecPts = FFConst.NoPts;
        if (!HeaderIsValid(tmp, out var fi)) return;
        Duration = fi.BlockSize;
        CodecPts = fi.IsVarSize ? fi.FrameOrSampleNum : fi.FrameOrSampleNum * fi.BlockSize;
        if (_par.SampleRate == 0) _par.SampleRate = fi.SampleRate;
    }

    public override void Reset()
    {
        for (var c = _headers; c is not null;) { var t = c.Next; Free(c); c = t; }
        _headers = _best = null;
        _found = _buffered = _start = _end = 0;
        _bestValid = _endPadded = _lastValid = false;
        _last = default;
    }
}
