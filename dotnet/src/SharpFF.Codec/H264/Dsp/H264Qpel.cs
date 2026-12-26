// Port of libavcodec/h264qpel_template.c and h264chroma_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>Quarter sample luma and eighth sample chroma interpolation. Offsets and strides are in bytes.</summary>
internal static partial class H264Qpel
{
    internal interface IStore
    {
        static abstract bool Avg { get; }
    }
    internal readonly struct Put : IStore { public static bool Avg => false; }
    internal readonly struct AvgOp : IStore { public static bool Avg => true; }

    /// <summary>Predicts a block of w (4, 8 or 16) by h samples; mx and my are the quarter sample fractions.</summary>
    public static void Luma<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my)
        where P : struct, IPixel where S : struct, IStore
    {
        if (P.Size == 1)
        {
            if (w == 16) Luma16<S>(dst, d, ds, src, s, ss, h, mx, my);
            else Luma8<S>(dst, d, ds, src, s, ss, w, h, mx, my);
            return;
        }
        if (P.Depth <= 10)
        {
            if (w == 16) Luma10<P, S, Words16, Vector256<ushort>>(dst, d, ds, src, s, ss, w, h, mx, my);
            else Luma10<P, S, Words8, Vector128<ushort>>(dst, d, ds, src, s, ss, w, h, mx, my);
            return;
        }
        for (int x = 0; x < w; x += 8) LumaHigh<P, S>(dst, d + x * P.Size, ds, src, s + x * P.Size, ss, w, h, mx, my);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Copy16<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h) where S : struct, IStore
    {
        while (true)
        {
            var v = Vector128.Create(s);
            if (S.Avg) v = Simd.Average(v, Vector128.Create((ReadOnlySpan<byte>)d));
            v.CopyTo(d);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Read8(ReadOnlySpan<byte> s) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Read4(ReadOnlySpan<byte> s) => Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(s)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Emit16<S>(Span<byte> d, Vector128<byte> v) where S : struct, IStore
    {
        if (S.Avg) v = Simd.Average(v, Vector128.Create((ReadOnlySpan<byte>)d));
        v.CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Emit8<S>(Span<byte> d, Vector128<byte> v, int w) where S : struct, IStore
    {
        if (w == 8)
        {
            if (S.Avg) v = Simd.Average(v, Read8(d));
            BinaryPrimitives.WriteUInt64LittleEndian(d, v.AsUInt64().ToScalar());
        }
        else
        {
            if (S.Avg) v = Simd.Average(v, Read4(d));
            BinaryPrimitives.WriteUInt32LittleEndian(d, v.AsUInt32().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Copy8<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h) where S : struct, IStore
    {
        if (!S.Avg && w == 8)
        {
            while (true)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(d, BinaryPrimitives.ReadUInt64LittleEndian(s));
                if (--h == 0) return;
                s = s.Slice(ss);
                d = d.Slice(ds);
            }
        }
        while (true)
        {
            Emit8<S>(d, w == 8 ? Read8(s) : Read4(s), w);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    /// <summary>a - 5b + 20c + 20d - 5e + f.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> TapS(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d, Vector256<short> e, Vector256<short> f)
    {
        var t = ((c + d) << 2) - (b + e);
        return t + (t << 2) + a + f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> TapS(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d, Vector128<short> e, Vector128<short> f)
    {
        var t = ((c + d) << 2) - (b + e);
        return t + (t << 2) + a + f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Ld16(ReadOnlySpan<byte> s) => Simd.Widen16(Vector128.Create(s));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Ld8(ReadOnlySpan<byte> s) => Simd.Widen8(Read8(s));

    /// <summary>The horizontal six tap filter for 16 samples; <paramref name="s"/> starts two samples to the left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> H16(ReadOnlySpan<byte> s)
    {
        if (!Avx2.IsSupported) return Vector256.Create(H8(s), H8(s.Slice(8)));
        // 21 samples: the second half holds those from 5 on
        var v = Vector256.Create(Vector128.Create(s), Vector128.Create(s.Slice(5)));
        var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11)),
            Vector256.Create((short)(1 | -5 << 8)).AsSByte());
        var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create((byte)2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13)),
            Vector256.Create((sbyte)20));
        var c = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create((byte)4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15)),
            Vector256.Create((short)(0xFB | 1 << 8)).AsSByte());
        return a + b + c;
    }

    /// <summary>The same for 8 samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> H8(ReadOnlySpan<byte> s)
    {
        if (!Ssse3.IsSupported) return TapS(Ld8(s), Ld8(s.Slice(1)), Ld8(s.Slice(2)), Ld8(s.Slice(3)), Ld8(s.Slice(4)), Ld8(s.Slice(5)));
        // 13 samples: the second half holds those from 5 on
        var v = Simd.Low64(Read8(s).AsInt32(), Read8(s.Slice(5)).AsInt32()).AsByte();
        var a = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, Vector128.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 11)), Vector128.Create((short)(1 | -5 << 8)).AsSByte());
        var b = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, Vector128.Create((byte)2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 11, 11, 12, 12, 13)), Vector128.Create((sbyte)20));
        var c = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, Vector128.Create((byte)4, 5, 5, 6, 6, 7, 7, 11, 11, 12, 12, 13, 13, 14, 14, 15)), Vector128.Create((short)(0xFB | 1 << 8)).AsSByte());
        return a + b + c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Narrow(Vector256<short> v) => Simd.PackUs(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Narrow(Vector128<short> v) => Simd.PackUs(v, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Round(Vector256<short> v) => Simd.PackUs((v + Vector256.Create((short)16)) >> 5);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Round(Vector128<short> v) => Narrow((v + Vector128.Create((short)16)) >> 5);

    /// <summary>(a - 5b + 20c + 512) >> 10 in 16 bits; the saturation cannot change the clipped result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Center16(Vector256<short> t0, Vector256<short> t1, Vector256<short> t2, Vector256<short> t3, Vector256<short> t4, Vector256<short> t5)
    {
        var a = t0 + t5;
        var b = t1 + t4;
        var c = t2 + t3;
        var v = Simd.AddSaturate(((a - b) >> 2) - b, c);
        v = ((v >> 2) + c + Vector256.Create((short)32)) >> 6;
        return Simd.PackUs(v);
    }

    /// <summary>(a - 5b + 20c + 512) >> 10 in 16 bits; the saturation cannot change the clipped result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Center8(Vector128<short> t0, Vector128<short> t1, Vector128<short> t2, Vector128<short> t3, Vector128<short> t4, Vector128<short> t5)
    {
        var a = t0 + t5;
        var b = t1 + t4;
        var c = t2 + t3;
        var v = Simd.AddSaturate(((a - b) >> 2) - b, c);
        v = ((v >> 2) + c + Vector128.Create((short)32)) >> 6;
        return Simd.PackUs(v, v);
    }

    private static void Luma16<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int mx, int my) where S : struct, IStore
    {
        var o = dst.AsSpan(d);
        if (my == 0)
        {
            if (mx == 0) Copy16<S>(o, ds, src.AsSpan(s), ss, h);
            else Horizontal16<S>(o, ds, src.AsSpan(s - 2), ss, h, mx == 2 ? 0 : 2 + (mx >> 1));
        }
        else if (mx == 0) Vertical16<S>(o, ds, src.AsSpan(s - 2 * ss), ss, h, my == 2 ? 0 : 2 + (my >> 1));
        else if (mx != 2 && my != 2) Diagonal16<S>(o, ds, src.AsSpan(s - 2 * ss + (mx >> 1)), src.AsSpan(s - 2 + (my == 3 ? ss : 0)), ss, h);
        else if (mx == 2) Centre16<S>(o, ds, src.AsSpan(s - 2 * ss - 2), ss, h, my == 2 ? 0 : 2 + (my >> 1));
        else CentreVertical16<S>(o, ds, src.AsSpan(s - 2 * ss - 2), ss, h, 2 + (mx >> 1));
    }

    /// <summary>Horizontal half samples; <paramref name="near"/> is the column of the full sample to average with, or 0.</summary>
    private static void Horizontal16<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, int near) where S : struct, IStore
    {
        while (true)
        {
            var v = Round(H16(s));
            if (near != 0) v = Simd.Average(v, Vector128.Create(s.Slice(near)));
            Emit16<S>(d, v);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    /// <summary>Vertical half samples; <paramref name="near"/> is the row of the full sample to average with (2 or 3), or 0.</summary>
    private static void Vertical16<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, int near) where S : struct, IStore
    {
        Vector256<short> r0 = Ld16(s), r1 = Ld16(s = s.Slice(ss)), r2 = Ld16(s = s.Slice(ss)), r3 = Ld16(s = s.Slice(ss)), r4 = Ld16(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var r5 = Ld16(s);
            var v = Round(TapS(r0, r1, r2, r3, r4, r5));
            if (near != 0) v = Simd.Average(v, Narrow(near == 2 ? r2 : r3));
            Emit16<S>(d, v);
            if (--h == 0) return;
            d = d.Slice(ds);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>The average of a vertical (from <paramref name="s"/>) and a horizontal (from <paramref name="hs"/>) half sample.</summary>
    private static void Diagonal16<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, ReadOnlySpan<byte> hs, int ss, int h) where S : struct, IStore
    {
        Vector256<short> r0 = Ld16(s), r1 = Ld16(s = s.Slice(ss)), r2 = Ld16(s = s.Slice(ss)), r3 = Ld16(s = s.Slice(ss)), r4 = Ld16(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var r5 = Ld16(s);
            Emit16<S>(d, Simd.Average(Round(TapS(r0, r1, r2, r3, r4, r5)), Round(H16(hs))));
            if (--h == 0) return;
            d = d.Slice(ds);
            hs = hs.Slice(ss);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>The centre sample; averaged with the horizontal half sample of row <paramref name="near"/> (2 or 3) unless that is 0.</summary>
    private static void Centre16<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, int near) where S : struct, IStore
    {
        Vector256<short> t0 = H16(s), t1 = H16(s = s.Slice(ss)), t2 = H16(s = s.Slice(ss)), t3 = H16(s = s.Slice(ss)), t4 = H16(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var t5 = H16(s);
            var v = Center16(t0, t1, t2, t3, t4, t5);
            if (near != 0) v = Simd.Average(v, Round(near == 2 ? t2 : t3));
            Emit16<S>(d, v);
            if (--h == 0) return;
            d = d.Slice(ds);
            t0 = t1;
            t1 = t2;
            t2 = t3;
            t3 = t4;
            t4 = t5;
        }
    }

    /// <summary>The centre sample averaged with the vertical half sample of column <paramref name="near"/> (2 or 3).</summary>
    private static void CentreVertical16<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, int near) where S : struct, IStore
    {
        Vector256<short> t0 = H16(s), r0 = Ld16(s.Slice(near)), t1 = H16(s = s.Slice(ss)), r1 = Ld16(s.Slice(near)), t2 = H16(s = s.Slice(ss)), r2 = Ld16(s.Slice(near));
        Vector256<short> t3 = H16(s = s.Slice(ss)), r3 = Ld16(s.Slice(near)), t4 = H16(s = s.Slice(ss)), r4 = Ld16(s.Slice(near));
        while (true)
        {
            s = s.Slice(ss);
            Vector256<short> t5 = H16(s), r5 = Ld16(s.Slice(near));
            Emit16<S>(d, Simd.Average(Center16(t0, t1, t2, t3, t4, t5), Round(TapS(r0, r1, r2, r3, r4, r5))));
            if (--h == 0) return;
            d = d.Slice(ds);
            (t0, t1, t2, t3, t4) = (t1, t2, t3, t4, t5);
            (r0, r1, r2, r3, r4) = (r1, r2, r3, r4, r5);
        }
    }

    private static void Luma8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        var o = dst.AsSpan(d);
        if (my == 0)
        {
            if (mx == 0) Copy8<S>(o, ds, src.AsSpan(s), ss, w, h);
            else Horizontal8<S>(o, ds, src.AsSpan(s - 2), ss, w, h, mx == 2 ? 0 : 2 + (mx >> 1));
        }
        else if (mx == 0) Vertical8<S>(o, ds, src.AsSpan(s - 2 * ss), ss, w, h, my == 2 ? 0 : 2 + (my >> 1));
        else if (mx != 2 && my != 2) Diagonal8<S>(o, ds, src.AsSpan(s - 2 * ss + (mx >> 1)), src.AsSpan(s - 2 + (my == 3 ? ss : 0)), ss, w, h);
        else if (mx == 2) Centre8<S>(o, ds, src.AsSpan(s - 2 * ss - 2), ss, w, h, my == 2 ? 0 : 2 + (my >> 1));
        else CentreVertical8<S>(o, ds, src.AsSpan(s - 2 * ss - 2), ss, w, h, 2 + (mx >> 1));
    }

    /// <summary>Horizontal half samples; <paramref name="near"/> is the column of the full sample to average with, or 0.</summary>
    private static void Horizontal8<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int near) where S : struct, IStore
    {
        while (true)
        {
            var v = Round(H8(s));
            if (near != 0) v = Simd.Average(v, Read8(s.Slice(near)));
            Emit8<S>(d, v, w);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    /// <summary>Vertical half samples; <paramref name="near"/> is the row of the full sample to average with (2 or 3), or 0.</summary>
    private static void Vertical8<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int near) where S : struct, IStore
    {
        Vector128<short> r0 = Ld8(s), r1 = Ld8(s = s.Slice(ss)), r2 = Ld8(s = s.Slice(ss)), r3 = Ld8(s = s.Slice(ss)), r4 = Ld8(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var r5 = Ld8(s);
            var v = Round(TapS(r0, r1, r2, r3, r4, r5));
            if (near != 0) v = Simd.Average(v, Narrow(near == 2 ? r2 : r3));
            Emit8<S>(d, v, w);
            if (--h == 0) return;
            d = d.Slice(ds);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>The average of a vertical (from <paramref name="s"/>) and a horizontal (from <paramref name="hs"/>) half sample.</summary>
    private static void Diagonal8<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, ReadOnlySpan<byte> hs, int ss, int w, int h) where S : struct, IStore
    {
        Vector128<short> r0 = Ld8(s), r1 = Ld8(s = s.Slice(ss)), r2 = Ld8(s = s.Slice(ss)), r3 = Ld8(s = s.Slice(ss)), r4 = Ld8(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var r5 = Ld8(s);
            Emit8<S>(d, Simd.Average(Round(TapS(r0, r1, r2, r3, r4, r5)), Round(H8(hs))), w);
            if (--h == 0) return;
            d = d.Slice(ds);
            hs = hs.Slice(ss);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>The centre sample; averaged with the horizontal half sample of row <paramref name="near"/> (2 or 3) unless that is 0.</summary>
    private static void Centre8<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int near) where S : struct, IStore
    {
        Vector128<short> t0 = H8(s), t1 = H8(s = s.Slice(ss)), t2 = H8(s = s.Slice(ss)), t3 = H8(s = s.Slice(ss)), t4 = H8(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var t5 = H8(s);
            var v = Center8(t0, t1, t2, t3, t4, t5);
            if (near != 0) v = Simd.Average(v, Round(near == 2 ? t2 : t3));
            Emit8<S>(d, v, w);
            if (--h == 0) return;
            d = d.Slice(ds);
            t0 = t1;
            t1 = t2;
            t2 = t3;
            t3 = t4;
            t4 = t5;
        }
    }

    /// <summary>The centre sample averaged with the vertical half sample of column <paramref name="near"/> (2 or 3).</summary>
    private static void CentreVertical8<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int near) where S : struct, IStore
    {
        Vector128<short> t0 = H8(s), r0 = Ld8(s.Slice(near)), t1 = H8(s = s.Slice(ss)), r1 = Ld8(s.Slice(near)), t2 = H8(s = s.Slice(ss)), r2 = Ld8(s.Slice(near));
        Vector128<short> t3 = H8(s = s.Slice(ss)), r3 = Ld8(s.Slice(near)), t4 = H8(s = s.Slice(ss)), r4 = Ld8(s.Slice(near));
        while (true)
        {
            s = s.Slice(ss);
            Vector128<short> t5 = H8(s), r5 = Ld8(s.Slice(near));
            Emit8<S>(d, Simd.Average(Center8(t0, t1, t2, t3, t4, t5), Round(TapS(r0, r1, r2, r3, r4, r5))), w);
            if (--h == 0) return;
            d = d.Slice(ds);
            (t0, t1, t2, t3, t4) = (t1, t2, t3, t4, t5);
            (r0, r1, r2, r3, r4) = (r1, r2, r3, r4, r5);
        }
    }

    // 32 bit arithmetic for samples deeper than 8 bits

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> TapI(Vector256<int> a, Vector256<int> b, Vector256<int> c, Vector256<int> d, Vector256<int> e, Vector256<int> f)
    {
        var t = ((c + d) << 2) - (b + e);
        return t + (t << 2) + a + f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> HI<P>(byte[] src, int s) where P : struct, IPixel =>
        TapI(P.Load8(src, s - 4), P.Load8(src, s - 2), P.Load8(src, s), P.Load8(src, s + 2), P.Load8(src, s + 4), P.Load8(src, s + 6));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> RoundI<P>(Vector256<int> v, int shift) where P : struct, IPixel =>
        Vector256.Clamp((v + Vector256.Create(1 << (shift - 1))) >> shift, Vector256<int>.Zero, Vector256.Create((1 << P.Depth) - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> AvgI(Vector256<int> a, Vector256<int> b) => (a + b + Vector256<int>.One) >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitI<P, S>(byte[] dst, int d, Vector256<int> v, int w) where P : struct, IPixel where S : struct, IStore
    {
        if (w >= 8)
        {
            if (S.Avg) v = AvgI(v, P.Load8(dst, d));
            P.Store8(dst, d, v);
        }
        else
        {
            var l = v.GetLower();
            if (S.Avg) l = (l + P.Load4(dst, d) + Vector128<int>.One) >> 1;
            P.Store4(dst, d, l);
        }
    }

    private static void LumaHigh<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my)
        where P : struct, IPixel where S : struct, IStore
    {
        if (my == 0)
        {
            for (; h > 0; h--, d += ds, s += ss)
            {
                var v = P.Load8(src, s);
                if (mx != 0)
                {
                    var t = RoundI<P>(HI<P>(src, s), 5);
                    v = mx == 1 ? AvgI(t, v) : mx == 2 ? t : AvgI(t, P.Load8(src, s + 2));
                }
                EmitI<P, S>(dst, d, v, w);
            }
            return;
        }
        if (mx == 0 || ((mx | my) & 1) != 0 && mx != 2 && my != 2)
        {
            int c = mx == 3 ? s + 2 : s, hs = my == 3 ? s + ss : s;
            Vector256<int> r0 = P.Load8(src, c - 2 * ss), r1 = P.Load8(src, c - ss), r2 = P.Load8(src, c), r3 = P.Load8(src, c + ss), r4 = P.Load8(src, c + 2 * ss);
            for (int y = 0; y < h; y++, d += ds, hs += ss)
            {
                var r5 = P.Load8(src, c + (y + 3) * ss);
                var v = RoundI<P>(TapI(r0, r1, r2, r3, r4, r5), 5);
                if (mx != 0) v = AvgI(v, RoundI<P>(HI<P>(src, hs), 5));
                else if (my == 1) v = AvgI(v, r2);
                else if (my == 3) v = AvgI(v, r3);
                EmitI<P, S>(dst, d, v, w);
                (r0, r1, r2, r3, r4) = (r1, r2, r3, r4, r5);
            }
            return;
        }
        Vector256<int> t0 = HI<P>(src, s - 2 * ss), t1 = HI<P>(src, s - ss), t2 = HI<P>(src, s), t3 = HI<P>(src, s + ss), t4 = HI<P>(src, s + 2 * ss);
        int vc = mx == 3 ? s + 2 : s;
        for (int y = 0; y < h; y++, d += ds, vc += ss)
        {
            var t5 = HI<P>(src, s + (y + 3) * ss);
            var v = RoundI<P>(TapI(t0, t1, t2, t3, t4, t5), 10);
            if (my == 1) v = AvgI(v, RoundI<P>(t2, 5));
            else if (my == 3) v = AvgI(v, RoundI<P>(t3, 5));
            else if (mx != 2)
                v = AvgI(v, RoundI<P>(TapI(P.Load8(src, vc - 2 * ss), P.Load8(src, vc - ss), P.Load8(src, vc), P.Load8(src, vc + ss), P.Load8(src, vc + 2 * ss), P.Load8(src, vc + 3 * ss)), 5));
            EmitI<P, S>(dst, d, v, w);
            (t0, t1, t2, t3, t4) = (t1, t2, t3, t4, t5);
        }
    }

    /// <summary>The same block of both chroma planes; above 8 bits only for up to 10 bits and a width of 4 or 8.</summary>
    public static void ChromaPair<P, S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int w, int h, int mx, int my)
        where P : struct, IPixel where S : struct, IStore
    {
        if (P.Size == 1) ChromaPair<S>(cb, cr, ds, sb, sr, ss, w, h, mx, my);
        else if (w == 8) ChromaPair10<S>(cb, cr, ds, sb, sr, ss, h, mx, my);
        else ChromaHalfPair10<S>(cb, cr, ds, sb, sr, ss, h, mx, my);
    }

    /// <summary>Bilinear chroma prediction of w (2, 4 or 8) by h samples; mx and my are eighth sample fractions.</summary>
    public static void Chroma<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my)
        where P : struct, IPixel where S : struct, IStore
    {
        if (P.Size == 1) Chroma8<S>(dst, d, ds, src, s, ss, w, h, mx, my);
        else if (P.Depth <= 10 && w >= 4) Chroma10<S>(dst, d, ds, src, s, ss, w, h, mx, my);
        else ChromaHigh<P, S>(dst, d, ds, src, s, ss, w, h, mx, my);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitC<S>(byte[] dst, int d, Vector128<byte> v, int w) where S : struct, IStore
    {
        if (w >= 4)
        {
            Emit8<S>(dst.AsSpan(d), v, w);
            return;
        }
        if (S.Avg) v = Simd.Average(v, Vector128.CreateScalar((ushort)(dst[d] | dst[d + 1] << 8)).AsByte());
        dst[d] = v.ToScalar();
        dst[d + 1] = v.GetElement(1);
    }

    private static void Chroma8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        Vector128<short> fx = Vector128.Create((short)mx), gx = Vector128.Create((short)(8 - mx)), fy = Vector128.Create((short)my), gy = Vector128.Create((short)(8 - my));
        int dx = mx != 0 ? 1 : 0, dy = my != 0 ? ss : 0;
        for (; h > 0; h--, d += ds, s += ss)
        {
            var a = Simd.Widen8(Simd.Load8(src, s)) * gx + Simd.Widen8(Simd.Load8(src, s + dx)) * fx;
            var b = Simd.Widen8(Simd.Load8(src, s + dy)) * gx + Simd.Widen8(Simd.Load8(src, s + dx + dy)) * fx;
            var v = (a * gy + b * fy + Vector128.Create((short)32)) >>> 6;
            EmitC<S>(dst, d, Simd.PackUs(v, v), w);
        }
    }

    /// <summary>The same block of both 8 bit chroma planes at once.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ChromaPair<S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        if (w == 8)
        {
            if ((mx | my) == 0)
            {
                Copy8<S>(cb, ds, sb, ss, 8, h);
                Copy8<S>(cr, ds, sr, ss, 8, h);
            }
            else ChromaPair8<S>(cb, cr, ds, sb, sr, ss, h, mx, my);
        }
        else if (w == 4 && (mx | my) == 0)
        {
            Copy4<S>(cb, ds, sb, ss, h);
            Copy4<S>(cr, ds, sr, ss, h);
        }
        else ChromaPair4<S>(cb, cr, ds, sb, sr, ss, w, h, mx, my);
    }

    private static void Copy4<S>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h) where S : struct, IStore
    {
        while (true)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(s);
            if (S.Avg)
            {
                // the rounded up average of each byte
                uint w = BinaryPrimitives.ReadUInt32LittleEndian(d);
                v = (v | w) - (((v ^ w) & 0xFEFEFEFEU) >> 1);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(d, v);
            if (--h == 0) return;
            d = d.Slice(ds);
            s = s.Slice(ss);
        }
    }

    /// <summary>
    /// A row of nine samples of each plane, as horizontally interpolated 16 bit values: Cb in the lower, Cr in the upper half. Loads 16.
    /// <paramref name="fx"/> has the weights of a sample and the next one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> PairRow8(ReadOnlySpan<byte> b, ReadOnlySpan<byte> r, Vector256<sbyte> fx)
    {
        Vector128<byte> b0 = Vector128.Create(b), r0 = Vector128.Create(r);
        if (Avx2.IsSupported)
            return Avx2.MultiplyAddAdjacent(Avx2.Shuffle(Vector256.Create(b0, r0), Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8)), fx);
        Vector256<short> v0 = Vector256.Create(Simd.Widen8(b0), Simd.Widen8(r0)), v1 = Vector256.Create(Simd.Widen8(Down1(b0)), Simd.Widen8(Down1(r0)));
        return v0 * (fx.AsInt16() & Vector256.Create((short)255)) + v1 * (fx.AsInt16() >>> 8);
    }

    /// <summary>Moves the bytes 1 to 8 down by one; the others are undefined.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Down1(Vector128<byte> v)
    {
        if (Sse2.IsSupported) return Sse2.ShiftRightLogical128BitLane(v, 1);
        ulong lo = v.AsUInt64().ToScalar(), hi = v.AsUInt64().GetElement(1);
        return Vector128.CreateScalar(lo >> 8 | hi << 56).AsByte();
    }

    private static void ChromaPair8<S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int h, int mx, int my) where S : struct, IStore
    {
        var fx = Vector256.Create((short)(8 - mx | mx << 8)).AsSByte();
        Vector256<short> fy = Vector256.Create((short)my), gy = Vector256.Create((short)(8 - my));
        var a = PairRow8(sb, sr, fx);
        while (true)
        {
            var v = a << 3;
            if (my != 0)
            {
                sb = sb.Slice(ss);
                sr = sr.Slice(ss);
                var b = PairRow8(sb, sr, fx);
                v = a * gy + b * fy;
                a = b;
            }
            v = (v + Vector256.Create((short)32)) >>> 6;
            var p = Simd.PackUs(v).AsUInt64();
            if (S.Avg)
                p = Simd.Average(p.AsByte(), Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(cb), BinaryPrimitives.ReadUInt64LittleEndian(cr)).AsByte()).AsUInt64();
            BinaryPrimitives.WriteUInt64LittleEndian(cb, p.ToScalar());
            BinaryPrimitives.WriteUInt64LittleEndian(cr, p.GetElement(1));
            if (--h == 0) return;
            if (my == 0)
            {
                sb = sb.Slice(ss);
                sr = sr.Slice(ss);
                a = PairRow8(sb, sr, fx);
            }
            cb = cb.Slice(ds);
            cr = cr.Slice(ds);
        }
    }

    /// <summary>A row of five samples of each plane: Cb in the lower, Cr in the upper half. Loads 8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> PairRow4(ReadOnlySpan<byte> b, ReadOnlySpan<byte> r, Vector128<sbyte> fx)
    {
        ulong b0 = BinaryPrimitives.ReadUInt64LittleEndian(b), r0 = BinaryPrimitives.ReadUInt64LittleEndian(r);
        if (Ssse3.IsSupported)
            return Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(Vector128.Create(b0, r0).AsByte(), Vector128.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 8, 9, 9, 10, 10, 11, 11, 12)), fx);
        var v0 = Simd.Widen8(Vector128.CreateScalar((uint)b0 | r0 << 32).AsByte());
        var v1 = Simd.Widen8(Vector128.CreateScalar((uint)(b0 >> 8) | r0 >> 8 << 32).AsByte());
        return v0 * (fx.AsInt16() & Vector128.Create((short)255)) + v1 * (fx.AsInt16() >>> 8);
    }

    private static void ChromaPair4<S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        var fx = Vector128.Create((short)(8 - mx | mx << 8)).AsSByte();
        Vector128<short> fy = Vector128.Create((short)my), gy = Vector128.Create((short)(8 - my));
        var a = PairRow4(sb, sr, fx);
        while (true)
        {
            var v = a << 3;
            if (my != 0)
            {
                sb = sb.Slice(ss);
                sr = sr.Slice(ss);
                var b = PairRow4(sb, sr, fx);
                v = a * gy + b * fy;
                a = b;
            }
            v = (v + Vector128.Create((short)32)) >>> 6;
            var p = Simd.PackUs(v, v);
            if (w == 4)
            {
                if (S.Avg) p = Simd.Average(p, Simd.ZipLow(Read4(cb).AsInt32(), Read4(cr).AsInt32()).AsByte());
                BinaryPrimitives.WriteUInt32LittleEndian(cb, p.AsUInt32().ToScalar());
                BinaryPrimitives.WriteUInt32LittleEndian(cr, p.AsUInt32().GetElement(1));
            }
            else
            {
                if (S.Avg)
                    p = Simd.Average(p, Vector128.Create(BinaryPrimitives.ReadUInt16LittleEndian(cb) | (ulong)BinaryPrimitives.ReadUInt16LittleEndian(cr) << 32, 0).AsByte());
                BinaryPrimitives.WriteUInt16LittleEndian(cb, p.AsUInt16().ToScalar());
                BinaryPrimitives.WriteUInt16LittleEndian(cr, p.AsUInt16().GetElement(2));
            }
            if (--h == 0) return;
            if (my == 0)
            {
                sb = sb.Slice(ss);
                sr = sr.Slice(ss);
                a = PairRow4(sb, sr, fx);
            }
            cb = cb.Slice(ds);
            cr = cr.Slice(ds);
        }
    }

    /// <summary>Up to 10 bits, where the sums of products fit into 16 unsigned bits; w is 4 or 8.</summary>
    private static void Chroma10<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        if ((mx | my) == 0)
        {
            for (; h > 0; h--, d += ds, s += ss) Emit<S>(dst, d, Simd.Load16(src, s).AsUInt16(), w);
            return;
        }
        Vector128<ushort> fx = Vector128.Create((ushort)mx), gx = Vector128.Create((ushort)(8 - mx));
        Vector128<ushort> fy = Vector128.Create((ushort)my), gy = Vector128.Create((ushort)(8 - my)), round = Vector128.Create((ushort)32);
        var a = Simd.Load16(src, s).AsUInt16() * gx;
        if (mx != 0) a += Simd.Load16(src, s + 2).AsUInt16() * fx;
        for (; h > 0; h--, d += ds)
        {
            s += ss;
            var b = a;
            if (my != 0)
            {
                b = Simd.Load16(src, s).AsUInt16() * gx;
                if (mx != 0) b += Simd.Load16(src, s + 2).AsUInt16() * fx;
                Emit<S>(dst, d, (a * gy + b * fy + round) >>> 6, w);
            }
            else
            {
                Emit<S>(dst, d, (a + Vector128.Create((ushort)4)) >>> 3, w);
                if (h > 1) b = Simd.Load16(src, s).AsUInt16() * gx + Simd.Load16(src, s + 2).AsUInt16() * fx;
            }
            a = b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Emit<T>(byte[] dst, int d, Vector128<ushort> v, int w) where T : struct, IStore
        {
            if (w == 8)
            {
                if (T.Avg) v = Average(v, Simd.Load16(dst, d).AsUInt16());
                Simd.Store16(dst, d, v.AsByte());
                return;
            }
            if (T.Avg) v = Average(v, Simd.Load8(dst, d).AsUInt16());
            Simd.Store8(dst, d, v.AsByte());
        }

        // no overflow with 10 bits
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<ushort> Average(Vector128<ushort> a, Vector128<ushort> b) => Words8.Average(a, b);
    }

    private static void ChromaHigh<P, S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my)
        where P : struct, IPixel where S : struct, IStore
    {
        int a = (8 - mx) * (8 - my), b = mx * (8 - my), c = (8 - mx) * my, e = mx * my, dx = mx != 0 ? 2 : 0, dy = my != 0 ? ss : 0;
        for (; h > 0; h--, d += ds, s += ss)
        {
            if (w == 2)
            {
                for (int x = 0; x < 4; x += 2)
                {
                    int v = (a * P.Get(src, s + x) + b * P.Get(src, s + x + dx) + c * P.Get(src, s + x + dy) + e * P.Get(src, s + x + dx + dy) + 32) >> 6;
                    P.Set(dst, d + x, S.Avg ? (P.Get(dst, d + x) + v + 1) >> 1 : v);
                }
                continue;
            }
            var r = (P.Load8(src, s) * a + P.Load8(src, s + dx) * b + P.Load8(src, s + dy) * c + P.Load8(src, s + dx + dy) * e + Vector256.Create(32)) >> 6;
            EmitI<P, S>(dst, d, r, w);
        }
    }
}
