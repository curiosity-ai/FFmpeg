// pp7: deblocking by a transform around each sample. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: A. Nosratinia, "Enhancement of JPEG-compressed images by re-application of JPEG" (J. VLSI Signal Process. 27, 2001) for the principle;
// ITU-T H.264, 8.5.12, for the 4-point integer transform; D. Donoho (IEEE Trans. Inf. Theory 41, 1995) for hard and soft thresholds; H.-Y. Gao,
// A. Bruce, "WaveShrink with firm shrinkage", Statistica Sinica 7 (1997), for the one between them; B. Bayer (IEEE ICC 1973) for the dither.
// That the seven samples are folded at the centre to four, the scale of the thresholds and the precision were measured
// (dotnet/licences/independent-filters.md).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>
/// For each sample the 7x7 samples around it are folded at the centre to 4x4 values, transformed, freed of small coefficients, and only the
/// value for the centre is transformed back.
/// </summary>
internal sealed class SevenPointPostProcess : VideoFilter
{
    private enum Threshold { Hard, Soft, Medium }
    private interface IMode { static abstract Threshold Value { get; } }
    private readonly struct Hard : IMode { public static Threshold Value => Threshold.Hard; }
    private readonly struct Soft : IMode { public static Threshold Value => Threshold.Soft; }
    private readonly struct Medium : IMode { public static Threshold Value => Threshold.Medium; }

    private const int Reach = 3, Precision = 12;

    /// <summary>Weights of the coefficients with the squared norms 4 x 4, 4 x 10 and 10 x 10 (for the lower frequencies twice) in the centre, in 1/4096.</summary>
    private const int Weight16 = 4096, Weight40 = 4096 * 4 / 5, Weight100 = 4096 * 16 / 25;

    private readonly int[][] _thresholds = new int[3][];
    private readonly int[][] _columns = new int[4][];
    private byte[] _line = [];
    private QuantiserMap _quantisers = null!;
    private int _fixed;
    private Threshold _mode;

    protected internal override void Init() => (_fixed, _mode) = (Options.I("qp"), (Threshold)Options.I("mode"));

    protected internal override void ConfigureInput(Link l)
    {
        _quantisers = new(l.Width, l.Height);
        for (int i = 0; i < 3; i++) _thresholds[i] = new int[l.Width + 8];
        for (int i = 0; i < 4; i++) _columns[i] = new int[l.Width + 2 * Reach + 8];
        _line = new byte[l.Width + 8];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_fixed == 0 && !_quantisers.Update(f, true))
        {
            Send(0, f);
            return;
        }
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if (_mode == Threshold.Hard) Run<Hard>(f, o, p);
            else if (_mode == Threshold.Soft) Run<Soft>(f, o, p);
            else Run<Medium>(f, o, p);
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    private static int Mirror(int i, int n)
    {
        while ((uint)i >= (uint)n) i = i < 0 ? -1 - i : 2 * n - 1 - i;
        return i;
    }

    private void SetThresholds(int from, int count, int quantiser)
    {
        // smaller than the quantiser in the scale of an orthonormal transform of the folded samples, times 4 and the norms 4, sqrt(40) and 10
        _thresholds[0].AsSpan(from, count).Fill(16 * quantiser - 1);
        _thresholds[1].AsSpan(from, count).Fill((int)Math.Sqrt(640.0 * quantiser * quantiser) - 1);
        _thresholds[2].AsSpan(from, count).Fill(40 * quantiser - 1);
    }

    private void Run<TMode>(Frame s, Frame o, int plane) where TMode : struct, IMode
    {
        int w = PlaneW(plane), h = PlaneH(plane), shiftW = plane == 0 ? 0 : In.Desc.Log2ChromaW, shiftH = plane == 0 ? 0 : In.Desc.Log2ChromaH;
        if (_fixed > 0) SetThresholds(0, w + 7, _fixed);
        int[] c0 = _columns[0], c1 = _columns[1], c2 = _columns[2], c3 = _columns[3];
        for (int y = 0; y < h; y++)
        {
            if (_fixed == 0 && (y & (16 >> shiftH) - 1) == 0)
                for (int x = 0, n = 16 >> shiftW; x < w; x += n) SetThresholds(x, Math.Min(n, w + 7 - x), _quantisers.At(x << shiftW, y << shiftH));
            Vertical(s, plane, y, w, h);
            foreach (var c in _columns)
                for (int i = 0; i < Reach; i++) (c[Reach - 1 - i], c[Reach + w + i]) = (c[Reach + Mirror(-1 - i, w)], c[Reach + Mirror(w + i, w)]);

            ReadOnlySpan<short> d = ShiftedTransform.Dither.AsSpan((y & 7) * 8, 8);
            var dither = Vector256.Create((int)d[0], d[1], d[2], d[3], d[4], d[5], d[6], d[7]);
            var t0 = _thresholds[0].AsSpan(0, w + 7);
            var t1 = _thresholds[1].AsSpan(0, w + 7);
            var t2 = _thresholds[2].AsSpan(0, w + 7);
            var line = _line.AsSpan(0, w + 7);
            for (int x = 0; x < w; x += 8)
            {
                Vector256<int> a = Vector256.Create(t0.Slice(x, 8)), b = Vector256.Create(t1.Slice(x, 8)), c = Vector256.Create(t2.Slice(x, 8));
                Horizontal(c0, x, out var f0, out var f1, out var f2, out var f3);
                var v16 = f0 + Keep<TMode>(f2, a);
                var v40 = Keep<TMode>(f1, b);
                var h40 = Keep<TMode>(f3, b);
                Horizontal(c2, x, out f0, out f1, out f2, out f3);
                v16 += Keep<TMode>(f0, a) + Keep<TMode>(f2, a);
                v40 += Keep<TMode>(f1, b);
                h40 += Keep<TMode>(f3, b);
                Horizontal(c1, x, out f0, out f1, out f2, out f3);
                v40 += Keep<TMode>(f0, b) + Keep<TMode>(f2, b);
                var v100 = Keep<TMode>(f1, c);
                var h100 = Keep<TMode>(f3, c);
                Horizontal(c3, x, out f0, out f1, out f2, out f3);
                h40 += Keep<TMode>(f0, b) + Keep<TMode>(f2, b);
                h100 += Keep<TMode>(f1, c);
                var q100 = Keep<TMode>(f3, c);
                var r = v16 * Weight16 + v40 * Weight40 + h40 * (Weight40 / 2) + v100 * Weight100 + h100 * (Weight100 / 2) + q100 * (Weight100 / 4);
                r = (r + Vector256.Create(1 << Precision - 1) >> Precision) + dither >> 6;
                r = Vector256.Min(Vector256.Max(r, Vector256<int>.Zero), Vector256.Create(255));
                U8.Store8(line, x, r);
            }
            line[..w].CopyTo(o.Row(plane, y, w));
        }
    }

