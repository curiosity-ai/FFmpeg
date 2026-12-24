// Port of libavcodec/h264qpel_template.c and h264chroma_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

/// <summary>Quarter sample luma and eighth sample chroma interpolation. Offsets and strides are in bytes.</summary>
internal static class H264Qpel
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
        for (int x = 0; x < w; x += 8) LumaHigh<P, S>(dst, d + x * P.Size, ds, src, s + x * P.Size, ss, w, h, mx, my);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Emit16<S>(byte[] dst, int d, Vector128<byte> v) where S : struct, IStore
    {
        if (S.Avg) v = Simd.Average(v, Simd.Load16(dst, d));
        Simd.Store16(dst, d, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Emit8<S>(byte[] dst, int d, Vector128<byte> v, int w) where S : struct, IStore
    {
        if (w == 8)
        {
            if (S.Avg) v = Simd.Average(v, Simd.Load8(dst, d));
            Simd.Store8(dst, d, v);
        }
        else
        {
            if (S.Avg) v = Simd.Average(v, Simd.Load4(dst, d));
            Simd.Store4(dst, d, v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> TapS(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d, Vector256<short> e, Vector256<short> f)
    {
        var t = ((c + d) << 2) - (b + e);
        return t + (t << 2) + a + f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> H16(byte[] src, int s) =>
        TapS(Ld16(src, s - 2), Ld16(src, s - 1), Ld16(src, s), Ld16(src, s + 1), Ld16(src, s + 2), Ld16(src, s + 3));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Ld16(byte[] src, int s) => Simd.Widen16(Simd.Load16(src, s));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> Round(Vector256<short> v)
    {
        v = (v + Vector256.Create((short)16)) >> 5;
        return Simd.PackUs(v);
    }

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

    private static void Luma16<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int mx, int my) where S : struct, IStore
    {
        if (my == 0)
        {
            if (mx == 0)
                for (; h > 0; h--, d += ds, s += ss) Emit16<S>(dst, d, Simd.Load16(src, s));
            else if (mx == 2)
                for (; h > 0; h--, d += ds, s += ss) Emit16<S>(dst, d, Round(H16(src, s)));
            else
            {
                int c = mx >> 1;
                for (; h > 0; h--, d += ds, s += ss) Emit16<S>(dst, d, Simd.Average(Round(H16(src, s)), Simd.Load16(src, s + c)));
            }
        }
        else if (mx == 0) Vert16<S>(dst, d, ds, src, s, ss, h, my);
        else if (mx != 2 && my != 2) Diag16<S>(dst, d, ds, src, s, ss, h, mx, my);
        else Mid16<S>(dst, d, ds, src, s, ss, h, mx, my);
    }

    private static void Vert16<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int my) where S : struct, IStore
    {
        Vector256<short> r0 = Ld16(src, s - 2 * ss), r1 = Ld16(src, s - ss), r2 = Ld16(src, s), r3 = Ld16(src, s + ss), r4 = Ld16(src, s + 2 * ss);
        int a = my == 3 ? s + ss : s;
        s += 3 * ss;
        for (; h > 0; h--, d += ds, s += ss, a += ss)
        {
            var r5 = Ld16(src, s);
            var v = Round(TapS(r0, r1, r2, r3, r4, r5));
            if (my != 2) v = Simd.Average(v, Simd.Load16(src, a));
            Emit16<S>(dst, d, v);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    private static void Diag16<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int mx, int my) where S : struct, IStore
    {
        int hs = my == 3 ? s + ss : s;
        s += mx >> 1;
        Vector256<short> r0 = Ld16(src, s - 2 * ss), r1 = Ld16(src, s - ss), r2 = Ld16(src, s), r3 = Ld16(src, s + ss), r4 = Ld16(src, s + 2 * ss);
        s += 3 * ss;
        for (; h > 0; h--, d += ds, s += ss, hs += ss)
        {
            var r5 = Ld16(src, s);
            Emit16<S>(dst, d, Simd.Average(Round(TapS(r0, r1, r2, r3, r4, r5)), Round(H16(src, hs))));
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>The positions that need the centre sample j: both fractions two, or one of them.</summary>
    private static void Mid16<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int h, int mx, int my) where S : struct, IStore
    {
        Vector256<short> t0 = H16(src, s - 2 * ss), t1 = H16(src, s - ss), t2 = H16(src, s), t3 = H16(src, s + ss), t4 = H16(src, s + 2 * ss);
        int c = s + (mx >> 1);
        s += 3 * ss;
        for (; h > 0; h--, d += ds, s += ss, c += ss)
        {
            var t5 = H16(src, s);
            var v = Center16(t0, t1, t2, t3, t4, t5);
            if (my == 1) v = Simd.Average(v, Round(t2));
            else if (my == 3) v = Simd.Average(v, Round(t3));
            else if (mx != 2) v = Simd.Average(v, Round(TapS(Ld16(src, c - 2 * ss), Ld16(src, c - ss), Ld16(src, c), Ld16(src, c + ss), Ld16(src, c + 2 * ss), Ld16(src, c + 3 * ss))));
            Emit16<S>(dst, d, v);
            t0 = t1;
            t1 = t2;
            t2 = t3;
            t3 = t4;
            t4 = t5;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> TapS(Vector128<short> a, Vector128<short> b, Vector128<short> c, Vector128<short> d, Vector128<short> e, Vector128<short> f)
    {
        var t = ((c + d) << 2) - (b + e);
        return t + (t << 2) + a + f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> H8(byte[] src, int s) =>
        TapS(Ld8(src, s - 2), Ld8(src, s - 1), Ld8(src, s), Ld8(src, s + 1), Ld8(src, s + 2), Ld8(src, s + 3));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Ld8(byte[] src, int s) => Simd.Widen8(Simd.Load8(src, s));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Round(Vector128<short> v)
    {
        v = (v + Vector128.Create((short)16)) >> 5;
        return Simd.PackUs(v, v);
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

    private static void Luma8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        if (my == 0)
        {
            if (mx == 0)
                for (; h > 0; h--, d += ds, s += ss) Emit8<S>(dst, d, Simd.Load8(src, s), w);
            else if (mx == 2)
                for (; h > 0; h--, d += ds, s += ss) Emit8<S>(dst, d, Round(H8(src, s)), w);
            else
            {
                int c = mx >> 1;
                for (; h > 0; h--, d += ds, s += ss) Emit8<S>(dst, d, Simd.Average(Round(H8(src, s)), Simd.Load8(src, s + c)), w);
            }
        }
        else if (mx == 0) Vert8<S>(dst, d, ds, src, s, ss, w, h, my);
        else if (mx != 2 && my != 2) Diag8<S>(dst, d, ds, src, s, ss, w, h, mx, my);
        else Mid8<S>(dst, d, ds, src, s, ss, w, h, mx, my);
    }

    private static void Vert8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int my) where S : struct, IStore
    {
        Vector128<short> r0 = Ld8(src, s - 2 * ss), r1 = Ld8(src, s - ss), r2 = Ld8(src, s), r3 = Ld8(src, s + ss), r4 = Ld8(src, s + 2 * ss);
        int a = my == 3 ? s + ss : s;
        s += 3 * ss;
        for (; h > 0; h--, d += ds, s += ss, a += ss)
        {
            var r5 = Ld8(src, s);
            var v = Round(TapS(r0, r1, r2, r3, r4, r5));
            if (my != 2) v = Simd.Average(v, Simd.Load8(src, a));
            Emit8<S>(dst, d, v, w);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    private static void Diag8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        int hs = my == 3 ? s + ss : s;
        s += mx >> 1;
        Vector128<short> r0 = Ld8(src, s - 2 * ss), r1 = Ld8(src, s - ss), r2 = Ld8(src, s), r3 = Ld8(src, s + ss), r4 = Ld8(src, s + 2 * ss);
        s += 3 * ss;
        for (; h > 0; h--, d += ds, s += ss, hs += ss)
        {
            var r5 = Ld8(src, s);
            Emit8<S>(dst, d, Simd.Average(Round(TapS(r0, r1, r2, r3, r4, r5)), Round(H8(src, hs))), w);
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>The positions that need the centre sample j: both fractions two, or one of them.</summary>
    private static void Mid8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        Vector128<short> t0 = H8(src, s - 2 * ss), t1 = H8(src, s - ss), t2 = H8(src, s), t3 = H8(src, s + ss), t4 = H8(src, s + 2 * ss);
        int c = s + (mx >> 1);
        s += 3 * ss;
        for (; h > 0; h--, d += ds, s += ss, c += ss)
        {
            var t5 = H8(src, s);
            var v = Center8(t0, t1, t2, t3, t4, t5);
            if (my == 1) v = Simd.Average(v, Round(t2));
            else if (my == 3) v = Simd.Average(v, Round(t3));
            else if (mx != 2) v = Simd.Average(v, Round(TapS(Ld8(src, c - 2 * ss), Ld8(src, c - ss), Ld8(src, c), Ld8(src, c + ss), Ld8(src, c + 2 * ss), Ld8(src, c + 3 * ss))));
            Emit8<S>(dst, d, v, w);
            t0 = t1;
            t1 = t2;
            t2 = t3;
            t3 = t4;
            t4 = t5;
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
            Emit8<S>(dst, d, v, w);
            return;
        }
        if (S.Avg) v = Simd.Average(v, Vector128.CreateScalar((ushort)(dst[d] | dst[d + 1] << 8)).AsByte());
        dst[d] = v.ToScalar();
        dst[d + 1] = v.GetElement(1);
    }

    private static void Chroma8<S>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my) where S : struct, IStore
    {
        if ((mx | my) == 0)
        {
            for (; h > 0; h--, d += ds, s += ss) EmitC<S>(dst, d, Simd.Load8(src, s), w);
            return;
        }
        var fx = Vector128.Create((short)mx);
        var gx = Vector128.Create((short)(8 - mx));
        var round = Vector128.Create((short)32);
        if (my == 0)
        {
            for (; h > 0; h--, d += ds, s += ss)
            {
                var v = ((Simd.Widen8(Simd.Load8(src, s)) * gx + Simd.Widen8(Simd.Load8(src, s + 1)) * fx) + Vector128.Create((short)4)) >>> 3;
                EmitC<S>(dst, d, Simd.PackUs(v, v), w);
            }
            return;
        }
        var fy = Vector128.Create((short)my);
        var gy = Vector128.Create((short)(8 - my));
        var a = Simd.Widen8(Simd.Load8(src, s)) * gx;
        if (mx != 0) a += Simd.Widen8(Simd.Load8(src, s + 1)) * fx;
        for (; h > 0; h--, d += ds)
        {
            s += ss;
            var b = Simd.Widen8(Simd.Load8(src, s)) * gx;
            if (mx != 0) b += Simd.Widen8(Simd.Load8(src, s + 1)) * fx;
            var v = (a * gy + b * fy + round) >>> 6;
            EmitC<S>(dst, d, Simd.PackUs(v, v), w);
            a = b;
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
        static Vector128<ushort> Average(Vector128<ushort> a, Vector128<ushort> b) => (a + b + Vector128<ushort>.One) >>> 1;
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
