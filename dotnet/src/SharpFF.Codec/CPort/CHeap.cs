using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SharpFF.Codec.CPort;

/// <summary>
/// Memory of av_malloc for translated codecs that allocate per frame: av_free gives an array back to the codec's own free list.
/// Without a current heap (outside of a decode or encode call) allocations are ordinary arrays.
/// </summary>
/// <remarks>
/// An array carries a mark in its last 16 bytes while it is allocated. Freeing checks and removes it, so that arrays from other places and
/// pointers that are freed twice are ignored.
/// </remarks>
internal sealed class CHeap
{
    private const int MinSize = 64, MaxCached = 256 << 20;
    private const ulong MarkA = 0x9E3779B97F4A7C15, MarkB = 0xC2B2AE3D27D4EB4F;
    [ThreadStatic] private static CHeap? s_current;
    private readonly Stack<byte[]>?[] _free = new Stack<byte[]>?[32 * 4];
    private readonly Dictionary<Type, object> _structs = [];
    private long _cached;

    /// <summary>Makes the heap current until the result is disposed.</summary>
    public Scope Enter() { var s = new Scope(s_current); s_current = this; return s; }

    public readonly ref struct Scope(CHeap? last) { public void Dispose() => s_current = last; }

    public static bool Active => s_current is not null;

    /// <summary>Size class with four steps per power of two.</summary>
    private static int Class(int n, out int size)
    {
        int e = 31 - BitOperations.LeadingZeroCount((uint)n - 1) - 2;
        int m = (n - 1 >> e) + 1; // 5..8
        size = m << e;
        return e * 4 + m - 5;
    }

    /// <summary>A zeroed array of at least n bytes plus slack.</summary>
    public static byte[] Rent(long bytes)
    {
        int n = CLib.AllocSize(bytes);
        var h = s_current;
        if (h is null || n < MinSize) return new byte[n];
        int c = Class(n + 16, out int size);
        byte[] a;
        if (h._free[c] is { Count: > 0 } list) { a = list.Pop(); h._cached -= size; a.AsSpan(0, n).Clear(); }
        else a = new byte[size];
        var mark = a.AsSpan(size - 16);
        BinaryPrimitives.WriteUInt64LittleEndian(mark, MarkA);
        BinaryPrimitives.WriteUInt64LittleEndian(mark[8..], MarkB);
        return a;
    }

    public static void Return(byte[]? a, int offset)
    {
        var h = s_current;
        if (h is null || a is null || offset != 0 || a.Length < MinSize) return;
        var mark = a.AsSpan(a.Length - 16);
        if (BinaryPrimitives.ReadUInt64LittleEndian(mark) != MarkA || BinaryPrimitives.ReadUInt64LittleEndian(mark[8..]) != MarkB) return;
        mark.Clear();
        int c = Class(a.Length, out int size);
        if (size != a.Length || h._cached + size > MaxCached) return;
        h._cached += size;
        (h._free[c] ??= new()).Push(a);
    }

    /// <summary>Arrays of structs: only arrays that were rented here come back, for the same number of elements.</summary>
    private sealed class Structs<T>
    {
        public readonly HashSet<Cell<T>[]> Rented = [];
        public readonly Dictionary<int, Stack<Cell<T>[]>> Free = [];
    }

    private Structs<T> Of<T>()
    {
        ref var o = ref CollectionsMarshal.GetValueRefOrAddDefault(_structs, typeof(T), out _);
        return (Structs<T>)(o ??= new Structs<T>());
    }

    /// <summary>The length of the array for n structs: rounded up, so that arrays of nearly the same size replace each other.</summary>
    public static int StructCount(int n)
    {
        if (s_current is null || n <= 8) return n;
        Class(n, out int size);
        return size;
    }

    public static Cell<T>[]? RentStructs<T>(int n)
    {
        var h = s_current;
        if (h is null || n == 0) return null;
        var s = h.Of<T>();
        if (s.Free.TryGetValue(n, out var list) && list.Count > 0)
        {
            var a = list.Pop();
            foreach (var e in a) ((ICStruct)e.Value!).Clear();
            s.Rented.Add(a);
            return a;
        }
        return null;
    }

    public static void Track<T>(Cell<T>[] a) { if (s_current is { } h && a.Length > 0) h.Of<T>().Rented.Add(a); }

    public static void Forget<T>(Cell<T>[] a) { if (s_current is { } h) h.Of<T>().Rented.Remove(a); }

    public static void ReturnStructs<T>(Cell<T>[]? a, int offset)
    {
        var h = s_current;
        if (h is null || a is null || offset != 0) return;
        var s = h.Of<T>();
        if (!s.Rented.Remove(a)) return;
        if (!s.Free.TryGetValue(a.Length, out var list)) s.Free.Add(a.Length, list = new());
        if (list.Count < 4096) list.Push(a);
    }

    /// <summary>A zeroed array of at least n value elements (tables of variable length codes).</summary>
    public static Cell<T>[] RentElements<T>(int n) where T : struct
    {
        var h = s_current;
        if (h is null || n <= 0) return new Cell<T>[n];
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(n, 16));
        var s = h.Of<T>();
        if (s.Free.TryGetValue(size, out var list) && list.Count > 0) { var a = list.Pop(); a.AsSpan().Clear(); s.Rented.Add(a); return a; }
        var b = new Cell<T>[size];
        s.Rented.Add(b);
        return b;
    }
}
