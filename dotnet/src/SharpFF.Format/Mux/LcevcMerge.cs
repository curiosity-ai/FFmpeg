// Port of libavcodec/bsf/lcevc_merge.c and of the parts of bsf/packetsync.c that it uses (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>
/// The graph source, source, lcevc_merge, sink: attaches the packets of an LCEVC stream as side data to the packets of the base
/// stream with the same timestamps.
/// </summary>
public sealed class LcevcMerge : IDisposable
{
    private sealed class Input
    {
        public readonly Queue<Packet> Waiting = new();
        public Packet? Current, Next;
        public long Pts = FFConst.NoPts, NextPts = FFConst.NoPts;
        public bool HaveNext, Eof, Ended, Running;
        public Rational TimeBase;
    }

    private readonly Input _base = new(), _enhancement = new();
    private readonly Queue<Packet> _output = new();
    private readonly Stack<Packet> _free = new();
    private readonly int _lengthSize;
    private bool _done;

    public LcevcMerge(MediaStream stream, MediaStream enhancement)
    {
        (_base.TimeBase, _enhancement.TimeBase) = (stream.TimeBase, enhancement.TimeBase);
        if (enhancement.Par.ExtraData is { Length: > 4 } e && e[0] != 0) _lengthSize = (e[4] >> 6) + 1;
    }

    /// <summary>Takes a reference to the packet; null is the end of that stream. False: the end was given before.</summary>
    public bool Add(Packet? p, bool enhancement)
    {
        var i = enhancement ? _enhancement : _base;
        if (p is null || p.Size == 0 && p.SideData is not { Count: > 0 }) i.Ended = true;
        else if (i.Ended || _done) return false;
        else
        {
            var c = _free.TryPop(out var f) ? f : new();
            c.Ref(p);
            i.Waiting.Enqueue(c);
        }
        Run();
        return true;
    }

    /// <summary>The next packet of the base stream, in its time base.</summary>
    public bool TryGet(Packet p)
    {
        if (!_output.TryDequeue(out var o)) return false;
        p.Unref();
        p.Ref(o);
        Release(ref o);
        return true;
    }

    private void Release(ref Packet? p)
    {
        if (p is null) return;
        p.Unref();
        _free.Push(p);
        p = null;
    }

    private bool Consume(Input i)
    {
        if (i.HaveNext || i.Eof) return true;
        if (i.Waiting.TryDequeue(out var p))
        {
            p.Pts = MathUtil.RescaleQRnd(p.Pts, i.TimeBase, _base.TimeBase, Rounding.NearInf | Rounding.PassMinMax);
            (i.Next, i.NextPts, i.HaveNext) = (p, p.Pts, true);
        }
        else if (i.Ended)
        {
            if (i == _base) _done = true; // the only stream that others synchronize with
            (i.Next, i.NextPts, i.HaveNext) = (null, i.Running ? i.Pts + 1 : long.MaxValue, true);
        }
        else return false;
        return true;
    }

    private bool Advance(Input i, long pts)
    {
        if (i.NextPts != pts) return false;
        Release(ref i.Current);
        (i.Current, i.Pts, i.Next, i.NextPts, i.HaveNext) = (i.Next, i.NextPts, null, FFConst.NoPts, false);
        i.Running = i.Current is not null;
        i.Eof = !i.Running;
        return i.Running;
    }

    private void Run()
    {
        while (!_done)
        {
            bool ready = Consume(_base) & Consume(_enhancement);
            if (_done || !ready) return;
            long pts = Math.Min(_base.HaveNext ? _base.NextPts : long.MaxValue, _enhancement.HaveNext ? _enhancement.NextPts : long.MaxValue);
            if (pts == long.MaxValue) { _done = true; return; }
            bool output = Advance(_base, pts);
            Advance(_enhancement, pts);
            if (!output) continue;
            var p = _base.Current!;
            _base.Current = null;
            p.Pts = pts;
            if (_enhancement.Current is { } e) Merge(p, e.Data);
            _output.Enqueue(p);
        }
    }

    private int UnitSize(ReadOnlySpan<byte> d)
    {
        if (d.Length <= _lengthSize) return -1;
        int size = 0;
        for (int i = 0; i < _lengthSize; i++) size = size << 8 | d[i];
        return size > 0 && size <= d.Length - _lengthSize ? size : -1;
    }

    private void Merge(Packet p, ReadOnlySpan<byte> d)
    {
        if (_lengthSize == 0 || d.Length <= _lengthSize)
        {
            p.SetSideData(PacketSideDataType.Lcevc, d.ToArray());
            return;
        }
        int total = 0;
        for (var r = d; r.Length > 0;)
        {
            int n = UnitSize(r);
            if (n < 0) return;
            total += n + 4;
            r = r[(_lengthSize + n)..];
        }
        var o = new byte[total];
        for (var w = o.AsSpan(); d.Length > 0;)
        {
            int n = UnitSize(d);
            BinaryPrimitives.WriteInt32BigEndian(w, 1); // start code
            d.Slice(_lengthSize, n).CopyTo(w[4..]);
            w = w[(n + 4)..];
            d = d[(_lengthSize + n)..];
        }
        p.SetSideData(PacketSideDataType.Lcevc, o);
    }

    public void Dispose()
    {
        foreach (var i in (ReadOnlySpan<Input>)[_base, _enhancement])
        {
            i.Current?.Dispose();
            i.Next?.Dispose();
            foreach (var p in i.Waiting) p.Dispose();
        }
        foreach (var p in _output) p.Dispose();
        foreach (var p in _free) p.Dispose();
    }
}
