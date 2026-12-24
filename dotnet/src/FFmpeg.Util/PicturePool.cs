// Port of the video part of FramePool, libavcodec/get_buffer.c (LGPL-2.1-or-later).
namespace FFmpeg.Util;

/// <summary>
/// The picture buffers of one decoder: zero when new, with their old content when recycled, last in first out, one stack per plane. So
/// damaged pictures never show uninitialized memory or pictures of another decoder. Pictures may be released on any thread, also after
/// the pool has been disposed; their buffers are left to the GC then, like the buffers of an earlier picture size unless it is small.
/// </summary>
public sealed class PicturePool : IDisposable
{
    /// <summary>The free buffers for one format and size.</summary>
    private sealed class Slot
    {
        public (PixelFormat Format, int Width, int Height, int Edge) Key;
        public int Generation, Before = -1;
        /// <summary>Free buffers with the content to show again, and buffers from before the size changed: they count as new and are cleared.</summary>
        public readonly Stack<byte[]>[] Free = [new(), new(), new(), new()], Old = [new(), new(), new(), new()];
        public void Drop() { foreach (var s in Free) s.Clear(); foreach (var s in Old) s.Clear(); }
        public void Retire(int generation)
        {
            (Before, Generation) = (Generation, generation);
            for (int i = 0; i < Free.Length; i++) while (Free[i].TryPop(out var a)) Old[i].Push(a);
        }
    }

    /// <summary>Codecs of tiled pictures change between a few small sizes for every picture: their buffers are kept.</summary>
    private const int Kept = 16, SmallPicture = 1 << 18;

    private readonly Lock _lock = new();
    /// <summary>The first slot is the current one, the others follow by the time of their last use.</summary>
    private readonly Slot?[] _slots = new Slot?[Kept];
    private int _generation;
    private bool _disposed;

    /// <summary>update_frame_pool: a different format or size drops all buffers, except those of small pictures.</summary>
    internal void Configure(PixelFormat format, int width, int height, int edge)
    {
        lock (_lock)
        {
            var key = (format, width, height, edge);
            if (_slots[0] is { } now)
            {
                if (now.Key == key) return;
                if ((long)now.Key.Width * now.Key.Height > SmallPicture) (_slots[0], now.Generation) = (null, -1);
            }
            int i = 0;
            while (i < Kept - 1 && _slots[i] is { } s && s.Key != key) i++;
            var slot = _slots[i] ??= new Slot { Generation = -1 };
            if (slot.Key != key || slot.Generation < 0) { slot.Drop(); (slot.Key, slot.Generation, slot.Before) = (key, _generation++, -1); }
            else slot.Retire(_generation++);
            for (; i > 0; i--) _slots[i] = _slots[i - 1];
            _slots[0] = slot;
        }
    }

    internal RefBuffer Rent(int plane, int length)
    {
        byte[]? a;
        int generation;
        lock (_lock)
        {
            var s = _slots[0]!;
            generation = s.Generation;
            if (!s.Free[plane].TryPop(out a) && s.Old[plane].TryPop(out a)) a.AsSpan().Clear();
        }
        return RefBuffer.FromPool(a ?? new byte[length], this, plane, generation);
    }

    internal void Return(byte[] array, int plane, int generation)
    {
        lock (_lock)
        {
            if (_disposed) return;
            foreach (var s in _slots)
            {
                if (s is null) continue;
                if (s.Generation == generation) { s.Free[plane].Push(array); return; }
                if (s.Before == generation) { s.Old[plane].Push(array); return; }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var s in _slots) s?.Drop();
        }
    }
}
