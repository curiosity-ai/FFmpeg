// Port of kvazaar src/intra.c and src/strategies/generic/intra-generic.c (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Kvazaar;

/// <summary>
/// Intra prediction of one block: reads the pixels around it once and then predicts any number of modes into packed blocks.
/// </summary>
internal sealed class IntraPredictor
{
    public const int Planar = 0, Dc = 1, Horizontal = 10, Vertical = 26;

    /// <summary>[0] is the corner, then twice the size of the block. The rest is for loading vectors.</summary>
    private const int Length = 65 + 32;
    private readonly byte[] _top = new byte[Length], _left = new byte[Length], _filteredTop = new byte[Length], _filteredLeft = new byte[Length];
    private readonly byte[] _line = new byte[128], _block = new byte[32 * 32];
    private int _log2;
    private bool _luma, _filtered;

    private static ReadOnlySpan<sbyte> Displacements =>
        [0, 0, 32, 26, 21, 17, 13, 9, 5, 2, 0, -2, -5, -9, -13, -17, -21, -26, -32, -26, -21, -17, -13, -9, -5, -2, 0, 2, 5, 9, 13, 17, 21, 26, 32];
    /// <summary>256 * 32 / displacement for modes 11 to 18.</summary>
    private static ReadOnlySpan<short> InverseDisplacements => [4096, 1638, 910, 630, 482, 390, 315, 256];

    /// <summary>Pixels above, from the left edge of a block on, that are coded already. x and y are inside the CTU.</summary>
    private static int AvailableTop(int x, int y)
    {
        if (y == 0) return 64;
        int size = 2 * (y & -y);
        return size - (x & size - 1);
    }

    /// <summary>Pixels to the left, from the top edge of a block on, that are coded already.</summary>
    private static int AvailableLeft(int x, int y)
    {
        if (x == 0) return 64 - y;
        int size = x & -x;
        // The block to the left is coded, but not the one below it.
        return size - (y & size - 1);
    }

    /// <summary>kvz_intra_build_reference: x and y are in luma pixels of the tile, which has the given size.</summary>
    public void Prepare(Lcu lcu, int plane, int x, int y, int log2, int width, int height)
    {
        int shift = plane == 0 ? 0 : 1, stride = 64 >> shift, size = 1 << log2, px = (x & 63) >> shift, py = (y & 63) >> shift, count = 2 * size;
        (_log2, _luma, _filtered) = (log2, plane == 0, false);
        byte[] rec = lcu.Rec.Plane(plane), outerTop = lcu.Top.Plane(plane), outerLeft = lcu.Left.Plane(plane), top = _top, left = _left;
        // The pixel above the first and the one to its left.
        byte[] topSource = py != 0 ? rec : outerTop, leftSource = px != 0 ? rec : outerLeft;
        int topAt = py != 0 ? px + (py - 1) * stride : px + 1, leftAt = px != 0 ? px - 1 + py * stride : py + 1, leftStep = px != 0 ? stride : 1;

        if (x > 0)
        {
            int available = Math.Min(Math.Min(AvailableLeft(x & 63, y & 63), height - y) >> shift, count);
            if (leftStep == 1) leftSource.AsSpan(leftAt, available).CopyTo(left.AsSpan(1));
            else
            {
                Span<byte> d = left.AsSpan(1, available);
                for (int i = 0, at = leftAt; i < d.Length; i++, at += stride) d[i] = leftSource[at];
            }
            left.AsSpan(1 + available, count - available).Fill(left[available]);
        }
        else left.AsSpan(1, count).Fill(y > 0 ? topSource[topAt] : (byte)128);

        left[0] = top[0] = x > 0 && y > 0 ? px == 0 ? outerLeft[py] : topSource[topAt - 1] : left[1];

        if (y > 0)
        {
            int available = Math.Min(Math.Min(AvailableTop(x & 63, y & 63), width - x) >> shift, count);
            topSource.AsSpan(topAt, available).CopyTo(top.AsSpan(1));
            top.AsSpan(1 + available, count - available).Fill(top[available]);
        }
        else top.AsSpan(1, count).Fill(x > 0 ? leftSource[leftAt] : (byte)128);
    }

