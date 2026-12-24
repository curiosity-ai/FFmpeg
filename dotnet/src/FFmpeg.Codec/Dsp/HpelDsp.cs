// Port of libavcodec/hpeldsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Codec.Dsp;

/// <summary>
/// Half-pel motion compensation (8-bit). dxy: bit 0 = half-pel in x, bit 1 = half-pel in y. src must provide (width + (dxy &amp; 1)) x
/// (h + (dxy >> 1)) pixels; nothing outside that area is read for width 16 and 8 unless noted.
/// Put/Avg round to nearest; the NoRnd versions round the interpolation down (the final averaging with dst always rounds up, like C).
/// </summary>
public static class HpelDsp
{
    public static void Put16(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int h, int dxy) => Mc16<PutOp, Rnd>(dst, dstStride, src, srcStride, h, dxy);
    public static void Put8(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int h, int dxy) => Mc8<PutOp, Rnd>(dst, dstStride, src, srcStride, h, dxy);
    public static void Avg16(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int h, int dxy) => Mc16<AvgOp, Rnd>(dst, dstStride, src, srcStride, h, dxy);
    public static void Avg8(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int h, int dxy) => Mc8<AvgOp, Rnd>(dst, dstStride, src, srcStride, h, dxy);
    public static void PutNoRnd16(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int h, int dxy) => Mc16<PutOp, NoRnd>(dst, dstStride, src, srcStride, h, dxy);
    public static void PutNoRnd8(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int h, int dxy) => Mc8<PutOp, NoRnd>(dst, dstStride, src, srcStride, h, dxy);
    /// <summary>put_no_rnd_pixels_tab[1]: the x86 versions for one direction are approximations unless bitexact is set.</summary>
    public static void PutNoRnd8(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, int dxy, bool bitExact)
    {
        if (bitExact || dxy == 0 || dxy == 3)
        {
            PutNoRnd8(d, ds, s, ss, h, dxy);
            return;
        }
        var one = Vector128<byte>.One;
        if (dxy == 1)
        {
            for (int y = 0; y < h; y++)
            {
                var r = s.Slice(y * ss, 9);
                Store(Avg(Vector128.SubtractSaturate(L(r), one), L(r[1..])), d.Slice(y * ds, 8));
            }
            return;
        }
        // rows 1, 3, 5, ... are decremented before both of their averages
        var prev = L(s);
        for (int y = 0; y < h; y++)
        {
            var next = L(s[((y + 1) * ss)..]);
            if ((y & 1) == 0) next = Vector128.SubtractSaturate(next, one);
            Store(Avg(prev, next), d.Slice(y * ds, 8));
            prev = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> L(ReadOnlySpan<byte> s) => Vector64.Create(s[..8]).ToVector128();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(Vector128<byte> v, Span<byte> d) => v.GetLower().CopyTo(d);
    }

    public static void AvgNoRnd16(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int h, int dxy) => Mc16<AvgOp, NoRnd>(dst, dstStride, src, srcStride, h, dxy);
    /// <summary>put_pixels_tab[2] / [3]: width 4 or 2.</summary>
    public static void PutSmall(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int width, int h, int dxy) => Small<PutOp>(dst, dstStride, src, srcStride, width, h, dxy);
    /// <summary>avg_pixels_tab[2] / [3]: width 4 or 2.</summary>
    public static void AvgSmall(Span<byte> dst, int dstStride, ReadOnlySpan<byte> src, int srcStride, int width, int h, int dxy) => Small<AvgOp>(dst, dstStride, src, srcStride, width, h, dxy);

    private interface IFlag { static abstract bool On { get; } }
    private readonly struct PutOp : IFlag { public static bool On => false; }
    private readonly struct AvgOp : IFlag { public static bool On => true; }
    private readonly struct Rnd : IFlag { public static bool On => true; }
    private readonly struct NoRnd : IFlag { public static bool On => false; }

    /// <summary>pavgb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Avg(Vector128<byte> a, Vector128<byte> b) => Sse2.IsSupported ? Sse2.Average(a, b) : (a | b) - ((a ^ b) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Avg<TRnd>(Vector128<byte> a, Vector128<byte> b) where TRnd : struct, IFlag => TRnd.On ? Avg(a, b) : ~Avg(~a, ~b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load16(ReadOnlySpan<byte> s, int o) => Vector128.Create(s.Slice(o, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load8(ReadOnlySpan<byte> s, int o) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16<TOp>(Span<byte> d, int o, Vector128<byte> v) where TOp : struct, IFlag
    {
        d = d.Slice(o, 16);
        if (TOp.On) v = Avg(v, Vector128.Create((ReadOnlySpan<byte>)d));
        v.CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8<TOp>(Span<byte> d, int o, Vector128<byte> v) where TOp : struct, IFlag
    {
        d = d.Slice(o, 8);
        if (TOp.On) v = Avg(v, Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(d)).AsByte());
        BinaryPrimitives.WriteUInt64LittleEndian(d, v.AsUInt64().ToScalar());
    }

    private static void Mc16<TOp, TRnd>(Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int dxy) where TOp : struct, IFlag where TRnd : struct, IFlag
    {
        int d = 0, s = 0;
        switch (dxy & 3)
        {
            case 0:
                for (; h > 0; h--, d += ds, s += ss) Store16<TOp>(dst, d, Load16(src, s));
                break;
            case 1:
                for (; h > 0; h--, d += ds, s += ss) {
                    var r = src.Slice(s, 17);
                    Store16<TOp>(dst, d, Avg<TRnd>(Vector128.Create(r), Vector128.Create(r[1..])));
                }
                break;
            case 2:
            {
                var p = Load16(src, s);
                for (; h > 0; h--, d += ds)
                {
                    s += ss;
                    var q = Load16(src, s);
                    Store16<TOp>(dst, d, Avg<TRnd>(p, q));
                    p = q;
                }
                break;
            }
            default:
            {
                // (a + b + c + d + 2) >> 2 from averages of two that round up: one too much if the last rounding followed another one.
                // With inverted samples it is (a + b + c + d + 1) >> 2.
                var inv = TRnd.On ? Vector128<byte>.Zero : Vector128<byte>.AllBitsSet;
                Vector128<byte> a = Load16(src, s) ^ inv, b = Load16(src, s + 1) ^ inv, p = Avg(a, b), pe = a ^ b;
                for (; h > 0; h--, d += ds)
                {
                    s += ss;
                    var r = src.Slice(s, 17);
                    a = Vector128.Create(r) ^ inv;
                    b = Vector128.Create(r[1..]) ^ inv;
                    Vector128<byte> q = Avg(a, b), qe = a ^ b;
                    Store16<TOp>(dst, d, (Avg(p, q) - ((pe | qe) & (p ^ q) & Vector128<byte>.One)) ^ inv);
                    p = q;
                    pe = qe;
                }
                break;
            }
        }
    }

    private static void Mc8<TOp, TRnd>(Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int dxy) where TOp : struct, IFlag where TRnd : struct, IFlag
    {
        int d = 0, s = 0;
        switch (dxy & 3)
        {
            case 0:
                for (; h > 0; h--, d += ds, s += ss) Store8<TOp>(dst, d, Load8(src, s));
                break;
            case 1:
                for (; h > 0; h--, d += ds, s += ss) {
                    var r = src.Slice(s, 9);
                    Store8<TOp>(dst, d, Avg<TRnd>(Load8(r, 0), Load8(r, 1)));
                }
                break;
            case 2:
            {
                var p = Load8(src, s);
                for (; h > 0; h--, d += ds)
                {
                    s += ss;
                    var q = Load8(src, s);
                    Store8<TOp>(dst, d, Avg<TRnd>(p, q));
                    p = q;
                }
                break;
            }
            default:
            {
                var bias = Vector128.Create((ushort)(TRnd.On ? 2 : 1));
                var p = Sum(src, s) + bias;
                for (; h > 0; h--, d += ds)
                {
                    s += ss;
                    var q = Sum(src, s);
                    var r = (p + q) >> 2;
                    Store8<TOp>(dst, d, Simd.PackUs(r.AsInt16(), r.AsInt16()));
                    p = q + bias;
                }
                break;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                static Vector128<ushort> Sum(ReadOnlySpan<byte> src, int s)
                {
                    src = src.Slice(s, 9);
                    return Vector128.WidenLower(Load8(src, 0)) + Vector128.WidenLower(Load8(src, 1));
                }
            }
        }
    }

    private static void Small<TOp>(Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int w, int h, int dxy) where TOp : struct, IFlag
    {
        int dx = dxy & 1, dy = (dxy >> 1) * ss;
        for (int y = 0; y < h; y++, dst = y < h ? dst[ds..] : dst, src = y < h ? src[ss..] : src)
            for (int x = 0; x < w; x++)
            {
                int v = (src[x] + src[x + dx] + src[x + dy] + src[x + dx + dy] + 2) >> 2;
                // C has no averaging version of the 2 pixel wide diagonal case
                dst[x] = (byte)(TOp.On && !(w == 2 && dxy == 3) ? (dst[x] + v + 1) >> 1 : v);
            }
    }
}
