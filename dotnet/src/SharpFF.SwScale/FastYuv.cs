// The low-precision 4:2:0 to RGB converter libswscale uses without SWS_ACCURATE_RND (the arithmetic of x86/yuv_2_rgb.asm).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.SwScale;

internal static class FastYuv
{
    private readonly struct K(Yuv2Rgb c)
    {
        public readonly Vector256<short> Yo = Vector256.Create((short)(c.YOffset >> 6)), Yc = Vector256.Create((short)c.YCoeff), Rv = Vector256.Create((short)c.V2R),
            Gv = Vector256.Create((short)c.V2G), Gu = Vector256.Create((short)c.U2G), Bu = Vector256.Create((short)c.U2B);
    }

    /// <summary>32 pixels to three byte vectors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Convert(Vector256<byte> y, Vector128<byte> u, Vector128<byte> v, in K k, out Vector256<byte> r, out Vector256<byte> g, out Vector256<byte> b)
    {
        var off = Vector256.Create((short)1024);
        var cu = (Avx2.ConvertToVector256Int16(u) << 3) - off;
        var cv = (Avx2.ConvertToVector256Int16(v) << 3) - off;
        var ye = Avx2.MultiplyHigh(((y.AsInt16() & Vector256.Create((short)255)) << 3) - k.Yo, k.Yc);
        var yo = Avx2.MultiplyHigh(((y.AsInt16() >>> 8) << 3) - k.Yo, k.Yc);
        var cg = Avx2.AddSaturate(Avx2.MultiplyHigh(cu, k.Gu), Avx2.MultiplyHigh(cv, k.Gv));
        var cb = Avx2.MultiplyHigh(cu, k.Bu);
        var cr = Avx2.MultiplyHigh(cv, k.Rv);
        var order = Vector256.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15, 0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15);
        r = Avx2.Shuffle(Avx2.PackUnsignedSaturate(Avx2.AddSaturate(ye, cr), Avx2.AddSaturate(yo, cr)), order);
        g = Avx2.Shuffle(Avx2.PackUnsignedSaturate(Avx2.AddSaturate(ye, cg), Avx2.AddSaturate(yo, cg)), order);
        b = Avx2.Shuffle(Avx2.PackUnsignedSaturate(Avx2.AddSaturate(ye, cb), Avx2.AddSaturate(yo, cb)), order);
    }

    private static void Tail(ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, int x, in K k, out Vector256<byte> r, out Vector256<byte> g, out Vector256<byte> b)
    {
        Span<byte> ty = stackalloc byte[32];
        Span<byte> tu = stackalloc byte[16];
        Span<byte> tv = stackalloc byte[16];
        y[x..].CopyTo(ty);
        u[(x >> 1)..].CopyTo(tu);
        v[(x >> 1)..].CopyTo(tv);
        Convert(Vector256.Create<byte>(ty), Vector128.Create<byte>(tu), Vector128.Create<byte>(tv), k, out r, out g, out b);
    }

    public static void PlanarRow(ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, Span<byte> dg, Span<byte> db, Span<byte> dr, Yuv2Rgb c)
    {
        var k = new K(c);
        int x = 0, w = y.Length;
        Vector256<byte> r, g, b;
        for (; x <= w - 32; x += 32)
        {
            Convert(Vector256.Create(y.Slice(x, 32)), Vector128.Create(u.Slice(x >> 1, 16)), Vector128.Create(v.Slice(x >> 1, 16)), k, out r, out g, out b);
            r.CopyTo(dr.Slice(x));
            g.CopyTo(dg.Slice(x));
            b.CopyTo(db.Slice(x));
        }
        if (x == w) return;
        Tail(y, u, v, x, k, out r, out g, out b);
        Span<byte> t = stackalloc byte[32];
        r.CopyTo(t);
        t[..(w - x)].CopyTo(dr[x..]);
        g.CopyTo(t);
        t[..(w - x)].CopyTo(dg[x..]);
        b.CopyTo(t);
        t[..(w - x)].CopyTo(db[x..]);
    }

    public static void Row(ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, ReadOnlySpan<byte> a, Span<byte> d, Yuv2Rgb c, PixelFormat f, int line)
    {
        var k = new K(c);
        int x = 0, w = y.Length, bpp = f is PixelFormat.Rgb24 or PixelFormat.Bgr24 ? 3 : f is PixelFormat.Rgba or PixelFormat.Bgra ? 4 : 2;
        bool rgb = f is PixelFormat.Rgb24 or PixelFormat.Rgba;
        // ff_dither8 / ff_dither4
        var d8 = (line & 1) == 0 ? Vector256.Create((ushort)0x0602).AsByte() : Vector256.Create((ushort)0x0004).AsByte();
        var d8r = (line & 1) != 0 ? Vector256.Create((ushort)0x0602).AsByte() : Vector256.Create((ushort)0x0004).AsByte();
        var d4 = (line & 1) == 0 ? Vector256.Create((ushort)0x0103).AsByte() : Vector256.Create((ushort)0x0200).AsByte();
        var va = Vector256.Create((byte)255);
        for (; x <= w - 32; x += 32)
        {
            Convert(Vector256.Create(y.Slice(x, 32)), Vector128.Create(u.Slice(x >> 1, 16)), Vector128.Create(v.Slice(x >> 1, 16)), k, out var r, out var g, out var b);
            if (bpp == 3) Store24(d.Slice(3 * x, 96), rgb ? r : b, g, rgb ? b : r);
            else if (bpp == 4)
            {
                if (!a.IsEmpty) va = Vector256.Create(a.Slice(x, 32));
                Store32(d.Slice(4 * x, 128), rgb ? r : b, g, rgb ? b : r, va);
            }
            else Store16(d.Slice(2 * x, 64), r, g, b, f == PixelFormat.Rgb565le, d8r, f == PixelFormat.Rgb565le ? d4 : d8, d8);
        }
        if (x == w) return;
        {
            Tail(y, u, v, x, k, out var r, out var g, out var b);
            Span<byte> t = stackalloc byte[128];
            if (bpp == 3) Store24(t[..96], rgb ? r : b, g, rgb ? b : r);
            else if (bpp == 4)
            {
                if (!a.IsEmpty)
                {
                    t.Clear();
                    a[x..].CopyTo(t);
                    va = Vector256.Create<byte>(t[..32]);
                }
                Store32(t, rgb ? r : b, g, rgb ? b : r, va);
            }
            else Store16(t[..64], r, g, b, f == PixelFormat.Rgb565le, d8r, f == PixelFormat.Rgb565le ? d4 : d8, d8);
            t[..((w - x) * bpp)].CopyTo(d[(x * bpp)..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16(Span<byte> d, Vector256<byte> r, Vector256<byte> g, Vector256<byte> b, bool g6, Vector256<byte> dr, Vector256<byte> dg, Vector256<byte> db)
    {
        r = Avx2.AddSaturate(r, dr);
        g = Avx2.AddSaturate(g, dg);
        b = Avx2.AddSaturate(b, db);
        var z = Vector256<byte>.Zero;
        for (int k = 0; k < 2; k++)
        {
            var wr = (k == 0 ? Avx2.UnpackLow(r, z) : Avx2.UnpackHigh(r, z)).AsUInt16() >>> 3;
            var wg = (k == 0 ? Avx2.UnpackLow(g, z) : Avx2.UnpackHigh(g, z)).AsUInt16() >>> (g6 ? 2 : 3);
            var wb = (k == 0 ? Avx2.UnpackLow(b, z) : Avx2.UnpackHigh(b, z)).AsUInt16() >>> 3;
            var p = (wr << (g6 ? 11 : 10) | wg << 5 | wb).AsByte();
            p.GetLower().CopyTo(d.Slice(k * 16));
            p.GetUpper().CopyTo(d.Slice(32 + k * 16));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store32(Span<byte> d, Vector256<byte> c0, Vector256<byte> c1, Vector256<byte> c2, Vector256<byte> c3)
    {
        var l01 = Avx2.UnpackLow(c0, c1).AsUInt16();
        var h01 = Avx2.UnpackHigh(c0, c1).AsUInt16();
        var l23 = Avx2.UnpackLow(c2, c3).AsUInt16();
        var h23 = Avx2.UnpackHigh(c2, c3).AsUInt16();
        var a = Avx2.UnpackLow(l01, l23).AsByte();
        var b = Avx2.UnpackHigh(l01, l23).AsByte();
        var c = Avx2.UnpackLow(h01, h23).AsByte();
        var e = Avx2.UnpackHigh(h01, h23).AsByte();
        Avx2.Permute2x128(a, b, 0x20).CopyTo(d);
        Avx2.Permute2x128(c, e, 0x20).CopyTo(d.Slice(32));
        Avx2.Permute2x128(a, b, 0x31).CopyTo(d.Slice(64));
        Avx2.Permute2x128(c, e, 0x31).CopyTo(d.Slice(96));
    }

    /// <summary>Interleaves 32 pixels of three components into 96 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store24(Span<byte> d, Vector256<byte> x, Vector256<byte> g, Vector256<byte> z)
    {
        // rotate each component so that two blends per output are enough
        x = Avx2.Shuffle(x, Vector256.Create((byte)0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15, 10, 5, 0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15, 10, 5));
        g = Avx2.Shuffle(g, Vector256.Create((byte)5, 0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15, 10, 5, 0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15, 10));
        z = Avx2.Shuffle(z, Vector256.Create((byte)10, 5, 0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15, 10, 5, 0, 11, 6, 1, 12, 7, 2, 13, 8, 3, 14, 9, 4, 15));
        var m1 = Vector256.Create((byte)0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0);
        var m2 = Vector256.Create((byte)0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0, 0, 255, 0);
        // bytes 0-15 have x at i%3==0, 16-31 at i%3==2, 32-47 at i%3==1
        var a = Avx2.BlendVariable(Avx2.BlendVariable(x, g, m1), z, m2);
        var b = Avx2.BlendVariable(Avx2.BlendVariable(g, z, m1), x, m2);
        var c = Avx2.BlendVariable(Avx2.BlendVariable(z, x, m1), g, m2);
        Avx2.Permute2x128(a, b, 0x20).CopyTo(d);
        Avx2.Permute2x128(c, a, 0x30).CopyTo(d.Slice(32));
        Avx2.Permute2x128(b, c, 0x31).CopyTo(d.Slice(64));
    }
}
