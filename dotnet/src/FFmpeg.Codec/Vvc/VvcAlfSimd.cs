// AVX2 versions of the adaptive loop filter in VvcDspFilter.cs, port of libavcodec/vvc/filter_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.CPort;
using FFmpeg.Codec.Dsp;
using static FFmpeg.Codec.Vvc.Vvc;

namespace FFmpeg.Codec.Vvc;

internal sealed partial class VvcDsp<P>
{
    /// <summary>Two times the difference to the current sample, clipped; the sum of both.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Clipped(byte[] s, int a, int b, Vector256<short> cur, Vector256<short> clip)
    {
        var neg = -clip;
        return Vector256.Min(Vector256.Max(Load(s, a) - cur, neg), clip) + Vector256.Min(Vector256.Max(Load(s, b) - cur, neg), clip);
    }

    /// <summary>Adds the rounded sum to the samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> AlfRound(Vector256<short> cur, Vector256<int> lo, Vector256<int> hi, int shift)
    {
        var round = Vector256.Create(1 << (shift - 1));
        return Avx2.AddSaturate(cur, Avx2.PackSignedSaturate((lo + round) >> shift, (hi + round) >> shift));
    }

    /// <summary>The offsets of the rows above and below, which are repeated at the virtual boundary (first line below it: <paramref name="vb"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AlfReach(int y, int vb, int max) => Math.Min(max, y < vb ? vb - 1 - y : y - vb);

    /// <summary>For each class and transposition (4 * class + transposition) 12 coefficients and, from the 16th element on, 12 clip values.</summary>
    private readonly short[] _alfEntries = new short[100 * 32];
    /// <summary>Shuffles of the first 8 and of the last 4 of 12 values for the four transpositions.</summary>
    private static readonly byte[] s_alfFirst = MakeAlfShuffle(0, 8), s_alfLast = MakeAlfShuffle(8, 12);

    private static byte[] MakeAlfShuffle(int from, int to)
    {
        var t = new byte[4 * 32];
        t.AsSpan().Fill(0x80);
        for (int i = 0; i < 48; i++)
        {
            int j = AlfPermutation[i], o = 32 * (i / 12) + 2 * (i % 12);
            if (j >= from && j < to) (t[o], t[o + 1]) = ((byte)(2 * (j - from)), (byte)(2 * (j - from) + 1));
        }
        return t;
    }

    /// <summary>Entry for each 4x4 block of the current coding tree block; a few more are written at the end.</summary>
    private readonly int[] _alfEntry = new int[1024 + 8];
    /// <summary>For 16 (or 32) samples and each of the 6 pairs of taps: clip values of the first and of the second one, coefficients for the low and the high half.</summary>
    private readonly short[] _alfTaps = new short[6 * 128];
    /// <summary>Distance of the samples of each tap to the current one, and the distance of the rows it is made for.</summary>
    private readonly int[] _alfOffset = new int[12];

