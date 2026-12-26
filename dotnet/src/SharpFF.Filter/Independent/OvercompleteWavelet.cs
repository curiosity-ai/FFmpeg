// owdenoise: denoising with an overcomplete wavelet transform. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: R. Coifman, D. Donoho, "Translation-invariant de-noising" (1995) for shrinking the coefficients of a transform without decimation;
// D. Donoho, "De-noising by soft-thresholding", IEEE Trans. Inf. Theory 41 (1995); libavfilter/wavelet97.c (LGPL) for the taps of the 9/7
// wavelet; B. Bayer (IEEE ICC 1973) for the dither; doc/filters.texi and "ffmpeg -h filter=owdenoise". Scale of the strength, number of
// levels and rounding were measured (dotnet/licences/independent-filters.md).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

internal sealed class OvercompleteWavelet : VideoFilter
{
    private readonly Transform?[] _planes = new Transform?[3];
    private float _luma, _chroma;

    protected internal override void Init() => (_luma, _chroma) = ((float)Options.D("luma_strength"), (float)Options.D("chroma_strength"));

    protected internal override void ConfigureInput(Link l)
    {
        int depth = Options.I("depth");
        for (int p = 0; p < Math.Min(3, l.Desc.PlaneCount); p++)
            if (Strength(p) > 0) _planes[p] = p == 2 ? _planes[1] : new Transform(PlaneW(l, p), PlaneH(l, p), depth);
    }

    private float Strength(int p) => p == 0 ? _luma : _chroma;

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int h = PlaneH(In, p), bytes = In.Desc.LineSize(p, In.Width);
            if (p == 3 || _planes[p] is not { } t) CopyPlane(o, p, f, p, bytes, h);
            else if (Depth > 8) t.Run<U16>(f, o, p, Strength(p), (1 << Depth) - 1);
            else t.Run<U8>(f, o, p, Strength(p), 255);
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>The transform of one plane size with its memory: at each level a smooth picture and three pictures of details, all of full size.</summary>
    private sealed class Transform
    {
        private const int Reach = 4;
        private const float Sqrt2 = 1.41421356237309504880f;
        private static readonly float[] s_smooth = [0.6029490182363579f * Sqrt2, 0.2668641184428723f * Sqrt2, -0.07822326652898785f * Sqrt2, -0.01686411844287495f * Sqrt2, 0.02674875741080976f * Sqrt2];
        private static readonly float[] s_detail = [1.115087052456994f / Sqrt2, -0.5912717631142470f / Sqrt2, -0.05754352622849957f / Sqrt2, 0.09127176311424948f / Sqrt2, 0];
        /// <summary>Halved, as each sample is made from twice as many coefficients as necessary.</summary>
        private static readonly float[] s_fromSmooth = [1.115087052456994f / Sqrt2 / 2, 0.5912717631142470f / Sqrt2 / 2, -0.05754352622849957f / Sqrt2 / 2, -0.09127176311424948f / Sqrt2 / 2, 0];
        private static readonly float[] s_fromDetail = [0.6029490182363579f * Sqrt2 / 2, -0.2668641184428723f * Sqrt2 / 2, -0.07822326652898785f * Sqrt2 / 2, 0.01686411844287495f * Sqrt2 / 2, 0.02674875741080976f * Sqrt2 / 2];

        private readonly int _w, _h, _stride, _levels;
        private readonly float[] _smooth, _left, _right, _lineA, _lineB;
        private readonly float[][] _details;

        public Transform(int w, int h, int depth)
        {
            (_w, _h, _stride) = (w, h, w + 7 & ~7);
            _levels = Math.Min(depth, BitOperations.Log2((uint)Math.Min(w, h)));
            int size = _stride * h, margin = Reach << _levels;
            (_smooth, _left, _right) = (new float[size], new float[size], new float[size]);
            (_lineA, _lineB) = (new float[_stride + 2 * margin + 8], new float[_stride + 2 * margin + 8]);
            _details = new float[3 * _levels][];
            for (int i = 0; i < _details.Length; i++) _details[i] = new float[size];
        }

