// Replacements for the C library and libavutil helpers used by the translated sources (LGPL-2.1-or-later).
#pragma warning disable CS8618, CS8601, CS8603, CS8604, IDE1006
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.CPort;

internal interface IBytePtr<T> where T : struct, IBytePtr<T>
{
    static abstract T Create(byte[] a, int o);
    byte[] Arr { get; }
    int Off { get; }
    bool IsNull { get; }
}

/// <summary>A C struct, kept as a class: assignment is CopyFrom, memset is Clear.</summary>
internal interface ICStruct { void Clear(); }
internal interface ICopy { void CopyObject(object o); }
internal interface ICStruct<T> : ICStruct, ICopy { void CopyFrom(T o); void ICopy.CopyObject(object o) => CopyFrom((T)o); }

/// <summary>
/// An element of an array of objects. A reference to an element of a T[] needs a check of the type of the array, for which
/// shared generic code has to look up T: a call that is not inlined. An array of structs has no such check.
/// </summary>
internal struct Cell<T> { public T Value; }

/// <summary>Pointer to structs or to pointers: an array and an index. Elements that are C structs always exist.</summary>
internal struct SPtr<T>
{
    public Cell<T>[] A;
    public int O;
    private static readonly bool s_struct = typeof(ICStruct).IsAssignableFrom(typeof(T)) && typeof(T).IsClass && typeof(T).GetConstructor(Type.EmptyTypes) is not null;

