// Port of the forward transforms of libavcodec/snow_dwt.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.MpegEncode;

internal static class SnowDwt
{
    /// <summary>avpriv_mirror.</summary>
    public static int Mirror(int v, int m)
    {
        if (m <= 0) return 0;
        while ((uint)v > (uint)m)
        {
            v = -v;
            if (v < 0) v += 2 * m;
        }
        return v;
    }

    /// <summary>ff_spatial_dwt; type 0 is 9/7 and 1 is 5/3.</summary>
    public static void Spatial(Span<int> buffer, Span<int> temp, int width, int height, int stride, int type, int levels)
    {
        for (int l = 0; l < levels; l++)
        {
            if (type == 0) Decompose97(buffer, temp, width >> l, height >> l, stride << l);
            else if (type == 1) Decompose53(buffer, temp, width >> l, height >> l, stride << l);
        }
    }

    private interface ILift
    {
        static abstract Vector256<int> Apply(Vector256<int> a, Vector256<int> sum);
        static abstract Vector128<int> Apply(Vector128<int> a, Vector128<int> sum);
        static abstract int Apply(int a, int sum);
    }

    private readonly struct High97 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) => a - ((sum + sum + sum) >> 1);
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) => a - ((sum + sum + sum) >> 1);
        public static int Apply(int a, int sum) => a - (3 * sum >> 1);
    }

    /// <summary>
    /// (16 * a - sum + 10) / 20, rounded down. C adds an offset to divide a positive number; the floats are exact enough because the
    /// numerators stay far below 24 bits and the quotients are multiples of 0.05.
    /// </summary>
    private readonly struct Scale97 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) =>
            Vector256.ConvertToInt32(Vector256.Floor(Vector256.ConvertToSingle((a << 4) - sum + Vector256.Create(10)) / Vector256.Create(20f)));
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) =>
            Vector128.ConvertToInt32(Vector128.Floor(Vector128.ConvertToSingle((a << 4) - sum + Vector128.Create(10)) / Vector128.Create(20f)));
        public static int Apply(int a, int sum) => (16 * a - sum + 10 + (5 << 25)) / 20 - (1 << 23);
    }

    /// <summary>The same step in the horizontal direction, which C rounds the other way: -((-16 * a + sum + 11) / 20).</summary>
    private readonly struct ScaleRow97 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) =>
            -Vector256.ConvertToInt32(Vector256.Floor(Vector256.ConvertToSingle(sum - (a << 4) + Vector256.Create(11)) / Vector256.Create(20f)));
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) =>
            -Vector128.ConvertToInt32(Vector128.Floor(Vector128.ConvertToSingle(sum - (a << 4) + Vector128.Create(11)) / Vector128.Create(20f)));
        public static int Apply(int a, int sum) => -((-16 * a + sum + 11 + (5 << 25)) / 20 - (1 << 23));
    }

    private readonly struct Add97 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) => a + sum;
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) => a + sum;
        public static int Apply(int a, int sum) => a + sum;
    }

    private readonly struct Low97 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) => a + ((sum + sum + sum + Vector256.Create(4)) >> 3);
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) => a + ((sum + sum + sum + Vector128.Create(4)) >> 3);
        public static int Apply(int a, int sum) => a + ((3 * sum + 4) >> 3);
    }

    private readonly struct High53 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) => a - (sum >> 1);
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) => a - (sum >> 1);
        public static int Apply(int a, int sum) => a - (sum >> 1);
    }

    private readonly struct HighRow53 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) => a + (-sum >> 1);
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) => a + (-sum >> 1);
        public static int Apply(int a, int sum) => a + (-sum >> 1);
    }

    private readonly struct Low53 : ILift
    {
        public static Vector256<int> Apply(Vector256<int> a, Vector256<int> sum) => a + ((sum + Vector256.Create(2)) >> 2);
        public static Vector128<int> Apply(Vector128<int> a, Vector128<int> sum) => a + ((sum + Vector128.Create(2)) >> 2);
        public static int Apply(int a, int sum) => a + ((sum + 2) >> 2);
    }

    /// <summary>dst = op(dst, r0 + r1) for the length of dst.</summary>
    private static void Lift<T>(Span<int> dst, ReadOnlySpan<int> r0, ReadOnlySpan<int> r1) where T : struct, ILift
    {
        r0 = r0[..dst.Length];
        r1 = r1[..dst.Length];
        int i = 0;
        for (; i <= dst.Length - 8; i += 8)
        {
            var d = dst.Slice(i, 8);
            T.Apply(Vector256.Create<int>(d), Vector256.Create(r0.Slice(i, 8)) + Vector256.Create(r1.Slice(i, 8))).CopyTo(d);
        }
        if (i <= dst.Length - 4)
        {
            var d = dst.Slice(i, 4);
            T.Apply(Vector128.Create<int>(d), Vector128.Create(r0.Slice(i, 4)) + Vector128.Create(r1.Slice(i, 4))).CopyTo(d);
            i += 4;
        }
        for (; i < dst.Length; i++) dst[i] = T.Apply(dst[i], r0[i] + r1[i]);
    }

    /// <summary>Extra elements that the temporary row needs besides the width.</summary>
    public const int TempPadding = 8;

    /// <summary>
    /// Splits a row into the even samples at temp[1..] and the odd ones behind them, each with room for a mirrored neighbour on both sides.
    /// </summary>
    private static void Split(ReadOnlySpan<int> b, Span<int> even, Span<int> odd)
    {
        int i = 0;
        for (; 2 * i <= b.Length - 16; i += 8)
        {
            var order = Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7);
            Vector256<int> x = Vector256.Shuffle(Vector256.Create(b.Slice(2 * i, 8)), order), y = Vector256.Shuffle(Vector256.Create(b.Slice(2 * i + 8, 8)), order);
            Vector256.Create(x.GetLower(), y.GetLower()).CopyTo(even.Slice(i, 8));
            Vector256.Create(x.GetUpper(), y.GetUpper()).CopyTo(odd.Slice(i, 8));
        }
        if (2 * i <= b.Length - 8)
        {
            var x = Vector256.Shuffle(Vector256.Create(b.Slice(2 * i, 8)), Vector256.Create(0, 2, 4, 6, 1, 3, 5, 7));
            x.GetLower().CopyTo(even.Slice(i, 4));
            x.GetUpper().CopyTo(odd.Slice(i, 4));
            i += 4;
        }
        for (; i < odd.Length; i++) (even[i], odd[i]) = (b[2 * i], b[2 * i + 1]);
        if (i < even.Length) even[i] = b[2 * i];
    }

    /// <summary>h[i] = op(h[i], l[i] + l[i + 1]) with the last neighbour mirrored.</summary>
    private static void LiftHigh<T>(Span<int> temp, int width) where T : struct, ILift
    {
        int half = width >> 1, w2 = (width + 1) >> 1;
        temp[1 + w2] = temp[w2]; // only read for an even width
        Lift<T>(temp.Slice(w2 + 4, half), temp[1..], temp[2..]);
    }

    /// <summary>l[i] = op(l[i], h[i - 1] + h[i]) with the neighbours at both ends mirrored.</summary>
    private static void LiftLow<T>(Span<int> temp, int width) where T : struct, ILift
    {
        int half = width >> 1, w2 = (width + 1) >> 1;
        var h = temp[(w2 + 3)..];
        h[0] = h[1];
        h[1 + half] = h[half];
        Lift<T>(temp.Slice(1, w2), h, h[1..]);
    }

    private static void Join(Span<int> b, ReadOnlySpan<int> temp, int width)
    {
        int half = width >> 1, w2 = (width + 1) >> 1;
        temp.Slice(1, w2).CopyTo(b);
        temp.Slice(w2 + 4, half).CopyTo(b[w2..]);
    }

    private static void Horizontal53(Span<int> b, Span<int> temp, int width)
    {
        int half = width >> 1, w2 = (width + 1) >> 1;
        Split(b[..width], temp.Slice(1, w2), temp.Slice(w2 + 4, half));
        LiftHigh<HighRow53>(temp, width);
        LiftLow<Low53>(temp, width);
        Join(b, temp, width);
    }

    private static void Horizontal97(Span<int> b, Span<int> temp, int width)
    {
        int half = width >> 1, w2 = (width + 1) >> 1;
        Split(b[..width], temp.Slice(1, w2), temp.Slice(w2 + 4, half));
        LiftHigh<High97>(temp, width);
        LiftLow<ScaleRow97>(temp, width);
        LiftHigh<Add97>(temp, width);
        LiftLow<Low97>(temp, width);
        Join(b, temp, width);
    }

    private static void Decompose53(Span<int> buf, Span<int> temp, int width, int height, int stride)
    {
        int m = height - 1, b0 = Mirror(-3, m) * stride, b1 = Mirror(-2, m) * stride;
        for (int y = -2; y < height; y += 2)
        {
            int b2 = Mirror(y + 1, m) * stride, b3 = Mirror(y + 2, m) * stride;
            if ((uint)(y + 1) < (uint)height) Horizontal53(buf[b2..], temp, width);
            if ((uint)(y + 2) < (uint)height) Horizontal53(buf[b3..], temp, width);
            if ((uint)(y + 1) < (uint)height) Lift<High53>(buf.Slice(b2, width), buf[b1..], buf[b3..]);
            if ((uint)y < (uint)height) Lift<Low53>(buf.Slice(b1, width), buf[b0..], buf[b2..]);
            b0 = b2;
            b1 = b3;
        }
    }

    private static void Decompose97(Span<int> buf, Span<int> temp, int width, int height, int stride)
    {
        int m = height - 1, b0 = Mirror(-5, m) * stride, b1 = Mirror(-4, m) * stride, b2 = Mirror(-3, m) * stride, b3 = Mirror(-2, m) * stride;
        for (int y = -4; y < height; y += 2)
        {
            int b4 = Mirror(y + 3, m) * stride, b5 = Mirror(y + 4, m) * stride;
            if ((uint)(y + 3) < (uint)height) Horizontal97(buf[b4..], temp, width);
            if ((uint)(y + 4) < (uint)height) Horizontal97(buf[b5..], temp, width);
            if ((uint)(y + 3) < (uint)height) Lift<High97>(buf.Slice(b4, width), buf[b3..], buf[b5..]);
            if ((uint)(y + 2) < (uint)height) Lift<Scale97>(buf.Slice(b3, width), buf[b2..], buf[b4..]);
            if ((uint)(y + 1) < (uint)height) Lift<Add97>(buf.Slice(b2, width), buf[b1..], buf[b3..]);
            if ((uint)y < (uint)height) Lift<Low97>(buf.Slice(b1, width), buf[b0..], buf[b2..]);
            b0 = b2;
            b1 = b3;
            b2 = b4;
            b3 = b5;
        }
    }
}
