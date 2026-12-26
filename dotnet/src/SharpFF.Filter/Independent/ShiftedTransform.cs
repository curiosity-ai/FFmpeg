// Deblocking by shifted transforms. Independent implementation (LGPL-2.1-or-later), not derived from a GPL file of FFmpeg.
// Sources: A. Nosratinia, "Enhancement of JPEG-compressed images by re-application of JPEG", J. VLSI Signal Process. 27 (2001): the mean over shifted
// grids of the picture that was transformed, quantised and transformed back. The transforms are those of libavcodec (LGPL: x86/fdct.c,
// jfdctint_template.c, simple_idct_template.c) through SharpFF.Codec, here for two blocks at once. The dither is the matrix of B. Bayer, "An optimum
// method for two-level rendition of continuous-tone pictures", IEEE ICC 1973. Which grids are used, thresholds, borders and the use of the
// dither were measured (dotnet/licences/independent-filters.md).
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dnxhd;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.MpegEncode;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Works on one plane. Samples and sums are kept in rows with a border of 8 samples on each side.</summary>
internal sealed class ShiftedTransform
{
    private const int N = 8, MaxLevel = 6;
    /// <summary>Rows of blocks end at even multiples of 8 samples; the vector code may work on one more block.</summary>
    private const int Border = 8, Spare = 16;

    /// <summary>For quality 0 to 6: the grids, as offsets 8 y + x of their blocks.</summary>
    private static readonly byte[][] s_grids =
    [
        [],
        [0, 36],
        [0, 18, 38, 52],
        [0, 13, 18, 31, 36, 41, 54, 59],
        [0, 4, 9, 13, 19, 23, 26, 30, 32, 36, 41, 45, 51, 55, 58, 62],
        [.. Enumerable.Range(0, 64).Where(static i => ((i >> 3) + i & 1) == 0).Select(static i => (byte)i)],
        [.. Enumerable.Range(0, 64).Select(static i => (byte)i)],
    ];

    /// <summary>An 8x8 matrix with the numbers 0 to 63.</summary>
    internal static readonly short[] Dither = Bayer();

    private readonly int _w, _h, _stride;
    private readonly bool _wide;
    private readonly short[] _source, _sum, _block = new short[64];
    private readonly int[] _wideSum;
    private readonly int[] _thresholds;
    private JoinedTransform? _joinedTransform;
    private JoinedTransform Joined => _joinedTransform ??= new(_stride);

    public ShiftedTransform(int w, int h, bool wide)
    {
        (_w, _h, _wide) = (w, h, wide);
        _stride = (w + 7 & ~7) + 2 * Border + Spare + 15 & ~15;
        _source = new short[_stride * ((h + 7 & ~7) + 2 * Border)];
        _sum = new short[wide ? 0 : _stride * 2 * N];
        _wideSum = new int[wide ? _stride * 2 * N : 0];
        _thresholds = new int[_stride / N];
    }

    private static short[] Bayer()
    {
        var m = new short[64];
        for (int i = 0; i < 64; i++)
            for (int bit = 0; bit < 3; bit++)
            {
                int x = i >> bit & 1, y = i >> 3 + bit & 1;
                m[i] |= (short)((x ^ y) << 5 - 2 * bit | x << 4 - 2 * bit);
            }
        return m;
    }

    private Span<short> Source(int y) => _source.AsSpan(y * _stride, _stride);

    private void Load(Frame f, int plane)
    {
        int right = (_w + 7 & ~7) + Border, bottom = (_h + 7 & ~7) + Border;
        for (int y = 0; y < _h; y++)
        {
            var d = Source(y + Border);
            if (_wide) Copy16(f.Row(plane, y, 2 * _w), d.Slice(Border, _w));
            else Widen(f.Row(plane, y, _w), d.Slice(Border, _w));
            for (int x = 0; x < Border; x++) d[Border - 1 - x] = d[Border + Mirror(-1 - x, _w)];
            for (int x = Border + _w; x < right + Border; x++) d[x] = d[Border + Mirror(x - Border, _w)];
        }
        for (int y = 0; y < Border; y++) Source(Border + Mirror(y - Border, _h)).CopyTo(Source(y));
        for (int y = Border + _h; y < bottom + Border; y++) Source(Border + Mirror(y - Border, _h)).CopyTo(Source(y));
    }