    private void Filter()
    {
        _filtered = true;
        int last = 2 << _log2;
        Smooth(_top, _filteredTop, last);
        Smooth(_left, _filteredLeft, last);
        _filteredTop[0] = _filteredLeft[0] = (byte)(_left[1] + 2 * _left[0] + _top[1] + 2 >> 2);
    }

    private static void Smooth(byte[] src, byte[] dst, int last)
    {
        for (int i = 1; i < last; i += 16)
        {
            Vector256<short> sum = Simd.Widen16(Simd.Load16(src, i - 1)) + (Simd.Widen16(Simd.Load16(src, i)) << 1) + Simd.Widen16(Simd.Load16(src, i + 1));
            Simd.Store16(dst, i, Simd.PackUs(sum + Vector256.Create((short)2) >> 2));
        }
        dst[last] = src[last];
    }

    /// <summary>kvz_intra_predict: writes the block without gaps between the rows.</summary>
    public void Predict(int mode, byte[] dst, int d, bool filterBoundary)
    {
        if (!IsTransposed(mode))
        {
            PredictSimple(mode, dst, d, filterBoundary);
            return;
        }
        PredictSimple(mode, _block, 0, filterBoundary);
        Transpose(_block, dst, d, 1 << _log2);
    }

    /// <summary>Whether <see cref="PredictSimple"/> exchanges rows and columns, which is the case for the modes to the left.</summary>
    public static bool IsTransposed(int mode) => mode is > Dc and < 18;

    /// <summary>Predicts from left to right in place of from top to bottom, so that all angles are done by rows.</summary>
    public void PredictSimple(int mode, byte[] dst, int d, bool filterBoundary)
    {
        int log2 = _log2, size = 1 << log2;
        bool filtered = false;
        if (_luma && mode != Dc && size != 4)
            filtered = mode == Planar || Math.Min(Math.Abs(mode - Vertical), Math.Abs(mode - Horizontal)) > (size == 8 ? 7 : size == 16 ? 1 : 0);
        if (filtered && !_filtered) Filter();
        byte[] top = filtered ? _filteredTop : _top, left = filtered ? _filteredLeft : _left;
        if (mode == Planar) PredictPlanar(top, left, dst, d, log2);
        else if (mode == Dc) PredictDc(dst, d, size, _luma && size < 32);
        else
        {
            PredictAngular(mode, top, left, dst, d, size);
            if (_luma && size < 32 && filterBoundary && mode is (Horizontal or Vertical))
            {
                byte[] side = mode == Horizontal ? top : left;
                for (int i = 0; i < size; i++) dst[d + i * size] = (byte)Math.Clamp(dst[d + i * size] + (side[i + 1] - side[0] >> 1), 0, 255);
            }
        }
    }

    private void PredictDc(byte[] dst, int d, int size, bool smoothEdges)
    {
        int sum = size;
        for (int i = 1; i <= size; i++) sum += _top[i] + _left[i];
        int dc = sum >> _log2 + 1;
        dst.AsSpan(d, size * size).Fill((byte)dc);
        if (!smoothEdges) return;
        for (int i = 1; i < size; i++)
        {
            dst[d + i] = (byte)(_top[i + 1] + 3 * dc + 2 >> 2);
            dst[d + i * size] = (byte)(_left[i + 1] + 3 * dc + 2 >> 2);
        }
        dst[d] = (byte)(_left[1] + 2 * dc + _top[1] + 2 >> 2);
    }

