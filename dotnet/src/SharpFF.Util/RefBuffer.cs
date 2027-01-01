using System.Buffers;

namespace SharpFF.Util;

/// <summary>
/// Reference-counted pooled byte buffer (AVBufferRef). The backing array comes from <see cref="ArrayPool{T}.Shared"/>
/// and goes back when the last reference is released. Contents are NOT cleared on rent.
/// Forgetting to release only costs a pool miss (the GC reclaims the array); releasing twice throws.
/// </summary>
public sealed class RefBuffer
{
    private byte[]? _array;
    private int _refs = 1;
    private bool _pooled, _readOnly;
    private readonly Stack<byte[]>? _pool;

    private RefBuffer(byte[] array, int length, bool pooled, Stack<byte[]>? pool = null) => (_array, Length, _pooled, _pool) = (array, length, pooled, pool);

    public int Length { get; private set; }
    public byte[] Array => _array ?? throw new ObjectDisposedException(nameof(RefBuffer));
    public Span<byte> Span => Array.AsSpan(0, Length);
    public bool IsWritable => Volatile.Read(ref _refs) == 1 && !_readOnly;
    /// <summary>Whoever wants to change the contents has to copy them, even with the only reference: for pictures whose rows have no padding.</summary>
    public void SetReadOnly() => _readOnly = true;
    /// <summary>decode_error_flags of AVFrame: the decoder found errors in this picture. Kept here as a decoder thread may find them after the frame has been handed out.</summary>
    public volatile bool HasDecodeErrors;

    public static RefBuffer Rent(int length) => new(ArrayPool<byte>.Shared.Rent(Math.Max(length, 1)), length, true);
    /// <summary>A buffer that goes back to <paramref name="pool"/>.</summary>
    internal static RefBuffer FromPool(byte[] array, PicturePool pool, int plane, int generation) =>
        new(array, array.Length, false) { _home = pool, _plane = plane, _generation = generation };

    private PicturePool? _home;
    private int _plane, _generation;

    /// <summary>
    /// Rent that takes a dead object, if there is one, instead of creating a new one. <paramref name="dead"/> must be a buffer whose last
    /// reference the caller has released (<see cref="ReleaseLast"/>) and that nobody else can still see; it is cleared.
    /// </summary>
    public static RefBuffer Rent(int length, ref RefBuffer? dead)
    {
        if (dead is not { } b) return Rent(length);
        dead = null;
        if (b._array is not null || b._refs != 0) throw new InvalidOperationException("RefBuffer is still in use");
        b._array = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
        (b.Length, b._pooled, b._refs, b._readOnly) = (length, true, 1, false);
        b.HasDecodeErrors = false;
        return b;
    }
    /// <summary>Wraps an array owned by the caller; it is never returned to a pool.</summary>
    public static RefBuffer Wrap(byte[] array) => new(array, array.Length, false);
    /// <summary>av_buffer_pool_get: the array of the last released buffer, else a new zeroed one. All arrays of a pool have the same length.</summary>
    public static RefBuffer FromPool(Stack<byte[]> pool, int length)
    {
        byte[]? a;
        lock (pool) pool.TryPop(out a);
        return new(a ?? new byte[length], length, false, pool);
    }

    public RefBuffer AddRef()
    {
        ObjectDisposedException.ThrowIf(_array is null, this);
        Interlocked.Increment(ref _refs);
        return this;
    }

    /// <summary>Exchanges the contents of two buffers of the same length without copying. Nobody may keep spans of them.</summary>
    public void Exchange(RefBuffer other)
    {
        if (Array.Length != other.Array.Length || Length != other.Length) throw new ArgumentException("buffers of different size");
        (_array, other._array) = (other._array, _array);
    }

    public void Release() => ReleaseLast();

    /// <summary>Release that tells whether this was the last reference.</summary>
    public bool ReleaseLast()
    {
        int left = Interlocked.Decrement(ref _refs);
        if (left > 0) return false;
        if (left < 0) throw new InvalidOperationException("RefBuffer released too many times");
        var a = _array!;
        _array = null;
        if (_home is not null) _home.Return(a, _plane, _generation);
        else if (_pooled) ArrayPool<byte>.Shared.Return(a);
        else if (_pool is not null) lock (_pool) _pool.Push(a);
        return true;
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
