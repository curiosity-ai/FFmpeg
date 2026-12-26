// sab: blur whose kernel adapts to the shape of the picture. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, "ffmpeg -h filter=sab"; the bilateral filter of C. Tomasi and R. Manduchi, "Bilateral filtering for gray and color images",
// ICCV 1998, here with a smoothed picture as the guide; libswscale (LGPL) through GrayBlur; precision and borders measured from the output
// (dotnet/licences/independent-filters.md).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

internal sealed class ShapeAdaptiveBlur : VideoFilter
{
    private const int SpaceOne = 1 << 10, RangeOne = 1 << 12;
    /// <summary>Kernels end at 1.5 and 2.5 standard deviations.</summary>
    private const double SpaceQuality = 3, RangeQuality = 5;

    private sealed class PlaneFilter
    {
        private readonly int _w, _h, _r, _stride, _levels;
        private readonly GrayBlur _guideBlur;
        private readonly byte[] _guide, _source;
        /// <summary>Weights by position and by difference from the guide's centre sample.</summary>
        private readonly int[] _space, _range = new int[256];
        /// <summary>Low and high bytes of the first 64 range weights, in lanes for a byte shuffle.</summary>
        private readonly Vector256<byte>[] _low = new Vector256<byte>[4], _high = new Vector256<byte>[4];
        private readonly int[] _sum, _weight;

        public PlaneFilter(int w, int h, double radius, double guideRadius, double strength)
        {
            (_w, _h) = (w, h);
            _guideBlur = new(w, h, GrayBlur.Gaussian(guideRadius, SpaceQuality));
            var g = GrayBlur.Gaussian(radius, SpaceQuality);
            _r = g.Length / 2;
            _space = new int[g.Length * g.Length];
            for (int i = 0; i < _space.Length; i++) _space[i] = (int)Math.Floor(g[i / g.Length] * g[i % g.Length] * SpaceOne + 0.5);
            var d = GrayBlur.Gaussian(strength, RangeQuality);
            int middle = d.Length / 2;
            for (int i = 0; i <= middle && i < 256; i++) _range[i] = (int)Math.Floor(d[middle + i] / d[middle] * RangeOne + 0.5);
            _levels = Math.Min(middle, 255) + 1;
            for (int t = 0; t < 4; t++)
            {
                var (l, u) = (Vector128<byte>.Zero, Vector128<byte>.Zero);
                for (int i = 0; i < 16; i++) (l, u) = (l.WithElement(i, (byte)_range[16 * t + i]), u.WithElement(i, (byte)(_range[16 * t + i] >> 8)));
                (_low[t], _high[t]) = (Vector256.Create(l, l), Vector256.Create(u, u));
            }
            _stride = w + 2 * _r + 32;
            _guide = new byte[_stride * (h + 2 * _r)];
            _source = new byte[_stride * (h + 2 * _r)];
            (_sum, _weight) = (new int[w + 16], new int[w + 16]);
        }

        private static int Mirror(int i, int n)
        {
            if (n == 1) return 0;
            while ((uint)i >= (uint)n) i = i < 0 ? -i : 2 * (n - 1) - i;
            return i;
        }

        /// <summary>Mirrors the picture at its outermost samples.</summary>
        private void Extend(Span<byte> a)
        {
            int r = _r;
            for (int y = 0; y < _h; y++)
            {
                var row = a.Slice((y + r) * _stride, _w + 2 * r);
                for (int i = 1; i <= r; i++)
                {
                    row[r - i] = row[r + Mirror(-i, _w)];
                    row[r + _w - 1 + i] = row[r + Mirror(_w - 1 + i, _w)];
                }
            }
            for (int i = 1; i <= r; i++)
            {
                a.Slice((r + Mirror(-i, _h)) * _stride, _stride).CopyTo(a.Slice((r - i) * _stride, _stride));
                a.Slice((r + Mirror(_h - 1 + i, _h)) * _stride, _stride).CopyTo(a.Slice((r + _h - 1 + i) * _stride, _stride));
            }
        }

        public void Run(Frame s, Frame d, int p)
        {
            int size = 2 * _r + 1;
            _guideBlur.Run(s, p, _guide.AsSpan(_r * _stride + _r), _stride);
            for (int y = 0; y < _h; y++) s.Row(p, y, _w).CopyTo(_source.AsSpan((y + _r) * _stride + _r));
            Extend(_guide);
            Extend(_source);
            Span<int> sum = _sum, weight = _weight;
            for (int y = 0; y < _h; y++)
            {
                sum.Clear();
                weight.Clear();
                ReadOnlySpan<byte> centre = _guide.AsSpan((y + _r) * _stride + _r, _w);
                for (int j = 0; j < size; j++)
                    for (int i = 0; i < size; i++)
                    {
                        int k = _space[j * size + i], at = (y + j) * _stride + i;
                        if (k != 0) Add(centre, _guide.AsSpan(at, _w), _source.AsSpan(at, _w), k, sum, weight);
                    }
                var o = d.Row(p, y, _w);
                Divide(sum, weight, o);
            }
        }

