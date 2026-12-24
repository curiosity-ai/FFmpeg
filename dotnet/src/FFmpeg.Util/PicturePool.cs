// Port of the video part of FramePool, libavcodec/get_buffer.c (LGPL-2.1-or-later).
namespace FFmpeg.Util;

/// <summary>
/// The picture buffers of one decoder: zero when new, with their old content when recycled, last in first out, one stack per plane. So
/// damaged pictures never show uninitialized memory or pictures of another decoder. Pictures may be released on any thread, also after
/// the pool has been disposed; their buffers are left to the GC then, like all buffers of an earlier picture size.
/// </summary>
public sealed class PicturePool : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Stack<byte[]>[] _free = [new(), new(), new(), new()];
    private (PixelFormat Format, int Width, int Height, int Edge) _key;
    private int _generation;
    private bool _disposed;

    /// <summary>update_frame_pool: a different format or size drops all buffers.</summary>
    internal void Configure(PixelFormat format, int width, int height, int edge)
    {
        lock (_lock)
        {
            if (_key == (format, width, height, edge)) return;
            _key = (format, width, height, edge);
            Drop();
        }
    }

    internal RefBuffer Rent(int plane, int length)
    {
        byte[]? a;
        int generation;
        lock (_lock)
        {
            generation = _generation;
            _free[plane].TryPop(out a);
        }
        return RefBuffer.FromPool(a ?? new byte[length], this, plane, generation);
    }

    internal void Return(byte[] array, int plane, int generation)
    {
        lock (_lock)
            if (generation == _generation && !_disposed) _free[plane].Push(array);
    }

    private void Drop()
    {
        _generation++;
        foreach (var s in _free) s.Clear();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Drop();
        }
    }
}
