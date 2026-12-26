// Port of libavfilter/vf_floodfill.c, vf_scroll.c, vf_shear.c, vf_pixelize.c, vf_lenscorrection.c and vf_epx.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class FloodFillFilter : VideoFilter
{
    private int[] _stack = new int[1024];

    protected override void OnFrame(int pad, Frame f)
    {
        int x = Options.I("x"), y = Options.I("y"), planes = In.Desc.PlaneCount;
        if (x < f.Width && y < f.Height)
        {
            Span<int> s = [Options.I("s0"), Options.I("s1"), Options.I("s2"), Options.I("s3")], d = [Options.I("d0"), Options.I("d1"), Options.I("d2"), Options.I("d3")];
            if (Depth == 8) Run<U8>(ref f, x, y, s[..planes], d[..planes]);
            else Run<U16>(ref f, x, y, s[..planes], d[..planes]);
        }
        Send(0, f);
    }

    private static bool Same<T>(Frame f, int x, int y, ReadOnlySpan<int> s) where T : struct, IPix
    {
        for (int p = 0; p < s.Length; p++) if (T.Get(f.Row(p, y, f.Width * T.Size), x) != s[p]) return false;
        return true;
    }

    private void Run<T>(ref Frame f, int x, int y, Span<int> s, ReadOnlySpan<int> d) where T : struct, IPix
    {
        int w = f.Width, h = f.Height, n = 0;
        for (int p = 0; p < s.Length; p++) if (s[p] < 0) s[p] = T.Get(f.Row(p, y, w * T.Size), x);
        if (d.SequenceEqual(s) || !Same<T>(f, x, y, s)) return;
        MakeWritable(f);
        // whole runs at a time; the order does not matter
        _stack[n++] = y * w + x;
        while (n > 0)
        {
            (y, x) = Math.DivRem(_stack[--n], w);
            if (!Same<T>(f, x, y, s)) continue;
            int x0 = x, x1 = x + 1;
            while (x0 > 0 && Same<T>(f, x0 - 1, y, s)) x0--;
            while (x1 < w && Same<T>(f, x1, y, s)) x1++;
            for (int p = 0; p < s.Length; p++)
            {
                var r = f.Row(p, y, w * T.Size);
                for (int i = x0; i < x1; i++) T.Put(r, i, d[p]);
            }
            for (int v = y - 1; v <= y + 1; v += 2)
            {
                if ((uint)v >= (uint)h) continue;
                bool inside = false;
                for (int i = x0; i < x1; i++)
                {
                    bool same = Same<T>(f, i, v, s);
                    if (same && !inside)
                    {
                        if (n == _stack.Length) Array.Resize(ref _stack, 2 * n);
                        _stack[n++] = v * w + i;
                    }
                    inside = same;
                }
            }
        }
    }
}

public sealed class ScrollFilter : VideoFilter
{
    private float _h, _v;

    protected internal override void ConfigureInput(Link l) => (_h, _v) = ((1f - (float)Options.D("hpos")) * l.Width, (1f - (float)Options.D("vpos")) * l.Height);

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        _h %= f.Width;
        _v %= f.Height;
        int hp = (int)_h, vp = (int)_v, bytes = (Depth + 7) >> 3;
        if (hp < 0) hp += f.Width;
        if (vp < 0) vp += f.Height;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            bool chroma = p is 1 or 2;
            int w = PlaneW(p) * bytes, h = PlaneH(p), x = (chroma ? MathUtil.CeilRShift(hp, In.Desc.Log2ChromaW) : hp) * bytes, v = chroma ? MathUtil.CeilRShift(vp, In.Desc.Log2ChromaH) : vp;
            for (int y = 0; y < h; y++)
            {
                ReadOnlySpan<byte> s = f.Row(p, (y + v) % h, w);
                var d = o.Row(p, y, w);
                if (x < w) s[x..].CopyTo(d);
                if (x > 0) s[..x].CopyTo(d[(w - x)..]);
            }
        }
        _h += (float)Options.D("horizontal") * f.Width;
        _v += (float)Options.D("vertical") * f.Height;
        Send(0, o);
        Graph.Recycle(f);
    }
}