        private void Add(ReadOnlySpan<byte> centre, ReadOnlySpan<byte> guide, ReadOnlySpan<byte> source, int k, Span<int> sum, Span<int> weight)
        {
            int x = 0;
            guide = guide[..centre.Length];
            source = source[..centre.Length];
            if (Avx2.IsSupported && _levels <= 64)
            {
                int tables = (_levels + 15) / 16;
                var vk = Vector256.Create(k);
                for (; x <= centre.Length - 32; x += 32)
                {
                    var (a, b) = (Vector256.Create(centre.Slice(x, 32)), Vector256.Create(guide.Slice(x, 32)));
                    var d = Vector256.Max(a, b) - Vector256.Min(a, b);
                    var (lo, hi) = (Vector256<byte>.Zero, Vector256<byte>.Zero);
                    for (int t = 0; t < tables; t++)
                    {
                        // a set top bit selects zero: bytes outside of this table get one
                        var at = d - Vector256.Create((byte)(16 * t));
                        at |= Vector256.GreaterThan(at, Vector256.Create((byte)15));
                        lo |= Avx2.Shuffle(_low[t], at);
                        hi |= Avx2.Shuffle(_high[t], at);
                    }
                    if ((lo | hi) == Vector256<byte>.Zero) continue;
                    var s = Vector256.Create(source.Slice(x, 32));
                    Four(lo.GetLower(), hi.GetLower(), s.GetLower(), vk, sum.Slice(x, 16), weight.Slice(x, 16));
                    Four(lo.GetUpper(), hi.GetUpper(), s.GetUpper(), vk, sum.Slice(x + 16, 16), weight.Slice(x + 16, 16));
                }
            }
            ReadOnlySpan<int> range = _range.AsSpan(0, 256);
            for (; x < centre.Length; x++)
            {
                int w = range[Math.Abs(centre[x] - guide[x]) & 255] * k;
                weight[x] += w;
                sum[x] += w * source[x];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Four(Vector128<byte> lo, Vector128<byte> hi, Vector128<byte> s, Vector256<int> k, Span<int> sum, Span<int> weight)
        {
            var w = Vector256.Create(Sse2.UnpackLow(lo, hi), Sse2.UnpackHigh(lo, hi)).AsInt16();
            Half(w.GetLower(), Vector128.WidenLower(s), k, sum, weight);
            Half(w.GetUpper(), Vector128.WidenUpper(s), k, sum[8..], weight[8..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Half(Vector128<short> w, Vector128<ushort> s, Vector256<int> k, Span<int> sum, Span<int> weight)
        {
            // all factors fit into 16 bits, products of two do not
            var p = Pix.MulAdd(Pix.Widen(w.AsUInt16()).AsInt16(), k.AsInt16());
            (Vector256.Create((ReadOnlySpan<int>)weight[..8]) + p).CopyTo(weight);
            (Vector256.Create((ReadOnlySpan<int>)sum[..8]) + p * Pix.Widen(s)).CopyTo(sum);
        }

        private static void Divide(ReadOnlySpan<int> sum, ReadOnlySpan<int> weight, Span<byte> o)
        {
            int x = 0;
            if (Vector256.IsHardwareAccelerated)
                for (; x <= o.Length - 8; x += 8)
                {
                    // both numbers are exact as doubles, and no quotient of such numbers rounds up to the next integer
                    var w = Vector256.Create(weight.Slice(x, 8));
                    var n = Vector256.Create(sum.Slice(x, 8)) + (w >> 1);
                    var (nl, nh) = Vector256.Widen(n);
                    var (wl, wh) = Vector256.Widen(w);
                    var (ql, qh) = (Vector256.ConvertToDouble(nl) / Vector256.ConvertToDouble(wl), Vector256.ConvertToDouble(nh) / Vector256.ConvertToDouble(wh));
                    var q = Avx.IsSupported ? Vector256.Create(Avx.ConvertToVector128Int32WithTruncation(ql), Avx.ConvertToVector128Int32WithTruncation(qh))
                        : Vector256.Narrow(Vector256.ConvertToInt64(ql), Vector256.ConvertToInt64(qh));
                    U8.Store8(o, x, q);
                }
            for (; x < o.Length; x++) o[x] = (byte)((sum[x] + (weight[x] >> 1)) / weight[x]);
        }
    }

    private readonly PlaneFilter[] _planes = new PlaneFilter[3];

    protected internal override void ConfigureInput(Link l)
    {
        var (radius, guide, strength) = (Options.F("luma_radius"), Options.F("luma_pre_filter_radius"), Options.F("luma_strength"));
        _planes[0] = new(l.Width, l.Height, radius, guide, strength);
        // values below those that luma may have stand for "not given"
        static float Or(float v, float luma) => v >= 0.1f ? v : luma;
        for (int p = 1; p < 3; p++)
            _planes[p] = new(PlaneW(l, p), PlaneH(l, p), Or(Options.F("chroma_radius"), radius), Or(Options.F("chroma_pre_filter_radius"), guide), Or(Options.F("chroma_strength"), strength));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < 3; p++) _planes[p].Run(f, o, p);
        Graph.Recycle(f);
        Send(0, o);
    }
}
