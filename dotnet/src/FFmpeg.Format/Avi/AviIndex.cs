// Port of the index entry helpers of libavformat/seek.c (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Format.Avi;

/// <summary>AVIndexEntry.</summary>
internal struct IndexEntry
{
    public long Pos, Timestamp;
    public int Size;
    public bool Key;
}

/// <summary>A timestamp-sorted index (FFStream.index_entries).</summary>
internal sealed class StreamIndex
{
    private IndexEntry[] _e = [];
    public int Count { get; private set; }
    public ref IndexEntry this[int i] => ref _e.AsSpan(0, Count)[i];

    /// <summary>av_add_index_entry (min_distance is always 0 here).</summary>
    public void Add(long pos, long ts, int size, bool key)
    {
        if (ts == FFConst.NoPts || size is < 0 or > 0x3FFFFFFF) return;
        if (Count == _e.Length) Array.Resize(ref _e, Math.Max(256, Count * 2));
        int index = Search(ts, SeekFlags.Any);
        if (index < 0) index = Count++;
        else if (_e[index].Timestamp != ts)
        {
            if (_e[index].Timestamp <= ts) return;
            Array.Copy(_e, index, _e, index + 1, Count - index);
            Count++;
        }
        _e[index] = new() { Pos = pos, Timestamp = ts, Size = size, Key = key };
    }

    /// <summary>av_index_search_timestamp.</summary>
    public int Search(long ts, SeekFlags flags)
    {
        int a = -1, b = Count;
        if (b > 0 && _e[b - 1].Timestamp < ts) a = b - 1;
        while (b - a > 1)
        {
            int k = (a + b) >> 1;
            long t = _e[k].Timestamp;
            if (t >= ts) b = k;
            if (t <= ts) a = k;
        }
        bool back = (flags & SeekFlags.Backward) != 0;
        int m = back ? a : b;
        if ((flags & SeekFlags.Any) == 0)
            while (m >= 0 && m < Count && !_e[m].Key) m += back ? -1 : 1;
        return m == Count ? -1 : m;
    }
}
