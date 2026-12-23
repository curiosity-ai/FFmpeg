// Port of the FramePool of libavcodec/get_buffer.c (LGPL-2.1-or-later).
namespace FFmpeg.Util;

/// <summary>
/// The buffers of one decoder's video frames. New buffers are zeroed and used ones come back in the order of C, so that the parts of
/// damaged pictures that no slice covers look the same as in C. <see cref="RefBuffer.Rent(int)"/> gives arrays with any content.
/// </summary>
public sealed class FramePool
{
    private readonly Stack<byte[]>[] _planes = [new(), new(), new(), new()];
    private (PixelFormat, int, int, int) _layout;

    /// <summary>Starts new pools when the layout of the frames changes; buffers in use die with their last reference.</summary>
    internal void Configure(PixelFormat fmt, int width, int height, int edge)
    {
        if (_layout == (fmt, width, height, edge)) return;
        _layout = (fmt, width, height, edge);
        for (int i = 0; i < _planes.Length; i++) _planes[i] = new();
    }

    /// <summary>The buffer has some rows more than the plane: loop filters work on whole blocks.</summary>
    internal RefBuffer Rent(int plane, int stride, int rows) => RefBuffer.FromPool(_planes[plane], checked(stride * (rows + 16) + 64));
}