    public SPtr(Cell<T>[] a, int o = 0) => (A, O) = (a, o);
    public readonly bool IsNull => A is null;
    public ref T this[int i]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref A[O + i].Value;
    }
    public ref T V
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref A[O].Value;
    }
    /// <summary>The element as an object reference, null for a null pointer.</summary>
    public readonly T Obj => A is null || (uint)O >= (uint)A.Length ? default : A[O].Value;

    public static SPtr<T> New(int n)
    {
        var a = new Cell<T>[n];
        if (s_struct) for (int i = 0; i < n; i++) a[i].Value = Activator.CreateInstance<T>();
        return new(a);
    }
    /// <summary>An array of pointers: the elements are null.</summary>
    public static SPtr<T> NewRefs(int n) => new(new Cell<T>[n]);
    public static SPtr<T> AllocRefs(long n) => NewRefs(n is >= 0 and < 1 << 28 ? (int)n : throw new SharpFFException(ErrorCode.NoMemory, "allocation is too large"));
    public static SPtr<T> ReallocRefs(SPtr<T> old, long n)
    {
        var p = AllocRefs(n);
        if (old.A is not null) Array.Copy(old.A, old.O, p.A, 0, Math.Min(old.A.Length - old.O, p.A.Length));
        return p;
    }
    public void CopyFromRefs(SPtr<T> o) => o.A.AsSpan(o.O, A.Length).CopyTo(A);
    public void ClearRefs(int n) => A.AsSpan(O, n).Clear();
    public static SPtr<T> Alloc(long n)
    {
        if (n is < 0 or >= 1 << 28) throw new SharpFFException(ErrorCode.NoMemory, "allocation is too large");
        if (!s_struct) return New((int)n);
        n = CHeap.StructCount((int)n);
        if (CHeap.RentStructs<T>((int)n) is { } a) return new(a);
        var p = New((int)n);
        CHeap.Track(p.A);
        return p;
    }
    internal static void Free(SPtr<T> p) { if (s_struct) CHeap.ReturnStructs(p.A, p.O); }
    public static SPtr<T> Realloc(SPtr<T> old, long n)
    {
        if (s_struct && CHeap.Active && n is >= 0 and < 1 << 28)
        {
            // Grow within the array, or swap the elements with those of an array of the heap: nothing is allocated in the long run.
            if (old.A is not null && old.O == 0 && old.A.Length >= n) return old;
            var r = Alloc(n);
            if (old.A is null) return r;
            for (int i = Math.Min(old.A.Length - old.O, r.A.Length) - 1; i >= 0; i--) (r.A[i], old.A[old.O + i]) = (old.A[old.O + i], r.A[i]);
            Free(old);
            return r;
        }
        var a = new Cell<T>[n is >= 0 and < 1 << 28 ? (int)n : throw new SharpFFException(ErrorCode.NoMemory, "allocation is too large")];
        int k = old.A is null ? 0 : Math.Min(old.A.Length - old.O, a.Length);
        if (k > 0) Array.Copy(old.A, old.O, a, 0, k);
        if (s_struct)
        {
            for (int i = k; i < a.Length; i++) a[i].Value = Activator.CreateInstance<T>();
            // The elements move to the new array.
            if (old.A is not null) CHeap.Forget(old.A);
            CHeap.Track(a);
        }
        return new(a);
    }
    public static SPtr<T> FastRealloc(SPtr<T> old, ref uint size, long n)
    {
        if (n <= size && old.A is not null) return old;
        size = (uint)(n + n / 16 + 32);
        return Realloc(old, size);
    }
    public static SPtr<T> Of(ReadOnlySpan<T> v)
    {
        var p = NewRefs(v.Length);
        p.Init(v);
        return p;
    }
    public static SPtr<T> One(T v) => v is null ? default : new([new() { Value = v }]);
    public void Init(ReadOnlySpan<T> v)
    {
        var a = A.AsSpan(O, v.Length);
        for (int i = 0; i < v.Length; i++) a[i].Value = v[i];
    }
    public void CopyFrom(SPtr<T> o)
    {
        for (int i = 0; i < A.Length; i++)
            if (A[i].Value is ICStruct<T> s) s.CopyFrom(o.A[o.O + i].Value); else A[i] = o.A[o.O + i];
    }
    public void Clear(int n)
    {
        for (int i = 0; i < n; i++)
            if (A[O + i].Value is ICStruct s && typeof(T).IsClass) s.Clear(); else A[O + i] = default;
    }
    public T Get() => A[O++].Value;
    public T GetDec() => A[O--].Value;
    public T Put(T v) => A[O++].Value = v;
    public T Set(int i, T v) => A[O + i].Value = v;

    public static SPtr<T> operator +(SPtr<T> p, int i) => new(p.A, p.O + i);
    public static SPtr<T> operator -(SPtr<T> p, int i) => new(p.A, p.O - i);
    public static SPtr<T> operator ++(SPtr<T> p) => new(p.A, p.O + 1);
    public static SPtr<T> operator --(SPtr<T> p) => new(p.A, p.O - 1);
    public static int operator -(SPtr<T> a, SPtr<T> b) => a.O - b.O;
    public static bool operator <(SPtr<T> a, SPtr<T> b) => a.O < b.O;
    public static bool operator >(SPtr<T> a, SPtr<T> b) => a.O > b.O;
    public static bool operator <=(SPtr<T> a, SPtr<T> b) => a.O <= b.O;
    public static bool operator >=(SPtr<T> a, SPtr<T> b) => a.O >= b.O;
    public static bool operator ==(SPtr<T> a, SPtr<T> b) => a.O == b.O && a.A == b.A;
    public static bool operator !=(SPtr<T> a, SPtr<T> b) => !(a == b);
    public override readonly bool Equals(object? o) => o is SPtr<T> p && p == this;
    public override readonly int GetHashCode() => O;
}

internal struct AVRational
{
    public int num, den;
    public AVRational(int n, int d) => (num, den) = (n, d);
    public static implicit operator Rational(AVRational r) => new(r.num, r.den);
    public static implicit operator AVRational(Rational r) => new(r.Num, r.Den);
}

/// <summary>libavutil/softfloat.h</summary>
internal struct SoftFloat
{
    public int mant, exp;
    public SoftFloat(int m, int e) => (mant, exp) = (m, e);
}

/// <summary>A run of equal bits in Bonk.</summary>
internal struct BitCount
{
    public byte bit;
    public uint count;
}

