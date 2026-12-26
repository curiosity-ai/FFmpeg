// Replacement for libavcodec/packet.c packet lists (LGPL-2.1-or-later).
using SharpFF.Codec;

namespace SharpFF.Format;

/// <summary>FIFO of packets with indexed access; Packet objects are recycled through a free list shared by the queues of a demuxer.</summary>
internal sealed class PacketQueue(Stack<Packet> free)
{
    private Packet[] _q = new Packet[16];
    private int _head;
    public int Count { get; private set; }

    public Packet this[int i] => _q[(_head + i) & (_q.Length - 1)];
    public Packet Tail => this[Count - 1];

    /// <summary>Moves the packet's contents to the end of the queue.</summary>
    public Packet Put(Packet src)
    {
        var p = free.TryPop(out var f) ? f : new Packet();
        p.MoveFrom(src);
        if (Count == _q.Length)
        {
            var n = new Packet[_q.Length * 2];
            for (int i = 0; i < Count; i++) n[i] = this[i];
            (_q, _head) = (n, 0);
        }
        _q[(_head + Count++) & (_q.Length - 1)] = p;
        return p;
    }

    public bool TryGet(Packet dst)
    {
        if (Count == 0) return false;
        var p = _q[_head];
        _q[_head] = null!;
        _head = (_head + 1) & (_q.Length - 1);
        Count--;
        dst.MoveFrom(p);
        if (free.Count < 64) free.Push(p);
        return true;
    }

    public void Clear()
    {
        while (Count > 0)
        {
            var p = this[Count - 1];
            Count--;
            p.Unref();
            if (free.Count < 64) free.Push(p);
        }
        Array.Clear(_q);
        _head = 0;
    }
}
