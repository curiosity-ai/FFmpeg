// Port of the motion search of libavcodec/zmbvenc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.CPort;

internal partial class ZmbvEnc
{
    private readonly ushort[] _counts = new ushort[512];

    /// <summary>
    /// block_cmp: the entropy of the differences between two blocks. The caller has no use for one that is not below the limit, and all terms
    /// are positive, so it stops when the sum gets there.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Compare(ReadOnlySpan<byte> a, int strideA, ReadOnlySpan<byte> b, int strideB, int bytes, int rows, ReadOnlySpan<byte> scores, int limit, out bool different)
    {
        // Two sets of counters: the same value comes often twice in a row, and the second one had to wait for the first
        Span<ushort> even = _counts.AsSpan(0, 256), odd = _counts.AsSpan(256, 256);
        _counts.AsSpan().Clear();
        for (int y = 0; y < rows; y++)
        {
            ReadOnlySpan<byte> ra = a.Slice(y * strideA, bytes), rb = b.Slice(y * strideB, bytes);
            while (ra.Length >= 8 && rb.Length >= 8)
            {
                ulong x = BinaryPrimitives.ReadUInt64LittleEndian(ra) ^ BinaryPrimitives.ReadUInt64LittleEndian(rb);
                uint low = (uint)x, high = (uint)(x >> 32);
                even[(byte)low]++;
                even[(byte)(low >> 8)]++;
                even[(byte)(low >> 16)]++;
                even[(byte)(low >> 24)]++;
                odd[(byte)high]++;
                odd[(byte)(high >> 8)]++;
                odd[(byte)(high >> 16)]++;
                odd[(byte)(high >> 24)]++;
                ra = ra[8..];
                rb = rb[8..];
            }
            for (int i = 0; i < ra.Length && i < rb.Length; i++) even[(byte)(ra[i] ^ rb[i])]++;
        }
        for (int i = 0; i < 256; i += 16) (Vector256.Create<ushort>(even.Slice(i, 16)) + Vector256.Create<ushort>(odd.Slice(i, 16))).CopyTo(even.Slice(i, 16));
        different = even[0] < bytes * rows;
        if (!different) return 0;

        // Small differences have the largest terms. They are at both ends
        int sum = 0;
        for (int i = 0; i < 128 && sum < limit; i += 16) sum += Sum(even.Slice(i, 16), scores) + Sum(even.Slice(240 - i, 16), scores);
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum(ReadOnlySpan<ushort> counts, ReadOnlySpan<byte> scores)
    {
        if (Vector256.Create(counts) == Vector256<ushort>.Zero) return 0;
        int sum = 0;
        for (int i = 0; i + 4 <= counts.Length; i += 4)
            sum += Score(scores, counts[i]) + Score(scores, counts[i + 1]) + Score(scores, counts[i + 2]) + Score(scores, counts[i + 3]);
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Score(ReadOnlySpan<byte> scores, int count) => BinaryPrimitives.ReadInt32LittleEndian(scores.Slice(4 * count, 4));

    public int zmbv_me(ZmbvEncContext c, PU8 src, int sstride, PU8 prev, int pstride, int x, int y, ref int mx, ref int my, ref int xored)
    {
        int startX = mx, startY = my, bytes = Math.Min(16, c.avctx.width - x) * c.bypp, rows = Math.Min(16, c.avctx.height - y);
        ReadOnlySpan<byte> scores = c.score_tab.A.AsSpan(c.score_tab.O), now = src.A.AsSpan(src.O);
        mx = my = 0;
        int best = Compare(now, sstride, prev.A.AsSpan(prev.O), pstride, bytes, rows, scores, int.MaxValue, out bool different);
        xored = different ? 1 : 0;
        if (best == 0) return 0;

        // The vector of the block before, then all others
        if ((startX | startY) != 0 && Try(startX, startY, ref mx, ref my, ref xored, now)) return 0;
        for (int dy = -c.lrange; dy <= c.urange; dy++)
            for (int dx = -c.lrange; dx <= c.urange; dx++)
                if ((dx | dy) != 0 && (dx != startX || dy != startY) && Try(dx, dy, ref mx, ref my, ref xored, now)) return 0;
        return best;

        bool Try(int dx, int dy, ref int mx, ref int my, ref int xored, ReadOnlySpan<byte> now)
        {
            int score = Compare(now, sstride, prev.A.AsSpan(prev.O + dx * c.bypp + dy * pstride), pstride, bytes, rows, c.score_tab.A.AsSpan(c.score_tab.O), best, out bool different);
            if (score >= best) return false;
            (best, mx, my, xored) = (score, dx, dy, different ? 1 : 0);
            return score == 0;
        }
    }

    /// <summary>The differences of a row.</summary>
    private static void c2cs_xor(PU8 dst, PU8 a, PU8 b, int n)
    {
        ReadOnlySpan<byte> sa = a.Bytes(n), sb = b.Bytes(n);
        System.Numerics.Tensors.TensorPrimitives.Xor(sa, sb, dst.Bytes(n));
    }
}
