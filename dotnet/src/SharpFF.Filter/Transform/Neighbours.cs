// Port of libavfilter/vf_neighbor.c and vf_hysteresis.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterTransform()
    {
        Add("erosion", static () => new NeighbourFilter(0));
        Add("dilation", static () => new NeighbourFilter(1));
        Add("deflate", static () => new NeighbourFilter(2));
        Add("inflate", static () => new NeighbourFilter(3));
        Add("hysteresis", static () => new HysteresisFilter());
        Add("floodfill", static () => new FloodFillFilter());
        Add("scroll", static () => new ScrollFilter());
        Add("shear", static () => new ShearFilter());
        Add("pixelize", static () => new PixelizeFilter());
        Add("lenscorrection", static () => new LensCorrectionFilter());
        Add("epx", static () => new EpxFilter());
        Add("framepack", static () => new FramePackFilter());
        RegisterTransformMore();
    }

    static partial void RegisterTransformMore();
}

/// <summary>erosion, dilation, deflate and inflate.</summary>
public sealed class NeighbourFilter(int mode) : VideoFilter
{
    private byte[] _scratch = [];

    protected internal override void ConfigureInput(Link l) => _scratch = new byte[RowOps.NeighbourScratch(l.Width * 2)];

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        int coordinates = mode < 2 ? Options.I("coordinates") : 255;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), max = Depth <= 8 ? 255 : (1 << Depth) - 1, t = Math.Min(Options.I(p switch { 0 => "threshold0", 1 => "threshold1", 2 => "threshold2", _ => "threshold3" }), max);
            if (t == 0) CopyPlane(o, p, f, p, w * (Depth > 8 ? 2 : 1), h);
            else if (Depth <= 8) Run<byte>(f, o, p, w, h, coordinates, t, max);
            else Run<ushort>(f, o, p, w, h, coordinates, t, max);
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Run<T>(Frame f, Frame o, int p, int w, int h, int coordinates, int threshold, int max) where T : unmanaged, INumber<T>
    {
        var t = RowOps.All<T>(threshold);
        Vector256<T> C(int bit) => (coordinates >> bit & 1) != 0 ? Vector256<T>.AllBitsSet : Vector256<T>.Zero;
        switch (mode)
        {
            case 0: RowOps.Neighbours<T, Erode<T>>(new(t, ~C(0), ~C(1), ~C(2), ~C(3), ~C(4), ~C(5), ~C(6), ~C(7)), f, o, p, w, h, true, false, _scratch); break;
            case 1: RowOps.Neighbours<T, Dilate<T>>(new(t, RowOps.All<T>(max - threshold), C(0), C(1), C(2), C(3), C(4), C(5), C(6), C(7)), f, o, p, w, h, true, false, _scratch); break;
            case 2: RowOps.Neighbours<T, Deflate<T>>(new(t), f, o, p, w, h, true, false, _scratch); break;
            default: RowOps.Neighbours<T, Inflate<T>>(new(t, RowOps.All<T>(max - threshold)), f, o, p, w, h, true, false, _scratch); break;
        }
    }

    /// <summary>The mean of eight neighbours, rounded down.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<T> Mean<T>(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d, Vector256<T> f, Vector256<T> g, Vector256<T> h, Vector256<T> i) where T : unmanaged
    {
        if (typeof(T) == typeof(byte))
        {
            var m = Vector256.Create((ushort)255);
            [MethodImpl(MethodImplOptions.AggressiveInlining)] Vector256<ushort> E(Vector256<T> v) => v.AsUInt16() & m;
            [MethodImpl(MethodImplOptions.AggressiveInlining)] static Vector256<ushort> O(Vector256<T> v) => v.AsUInt16() >>> 8;
            var even = E(a) + E(b) + E(c) + E(d) + E(f) + E(g) + E(h) + E(i) >>> 3;
            var odd = O(a) + O(b) + O(c) + O(d) + O(f) + O(g) + O(h) + O(i) >>> 3;
            return (even | odd << 8).As<ushort, T>();
        }
        var n = Vector256.Create(0xffffu);
        [MethodImpl(MethodImplOptions.AggressiveInlining)] Vector256<uint> L(Vector256<T> v) => v.AsUInt32() & n;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] static Vector256<uint> H(Vector256<T> v) => v.AsUInt32() >>> 16;
        var low = L(a) + L(b) + L(c) + L(d) + L(f) + L(g) + L(h) + L(i) >>> 3;
        var high = H(a) + H(b) + H(c) + H(d) + H(f) + H(g) + H(h) + H(i) >>> 3;
        return (low | high << 16).As<uint, T>();
    }

    private readonly struct Erode<T>(Vector256<T> t, Vector256<T> c0, Vector256<T> c1, Vector256<T> c2, Vector256<T> c3, Vector256<T> c4, Vector256<T> c5, Vector256<T> c6, Vector256<T> c7) : INeighbourOp<T> where T : unmanaged, INumber<T>
    {
        private readonly Vector256<T> _t = t, _0 = c0, _1 = c1, _2 = c2, _3 = c3, _4 = c4, _5 = c5, _6 = c6, _7 = c7;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d, Vector256<T> e, Vector256<T> f, Vector256<T> g, Vector256<T> h, Vector256<T> i)
        {
            var m = Vector256.Min(Vector256.Min(Vector256.Min(a | _0, b | _1), Vector256.Min(c | _2, d | _3)), Vector256.Min(Vector256.Min(f | _4, g | _5), Vector256.Min(h | _6, i | _7)));
            return Vector256.Max(Vector256.Min(m, e), Vector256.Max(e, _t) - _t);
        }
    }

    private readonly struct Dilate<T>(Vector256<T> t, Vector256<T> rest, Vector256<T> c0, Vector256<T> c1, Vector256<T> c2, Vector256<T> c3, Vector256<T> c4, Vector256<T> c5, Vector256<T> c6, Vector256<T> c7) : INeighbourOp<T> where T : unmanaged, INumber<T>
    {
        private readonly Vector256<T> _t = t, _rest = rest, _0 = c0, _1 = c1, _2 = c2, _3 = c3, _4 = c4, _5 = c5, _6 = c6, _7 = c7;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d, Vector256<T> e, Vector256<T> f, Vector256<T> g, Vector256<T> h, Vector256<T> i)
        {
            var m = Vector256.Max(Vector256.Max(Vector256.Max(a & _0, b & _1), Vector256.Max(c & _2, d & _3)), Vector256.Max(Vector256.Max(f & _4, g & _5), Vector256.Max(h & _6, i & _7)));
            return Vector256.Min(Vector256.Max(m, e), Vector256.Min(e, _rest) + _t);
        }
    }

    private readonly struct Deflate<T>(Vector256<T> t) : INeighbourOp<T> where T : unmanaged, INumber<T>
    {
        private readonly Vector256<T> _t = t;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d, Vector256<T> e, Vector256<T> f, Vector256<T> g, Vector256<T> h, Vector256<T> i) =>
            Vector256.Max(Vector256.Min(Mean(a, b, c, d, f, g, h, i), e), Vector256.Max(e, _t) - _t);
    }

    private readonly struct Inflate<T>(Vector256<T> t, Vector256<T> rest) : INeighbourOp<T> where T : unmanaged, INumber<T>
    {
        private readonly Vector256<T> _t = t, _rest = rest;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<T> Do(Vector256<T> a, Vector256<T> b, Vector256<T> c, Vector256<T> d, Vector256<T> e, Vector256<T> f, Vector256<T> g, Vector256<T> h, Vector256<T> i) =>
            Vector256.Min(Vector256.Max(Mean(a, b, c, d, f, g, h, i), e), Vector256.Min(e, _rest) + _t);
    }
}

