// Port of ff_interleave_packet_per_dts and interleave_compare_dts of libavformat/mux.c (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>av_interleaved_write_frame: sorts the packets of all streams by dts (stream index breaks ties) before writing them.</summary>
internal sealed class Interleaver(Muxer mux) : IDisposable
{
    private const long MaxDelta = 10_000_000; // max_interleave_delta, AV_TIME_BASE units
    private readonly LinkedList<Packet> _queue = new();
    private readonly Stack<LinkedListNode<Packet>> _free = new();
    private readonly int[] _count = new int[mux.Streams.Count];
    private readonly LinkedListNode<Packet>?[] _last = new LinkedListNode<Packet>?[mux.Streams.Count];
    private int _present;

    /// <summary>Takes over the packet content; its timestamps must be in the stream time base.</summary>
    public void Write(Packet p)
    {
        if (_count.Length == 1)
        {
            mux.WritePacket(p);
            return;
        }
        var n = _free.TryPop(out var f) ? f : new LinkedListNode<Packet>(new Packet());
        n.Value.MoveFrom(p);
        var at = _queue.Last;
        while (at is not null && at.Value.StreamIndex != n.Value.StreamIndex && After(at.Value, n.Value)) at = at.Previous;
        if (at is null) _queue.AddFirst(n); else _queue.AddAfter(at, n);
        int s = n.Value.StreamIndex;
        if (_count[s]++ == 0) _present++;
        _last[s] = n;

        while (_queue.First is { } head && (_present == _count.Length || TooFar(head.Value))) Pop(head);
    }

    private static bool After(Packet next, Packet pkt)
    {
        int c = MathUtil.CompareTs(next.Dts, next.TimeBase, pkt.Dts, pkt.TimeBase);
        return c == 0 ? pkt.StreamIndex < next.StreamIndex : c > 0;
    }

    private bool TooFar(Packet head)
    {
        if (head.Dts == FFConst.NoPts) return false;
        long top = MathUtil.RescaleQ(head.Dts, head.TimeBase, Rational.TimeBaseQ), delta = long.MinValue;
        for (int i = 0; i < _last.Length; i++)
            if (_count[i] > 0 && _last[i]!.Value is { } l && l.Dts != FFConst.NoPts) delta = Math.Max(delta, MathUtil.RescaleQ(l.Dts, l.TimeBase, Rational.TimeBaseQ) - top);
        return delta > MaxDelta;
    }

    private void Pop(LinkedListNode<Packet> n)
    {
        _queue.Remove(n);
        if (--_count[n.Value.StreamIndex] == 0) _present--;
        mux.WritePacket(n.Value);
        n.Value.Unref();
        _free.Push(n);
    }

    public void Flush()
    {
        while (_queue.First is { } head) Pop(head);
    }

    public void Dispose()
    {
        foreach (var p in _queue) p.Dispose();
        _queue.Clear();
    }
}