/// <summary>Dictionary entry of the masked Lempel-Ziv coder.</summary>
internal struct MLZDict
{
    public int string_code, parent_code, char_code, match_len;
}

internal struct SoftFloat_IEEE754
{
    public int sign, exp;
    public ulong mant;
}

/// <summary>A structure whose first member is a structure: C code may cast a pointer to it to a pointer to that member.</summary>
internal interface IFirst { object First { get; } }

/// <summary>Base class of all translated modules: the C, libavutil and libavcodec functions they call, under their C names.</summary>
internal abstract partial class CLib
{
    /// <summary>C fails above INT_MAX; the sizes below it that are refused here are larger than the file, which C finds out when it reads.</summary>
    internal static int AllocSize(long bytes) => bytes is >= 0 and <= 1 << 30 ? (int)bytes + 64 : throw new SharpFFException(bytes is > 0 and <= int.MaxValue ? ErrorCode.InvalidData : ErrorCode.NoMemory, "allocation is too large");

    /// <summary>(T *)o for an untyped pointer to a structure</summary>
    public static T As<T>(object? o) where T : class
    {
        for (; ; o = ((IFirst)o).First)
        {
            if (o is null) return null!;
            if (o is T t) return t;
        }
    }
    /// <summary>The bytes that an untyped pointer to numbers points to</summary>
    public static PU8 Unbox(object? o) => o switch { null => default, PU8 p => p, PS8 p => p.U8(), PU16 p => p.U8(), PS16 p => p.U8(), PU32 p => p.U8(), PS32 p => p.U8(), PU64 p => p.U8(), PF32 p => p.U8(), _ => throw new InvalidCastException(o.GetType().Name) };

    public static T Seq<T>(object? _, T v) => v;
    public static T Seq<T>(int _, T v) => v;
    public static int Elvis(int a, int b) => a != 0 ? a : b;
    public static uint Elvis(uint a, uint b) => a != 0 ? a : b;
    public static long Elvis(long a, long b) => a != 0 ? a : b;

    private static readonly Dictionary<string, byte[]> s_strings = [];
    /// <summary>A zero terminated C string.</summary>
    public static PS8 S(string? s)
    {
        if (s is null) return default;
        lock (s_strings)
        {
            if (!s_strings.TryGetValue(s, out var b))
            {
                b = new byte[s.Length + 1];
                for (int i = 0; i < s.Length; i++) b[i] = (byte)s[i];
                s_strings[s] = b;
            }
            return new(b);
        }
    }
    public static string Str(PS8 p)
    {
        if (p.IsNull) return "";
        var s = p.A.AsSpan(p.O); int n = s.IndexOf((byte)0);
        return System.Text.Encoding.Latin1.GetString(n < 0 ? s : s[..n]);
    }

