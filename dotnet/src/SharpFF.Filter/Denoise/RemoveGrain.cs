// Port of libavfilter/vf_removegrain.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using V = System.Runtime.Intrinsics.Vector256<short>;

namespace SharpFF.Filter;

public sealed class RemoveGrainFilter : VideoFilter
{
    private readonly int[] _modes = new int[4];
    private bool _skipOdd, _skipEven;

    protected internal override void ConfigureInput(Link l)
    {
        for (int i = 0; i < l.Desc.PlaneCount; i++)
        {
            _modes[i] = Options.I("m" + i);
            _skipOdd |= _modes[i] is 13 or 15;
            _skipEven |= _modes[i] is 14 or 16;
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            switch (_modes[p])
            {
                case 1: Plane<M1>(f, o, p, w, h); break;
                case 2: Plane<M2>(f, o, p, w, h); break;
                case 3: Plane<M3>(f, o, p, w, h); break;
                case 4: Plane<M4>(f, o, p, w, h); break;
                case 5: Plane<M5>(f, o, p, w, h); break;
                case 6: Plane<M6>(f, o, p, w, h); break;
                case 7: Plane<M7>(f, o, p, w, h); break;
                case 8: Plane<M8>(f, o, p, w, h); break;
                case 9: Plane<M9>(f, o, p, w, h); break;
                case 10: Plane<M10>(f, o, p, w, h); break;
                case 11 or 12: Plane<M11>(f, o, p, w, h); break;
                case 13 or 14: Plane<M13>(f, o, p, w, h); break;
                case 15 or 16: Plane<M15>(f, o, p, w, h); break;
                case 17: Plane<M17>(f, o, p, w, h); break;
                case 18: Plane<M18>(f, o, p, w, h); break;
                case 19: Plane<M19>(f, o, p, w, h); break;
                case 20: Plane<M20>(f, o, p, w, h); break;
                case 21: Plane<M21>(f, o, p, w, h); break;
                case 22: Plane<M22>(f, o, p, w, h); break;
                case 23: Plane<M23>(f, o, p, w, h); break;
                case 24: Plane<M24>(f, o, p, w, h); break;
                default: CopyPlane(o, p, f, p, w, h); break;
            }
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    /// <summary>A pixel c and its neighbours: a1 a2 a3 / a4 c a5 / a6 a7 a8.</summary>
    private interface IMode
    {
        static abstract V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8);
    }

    private void Plane<T>(Frame src, Frame dst, int p, int w, int h) where T : struct, IMode
    {
        Span<byte> pad = stackalloc byte[4 * 32];
        int inner = w - 2;
        for (int y = 0; y < h; y++)
        {
            var d = dst.Row(p, y, w);
            var s = src.Row(p, y, w);
            if (y == 0 || y == h - 1 || inner <= 0 || (_skipEven && (y & 1) == 0) || (_skipOdd && (y & 1) != 0))
            {
                s.CopyTo(d);
                continue;
            }
            ReadOnlySpan<byte> a = src.Row(p, y - 1, w), b = src.Row(p, y + 1, w);
            (d[0], d[w - 1]) = (s[0], s[w - 1]);
            if (inner >= 16)
            {
                for (int x = 0; x < inner; x += 16)
                {
                    int i = Math.Min(x, inner - 16);
                    Block<T>(a.Slice(i, 18), s.Slice(i, 18), b.Slice(i, 18), d.Slice(i + 1, 16));
                }
                continue;
            }
            a.CopyTo(pad);
            s.CopyTo(pad[32..]);
            b.CopyTo(pad[64..]);
            Block<T>(pad[..18], pad.Slice(32, 18), pad.Slice(64, 18), pad.Slice(96, 16));
            pad.Slice(96, inner).CopyTo(d[1..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Block<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> s, ReadOnlySpan<byte> b, Span<byte> d) where T : struct, IMode
    {
        var r = T.Do(L(s, 1), L(a, 0), L(a, 1), L(a, 2), L(s, 0), L(s, 2), L(b, 0), L(b, 1), L(b, 2)).AsUInt16();
        Vector128.Narrow(r.GetLower(), r.GetUpper()).CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V L(ReadOnlySpan<byte> s, int i)
    {
        var v = Vector128.Create(s.Slice(i, 16));
        return System.Runtime.Intrinsics.X86.Avx2.IsSupported ? System.Runtime.Intrinsics.X86.Avx2.ConvertToVector256Int16(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V Min(V a, V b) => Vector256.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V Max(V a, V b) => Vector256.Max(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V Min(V a, V b, V c, V d) => Min(Min(a, b), Min(c, d));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V Max(V a, V b, V c, V d) => Max(Max(a, b), Max(c, d));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V Clip(V c, V lo, V hi) => Min(Max(c, lo), hi);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V Abs(V v) => Vector256.Abs(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V Avg(V a, V b) => (a + b + V.One) >> 1;
    /// <summary>r1..r4 for the smallest of d1..d4, equal values in the order 4, 2, 3, 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Pick(V d1, V d2, V d3, V d4, V r1, V r2, V r3, V r4)
    {
        var m = Min(d1, d2, d3, d4);
        var r = Vector256.ConditionalSelect(Vector256.Equals(m, d3), r3, r1);
        r = Vector256.ConditionalSelect(Vector256.Equals(m, d2), r2, r);
        return Vector256.ConditionalSelect(Vector256.Equals(m, d4), r4, r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void Swap(ref V a, ref V b) => (a, b) = (Min(a, b), Max(a, b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Sorted(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8, int k)
    {
        // Batcher's network for eight values
        Swap(ref a1, ref a2); Swap(ref a3, ref a4); Swap(ref a5, ref a6); Swap(ref a7, ref a8);
        Swap(ref a1, ref a3); Swap(ref a2, ref a4); Swap(ref a5, ref a7); Swap(ref a6, ref a8);
        Swap(ref a2, ref a3); Swap(ref a6, ref a7);
        Swap(ref a1, ref a5); Swap(ref a2, ref a6); Swap(ref a3, ref a7); Swap(ref a4, ref a8);
        Swap(ref a3, ref a5); Swap(ref a4, ref a6);
        Swap(ref a2, ref a3); Swap(ref a4, ref a5); Swap(ref a6, ref a7);
        return k == 2 ? Clip(c, a2, a7) : k == 3 ? Clip(c, a3, a6) : Clip(c, a4, a5);
    }

    private readonly struct M1 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) =>
            Clip(c, Min(Min(a1, a2, a3, a4), Min(a5, a6, a7, a8)), Max(Max(a1, a2, a3, a4), Max(a5, a6, a7, a8)));
    }
    private readonly struct M2 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Sorted(c, a1, a2, a3, a4, a5, a6, a7, a8, 2);
    }
    private readonly struct M3 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Sorted(c, a1, a2, a3, a4, a5, a6, a7, a8, 3);
    }
    private readonly struct M4 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Sorted(c, a1, a2, a3, a4, a5, a6, a7, a8, 4);
    }

    /// <summary>Modes 5 to 9: the clipping interval of the axis with the least cost (weight c of the change, weight d of the interval).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Axis(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8, int wc, int wd)
    {
        V l1 = Min(a1, a8), h1 = Max(a1, a8), l2 = Min(a2, a7), h2 = Max(a2, a7), l3 = Min(a3, a6), h3 = Max(a3, a6), l4 = Min(a4, a5), h4 = Max(a4, a5);
        V r1 = Clip(c, l1, h1), r2 = Clip(c, l2, h2), r3 = Clip(c, l3, h3), r4 = Clip(c, l4, h4);
        return Pick(Cost(c, r1, l1, h1, wc, wd), Cost(c, r2, l2, h2, wc, wd), Cost(c, r3, l3, h3, wc, wd), Cost(c, r4, l4, h4, wc, wd), r1, r2, r3, r4);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Cost(V c, V r, V l, V h, int wc, int wd)
    {
        var v = wc == 0 ? V.Zero : wc == 2 ? Abs(c - r) << 1 : Abs(c - r);
        return wd == 0 ? v : v + (wd == 2 ? (h - l) << 1 : h - l);
    }
    private readonly struct M5 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Axis(c, a1, a2, a3, a4, a5, a6, a7, a8, 1, 0);
    }
    private readonly struct M6 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Axis(c, a1, a2, a3, a4, a5, a6, a7, a8, 2, 1);
    }
    private readonly struct M7 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Axis(c, a1, a2, a3, a4, a5, a6, a7, a8, 1, 1);
    }
    private readonly struct M8 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Axis(c, a1, a2, a3, a4, a5, a6, a7, a8, 1, 2);
    }
    private readonly struct M9 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => Axis(c, a1, a2, a3, a4, a5, a6, a7, a8, 0, 1);
    }

    private readonly struct M10 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            // the order for equal distances is 7 8 6 2 3 1 5 4
            V best = Abs(c - a7), r = a7;
            Take(c, a8, ref best, ref r);
            Take(c, a6, ref best, ref r);
            Take(c, a2, ref best, ref r);
            Take(c, a3, ref best, ref r);
            Take(c, a1, ref best, ref r);
            Take(c, a5, ref best, ref r);
            Take(c, a4, ref best, ref r);
            return r;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Take(V c, V a, ref V best, ref V r)
        {
            var d = Abs(c - a);
            r = Vector256.ConditionalSelect(Vector256.GreaterThan(best, d), a, r);
            best = Min(best, d);
        }
    }

    private readonly struct M11 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => ((c << 2) + ((a2 + a4 + a5 + a7) << 1) + a1 + a3 + a6 + a8 + Vector256.Create((short)8)) >> 4;
    }

    private readonly struct M13 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            V d1 = Abs(a1 - a8), d2 = Abs(a2 - a7), d3 = Abs(a3 - a6);
            return Pick(d1, d2, d3, V.AllBitsSet ^ Vector256.Create(short.MinValue), Avg(a1, a8), Avg(a2, a7), Avg(a3, a6), c);
        }
    }