    /// <summary>The picture is mirrored behind its last samples.</summary>
    internal static int Mirror(int i, int n)
    {
        while ((uint)i >= (uint)n) i = i < 0 ? -1 - i : 2 * n - 1 - i;
        return i;
    }

    private static void Widen(ReadOnlySpan<byte> s, Span<short> d)
    {
        int x = 0;
        for (; x <= s.Length - 16; x += 16) Vector256.WidenLower(Vector128.Create(s.Slice(x, 16)).ToVector256()).AsInt16().CopyTo(d[x..]);
        for (; x < s.Length; x++) d[x] = s[x];
    }

    private static void Copy16(ReadOnlySpan<byte> s, Span<short> d)
    {
        for (int x = 0; x < d.Length; x++) d[x] = (short)U16.Get(s, x);
    }

    /// <summary>
    /// Filters a plane. All coefficients but the first one of a block are dropped if they are smaller than 16 times the quantiser (2 times in the
    /// scale of an orthonormal transform); with <paramref name="soft"/> the others get closer to zero by as much.
    /// </summary>
    /// <param name="quantisers">Per macroblock, or null to use <paramref name="quantiser"/>.</param>
    /// <param name="scale">Threshold for the quantiser 1.</param>
    /// <param name="fast">Joins the grids with the same rows (see <see cref="JoinedTransform"/>). For 8 bits and quality 4 or 5.</param>
    public void Run(Frame s, Frame d, int plane, int quality, int quantiser, QuantiserMap? quantisers, int log2W, int log2H, bool soft, int scale = 16, bool fast = false)
    {
        Load(s, plane);
        Array.Clear(_sum);
        Array.Clear(_wideSum);
        Array.Fill(_thresholds, Threshold(quantiser, scale));
        var grids = s_grids[quality];
        for (int y = 0; y < _h + Border; y += N)
        {
            if (quantisers is not null)
                for (int x = 0; x < _w + Border; x += N) _thresholds[x / N] = Threshold(quantisers.At(Math.Min(x, _w - 1) << log2W, Math.Min(y, _h - 1) << log2H), scale);
            if (fast)
                for (int gy = y == 0 ? 1 : 0; gy < N; gy++)
                    Joined.Run(_source.AsSpan((y + gy) * _stride), _sum.AsSpan(gy * _stride), _stride, _w + 2 * Border, s_grids[quality].First(g => g >> 3 == gy) & 7, quality == 4 ? 4 : 2, _thresholds);
            else foreach (int g in grids)
            {
                int gx = g & 7, gy = g >> 3;
                // blocks of the first grid that are only in the border are left out
                if (y == 0 && gy == 0) continue;
                for (int x = gx == 0 ? N : 0; x + gx < _w + Border;)
                {
                    int left = _thresholds[x / N], right = x + N + gx < _w + Border ? _thresholds[x / N + 1] : left;
                    var from = _source.AsSpan((y + gy) * _stride + x + gx);
                    if (!_wide && Avx2.IsSupported)
                    {
                        TwoBlocks(from, _sum.AsSpan(gy * _stride + x + gx), _stride, left, right, soft);
                        x += 2 * N;
                        continue;
                    }
                    OneBlock(from, gy * _stride + x + gx, left, soft);
                    x += N;
                }
            }
            for (int i = 0; y > 0 && i < N && y - N + i < _h; i++) Store(d, plane, y - N + i, i, fast ? MaxLevel : quality, fast ? JoinedTransform.Bias : 0);
            NextRows<short>(_sum);
            NextRows<int>(_wideSum);
        }
    }

