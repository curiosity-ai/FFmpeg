// Port of inner loops of libavcodec/{elbg,roqvideoenc}.c (LGPL-2.1-or-later).
// Hand-written replacements for translated loops that were more than twice as slow as C.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.CPort;

internal partial class Dsp
{
    /// <summary>All points and codebook entries are so small that differences fit in 16 and distances in 31 bits.</summary>
    private bool _smallRange;

    /// <summary>Called when the points or the codebook of ELBG are new; what it computes from them stays between their extremes.</summary>
    public void check_range(ELBGContext elbg, PS32 points, int numpoints)
    {
        _smallRange = elbg.dim <= 64 && Small(points.A.AsSpan(points.O, numpoints * elbg.dim * 4)) && Small(elbg.codebook.A.AsSpan(elbg.codebook.O, elbg.num_cb * elbg.dim * 4));

        static bool Small(ReadOnlySpan<byte> s)
        {
            uint high = 0;
            for (; s.Length >= 4; s = s[4..]) {
                int v = BinaryPrimitives.ReadInt32LittleEndian(s);
                high |= (uint)(v ^ v >> 31);
            }
            return high < 2048;
        }
    }

    /// <summary>The sum of the squared differences, for small values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Distance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int sum = 0;
        if (a.Length >= 32 && b.Length >= 32)
        {
            var acc = Vector256<int>.Zero;
            do
            {
                var d = Vector256.Create(a).AsInt32() - Vector256.Create(b).AsInt32();
                acc += d * d;
                a = a[32..];
                b = b[32..];
            } while (a.Length >= 32 && b.Length >= 32);
            sum = Vector256.Sum(acc);
        }
        if (a.Length >= 16 && b.Length >= 16)
        {
            var d = Vector128.Create(a).AsInt32() - Vector128.Create(b).AsInt32();
            sum += Vector128.Sum(d * d);
            a = a[16..];
            b = b[16..];
        }
        while (a.Length >= 4 && b.Length >= 4)
        {
            int d = BinaryPrimitives.ReadInt32LittleEndian(a) - BinaryPrimitives.ReadInt32LittleEndian(b);
            sum += d * d;
            a = a[4..];
            b = b[4..];
        }
        return sum;
    }

    /// <summary>The distance, or limit when that is smaller.</summary>
    public int distance_limited(PS32 a, PS32 b, int dim, int limit)
    {
        ReadOnlySpan<byte> p = a.A.AsSpan(a.O, dim * 4), q = b.A.AsSpan(b.O, dim * 4);
        if (_smallRange) return Math.Min(Distance(p, q), limit);
        int dist = 0;
        for (int i = 0; i < p.Length; i += 4)
        {
            long d = BinaryPrimitives.ReadInt32LittleEndian(p[i..]) - BinaryPrimitives.ReadInt32LittleEndian(q[i..]);
            d *= d;
            if (dist >= limit - d) return limit;
            dist += (int)d;
        }
        return dist;
    }

    /// <summary>Finds the codebook entry nearest to a point; best is where the search starts, and wins against equal ones.</summary>
    public int nearest_codebook(ELBGContext elbg, PS32 point, ref int best)
    {
        int dim = elbg.dim, n = elbg.num_cb, pick = best;
        int dist = distance_limited(point, elbg.codebook + best * dim, dim, int.MaxValue);
        if (!_smallRange)
        {
            for (int k = 0; k < n; k++)
            {
                int d = distance_limited(point, elbg.codebook + k * dim, dim, dist);
                if (d < dist) (dist, pick) = (d, k);
            }
            best = pick;
            return dist;
        }
        ReadOnlySpan<byte> p = point.A.AsSpan(point.O, dim * 4), book = elbg.codebook.A.AsSpan(elbg.codebook.O, n * dim * 4);
        int size = dim * 4;
        if (dim is 4 or 6)
        {
            // the values fit in 16 bits
            var v = Narrow(p);
            for (int k = 0; book.Length >= size; k++, book = book[size..])
            {
                var d = v - Narrow(book[..size]);
                int sum = Vector128.Sum(Simd.MulAddPairs(d, d));
                if (sum < dist) (dist, pick) = (sum, k);
            }
        }
        else
        {
            for (int k = 0; book.Length >= size; k++, book = book[size..])
            {
                int d = Distance(p, book[..size]);
                if (d < dist) (dist, pick) = (d, k);
            }
        }
        best = pick;
        return dist;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Narrow(ReadOnlySpan<byte> s) =>
            Vector128.Narrow(Vector128.Create(s).AsInt32(), s.Length >= 24 ? Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(s[16..])).AsInt32() : Vector128<int>.Zero);
    }
}

internal partial class RoqEnc
{
    public int eval_sse(PU8 a, PU8 b, int count) => Sse(a.A.AsSpan(a.O, count), b.A.AsSpan(b.O, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sse(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int sum = 0;
        while (a.Length >= 16 && b.Length >= 16)
        {
            Vector128<byte> x = Vector128.Create(a), y = Vector128.Create(b);
            Vector128<short> l = Vector128.WidenLower(x).AsInt16() - Vector128.WidenLower(y).AsInt16(), h = Vector128.WidenUpper(x).AsInt16() - Vector128.WidenUpper(y).AsInt16();
            sum += Vector128.Sum(Simd.MulAddPairs(l, l) + Simd.MulAddPairs(h, h));
            a = a[16..];
            b = b[16..];
        }
        if (a.Length >= 8 && b.Length >= 8)
        {
            var d = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(a)).AsByte()).AsInt16()
                - Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(b)).AsByte()).AsInt16();
            sum += Vector128.Sum(Simd.MulAddPairs(d, d));
            a = a[8..];
            b = b[8..];
        }
        for (int i = 0; i < a.Length && i < b.Length; i++)
        {
            int d = a[i] - b[i];
            sum += d * d;
        }
        return sum;
    }

    /// <summary>Luma counts four times.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int squared_diff_macroblock(PU8 a, PU8 b, int size)
    {
        if (size == 2)
        {
            ReadOnlySpan<byte> p = a.A.AsSpan(a.O, 12), q = b.A.AsSpan(b.O, 12);
            var x = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(p), BinaryPrimitives.ReadUInt32LittleEndian(p[8..])).AsByte();
            var y = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(q), BinaryPrimitives.ReadUInt32LittleEndian(q[8..])).AsByte();
            Vector128<short> l = Vector128.WidenLower(x).AsInt16() - Vector128.WidenLower(y).AsInt16(), h = Vector128.WidenUpper(x).AsInt16() - Vector128.WidenUpper(y).AsInt16();
            return Vector128.Sum(Simd.MulAddPairs(l, l * Vector128.Create(4, 4, 4, 4, 1, 1, 1, 1)) + Simd.MulAddPairs(h, h));
        }
        int n = size * size;
        ReadOnlySpan<byte> s = a.A.AsSpan(a.O, n * 3), t = b.A.AsSpan(b.O, n * 3);
        return 4 * Sse(s[..n], t[..n]) + Sse(s[n..], t[n..]);
    }
}