public sealed class ShearFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    private DrawContext _draw = null!;
    private DrawContext.Color? _color;

    protected internal override void ConfigureOutput(Link o)
    {
        _draw = DrawContext.Create(o);
        _color = Options.Str("fillcolor") == "none" ? null : _draw.MakeColor(Options.Color("fillcolor"));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        if (_color is { } c) _draw.Fill(o, c, 0, 0, o.Width, o.Height);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
            if (Depth <= 8) Plane<U8>(f, o, p, PlaneW(p), PlaneH(p));
            else Plane<U16>(f, o, p, PlaneW(p), PlaneH(p));
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Plane<T>(Frame f, Frame o, int p, int w, int h) where T : struct, IPix
    {
        float shx = (float)Options.D("shx"), shy = (float)Options.D("shy");
        int hsub = p is 1 or 2 ? 1 << In.Desc.Log2ChromaW : 1, vsub = p is 1 or 2 ? 1 << In.Desc.Log2ChromaH : 1, stride = f.Stride(p), max = (1 << Depth) - 1;
        float wx = vsub * shx * h * 0.5f / hsub, wy = hsub * shy * w * 0.5f / vsub;
        ReadOnlySpan<byte> src = f.Data(p);
        if (Options.I("interp") == 0)
        {
            (wx, wy) = ((int)wx, (int)wy);
            for (int y = 0; y < h; y++)
            {
                var d = o.Row(p, y, w * T.Size);
                float ox = vsub * shx * y / hsub;
                for (int x = 0; x < w; x++)
                {
                    int sx = float.ConvertToIntegerNative<int>(x + ox - wx), sy = float.ConvertToIntegerNative<int>(y + hsub * shy * x / vsub - wy);
                    if ((uint)sx < (uint)(w - 1) && (uint)sy < (uint)(h - 1)) T.Put(d, x, T.Size == 1 ? src[sy * stride + sx] : T.Get(src[(sy * stride)..], sx));
                }
            }
            return;
        }
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w * T.Size);
            float ox = vsub * shx * y / hsub;
            for (int x = 0; x < w; x++)
            {
                float sx = x + ox - wx, sy = y + hsub * shy * x / vsub - wy;
                if (!(sx >= 0 && sx < w - 1 && sy >= 0 && sy < h - 1)) continue;
                int ax = (int)sx, ay = (int)sy;
                float du = sx - ax, dv = sy - ay, sum = 0;
                var a = src.Slice(ay * stride + ax * T.Size, 2 * T.Size);
                var b = src.Slice((ay + 1) * stride + ax * T.Size, 2 * T.Size);
                sum += (1f - du) * (1f - dv) * T.Get(a, 0);
                sum += du * (1f - dv) * T.Get(a, 1);
                sum += (1f - du) * dv * T.Get(b, 0);
                sum += du * dv * T.Get(b, 1);
                T.Put(d, x, Math.Clamp((int)MathF.Round(sum), 0, max));
            }
        }
    }

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class PixelizeFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        int lw = In.Desc.Log2ChromaW, lh = In.Desc.Log2ChromaH, cw = Math.Max(1, Options.I("width") >> lw), ch = Math.Max(1, Options.I("height") >> lh);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if ((Options.I("planes") >> p & 1) == 0) continue;
            var (bw, bh) = p is 1 or 2 ? (cw, ch) : (cw << lw, ch << lh);
            if (Depth <= 8) Plane<U8>(f, p, PlaneW(p), PlaneH(p), bw, bh);
            else Plane<U16>(f, p, PlaneW(p), PlaneH(p), bw, bh);
        }
        Send(0, f);
    }

    private void Plane<T>(Frame f, int p, int w, int h, int bw, int bh) where T : struct, IPix
    {
        int mode = Options.I("mode");
        Span<byte> data = f.Data(p);
        int stride = f.Stride(p);
        for (int y = 0; y < h; y += bh)
        {
            int rows = Math.Min(bh, h - y);
            for (int x = 0; x < w; x += bw)
            {
                int n = Math.Min(bw, w - x), v;
                if (mode == 0)
                {
                    long sum = 0;
                    for (int j = 0; j < rows; j++) sum += Sum<T>(data.Slice((y + j) * stride + x * T.Size, n * T.Size), n);
                    v = (int)((ulong)sum / (ulong)(n * rows));
                }
                else
                {
                    v = T.Get(data[(y * stride + x * T.Size)..], 0);
                    for (int j = 0; j < rows; j++) v = Extreme<T>(data.Slice((y + j) * stride + x * T.Size, n * T.Size), n, v, mode == 2);
                }
                for (int j = 0; j < rows; j++)
                {
                    var d = data.Slice((y + j) * stride + x * T.Size, n * T.Size);
                    if (T.Size == 1) d.Fill((byte)v);
                    else for (int i = 0; i < n; i++) T.Put(d, i, v);
                }
            }
        }
    }

    private static long Sum<T>(ReadOnlySpan<byte> s, int n) where T : struct, IPix
    {
        var v = Vector256<int>.Zero;
        int x = 0, sum;
        for (; x <= n - 8; x += 8) v += T.Load8(s, x);
        sum = Vector256.Sum(v);
        for (; x < n; x++) sum += T.Get(s, x);
        return sum;
    }

    private static int Extreme<T>(ReadOnlySpan<byte> s, int n, int v, bool max) where T : struct, IPix
    {
        int x = 0;
        if (n >= 8)
        {
            var m = Vector256.Create(v);
            if (max) for (; x <= n - 8; x += 8) m = Vector256.Max(m, T.Load8(s, x));
            else for (; x <= n - 8; x += 8) m = Vector256.Min(m, T.Load8(s, x));
            for (int i = 0; i < 8; i++) v = max ? Math.Max(v, m[i]) : Math.Min(v, m[i]);
        }
        for (; x < n; x++) v = max ? Math.Max(v, T.Get(s, x)) : Math.Min(v, T.Get(s, x));
        return v;
    }
}

