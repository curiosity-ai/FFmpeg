// Port of libavcodec/diracdsp.c, the draw_edges of libavcodec/mpegvideoencdsp.c and libavcodec/x86/diracdsp.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static SharpFF.Codec.Dirac.DiracSamples;

namespace SharpFF.Codec.Dirac;

/// <summary>Motion compensation and output of samples. Predictions are lines of 32 bytes; block widths are 8, 16 or 32.</summary>
internal static class DiracDsp
{
    private const int Line = DiracPlane.MaxBlock;

    // ---- references ----

    /// <summary>draw_edges with a border of 8 samples.</summary>
    public static void DrawEdges(byte[] plane, int origin, int stride, int width, int height)
    {
        const int edge = DiracPicture.Edge;
        for (int y = 0; y < height; y++)
        {
            var row = plane.AsSpan(origin + y * stride - edge, width + 2 * edge);
            BinaryPrimitives.WriteUInt64LittleEndian(row, row[edge] * 0x0101010101010101UL);
            BinaryPrimitives.WriteUInt64LittleEndian(row[(edge + width)..], row[edge + width - 1] * 0x0101010101010101UL);
        }
        var first = plane.AsSpan(origin - edge, width + 2 * edge);
        var last = plane.AsSpan(origin + (height - 1) * stride - edge, width + 2 * edge);
        for (int i = 1; i <= edge; i++)
        {
            first.CopyTo(plane.AsSpan(origin - i * stride - edge));
            last.CopyTo(plane.AsSpan(origin + (height - 1 + i) * stride - edge));
        }
    }

    /// <summary>dirac_hpel_filter: the picture moved by half a sample to the right, down, and both.</summary>
    public static void Interpolate(byte[] picture, int origin, byte[] right, byte[] down, byte[] both, int at, int stride, int width, int height)
    {
        for (int y = 0; y < height; y++, origin += stride, at += stride)
        {
            HalfSample(down.AsSpan(at - 3, width + 8), picture, origin - 3, stride);
            HalfSample(both.AsSpan(at, width), down, at, 1);
            HalfSample(right.AsSpan(at, width), picture, origin, 1);
        }
    }

    /// <summary>The 8 tap filter between the samples at o and o + step.</summary>
    private static void HalfSample(Span<byte> d, byte[] src, int o, int step)
    {
        int n = d.Length, x = 0;
        ReadOnlySpan<byte> a = src.AsSpan(o - 3 * step, n), b = src.AsSpan(o - 2 * step, n), c = src.AsSpan(o - step, n), e = src.AsSpan(o, n),
            f = src.AsSpan(o + step, n), g = src.AsSpan(o + 2 * step, n), h = src.AsSpan(o + 3 * step, n), i = src.AsSpan(o + 4 * step, n);
        // The last vector can overlap the one before: source and destination differ.
        while (x <= n - 16)
        {
            var v = (Widen16(e, x) + Widen16(f, x)).AsInt16() * 21 - (Widen16(c, x) + Widen16(g, x)).AsInt16() * 7
                + (Widen16(b, x) + Widen16(h, x)).AsInt16() * 3 - (Widen16(a, x) + Widen16(i, x)).AsInt16() + Vector256.Create((short)16) >> 5;
            PackUs(v, v).GetLower().CopyTo(d.Slice(x, 16));
            if (x == n - 16) return;
            x = Math.Min(x + 16, n - 16);
        }
        for (; x < n; x++) d[x] = (byte)Math.Clamp(21 * (e[x] + f[x]) - 7 * (c[x] + g[x]) + 3 * (b[x] + h[x]) - (a[x] + i[x]) + 16 >> 5, 0, 255);
    }

    // ---- prediction ----

    /// <summary>Takes a predicted block in pieces of 8 or 16 samples.</summary>
    internal interface IOutput
    {
        void Write8(int x, int y, Vector128<byte> v);
        void Write16(int x, int y, Vector128<byte> v);
    }

