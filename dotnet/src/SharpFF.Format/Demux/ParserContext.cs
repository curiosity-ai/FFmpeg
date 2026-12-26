// Port of the timestamp bookkeeping of libavcodec/parser.c (av_parser_parse2, ff_fetch_timestamp) and of the per packet
// flags in libavformat/demux.c (parse_packet_flags, parse_packet_data) (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>AVCodecParserContext: pairs a <see cref="Parser"/> with the byte offset to timestamp mapping.</summary>
internal sealed class ParserContext(Parser parser)
{
    private const int N = 4; // AV_PARSER_PTS_NB

    [InlineArray(N)]
    private struct Slots { private Slot _0; }

    private struct Slot { public long Offset, End, Pts, Dts, Pos; public PacketFlags Flags; }

    public readonly Parser Parser = parser;
    public bool CompleteFrames;
    /// <summary>PARSER_FLAG_USE_CODEC_TS.</summary>
    public bool UseCodecTimestamps;
    private Slots _slots;
    private int _start;
    private bool _fetchedOffset, _fetch = true;
    private long _curOffset, _flagsStart;
    private PacketFlags _lastFlags;
    public long FrameOffset, NextFrameOffset;
    public long Pts, Dts, Pos = -1, Offset;

    /// <summary>cur_frame_offset[cur_frame_start_index].</summary>
    public long PacketOffset => _slots[_start].Offset;
    public int RepeatPict => Parser.RepeatPict;

    private void FetchTimestamp(int off, bool remove, bool fuzzy)
    {
        if (!fuzzy) (Dts, Pts, Pos, Offset) = (FFConst.NoPts, FFConst.NoPts, -1, 0);
        for (int i = 0; i < N; i++)
        {
            ref var s = ref _slots[i];
            if (_curOffset + off < s.Offset || !(FrameOffset < s.Offset || FrameOffset == 0 && NextFrameOffset == 0) || s.End == 0) continue;
            if (!fuzzy || s.Dts != FFConst.NoPts) (Dts, Pts, Pos, Offset) = (s.Dts, s.Pts, s.Pos, NextFrameOffset - s.Offset);
            if (remove) s.Offset = long.MaxValue;
            if (_curOffset + off < s.End) break;
        }
    }

    private PacketFlags FrameFlags(PacketFlags flags)
    {
        if (CompleteFrames) return flags;
        if (!_fetch) return _lastFlags;
        long offset = NextFrameOffset;
        if (_fetchedOffset && offset >= _flagsStart && offset < _curOffset)
            for (int i = 1; i <= N; i++)
            {
                ref var s = ref _slots[(_start + i) & (N - 1)];
                if (s.Offset != s.End && offset < s.End) { flags = s.Flags; break; }
            }
        return _lastFlags = flags;
    }

    /// <summary>av_parser_parse2; returns the number of bytes consumed.</summary>
    public int Parse(ReadOnlySpan<byte> data, long pts, long dts, long pos, PacketFlags flags, out PacketFlags frameFlags, out ReadOnlySpan<byte> frame)
    {
        int prev = _start, next = (prev + 1) & (N - 1);
        long end = _slots[next].End;
        bool replace = _slots[next].Offset != end, first = !_fetchedOffset;
        frameFlags = FrameFlags(flags);
        if (!_fetchedOffset)
        {
            NextFrameOffset = _curOffset = pos;
            _fetchedOffset = true;
        }
        if (!data.IsEmpty && _curOffset + data.Length != _slots[_start].End)
        {
            _start = next;
            ref var s = ref _slots[next];
            (s.Offset, s.End, s.Pts, s.Dts, s.Pos) = (_curOffset, _curOffset + data.Length, pts, dts, pos);
        }
        if (_fetch)
        {
            _fetch = false;
            (Parser.LastPts, Parser.LastDts) = (Pts, Dts);
            FetchTimestamp(0, false, false);
            (Parser.Pts, Parser.Dts) = (Pts, Dts);
        }
        int used;
        long index;
        if (CompleteFrames && !Parser.IgnoresCompleteFrames)
        {
            frame = data;
            if (!data.IsEmpty) Parser.ParseComplete(data);
            index = used = data.Length;
        }
        else
        {
            Parser.FetchTimestamp ??= FetchTimestamp;
            if (Parser.OwnsTimestamps) Parser.BeginInput(new(_slots[_start].Offset, _slots[_start].End, _slots[_start].Pts, _slots[_start].Dts, _slots[_start].Pos, _curOffset));
            index = used = Parser.Parse(data, out frame);
            // C reports a negative index when the frame ended inside data buffered earlier; frames are contiguous, so derive it from the size.
            if (used == 0 && !frame.IsEmpty && !Parser.OwnsTimestamps) index = Math.Min(0, NextFrameOffset + frame.Length - _curOffset);
        }
        if (Parser.OwnsTimestamps && !CompleteFrames && !frame.IsEmpty) (NextFrameOffset, (Pts, Dts, Pos, Offset)) = (Parser.FrameStart, Parser.FrameStamp);
        if (UseCodecTimestamps && Parser.CodecPts != FFConst.NoPts) Pts = Parser.CodecPts;
        if (Parser.UsesTimestamps) (Pts, _fetch) = (Parser.Pts, true);
        if (Parser.OverridePts != FFConst.NoPts) (Pts, Parser.OverridePts) = (Parser.OverridePts, FFConst.NoPts);
        if (Parser.OverrideDts != FFConst.NoPts) (Dts, Parser.OverrideDts) = (Parser.OverrideDts, FFConst.NoPts);
        if (!frame.IsEmpty)
        {
            FrameOffset = NextFrameOffset;
            NextFrameOffset = _curOffset + index;
            _fetch = true;
        }
        _curOffset += used;
        if (!CompleteFrames && prev != _start)
        {
            if (first) _flagsStart = pos;
            else if (replace) _flagsStart = end;
            _slots[next].Flags = flags;
        }
        return used;
    }
}