        public void Run<T>(Frame s, Frame d, int plane, float strength, int max) where T : struct, IPix
        {
            for (int y = 0; y < _h; y++)
            {
                var row = s.Row(plane, y, _w * T.Size);
                var o = Row(_smooth, y);
                for (int x = 0; x < _w; x++) o[x] = T.Get(row, x);
            }
            for (int i = 0; i < _levels; i++) Analyse(i, strength);
            for (int i = _levels - 1; i >= 0; i--) Synthesise(i);
            for (int y = 0; y < _h; y++)
            {
                var row = d.Row(plane, y, _w * T.Size);
                var o = Row(_smooth, y);
                // 8 bits are dithered, with the transposed matrix of ShiftedTransform; more bits are rounded down
                if (T.Size == 1)
                    for (int x = 0; x < _w; x++) T.Put(row, x, Math.Clamp((int)MathF.Floor(o[x] + (ShiftedTransform.Dither[(x & 7) << 3 | y & 7] + 0.5f) * (1f / 64)), 0, max));
                else
                    for (int x = 0; x < _w; x++) T.Put(row, x, Math.Clamp((int)MathF.Floor(o[x]), 0, max));
            }
        }

        private Span<float> Row(float[] p, int y) => p.AsSpan(y * _stride, _stride);

        /// <summary>The picture is mirrored at its first and last sample, separately for each of the <paramref name="step"/> interleaved pictures.</summary>
        private static int Mirror(int i, int n, int step)
        {
            int phase = i % step;
            if (phase < 0) phase += step;
            int k = (i - phase) / step, last = (n - 1 - phase) / step;
            if (last == 0) return phase;
            while ((uint)k > (uint)last) k = k < 0 ? -k : 2 * last - k;
            return k * step + phase;
        }

        private void Analyse(int level, float threshold)
        {
            int step = 1 << level;
            for (int y = 0; y < _h; y++)
            {
                var line = Extend(_lineA, Row(_smooth, y), step);
                Filter(line, step, s_smooth, Row(_left, y));
                Filter(line, step, s_detail, Row(_right, y));
            }
            for (int y = 0; y < _h; y++)
            {
                var l = new Lines(this, _left, y, step);
                l.Filter(s_smooth, Row(_smooth, y));
                l.Filter(s_detail, Row(_details[3 * level], y));
                l = new Lines(this, _right, y, step);
                l.Filter(s_smooth, Row(_details[3 * level + 1], y));
                l.Filter(s_detail, Row(_details[3 * level + 2], y));
            }
            for (int i = 0; i < 3; i++) Shrink(_details[3 * level + i], threshold);
        }

        private void Synthesise(int level)
        {
            int step = 1 << level;
            for (int y = 0; y < _h; y++)
            {
                Lines a = new(this, _smooth, y, step), b = new(this, _details[3 * level], y, step);
                a.Filter(s_fromSmooth, Row(_left, y));
                b.Add(s_fromDetail, Row(_left, y));
                a = new(this, _details[3 * level + 1], y, step);
                b = new(this, _details[3 * level + 2], y, step);
                a.Filter(s_fromSmooth, Row(_right, y));
                b.Add(s_fromDetail, Row(_right, y));
            }
            for (int y = 0; y < _h; y++)
            {
                var o = Row(_smooth, y);
                Filter(Extend(_lineA, Row(_left, y), step), step, s_fromSmooth, o);
                Filter<AddTo>(Extend(_lineB, Row(_right, y), step), step, s_fromDetail, o);
            }
        }

        private ReadOnlySpan<float> Extend(float[] line, ReadOnlySpan<float> s, int step)
        {
            int margin = Reach * step, w = _w;
            s[..w].CopyTo(line.AsSpan(margin));
            for (int i = 0; i < margin; i++)
            {
                line[margin - 1 - i] = s[Mirror(-1 - i, w, step)];
                line[margin + w + i] = s[Mirror(w + i, w, step)];
            }
            return line.AsSpan(0, _stride + 2 * margin);
        }