    internal override bool FilterClassified(HPtr<byte> dst, int dStride, HPtr<byte> src, int sStride, int width, int height, ReadOnlySpan<short> coeffSet,
        ReadOnlySpan<byte> clipIdxSet, ReadOnlySpan<byte> classToFilt, int vb)
    {
        if (!Simd256) return false;
        byte[] d = dst.A!, s = src.A!;
        ClassifyAvx2(_alfEntry, s, src.O, sStride, width, height, vb);
        AlfMakeEntries(coeffSet, clipIdxSet, classToFilt);
        for (int y = 0, k = 0; y < height; y += 4, k += width >> 2)
        {
            var entries = _alfEntry.AsSpan(k, width >> 2);
            for (int x = 0; x < width; x += 16, entries = entries.Length > 4 ? entries[4..] : default)
            {
                if (Simd512 && width - x >= 32)
                {
                    AlfMakeTaps512(entries[..8]);
                    AlfLumaRows512(d, dst.O + y * dStride + x * P.Size, dStride, s, src.O + y * sStride + x * P.Size, sStride, y, vb);
                    entries = entries[4..];
                    x += 16;
                    continue;
                }
                AlfMakeTaps(entries);
                AlfLumaRows(d, dst.O + y * dStride + x * P.Size, dStride, s, src.O + y * sStride + x * P.Size, sStride, y, vb, width - x);
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AlfMakeEntries(ReadOnlySpan<short> coeffSet, ReadOnlySpan<byte> clipIdxSet, ReadOnlySpan<byte> classToFilt)
    {
        // the clip values as 16 bit elements: 1 << depth - (0, 3, 5 or 7)
        var clips = Vector128.Create((short)(1 << P.Depth), (short)(1 << P.Depth - 3), (short)(1 << P.Depth - 5), (short)(1 << P.Depth - 7), 0, 0, 0, 0).AsByte();
        ReadOnlySpan<byte> first = s_alfFirst, last = s_alfLast;
        Span<short> to = _alfEntries;
        for (int c = 0; c < 25; c++)
        {
            var coeff = coeffSet.Slice(classToFilt[c] * 12, 12);
            Vector128<byte> f0 = Vector128.Create(coeff).AsByte(), f1 = Sse2.ShiftRightLogical128BitLane(Vector128.Create(coeff[4..]).AsByte(), 8);
            var index = clipIdxSet.Slice(c * 12, 12);
            Vector128<byte> i0 = Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(index)).AsByte(), i1 = Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(index[8..])).AsByte();
            Vector128<byte> c0 = Clip(clips, i0), c1 = Clip(clips, i1);
            Vector256<byte> ff0 = Vector256.Create(f0, f0), ff1 = Vector256.Create(f1, f1), cc0 = Vector256.Create(c0, c0), cc1 = Vector256.Create(c1, c1);
            for (int i = 0; i < 4; i++)
            {
                Vector256<byte> m0 = Vector256.Create(first.Slice(32 * i, 32)), m1 = Vector256.Create(last.Slice(32 * i, 32));
                var entry = to.Slice((4 * c + i) * 32, 32);
                (Avx2.Shuffle(ff0, m0) | Avx2.Shuffle(ff1, m1)).AsInt16().CopyTo(entry);
                (Avx2.Shuffle(cc0, m0) | Avx2.Shuffle(cc1, m1)).AsInt16().CopyTo(entry[16..]);
            }
        }

        static Vector128<byte> Clip(Vector128<byte> values, Vector128<byte> index)
        {
            var i = Sse2.UnpackLow(index & Vector128.Create((byte)3), Vector128<byte>.Zero).AsInt16();
            return Ssse3.Shuffle(values, (i * Vector128.Create((short)0x0202) + Vector128.Create((short)0x0100)).AsByte());
        }
    }

    /// <summary>Spreads the values of up to four horizontally adjacent blocks over their 16 columns.</summary>
    private void AlfMakeTaps(ReadOnlySpan<int> blocks)
    {
        int last = blocks.Length - 1;
        ReadOnlySpan<short> e = _alfEntries;
        ReadOnlySpan<short> e0 = e.Slice(blocks[0] * 32, 32), e1 = e.Slice(blocks[Math.Min(1, last)] * 32, 32);
        ReadOnlySpan<short> e2 = e.Slice(blocks[Math.Min(2, last)] * 32, 32), e3 = e.Slice(blocks[Math.Min(3, last)] * 32, 32);
        var (f0, f1, f2) = Transpose(Vector256.Create(e0), Vector256.Create(e1), Vector256.Create(e2), Vector256.Create(e3));
        var (c0, c1, c2) = Transpose(Vector256.Create(e0[16..]), Vector256.Create(e1[16..]), Vector256.Create(e2[16..]), Vector256.Create(e3[16..]));
        var t = _alfTaps.AsSpan(0, 6 * 64);
        Spread(t[..128], f0, c0);
        Spread(t.Slice(128, 128), f1, c1);
        Spread(t.Slice(256, 128), f2, c2);

        // four values of each of the four blocks at a time
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector256<long>, Vector256<long>, Vector256<long>) Transpose(Vector256<short> a, Vector256<short> b, Vector256<short> c, Vector256<short> d)
        {
            Vector256<long> l0 = Avx2.UnpackLow(a.AsInt64(), b.AsInt64()), l1 = Avx2.UnpackLow(c.AsInt64(), d.AsInt64());
            Vector256<long> h0 = Avx2.UnpackHigh(a.AsInt64(), b.AsInt64()), h1 = Avx2.UnpackHigh(c.AsInt64(), d.AsInt64());
            return (Avx2.Permute2x128(l0, l1, 0x20), Avx2.Permute2x128(h0, h1, 0x20), Avx2.Permute2x128(l0, l1, 0x31));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Spread(Span<short> t, Vector256<long> f, Vector256<long> c)
        {
            Vector256<byte> v = c.AsByte(), one = AlfFirstClip, two = Vector256.Create((byte)2);
            Avx2.Shuffle(v, one).AsInt16().CopyTo(t);
            Avx2.Shuffle(v, one += two).AsInt16().CopyTo(t[16..]);
            Avx2.Shuffle(f.AsInt32(), 0x00).AsInt16().CopyTo(t[32..]);
            Avx2.Shuffle(f.AsInt32(), 0xAA).AsInt16().CopyTo(t[48..]);
            Avx2.Shuffle(v, one += two).AsInt16().CopyTo(t[64..]);
            Avx2.Shuffle(v, one + two).AsInt16().CopyTo(t[80..]);
            Avx2.Shuffle(f.AsInt32(), 0x55).AsInt16().CopyTo(t[96..]);
            Avx2.Shuffle(f.AsInt32(), 0xFF).AsInt16().CopyTo(t[112..]);
        }
    }

    /// <summary>Repeats the first of the four values of each of two blocks.</summary>
    private static Vector256<byte> AlfFirstClip => Vector256.Create(0x0100010001000100, 0x0908090809080908, 0x0100010001000100, 0x0908090809080908).AsByte();

    /// <summary>The same for eight blocks and 32 columns.</summary>
    private void AlfMakeTaps512(ReadOnlySpan<int> blocks)
    {
        ReadOnlySpan<short> e = _alfEntries;
        blocks = blocks[..8];
        Vector512<long> a = Entry(e, blocks[0]), b = Entry(e, blocks[1]), c = Entry(e, blocks[2]), d = Entry(e, blocks[3]);
        Vector512<long> l0 = Avx512F.UnpackLow(a, b), h0 = Avx512F.UnpackHigh(a, b), l1 = Avx512F.UnpackLow(c, d), h1 = Avx512F.UnpackHigh(c, d);
        (a, b, c, d) = (Entry(e, blocks[4]), Entry(e, blocks[5]), Entry(e, blocks[6]), Entry(e, blocks[7]));
        Vector512<long> l2 = Avx512F.UnpackLow(a, b), h2 = Avx512F.UnpackHigh(a, b), l3 = Avx512F.UnpackLow(c, d), h3 = Avx512F.UnpackHigh(c, d);
        // quarters 0 and 1 have coefficients, 2 and 3 clip values
        Vector512<long> f0 = Avx512F.Shuffle4x128(l0, l1, 0x44), f1 = Avx512F.Shuffle4x128(l2, l3, 0x44);
        Vector512<long> c0 = Avx512F.Shuffle4x128(l0, l1, 0xEE), c1 = Avx512F.Shuffle4x128(l2, l3, 0xEE);
        var t = _alfTaps.AsSpan(0, 6 * 128);
        Spread(t[..256], Avx512F.Shuffle4x128(f0, f1, 0x88), Avx512F.Shuffle4x128(c0, c1, 0x88));
        Spread(t.Slice(256, 256), Avx512F.Shuffle4x128(Avx512F.Shuffle4x128(h0, h1, 0x44), Avx512F.Shuffle4x128(h2, h3, 0x44), 0x88),
            Avx512F.Shuffle4x128(Avx512F.Shuffle4x128(h0, h1, 0xEE), Avx512F.Shuffle4x128(h2, h3, 0xEE), 0x88));
        Spread(t.Slice(512, 256), Avx512F.Shuffle4x128(f0, f1, 0xDD), Avx512F.Shuffle4x128(c0, c1, 0xDD));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector512<long> Entry(ReadOnlySpan<short> e, int i) => Vector512.Create(e.Slice(i * 32, 32)).AsInt64();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Spread(Span<short> t, Vector512<long> f, Vector512<long> c)
        {
            Vector512<byte> v = c.AsByte(), one = Vector512.Create(AlfFirstClip, AlfFirstClip), two = Vector512.Create((byte)2);
            Avx512BW.Shuffle(v, one).AsInt16().CopyTo(t);
            Avx512BW.Shuffle(v, one += two).AsInt16().CopyTo(t[32..]);
            Avx512F.Shuffle(f.AsInt32(), 0x00).AsInt16().CopyTo(t[64..]);
            Avx512F.Shuffle(f.AsInt32(), 0xAA).AsInt16().CopyTo(t[96..]);
            Avx512BW.Shuffle(v, one += two).AsInt16().CopyTo(t[128..]);
            Avx512BW.Shuffle(v, one + two).AsInt16().CopyTo(t[160..]);
            Avx512F.Shuffle(f.AsInt32(), 0x55).AsInt16().CopyTo(t[192..]);
            Avx512F.Shuffle(f.AsInt32(), 0xFF).AsInt16().CopyTo(t[224..]);
        }
    }

    /// <summary>Four rows of 16 samples (or <paramref name="n"/>, if that is less).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AlfLumaRows(byte[] d, int o, int dStride, byte[] s, int p, int stride, int y, int vb, int n)
    {
        int made = -1;
        for (int end = y + 4; y < end; y++, o += dStride, p += stride)
        {
            int reach = AlfReach(y, vb, 3);
            if (reach != made) AlfMakeOffsets(made = reach, stride);
            ReadOnlySpan<int> offset = _alfOffset;
            ReadOnlySpan<short> t = _alfTaps;
            var cur = Load(s, p);
            Vector256<int> lo = default, hi = default;
            while (offset.Length >= 2 && t.Length >= 64)
            {
                int oa = offset[0], ob = offset[1];
                Vector256<short> ca = Vector256.Create(t), cb = Vector256.Create(t[16..]), na = -ca, nb = -cb;
                var a = Vector256.Min(Vector256.Max(Load(s, p + oa) - cur, na), ca) + Vector256.Min(Vector256.Max(Load(s, p - oa) - cur, na), ca);
                var b = Vector256.Min(Vector256.Max(Load(s, p + ob) - cur, nb), cb) + Vector256.Min(Vector256.Max(Load(s, p - ob) - cur, nb), cb);
                lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, b), Vector256.Create(t[32..]));
                hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, b), Vector256.Create(t[48..]));
                offset = offset[2..];
                t = t[64..];
            }
            StoreClipped(d, o, AlfRound(cur, lo, hi, y == vb || y == vb - 1 ? 10 : 7), n);
        }
    }

    /// <summary>Four rows of 32 samples.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AlfLumaRows512(byte[] d, int o, int dStride, byte[] s, int p, int stride, int y, int vb)
    {
        int made = -1;
        for (int end = y + 4; y < end; y++, o += dStride, p += stride)
        {
            int reach = AlfReach(y, vb, 3);
            if (reach != made) AlfMakeOffsets(made = reach, stride);
            ReadOnlySpan<int> offset = _alfOffset;
            ReadOnlySpan<short> t = _alfTaps;
            var cur = Load32(s, p);
            Vector512<int> lo = default, hi = default;
            while (offset.Length >= 2 && t.Length >= 128)
            {
                int oa = offset[0], ob = offset[1];
                Vector512<short> ca = Vector512.Create(t), cb = Vector512.Create(t[32..]), na = -ca, nb = -cb;
                var a = Vector512.Min(Vector512.Max(Load32(s, p + oa) - cur, na), ca) + Vector512.Min(Vector512.Max(Load32(s, p - oa) - cur, na), ca);
                var b = Vector512.Min(Vector512.Max(Load32(s, p + ob) - cur, nb), cb) + Vector512.Min(Vector512.Max(Load32(s, p - ob) - cur, nb), cb);
                lo += Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(a, b), Vector512.Create(t[64..]));
                hi += Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(a, b), Vector512.Create(t[96..]));
                offset = offset[2..];
                t = t[128..];
            }
            int shift = y == vb || y == vb - 1 ? 10 : 7;
            var round = Vector512.Create(1 << (shift - 1));
            var v = Avx512BW.AddSaturate(cur, Avx512BW.PackSignedSaturate((lo + round) >> shift, (hi + round) >> shift));
            if (P.Size == 1) Avx512BW.ConvertToVector256ByteWithSaturation(Vector512.Max(v, Vector512<short>.Zero).AsUInt16()).CopyTo(d.AsSpan(o));
            else Vector512.Min(Vector512.Max(v, Vector512<short>.Zero), Vector512.Create((short)((1 << P.Depth) - 1))).AsByte().CopyTo(d.AsSpan(o));
        }
    }

    private void AlfMakeOffsets(int reach, int stride)
    {
        int r1 = Math.Min(1, reach) * stride, r2 = Math.Min(2, reach) * stride, r3 = reach * stride, one = P.Size;
        ReadOnlySpan<int> offsets = [r3, r2 + one, r2, r2 - one, r1 + 2 * one, r1 + one, r1, r1 - one, r1 - 2 * one, 3 * one, 2 * one, one];
        offsets.CopyTo(_alfOffset);
    }

    private static void AlfFilterChromaAvx2(byte[] d, int dO, int dStride, byte[] s, int sO, int sStride, int width, int height, ReadOnlySpan<short> f, ReadOnlySpan<short> c, int vb)
    {
        f = f[..6];
        c = c[..6];
        Vector256<short> f01 = Pair(f[0], f[1]), f23 = Pair(f[2], f[3]), f45 = Pair(f[4], f[5]);
        Vector256<short> c0 = Vector256.Create(c[0]), c1 = Vector256.Create(c[1]), c2 = Vector256.Create(c[2]);
        Vector256<short> c3 = Vector256.Create(c[3]), c4 = Vector256.Create(c[4]), c5 = Vector256.Create(c[5]);
        int b1 = P.Size, b2 = 2 * P.Size;
        for (int y = 0; y < height; y++, dO += dStride, sO += sStride)
        {
            int reach = AlfReach(y, vb, 2), shift = y == vb || y == vb - 1 ? 10 : 7;
            int r1 = Math.Min(1, reach) * sStride, r2 = reach * sStride;
            for (int x = 0; x < width; x += 16)
            {
                int p0 = sO + x * P.Size, p1 = p0 + r1, p2 = p0 - r1;
                var cur = Load(s, p0);
                Vector256<short> a = Clipped(s, p0 + r2, p0 - r2, cur, c0), b = Clipped(s, p1 + b1, p2 - b1, cur, c1);
                Vector256<int> lo = Madd(Avx2.UnpackLow(a, b), f01), hi = Madd(Avx2.UnpackHigh(a, b), f01);
                (a, b) = (Clipped(s, p1, p2, cur, c2), Clipped(s, p1 - b1, p2 + b1, cur, c3));
                lo += Madd(Avx2.UnpackLow(a, b), f23);
                hi += Madd(Avx2.UnpackHigh(a, b), f23);
                (a, b) = (Clipped(s, p0 + b2, p0 - b2, cur, c4), Clipped(s, p0 + b1, p0 - b1, cur, c5));
                lo += Madd(Avx2.UnpackLow(a, b), f45);
                hi += Madd(Avx2.UnpackHigh(a, b), f45);
                StoreClipped(d, dO + x * P.Size, AlfRound(cur, lo, hi, shift), width - x);
            }
        }
    }

    /// <summary>One row of the cross component filter, for luma with the same horizontal resolution.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AlfCcRowFullAvx2(byte[] d, int o, byte[] s, int s0, int s1, int s2, int s3, int width, ReadOnlySpan<short> f, int center)
    {
        f = f[..7];
        Vector256<short> fa = Pair(f[0], f[6]), fb = Pair(f[1], -center), fc = Pair(f[2], f[5]), fd = Pair(f[3], f[4]);
        Vector256<int> round = Vector256.Create(64);
        Vector256<short> max = Vector256.Create((short)((1 << (P.Depth - 1)) - 1)), min = ~max;
        int one = P.Size, step = 16 * P.Size;
        for (; width > 0; width -= 16, o += step, s0 += step, s1 += step, s2 += step, s3 += step)
        {
            Vector256<int> lo = round, hi = round;
            CcTaps(ref lo, ref hi, Load(s, s0), Load(s, s3), fa);
            CcTaps(ref lo, ref hi, Load(s, s1 - one), Load(s, s1), fb);
            CcTaps(ref lo, ref hi, Load(s, s1 + one), Load(s, s2 + one), fc);
            CcTaps(ref lo, ref hi, Load(s, s2 - one), Load(s, s2), fd);
            var v = Vector256.Min(Vector256.Max(Avx2.PackSignedSaturate(lo >> 7, hi >> 7), min), max);
            var cur = width >= 16 ? Load(d, o) : LoadPart(d, o, width);
            StoreClipped(d, o, cur + v, width);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CcTaps(ref Vector256<int> lo, ref Vector256<int> hi, Vector256<short> a, Vector256<short> b, Vector256<short> f)
    {
        lo += Madd(Avx2.UnpackLow(a, b), f);
        hi += Madd(Avx2.UnpackHigh(a, b), f);
    }

    /// <summary>Less than 16 samples, for the right edge of the picture.</summary>
    private static Vector256<short> LoadPart(byte[] a, int o, int n)
    {
        Vector256<short> v = default;
        for (int x = 0; x < n; x++) v = v.WithElement(x, (short)P.Get(a, o + x * P.Size));
        return v;
    }

    /// <summary>One row of the cross component filter, for luma with twice the horizontal resolution.</summary>
    private static void AlfCcRowAvx2(byte[] d, int o, byte[] s, int s0, int s1, int s2, int s3, int width, ReadOnlySpan<short> f, int center)
    {
        f = f[..7];
        Vector256<short> fa = Pair(f[0], f[6]), fb = Pair(f[1], -center), fc = Pair(f[2], f[5]), fd = Pair(f[3], f[4]);
        Vector256<int> round = Vector256.Create(64), max = Vector256.Create((1 << (P.Depth - 1)) - 1), min = ~max;
        for (int x = 0; x < width; x += 8, s0 += 16 * P.Size, s1 += 16 * P.Size, s2 += 16 * P.Size, s3 += 16 * P.Size)
        {
            var sum = Madd(Avx2.Blend(Load(s, s0), (Load(s, s3).AsInt32() << 16).AsInt16(), 0xAA), fa) + Madd(Load(s, s1 - P.Size), fb) +
                Madd(Avx2.Blend(Load(s, s1 + P.Size), (Load(s, s2 + P.Size).AsInt32() << 16).AsInt16(), 0xAA), fc) + Madd(Load(s, s2 - P.Size), fd);
            sum = Vector256.Min(Vector256.Max((sum + round) >> 7, min), max);
            var v = Avx2.PackSignedSaturate(sum.GetLower().ToVector256(), sum.GetUpper().ToVector256()).GetLower();
            int n = Math.Min(8, width - x), p = o + x * P.Size;
            var cur = P.Size == 1 ? Simd.Widen8(Simd.Load8(d, p)) : Simd.Load16(d, p).AsInt16();
            StoreClipped(d, p, (cur + v).ToVector256(), n);
        }
    }

    private readonly short[] _gradient = new short[4 * GradientPlane];
    private const int GradientStride = 160, GradientPlane = 68 * GradientStride;

    /// <summary>alf_classify: 4 * class + transposition for each 4x4 block, from the second derivatives in four directions around it.</summary>
    private void ClassifyAvx2(Span<int> entries, byte[] s, int o, int stride, int width, int height, int vb)
    {
        o -= 3 * stride + 2 * P.Size;
        for (int y = 0, q = 0; y < height + 4; y += 2, q += GradientStride, o += 2 * stride)
        {
            int s1 = o + stride, s2 = s1 + stride;
            AlfGradients(q, s, y == vb + 2 ? s1 : o, s1, s2, y == vb ? s2 : s2 + stride, width + 4);
        }
        for (int y = 0; y < height; y += 4, entries = entries[(width >> 2)..])
        {
            // rows of gradients around the block; those on the other side of the virtual boundary do not count
            int q = (y >> 1) * GradientStride;
            bool partial = y + 4 == vb || y == vb;
            if (y == vb) q += GradientStride;
            for (int k = 0; k < 4; k++) AlfSums(_alfSums.AsSpan(40 * k, 40), _gradient.AsSpan(q + k * GradientPlane, 4 * GradientStride), width + 4, partial);
            AlfClasses(entries, width >> 2, partial ? 3 : 2);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row(ReadOnlySpan<byte> s, int i) => P.Size == 1
        ? Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(i))) : Vector256.Create(s.Slice(i)).AsInt16();

    /// <summary>Absolute second derivatives of the even samples in row <paramref name="s1"/> and the odd ones in row <paramref name="s2"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AlfGradients(int q, byte[] s, int s0, int s1, int s2, int s3, int w)
    {
        int one = P.Size, step = 16 * P.Size;
        var g = _gradient.AsSpan(q, 3 * GradientPlane + GradientStride);
        for (int x = 0; x < w; x += 16, s0 += step, s1 += step, s2 += step, s3 += step, g = g[16..])
        {
            ReadOnlySpan<byte> r0 = s.AsSpan(s0 - one, step + 2 * one), r1 = s.AsSpan(s1 - one, step + 2 * one), r2 = s.AsSpan(s2 - one, step + 2 * one), r3 = s.AsSpan(s3 - one, step + 2 * one);
            Vector256<short> a0 = Row(r0, 0), a1 = Row(r0, one), a2 = Row(r0, 2 * one), b0 = Row(r1, 0), b1 = Row(r1, one), b2 = Row(r1, 2 * one);
            Vector256<short> c0 = Row(r2, 0), c1 = Row(r2, one), c2 = Row(r2, 2 * one), d0 = Row(r3, 0), d1 = Row(r3, one), d2 = Row(r3, 2 * one);
            var twice = Avx2.Blend(b1, c1, 0xAA) << 1;
            Vector256.Abs(twice - Avx2.Blend(a1 + c1, b1 + d1, 0xAA)).CopyTo(g);
            Vector256.Abs(twice - Avx2.Blend(b0 + b2, c0 + c2, 0xAA)).CopyTo(g[GradientPlane..]);
            Vector256.Abs(twice - Avx2.Blend(a0 + c2, b0 + d2, 0xAA)).CopyTo(g[(2 * GradientPlane)..]);
            Vector256.Abs(twice - Avx2.Blend(a2 + c0, b2 + d0, 0xAA)).CopyTo(g[(3 * GradientPlane)..]);
        }
    }

    private readonly int[] _alfSums = new int[4 * 40];

    /// <summary>Sums of 4 columns and 4 (or 3) rows of gradients.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AlfSums(Span<int> sums, ReadOnlySpan<short> g, int w, bool partial)
    {
        var ones = Vector256<short>.One;
        for (; w > 0; w -= 32)
        {
            // two gradients of at most 16380 fit in 16 bits
            Vector256<short> b0 = Vector256.Create(g[(2 * GradientStride)..]), b1 = Vector256.Create(g[(2 * GradientStride + 16)..]);
            if (!partial)
            {
                b0 += Vector256.Create(g[(3 * GradientStride)..]);
                b1 += Vector256.Create(g[(3 * GradientStride + 16)..]);
            }
            var v0 = Madd(Vector256.Create(g) + Vector256.Create(g[GradientStride..]), ones) + Madd(b0, ones);
            var v1 = Madd(Vector256.Create(g[16..]) + Vector256.Create(g[(GradientStride + 16)..]), ones) + Madd(b1, ones);
            Avx2.Permute4x64(Avx2.HorizontalAdd(v0, v1).AsInt64(), 0xD8).AsInt32().CopyTo(sums);
            sums = sums[8..];
            g = g[32..];
        }
    }

    /// <summary>alf_get_idx for a row of blocks.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AlfClasses(Span<int> entries, int n, int ac)
    {
        ReadOnlySpan<int> all = _alfSums;
        var variance = Vector256.Create((byte)0, 1, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3, 4, 0, 1, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3, 4);
        for (int x = 0; x < n; x += 8)
        {
            Vector256<int> vert = Around(all, x), horz = Around(all, x + 40), dig0 = Around(all, x + 80), dig1 = Around(all, x + 120);
            Vector256<int> hv1 = Vector256.Max(vert, horz), hv0 = Vector256.Min(vert, horz), d1 = Vector256.Max(dig0, dig1), d0 = Vector256.Min(dig0, dig1);
            // d1 * hv0 > hv1 * d0 with 64 bits
            var even = Vector256.GreaterThan(Avx2.Multiply(d1, hv0), Avx2.Multiply(hv1, d0)).AsInt32();
            var odd = Vector256.GreaterThan(Avx2.Multiply(High(d1), High(hv0)), Avx2.Multiply(High(hv1), High(d0))).AsInt32();
            var diagonal = Avx2.Blend(even, odd, 0xAA);
            Vector256<int> m1 = Avx2.BlendVariable(hv1, d1, diagonal), m0 = Avx2.BlendVariable(hv0, d0, diagonal);
            var activity = Vector256.Min((vert + horz) * Vector256.Create(ac) >> (P.Depth - 1), Vector256.Create(15));
            var c = Avx2.Shuffle(variance, activity.AsByte()).AsInt32() & Vector256.Create(255);
            Vector256<int> strong = Vector256.GreaterThan(m1 << 1, (m0 << 3) + m0), some = strong | Vector256.GreaterThan(m1, m0 << 1), five = Vector256.Create(5);
            c += (some & five) + (strong & five) + (Vector256.AndNot(some, diagonal) & Vector256.Create(10));
            c = (c << 2) + (Vector256.AndNot(Vector256.Create(2), Vector256.GreaterThan(dig0, dig1))) + Vector256.AndNot(Vector256<int>.One, Vector256.GreaterThan(vert, horz));
            c.CopyTo(entries[x..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> High(Vector256<int> v) => (v.AsInt64() >>> 32).AsInt32();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Around(ReadOnlySpan<int> sums, int x) => Vector256.Create(sums[x..]) + Vector256.Create(sums[(x + 1)..]);

    // ------------------------------------------------------------------ SAO

    /// <summary>Adds the element of a table with 5 entries that <paramref name="idx"/> selects.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> SaoAdd(Vector256<short> v, Vector256<short> idx, Vector256<byte> table) =>
        v + Avx2.Shuffle(table, (idx * Vector256.Create((short)0x0202) + Vector256.Create((short)0x0100)).AsByte()).AsInt16();

    private static void SaoEdgeAvx2(byte[] d, int o, int stride, byte[] s, int so, int sStride, int step, ReadOnlySpan<int> offsets, int w, int h)
    {
        var t = Vector128.Create((short)offsets[0], (short)offsets[1], (short)offsets[2], (short)offsets[3], (short)offsets[4], 0, 0, 0).AsByte();
        var table = Vector256.Create(t, t);
        var two = Vector256.Create((short)2);
        for (int y = 0; y < h; y++, o += stride, so += sStride)
            for (int x = 0; x < w; x += 16)
            {
                int p = so + x * P.Size;
                Vector256<short> c = Load(s, p), a = Load(s, p - step), b = Load(s, p + step);
                var idx = two + Avx2.CompareGreaterThan(a, c) - Avx2.CompareGreaterThan(c, a) + Avx2.CompareGreaterThan(b, c) - Avx2.CompareGreaterThan(c, b);
                StoreClipped(d, o + x * P.Size, SaoAdd(c, idx, table), w - x);
            }
    }

    private static void SaoBandAvx2(byte[] d, int o, int stride, byte[] s, int so, int sStride, ReadOnlySpan<short> offsets, int left, int w, int h)
    {
        var t = Vector128.Create(offsets[1], offsets[2], offsets[3], offsets[4], 0, 0, 0, 0).AsByte();
        var table = Vector256.Create(t, t);
        Vector256<short> first = Vector256.Create((short)left), mask = Vector256.Create((short)31), four = Vector256.Create((short)4);
        for (int y = 0; y < h; y++, o += stride, so += sStride)
            for (int x = 0; x < w; x += 16)
            {
                var v = Load(s, so + x * P.Size);
                StoreClipped(d, o + x * P.Size, SaoAdd(v, Vector256.Min((v >> (P.Depth - 5)) - first & mask, four), table), w - x);
            }
    }
}
