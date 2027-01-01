// Port of libavcodec/vp3dsp.c and libavcodec/x86/vp3dsp.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

/// <summary>VP3/Theora kernels. The arithmetic of the IDCT saturates at 16 bits like the SSE2 code of the reference.</summary>
internal static class Vp3Dsp
{
    /// <summary>The high half of a * m / 65536; factors above 32767 are given minus 65536 and need the input added.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Mul(Vector128<short> a, short m)
    {
        Vector128<short> r;
        if (Sse2.IsSupported) r = Sse2.MultiplyHigh(a, Vector128.Create(m));
        else
        {
            var k = Vector128.Create((int)m);
            r = Vector128.Narrow(Vector128.WidenLower(a) * k >> 16, Vector128.WidenUpper(a) * k >> 16);
        }
        return m < 0 ? r + a : r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> Add(Vector128<short> a, Vector128<short> b) => Vector128.AddSaturate(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector128<short> Sub(Vector128<short> a, Vector128<short> b) => Vector128.SubtractSaturate(a, b);

    /// <summary>(a, b) = (a + b, a - b), rounded with <paramref name="round"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(ref Vector128<short> a, ref Vector128<short> b, Vector128<short> round)
    {
        var d = Add(Sub(a, b), round);
        a = Add(Add(b, b), d);
        b = d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Butterfly(ref Vector128<short> a, ref Vector128<short> b)
    {
        var d = Sub(a, b);
        a = Add(Add(b, b), d);
        b = d;
    }

    /// <summary>One dimension; the rows pass rounds its results.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector128<short> i0, ref Vector128<short> i1, ref Vector128<short> i2, ref Vector128<short> i3,
        ref Vector128<short> i4, ref Vector128<short> i5, ref Vector128<short> i6, ref Vector128<short> i7, bool rounded)
    {
        const short c1 = unchecked((short)64277), c2 = unchecked((short)60547), c3 = unchecked((short)54491), c4 = unchecked((short)46341);
        const short c5 = unchecked((short)36410), c6 = 25080, c7 = 12785;
        var a = Add(Mul(i1, c1), Mul(i7, c7));
        var b = Sub(Mul(i1, c7), Mul(i7, c1));
        var c = Add(Mul(i3, c3), Mul(i5, c5));
        var d = Sub(Mul(i5, c3), Mul(i3, c5));
        Butterfly(ref a, ref c); // a = C., c = A - C
        Butterfly(ref b, ref d); // b = D., d = B - D
        var ad = Mul(c, c4);
        var bd = Mul(d, c4);
        var g = Add(Mul(i2, c2), Mul(i6, c6));
        var h = Sub(Mul(i2, c6), Mul(i6, c2));
        var dif = Sub(i0, i4);
        var e = Mul(Add(Add(i4, i4), dif), c4);
        var f = Mul(dif, c4);
        var bdd = Sub(bd, h);
        var hd = Add(Add(h, h), bdd);
        var fd = Sub(f, ad);
        var add = Add(Add(ad, ad), fd);
        var ed = Sub(e, g);
        var gd = Add(Add(g, g), ed);
        if (rounded)
        {
            var round = Vector128.Create((short)8);
            Butterfly(ref gd, ref a, round);
            Butterfly(ref add, ref hd, round);
            Butterfly(ref ed, ref b, round);
            Butterfly(ref fd, ref bdd, round);
        }
        else
        {
            Butterfly(ref gd, ref a);
            Butterfly(ref add, ref hd);
            Butterfly(ref ed, ref b);
            Butterfly(ref fd, ref bdd);
        }
        (i0, i7, i1, i2, i3, i4, i5, i6) = (gd, a, add, hd, ed, b, fd, bdd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3,
        ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7)
    {
        Vector128<short> a0 = Simd.ZipLow(r0, r4), a1 = Simd.ZipHigh(r0, r4), a2 = Simd.ZipLow(r1, r5), a3 = Simd.ZipHigh(r1, r5);
        Vector128<short> a4 = Simd.ZipLow(r2, r6), a5 = Simd.ZipHigh(r2, r6), a6 = Simd.ZipLow(r3, r7), a7 = Simd.ZipHigh(r3, r7);
        Vector128<short> b0 = Simd.ZipLow(a0, a4), b1 = Simd.ZipHigh(a0, a4), b2 = Simd.ZipLow(a1, a5), b3 = Simd.ZipHigh(a1, a5);
        Vector128<short> b4 = Simd.ZipLow(a2, a6), b5 = Simd.ZipHigh(a2, a6), b6 = Simd.ZipLow(a3, a7), b7 = Simd.ZipHigh(a3, a7);
        (r0, r1, r2, r3) = (Simd.ZipLow(b0, b4), Simd.ZipHigh(b0, b4), Simd.ZipLow(b1, b5), Simd.ZipHigh(b1, b5));
        (r4, r5, r6, r7) = (Simd.ZipLow(b2, b6), Simd.ZipHigh(b2, b6), Simd.ZipLow(b3, b7), Simd.ZipHigh(b3, b7));
    }

    /// <summary>Inverse transform of a block with transposed coefficients, which is cleared; put or add to the picture.</summary>
    public static void Idct(byte[] dst, int o, int stride, Span<short> block, bool add)
    {
        var s = block[..64];
        Vector128<short> r0 = Vector128.Create(s), r1 = Vector128.Create(s[8..]), r2 = Vector128.Create(s[16..]), r3 = Vector128.Create(s[24..]);
        Vector128<short> r4 = Vector128.Create(s[32..]), r5 = Vector128.Create(s[40..]), r6 = Vector128.Create(s[48..]), r7 = Vector128.Create(s[56..]);
        Simd.ClearBlock(s);
        Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, false);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, true);
        int two = 2 * stride; // negative for pictures stored upside down
        if (add)
        {
            AddRows(dst, o, stride, r0, r1);
            AddRows(dst, o += two, stride, r2, r3);
            AddRows(dst, o += two, stride, r4, r5);
            AddRows(dst, o + two, stride, r6, r7);
            return;
        }
        PutRows(dst, o, stride, r0, r1);
        PutRows(dst, o += two, stride, r2, r3);
        PutRows(dst, o += two, stride, r4, r5);
        PutRows(dst, o + two, stride, r6, r7);
    }

    /// <summary>ff_vp3dsp_idct10_put and _add: reads the first four coefficients of the first four rows only. C has no SIMD version of it, so large
    /// coefficients of damaged streams wrap at 16 bits between the passes instead of saturating.</summary>
    public static void Idct10(byte[] dst, int o, int stride, Span<short> block, bool add)
    {
        var s = block[..64];
        var mask = Vector128.Create(-1, -1, -1, -1, 0, 0, 0, 0);
        Vector128<short> r0 = Vector128.Create(s) & mask, r1 = Vector128.Create(s[8..]) & mask, r2 = Vector128.Create(s[16..]) & mask, r3 = Vector128.Create(s[24..]) & mask;
        var large = Vector128.Max(Vector128.Max(Vector128.Max(r0, r1), Vector128.Max(r2, r3)), ~Vector128.Min(Vector128.Min(r0, r1), Vector128.Min(r2, r3)));
        if (Vector128.GreaterThanAny(large, Vector128.Create((short)1023)))
        {
            Idct10Wide(dst, o, stride, s, add);
            return;
        }
        r0.CopyTo(s);
        r1.CopyTo(s[8..]);
        r2.CopyTo(s[16..]);
        r3.CopyTo(s[24..]);
        Idct(dst, o, stride, s, add);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Idct10Wide(byte[] dst, int o, int stride, Span<short> s, bool add)
    {
        Span<int> v = stackalloc int[8];
        for (int i = 0; i < 4; i++)
        {
            Pass10(s[i], s[8 + i], s[16 + i], s[24 + i], 0, v);
            for (int k = 0; k < 8; k++) s[8 * k + i] = (short)v[k];
        }
        for (int i = 0; i < 8; i++)
        {
            Pass10(s[8 * i], s[8 * i + 1], s[8 * i + 2], s[8 * i + 3], 8, v);
            for (int k = 0; k < 8; k++)
            {
                ref byte d = ref dst[o + k * stride + i];
                d = (byte)Math.Clamp((add ? d : 128) + (v[k] >> 4), 0, 255);
            }
        }
        s.Clear();
    }

    private static void Pass10(int i0, int i1, int i2, int i3, int round, Span<int> v)
    {
        static int M(int m, int x) => m * x >> 16;
        int a = M(64277, i1), b = M(12785, i1), c = M(54491, i3), d = -M(36410, i3);
        int ad = M(46341, a - c), bd = M(46341, b - d), e = M(46341, i0) + round, g = M(60547, i2), h = M(25080, i2);
        (c, d) = (a + c, b + d);
        (v[0], v[7]) = (e + g + c, e + g - c);
        (v[1], v[2]) = (e + ad + bd + h, e + ad - bd - h);
        (v[3], v[4]) = (e - g + d, e - g - d);
        (v[5], v[6]) = (e - ad + bd - h, e - ad - bd + h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddRows(byte[] d, int o, int stride, Vector128<short> v0, Vector128<short> v1)
    {
        Put(d, o, stride, Add(Simd.Widen8(Simd.Load8(d, o)), v0 >> 4), Add(Simd.Widen8(Simd.Load8(d, o + stride)), v1 >> 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutRows(byte[] d, int o, int stride, Vector128<short> v0, Vector128<short> v1)
    {
        var half = Vector128.Create((short)128);
        Put(d, o, stride, (v0 >> 4) + half, (v1 >> 4) + half);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(byte[] d, int o, int stride, Vector128<short> v0, Vector128<short> v1)
    {
        var r = Simd.PackUs(v0, v1).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(o, 8), r.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(o + stride, 8), r.GetElement(1));
    }

    public static void DcAdd(byte[] dst, int o, int stride, int dc)
    {
        var v = Vector128.Create((short)((dc + 15) >> 5));
        for (int i = 0; i < 8; i++, o += stride)
        {
            var r = Simd.Widen8(Simd.Load8(dst, o)) + v;
            Simd.Store8(dst, o, Simd.PackUs(r, r));
        }
    }

    public static void Copy8(byte[] dst, int d, int ds, byte[] src, int s, int ss)
    {
        for (int i = 0; i < 8; i++, d += ds, s += ss) Simd.Store8(dst, d, Simd.Load8(src, s));
    }

    /// <summary>Average of two 8x8 blocks, rounded down.</summary>
    public static void Average8(byte[] dst, int d, int ds, byte[] src, int s1, int s2, int ss)
    {
        for (int i = 0; i < 8; i++, d += ds, s1 += ss, s2 += ss) Simd.Store8(dst, d, ~Simd.Average(~Simd.Load8(src, s1), ~Simd.Load8(src, s2)));
    }

    /// <summary>The correction of the two samples at an edge: grows up to the limit, then falls to zero at twice the limit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Filter(Vector128<short> a, ref Vector128<short> b, ref Vector128<short> c, Vector128<short> d, int limit)
    {
        var t = c - b;
        var f = (a - d + t + t + t + Vector128.Create((short)4)) >> 3;
        var abs = Vector128.Abs(f);
        var sign = f >> 15;
        var r = Vector128.Min(abs, Vector128.Max(Vector128.Create((short)(2 * limit)) - abs, Vector128<short>.Zero));
        r = (r ^ sign) - sign;
        b += r;
        c -= r;
    }

    /// <summary>Filters the edge above o (8 columns).</summary>
    public static void FilterV(byte[] p, int o, int stride, int limit)
    {
        Vector128<short> b = Simd.Widen8(Simd.Load8(p, o - stride)), c = Simd.Widen8(Simd.Load8(p, o));
        Filter(Simd.Widen8(Simd.Load8(p, o - 2 * stride)), ref b, ref c, Simd.Widen8(Simd.Load8(p, o + stride)), limit);
        Simd.Store8(p, o - stride, Simd.PackUs(b, b));
        Simd.Store8(p, o, Simd.PackUs(c, c));
    }

    /// <summary>Filters the edge left of o (8 rows).</summary>
    public static void FilterH(byte[] p, int o, int stride, int limit)
    {
        int s = o - 2;
        var a = Quad(p, s, stride);
        var b = Quad(p, s + 4 * stride, stride);
        Vector128<byte> lo = Simd.ZipLow(a.AsInt32(), b.AsInt32()).AsByte(), hi = Simd.ZipHigh(a.AsInt32(), b.AsInt32()).AsByte();
        Vector128<short> p1 = Vector128.WidenUpper(lo).AsInt16(), q0 = Simd.Widen8(hi);
        Filter(Simd.Widen8(lo), ref p1, ref q0, Vector128.WidenUpper(hi).AsInt16(), limit);
        var r = Simd.ZipLow(Simd.PackUs(p1, p1), Simd.PackUs(q0, q0)).AsUInt16();
        for (int i = 0; i < 8; i++, o += stride) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(o - 1, 2), r[i]);
    }

    /// <summary>Filters the edge above o (4 columns).</summary>
    public static void FilterV4(byte[] p, int o, int stride, int limit)
    {
        Vector128<short> b = Simd.Widen8(Simd.Load4(p, o - stride)), c = Simd.Widen8(Simd.Load4(p, o));
        Filter(Simd.Widen8(Simd.Load4(p, o - 2 * stride)), ref b, ref c, Simd.Widen8(Simd.Load4(p, o + stride)), limit);
        Simd.Store4(p, o - stride, Simd.PackUs(b, b));
        Simd.Store4(p, o, Simd.PackUs(c, c));
    }

    /// <summary>Filters the edge left of o (4 rows).</summary>
    public static void FilterH4(byte[] p, int o, int stride, int limit)
    {
        var a = Quad(p, o - 2, stride);
        Vector128<short> lo = Simd.Widen8(a), hi = Vector128.WidenUpper(a).AsInt16();
        Vector128<short> p1 = Vector128.Create(lo.GetUpper(), lo.GetUpper()), q0 = hi;
        Filter(lo, ref p1, ref q0, Vector128.Create(hi.GetUpper(), hi.GetUpper()), limit);
        var r = Simd.ZipLow(Simd.PackUs(p1, p1), Simd.PackUs(q0, q0)).AsUInt16();
        for (int i = 0; i < 4; i++, o += stride) System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(o - 1, 2), r[i]);
    }

    /// <summary>Four rows of four samples, transposed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Quad(byte[] p, int s, int stride) => Simd.ZipLow(
        Simd.ZipLow(Simd.Load4(p, s), Simd.Load4(p, s + stride)).AsInt16(), Simd.ZipLow(Simd.Load4(p, s + 2 * stride), Simd.Load4(p, s + 3 * stride)).AsInt16()).AsByte();
}
