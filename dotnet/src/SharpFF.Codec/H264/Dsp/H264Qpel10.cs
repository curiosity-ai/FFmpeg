// Port of libavcodec/h264qpel_template.c and h264chroma_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>
/// Interpolation of 9 and 10 bit samples in 16 bit lanes. Results of the six tap filter span less than 65536 values (-10230 to 42966), so
/// they are kept modulo 65536 and moved into the signed or unsigned range before they are shifted or multiplied.
/// </summary>
internal static partial class H264Qpel
{
    /// <summary>A row of 16 bit samples in a vector.</summary>
    private interface IWords<V> where V : struct
    {
        /// <summary>Size of a row in bytes.</summary>
        static abstract int Size { get; }
        static abstract V Load(ReadOnlySpan<byte> s);
        static abstract void Emit<S>(Span<byte> d, V v, int w) where S : struct, IStore;
        static abstract V Average(V a, V b);
        /// <summary>a - 5b + 20c + 20d - 5e + f.</summary>
        static abstract V Tap(V a, V b, V c, V d, V e, V f);
        /// <summary>A filter result divided by 32, rounded and clamped.</summary>
        static abstract V Round(V v, int max);
        /// <summary>The filter applied to filter results, divided by 1024, rounded and clamped.</summary>
        static abstract V Centre(V a, V b, V c, V d, V e, V f, int max);
    }

    private const int SignedBias = 16384, UnsignedBias = 320 * 32;

