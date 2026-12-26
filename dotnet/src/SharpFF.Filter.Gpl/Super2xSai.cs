// Port of libavfilter/vf_super2xsai.c (GPL-2.0-or-later).
using SharpFF.Util;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

public sealed class Super2xSaiFilter : VideoFilter
{
    private uint _hi, _lo, _qhi, _qlo;
    private int _bytes;
    private bool _bigEndian;
    private uint[] _rows = [];

    protected internal override void ConfigureInput(Link l)
    {
        (_hi, _lo, _qhi, _qlo, _bytes) = (0xfefefefe, 0x01010101, 0xfcfcfcfc, 0x03030303, 4);
        _rows = new uint[4 * (l.Width + 3)];
        if (l.PixelFormat is PixelFormat.Rgb24 or PixelFormat.Bgr24) _bytes = 3;
        else if (l.Desc.Comp[0].Depth <= 6)
        {
            _bytes = 2;
            _bigEndian = l.Desc.Has(PixFmtFlags.BigEndian);
            (_hi, _lo, _qhi, _qlo) = l.Desc.Comp[1].Depth == 6 ? (0xf7def7deu, 0x08210821u, 0xe79ce79cu, 0x18631863u) : (0x7bde7bdeu, 0x04210421u, 0x739c739cu, 0x0c630c63u);
        }
    }

    protected internal override void ConfigureOutput(Link o) => (o.Width, o.Height) = (2 * In.Width, 2 * In.Height);

