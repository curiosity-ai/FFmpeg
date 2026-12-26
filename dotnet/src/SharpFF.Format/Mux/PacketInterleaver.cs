// Port of ff_interleave_add_packet of libavformat/mux.c (LGPL-2.1-or-later).
using SharpFF.Codec;

namespace SharpFF.Format.Mux;

/// <summary>FFOutputFormat.interleave_packet: the packet queue of a muxer that does not simply want the lowest decoding time first.</summary>
public abstract class PacketInterleaver
{
    /// <summary>Takes the content of the packet.</summary>
    public abstract void Add(Packet pkt);
    /// <summary>The next packet to write; false when more input is needed or, with <paramref name="flush"/>, at the end.</summary>
    public abstract bool TryGet(Packet pkt, bool flush);
}

/// <summary>The ordered packet buffer that the interleavers share.</summary>
internal sealed class PacketBuffer(int streams, Func<Packet, Packet, bool> goesBefore)
{
    /// <summary>In writing order. Packets taken from the front return to a pool.</summary>
    public readonly LinkedList<Packet> List = new();
    /// <summary>last_in_packet_buffer.</summary>
    public readonly LinkedListNode<Packet>?[] Last = new LinkedListNode<Packet>?[streams];
    private readonly Stack<LinkedListNode<Packet>> _free = new();

    /// <summary>Inserts behind the last packet of the same stream, before the first one for which goesBefore(it, pkt) is true.</summary>
    public void Add(Packet pkt)
    {
        var node = _free.TryPop(out var f) ? f : new LinkedListNode<Packet>(new());
        node.Value.MoveFrom(pkt);
        int s = node.Value.StreamIndex;
        var next = Last[s] is { List: not null } last ? last.Next : List.First;
        if (next is not null && goesBefore(List.Last!.Value, node.Value))
        {
            while (next is not null && !goesBefore(next.Value, node.Value)) next = next.Next;
            if (next is not null) List.AddBefore(next, node);
            else List.AddLast(node);
        }
        else List.AddLast(node);
        Last[s] = node;
    }

    public void TakeFirst(Packet pkt)
    {
        var node = List.First!;
        pkt.MoveFrom(node.Value);
        Remove(node);
    }

    public void Remove(LinkedListNode<Packet> node)
    {
        node.Value.Unref();
        List.Remove(node);
        _free.Push(node);
    }

    public int StreamsWithPackets
    {
        get
        {
            int n = 0;
            foreach (var l in Last) if (l is not null) n++;
            return n;
        }
    }
}