public sealed class HysteresisFilter : SyncFilter
{
    private bool[] _seen = [];
    private int[] _stack = [];

    protected internal override void Init() => SetInputs(2);

    protected internal override void ConfigureOutput(Link o)
    {
        if (In.Width != Inputs[1]!.Width || In.Height != Inputs[1]!.Height) throw Invalid("First input link parameters do not match the corresponding second input link parameters");
        ConfigureAll(SyncExtend.Stop, SyncExtend.Infinity);
        Sync.Configure(Options);
        o.TimeBase = Sync.TimeBase;
        (_seen, _stack) = (new bool[In.Width * In.Height], new int[In.Width * In.Height]);
    }

    protected override void OnEvent()
    {
        // no second picture (eof_action=pass): the first one as it is, where C reads a null pointer
        Frame b = Sync.Peek(0)!, o;
        if (!Enabled || Sync.Peek(1) is not { } a) o = Clone(b);
        else
        {
            o = NewLike(b);
            for (int p = 0; p < In.Desc.PlaneCount; p++)
            {
                int w = PlaneW(p), h = PlaneH(p), n = w * (Depth > 8 ? 2 : 1);
                if ((Options.I("planes") >> p & 1) == 0) { CopyPlane(o, p, b, p, n, h); continue; }
                for (int y = 0; y < h; y++) o.Row(p, y, n).Clear();
                Array.Clear(_seen);
                if (Depth <= 8) Plane<U8>(b, a, o, p, w, h);
                else Plane<U16>(b, a, o, p, w, h);
            }
        }
        o.Pts = SyncPts;
        Send(0, o);
    }

    private void Plane<T>(Frame b, Frame a, Frame o, int p, int w, int h) where T : struct, IPix
    {
        int t = Options.I("threshold");
        var (seen, stack) = (_seen, _stack);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> br = b.Row(p, y, w * T.Size), ar = a.Row(p, y, w * T.Size);
            for (int x = 0; x < w; x++)
            {
                if (T.Get(br, x) <= t || T.Get(ar, x) <= t || seen[y * w + x]) continue;
                int n = 0;
                seen[y * w + x] = true;
                T.Put(o.Row(p, y, w * T.Size), x, T.Get(ar, x));
                stack[n++] = y * w + x;
                while (n > 0)
                {
                    var (py, px) = Math.DivRem(stack[--n], w);
                    for (int yy = Math.Max(py - 1, 0), y1 = Math.Min(py + 1, h - 1); yy <= y1; yy++)
                    {
                        var r = a.Row(p, yy, w * T.Size);
                        for (int xx = Math.Max(px - 1, 0), x1 = Math.Min(px + 1, w - 1); xx <= x1; xx++)
                        {
                            int v = T.Get(r, xx), at = yy * w + xx;
                            if (v <= t || seen[at]) continue;
                            seen[at] = true;
                            T.Put(o.Row(p, yy, w * T.Size), xx, v);
                            stack[n++] = at;
                        }
                    }
                }
            }
        }
    }
}
