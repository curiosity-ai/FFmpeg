// Port of the interpolation for motion estimation of kvazaar src/strategies/generic/ipol-generic.c (BSD-3-Clause; Copyright (c) 2021,
// Tampere University, ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Hevc;

namespace SharpFF.Codec.Kvazaar;

/// <summary>
/// The predictions around a vector in whole pixels for the search with fractions. Positions that differ by a whole pixel share a plane with one
/// more row or column, and those with the same horizontal fraction share the first pass of the filter. Only used with AVX2.
/// </summary>
internal sealed class FractionalPlanes
{
    public const int Stride = 96;
    /// <summary>Pixels that <see cref="Start"/> needs around the block.</summary>
    public const int Margin = 4;

    private readonly byte[] _first = new byte[Stride * 65 + 32], _second = new byte[Stride * 65 + 32];
    // Rows of the first pass from four above the block, with one more column to the left.
    private readonly short[] _half = new short[Stride * 72], _left = new short[Stride * 72], _right = new short[Stride * 72];
    private byte[] _source = null!;
    private int _offset, _stride, _width, _height, _x, _y;

    public void Start(byte[] source, int offset, int stride, int width, int height) =>
        (_source, _offset, _stride, _width, _height) = (source, offset, stride, width, height);

    /// <summary>Prepares a step of the search: half pixels straight (0) and diagonal (1), quarter pixels straight (2) and diagonal (3).</summary>
    public void Prepare(int step, int x, int y)
    {
        (_x, _y) = (x, y);
        switch (step)
        {
            case 0:
                FilterRows(_half, -1, 2, _width + 1);
                Round(_first, _half, 4 * Stride, _width + 1, _height);
                FilterPixels(_second, _offset - _stride, 2, _height + 1);
                break;
            case 1:
                FilterColumns(_first, _half, 3 * Stride, 2, _width + 1, _height + 1);
                break;
            case 2:
                FilterRows(_left, x - 1 >> 2, x - 1 & 3, _width);
                FilterRows(_right, x + 1 >> 2, x + 1 & 3, _width);
                break;
        }
    }

