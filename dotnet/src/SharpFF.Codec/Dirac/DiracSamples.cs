// Vector helpers for the Dirac decoder (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Dirac;

/// <summary>
/// Access to coefficients of type E, short (8 bit video) or int, in byte buffers. All offsets are in bytes.
/// The buffers are bytes because the C decoder treats the 32 bit coefficients of inter pictures as pairs of 16 bit ones.
/// </summary>
internal static class DiracSamples
{
    private const MethodImplOptions Inline = MethodImplOptions.AggressiveInlining;

    [MethodImpl(Inline)] public static Vector256<E> Load<E>(ReadOnlySpan<byte> s, int o) => Vector256.Create(s.Slice(o, 32)).As<byte, E>();
    [MethodImpl(Inline)] public static void Store<E>(Span<byte> d, int o, Vector256<E> v) => v.AsByte().CopyTo(d.Slice(o, 32));

    [MethodImpl(Inline)]
    public static int Get<E>(ReadOnlySpan<byte> s, int o) =>
        typeof(E) == typeof(short) ? BinaryPrimitives.ReadInt16LittleEndian(s.Slice(o, 2)) : BinaryPrimitives.ReadInt32LittleEndian(s.Slice(o, 4));

    [MethodImpl(Inline)]
    public static void Put<E>(Span<byte> d, int o, int v)
    {
        if (typeof(E) == typeof(short)) BinaryPrimitives.WriteInt16LittleEndian(d.Slice(o, 2), (short)v);
        else BinaryPrimitives.WriteInt32LittleEndian(d.Slice(o, 4), v);
    }

    /// <summary>Eight samples as int.</summary>
    [MethodImpl(Inline)]
    public static Vector256<int> LoadWide<E>(ReadOnlySpan<byte> s, int o) =>
        typeof(E) == typeof(short) ? Vector256.WidenLower(Vector128.Create(s.Slice(o, 16)).AsInt16().ToVector256()) : Load<int>(s, o);

    [MethodImpl(Inline)]
    public static void StoreWide<E>(Span<byte> d, int o, Vector256<int> v)
    {
        if (typeof(E) == typeof(short)) Vector128.Narrow(v.GetLower(), v.GetUpper()).AsByte().CopyTo(d.Slice(o, 16));
        else Store(d, o, v);
    }

    /// <summary>Writes a and b alternately, two vectors.</summary>
    [MethodImpl(Inline)]
    public static void Zip<E>(Span<byte> d, int o, Vector256<E> a, Vector256<E> b)
    {
        d = d.Slice(o, 64);
        Vector256<byte> lo, hi;
        if (typeof(E) == typeof(short))
        {
            if (Avx2.IsSupported) (lo, hi) = (Avx2.UnpackLow(a.AsInt16(), b.AsInt16()).AsByte(), Avx2.UnpackHigh(a.AsInt16(), b.AsInt16()).AsByte());
            else
            {
                (Vector256.WidenLower(a.AsUInt16()) | Vector256.WidenLower(b.AsUInt16()) << 16).AsByte().CopyTo(d);
                (Vector256.WidenUpper(a.AsUInt16()) | Vector256.WidenUpper(b.AsUInt16()) << 16).AsByte().CopyTo(d[32..]);
                return;
            }
        }
        else if (Avx2.IsSupported) (lo, hi) = (Avx2.UnpackLow(a.AsInt32(), b.AsInt32()).AsByte(), Avx2.UnpackHigh(a.AsInt32(), b.AsInt32()).AsByte());
        else
        {
            (Vector256.WidenLower(a.AsUInt32()) | Vector256.WidenLower(b.AsUInt32()) << 32).AsByte().CopyTo(d);
            (Vector256.WidenUpper(a.AsUInt32()) | Vector256.WidenUpper(b.AsUInt32()) << 32).AsByte().CopyTo(d[32..]);
            return;
        }
        Avx2.Permute2x128(lo, hi, 0x20).CopyTo(d);
        Avx2.Permute2x128(lo, hi, 0x31).CopyTo(d[32..]);
    }

    /// <summary>Writes eight samples of a and b alternately.</summary>
    [MethodImpl(Inline)]
    public static void ZipWide<E>(Span<byte> d, int o, Vector256<int> a, Vector256<int> b)
    {
        if (typeof(E) == typeof(short)) Store(d, o, b << 16 | a & Vector256.Create(0xFFFF));
        else Zip(d, o, a, b);
    }

    /// <summary>packuswb over the whole vectors.</summary>
    [MethodImpl(Inline)]
    public static Vector256<byte> PackUs(Vector256<short> a, Vector256<short> b) =>
        Vector256.NarrowWithSaturation(Vector256.Max(a, default).AsUInt16(), Vector256.Max(b, default).AsUInt16());

    [MethodImpl(Inline)] public static ulong Load8(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8));
    [MethodImpl(Inline)] public static Vector128<byte> Load16(ReadOnlySpan<byte> s, int o) => Vector128.Create(s.Slice(o, 16));
    [MethodImpl(Inline)] public static Vector128<ushort> Widen8(ReadOnlySpan<byte> s, int o) => Vector128.WidenLower(Vector128.CreateScalar(Load8(s, o)).AsByte());
    [MethodImpl(Inline)] public static Vector256<ushort> Widen16(ReadOnlySpan<byte> s, int o) => Vector256.WidenLower(Load16(s, o).ToVector256());
}
