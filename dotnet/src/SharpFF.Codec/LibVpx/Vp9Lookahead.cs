// Port of libvpx vp9/encoder/vp9_lookahead.{c,h} (BSD-3-Clause; Copyright (c) 2011 The WebM project authors).
using SharpFF.Util;

namespace SharpFF.Codec.LibVpx;

/// <summary>struct lookahead_entry: a source picture; its times are in units of 1/10000000 s.</summary>
internal sealed class LookaheadEntry
{
    public readonly VpxFrame Image = new();
    public long Start, End;
    public int ShowIndex, Flags;
}

/// <summary>struct lookahead_ctx: a queue of source pictures. The one before the next stays valid, for comparisons.</summary>
internal sealed class Vp9Lookahead
{
    public const int MaxLagBuffers = 25, MaxPreFrames = 1;
    private readonly LookaheadEntry[] _entries;
    private int _read, _write, _nextShow;

    public Vp9Lookahead(int width, int height, int subX, int subY, bool high, int bitDepth, int depth)
    {
        _entries = new LookaheadEntry[Math.Clamp(depth, 1, MaxLagBuffers) + MaxPreFrames];
        for (int i = 0; i < _entries.Length; i++)
        {
            _entries[i] = new LookaheadEntry();
            _entries[i].Image.Allocate(width, height, subX, subY, high, Vp9Const.Border);
            _entries[i].Image.BitDepth = bitDepth;
        }
    }

    public int Depth { get; private set; }
    public bool IsFull => Depth + 1 + MaxPreFrames > _entries.Length;
    public int NextShowIndex => _nextShow;

    private LookaheadEntry Advance(ref int index)
    {
        var e = _entries[index];
        if (++index >= _entries.Length) index = 0;
        return e;
    }

    public bool Push(Frame source, int firstPlane, long start, long end, int flags)
    {
        if (IsFull) return false;
        Depth++;
        var e = Advance(ref _write);
        e.Image.Import(source, firstPlane);
        (e.Start, e.End, e.Flags, e.ShowIndex) = (start, end, flags, _nextShow++);
        return true;
    }

    public LookaheadEntry? Pop(bool drain)
    {
        if (Depth == 0 || (!drain && Depth != _entries.Length - MaxPreFrames)) return null;
        Depth--;
        return Advance(ref _read);
    }

    public LookaheadEntry? Peek(int index)
    {
        if (index >= Depth || index < -MaxPreFrames) return null;
        return _entries[(index + _read + _entries.Length) % _entries.Length];
    }
}