    /// <summary>The first pass, over the rows around row y.</summary>
    private void Vertical(Frame s, int p, int y, int w, int h)
    {
        ReadOnlySpan<byte> c = s.Row(p, y, w), a1 = s.Row(p, Mirror(y - 1, h), w), a2 = s.Row(p, Mirror(y - 2, h), w), a3 = s.Row(p, Mirror(y - 3, h), w);
        ReadOnlySpan<byte> b1 = s.Row(p, Mirror(y + 1, h), w), b2 = s.Row(p, Mirror(y + 2, h), w), b3 = s.Row(p, Mirror(y + 3, h), w);
        Span<int> d0 = _columns[0].AsSpan(Reach, w), d1 = _columns[1].AsSpan(Reach, w), d2 = _columns[2].AsSpan(Reach, w), d3 = _columns[3].AsSpan(Reach, w);
        int x = 0;
        for (; x <= w - 8; x += 8)
        {
            Transform(U8.Load8(c, x) << 1, U8.Load8(a1, x) + U8.Load8(b1, x), U8.Load8(a2, x) + U8.Load8(b2, x), U8.Load8(a3, x) + U8.Load8(b3, x),
                out var f0, out var f1, out var f2, out var f3);
            f0.CopyTo(d0[x..]);
            f1.CopyTo(d1[x..]);
            f2.CopyTo(d2[x..]);
            f3.CopyTo(d3[x..]);
        }
        for (; x < w; x++)
        {
            int s0 = 2 * c[x], s1 = a1[x] + b1[x], s2 = a2[x] + b2[x], s3 = a3[x] + b3[x];
            (d0[x], d1[x], d2[x], d3[x]) = (s0 + s1 + s2 + s3, 2 * (s0 - s3) + s1 - s2, s0 - s1 - s2 + s3, s0 - s3 - 2 * (s1 - s2));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Horizontal(int[] c, int x, out Vector256<int> f0, out Vector256<int> f1, out Vector256<int> f2, out Vector256<int> f3)
    {
        ReadOnlySpan<int> s = c.AsSpan(x, 8 + 2 * Reach);
        Transform(At(s, 3) << 1, At(s, 2) + At(s, 4), At(s, 1) + At(s, 5), At(s, 0) + At(s, 6), out f0, out f1, out f2, out f3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> At(ReadOnlySpan<int> s, int i) => Vector256.Create(s.Slice(i, 8));
    }

    /// <summary>The transform of H.264.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(Vector256<int> s0, Vector256<int> s1, Vector256<int> s2, Vector256<int> s3,
        out Vector256<int> f0, out Vector256<int> f1, out Vector256<int> f2, out Vector256<int> f3)
    {
        Vector256<int> sum = s0 + s3, difference = s0 - s3, inner = s1 + s2, innerDifference = s1 - s2;
        f0 = sum + inner;
        f1 = (difference << 1) + innerDifference;
        f2 = sum - inner;
        f3 = difference - (innerDifference << 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Keep<TMode>(Vector256<int> c, Vector256<int> t) where TMode : struct, IMode
    {
        if (TMode.Value == Threshold.Hard) return c & Vector256.GreaterThan(Vector256.Abs(c), t);
        var less = c - Vector256.Min(Vector256.Max(c, -t), t);
        // medium: twice as much above the threshold, until the coefficient is reached
        return TMode.Value == Threshold.Soft ? less : Vector256.ConditionalSelect(Vector256.GreaterThan(Vector256.Abs(c), t << 1), c, less << 1);
    }
}
