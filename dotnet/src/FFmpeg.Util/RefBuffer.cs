using System.Buffers;

namespace FFmpeg.Util;

/// <summary>
/// Reference-counted pooled byte buffer (AVBufferRef). The backing array comes from <see cref="ArrayPool{T}.Shared"/>
/// and goes back when the last reference is released. Contents are NOT cleared on rent.
/// Forgetting to release only costs a pool miss (the GC reclaims the array); releasing twice throws.
/// </summary>
public sealed class RefBuffer
{
    private byte[]? _array;
    private int _refs = 1;
    private readonly bool _pooled;

    private RefBuffer(byte[] array, int length, bool pooled) => (_array, Length, _pooled) = (array, length, pooled);

    public int Length { get; }
    public byte[] Array => _array ?? throw new ObjectDisposedException(nameof(RefBuffer));
    public Span<byte> Span => Array.AsSpan(0, Length);
    public bool IsWritable => Volatile.Read(ref _refs) == 1;

    public static RefBuffer Rent(int length) => new(ArrayPool<byte>.Shared.Rent(Math.Max(length, 1)), length, true);
    /// <summary>Wraps an array owned by the caller; it is never returned to a pool.</summary>
    public static RefBuffer Wrap(byte[] array) => new(array, array.Length, false);

    public RefBuffer AddRef()
    {
        ObjectDisposedException.ThrowIf(_array is null, this);
        Interlocked.Increment(ref _refs);
        return this;
    }

    public void Release()
    {
        int left = Interlocked.Decrement(ref _refs);
        if (left > 0) return;
        if (left < 0) throw new InvalidOperationException("RefBuffer released too many times");
        var a = _array!;
        _array = null;
        if (_pooled) ArrayPool<byte>.Shared.Return(a);
    }
}

/// <summary>Pooled scratch array: <c>using var tmp = new PooledArray&lt;int&gt;(n); Span&lt;int&gt; s = tmp.Span;</c> Not cleared.</summary>
public readonly struct PooledArray<T>(int length) : IDisposable
{
    public T[] Array { get; } = ArrayPool<T>.Shared.Rent(length);
    public int Length { get; } = length;
    public Span<T> Span => Array.AsSpan(0, Length);
    public void Dispose() => ArrayPool<T>.Shared.Return(Array);
}