public sealed class LensCorrectionFilter : VideoFilter
{
    protected override bool NeedsTopDown => true;

    /// <summary>The factors of the distance from the centre for bilinear interpolation; else the byte offsets of the source samples, -1 outside of the picture.</summary>
    private readonly int[][] _correction = [[], [], [], []];
    private readonly int[] _fill = new int[4], _strides = new int[4];

    protected internal override void ConfigureOutput(Link o)
    {
        FilterUtil.FillColor(In.Desc, Options.Color("fc"), _fill);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            _correction[p] = new int[PlaneW(p) * PlaneH(p)];
            _strides[p] = 0;
            if (Options.I("i") != 0) Correct(p, 0);
        }
    }

    /// <summary>Fills the table of plane p; with a stride by the offsets of the nearest samples in frames that have this stride.</summary>
    private void Correct(int p, int stride)
    {
        int w = PlaneW(p), h = PlaneH(p), xc = (int)(Options.D("cx") * w), yc = (int)(Options.D("cy") * h), k1 = (int)(Options.D("k1") * (1 << 24)), k2 = (int)(Options.D("k2") * (1 << 24)), size = Depth > 8 ? 2 : 1;
        long inv = (4L << 60) / (w * w + h * h);
        _strides[p] = stride;
        for (int j = 0; j < h; j++)
        {
            var t = _correction[p].AsSpan(j * w, w);
            int y = j - yc;
            for (int i = 0; i < t.Length; i++)
            {
                int x = i - xc;
                long r2 = ((x * x + y * y) * inv + (1L << 31)) >> 32, r4 = (r2 * r2 + (1 << 27)) >> 28;
                int m = (int)((r2 * k1 + r4 * k2 + (1L << 27) + (1L << 52)) >> 28);
                if (stride != 0)
                {
                    int sx = xc + (int)((long)m * x + (1 << 23) >> 24), sy = yc + (int)((long)m * y + (1 << 23) >> 24);
                    m = (uint)sx < (uint)w && (uint)sy < (uint)h ? sy * stride + sx * size : -1;
                }
                t[i] = m;
            }
        }
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        bool bilinear = Options.I("i") != 0;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if (bilinear)
            {
                if (Depth <= 8) Bilinear<U8>(f, o, p, w, h);
                else Bilinear<U16>(f, o, p, w, h);
                continue;
            }
            if (_strides[p] != f.Stride(p)) Correct(p, f.Stride(p));
            if (Depth <= 8) Nearest<U8>(f, o, p, w, h);
            else Nearest<U16>(f, o, p, w, h);
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Nearest<T>(Frame f, Frame o, int p, int w, int h) where T : struct, IPix
    {
        int fill = _fill[p];
        ReadOnlySpan<byte> src = f.Data(p);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<int> t = _correction[p].AsSpan(y * w, w);
            var d = o.Row(p, y, w * T.Size);
            for (int j = 0; j < t.Length; j++)
            {
                int at = t[j];
                if (T.Size == 1) d[j] = (uint)at < (uint)src.Length ? src[at] : (byte)fill;
                else T.Put(d, j, at >= 0 ? T.Get(src.Slice(at, T.Size), 0) : fill);
            }
        }
    }

    private void Bilinear<T>(Frame f, Frame o, int p, int w, int h) where T : struct, IPix
    {
        int xc = (int)(Options.D("cx") * w), yc = (int)(Options.D("cy") * h), stride = f.Stride(p), fill = _fill[p], top = (1 << Depth) - 1;
        ReadOnlySpan<byte> src = f.Data(p);
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w * T.Size);
            ReadOnlySpan<int> t = _correction[p].AsSpan(y * w, w);
            int oy = y - yc;
            for (int j = Avx2.IsSupported ? Blend<T>(src, d, t, xc, yc, oy, h, stride, fill, top) : 0; j < t.Length; j++)
            {
                long m = t[j], ox = j - xc, px = m * ox + (1 << 23), py = m * oy + (1 << 23);
                int x = xc + (int)(px >> 24), v = yc + (int)(py >> 24);
                if ((uint)x >= (uint)w || (uint)v >= (uint)h) { T.Put(d, j, fill); continue; }
                int at = v * stride + x * T.Size;
                int nx = x + 1 < w ? 1 : 0, ny = v + 1 < h ? stride : 0;
                const ulong max = (1 << 24) - 1, add = 1 << 23;
                ulong du = ox >= 0 ? (ulong)px & max : max - (((ulong)(m * -ox) + add) & max), dv = oy >= 0 ? (ulong)py & max : max - (((ulong)(m * -oy) + add) & max);
                ulong sum = (max - du) * (max - dv) * (ulong)T.Get(src.Slice(at, T.Size), 0);
                sum += du * (max - dv) * (ulong)T.Get(src[at..], nx);
                sum += (max - du) * dv * (ulong)T.Get(src[(at + ny)..], 0);
                sum += du * dv * (ulong)T.Get(src[(at + ny)..], nx);
                T.Put(d, j, (int)Math.Min((sum + (1UL << 47)) >> 48, (ulong)top));
            }
        }
    }

    /// <summary>The bilinear interpolation for most of a row; returns the number of samples done.</summary>
    private static int Blend<T>(ReadOnlySpan<byte> src, Span<byte> d, ReadOnlySpan<int> t, int xc, int yc, int oy, int h, int stride, int fill, int top) where T : struct, IPix
    {
        const int block = 64;
        // positions and weights of 24 bits, then the samples: the left ones in the low halves, the right ones in the high halves
        Span<int> offset = stackalloc int[block], right = stackalloc int[block], below = stackalloc int[block];
        Span<uint> upper = stackalloc uint[block], lower = stackalloc uint[block];
        int w = t.Length, done = w & ~7;
        Vector256<int> one = Vector256<int>.One, zero = Vector256<int>.Zero, fraction = Vector256.Create((1 << 24) - 1), half = Vector256.Create(1 << 23);
        Vector256<int> vw = Vector256.Create(w), vh = Vector256.Create(h), vxc = Vector256.Create(xc), vyc = Vector256.Create(yc), voy = Vector256.Create(oy), size = Vector256.Create(T.Size), vstride = Vector256.Create(stride), vfill = Vector256.Create(fill);
        // C counts from the other side for negative offsets, which gives one step less
        var bias = half.AsInt64() & Vector256.Create(0xffffffffL);
        var column = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7) - vxc;
        var lessY = Vector256.LessThan(voy, zero);
        for (int start = 0; start < done; start += block)
        {
            int n = Math.Min(block, done - start);
            for (int j = 0; j < n; j += 8, column += Vector256.Create(8))
            {
                var m = Vector256.Create(t.Slice(start + j, 8));
                var odd = Avx2.ShiftRightLogical(m.AsInt64(), 32).AsInt32();
                Vector256<long> px0 = Avx2.Multiply(m, column) + bias, px1 = Avx2.Multiply(odd, Avx2.ShiftRightLogical(column.AsInt64(), 32).AsInt32()) + bias;
                Vector256<long> py0 = Avx2.Multiply(m, voy) + bias, py1 = Avx2.Multiply(odd, voy) + bias;
                Vector256<int> x = vxc + Avx2.Blend((px0 >>> 24).AsInt32(), (px1 << 8).AsInt32(), 0xaa), y = vyc + Avx2.Blend((py0 >>> 24).AsInt32(), (py1 << 8).AsInt32(), 0xaa);
                Vector256<int> du = Avx2.Blend(px0.AsInt32(), (px1 << 32).AsInt32(), 0xaa) + Vector256.LessThan(column, zero) & fraction, dv = Avx2.Blend(py0.AsInt32(), (py1 << 32).AsInt32(), 0xaa) + lessY & fraction;
                var outside = Vector256.LessThan(x, zero) | Vector256.LessThan(y, zero) | ~Vector256.LessThan(x, vw) | ~Vector256.LessThan(y, vh);
                (Avx2.MultiplyLow(y, vstride) + Avx2.MultiplyLow(x, size) | outside).CopyTo(offset.Slice(j, 8));
                // the last column and row have no neighbour
                (du & Vector256.LessThan(x + one, vw)).CopyTo(right.Slice(j, 8));
                (dv & Vector256.LessThan(y + one, vh)).CopyTo(below.Slice(j, 8));
            }
            Gather<T>(src, stride, offset[..n], upper, lower);
            for (int j = 0; j < n; j += 8)
            {
                Vector256<uint> u = Vector256.Create<uint>(upper.Slice(j, 8)), l = Vector256.Create<uint>(lower.Slice(j, 8));
                Vector256<int> du = Vector256.Create<int>(right.Slice(j, 8)), dv = Vector256.Create<int>(below.Slice(j, 8)), at = Vector256.Create<int>(offset.Slice(j, 8));
                var v = T.Size == 1 ? Interpolate8(u, l, du.AsUInt32(), dv.AsUInt32(), fraction.AsUInt32()) : Vector256.Min(Interpolate16(u, l, du.AsUInt32(), dv.AsUInt32(), fraction.AsUInt32()), Vector256.Create(top));
                T.Store8(d, start + j, Vector256.ConditionalSelect(Vector256.LessThan(at, zero), vfill, v));
            }
        }
        return done;
    }

    /// <summary>The two samples at each offset and the two below them; at the end of the buffer zeros in place of samples that count for nothing.</summary>
    private static void Gather<T>(ReadOnlySpan<byte> src, int stride, ReadOnlySpan<int> offset, Span<uint> upper, Span<uint> lower) where T : struct, IPix
    {
        upper = upper[..offset.Length];
        lower = lower[..offset.Length];
        // starts at which both samples of a pair are in the buffer
        int pairs = src.Length - 2 * T.Size + 1;
        for (int j = 0; j < offset.Length; j++)
        {
            int at = offset[j], down = at + stride;
            if (at < 0) continue;
            if (down < pairs) (upper[j], lower[j]) = (Pair(src, at), Pair(src, down));
            else (upper[j], lower[j]) = (Edge(src, at), Edge(src, down));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Pair(ReadOnlySpan<byte> s, int at)
        {
            if (T.Size == 2) return BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(at, 4));
            uint v = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(at, 2));
            return (v | v << 8) & 0xff00ff;
        }

        static uint Edge(ReadOnlySpan<byte> s, int at)
        {
            uint v = at + T.Size <= s.Length ? (uint)T.Get(s.Slice(at, T.Size), 0) : 0;
            return at + 2 * T.Size <= s.Length ? v | (uint)T.Get(s.Slice(at + T.Size, T.Size), 0) << 16 : v;
        }
    }

    /// <summary>The sum of the four products of a sample and two weights of 24 bits, shifted right by 48. All column sums fit in 32 bits for samples of 8 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Interpolate8(Vector256<uint> u, Vector256<uint> l, Vector256<uint> du, Vector256<uint> dv, Vector256<uint> max)
    {
        Vector256<uint> low = Vector256.Create(0xffffu), ndu = max - du, ndv = max - dv;
        Vector256<uint> first = Avx2.MultiplyLow(u & low, ndv) + Avx2.MultiplyLow(l & low, dv), second = Avx2.MultiplyLow(u >>> 16, ndv) + Avx2.MultiplyLow(l >>> 16, dv);
        var round = Vector256.Create(1UL << 47);
        var even = Avx2.Multiply(first, ndu) + Avx2.Multiply(second, du) + round;
        var odd = Avx2.Multiply(Odd(first), Odd(ndu)) + Avx2.Multiply(Odd(second), Odd(du)) + round;
        return Avx2.Blend((even >>> 48).AsInt32(), (odd >>> 48 << 32).AsInt32(), 0xaa);
    }

    /// <summary>The same for samples of up to 16 bits: the column sums have 40 bits, so their high 8 bits are multiplied on their own.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Interpolate16(Vector256<uint> u, Vector256<uint> l, Vector256<uint> du, Vector256<uint> dv, Vector256<uint> max)
    {
        Vector256<uint> low = Vector256.Create(0xffffu), ndu = max - du, ndv = max - dv;
        Vector256<uint> p0 = u & low, p1 = u >>> 16, p2 = l & low, p3 = l >>> 16;
        var even = Four(p0, p1, p2, p3, du, ndu, dv, ndv);
        var odd = Four(Odd(p0), Odd(p1), Odd(p2), Odd(p3), Odd(du), Odd(ndu), Odd(dv), Odd(ndv));
        return Avx2.Blend(even.AsInt32(), (odd << 32).AsInt32(), 0xaa);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<ulong> Four(Vector256<uint> p0, Vector256<uint> p1, Vector256<uint> p2, Vector256<uint> p3, Vector256<uint> du, Vector256<uint> ndu, Vector256<uint> dv, Vector256<uint> ndv)
        {
            Vector256<ulong> first = Avx2.Multiply(p0, ndv) + Avx2.Multiply(p2, dv), second = Avx2.Multiply(p1, ndv) + Avx2.Multiply(p3, dv);
            var high = Avx2.Multiply((first >>> 32).AsUInt32(), ndu) + Avx2.Multiply((second >>> 32).AsUInt32(), du);
            return Avx2.Multiply(first.AsUInt32(), ndu) + Avx2.Multiply(second.AsUInt32(), du) + (high << 32) + Vector256.Create(1UL << 47) >>> 48;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<uint> Odd(Vector256<uint> v) => Avx2.ShiftRightLogical(v.AsUInt64(), 32).AsUInt32();

    protected override void OnOptionsChanged() => ConfigureOutput(Out);
}

public sealed class EpxFilter : VideoFilter
{
    private int _n;
    private uint[] _rows = [], _out = [];

    protected internal override void ConfigureOutput(Link o)
    {
        _n = Options.I("n");
        (o.Width, o.Height) = (In.Width * _n, In.Height * _n);
        (_rows, _out) = (new uint[3 * (In.Width + 10)], new uint[9 * (In.Width + 8)]);
    }

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height, s = w + 10, t = w + 8, n = _n;
        var o = NewLike(f);
        for (int y = 0; y < h; y++)
        {
            for (int k = 0; k < 3; k++)
            {
                var r = _rows.AsSpan(k * s, s);
                ReadOnlySpan<byte> b = f.Row(0, Math.Clamp(y + k - 1, 0, h - 1), 4 * w);
                int x = 0;
                for (; x <= w - 8; x += 8) Vector256.Create(b.Slice(4 * x, 32)).AsUInt32().CopyTo(r[(x + 1)..]);
                for (; x < w; x++) r[x + 1] = BinaryPrimitives.ReadUInt32LittleEndian(b[(4 * x)..]);
                r[0] = r[1];
                r[w + 1] = r[w];
            }
            if (n == 2) Scale2(_rows, s, _out, t, w);
            else Scale3(_rows, s, _out, t, w);
            for (int k = 0; k < n; k++)
            {
                var d = o.Row(0, y * n + k, 4 * n * w);
                ReadOnlySpan<uint> a = _out.AsSpan(k * n * t, w), b = _out.AsSpan((k * n + 1) * t, w), c = n == 3 ? _out.AsSpan((k * n + 2) * t, w) : default;
                for (int x = 0; x < a.Length; x++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(d, a[x]);
                    BinaryPrimitives.WriteUInt32LittleEndian(d[4..], b[x]);
                    if (n == 3) BinaryPrimitives.WriteUInt32LittleEndian(d[8..], c[x]);
                    d = d[(4 * n)..];
                }
            }
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<uint> V(uint[] a, int i) => Vector256.Create(a.AsSpan(i, 8));

    private static void Scale2(uint[] r, int s, uint[] o, int t, int w)
    {
        for (int x = 0; x < w; x += 8)
        {
            Vector256<uint> b = V(r, x + 1), d = V(r, s + x), e = V(r, s + x + 1), f = V(r, s + x + 2), h = V(r, 2 * s + x + 1);
            var use = ~(Vector256.Equals(b, h) | Vector256.Equals(d, f));
            Vector256.ConditionalSelect(use & Vector256.Equals(d, b), d, e).CopyTo(o, x);
            Vector256.ConditionalSelect(use & Vector256.Equals(b, f), f, e).CopyTo(o, t + x);
            Vector256.ConditionalSelect(use & Vector256.Equals(d, h), d, e).CopyTo(o, 2 * t + x);
            Vector256.ConditionalSelect(use & Vector256.Equals(h, f), f, e).CopyTo(o, 3 * t + x);
        }
    }

    private static void Scale3(uint[] r, int s, uint[] o, int t, int w)
    {
        for (int x = 0; x < w; x += 8)
        {
            Vector256<uint> a = V(r, x), b = V(r, x + 1), c = V(r, x + 2), d = V(r, s + x), e = V(r, s + x + 1), f = V(r, s + x + 2), g = V(r, 2 * s + x), h = V(r, 2 * s + x + 1), i = V(r, 2 * s + x + 2);
            var use = ~(Vector256.Equals(b, h) | Vector256.Equals(d, f));
            Vector256<uint> db = use & Vector256.Equals(d, b), bf = use & Vector256.Equals(b, f), dh = use & Vector256.Equals(d, h), hf = use & Vector256.Equals(h, f);
            Vector256<uint> na = ~Vector256.Equals(e, a), nc = ~Vector256.Equals(e, c), ng = ~Vector256.Equals(e, g), ni = ~Vector256.Equals(e, i);
            Vector256.ConditionalSelect(db, d, e).CopyTo(o, x);
            Vector256.ConditionalSelect(db & nc | bf & na, b, e).CopyTo(o, t + x);
            Vector256.ConditionalSelect(bf, f, e).CopyTo(o, 2 * t + x);
            Vector256.ConditionalSelect(db & ng | dh & na, d, e).CopyTo(o, 3 * t + x);
            e.CopyTo(o, 4 * t + x);
            Vector256.ConditionalSelect(bf & ni | hf & nc, f, e).CopyTo(o, 5 * t + x);
            Vector256.ConditionalSelect(dh, d, e).CopyTo(o, 6 * t + x);
            Vector256.ConditionalSelect(dh & ni | hf & ng, h, e).CopyTo(o, 7 * t + x);
            Vector256.ConditionalSelect(hf, f, e).CopyTo(o, 8 * t + x);
        }
    }
}
