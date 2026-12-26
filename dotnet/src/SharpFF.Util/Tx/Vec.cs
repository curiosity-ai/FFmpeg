// SIMD abstraction used by the float transforms and DSP kernels: one algorithm, specialised by the JIT for 1/4/8/16 lanes.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Util.Tx;

/// <summary>A pack of floats. Every member is a single instruction (plus one bounds check for Load/Store).</summary>
public interface IVec<T> where T : struct, IVec<T>
{
    static abstract int Count { get; }
    static abstract T Load(ReadOnlySpan<float> s, int i);
    static abstract T Splat(float v);
    void Store(Span<float> d, int i);
    static abstract T operator +(T a, T b);
    static abstract T operator -(T a, T b);
    static abstract T operator *(T a, T b);
    static abstract T operator -(T a);
    /// <summary>a * b + c</summary>
    static abstract T MulAdd(T a, T b, T c);
    /// <summary>c - a * b</summary>
    static abstract T NegMulAdd(T a, T b, T c);
}

public readonly struct F1(float v) : IVec<F1>
{
    private readonly float _v = v;
    public static int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => 1; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 Load(ReadOnlySpan<float> s, int i) => new(s[i]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 Splat(float v) => new(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Store(Span<float> d, int i) => d[i] = _v;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 operator +(F1 a, F1 b) => new(a._v + b._v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 operator -(F1 a, F1 b) => new(a._v - b._v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 operator *(F1 a, F1 b) => new(a._v * b._v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 operator -(F1 a) => new(-a._v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 MulAdd(F1 a, F1 b, F1 c) => new(a._v * b._v + c._v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F1 NegMulAdd(F1 a, F1 b, F1 c) => new(c._v - a._v * b._v);
}

public readonly struct F4(Vector128<float> v) : IVec<F4>
{
    public readonly Vector128<float> V = v;
    public static int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => 4; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 Load(ReadOnlySpan<float> s, int i) => new(Vector128.Create(s.Slice(i, 4)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 Splat(float v) => new(Vector128.Create(v));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Store(Span<float> d, int i) => V.CopyTo(d.Slice(i, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 operator +(F4 a, F4 b) => new(a.V + b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 operator -(F4 a, F4 b) => new(a.V - b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 operator *(F4 a, F4 b) => new(a.V * b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 operator -(F4 a) => new(-a.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 MulAdd(F4 a, F4 b, F4 c) => new(Vector128.MultiplyAddEstimate(a.V, b.V, c.V));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F4 NegMulAdd(F4 a, F4 b, F4 c) => new(Vector128.MultiplyAddEstimate(-a.V, b.V, c.V));
}

public readonly struct F8(Vector256<float> v) : IVec<F8>
{
    public readonly Vector256<float> V = v;
    public static int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => 8; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 Load(ReadOnlySpan<float> s, int i) => new(Vector256.Create(s.Slice(i, 8)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 Splat(float v) => new(Vector256.Create(v));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Store(Span<float> d, int i) => V.CopyTo(d.Slice(i, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 operator +(F8 a, F8 b) => new(a.V + b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 operator -(F8 a, F8 b) => new(a.V - b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 operator *(F8 a, F8 b) => new(a.V * b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 operator -(F8 a) => new(-a.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 MulAdd(F8 a, F8 b, F8 c) => new(Vector256.MultiplyAddEstimate(a.V, b.V, c.V));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F8 NegMulAdd(F8 a, F8 b, F8 c) => new(Vector256.MultiplyAddEstimate(-a.V, b.V, c.V));
}

public readonly struct F16(Vector512<float> v) : IVec<F16>
{
    public readonly Vector512<float> V = v;
    public static int Count { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => 16; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 Load(ReadOnlySpan<float> s, int i) => new(Vector512.Create(s.Slice(i, 16)));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 Splat(float v) => new(Vector512.Create(v));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Store(Span<float> d, int i) => V.CopyTo(d.Slice(i, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 operator +(F16 a, F16 b) => new(a.V + b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 operator -(F16 a, F16 b) => new(a.V - b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 operator *(F16 a, F16 b) => new(a.V * b.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 operator -(F16 a) => new(-a.V);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 MulAdd(F16 a, F16 b, F16 c) => new(Vector512.MultiplyAddEstimate(a.V, b.V, c.V));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static F16 NegMulAdd(F16 a, F16 b, F16 c) => new(Vector512.MultiplyAddEstimate(-a.V, b.V, c.V));
}