    /// <summary>put_dirac_pixels: stores the prediction, in lines of 32 bytes.</summary>
    internal readonly ref struct Store(Span<byte> d) : IOutput
    {
        private readonly Span<byte> _d = d;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Write8(int x, int y, Vector128<byte> v) => Store8(_d, y * Line + x, v.AsUInt64().ToScalar());
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Write16(int x, int y, Vector128<byte> v) => v.CopyTo(_d.Slice(y * Line + x, 16));
    }

    /// <summary>add_obmc: adds the prediction times the weights of its place in the block to the sum. The weights are columns of 16.</summary>
    internal readonly ref struct Accumulate(Span<ushort> sum, int stride, ReadOnlySpan<Vector256<ushort>> weights) : IOutput
    {
        private readonly Span<ushort> _sum = sum;
        private readonly ReadOnlySpan<Vector256<ushort>> _weights = weights;
        private readonly int _stride = stride;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write8(int x, int y, Vector128<byte> v)
        {
            var d = _sum.Slice(y * _stride + x, 8);
            (Vector128.Create<ushort>(d) + Vector128.WidenLower(v) * _weights[y].GetLower()).CopyTo(d);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Write16(int x, int y, Vector128<byte> v)
        {
            var d = _sum.Slice(y * _stride + x, 16);
            (Vector256.Create<ushort>(d) + Vector256.WidenLower(v.ToVector256()) * _weights[y + x / 16 * Line]).CopyTo(d);
        }
    }

    /// <summary>avg_dirac_pixels and add_obmc: the mean with an earlier prediction.</summary>
    internal readonly ref struct AverageAccumulate(ReadOnlySpan<byte> first, Accumulate next) : IOutput
    {
        private readonly ReadOnlySpan<byte> _first = first;
        private readonly Accumulate _next = next;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Write8(int x, int y, Vector128<byte> v) => _next.Write8(x, y, Mean(v, Vector128.CreateScalar(Load8(_first, y * Line + x)).AsByte()));
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public void Write16(int x, int y, Vector128<byte> v) => _next.Write16(x, y, Mean(v, Load16(_first, y * Line + x)));
    }

    /// <summary>A place in a plane.</summary>
    internal readonly struct Area(byte[] data, int offset)
    {
        public readonly byte[] Data = data;
        public readonly int Offset = offset;
        /// <summary>What h lines of a block take up.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public ReadOnlySpan<byte> Lines(int stride, int w, int h) => Data.AsSpan(Offset, (h - 1) * stride + w);
    }

    // Not inlined: every one needs many registers.

    /// <summary>The block as it is.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Copy<T>(scoped in T target, Area source, int stride, int w, int h) where T : struct, IOutput, allows ref struct
    {
        var output = target;
        var a = source.Lines(stride, w, h);
        if (w == 8) for (int y = 0, i = 0; y < h; y++, i += stride) output.Write8(0, y, Vector128.CreateScalar(Load8(a, i)).AsByte());
        else for (int x = 0; x < w; x += 16) for (int y = 0, i = x; y < h; y++, i += stride) output.Write16(x, y, Load16(a, i));
    }

    /// <summary>_l2: the mean of two.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Mean2<T>(scoped in T target, Area source0, Area source1, int stride, int w, int h) where T : struct, IOutput, allows ref struct
    {
        var output = target;
        var a = source0.Lines(stride, w, h);
        var b = source1.Lines(stride, w, h);
        if (w == 8)
            for (int y = 0, i = 0; y < h; y++, i += stride) output.Write8(0, y, Mean(Vector128.CreateScalar(Load8(a, i)).AsByte(), Vector128.CreateScalar(Load8(b, i)).AsByte()));
        else for (int x = 0; x < w; x += 16) for (int y = 0, i = x; y < h; y++, i += stride) output.Write16(x, y, Mean(Load16(a, i), Load16(b, i)));
    }

    /// <summary>
    /// _bilinear: the mean of four planes with weights of 16 in all. Weights of 4 give the same as _l4: (4s + 8) >> 4 is (s + 2) >> 2.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Mean4<T>(scoped in T target, Area source0, Area source1, Area source2, Area source3, int w0, int w1, int w2, int w3, int stride, int w, int h)
        where T : struct, IOutput, allows ref struct
    {
        var output = target;
        var a = source0.Lines(stride, w, h);
        var b = source1.Lines(stride, w, h);
        var c = source2.Lines(stride, w, h);
        var d = source3.Lines(stride, w, h);
        if (Avx2.IsSupported)
        {
            // pmaddubsw on pairs of planes
            var upper = Vector256.Create((short)(w0 | w1 << 8)).AsSByte();
            var lower = Vector256.Create((short)(w2 | w3 << 8)).AsSByte();
            var half = Vector256.Create((short)8);
            if (w == 8)
                for (int y = 0, i = 0; y < h; y++, i += stride)
                {
                    var u = Ssse3.MultiplyAddAdjacent(Pair8(a, b, i), upper.GetLower()) + Ssse3.MultiplyAddAdjacent(Pair8(c, d, i), lower.GetLower());
                    output.Write8(0, y, Sse2.PackUnsignedSaturate(u + half.GetLower() >>> 4, default));
                }
            else
                for (int x = 0; x < w; x += 16)
                    for (int y = 0, i = x; y < h; y++, i += stride)
                    {
                        var u = Avx2.MultiplyAddAdjacent(Pair16(a, b, i), upper) + Avx2.MultiplyAddAdjacent(Pair16(c, d, i), lower) + half >>> 4;
                        output.Write16(x, y, Sse2.PackUnsignedSaturate(u.GetLower(), u.GetUpper()));
                    }
            return;
        }
        for (int x = 0; x < w; x += 8)
            for (int y = 0, i = x; y < h; y++, i += stride)
            {
                var v = Widen8(a, i) * (ushort)w0 + Widen8(b, i) * (ushort)w1 + Widen8(c, i) * (ushort)w2 + Widen8(d, i) * (ushort)w3 + Vector128.Create((ushort)8) >>> 4;
                output.Write8(x, y, Vector128.Narrow(v, default(Vector128<ushort>)));
            }
    }

    // Weights: the C loops go over pairs of samples but advance by one, so that all but the first sample are done twice.

    /// <summary>weight_dirac_pixels.</summary>
    public static void Weight(Span<byte> d, int w, int h, int weight, int shift)
    {
        int round = 1 << shift - 1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int i = x == 0 ? 1 : 0; i < 2; i++) d[y * Line + x] = (byte)Math.Clamp(d[y * Line + x] * weight + round >> shift, 0, 255);
    }