    private static int Threshold(int quantiser, int scale) => Math.Min(quantiser * scale - 1, short.MaxValue);

    private void NextRows<T>(Span<T> sum)
    {
        if (sum.IsEmpty) return;
        int half = N * _stride;
        sum[half..].CopyTo(sum);
        sum[half..].Clear();
    }

    private void Store(Frame f, int plane, int y, int row, int quality, int bias)
    {
        Span<short> dither = stackalloc short[N];
        for (int k = 0; k < N; k++) dither[k] = (short)(Dither[(y & 7) * N + k] + bias);
        int shift = MaxLevel - quality;
        // the transforms for 9 and 10 bits halve the samples
        if (_wide)
        {
            var s = _wideSum.AsSpan(row * _stride + Border, _w);
            var o = f.Row(plane, y, 2 * _w);
            int max = (1 << PixelFormats.Get(f.PixelFormat).Comp[0].Depth) - 1;
            for (int x = 0; x < s.Length; x++) U16.Put(o, x, Math.Clamp((s[x] << shift + 1) + dither[x & 7] >> MaxLevel, 0, max));
            return;
        }
        var sum = _sum.AsSpan(row * _stride + Border, _w);
        var d = f.Row(plane, y, _w);
        int i = 0;
        var v = Vector256.Create(Vector128.Create((ReadOnlySpan<short>)dither), Vector128.Create((ReadOnlySpan<short>)dither));
        for (; i <= d.Length - 16; i += 16)
        {
            var r = Vector256.Max(((Vector256.Create((ReadOnlySpan<short>)sum.Slice(i, 16)) << shift) + v) >> MaxLevel, Vector256<short>.Zero).AsUInt16();
            Vector128.Narrow(Vector128.Min(r.GetLower(), Vector128.Create((ushort)255)), Vector128.Min(r.GetUpper(), Vector128.Create((ushort)255))).CopyTo(d[i..]);
        }
        for (; i < d.Length; i++) d[i] = MathUtil.ClipUInt8((sum[i] << shift) + dither[i & 7] >> MaxLevel);
    }

    /// <summary>Any block, also of samples with 9 or 10 bits.</summary>
    private void OneBlock(ReadOnlySpan<short> s, int at, int threshold, bool soft)
    {
        Span<short> b = _block;
        for (int i = 0; i < N; i++) s.Slice(i * _stride, N).CopyTo(b[(N * i)..]);
        if (_wide) Fdct.Int10(b);
        else FdctSse2.Transform(b);
        for (int i = 1; i < b.Length; i++)
        {
            int c = b[i], a = Math.Abs(c);
            b[i] = a <= threshold ? (short)0 : (short)((soft ? Math.Sign(c) * (a - threshold) : c) + 4 >> 3);
        }
        b[0] = (short)(b[0] + 4 >> 3);
        if (_wide) DnxhdIdct.Transform10(b);
        else SimpleIdct.Transform(b);
        for (int i = 0; i < N; i++)
        {
            var row = b.Slice(N * i, N);
            if (_wide)
            {
                var o = _wideSum.AsSpan(at + i * _stride, N);
                for (int x = 0; x < N; x++) o[x] += row[x];
            }
            else
            {
                var o = _sum.AsSpan(at + i * _stride, N);
                for (int x = 0; x < N; x++) o[x] += row[x];
            }
        }
    }

    // ----- two blocks of 8-bit samples side by side, one in each 128-bit lane