    private static int Vote(uint a, uint b, uint c, uint d) => (a != c || a != d ? 1 : 0) - (b != c || b != d ? 1 : 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static uint Two(uint a, uint b, uint hi, uint lo) => ((a & hi) >> 1) + ((b & hi) >> 1) + (a & b & lo);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Four(uint a, uint b, uint c, uint d, uint hi, uint lo) =>
        ((a & hi) >> 2) + ((b & hi) >> 2) + ((c & hi) >> 2) + ((d & hi) >> 2) + ((a & lo) + (b & lo) + (c & lo) + (d & lo) >> 2 & lo);

    /// <summary>One source row with a copy of the first pixel in front and two of the last one behind.</summary>
    private void Read(ReadOnlySpan<byte> s, Span<uint> d)
    {
        int w = d.Length - 3, x = 0;
        var pixels = d.Slice(1, w);
        if (_bytes == 4) for (; x <= w - 8; x += 8) Vector256.Create(s.Slice(4 * x, 32)).AsUInt32().CopyTo(pixels.Slice(x, 8));
        else if (_bytes == 3) for (; x <= w - 8 && 3 * x + PackedRgb.Need(3) <= s.Length; x += 8) PackedRgb.Load(s, x, 3).AsUInt32().CopyTo(pixels.Slice(x, 8));
        else
            for (; x <= w - 8; x += 8)
            {
                var v = Vector128.Create(s.Slice(2 * x, 16)).AsUInt16();
                if (_bigEndian) v = v << 8 | v >>> 8;
                Vector128.WidenLower(v).CopyTo(pixels.Slice(x, 4));
                Vector128.WidenUpper(v).CopyTo(pixels.Slice(x + 4, 4));
            }
        for (; x < w; x++)
        {
            var p = s[(x * _bytes)..];
            pixels[x] = _bytes switch
            {
                4 => BinaryPrimitives.ReadUInt32LittleEndian(p),
                3 => (uint)(p[0] | p[1] << 8 | p[2] << 16),
                _ => _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(p) : BinaryPrimitives.ReadUInt16LittleEndian(p),
            };
        }
        d[0] = d[1];
        d[^2] = d[^1] = d[^3];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write(Span<byte> d, uint a, uint b)
    {
        if (_bytes == 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d, a);
            BinaryPrimitives.WriteUInt32LittleEndian(d[4..], b);
        }
        else if (_bytes == 3) (d[0], d[1], d[2], d[3], d[4], d[5]) = ((byte)a, (byte)(a >> 8), (byte)(a >> 16), (byte)b, (byte)(b >> 8), (byte)(b >> 16));
        else if (_bigEndian) BinaryPrimitives.WriteUInt32BigEndian(d, a | b << 16);
        else BinaryPrimitives.WriteUInt32LittleEndian(d, a | b << 16);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        int w = In.Width, h = In.Height, n = w + 3, step = 2 * _bytes;
        for (int y = 0; y < h; y++)
        {
            if (y > 0) _rows.AsSpan(n).CopyTo(_rows);
            for (int k = y > 0 ? 3 : 0; k < 4; k++) Read(f.Row(0, Math.Clamp(y + k - 1, 0, h - 1), w * _bytes), _rows.AsSpan(k * n, n));
            Line(_rows.AsSpan(0, n), _rows.AsSpan(n, n), _rows.AsSpan(2 * n, n), _rows.AsSpan(3 * n, n), o.Row(0, 2 * y, w * step), o.Row(0, 2 * y + 1, w * step), step);
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Line(ReadOnlySpan<uint> r0, ReadOnlySpan<uint> r1, ReadOnlySpan<uint> r2, ReadOnlySpan<uint> r3, Span<byte> top, Span<byte> bottom, int step)
    {
        uint hi = _hi, lo = _lo, qhi = _qhi, qlo = _qlo;
        int done = Avx2.IsSupported ? Vectors(r0, r1, r2, r3, top, bottom, step) : 0;
        r0 = r0[done..];
        r1 = r1[done..];
        r2 = r2[done..];
        r3 = r3[done..];
        top = top[(done * step)..];
        bottom = bottom[(done * step)..];
        if (r0.Length <= 3) return;
        uint c00 = r0[0], c01 = r0[1], c02 = r0[2];
        uint c10 = r1[0], c11 = r1[1], c12 = r1[2];
        uint c20 = r2[0], c21 = r2[1], c22 = r2[2];
        uint c30 = r3[0], c31 = r3[1], c32 = r3[2];
        for (int x = 3; x < r0.Length; x++)
        {
            uint c03 = r0[x], c13 = r1[x], c23 = r2[x], c33 = r3[x], product1a, product1b, product2a, product2b;
            if (c21 == c12 && c11 != c22)
            {
                product2b = c21;
                product1b = product2b;
            }
            else if (c11 == c22 && c21 != c12)
            {
                product2b = c11;
                product1b = product2b;
            }
            else if (c11 == c22 && c21 == c12)
            {
                int r = 0;
                r += Vote(c12, c11, c10, c31);
                r += Vote(c12, c11, c20, c01);
                r += Vote(c12, c11, c32, c23);
                r += Vote(c12, c11, c02, c13);
                if (r > 0)
                    product1b = c12;
                else if (r < 0)
                    product1b = c11;
                else
                    product1b = Two(c11, c12, hi, lo);
                product2b = product1b;
            }
            else
            {
                if (c12 == c22 && c22 == c31 && c21 != c32 && c22 != c30)
                    product2b = Four(c22, c22, c22, c21, qhi, qlo);
                else if (c11 == c21 && c21 == c32 && c31 != c22 && c21 != c33)
                    product2b = Four(c21, c21, c21, c22, qhi, qlo);
                else
                    product2b = Two(c21, c22, hi, lo);
                if (c12 == c22 && c12 == c01 && c11 != c02 && c12 != c00)
                    product1b = Four(c12, c12, c12, c11, qhi, qlo);
                else if (c11 == c21 && c11 == c02 && c01 != c12 && c11 != c03)
                    product1b = Four(c12, c11, c11, c11, qhi, qlo);
                else
                    product1b = Two(c11, c12, hi, lo);
            }
            if (c11 == c22 && c21 != c12 && c10 == c11 && c11 != c32)
                product2a = Two(c21, c11, hi, lo);
            else if (c11 == c20 && c12 == c11 && c10 != c21 && c11 != c30)
                product2a = Two(c21, c11, hi, lo);
            else
                product2a = c21;
            if (c21 == c12 && c11 != c22 && c20 == c21 && c21 != c02)
                product1a = Two(c21, c11, hi, lo);
            else if (c10 == c21 && c22 == c21 && c20 != c11 && c21 != c00)
                product1a = Two(c21, c11, hi, lo);
            else
                product1a = c11;
            Write(top, product1a, product1b);
            Write(bottom, product2a, product2b);
            top = top[step..];
            bottom = bottom[step..];
            (c00, c01, c02) = (c01, c02, c03);
            (c10, c11, c12) = (c11, c12, c13);
            (c20, c21, c22) = (c21, c22, c23);
            (c30, c31, c32) = (c31, c32, c33);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<uint> Is(Vector256<uint> a, Vector256<uint> b) => Vector256.Equals(a, b);

    /// <summary>-1 where the first pixel has more unequal neighbours c, d than the second, 1 where it has fewer; a and b differ.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Vote(Vector256<uint> a, Vector256<uint> b, Vector256<uint> c, Vector256<uint> d) => ((Is(a, c) & Is(a, d)) - (Is(b, c) & Is(b, d))).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Two(Vector256<uint> a, Vector256<uint> b, Vector256<uint> hi, Vector256<uint> lo) => ((a & hi) >>> 1) + ((b & hi) >>> 1) + (a & b & lo);

    /// <summary>Three parts of a and one of b.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Four(Vector256<uint> a, Vector256<uint> b, Vector256<uint> hi, Vector256<uint> lo)
    {
        Vector256<uint> h = (a & hi) >>> 2, l = a & lo;
        return h + h + h + ((b & hi) >>> 2) + (l + l + l + (b & lo) >>> 2 & lo);
    }

    /// <summary>The same decisions as <see cref="Line"/> for eight pixels at a time; returns the number of pixels done.</summary>
    private int Vectors(ReadOnlySpan<uint> r0, ReadOnlySpan<uint> r1, ReadOnlySpan<uint> r2, ReadOnlySpan<uint> r3, Span<byte> top, Span<byte> bottom, int step)
    {
        Vector256<uint> hi = Vector256.Create(_hi), lo = Vector256.Create(_lo), qhi = Vector256.Create(_qhi), qlo = Vector256.Create(_qlo);
        int x = 0, need = step == 6 ? 24 + PackedRgb.Need(3) : 8 * step;
        for (; x <= r0.Length - 11 && x * step + need <= top.Length; x += 8)
        {
            ReadOnlySpan<uint> s0 = r0.Slice(x, 11), s1 = r1.Slice(x, 11), s2 = r2.Slice(x, 11), s3 = r3.Slice(x, 11);
            Vector256<uint> c00 = Vector256.Create(s0), c01 = Vector256.Create(s0[1..]), c02 = Vector256.Create(s0[2..]), c03 = Vector256.Create(s0[3..]);
            Vector256<uint> c10 = Vector256.Create(s1), c11 = Vector256.Create(s1[1..]), c12 = Vector256.Create(s1[2..]), c13 = Vector256.Create(s1[3..]);
            Vector256<uint> c20 = Vector256.Create(s2), c21 = Vector256.Create(s2[1..]), c22 = Vector256.Create(s2[2..]), c23 = Vector256.Create(s2[3..]);
            Vector256<uint> c30 = Vector256.Create(s3), c31 = Vector256.Create(s3[1..]), c32 = Vector256.Create(s3[2..]), c33 = Vector256.Create(s3[3..]);

            // one of the diagonals of the inner square has equal ends, or both
            Vector256<uint> rising = Is(c21, c12), falling = Is(c11, c22), left = Is(c11, c21), right = Is(c12, c22);
            Vector256<uint> onlyRising = rising & ~falling, onlyFalling = falling & ~rising, both = rising & falling;

            var average1 = Two(c11, c12, hi, lo);
            var upper = right & Is(c12, c01) & ~Is(c11, c02) & ~Is(c12, c00);
            var lower = left & Is(c11, c02) & ~Is(c01, c12) & ~Is(c11, c03) & ~upper;
            var product1b = Vector256.ConditionalSelect(upper, Four(c12, c11, qhi, qlo), Vector256.ConditionalSelect(lower, Four(c11, c12, qhi, qlo), average1));
            upper = right & Is(c22, c31) & ~Is(c21, c32) & ~Is(c22, c30);
            lower = left & Is(c21, c32) & ~Is(c31, c22) & ~Is(c21, c33) & ~upper;
            var product2b = Vector256.ConditionalSelect(upper, Four(c22, c21, qhi, qlo), Vector256.ConditionalSelect(lower, Four(c21, c22, qhi, qlo), Two(c21, c22, hi, lo)));

            var single = Vector256.ConditionalSelect(onlyRising, c21, c11);
            if ((both & ~Is(c11, c12)) != Vector256<uint>.Zero)
            {
                var r = Vote(c12, c11, c10, c31) + Vote(c12, c11, c20, c01) + Vote(c12, c11, c32, c23) + Vote(c12, c11, c02, c13);
                var chosen = Vector256.ConditionalSelect(Vector256.GreaterThan(r, Vector256<int>.Zero).AsUInt32(), c12,
                    Vector256.ConditionalSelect(Vector256.LessThan(r, Vector256<int>.Zero).AsUInt32(), c11, average1));
                single = Vector256.ConditionalSelect(both, chosen, single);
            }
            product1b = Vector256.ConditionalSelect(rising | falling, single, product1b);
            product2b = Vector256.ConditionalSelect(rising | falling, single, product2b);

            var average2 = Two(c21, c11, hi, lo);
            var mix2 = onlyFalling & Is(c10, c11) & ~Is(c11, c32) | Is(c11, c20) & Is(c12, c11) & ~Is(c10, c21) & ~Is(c11, c30);
            var mix1 = onlyRising & Is(c20, c21) & ~Is(c21, c02) | Is(c10, c21) & Is(c22, c21) & ~Is(c20, c11) & ~Is(c21, c00);
            Write(top.Slice(x * step, need), Vector256.ConditionalSelect(mix1, average2, c11), product1b, step);
            Write(bottom.Slice(x * step, need), Vector256.ConditionalSelect(mix2, average2, c21), product2b, step);
        }
        return x;
    }

    /// <summary>Eight pairs of pixels; with 3 bytes per pixel four more bytes are overwritten.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write(Span<byte> d, Vector256<uint> a, Vector256<uint> b, int step)
    {
        if (step == 4)
        {
            var v = (a | b << 16).AsByte();
            if (_bigEndian) v = Avx2.Shuffle(v, Vector256.Create(0x0405060700010203UL, 0x0c0d0e0f08090a0bUL, 0x0405060700010203UL, 0x0c0d0e0f08090a0bUL).AsByte());
            v.CopyTo(d);
            return;
        }
        Vector256<uint> l = Avx2.UnpackLow(a, b), h = Avx2.UnpackHigh(a, b);
        Vector256<int> first = Avx2.Permute2x128(l, h, 0x20).AsInt32(), second = Avx2.Permute2x128(l, h, 0x31).AsInt32();
        PackedRgb.Store(d, 0, step / 2, first);
        PackedRgb.Store(d, 8, step / 2, second);
    }
}
