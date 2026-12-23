// Vertical filtering (vscale.c and the planar half of output.c).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.SwScale;

/// <summary>
/// A set of horizontally scaled lines addressed by a list of offsets. Lines are padded so that kernels may
/// process whole vectors past the visible width.
/// </summary>
internal readonly ref struct VLines(ReadOnlySpan<short> s15, ReadOnlySpan<int> s19, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs)
{
    public readonly ReadOnlySpan<short> S15 = s15;
    public readonly ReadOnlySpan<int> S19 = s19;
    public readonly ReadOnlySpan<int> Offs = offs;
    public readonly ReadOnlySpan<short> Coefs = coefs;
    public int Count => Offs.Length;
}

internal static class Vertical
{
    public const int Pad = 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> CoefPair(short a, short b) => Vector256.Create((ushort)a | b << 16).AsInt16();

    /// <summary>dst[i] = ((sum(line_j[i] * coef_j) + bias) >> shift) + post, with 32-bit wrap-around arithmetic.</summary>
    public static void Sum(in VLines l, Span<int> dst, int w, int bias, int shift, int post = 0)
    {
        if (!l.S19.IsEmpty) { Sum19(l, dst, w, bias, shift, post); return; }
        var ring = l.S15;
        var offs = l.Offs;
        var coefs = l.Coefs;
        int i = 0;
        if (Avx2.IsSupported)
        {
            var vb = Vector256.Create(bias);
            var vp = Vector256.Create(post);
            for (; i < w; i += 16)
            {
                var lo = vb;
                var hi = vb;
                int j = 0;
                for (; j + 1 < offs.Length; j += 2)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var b = Vector256.Create(ring.Slice(offs[j + 1] + i, 16));
                    var c = CoefPair(coefs[j], coefs[j + 1]);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), c);
                }
                if (j < offs.Length)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var c = CoefPair(coefs[j], 0);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, Vector256<short>.Zero), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, Vector256<short>.Zero), c);
                }
                lo = (lo >> shift) + vp;
                hi = (hi >> shift) + vp;
                Avx2.Permute2x128(lo, hi, 0x20).CopyTo(dst.Slice(i));
                Avx2.Permute2x128(lo, hi, 0x31).CopyTo(dst.Slice(i + 8));
            }
            return;
        }
        for (; i < w; i++)
        {
            int v = bias;
            for (int j = 0; j < offs.Length; j++) v += ring[offs[j] + i] * coefs[j];
            dst[i] = (v >> shift) + post;
        }
    }

    private static void Sum19(in VLines l, Span<int> dst, int w, int bias, int shift, int post)
    {
        var ring = l.S19;
        var offs = l.Offs;
        var coefs = l.Coefs;
        for (int i = 0; i < w; i += 8)
        {
            var v = Vector256.Create(bias);
            for (int j = 0; j < offs.Length; j++) v += Vector256.Create(ring.Slice(offs[j] + i, 8)) * Vector256.Create((int)coefs[j]);
            ((v >> shift) + Vector256.Create(post)).CopyTo(dst.Slice(i));
        }
    }

    /// <summary>yuv2planeX_8_c / yuv2plane1_8_c: dither is indexed with (i + dOff) &amp; 7.</summary>
    public static void Plane8(in VLines l, Span<byte> dst, int w, ReadOnlySpan<byte> dither, int dOff)
    {
        var ring = l.S15;
        var offs = l.Offs;
        var coefs = l.Coefs;
        int i = 0;
        if (Avx2.IsSupported)
        {
            Span<int> d = stackalloc int[8];
            for (int k = 0; k < 8; k++) d[k] = dither[(k + dOff) & 7];
            var d32 = Vector256.Create<int>(d);
            if (offs.Length == 1 && coefs[0] == 4096)
            {
                // the kernel overwrites past w only inside the destination span
                var vd = Avx2.Permute4x64(Avx2.PackSignedSaturate(d32, d32).AsInt64(), 0xD8).AsInt16();
                vd = Vector256.Create(vd.GetLower(), vd.GetLower());
                var line = ring.Slice(offs[0]);
                for (; i <= w - 32; i += 32)
                {
                    var a = Avx2.AddSaturate(Vector256.Create(line.Slice(i, 16)), vd) >> 7;
                    var b = Avx2.AddSaturate(Vector256.Create(line.Slice(i + 16, 16)), vd) >> 7;
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a, b).AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
                }
                for (; i < w; i++) dst[i] = MathUtil.ClipUInt8((line[i] + dither[(i + dOff) & 7]) >> 7);
                return;
            }
            d32 <<= 12;
            var dl = Avx2.Permute2x128(d32, d32, 0x00);
            var dh = Avx2.Permute2x128(d32, d32, 0x11);
            if (offs.Length == 2)
            {
                var l0 = ring.Slice(offs[0]);
                var l1 = ring.Slice(offs[1]);
                var c = CoefPair(coefs[0], coefs[1]);
                for (; i <= w - 32; i += 32)
                {
                    var x = Two(l0, l1, i, c, dl, dh);
                    var y = Two(l0, l1, i + 16, c, dl, dh);
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(x, y).AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
                }
            }
            else if (offs.Length is > 2 and <= 4) i = Kernel4(ring, offs, coefs, dst, w, dl, dh);
            else if (offs.Length is > 4 and <= 8) i = Kernel8(ring, offs, coefs, dst, w, dl, dh);
            for (; i <= w - 32; i += 32)
            {
                Vector256<int> a0 = dl, a1 = dh, b0 = dl, b1 = dh;
                int j = 0;
                for (; j + 1 < offs.Length; j += 2)
                {
                    var p = ring.Slice(offs[j] + i, 32);
                    var q = ring.Slice(offs[j + 1] + i, 32);
                    var c = CoefPair(coefs[j], coefs[j + 1]);
                    var x = Vector256.Create(p);
                    var y = Vector256.Create(q);
                    a0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, y), c);
                    a1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, y), c);
                    x = Vector256.Create(p.Slice(16));
                    y = Vector256.Create(q.Slice(16));
                    b0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, y), c);
                    b1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, y), c);
                }
                if (j < offs.Length)
                {
                    var p = ring.Slice(offs[j] + i, 32);
                    var c = CoefPair(coefs[j], 0);
                    var x = Vector256.Create(p);
                    a0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, Vector256<short>.Zero), c);
                    a1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, Vector256<short>.Zero), c);
                    x = Vector256.Create(p.Slice(16));
                    b0 += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, Vector256<short>.Zero), c);
                    b1 += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, Vector256<short>.Zero), c);
                }
                var r = Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(a0 >> 19, a1 >> 19), Avx2.PackSignedSaturate(b0 >> 19, b1 >> 19));
                Avx2.Permute4x64(r.AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
            }
        }
        for (; i < w; i++)
        {
            int v = dither[(i + dOff) & 7] << 12;
            for (int j = 0; j < offs.Length; j++) v += ring[offs[j] + i] * coefs[j];
            dst[i] = MathUtil.ClipUInt8(v >> 19);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Two(ReadOnlySpan<short> l0, ReadOnlySpan<short> l1, int i, Vector256<short> c, Vector256<int> dl, Vector256<int> dh)
    {
        var x = Vector256.Create(l0.Slice(i, 16));
        var y = Vector256.Create(l1.Slice(i, 16));
        return Avx2.PackSignedSaturate((Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, y), c) + dl) >> 19, (Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, y), c) + dh) >> 19);
    }

    /// <summary>Up to 4 taps with the line spans and coefficient pairs held in locals.</summary>
    private static int Kernel4(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, Vector256<int> dl, Vector256<int> dh)
    {
        Span<int> o = stackalloc int[4];
        Span<short> c = stackalloc short[4];
        o.Fill(offs[0]);
        c.Clear();
        offs.CopyTo(o);
        coefs[..offs.Length].CopyTo(c);
        int n = w & ~31, i = 0;
        var l0 = ring.Slice(o[0], n);
        var l1 = ring.Slice(o[1], n);
        var l2 = ring.Slice(o[2], n);
        var l3 = ring.Slice(o[3], n);
        var c0 = CoefPair(c[0], c[1]);
        var c1 = CoefPair(c[2], c[3]);
        for (; i <= n - 32; i += 32)
        {
            Vector256<int> xl = dl, xh = dh;
            Mad(Vector256.Create(l0.Slice(i, 16)), Vector256.Create(l1.Slice(i, 16)), c0, ref xl, ref xh);
            Mad(Vector256.Create(l2.Slice(i, 16)), Vector256.Create(l3.Slice(i, 16)), c1, ref xl, ref xh);
            Vector256<int> yl = dl, yh = dh;
            Mad(Vector256.Create(l0.Slice(i + 16, 16)), Vector256.Create(l1.Slice(i + 16, 16)), c0, ref yl, ref yh);
            Mad(Vector256.Create(l2.Slice(i + 16, 16)), Vector256.Create(l3.Slice(i + 16, 16)), c1, ref yl, ref yh);
            var r = Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(xl >> 19, xh >> 19), Avx2.PackSignedSaturate(yl >> 19, yh >> 19));
            Avx2.Permute4x64(r.AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
        }
        return i;
    }

    /// <summary>Up to 8 taps with the line spans and coefficient pairs held in locals.</summary>
    private static int Kernel8(ReadOnlySpan<short> ring, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs, Span<byte> dst, int w, Vector256<int> dl, Vector256<int> dh)
    {
        Span<int> o = stackalloc int[8];
        Span<short> c = stackalloc short[8];
        o.Fill(offs[0]);
        c.Clear();
        offs.CopyTo(o);
        coefs[..offs.Length].CopyTo(c);
        int n = w & ~31, i = 0;
        var l0 = ring.Slice(o[0], n);
        var l1 = ring.Slice(o[1], n);
        var l2 = ring.Slice(o[2], n);
        var l3 = ring.Slice(o[3], n);
        var l4 = ring.Slice(o[4], n);
        var l5 = ring.Slice(o[5], n);
        var l6 = ring.Slice(o[6], n);
        var l7 = ring.Slice(o[7], n);
        var c0 = CoefPair(c[0], c[1]);
        var c1 = CoefPair(c[2], c[3]);
        var c2 = CoefPair(c[4], c[5]);
        var c3 = CoefPair(c[6], c[7]);
        for (; i <= n - 32; i += 32)
        {
            Vector256<int> xl = dl, xh = dh;
            Mad(Vector256.Create(l0.Slice(i, 16)), Vector256.Create(l1.Slice(i, 16)), c0, ref xl, ref xh);
            Mad(Vector256.Create(l2.Slice(i, 16)), Vector256.Create(l3.Slice(i, 16)), c1, ref xl, ref xh);
            Mad(Vector256.Create(l4.Slice(i, 16)), Vector256.Create(l5.Slice(i, 16)), c2, ref xl, ref xh);
            Mad(Vector256.Create(l6.Slice(i, 16)), Vector256.Create(l7.Slice(i, 16)), c3, ref xl, ref xh);
            Vector256<int> yl = dl, yh = dh;
            Mad(Vector256.Create(l0.Slice(i + 16, 16)), Vector256.Create(l1.Slice(i + 16, 16)), c0, ref yl, ref yh);
            Mad(Vector256.Create(l2.Slice(i + 16, 16)), Vector256.Create(l3.Slice(i + 16, 16)), c1, ref yl, ref yh);
            Mad(Vector256.Create(l4.Slice(i + 16, 16)), Vector256.Create(l5.Slice(i + 16, 16)), c2, ref yl, ref yh);
            Mad(Vector256.Create(l6.Slice(i + 16, 16)), Vector256.Create(l7.Slice(i + 16, 16)), c3, ref yl, ref yh);
            var r = Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(xl >> 19, xh >> 19), Avx2.PackSignedSaturate(yl >> 19, yh >> 19));
            Avx2.Permute4x64(r.AsInt64(), 0xD8).AsByte().CopyTo(dst.Slice(i));
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mad(Vector256<short> a, Vector256<short> b, Vector256<short> c, ref Vector256<int> lo, ref Vector256<int> hi)
    {
        lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), c);
        hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), c);
    }

    /// <summary>yuv2planeX_{9,10,12,14}, the MSB variants and P01x luma: clip to <paramref name="bits"/>, shift left, store.</summary>
    public static void PlaneN(in VLines l, Span<byte> dst, int w, int bits, int msb, bool be)
    {
        var ring = l.S15;
        var offs = l.Offs;
        var coefs = l.Coefs;
        int i = 0, shift = 27 - bits, max = (1 << bits) - 1, bias = 1 << (shift - 1);
        if (Avx2.IsSupported)
        {
            var vmax = Vector256.Create((ushort)max);
            var swap = Pixels.Swap16Mask256;
            if (offs.Length == 1 && coefs[0] == 4096)
            {
                var line = ring.Slice(offs[0]);
                int sh = 15 - bits;
                var rnd = Vector256.Create((short)(1 << (sh - 1)));
                for (; i <= w - 16; i += 16)
                {
                    var v = Vector256.Max(Avx2.AddSaturate(Vector256.Create(line.Slice(i, 16)), rnd) >> sh, Vector256<short>.Zero).AsUInt16();
                    var r = (Vector256.Min(v, vmax) << msb).AsByte();
                    if (be) r = Avx2.Shuffle(r, swap);
                    r.CopyTo(dst.Slice(2 * i));
                }
            }
            var vb = Vector256.Create(bias);
            for (; i <= w - 16; i += 16)
            {
                var lo = vb;
                var hi = vb;
                int j = 0;
                for (; j + 1 < offs.Length; j += 2)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var b = Vector256.Create(ring.Slice(offs[j + 1] + i, 16));
                    var c = CoefPair(coefs[j], coefs[j + 1]);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), c);
                }
                if (j < offs.Length)
                {
                    var a = Vector256.Create(ring.Slice(offs[j] + i, 16));
                    var c = CoefPair(coefs[j], 0);
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, Vector256<short>.Zero), c);
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, Vector256<short>.Zero), c);
                }
                var r = (Vector256.Min(Avx2.PackUnsignedSaturate(lo >> shift, hi >> shift), vmax) << msb).AsByte();
                if (be) r = Avx2.Shuffle(r, swap);
                r.CopyTo(dst.Slice(2 * i));
            }
        }
        for (; i < w; i++)
        {
            int v = bias;
            for (int j = 0; j < offs.Length; j++) v += ring[offs[j] + i] * coefs[j];
            v = Math.Clamp(v >> shift, 0, max) << msb;
            if (be) BinaryPrimitives.WriteUInt16BigEndian(dst[(2 * i)..], (ushort)v);
            else BinaryPrimitives.WriteUInt16LittleEndian(dst[(2 * i)..], (ushort)v);
        }
    }

    /// <summary>yuv2planeX_16 / yuv2plane1_16.</summary>
    public static void Plane16(in VLines l, Span<byte> dst, int w, bool be, Span<int> tmp)
    {
        Sum19(l, tmp, w, (1 << 14) - 0x40000000, 15, 0);
        int i = 0;
        if (Avx2.IsSupported)
        {
            var flip = Vector256.Create((short)-32768);
            var swap = Pixels.Swap16Mask256;
            for (; i <= w - 16; i += 16)
            {
                var v = Avx2.PackSignedSaturate(Vector256.Create<int>(tmp.Slice(i, 8)), Vector256.Create<int>(tmp.Slice(i + 8, 8)));
                var r = (Avx2.Permute4x64(v.AsInt64(), 0xD8).AsInt16() ^ flip).AsByte();
                if (be) r = Avx2.Shuffle(r, swap);
                r.CopyTo(dst.Slice(2 * i));
            }
        }
        for (; i < w; i++)
        {
            ushort v = (ushort)(0x8000 + Math.Clamp(tmp[i], -32768, 32767));
            if (be) BinaryPrimitives.WriteUInt16BigEndian(dst[(2 * i)..], v);
            else BinaryPrimitives.WriteUInt16LittleEndian(dst[(2 * i)..], v);
        }
    }
}
