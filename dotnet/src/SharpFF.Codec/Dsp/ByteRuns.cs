// Port of libavcodec/rle.c for single bytes (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Dsp;

/// <summary>Runs of equal bytes for the run length encoders, from a bitmap of the bytes that equal their successor.</summary>
internal static class ByteRuns
{
    /// <summary>The number of bits that a load at any position of a bitmap gives at least.</summary>
    public const int WindowBits = 57;

    /// <summary>The size of the bitmap for n bytes.</summary>
    public static int BitmapSize(int n) => n / 8 + 64;

    /// <summary>
    /// ff_rle_encode for single bytes: runs of equal bytes, and groups of others that end where at least three equal bytes start.
    /// Counts are written as (count ^ xor) + add and count + rawAdd.
    /// </summary>
    public static int Encode(ReadOnlySpan<byte> src, Span<byte> dst, Span<byte> bitmap, int runXor, int runAdd, int rawAdd)
    {
        const int maxCount = 127;
        FindEqual(src, bitmap);
        ReadOnlySpan<byte> equal = bitmap;
        int o = 0;
        for (int x = 0, count; x < src.Length; x += count)
        {
            int max = Math.Min(maxCount, src.Length - x);
            ulong bits = Window(equal, x);
            if ((bits & 1) != 0)
            {
                count = Length(equal, x, max);
                dst[o + 1] = src[x];
                dst[o] = (byte)((count ^ runXor) + runAdd);
                o += 2;
                continue;
            }
            count = max;
            for (int i = 0; ; bits = Window(equal, x + i))
            {
                ulong run = bits & bits >> 1;
                if (run != 0)
                {
                    count = i + BitOperations.TrailingZeroCount(run);
                    break;
                }
                i += WindowBits - 1;
                if (i >= max - 2) break;
            }
            // two equal bytes at the end of the group are a run as well
            if (count >= max - 2) count = max >= 2 && (Window(equal, x + max - 2) & 1) != 0 ? max - 2 : max;
            dst[o] = (byte)(count + rawAdd);
            Copy(src, x, dst, o + 1, count);
            o += count + 1;
        }
        return o;
    }

    /// <summary>The number of equal bytes from x on, at most max.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Length(ReadOnlySpan<byte> bitmap, int x, int max)
    {
        int same = BitOperations.TrailingZeroCount(~Window(bitmap, x));
        if (same == WindowBits) same = LongLength(bitmap, x, max);
        return Math.Min(same + 1, max);
    }

    private static int LongLength(ReadOnlySpan<byte> bitmap, int x, int max)
    {
        int same = WindowBits;
        while (same < max)
        {
            int more = BitOperations.TrailingZeroCount(~Window(bitmap, x + same));
            same += more;
            if (more < WindowBits) break;
        }
        return same;
    }

    /// <summary>The first place from x on, before end, where at least 3 (or 4) equal bytes start; end if there is none.</summary>
    public static int Next(ReadOnlySpan<byte> bitmap, int x, int end, bool four)
    {
        while (x < end)
        {
            ulong bits = Window(bitmap, x);
            ulong run = bits & bits >> 1;
            if (four) run &= bits >> 2;
            if (run != 0) return x + BitOperations.TrailingZeroCount(run);
            x += WindowBits - 2;
        }
        return end;
    }

    /// <summary>Copies a group of bytes. Most have only a few, so it is 16 at once, also past the end if there is room.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Copy(ReadOnlySpan<byte> src, int at, Span<byte> dst, int to, int count)
    {
        if (count <= 16 && at + 16 <= src.Length && to + 16 <= dst.Length) Vector128.Create(src.Slice(at, 16)).CopyTo(dst.Slice(to, 16));
        else src.Slice(at, count).CopyTo(dst[to..]);
    }

    /// <summary>One of depth interleaved channels.</summary>
    public static void Channel(ReadOnlySpan<byte> src, Span<byte> dst, int depth)
    {
        if (depth == 1)
        {
            src[..dst.Length].CopyTo(dst);
            return;
        }
        int x = 0;
        if (depth == 3)
        {
            Vector128<byte> a = Vector128.Create((byte)0, 3, 6, 9, 12, 15, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255),
                b = Vector128.Create((byte)255, 255, 255, 255, 255, 255, 2, 5, 8, 11, 14, 255, 255, 255, 255, 255),
                c = Vector128.Create((byte)255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 1, 4, 7, 10, 13);
            for (; 3 * x + 48 <= src.Length && x + 16 <= dst.Length; x += 16)
            {
                var s = src.Slice(3 * x, 48);
                (Vector128.Shuffle(Vector128.Create(s[..16]), a) | Vector128.Shuffle(Vector128.Create(s.Slice(16, 16)), b)
                    | Vector128.Shuffle(Vector128.Create(s.Slice(32, 16)), c)).CopyTo(dst.Slice(x, 16));
            }
        }
        else if (depth == 4)
        {
            var low = Vector128.Create(255u);
            for (; 4 * x + 64 <= src.Length && x + 16 <= dst.Length; x += 16)
            {
                var s = src.Slice(4 * x, 64);
                Vector128<uint> a = Vector128.Create(s[..16]).AsUInt32() & low, b = Vector128.Create(s.Slice(16, 16)).AsUInt32() & low,
                    c = Vector128.Create(s.Slice(32, 16)).AsUInt32() & low, d = Vector128.Create(s.Slice(48, 16)).AsUInt32() & low;
                Vector128.Narrow(Vector128.Narrow(a, b), Vector128.Narrow(c, d)).CopyTo(dst.Slice(x, 16));
            }
        }
        for (; x < dst.Length; x++) dst[x] = src[depth * x];
    }

    /// <summary>The bits from x on; the topmost 7 may be missing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Window(ReadOnlySpan<byte> bitmap, int x) =>
        (BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(x >> 3, 8)) >> (x & 7)) & (1UL << 57) - 1;

    /// <summary>Bit i is set if src[i] == src[i + 1]; at least 128 zeros follow.</summary>
    public static void FindEqual(ReadOnlySpan<byte> src, Span<byte> bitmap)
    {
        int i = 0;
        for (; i + 65 <= src.Length; i += 64)
        {
            var s = src.Slice(i, 65);
            ulong m;
            if (Vector512.IsHardwareAccelerated) m = Vector512.Equals(Vector512.Create(s[..64]), Vector512.Create(s[1..])).ExtractMostSignificantBits();
            else
            {
                m = Vector256.Equals(Vector256.Create(s[..32]), Vector256.Create(s.Slice(1, 32))).ExtractMostSignificantBits()
                    | (ulong)Vector256.Equals(Vector256.Create(s.Slice(32, 32)), Vector256.Create(s.Slice(33, 32))).ExtractMostSignificantBits() << 32;
            }
            BinaryPrimitives.WriteUInt64LittleEndian(bitmap.Slice(i >> 3, 8), m);
        }
        ulong last = 0;
        for (int k = i; k + 1 < src.Length; k++) last |= (src[k] == src[k + 1] ? 1UL : 0) << (k - i);
        BinaryPrimitives.WriteUInt64LittleEndian(bitmap[(i >> 3)..], last);
        bitmap.Slice((i >> 3) + 8, 24).Clear();
    }
}