    /// <summary>biweight_dirac_pixels.</summary>
    public static void Weight(Span<byte> d, ReadOnlySpan<byte> s, int w, int h, int weightD, int weightS, int shift)
    {
        int round = 1 << shift - 1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int i = x == 0 ? 1 : 0; i < 2; i++)
                    d[y * Line + x] = (byte)Math.Clamp(s[y * Line + x] * weightS + d[y * Line + x] * weightD + round >> shift, 0, 255);
    }

    /// <summary>add_dc: adds a prediction with one value times the weights to the sum.</summary>
    public static void AddDc(Span<ushort> sum, int stride, ReadOnlySpan<Vector256<ushort>> weights, ushort dc, int w, int h)
    {
        if (w == 8)
            for (int y = 0; y < h; y++)
            {
                var d = sum.Slice(y * stride, 8);
                (Vector128.Create<ushort>(d) + weights[y].GetLower() * dc).CopyTo(d);
            }
        else
            for (int x = 0; x < w; x += 16)
                for (int y = 0; y < h; y++)
                {
                    var d = sum.Slice(y * stride + x, 16);
                    (Vector256.Create<ushort>(d) + weights[y + x / 16 * Line] * dc).CopyTo(d);
                }
    }

    // ---- output ----

    /// <summary>add_rect_clamped: the prediction, with 6 fractional bits, plus the residual.</summary>
    public static void AddResidual(Span<byte> dst, int stride, ReadOnlySpan<ushort> sum, ReadOnlySpan<byte> residual, int residualStride, int width, int height)
    {
        var round = Vector256.Create((short)32);
        for (int y = 0; y < height; y++)
        {
            var d = dst.Slice(y * stride, width);
            var s = sum.Slice(y * stride, width);
            var r = residual.Slice(y * residualStride, width * 2);
            int x = 0;
            for (; x <= d.Length - 32; x += 32)
            {
                var a = (Vector256.Create(s.Slice(x, 16)).AsInt16() + round >> 6) + Load<short>(r, 2 * x);
                var b = (Vector256.Create(s.Slice(x + 16, 16)).AsInt16() + round >> 6) + Load<short>(r, 2 * x + 32);
                PackUs(a, b).CopyTo(d.Slice(x, 32));
            }
            for (; x < d.Length; x++) d[x] = (byte)Math.Clamp((short)(((short)(s[x] + 32) >> 6) + Get<short>(r, 2 * x)), (short)0, (short)255);
        }
    }

    /// <summary>put_signed_rect_clamped for 8 bits.</summary>
    public static void Put8(Span<byte> dst, int stride, ReadOnlySpan<byte> src, int srcStride, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            var d = dst.Slice(y * stride, width);
            var s = src.Slice(y * srcStride, width * 2);
            int x = 0;
            for (; x <= d.Length - 32; x += 32)
                (Vector256.NarrowWithSaturation(Load<short>(s, 2 * x), Load<short>(s, 2 * x + 32)).AsByte() ^ Vector256.Create((byte)0x80)).CopyTo(d.Slice(x, 32));
            for (; x < d.Length; x++) d[x] = (byte)Math.Clamp(Get<short>(s, 2 * x) + 128, 0, 255);
        }
    }

    /// <summary>put_signed_rect_clamped for 10 and 12 bits.</summary>
    public static void Put16(Span<byte> dst, int stride, ReadOnlySpan<byte> src, int srcStride, int width, int height, int bits)
    {
        int half = 1 << bits - 1, max = (1 << bits) - 1;
        var h = Vector256.Create(half);
        var m = Vector256.Create(max);
        for (int y = 0; y < height; y++)
        {
            var d = dst.Slice(y * stride, width * 2);
            var s = src.Slice(y * srcStride, width * 4);
            int x = 0;
            for (; x <= d.Length - 32; x += 32)
            {
                var a = Vector256.Min(Vector256.Max(Load<int>(s, 2 * x) + h, default), m);
                var b = Vector256.Min(Vector256.Max(Load<int>(s, 2 * x + 32) + h, default), m);
                DiracSamples.Store(d, x, Vector256.Narrow(a, b));
            }
            for (; x < d.Length; x += 2) Put<short>(d, x, Math.Clamp(Get<int>(s, 2 * x) + half, 0, max));
        }
    }

    // ---- helpers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void Store8(Span<byte> d, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o, 8), v);

    /// <summary>(a + b + 1) >> 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Mean(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.Average(a, b) : (a | b) - (((a ^ b).AsUInt64() >>> 1).AsByte() & Vector128.Create((byte)0x7F));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Pair8(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int o) =>
        Sse2.UnpackLow(Vector128.CreateScalar(Load8(a, o)).AsByte(), Vector128.CreateScalar(Load8(b, o)).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Pair16(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int o)
    {
        Vector128<byte> x = Load16(a, o), y = Load16(b, o);
        return Vector256.Create(Sse2.UnpackLow(x, y), Sse2.UnpackHigh(x, y));
    }
}