    /// <summary>The prediction for the position dx, dy steps away from that of <see cref="Prepare"/>.</summary>
    public byte[] Get(int step, int dx, int dy, out int offset)
    {
        offset = 0;
        if (step == 0)
        {
            if (dy == 0)
            {
                offset = dx > 0 ? 1 : 0;
                return _first;
            }
            offset = dy > 0 ? Stride : 0;
            return _second;
        }
        if (step == 1)
        {
            offset = (dx > 0 ? 1 : 0) + (dy > 0 ? Stride : 0);
            return _first;
        }
        int y = _y + dy, row = y >> 2, fraction = y & 3;
        if (dx == 0 && (_x & 3) == 0) FilterPixels(_first, _offset + row * _stride, fraction, _height);
        else
        {
            short[] from = dx == 0 ? _half : dx < 0 ? _left : _right;
            int at = (4 + row) * Stride + (dx == 0 ? 1 + (_x >> 2) : 0);
            if (fraction == 0) Round(_first, from, at, _width, _height);
            else FilterColumns(_first, from, at, fraction, _width, _height);
        }
        return _first;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> Pair8(ReadOnlySpan<sbyte> f, int k) => Vector256.Create((short)((byte)f[k] | (byte)f[k + 1] << 8)).AsSByte();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pair16(ReadOnlySpan<sbyte> f, int k) => Vector256.Create((ushort)f[k] + (f[k + 1] << 16)).AsInt16();
    private static ReadOnlySpan<sbyte> Filter(int fraction) => HevcTables.QpelFilters.Slice(fraction * 8, 8);

    /// <summary>The first pass, from a column on and from four rows above the block to four below.</summary>
    private void FilterRows(short[] to, int column, int fraction, int width)
    {
        ReadOnlySpan<sbyte> f = Filter(fraction);
        Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
        var s0 = Vector256.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8);
        Vector256<byte> two = Vector256.Create((byte)2), s1 = s0 + two, s2 = s1 + two, s3 = s2 + two;
        byte[] source = _source;
        int at = _offset - 4 * _stride + column - 3;
        for (int y = 0, d = 0; y < _height + 8; y++, d += Stride, at += _stride)
        {
            int x = 0;
            for (; x + 8 < width; x += 16)
            {
                var v = Vector256.Create(Simd.Load16(source, at + x), Simd.Load16(source, at + x + 8));
                Vector256<short> a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s0), c0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s1), c1);
                Vector256<short> b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s2), c2) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, s3), c3);
                (a + b).CopyTo(new Span<short>(to, d + x, 16));
            }
            if (x < width)
            {
                Vector128<byte> v = Simd.Load16(source, at + x);
                Vector128<short> a = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, s0.GetLower()), c0.GetLower()) + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, s1.GetLower()), c1.GetLower());
                Vector128<short> b = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, s2.GetLower()), c2.GetLower()) + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(v, s3.GetLower()), c3.GetLower());
                (a + b).CopyTo(new Span<short>(to, d + x, 8));
            }
        }
    }

    private static void Round(byte[] to, short[] from, int at, int width, int height)
    {
        Vector256<short> add = Vector256.Create((short)32);
        for (int y = 0, d = 0; y < height; y++, d += Stride, at += Stride)
        {
            for (int x = 0; x < width; x += 16) Simd.Store16(to, d + x, Simd.PackUs(Vector256.Create(new ReadOnlySpan<short>(from, at + x, 16)) + add >> 6));
        }
    }

    /// <summary>The second pass. The first row of the output is that of <paramref name="at"/>.</summary>
    private static void FilterColumns(byte[] to, short[] from, int at, int fraction, int width, int height)
    {
        ReadOnlySpan<sbyte> f = Filter(fraction);
        Vector256<short> c0 = Pair16(f, 0), c1 = Pair16(f, 2), c2 = Pair16(f, 4), c3 = Pair16(f, 6);
        // Two shifts by 6, the second with rounding, are one by 12.
        Vector256<int> add = Vector256.Create(32 << 6);
        at -= 3 * Stride;
        for (int x = 0; x < width; x += 16)
        {
            for (int y = 0, d = x; y < height; y++, d += Stride)
            {
                var r = new ReadOnlySpan<short>(from, at + d, 7 * Stride + 16);
                Vector256<short> r0 = Vector256.Create(r), r1 = Vector256.Create(r[Stride..]), r2 = Vector256.Create(r[(2 * Stride)..]), r3 = Vector256.Create(r[(3 * Stride)..]);
                Vector256<short> r4 = Vector256.Create(r[(4 * Stride)..]), r5 = Vector256.Create(r[(5 * Stride)..]), r6 = Vector256.Create(r[(6 * Stride)..]), r7 = Vector256.Create(r[(7 * Stride)..]);
                Vector256<int> low = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r0, r1), c0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r2, r3), c1) +
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r4, r5), c2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r6, r7), c3);
                Vector256<int> high = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r0, r1), c0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r2, r3), c1) +
                    Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r4, r5), c2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r6, r7), c3);
                Simd.Store16(to, d, Simd.PackUs(Avx2.PackSignedSaturate(low + add >> 12, high + add >> 12)));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Row(byte[] a, int i) => Avx2.Permute4x64(Simd.Load16(a, i).ToVector256().AsInt64(), 0x10).AsByte();

    /// <summary>One pass over columns of pixels.</summary>
    private void FilterPixels(byte[] to, int at, int fraction, int height)
    {
        ReadOnlySpan<sbyte> f = Filter(fraction);
        Vector256<sbyte> c0 = Pair8(f, 0), c1 = Pair8(f, 2), c2 = Pair8(f, 4), c3 = Pair8(f, 6);
        Vector256<short> add = Vector256.Create((short)32);
        byte[] source = _source;
        int stride = _stride;
        at -= 3 * stride;
        for (int x = 0; x < _width; x += 16)
        {
            int o = at + x;
            Vector256<byte> r0 = Row(source, o), r1 = Row(source, o += stride), r2 = Row(source, o += stride), r3 = Row(source, o += stride);
            Vector256<byte> r4 = Row(source, o += stride), r5 = Row(source, o += stride), r6 = Row(source, o += stride);
            Vector256<byte> p0 = Avx2.UnpackLow(r0, r1), p1 = Avx2.UnpackLow(r1, r2), p2 = Avx2.UnpackLow(r2, r3), p3 = Avx2.UnpackLow(r3, r4);
            Vector256<byte> p4 = Avx2.UnpackLow(r4, r5), p5 = Avx2.UnpackLow(r5, r6);
            for (int y = 0, d = x; y < height; y++, d += Stride)
            {
                Vector256<byte> r7 = Row(source, o += stride), p6 = Avx2.UnpackLow(r6, r7);
                Vector256<short> sum = Avx2.MultiplyAddAdjacent(p0, c0) + Avx2.MultiplyAddAdjacent(p2, c1) + Avx2.MultiplyAddAdjacent(p4, c2) + Avx2.MultiplyAddAdjacent(p6, c3);
                Simd.Store16(to, d, Simd.PackUs(sum + add >> 6));
                (p0, p1, p2, p3, p4, p5, r6) = (p1, p2, p3, p4, p5, p6, r7);
            }
        }
    }
}