    private readonly struct Words16 : IWords<Vector256<ushort>>
    {
        public static int Size => 32;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<ushort> Load(ReadOnlySpan<byte> s) => Vector256.Create(s).AsUInt16();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Emit<S>(Span<byte> d, Vector256<ushort> v, int w) where S : struct, IStore
        {
            if (S.Avg) v = Average(v, Load(d));
            v.AsByte().CopyTo(d);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<ushort> Average(Vector256<ushort> a, Vector256<ushort> b) =>
            Avx2.IsSupported ? Avx2.Average(a, b) : (a + b + Vector256<ushort>.One) >>> 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<ushort> Tap(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> c, Vector256<ushort> d, Vector256<ushort> e, Vector256<ushort> f)
        {
            var t = ((c + d) << 2) - (b + e);
            return t + (t << 2) + a + f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<ushort> Round(Vector256<ushort> v, int max)
        {
            var t = ((v + Vector256.Create((ushort)(UnsignedBias + 16))) >>> 5).AsInt16() - Vector256.Create((short)(UnsignedBias >> 5));
            return Vector256.Min(Vector256.Max(t, Vector256<short>.Zero), Vector256.Create((short)max)).AsUInt16();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<ushort> Centre(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> c, Vector256<ushort> d, Vector256<ushort> e, Vector256<ushort> f, int max)
        {
            if (!Avx2.IsSupported)
                return Vector256.Create(Words8.Centre(a.GetLower(), b.GetLower(), c.GetLower(), d.GetLower(), e.GetLower(), f.GetLower(), max),
                    Words8.Centre(a.GetUpper(), b.GetUpper(), c.GetUpper(), d.GetUpper(), e.GetUpper(), f.GetUpper(), max));
            var bias = Vector256.Create((ushort)SignedBias);
            Vector256<short> a0 = (a - bias).AsInt16(), b0 = (b - bias).AsInt16(), c0 = (c - bias).AsInt16(), d0 = (d - bias).AsInt16(), e0 = (e - bias).AsInt16(), f0 = (f - bias).AsInt16();
            Vector256<short> outer = Vector256.Create(1 | -5 << 16).AsInt16(), inner = Vector256.Create((short)20);
            var round = Vector256.Create(SignedBias * 32 + 512);
            var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a0, b0), outer) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(c0, d0), inner) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(f0, e0), outer);
            var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a0, b0), outer) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(c0, d0), inner) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(f0, e0), outer);
            var v = Avx2.PackSignedSaturate((lo + round) >> 10, (hi + round) >> 10);
            return Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)max)).AsUInt16();
        }
    }

    /// <summary>Rows of 8 or 4 samples; always loads 8.</summary>
    private readonly struct Words8 : IWords<Vector128<ushort>>
    {
        public static int Size => 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ushort> Load(ReadOnlySpan<byte> s) => Vector128.Create(s).AsUInt16();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Emit<S>(Span<byte> d, Vector128<ushort> v, int w) where S : struct, IStore
        {
            if (w == 8)
            {
                if (S.Avg) v = Average(v, Load(d));
                v.AsByte().CopyTo(d);
                return;
            }
            if (S.Avg) v = Average(v, Read8(d).AsUInt16());
            BinaryPrimitives.WriteUInt64LittleEndian(d, v.AsUInt64().ToScalar());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ushort> Average(Vector128<ushort> a, Vector128<ushort> b) =>
            Sse2.IsSupported ? Sse2.Average(a, b) : (a + b + Vector128<ushort>.One) >>> 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ushort> Tap(Vector128<ushort> a, Vector128<ushort> b, Vector128<ushort> c, Vector128<ushort> d, Vector128<ushort> e, Vector128<ushort> f)
        {
            var t = ((c + d) << 2) - (b + e);
            return t + (t << 2) + a + f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ushort> Round(Vector128<ushort> v, int max)
        {
            var t = ((v + Vector128.Create((ushort)(UnsignedBias + 16))) >>> 5).AsInt16() - Vector128.Create((short)(UnsignedBias >> 5));
            return Vector128.Min(Vector128.Max(t, Vector128<short>.Zero), Vector128.Create((short)max)).AsUInt16();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<ushort> Centre(Vector128<ushort> a, Vector128<ushort> b, Vector128<ushort> c, Vector128<ushort> d, Vector128<ushort> e, Vector128<ushort> f, int max)
        {
            var bias = Vector128.Create((ushort)SignedBias);
            Vector128<short> a0 = (a - bias).AsInt16(), b0 = (b - bias).AsInt16(), c0 = (c - bias).AsInt16(), d0 = (d - bias).AsInt16(), e0 = (e - bias).AsInt16(), f0 = (f - bias).AsInt16();
            Vector128<short> outer = Vector128.Create(1 | -5 << 16).AsInt16(), inner = Vector128.Create((short)20);
            var round = Vector128.Create(SignedBias * 32 + 512);
            var lo = Simd.MulAddPairs(Simd.ZipLow(a0, b0), outer) + Simd.MulAddPairs(Simd.ZipLow(c0, d0), inner) + Simd.MulAddPairs(Simd.ZipLow(f0, e0), outer);
            var hi = Simd.MulAddPairs(Simd.ZipHigh(a0, b0), outer) + Simd.MulAddPairs(Simd.ZipHigh(c0, d0), inner) + Simd.MulAddPairs(Simd.ZipHigh(f0, e0), outer);
            var v = Simd.PackSs((lo + round) >> 10, (hi + round) >> 10);
            return Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)max)).AsUInt16();
        }
    }

    private static void Luma10<P, S, W, V>(byte[] dst, int d, int ds, byte[] src, int s, int ss, int w, int h, int mx, int my)
        where P : struct, IPixel where S : struct, IStore where W : struct, IWords<V> where V : struct
    {
        var o = dst.AsSpan(d);
        int max = (1 << P.Depth) - 1;
        if (my == 0)
        {
            if (mx == 0) Copy10<S, W, V>(o, ds, src.AsSpan(s), ss, w, h);
            else Horizontal10<S, W, V>(o, ds, src.AsSpan(s - 4), ss, w, h, mx == 2 ? 0 : 4 + (mx & 2), max);
        }
        else if (mx == 0) Vertical10<S, W, V>(o, ds, src.AsSpan(s - 2 * ss), ss, w, h, my == 2 ? 0 : 2 + (my >> 1), max);
        else if (mx != 2 && my != 2) Diagonal10<S, W, V>(o, ds, src.AsSpan(s - 2 * ss + (mx & 2)), src.AsSpan(s - 4 + (my == 3 ? ss : 0)), ss, w, h, max);
        else Centre10<S, W, V>(o, ds, src.AsSpan(s - 2 * ss - 4), ss, w, h, mx == 2 && my != 2 ? 2 + (my >> 1) : 0, mx != 2 ? 4 + (mx & 2) : 0, max);
    }

    /// <summary>The horizontal filter; <paramref name="s"/> starts two samples to the left.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V H10<W, V>(ReadOnlySpan<byte> s) where W : struct, IWords<V> where V : struct
    {
        s = s.Slice(0, W.Size + 10); // the only bounds check
        return W.Tap(W.Load(s), W.Load(s.Slice(2)), W.Load(s.Slice(4)), W.Load(s.Slice(6)), W.Load(s.Slice(8)), W.Load(s.Slice(10)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Copy10<S, W, V>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h) where S : struct, IStore where W : struct, IWords<V> where V : struct
    {
        while (true)
        {
            W.Emit<S>(d, W.Load(s), w);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    /// <summary>Horizontal half samples, averaged with the full samples at byte <paramref name="near"/> unless that is 0.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Horizontal10<S, W, V>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int near, int max)
        where S : struct, IStore where W : struct, IWords<V> where V : struct
    {
        while (true)
        {
            var v = W.Round(H10<W, V>(s), max);
            if (near != 0) v = W.Average(v, W.Load(s.Slice(near)));
            W.Emit<S>(d, v, w);
            if (--h == 0) return;
            s = s.Slice(ss);
            d = d.Slice(ds);
        }
    }

    /// <summary>Vertical half samples, averaged with the full samples of row <paramref name="near"/> (2 or 3) unless that is 0.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Vertical10<S, W, V>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int near, int max)
        where S : struct, IStore where W : struct, IWords<V> where V : struct
    {
        V r0 = W.Load(s), r1 = W.Load(s = s.Slice(ss)), r2 = W.Load(s = s.Slice(ss)), r3 = W.Load(s = s.Slice(ss)), r4 = W.Load(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var r5 = W.Load(s);
            var v = W.Round(W.Tap(r0, r1, r2, r3, r4, r5), max);
            if (near != 0) v = W.Average(v, near == 2 ? r2 : r3);
            W.Emit<S>(d, v, w);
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
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Diagonal10<S, W, V>(Span<byte> d, int ds, ReadOnlySpan<byte> s, ReadOnlySpan<byte> hs, int ss, int w, int h, int max)
        where S : struct, IStore where W : struct, IWords<V> where V : struct
    {
        V r0 = W.Load(s), r1 = W.Load(s = s.Slice(ss)), r2 = W.Load(s = s.Slice(ss)), r3 = W.Load(s = s.Slice(ss)), r4 = W.Load(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var r5 = W.Load(s);
            W.Emit<S>(d, W.Average(W.Round(W.Tap(r0, r1, r2, r3, r4, r5), max), W.Round(H10<W, V>(hs), max)), w);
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

    /// <summary>
    /// The centre sample, averaged with the horizontal half sample of <paramref name="row"/> (2 or 3) or the vertical one of the column at byte
    /// <paramref name="column"/> (4 or 6) if one of them is not 0.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Centre10<S, W, V>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int row, int column, int max)
        where S : struct, IStore where W : struct, IWords<V> where V : struct
    {
        if (column != 0)
        {
            CentreColumn10<S, W, V>(d, ds, s, ss, w, h, column, max);
            return;
        }
        V t0 = H10<W, V>(s), t1 = H10<W, V>(s = s.Slice(ss)), t2 = H10<W, V>(s = s.Slice(ss)), t3 = H10<W, V>(s = s.Slice(ss)), t4 = H10<W, V>(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            var t5 = H10<W, V>(s);
            var v = W.Centre(t0, t1, t2, t3, t4, t5, max);
            if (row != 0) v = W.Average(v, W.Round(row == 2 ? t2 : t3, max));
            W.Emit<S>(d, v, w);
            if (--h == 0) return;
            d = d.Slice(ds);
            t0 = t1;
            t1 = t2;
            t2 = t3;
            t3 = t4;
            t4 = t5;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CentreColumn10<S, W, V>(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int w, int h, int column, int max)
        where S : struct, IStore where W : struct, IWords<V> where V : struct
    {
        var c = s.Slice(column);
        V r0 = W.Load(c), r1 = W.Load(c = c.Slice(ss)), r2 = W.Load(c = c.Slice(ss)), r3 = W.Load(c = c.Slice(ss)), r4 = W.Load(c = c.Slice(ss));
        V t0 = H10<W, V>(s), t1 = H10<W, V>(s = s.Slice(ss)), t2 = H10<W, V>(s = s.Slice(ss)), t3 = H10<W, V>(s = s.Slice(ss)), t4 = H10<W, V>(s = s.Slice(ss));
        while (true)
        {
            s = s.Slice(ss);
            V t5 = H10<W, V>(s), r5 = W.Load(s.Slice(column));
            W.Emit<S>(d, W.Average(W.Centre(t0, t1, t2, t3, t4, t5, max), W.Round(W.Tap(r0, r1, r2, r3, r4, r5), max)), w);
            if (--h == 0) return;
            d = d.Slice(ds);
            t0 = t1;
            t1 = t2;
            t2 = t3;
            t3 = t4;
            t4 = t5;
            r0 = r1;
            r1 = r2;
            r2 = r3;
            r3 = r4;
            r4 = r5;
        }
    }

    /// <summary>Eight samples of each chroma plane: Cb in the lower, Cr in the upper half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Pair10(ReadOnlySpan<byte> b, ReadOnlySpan<byte> r) => Vector256.Create(Vector128.Create(b), Vector128.Create(r)).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitPair10<S>(Span<byte> cb, Span<byte> cr, Vector256<ushort> v) where S : struct, IStore
    {
        if (S.Avg) v = Words16.Average(v, Pair10(cb, cr));
        v.GetLower().AsByte().CopyTo(cb);
        v.GetUpper().AsByte().CopyTo(cr);
    }

    /// <summary>Blocks 8 samples wide of both chroma planes; the sums of products of 10 bit samples fit into 16 unsigned bits.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ChromaPair10<S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int h, int mx, int my) where S : struct, IStore
    {
        if (my == 0)
        {
            if (mx == 0) ChromaPairCopy10<S>(cb, cr, ds, sb, sr, ss, h);
            else ChromaPairLine10<S>(cb, cr, ds, sb, sr, sb.Slice(2), sr.Slice(2), ss, h, mx);
            return;
        }
        if (mx == 0)
        {
            ChromaPairLine10<S>(cb, cr, ds, sb, sr, sb.Slice(ss), sr.Slice(ss), ss, h, my);
            return;
        }
        Vector256<ushort> fx = Vector256.Create((ushort)mx), gx = Vector256.Create((ushort)(8 - mx)), fy = Vector256.Create((ushort)my), gy = Vector256.Create((ushort)(8 - my));
        var round = Vector256.Create((ushort)32);
        var a = Pair10(sb, sr) * gx + Pair10(sb.Slice(2), sr.Slice(2)) * fx;
        while (true)
        {
            sb = sb.Slice(ss);
            sr = sr.Slice(ss);
            var b = Pair10(sb, sr) * gx + Pair10(sb.Slice(2), sr.Slice(2)) * fx;
            EmitPair10<S>(cb, cr, (a * gy + b * fy + round) >>> 6);
            if (--h == 0) return;
            a = b;
            cb = cb.Slice(ds);
            cr = cr.Slice(ds);
        }
    }

    /// <summary>Interpolation in one direction: (a * (8 - f) + b * f + 4) >> 3.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ChromaPairLine10<S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> ab, ReadOnlySpan<byte> ar, ReadOnlySpan<byte> bb, ReadOnlySpan<byte> br, int ss, int h, int f) where S : struct, IStore
    {
        Vector256<ushort> vf = Vector256.Create((ushort)f), round = Vector256.Create((ushort)4);
        while (true)
        {
            var a = Pair10(ab, ar);
            EmitPair10<S>(cb, cr, ((a << 3) + (Pair10(bb, br) - a) * vf + round) >>> 3);
            if (--h == 0) return;
            ab = ab.Slice(ss);
            ar = ar.Slice(ss);
            bb = bb.Slice(ss);
            br = br.Slice(ss);
            cb = cb.Slice(ds);
            cr = cr.Slice(ds);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ChromaPairCopy10<S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int h) where S : struct, IStore
    {
        while (true)
        {
            Words8.Emit<S>(cb, Words8.Load(sb), 8);
            Words8.Emit<S>(cr, Words8.Load(sr), 8);
            if (--h == 0) return;
            sb = sb.Slice(ss);
            sr = sr.Slice(ss);
            cb = cb.Slice(ds);
            cr = cr.Slice(ds);
        }
    }

    /// <summary>Four samples of each chroma plane: Cb in the lower, Cr in the upper half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> HalfPair10(ReadOnlySpan<byte> b, ReadOnlySpan<byte> r) =>
        Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(b), BinaryPrimitives.ReadUInt64LittleEndian(r)).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitHalfPair10<S>(Span<byte> cb, Span<byte> cr, Vector128<ushort> v) where S : struct, IStore
    {
        if (S.Avg) v = Words8.Average(v, HalfPair10(cb, cr));
        BinaryPrimitives.WriteUInt64LittleEndian(cb, v.AsUInt64().ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(cr, v.AsUInt64().GetElement(1));
    }

    /// <summary>Blocks 4 samples wide of both chroma planes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ChromaHalfPair10<S>(Span<byte> cb, Span<byte> cr, int ds, ReadOnlySpan<byte> sb, ReadOnlySpan<byte> sr, int ss, int h, int mx, int my) where S : struct, IStore
    {
        if ((mx | my) == 0)
        {
            while (true)
            {
                EmitHalfPair10<S>(cb, cr, HalfPair10(sb, sr));
                if (--h == 0) return;
                sb = sb.Slice(ss);
                sr = sr.Slice(ss);
                cb = cb.Slice(ds);
                cr = cr.Slice(ds);
            }
        }
        // next is the distance of the other sample if only one direction is interpolated
        int next = my == 0 ? 2 : ss, f = my == 0 ? mx : my;
        Vector128<ushort> fx = Vector128.Create((ushort)mx), vf = Vector128.Create((ushort)f);
        if (mx == 0 || my == 0)
        {
            while (true)
            {
                var p = HalfPair10(sb, sr);
                EmitHalfPair10<S>(cb, cr, ((p << 3) + (HalfPair10(sb.Slice(next), sr.Slice(next)) - p) * vf + Vector128.Create((ushort)4)) >>> 3);
                if (--h == 0) return;
                sb = sb.Slice(ss);
                sr = sr.Slice(ss);
                cb = cb.Slice(ds);
                cr = cr.Slice(ds);
            }
        }
        Vector128<ushort> gx = Vector128.Create((ushort)(8 - mx)), gy = Vector128.Create((ushort)(8 - my));
        var a = HalfPair10(sb, sr) * gx + HalfPair10(sb.Slice(2), sr.Slice(2)) * fx;
        while (true)
        {
            sb = sb.Slice(ss);
            sr = sr.Slice(ss);
            var b = HalfPair10(sb, sr) * gx + HalfPair10(sb.Slice(2), sr.Slice(2)) * fx;
            EmitHalfPair10<S>(cb, cr, (a * gy + b * vf + Vector128.Create((ushort)32)) >>> 6);
            if (--h == 0) return;
            a = b;
            cb = cb.Slice(ds);
            cr = cr.Slice(ds);
        }
    }
}
