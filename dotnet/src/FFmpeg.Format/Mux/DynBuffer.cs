// The dynamic buffers of libavformat/aviobuf.c (LGPL-2.1-or-later).
namespace FFmpeg.Format.Mux;

/// <summary>avio_open_dyn_buf: a writer into growing memory. <see cref="Reset"/> keeps the memory for the next use.</summary>
internal sealed class DynBuffer : IDisposable
{
    private readonly MemoryStream _ms;
    public readonly IOWriter IO;

    public DynBuffer(int capacity = 0) => IO = new(_ms = new(capacity));

    public int Length
    {
        get
        {
            long pos = IO.Position;
            return (int)Math.Max(pos, _ms.Length);
        }
    }

    /// <summary>Everything written so far, whatever the current position is; valid until the next write.</summary>
    public ReadOnlySpan<byte> Data
    {
        get
        {
            IO.Flush();
            return _ms.GetBuffer().AsSpan(0, (int)_ms.Length);
        }
    }

    public void Reset()
    {
        IO.Seek(0);
        _ms.SetLength(0);
    }

    public void Dispose() => IO.Dispose();
}