        private interface IStore { static abstract Vector256<float> Combine(Vector256<float> old, Vector256<float> v); }
        private readonly struct Set : IStore { public static Vector256<float> Combine(Vector256<float> old, Vector256<float> v) => v; }
        private readonly struct AddTo : IStore { public static Vector256<float> Combine(Vector256<float> old, Vector256<float> v) => old + v; }

        private static void Filter(ReadOnlySpan<float> line, int step, float[] taps, Span<float> d) => Filter<Set>(line, step, taps, d);

        private static void Filter<TStore>(ReadOnlySpan<float> line, int step, float[] taps, Span<float> d) where TStore : struct, IStore =>
            Weigh<TStore>(line.Slice(4 * step, d.Length), line.Slice(3 * step, d.Length), line.Slice(5 * step, d.Length), line.Slice(2 * step, d.Length), line.Slice(6 * step, d.Length),
                line.Slice(step, d.Length), line.Slice(7 * step, d.Length), line[..d.Length], line.Slice(8 * step, d.Length), taps, d);

        /// <summary>A line of a picture and the four before and behind it.</summary>
        private readonly ref struct Lines
        {
            private readonly ReadOnlySpan<float> _c, _a1, _b1, _a2, _b2, _a3, _b3, _a4, _b4;

            public Lines(Transform t, float[] p, int y, int step)
            {
                _c = t.Row(p, y);
                (_a1, _b1) = Two(1);
                (_a2, _b2) = Two(2);
                (_a3, _b3) = Two(3);
                (_a4, _b4) = Two(4);
                Pair Two(int k) => new(t.Row(p, Mirror(y - k * step, t._h, step)), t.Row(p, Mirror(y + k * step, t._h, step)));
            }

            public void Filter(float[] taps, Span<float> d) => Weigh<Set>(_c, _a1, _b1, _a2, _b2, _a3, _b3, _a4, _b4, taps, d);
            public void Add(float[] taps, Span<float> d) => Weigh<AddTo>(_c, _a1, _b1, _a2, _b2, _a3, _b3, _a4, _b4, taps, d);
        }

        private readonly ref struct Pair(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        {
            private readonly ReadOnlySpan<float> _a = a, _b = b;
            public void Deconstruct(out ReadOnlySpan<float> a, out ReadOnlySpan<float> b)
            {
                a = _a;
                b = _b;
            }
        }

        private static void Weigh<TStore>(ReadOnlySpan<float> c, ReadOnlySpan<float> a1, ReadOnlySpan<float> b1, ReadOnlySpan<float> a2, ReadOnlySpan<float> b2,
            ReadOnlySpan<float> a3, ReadOnlySpan<float> b3, ReadOnlySpan<float> a4, ReadOnlySpan<float> b4, float[] taps, Span<float> d) where TStore : struct, IStore
        {
            Vector256<float> t0 = Vector256.Create(taps[0]), t1 = Vector256.Create(taps[1]), t2 = Vector256.Create(taps[2]), t3 = Vector256.Create(taps[3]), t4 = Vector256.Create(taps[4]);
            for (int x = 0; x <= d.Length - 8; x += 8)
            {
                var v = t0 * At(c, x) + t1 * (At(a1, x) + At(b1, x)) + t2 * (At(a2, x) + At(b2, x)) + t3 * (At(a3, x) + At(b3, x)) + t4 * (At(a4, x) + At(b4, x));
                var o = d.Slice(x, 8);
                TStore.Combine(Vector256.Create((ReadOnlySpan<float>)o), v).CopyTo(o);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static Vector256<float> At(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, 8));
        }

        /// <summary>Soft threshold: coefficients get closer to zero, small ones become zero.</summary>
        private static void Shrink(float[] c, float threshold)
        {
            var t = Vector256.Create(threshold);
            for (var s = c.AsSpan(); s.Length >= 8; s = s[8..])
            {
                var v = Vector256.Create((ReadOnlySpan<float>)s);
                (v - Vector256.Min(Vector256.Max(v, -t), t)).CopyTo(s);
            }
        }
    }
}