    private readonly struct M15 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            V d1 = Abs(a1 - a8), d2 = Abs(a2 - a7), d3 = Abs(a3 - a6), max = V.AllBitsSet ^ Vector256.Create(short.MinValue);
            var avg = (((a2 + a7) << 1) + a1 + a3 + a6 + a8 + Vector256.Create((short)4)) >> 3;
            return Clip(avg, Pick(d1, d2, d3, max, Min(a1, a8), Min(a2, a7), Min(a3, a6), c), Pick(d1, d2, d3, max, Max(a1, a8), Max(a2, a7), Max(a3, a6), c));
        }
    }

    private readonly struct M17 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            V l = Max(Min(a1, a8), Min(a2, a7), Min(a3, a6), Min(a4, a5)), u = Min(Max(a1, a8), Max(a2, a7), Max(a3, a6), Max(a4, a5));
            return Clip(c, Min(l, u), Max(l, u));
        }
    }

    private readonly struct M18 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            V d1 = Max(Abs(c - a1), Abs(c - a8)), d2 = Max(Abs(c - a2), Abs(c - a7)), d3 = Max(Abs(c - a3), Abs(c - a6)), d4 = Max(Abs(c - a4), Abs(c - a5));
            return Clip(c, Pick(d1, d2, d3, d4, Min(a1, a8), Min(a2, a7), Min(a3, a6), Min(a4, a5)), Pick(d1, d2, d3, d4, Max(a1, a8), Max(a2, a7), Max(a3, a6), Max(a4, a5)));
        }
    }

    private readonly struct M19 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) => (a1 + a2 + a3 + a4 + a5 + a6 + a7 + a8 + Vector256.Create((short)4)) >> 3;
    }

    private readonly struct M20 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            var s = a1 + a2 + a3 + a4 + c + a5 + a6 + a7 + a8 + Vector256.Create((short)4);
            // s / 9 for s < 2304
            var m = Vector256.Create((short)7282);
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported) return System.Runtime.Intrinsics.X86.Avx2.MultiplyHigh(s, m);
            var (l, h) = Vector256.Widen(s);
            return Vector256.Narrow((l * 7282) >> 16, (h * 7282) >> 16);
        }
    }

    private readonly struct M21 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8) =>
            Clip(c, Min((a1 + a8) >> 1, (a2 + a7) >> 1, (a3 + a6) >> 1, (a4 + a5) >> 1), Max(Avg(a1, a8), Avg(a2, a7), Avg(a3, a6), Avg(a4, a5)));
    }

    private readonly struct M22 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            V l1 = Avg(a1, a8), l2 = Avg(a2, a7), l3 = Avg(a3, a6), l4 = Avg(a4, a5);
            return Clip(c, Min(l1, l2, l3, l4), Max(l1, l2, l3, l4));
        }
    }

    private readonly struct M23 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            V l1 = Min(a1, a8), h1 = Max(a1, a8), l2 = Min(a2, a7), h2 = Max(a2, a7), l3 = Min(a3, a6), h3 = Max(a3, a6), l4 = Min(a4, a5), h4 = Max(a4, a5);
            V d1 = h1 - l1, d2 = h2 - l2, d3 = h3 - l3, d4 = h4 - l4;
            var u = Max(Max(Min(c - h1, d1), Min(c - h2, d2), Min(c - h3, d3), Min(c - h4, d4)), V.Zero);
            var d = Max(Max(Min(l1 - c, d1), Min(l2 - c, d2), Min(l3 - c, d3), Min(l4 - c, d4)), V.Zero);
            return c - u + d;
        }
    }

    private readonly struct M24 : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static V Do(V c, V a1, V a2, V a3, V a4, V a5, V a6, V a7, V a8)
        {
            V l1 = Min(a1, a8), h1 = Max(a1, a8), l2 = Min(a2, a7), h2 = Max(a2, a7), l3 = Min(a3, a6), h3 = Max(a3, a6), l4 = Min(a4, a5), h4 = Max(a4, a5);
            V d1 = h1 - l1, d2 = h2 - l2, d3 = h3 - l3, d4 = h4 - l4;
            var u = Max(Max(T(c - h1, d1), T(c - h2, d2), T(c - h3, d3), T(c - h4, d4)), V.Zero);
            var d = Max(Max(T(l1 - c, d1), T(l2 - c, d2), T(l3 - c, d3), T(l4 - c, d4)), V.Zero);
            return c - u + d;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] private static V T(V t, V d) => Min(t, d - t);
    }
}