    private static void TwoBlocks(ReadOnlySpan<short> s, Span<short> sum, int stride, int left, int right, bool soft)
    {
        Vector256<short> r0 = At(s, 0), r1 = At(s, stride), r2 = At(s, 2 * stride), r3 = At(s, 3 * stride);
        Vector256<short> r4 = At(s, 4 * stride), r5 = At(s, 5 * stride), r6 = At(s, 6 * stride), r7 = At(s, 7 * stride);
        Columns(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        ReadOnlySpan<short> t = FdctSse2.RowTables[..256];
        r0 = Row(r0, t[..64]);
        r1 = Row(r1, t.Slice(64, 64));
        r2 = Row(r2, t.Slice(128, 64));
        r3 = Row(r3, t.Slice(192, 64));
        r4 = Row(r4, t[..64]);
        r5 = Row(r5, t.Slice(192, 64));
        r6 = Row(r6, t.Slice(128, 64));
        r7 = Row(r7, t.Slice(64, 64));

        var threshold = Vector256.Create(Vector128.Create((short)left), Vector128.Create((short)right));
        var less = soft ? threshold : Vector256<short>.Zero;
        r0 = Quantise(r0, threshold.WithElement(0, (short)-1).WithElement(8, (short)-1), less.WithElement(0, (short)0).WithElement(8, (short)0));
        r1 = Quantise(r1, threshold, less);
        r2 = Quantise(r2, threshold, less);
        r3 = Quantise(r3, threshold, less);
        r4 = Quantise(r4, threshold, less);
        r5 = Quantise(r5, threshold, less);
        r6 = Quantise(r6, threshold, less);
        r7 = Quantise(r7, threshold, less);
        var rest = r1 | r2 | r3 | r4 | r5 | r6 | r7;
        if ((rest | r0.WithElement(0, (short)0).WithElement(8, (short)0)) == Vector256<short>.Zero)
        {
            var v = Vector256.Create(Vector128.Create((short)SimpleIdct.DcValue(r0[0])), Vector128.Create((short)SimpleIdct.DcValue(r0[8])));
            for (int i = 0; i < 8; i++) Add(sum, i * stride, v);
            return;
        }

        // rows with only a first coefficient have their own rounding
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        var single = Vector256.Equals(r1 | r2 | r3 | r4 | r5 | r6 | r7, Vector256<short>.Zero);
        var flat = r0 << 3;
        Inverse(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, Vector256.Create(1 << 10), 11);
        r0 = Vector256.ConditionalSelect(single, flat, r0);
        r1 = Vector256.ConditionalSelect(single, flat, r1);
        r2 = Vector256.ConditionalSelect(single, flat, r2);
        r3 = Vector256.ConditionalSelect(single, flat, r3);
        r4 = Vector256.ConditionalSelect(single, flat, r4);
        r5 = Vector256.ConditionalSelect(single, flat, r5);
        r6 = Vector256.ConditionalSelect(single, flat, r6);
        r7 = Vector256.ConditionalSelect(single, flat, r7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        r0 += Vector256.Create((short)32);
        Inverse(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, Vector256<int>.Zero, 20);
        AddAll(sum, stride, r0, r1, r2, r3, r4, r5, r6, r7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AddAll(Span<short> sum, int stride, Vector256<short> r0, Vector256<short> r1, Vector256<short> r2, Vector256<short> r3,
        Vector256<short> r4, Vector256<short> r5, Vector256<short> r6, Vector256<short> r7)
    {
        Add(sum, 0, r0);
        Add(sum, stride, r1);
        Add(sum, 2 * stride, r2);
        Add(sum, 3 * stride, r3);
        Add(sum, 4 * stride, r4);
        Add(sum, 5 * stride, r5);
        Add(sum, 6 * stride, r6);
        Add(sum, 7 * stride, r7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<short> At(ReadOnlySpan<short> s, int i) => Vector256.Create(s.Slice(i, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Span<short> sum, int i, Vector256<short> v)
    {
        var d = sum.Slice(i, 16);
        (Vector256.Create((ReadOnlySpan<short>)d) + v).CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Quantise(Vector256<short> c, Vector256<short> threshold, Vector256<short> less)
    {
        var keep = Vector256.GreaterThan(Vector256.Abs(c), threshold);
        return (c - Avx2.Sign(less, c) + Vector256.Create((short)4) >> 3) & keep;
    }

    /// <summary>The first pass of FdctSse2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Columns(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        Vector256<short> tan1 = Vector256.Create((short)13036), tan2 = Vector256.Create((short)27146), tan3 = Vector256.Create((short)-21746);
        Vector256<short> cos4 = Vector256.Create((short)23170), one = Vector256<short>.One;
        // samples have 8 bits: nothing overflows before the last sums
        var (s16, s25, s07, s34) = (r1 + r6 << 3, r5 + r2 << 3, r0 + r7 << 3, r3 + r4 << 3);
        var (e0, e1, f0, f1) = (s16 + s25, s16 - s25, s07 + s34, s07 - s34);
        var (d16, d25, d34, d07) = (r1 - r6 << 4, r2 - r5 << 4, r3 - r4 << 3, r0 - r7 << 3);
        var p = Avx2.MultiplyHigh(d16 + d25, cos4) | one;
        var q = Avx2.MultiplyHigh(d16 - d25, cos4);
        var (a, b, c, d) = (d34 + q, d34 - q, d07 - p, d07 + p);
        r0 = f0 + e0;
        r4 = f0 - e0;
        r2 = Avx2.MultiplyHigh(tan2, e1) + f1 | one;
        r6 = Avx2.MultiplyHigh(f1, tan2) - e1 | one;
        r1 = Avx2.MultiplyHigh(tan1, a) + d | one;
        r3 = c - (Avx2.MultiplyHigh(tan3, b) + b);
        r5 = Avx2.MultiplyHigh(tan3, c) + c + b;
        r7 = Avx2.MultiplyHigh(d, tan1) - a;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row(Vector256<short> v, ReadOnlySpan<short> t)
    {
        var turned = Avx2.Shuffle(v.AsByte(), Vector256.Create((byte)14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1, 14, 15, 12, 13, 10, 11, 8, 9, 6, 7, 4, 5, 2, 3, 0, 1)).AsInt16();
        var x1 = Avx2.UnpackLow(Avx2.AddSaturate(v, turned).AsInt32(), Avx2.SubtractSaturate(v, turned).AsInt32()).AsInt16();
        var x2 = Avx2.Shuffle(x1.AsInt32(), 78).AsInt16();
        var half = Vector256.Create(1 << 16);
        var lo = Avx2.MultiplyAddAdjacent(x1, Vector256.Create(t[..16])) + Avx2.MultiplyAddAdjacent(x2, Vector256.Create(t.Slice(16, 16))) + half;
        var hi = Avx2.MultiplyAddAdjacent(x2, Vector256.Create(t.Slice(32, 16))) + Avx2.MultiplyAddAdjacent(x1, Vector256.Create(t.Slice(48, 16))) + half;
        return Avx2.PackSignedSaturate(lo >> 17, hi >> 17);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7)
    {
        var (a0, a1) = (Avx2.UnpackLow(r0, r1).AsInt32(), Avx2.UnpackHigh(r0, r1).AsInt32());
        var (a2, a3) = (Avx2.UnpackLow(r2, r3).AsInt32(), Avx2.UnpackHigh(r2, r3).AsInt32());
        var (a4, a5) = (Avx2.UnpackLow(r4, r5).AsInt32(), Avx2.UnpackHigh(r4, r5).AsInt32());
        var (a6, a7) = (Avx2.UnpackLow(r6, r7).AsInt32(), Avx2.UnpackHigh(r6, r7).AsInt32());
        var (b0, b1) = (Avx2.UnpackLow(a0, a2).AsInt64(), Avx2.UnpackHigh(a0, a2).AsInt64());
        var (b2, b3) = (Avx2.UnpackLow(a1, a3).AsInt64(), Avx2.UnpackHigh(a1, a3).AsInt64());
        var (b4, b5) = (Avx2.UnpackLow(a4, a6).AsInt64(), Avx2.UnpackHigh(a4, a6).AsInt64());
        var (b6, b7) = (Avx2.UnpackLow(a5, a7).AsInt64(), Avx2.UnpackHigh(a5, a7).AsInt64());
        r0 = Avx2.UnpackLow(b0, b4).AsInt16();
        r1 = Avx2.UnpackHigh(b0, b4).AsInt16();
        r2 = Avx2.UnpackLow(b1, b5).AsInt16();
        r3 = Avx2.UnpackHigh(b1, b5).AsInt16();
        r4 = Avx2.UnpackLow(b2, b6).AsInt16();
        r5 = Avx2.UnpackHigh(b2, b6).AsInt16();
        r6 = Avx2.UnpackLow(b3, b7).AsInt16();
        r7 = Avx2.UnpackHigh(b3, b7).AsInt16();
    }

    private const short W1 = 22725, W2 = 21407, W3 = 19266, W4 = 16383, W5 = 12873, W6 = 8867, W7 = 4520;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Two(short a, short b) => Vector256.Create((a & 0xffff) | b << 16).AsInt16();

    /// <summary>A pass of SimpleIdct over the columns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Inverse(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3,
        ref Vector256<short> r4, ref Vector256<short> r5, ref Vector256<short> r6, ref Vector256<short> r7, Vector256<int> round, [ConstantExpected] int shift)
    {
        var (e02l, e02h) = (Avx2.UnpackLow(r0, r2), Avx2.UnpackHigh(r0, r2));
        var (e46l, e46h) = (Avx2.UnpackLow(r4, r6), Avx2.UnpackHigh(r4, r6));
        var (o13l, o13h) = (Avx2.UnpackLow(r1, r3), Avx2.UnpackHigh(r1, r3));
        var (o57l, o57h) = (Avx2.UnpackLow(r5, r7), Avx2.UnpackHigh(r5, r7));
        Pair(e02l, e02h, e46l, e46h, o13l, o13h, o57l, o57h, Two(W4, W2), Two(W4, W6), Two(W1, W3), Two(W5, W7), round, shift, out r0, out r7);
        Pair(e02l, e02h, e46l, e46h, o13l, o13h, o57l, o57h, Two(W4, W6), Two(-W4, -W2), Two(W3, -W7), Two(-W1, -W5), round, shift, out r1, out r6);
        Pair(e02l, e02h, e46l, e46h, o13l, o13h, o57l, o57h, Two(W4, -W6), Two(-W4, W2), Two(W5, -W1), Two(W7, W3), round, shift, out r2, out r5);
        Pair(e02l, e02h, e46l, e46h, o13l, o13h, o57l, o57h, Two(W4, -W2), Two(W4, -W6), Two(W7, -W5), Two(W3, -W1), round, shift, out r3, out r4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pair(Vector256<short> e02l, Vector256<short> e02h, Vector256<short> e46l, Vector256<short> e46h, Vector256<short> o13l, Vector256<short> o13h,
        Vector256<short> o57l, Vector256<short> o57h, Vector256<short> c02, Vector256<short> c46, Vector256<short> c13, Vector256<short> c57, Vector256<int> round,
        [ConstantExpected] int shift, out Vector256<short> first, out Vector256<short> last)
    {
        var el = Avx2.MultiplyAddAdjacent(e02l, c02) + Avx2.MultiplyAddAdjacent(e46l, c46) + round;
        var eh = Avx2.MultiplyAddAdjacent(e02h, c02) + Avx2.MultiplyAddAdjacent(e46h, c46) + round;
        var ol = Avx2.MultiplyAddAdjacent(o13l, c13) + Avx2.MultiplyAddAdjacent(o57l, c57);
        var oh = Avx2.MultiplyAddAdjacent(o13h, c13) + Avx2.MultiplyAddAdjacent(o57h, c57);
        first = Avx2.PackSignedSaturate(el + ol >> shift, eh + oh >> shift);
        last = Avx2.PackSignedSaturate(el - ol >> shift, eh - oh >> shift);
    }
}