    private static void PredictPlanar(byte[] top, byte[] left, byte[] dst, int d, int log2)
    {
        int size = 1 << log2, right = top[size + 1], bottom = left[size + 1];
        var ramp = Vector256.Create((short)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16);
        for (int x = 0; x < size; x += 16)
        {
            // All sums are below 64 * 255.
            Vector256<short> above = Simd.Widen16(Simd.Load16(top, x + 1)), column = (above << log2) + Vector256.Create((short)size), step = Vector256.Create((short)bottom) - above;
            Vector256<short> weight = ramp + Vector256.Create((short)x);
            for (int y = 0; y < size; y++)
            {
                int l = left[y + 1];
                column += step;
                Vector256<short> row = Vector256.Create((short)(l << log2)) + weight * Vector256.Create((short)(right - l));
                Store(dst, d + y * size + x, Simd.PackUs(row + column >>> log2 + 1), size);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte[] dst, int i, Vector128<byte> v, int size)
    {
        if (size >= 16) Simd.Store16(dst, i, v);
        else if (size == 8) Simd.Store8(dst, i, v);
        else Simd.Store4(dst, i, v);
    }

    private void PredictAngular(int mode, byte[] top, byte[] left, byte[] dst, int d, int size)
    {
        bool vertical = mode >= 18;
        int displacement = Displacements[mode];
        byte[] main = vertical ? top : left, side = vertical ? left : top;
        int zero = 1; // index of the pixel next to the first one of the block
        if (displacement < 0)
        {
            // Continue the main row to the left with pixels of the other side.
            byte[] line = _line;
            zero = size;
            main.AsSpan(0, size + 1).CopyTo(line.AsSpan(size - 1));
            int inverse = InverseDisplacements[vertical ? 25 - mode : mode - 11], position = 128;
            for (int x = -2; x >= size * displacement >> 5; x--)
            {
                position += inverse;
                line[x + size] = side[position >> 8];
            }
            main = line;
        }
        PredictRows(main, zero, displacement, dst, d, size);
    }

    /// <summary>Two weights as signed bytes for <see cref="Avx2.MultiplyAddAdjacent(Vector256{byte}, Vector256{sbyte})"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short WeightPair(int position) => (short)(32 - (position & 31) | (position & 31) << 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Interpolate(Vector256<byte> a, Vector256<byte> b, Vector256<sbyte> weights)
    {
        Vector256<short> round = Vector256.Create((short)16);
        Vector256<short> low = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), weights) + round >> 5, high = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), weights) + round >> 5;
        return Avx2.PackUnsignedSaturate(low, high);
    }

    private static void PredictRowsAvx2(byte[] main, int zero, int displacement, byte[] dst, int d, int size)
    {
        if (size == 32)
        {
            for (int y = 0, position = displacement; y < size; y++, d += size, position += displacement)
            {
                ReadOnlySpan<byte> from = main.AsSpan(zero + (position >> 5), 33);
                Interpolate(Vector256.Create(from), Vector256.Create(from[1..]), Vector256.Create(WeightPair(position)).AsSByte()).CopyTo(dst.AsSpan(d, 32));
            }
            return;
        }
        for (int y = 0, position = displacement; y < size; y += 2, d += 2 * size)
        {
            int next = position + displacement, at = zero + (position >> 5), nextAt = zero + (next >> 5);
            var weights = Vector256.Create(Vector128.Create(WeightPair(position)), Vector128.Create(WeightPair(next))).AsSByte();
            if (size == 16)
            {
                Vector256<byte> rows = Interpolate(Vector256.Create(Simd.Load16(main, at), Simd.Load16(main, nextAt)), Vector256.Create(Simd.Load16(main, at + 1), Simd.Load16(main, nextAt + 1)), weights);
                rows.CopyTo(dst.AsSpan(d, 32));
            }
            else
            {
                var pairs = Vector256.Create(Simd.ZipLow(Simd.Load16(main, at), Simd.Load16(main, at + 1)), Simd.ZipLow(Simd.Load16(main, nextAt), Simd.Load16(main, nextAt + 1)));
                Vector256<short> sum = Avx2.MultiplyAddAdjacent(pairs, weights) + Vector256.Create((short)16) >> 5;
                Vector128<byte> rows = Sse2.PackUnsignedSaturate(sum.GetLower(), sum.GetUpper());
                if (size == 8) Simd.Store16(dst, d, rows);
                else Simd.Store8(dst, d, Vector128.Shuffle(rows.AsInt32(), Vector128.Create(0, 2, 1, 3)).AsByte());
            }
            position = next + displacement;
        }
    }

    private static void PredictRows(byte[] main, int zero, int displacement, byte[] dst, int d, int size)
    {
        if (Avx2.IsSupported)
        {
            PredictRowsAvx2(main, zero, displacement, dst, d, size);
            return;
        }
        int position = 0;
        for (int y = 0; y < size; y++, d += size)
        {
            position += displacement;
            int at = zero + (position >> 5), fraction = position & 31;
            if (fraction == 0)
            {
                main.AsSpan(at, size).CopyTo(dst.AsSpan(d, size));
                continue;
            }
            var weight = Vector256.Create((short)fraction);
            for (int x = 0; x < size; x += 16)
            {
                Vector256<short> a = Simd.Widen16(Simd.Load16(main, at + x)), b = Simd.Widen16(Simd.Load16(main, at + x + 1));
                Store(dst, d + x, Simd.PackUs((a << 5) + (b - a) * weight + Vector256.Create((short)16) >> 5), size);
            }
        }
    }

    public static void Transpose(byte[] src, byte[] dst, int d, int size)
    {
        if (size == 4)
        {
            Vector128<byte> v = Simd.Load16(src, 0);
            Vector128<byte> a = Simd.ZipLow(v, Vector128.Shuffle(v, Vector128.Create((byte)8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3, 4, 5, 6, 7)));
            Simd.Store16(dst, d, Simd.ZipLow(a, Vector128.Shuffle(a, Vector128.Create((byte)8, 9, 10, 11, 12, 13, 14, 15, 0, 1, 2, 3, 4, 5, 6, 7))));
            return;
        }
        for (int y = 0; y < size; y += 8)
        {
            for (int x = 0; x < size; x += 8) Transpose8(src, y * size + x, dst, d + x * size + y, size);
        }
    }

    private static void Transpose8(byte[] src, int s, byte[] dst, int d, int stride)
    {
        Vector128<byte> a = Simd.ZipLow(Simd.Load8(src, s), Simd.Load8(src, s + 4 * stride)), b = Simd.ZipLow(Simd.Load8(src, s + stride), Simd.Load8(src, s + 5 * stride));
        Vector128<byte> c = Simd.ZipLow(Simd.Load8(src, s + 2 * stride), Simd.Load8(src, s + 6 * stride)), e = Simd.ZipLow(Simd.Load8(src, s + 3 * stride), Simd.Load8(src, s + 7 * stride));
        Vector128<byte> ac0 = Simd.ZipLow(a, c), ac1 = Simd.ZipHigh(a, c), be0 = Simd.ZipLow(b, e), be1 = Simd.ZipHigh(b, e);
        Vector128<byte> r01 = Simd.ZipLow(ac0, be0), r23 = Simd.ZipHigh(ac0, be0), r45 = Simd.ZipLow(ac1, be1), r67 = Simd.ZipHigh(ac1, be1);
        StoreTwo(r01, d);
        StoreTwo(r23, d + 2 * stride);
        StoreTwo(r45, d + 4 * stride);
        StoreTwo(r67, d + 6 * stride);

        void StoreTwo(Vector128<byte> v, int at)
        {
            v.GetLower().CopyTo(dst.AsSpan(at, 8));
            v.GetUpper().CopyTo(dst.AsSpan(at + stride, 8));
        }
    }
}
