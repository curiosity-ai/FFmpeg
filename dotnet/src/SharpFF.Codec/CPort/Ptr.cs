using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SharpFF.Codec.CPort;

/// <summary>
/// Bounds-checked replacement for a C pointer into the heap: an array and an element offset. Decoders that were ported statement by
/// statement use it wherever the C code does pointer arithmetic, negative indices included; it can be stored in fields.
/// </summary>
internal readonly struct HPtr<T>(T[]? a, int o)
{
    public readonly T[]? A = a;
    public readonly int O = o;

    public ref T this[int i] { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref A![O + i]; }
    /// <summary>*p, and the base of p-&gt;field.</summary>
    public ref T V { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref A![O]; }
    public bool IsNull { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => A is null; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static HPtr<T> operator +(HPtr<T> p, int n) => new(p.A, p.O + n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static HPtr<T> operator -(HPtr<T> p, int n) => new(p.A, p.O - n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int operator -(HPtr<T> p, HPtr<T> q) => p.O - q.O;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static HPtr<T> operator ++(HPtr<T> p) => new(p.A, p.O + 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static HPtr<T> operator --(HPtr<T> p) => new(p.A, p.O - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static implicit operator HPtr<T>(T[]? a) => new(a, 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static implicit operator Ptr<T>(HPtr<T> p) => new(p.A, p.O);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Ptr<T> P() => new(A, O);

    /// <summary>The n elements from here on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<T> Span(int n) => new(A, O, n);
    /// <summary>Everything from here to the end of the array.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<T> Rest() => A.AsSpan(O);
    public void Clear(int n) => Span(n).Clear();
    public void Fill(T v, int n) => Span(n).Fill(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void CopyFrom(Ptr<T> src, int n) => src.Span(n).CopyTo(Span(n));
}

/// <summary>Like <see cref="HPtr{T}"/>, but may also point to stack memory or to single fields; for parameters and locals only.</summary>
internal readonly ref struct Ptr<T>
{
    private readonly Span<T> _s;
    private readonly int _o;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Ptr(Span<T> s, int o = 0) { _s = s; _o = o; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Ptr(T[]? a, int o) { _s = a; _o = o; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Ptr(ref T v) => _s = new Span<T>(ref v);

    public ref T this[int i] { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _s[_o + i]; }
    public ref T V { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => ref _s[_o]; }
    public bool IsNull { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _s.IsEmpty; }
    public int O => _o;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Ptr<T> operator +(Ptr<T> p, int n) => new(p._s, p._o + n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Ptr<T> operator -(Ptr<T> p, int n) => new(p._s, p._o - n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int operator -(Ptr<T> p, Ptr<T> q) => p._o - q._o;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Ptr<T> operator ++(Ptr<T> p) => new(p._s, p._o + 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Ptr<T> operator --(Ptr<T> p) => new(p._s, p._o - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static implicit operator Ptr<T>(Span<T> s) => new(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static implicit operator Ptr<T>(T[]? a) => new(a, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<T> Span(int n) => _s.Slice(_o, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public Span<T> Rest() => _s[_o..];
    public void Clear(int n) => Span(n).Clear();
    public void Fill(T v, int n) => Span(n).Fill(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void CopyFrom(Ptr<T> src, int n) => src.Span(n).CopyTo(Span(n));
}

internal static class PtrExtensions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static HPtr<T> H<T>(this T[] a, int o = 0) => new(a, o);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Ptr<T> P<T>(this Span<T> s, int o = 0) => new(s, o);
    /// <summary>*p++.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ref T Next<T>(this ref HPtr<T> p) { ref T r = ref p.V; p++; return ref r; }
}

/// <summary>Array fields of C structures that are kept as value types.</summary>
[InlineArray(2)] internal struct Arr2<T> { private T _e; }
[InlineArray(3)] internal struct Arr3<T> { private T _e; }
[InlineArray(4)] internal struct Arr4<T> { private T _e; }
[InlineArray(6)] internal struct Arr6<T> { private T _e; }
[InlineArray(8)] internal struct Arr8<T> { private T _e; }
[InlineArray(16)] internal struct Arr16<T> { private T _e; }

internal static class Mem
{
    public static T[] NewArray<T>(int n) where T : new()
    {
        var a = new T[n];
        for (int i = 0; i < n; i++) a[i] = new T();
        return a;
    }

}
