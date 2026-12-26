// Port of libavformat/subtitles.c: FFDemuxSubtitlesQueue (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Subtitles;

/// <summary>One event of a subtitle file. Events may share their data.</summary>
internal sealed class SubtitleEvent(ByteBuilder data)
{
    public readonly ByteBuilder Data = data;
    public long Pts, Duration, Position = -1;
    public int StreamIndex;
    public PacketFlags Flags = PacketFlags.Key;
    public List<SideData>? SideData;
}

/// <summary>All events of a file, read completely by ReadHeader and delivered in order.</summary>
internal sealed class SubtitleQueue
{
    private List<SubtitleEvent> _subs = [];
    private int _current;

    public List<SubtitleEvent> Events => _subs;
    /// <summary>SUB_SORT_POS_TS.</summary>
    public bool SortByPosition;
    public bool KeepDuplicates;

    /// <summary>ff_subtitles_queue_insert.</summary>
    public SubtitleEvent Insert(ReadOnlySpan<byte> data, bool merge = false)
    {
        if (merge && _subs.Count > 0)
        {
            _subs[^1].Data.Append(data);
            return _subs[^1];
        }
        return Insert(new ByteBuilder(data.Length).Append(data));
    }

    /// <summary>Adds an event that uses the given buffer, which must not change afterwards.</summary>
    public SubtitleEvent Insert(ByteBuilder data)
    {
        var e = new SubtitleEvent(data);
        _subs.Add(e);
        return e;
    }

    /// <summary>ff_subtitles_queue_finalize: sorts, completes the durations and drops repeated events.</summary>
    public void Finish()
    {
        _subs = SortByPosition ? [.. _subs.OrderBy(static s => s.Position).ThenBy(static s => s.Pts)] : [.. _subs.OrderBy(static s => s.Pts).ThenBy(static s => s.Position)];
        for (int i = 0; i + 1 < _subs.Count; i++)
        {
            long d = unchecked(_subs[i + 1].Pts - _subs[i].Pts);
            if (_subs[i].Duration < 0 && d >= 0) _subs[i].Duration = d;
        }
        if (KeepDuplicates) return;
        var kept = new List<SubtitleEvent>(_subs.Count);
        foreach (var s in _subs)
            if (kept.Count == 0 || kept[^1] is var l && !(s.Pts == l.Pts && s.Duration == l.Duration && s.StreamIndex == l.StreamIndex && s.Data.Span.CString().SequenceEqual(l.Data.Span.CString()))) kept.Add(s);
        if (kept.Count < _subs.Count) Log.Warn($"Dropping {_subs.Count - kept.Count} duplicated subtitle events");
        _subs = kept;
    }

    /// <summary>The next event without consuming it.</summary>
    public SubtitleEvent? Next => _current < _subs.Count ? _subs[_current] : null;
    public void Advance() => _current++;

    public bool Read(Packet pkt)
    {
        if (Next is not { } s) return false;
        _current++;
        pkt.CopyFrom(s.Data.Span);
        (pkt.Pts, pkt.Dts, pkt.Duration, pkt.Position, pkt.StreamIndex, pkt.Flags) = (s.Pts, s.Pts, s.Duration, s.Position, s.StreamIndex, s.Flags);
        pkt.SideData = s.SideData is null ? null : [.. s.SideData];
        return true;
    }

    private int Search(long ts)
    {
        int a = 0, b = _subs.Count - 1;
        while (true)
        {
            if (a == b) return a;
            if (a == b - 1) return _subs[a].Pts <= _subs[b].Pts ? a : b;
            int mid = (a + b) / 2;
            if (_subs[mid].Pts <= ts) a = mid; else b = mid;
        }
    }

    /// <summary>ff_subtitles_queue_seek.</summary>
    public bool Seek(int stream, long min, long ts, long max, SeekFlags flags)
    {
        if ((flags & SeekFlags.Byte) != 0) return false;
        if ((flags & SeekFlags.Frame) != 0)
        {
            if (ts < 0 || ts >= _subs.Count) return false;
            _current = (int)ts;
            return true;
        }
        if (_subs.Count == 0) return false;
        int idx = Search(ts);
        bool Match(int i) => stream == -1 || _subs[i].StreamIndex == stream;
        for (int i = idx; i < _subs.Count && _subs[i].Pts < min; i++) if (Match(i)) idx = i;
        for (int i = idx; i > 0 && _subs[i].Pts > max; i--) if (Match(i)) idx = i;
        long selected = _subs[idx].Pts;
        if (selected < min || selected > max) return false;
        for (int i = idx - 1; i >= 0; i--)
        {   // look back for overlapping subtitles
            var s = _subs[i];
            if (s.Duration <= 0 || !Match(i)) continue;
            if (s.Pts >= min && s.Pts > selected - s.Duration) idx = i;
            else break;
        }
        if (stream == -1) while (idx > 0 && _subs[idx - 1].Pts == _subs[idx].Pts) idx--;
        _current = idx;
        return true;
    }
}

/// <summary>Base of the text subtitle demuxers with a single stream.</summary>
internal abstract class SubtitleDemuxer : Demuxer
{
    public override ErrorCode SeekError => ErrorCode.OutOfRange;
    protected readonly SubtitleQueue Queue = new();
    protected MediaStream AddSubtitles(CodecId id, long num, long den)
    {
        var st = NewStream();
        (st.Par.CodecType, st.Par.CodecId) = (MediaType.Subtitle, id);
        st.SetTimeBase(num, den);
        return st;
    }

    public override bool ReadPacket(Packet pkt) => Queue.Read(pkt);
    protected override bool HasSeek2 => true;
    protected override bool Seek2(int streamIndex, long min, long ts, long max, SeekFlags flags) => Queue.Seek(streamIndex, min, ts, max, flags);
}