    // string.h
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PU8 memcpy(PU8 d, PU8 s, int n)
    {
        if (n > 0) s.A.AsSpan(s.O, n).CopyTo(d.A.AsSpan(d.O, n)); else if (n < 0) throw new ArgumentOutOfRangeException(nameof(n));
        return d;
    }
    public static PU8 memmove(PU8 d, PU8 s, int n) => memcpy(d, s, n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PU8 memset(PU8 d, int v, int n)
    {
        if (n != 0) d.A.AsSpan(d.O, n).Fill((byte)v);
        return d;
    }
    public static int memcmp(PU8 a, PU8 b, int n) => a.Bytes(n).SequenceCompareTo(b.Bytes(n));
    public static int memcmp(PU8 a, PU8 b, ulong n) => memcmp(a, b, (int)n);
    public static int memcmp(PU8 a, string b, ulong n) => memcmp(a, S(b).U8(), (int)n);
    public static void memsetS<T>(SPtr<T> d, int v, int n) { for (int i = 0; i < n; i++) ((ICStruct)d[i]!).Clear(); }
    public static void memsetP<T>(SPtr<T> d, int v, int n) => d.A.AsSpan(d.O, n).Clear();
    public static void memcpyS<T>(SPtr<T> d, T s, int n) where T : class => ((ICStruct<T>)d.Obj!).CopyFrom(s);
    public static void memcpyS<T>(SPtr<T> d, SPtr<T> s, int n) { for (int i = 0; i < n; i++) ((ICStruct<T>)d[i]!).CopyFrom(s[i]); }
    public static void memcpyP<T>(SPtr<T> d, SPtr<T> s, int n) => s.A.AsSpan(s.O, n).CopyTo(d.A.AsSpan(d.O, n));
    public static void memmoveS<T>(SPtr<T> d, SPtr<T> s, int n)
    {
        if (d.O <= s.O) memcpyS(d, s, n); else for (int i = n - 1; i >= 0; i--) ((ICStruct<T>)d[i]!).CopyFrom(s[i]);
    }
    public static void memmoveP<T>(SPtr<T> d, SPtr<T> s, int n) => memcpyP(d, s, n);
    public static ulong strlen(PS8 s) => (ulong)Str(s).Length;
    public static ulong strlen(string s) => (ulong)s.Length;
    public static int strcmp(PS8 a, PS8 b) => string.CompareOrdinal(Str(a), Str(b));
    /// <summary>av_log() of modules translated with C2CS_LOG=1 (debugging only)</summary>
    public static void c2cs_log(string s) => Console.Error.Write(s);
    public static int strncmp(PS8 a, string b, ulong n) { string x = Str(a); return string.CompareOrdinal(x[..(int)Math.Min((ulong)x.Length, n)], b[..(int)Math.Min((ulong)b.Length, n)]); }
    public static int __builtin_sub_overflow(long a, long b, ref long r) { r = a - b; return ((a ^ b) & (a ^ r)) < 0 ? 1 : 0; }
    public static void abort() => throw new InvalidDataException("abort");
    public static int __builtin_add_overflow(long a, long b, ref long r) { r = a + b; return ((a ^ r) & (b ^ r)) < 0 ? 1 : 0; }
    public static uint av_q2intfloat(AVRational q)
    {
        long num = q.num, den = q.den;
        uint sign = 0;
        if (den < 0) (den, num) = (-den, -num);
        if (num < 0) (num, sign) = (-num, 1U << 31);
        if (num == 0 && den == 0) return 0xFFC00000;
        if (num == 0) return 0;
        if (den == 0) return sign | 0x7F800000;
        int shift = 23 + av_log2((uint)den) - av_log2((uint)num);
        long n = shift >= 0 ? MathUtil.Rescale(num, 1L << shift, den) : MathUtil.Rescale(num, 1, den << -shift);
        if (n >= 1 << 24) shift--;
        if (n < 1 << 23) shift++;
        n = shift >= 0 ? MathUtil.Rescale(num, 1L << shift, den) : MathUtil.Rescale(num, 1, den << -shift);
        return sign | (uint)(150 - shift) << 23 | (uint)(n - (1 << 23));
    }
    public static void __builtin_unreachable() { }
    public static int strcmp(PS8 a, string b) => string.CompareOrdinal(Str(a), b);
    public static int strcmp(string a, string b) => string.CompareOrdinal(a, b);

    // math.h, stdlib.h
    public static int abs(int v) => v < 0 ? -v : v;
    public static long labs(long v) => v < 0 ? -v : v;
    public static double sin(double x) => Math.Sin(x);
    public static double cos(double x) => Math.Cos(x);
    public static double exp(double x) => Math.Exp(x);
    public static double log(double x) => Math.Log(x);
    public static double log2(double x) => Math.Log2(x);
    public static double pow(double x, double y) => Math.Pow(x, y);
    public static double sqrt(double x) => Math.Sqrt(x);
    public static double floor(double x) => Math.Floor(x);
    public static double ceil(double x) => Math.Ceiling(x);
    public static double fabs(double x) => Math.Abs(x);
    public static double rint(double x) => Math.Round(x, MidpointRounding.ToEven);
    public static double round(double x) => Math.Round(x, MidpointRounding.AwayFromZero);
    public static float sinf(float x) => MathF.Sin(x);
    public static float cosf(float x) => MathF.Cos(x);
    public static float tanf(float x) => MathF.Tan(x);
    public static float atan2f(float y, float x) => MathF.Atan2(y, x);
    public static float ceilf(float x) => MathF.Ceiling(x);
    public static double cosh(double x) => Math.Cosh(x);
    public static float sqrtf(float x) => MathF.Sqrt(x);
    public static float powf(float x, float y) => MathF.Pow(x, y);
    public static float expf(float x) => MathF.Exp(x);
    public static float exp2f(float x) => MathF.Pow(2, x);
    public static float fabsf(float x) => MathF.Abs(x);
    // A conversion in C# saturates; here NaN and values that do not fit give the smallest number, like the instruction that C uses.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long lrintf(float x) => Sse.X64.IsSupported ? Sse.X64.ConvertToInt64(Vector128.CreateScalar(x)) : lrint(x);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long lrint(double x) => Sse2.X64.IsSupported ? Sse2.X64.ConvertToInt64(Vector128.CreateScalar(x)) : x is >= -9223372036854775808d and < 9223372036854775808d ? (long)Math.Round(x, MidpointRounding.ToEven) : long.MinValue;
    public static long llrint(double x) => lrint(x);

    // libavutil/common.h
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int av_clip(int a, int lo, int hi) => a < lo ? lo : a > hi ? hi : a;
    public static int av_clip_c(int a, int lo, int hi) => av_clip(a, lo, hi);
    public static long av_clip64_c(long a, long lo, long hi) => a < lo ? lo : a > hi ? hi : a;
    /// <summary>NaN gives lo.</summary>
    public static float av_clipf_c(float a, float lo, float hi) => !(a > lo) ? lo : a > hi ? hi : a;
    public static double av_clipd_c(double a, double lo, double hi) => !(a > lo) ? lo : a > hi ? hi : a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte av_clip_uint8_c(int a) => (a & ~0xFF) != 0 ? (byte)(~a >> 31) : (byte)a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static sbyte av_clip_int8_c(int a) => MathUtil.ClipInt8(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort av_clip_uint16_c(int a) => MathUtil.ClipUInt16(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short av_clip_int16_c(int a) => MathUtil.ClipInt16(a);
    public static int av_clipl_int32_c(long a) => MathUtil.ClipInt32(a);
    public static int av_clip_intp2_c(int a, int p) => MathUtil.ClipIntP2(a, p);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint av_clip_uintp2_c(int a, int p) => (a & ~((1 << p) - 1)) != 0 ? (uint)((~a >> 31) & ((1 << p) - 1)) : (uint)a;
    public static uint av_zero_extend_c(uint a, uint p) => a & ((1u << (int)p) - 1);
    public static int av_sat_add32_c(int a, int b) => MathUtil.ClipInt32((long)a + b);
    public static int av_popcount_c(uint x) => BitOperations.PopCount(x);
    public static int av_ceil_log2_c(int x) => BitOperations.Log2((uint)(x - 1) << 1 | 1);
    public static int ff_log2_c(uint x) => BitOperations.Log2(x);
    public static int ff_ctz_c(int x) => BitOperations.TrailingZeroCount(x);
    public static int av_log2(uint x) => BitOperations.Log2(x);
    public static int av_log2_16bit(uint x) => BitOperations.Log2(x);
    public static int __builtin_clz(uint x) => BitOperations.LeadingZeroCount(x);
    public static int __builtin_ctz(uint x) => BitOperations.TrailingZeroCount(x);
    public static int __builtin_clzll(ulong x) => BitOperations.LeadingZeroCount(x);
    public static int __builtin_ctzll(ulong x) => BitOperations.TrailingZeroCount(x);
    public static ushort av_bswap16(ushort x) => BinaryPrimitives.ReverseEndianness(x);
    public static uint av_bswap32(uint x) => BinaryPrimitives.ReverseEndianness(x);
    public static ulong av_bswap64(ulong x) => BinaryPrimitives.ReverseEndianness(x);
    public static ushort av_bswap16_x86(ushort x) => BinaryPrimitives.ReverseEndianness(x);
    public static uint av_bswap32_x86(uint x) => BinaryPrimitives.ReverseEndianness(x);
    public static ulong av_bswap64_x86(ulong x) => BinaryPrimitives.ReverseEndianness(x);
    public static ushort __builtin_bswap16(ushort x) => BinaryPrimitives.ReverseEndianness(x);
    public static uint __builtin_bswap32(uint x) => BinaryPrimitives.ReverseEndianness(x);
    public static ulong __builtin_bswap64(ulong x) => BinaryPrimitives.ReverseEndianness(x);
    public static int mid_pred(int a, int b, int c)
    {   // no branches: the JIT does not use cmov in loops
        int e = a - b, t = e & e >> 31, lo = b + t, hi = a - t;
        e = c - lo;
        c = lo + (e & ~(e >> 31));
        e = c - hi;
        return hi + (e & e >> 31);
    }
    public static int sign_extend(int v, uint bits) => MathUtil.SignExtend(v, (int)bits);

    // libavutil/mathematics.h, rational.h
    public static long av_rescale(long a, long b, long c) => MathUtil.Rescale(a, b, c);
    public static long av_rescale_rnd(long a, long b, long c, int rnd) => MathUtil.RescaleRnd(a, b, c, (Rounding)rnd);
    public static long av_rescale_q(long a, AVRational b, AVRational c) => MathUtil.RescaleQ(a, b, c);
    public static long av_gcd(long a, long b) => MathUtil.Gcd(a, b);
    public static AVRational av_mul_q(AVRational a, AVRational b) => (Rational)a * (Rational)b;
    public static AVRational av_div_q(AVRational a, AVRational b) => (Rational)a / (Rational)b;
    public static AVRational av_inv_q(AVRational a) => new(a.den, a.num);
    public static AVRational av_make_q(int n, int d) => new(n, d);
    public static double av_q2d(AVRational a) => a.num / (double)a.den;
    public static AVRational av_d2q(double d, int max) => Rational.FromDouble(d, max);
    public static int av_reduce(ref int num, ref int den, long n, long d, long max)
    {
        bool exact = Rational.Reduce(out var r, n, d, max);
        (num, den) = (r.Num, r.Den);
        return exact ? 1 : 0;
    }

    // libavutil/mem.h
    /// <summary>Like C, null above INT_MAX: the callers handle that.</summary>
    public static PU8 av_malloc(ulong n) => n > int.MaxValue ? default : PU8.Alloc((long)n);
    public static PU8 av_mallocz(ulong n) => av_malloc(n);
    public static PU8 av_malloc_array(ulong n, ulong size) => size != 0 && n > int.MaxValue / size ? default : av_malloc(n * size);
    public static void av_free<T>(T p) { }
    public static void av_freep<T>(ref T p) => p = default;
    /// <summary>av_freep as an expression: p = av_freed(p)</summary>
    public static T av_freed<T>(T p) => default!;
    public static SPtr<T> av_freed<T>(SPtr<T> p) { SPtr<T>.Free(p); return default; }
    public static void av_free<T>(SPtr<T> p) => SPtr<T>.Free(p);
    public static void av_freep<T>(ref SPtr<T> p) { SPtr<T>.Free(p); p = default; }
    public static void av_fast_malloc<T>(ref T p, ref uint size, ulong min) where T : struct, IBytePtr<T>
    {
        if (min <= size && !p.IsNull) return;
        size = (uint)Math.Max(min + min / 16 + 32, min);
        if (!p.IsNull) CHeap.Return(p.Arr, p.Off);
        p = T.Create(CHeap.Rent(size), 0);
    }
    public static void av_fast_mallocz<T>(ref T p, ref uint size, ulong min) where T : struct, IBytePtr<T> => av_fast_malloc(ref p, ref size, min);
    public static void av_fast_padded_malloc<T>(ref T p, ref uint size, ulong min) where T : struct, IBytePtr<T>
    {
        av_fast_malloc(ref p, ref size, min + 64);
        p.Arr.AsSpan((int)min, 64).Clear();
    }
    public static void av_fast_padded_mallocz<T>(ref T p, ref uint size, ulong min) where T : struct, IBytePtr<T>
    {
        av_fast_malloc(ref p, ref size, min + 64);
        p.Arr.AsSpan(0, (int)min + 64).Clear();
    }
    public static void av_fast_malloc<T>(ref T p, ref int size, ulong min) where T : struct, IBytePtr<T> { uint s = (uint)size; av_fast_malloc(ref p, ref s, min); size = (int)s; }
    public static void av_fast_padded_malloc<T>(ref T p, ref int size, ulong min) where T : struct, IBytePtr<T> { uint s = (uint)size; av_fast_padded_malloc(ref p, ref s, min); size = (int)s; }
    /// <summary>For arrays of structs, where sizes count elements.</summary>
    public static void av_fast_padded_malloc<T>(ref T p, PU32 size, ulong min) where T : struct, IBytePtr<T> { uint s = size.V; av_fast_padded_malloc(ref p, ref s, min); size.V = s; }
    public static void av_fast_padded_malloc<T>(ref SPtr<T> p, ref uint size, ulong min) => av_fast_malloc(ref p, ref size, min);
    public static void av_fast_padded_malloc<T>(ref SPtr<T> p, ref int size, ulong min) { uint s = (uint)size; av_fast_malloc(ref p, ref s, min); size = (int)s; }
    public static void av_fast_malloc<T>(ref SPtr<T> p, ref uint size, ulong min) { if (min <= size && !p.IsNull) return; size = (uint)min; p = SPtr<T>.Alloc((long)min); }
    public static void av_fast_malloc<T>(ref SPtr<T> p, ref int size, ulong min) { uint s = (uint)size; av_fast_malloc(ref p, ref s, min); size = (int)s; }
    public static void av_fast_mallocz<T>(ref SPtr<T> p, ref uint size, ulong min) => av_fast_malloc(ref p, ref size, min);
    public static int av_reallocp<T>(ref T p, ulong size) where T : struct, IBytePtr<T>
    {
        var a = CHeap.Rent((long)size);
        if (!p.IsNull)
        {
            p.Arr.AsSpan(p.Off, (int)Math.Min(p.Arr.Length - p.Off, (long)size)).CopyTo(a);
            CHeap.Return(p.Arr, p.Off);
        }
        p = T.Create(a, 0);
        return 0;
    }
    public static int av_reallocp_array<T>(ref T p, ulong n, ulong size) where T : struct, IBytePtr<T> => av_reallocp(ref p, n * size);
    public static int av_size_mult(ulong a, ulong b, ref ulong r) { r = a * b; return 0; }
    /// <summary>av_memcpy_backptr: copies cnt bytes from dst - back, byte by byte where they overlap.</summary>
    public static void av_memcpy_backptr(PU8 dst, int back, int cnt)
    {
        if (cnt <= 0 || back == 0) return;
        var s = dst.A.AsSpan(dst.O - back, cnt + back);
        if (back == 1) { s[1..].Fill(s[0]); return; }
        for (int pos = 0; pos < cnt;)
        {
            int n = Math.Min(back + pos, cnt - pos);
            s[..n].CopyTo(s[(back + pos)..]);
            pos += n;
        }
    }

    public static int pthread_once(ref int control, Action f) => ff_thread_once(ref control, f);
    public static int ff_thread_once(ref int control, Action f)
    {
        if (control == 0) f();
        control = 1;
        return 0;
    }
}
