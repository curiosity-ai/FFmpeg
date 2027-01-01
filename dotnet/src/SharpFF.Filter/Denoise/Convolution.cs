// Port of libavfilter/vf_convolution.c, convolution.h, vf_noise.c and vf_bitplanenoise.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using VI = System.Runtime.Intrinsics.Vector256<int>;

namespace SharpFF.Filter;

public sealed class ConvolutionFilter : VideoFilter
{
    private sealed class Kernel
    {
        public bool Copy;
        /// <summary>Position of every coefficient relative to the pixel.</summary>
        public int[] Coef = [], Dx = [], Dy = [], At = [];
        public int Radius;
        public float Rdiv, Bias;
    }

    private readonly Kernel[] _k = new Kernel[4];
    private readonly PaddedPlane _pad = new();

    protected internal override void ConfigureInput(Link l)
    {
        for (int i = 0; i < 4; i++)
        {
            if (Name == "convolution") { _k[i] = Parse(i); continue; }
            _k[i] = new() { Copy = (Options.I("planes") >> i & 1) == 0, Radius = 1, Rdiv = (float)Options.D("scale"), Bias = (float)Options.D("delta") };
        }
    }

    protected override void OnOptionsChanged() => ConfigureInput(In);

    private Kernel Parse(int i)
    {
        Span<int> m = stackalloc int[49];
        m.Clear();
        int n = 0;
        float sum = 0;
        foreach (string a in Options.Str(i + "m")!.Split([' ', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (n >= 49) break;
            if (FilterUtil.ScanInt(a) is { } v) m[n] = v;
            sum += m[n++];
        }
        if ((n & 1) == 0) throw Invalid($"number of matrix elements must be odd");
        int mode = Options.I(i + "mode"), size = n;
        if (mode == 0)
        {
            size = n switch { 9 => 3, 25 => 5, 49 => 7, _ => throw Invalid("a square matrix needs 9, 25 or 49 elements") };
        }
        if (sum == 0) sum = 1;
        var k = new Kernel { Radius = size / 2, Rdiv = (float)Options.D(i + "rdiv"), Bias = (float)Options.D(i + "bias") };
        if (k.Rdiv == 0) k.Rdiv = (float)(1.0 / sum);
        if (mode == 0)
        {
            k.Copy = k.Rdiv == 1 && k.Bias == 0;
            for (int j = 0; j < n; j++) k.Copy &= m[j] == (j == n / 2 ? 1 : 0);
        }
        List<int> c = [], dx = [], dy = [];
        for (int j = 0; j < n; j++)
        {
            if (m[j] == 0) continue;
            c.Add(m[j]);
            dx.Add(mode == 0 ? j % size - size / 2 : mode == 1 ? j - n / 2 : 0);
            dy.Add(mode == 0 ? j / size - size / 2 : mode == 2 ? j - n / 2 : 0);
        }
        (k.Coef, k.Dx, k.Dy, k.At) = ([.. c], [.. dx], [.. dy], new int[c.Count]);
        return k;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if (_k[p].Copy) CopyPlane(o, p, f, p, w * ((Depth + 7) / 8), h);
            else if (Depth <= 8) Plane<U8>(f, o, p, w, h);
            else Plane<U16>(f, o, p, w, h);
        }
        Send(0, o);
        Graph.Recycle(f);
    }

    private void Plane<T>(Frame f, Frame o, int p, int w, int h) where T : struct, IPix
    {
        var k = _k[p];
        _pad.Load(f, p, w, h, T.Size, k.Radius, Border.Reflect);
        switch (Name)
        {
            case "convolution": Matrix<T>(o, p, w, h, k); break;
            case "prewitt": Edge<T, Prewitt>(o, p, w, h, k); break;
            case "sobel": Edge<T, Sobel>(o, p, w, h, k); break;
            case "roberts": Edge<T, Roberts>(o, p, w, h, k); break;
            case "scharr": Edge<T, Scharr>(o, p, w, h, k); break;
            default: Edge<T, Kirsch>(o, p, w, h, k); break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<T>(Span<byte> d, int x, int w, VI v, Span<byte> last) where T : struct, IPix
    {
        if (x <= w - 8) { T.Store8(d, x, v); return; }
        T.Store8(last, 0, v);
        last[..((w - x) * T.Size)].CopyTo(d[(x * T.Size)..]);
    }

    private void Matrix<T>(Frame o, int p, int w, int h, Kernel k) where T : struct, IPix
    {
        Span<byte> last = stackalloc byte[16];
        for (int i = 0; i < k.At.Length; i++) k.At[i] = _pad.Origin + k.Dy[i] * _pad.Stride + k.Dx[i] * T.Size;
        var (mul, add, half, max) = (Vector256.Create(k.Rdiv), Vector256.Create(k.Bias), Vector256.Create(0.5f), Vector256.Create((1 << Depth) - 1));
        ReadOnlySpan<int> coef = k.Coef, at = k.At.AsSpan(0, coef.Length);
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w * T.Size);
            ReadOnlySpan<byte> s = _pad.Data.AsSpan(y * _pad.Stride);
            int x = 0;
            for (; x <= w - 16; x += 16)
            {
                VI a = VI.Zero, b = VI.Zero;
                for (int i = 0; i < coef.Length; i++)
                {
                    var c = Vector256.Create(coef[i]);
                    var t = s.Slice(at[i] + x * T.Size, 16 * T.Size);
                    a += T.Load8(t, 0) * c;
                    b += T.Load8(t, 8) * c;
                }
                T.Store8(d, x, Clip(Vector256.ConvertToSingle(a) * mul + add + half, max));
                T.Store8(d, x + 8, Clip(Vector256.ConvertToSingle(b) * mul + add + half, max));
            }
            for (; x < w; x += 8)
            {
                var a = VI.Zero;
                for (int i = 0; i < coef.Length; i++) a += T.Load8(s[(at[i] + x * T.Size)..], 0) * coef[i];
                Store<T>(d, x, w, Clip(Vector256.ConvertToSingle(a) * mul + add + half, max), last);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static VI Clip(Vector256<float> v, VI max) => Vector256.Min(Vector256.Max(Vector256.ConvertToInt32Native(v), VI.Zero), max);

    private interface IEdge
    {
        static abstract Vector256<float> Do(VI a, VI b, VI c, VI d, VI e, VI f, VI g, VI h, VI i);
    }

    private void Edge<T, TOp>(Frame o, int p, int w, int h, Kernel k) where T : struct, IPix where TOp : struct, IEdge
    {
        Span<byte> last = stackalloc byte[16];
        var (mul, add, max) = (Vector256.Create(k.Rdiv), Vector256.Create(k.Bias), Vector256.Create((1 << Depth) - 1));
        int z = T.Size, n = (w + 10) * z;
        for (int y = 0; y < h; y++)
        {
            var d = o.Row(p, y, w * z);
            ReadOnlySpan<byte> a = _pad.From(y - 1, -z)[..n], b = _pad.From(y, -z)[..n], c = _pad.From(y + 1, -z)[..n];
            for (int x = 0; x < w; x += 8)
            {
                var v = TOp.Do(T.Load8(a, x), T.Load8(a, x + 1), T.Load8(a, x + 2), T.Load8(b, x), T.Load8(b, x + 1), T.Load8(b, x + 2), T.Load8(c, x), T.Load8(c, x + 1), T.Load8(c, x + 2));
                Store<T>(d, x, w, Clip(v * mul + add, max), last);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Length(Vector256<float> a, Vector256<float> b) => Vector256.Sqrt(a * a + b * b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> F(VI a) => Vector256.ConvertToSingle(a);

    private readonly struct Prewitt : IEdge
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Do(VI a, VI b, VI c, VI d, VI e, VI f, VI g, VI h, VI i) => Length(F(g + h + i - a - b - c), F(c - a + f - d + i - g));
    }
    private readonly struct Sobel : IEdge
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Do(VI a, VI b, VI c, VI d, VI e, VI f, VI g, VI h, VI i) => Length(F(g + i - a - c + ((h - b) << 1)), F(c - a + i - g + ((f - d) << 1)));
    }
    private readonly struct Roberts : IEdge
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Do(VI a, VI b, VI c, VI d, VI e, VI f, VI g, VI h, VI i) => Length(F(a - b), F(e - d));
    }
    private readonly struct Scharr : IEdge
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Do(VI a, VI b, VI c, VI d, VI e, VI f, VI g, VI h, VI i) =>
            Length(F((g + i - a - c) * 47 + (h - b) * 162) * (1 / 256f), F((c - a + i - g) * 47 + (f - d) * 162) * (1 / 256f));
    }
    private readonly struct Kirsch : IEdge
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Do(VI a, VI b, VI c, VI d, VI e, VI f, VI g, VI h, VI i)
        {
            // every sum is 8 * (three neighbours in a row) - 3 * (all neighbours)
            VI ab = a + b, ih = i + h, all = ab + c + d + f + g + ih;
            // the reference mixes the middle samples of the left and right columns, so these are not the eight compass directions
            VI s0 = ab + c, s1 = b + c + d, s2 = c + d + f, s3 = d + f + g, s4 = f + g + h, s5 = g + ih, s6 = a + ih, s7 = ab + i;
            var m = Vector256.Max(Vector256.Max(Vector256.Max(s0, s1), Vector256.Max(s2, s3)), Vector256.Max(Vector256.Max(s4, s5), Vector256.Max(s6, s7)));
            return F(Vector256.Abs((m << 3) - all * 3));
        }
    }
}

public sealed class NoiseFilter : VideoFilter
{
    private const int MaxNoise = 5120, MaxShift = 1024, MaxRes = MaxNoise - MaxShift;
    private const int Uniform = 1, Temporal = 2, Averaged = 8, Pattern = 16;

    private sealed class Params(uint seed)
    {
        public readonly Lfg Lfg = new(seed);
        public int Flags;
        public readonly sbyte[] Noise = new sbyte[MaxNoise];
        public readonly int[] Prev = new int[3 * MaxRes], Shift = new int[MaxRes];
        public bool HaveShift;
    }

    private readonly Params?[] _p = new Params?[4];

    protected internal override void QueryFormats() => SetFormats(FormatLists.Where(static d => d.Has(PixFmtFlags.Planar) && (d.Comp[0].Depth & 7) == 0));

    protected internal override void Init()
    {
        int allSeed = Options.I("all_seed"), allStrength = Options.I("all_strength"), allFlags = Options.I("all_flags");
        for (int i = 0; i < 4; i++)
        {
            int strength = allStrength != 0 ? allStrength : Options.I($"c{i}_strength"), flags = allFlags != 0 ? allFlags : Options.I($"c{i}_flags");
            if (strength == 0) continue;
            _p[i] = new((uint)(allSeed >= 0 ? allSeed : 123457) + (uint)i * 31415U) { Flags = flags };
            Fill(_p[i]!, strength, flags);
        }
    }

    private static void Fill(Params p, int strength, int flags)
    {
        ReadOnlySpan<sbyte> patt = [-1, 0, 1, 0];
        var lfg = p.Lfg;
        int Rand(int range) => (int)((double)range * lfg.Next() / (uint.MaxValue + 1.0));
        for (int i = 0, j = 0; i < MaxNoise; i++, j++)
        {
            double v;
            if ((flags & Uniform) != 0)
            {
                int r = Rand(strength) - strength / 2, pt = patt[j % 4] * strength;
                v = (flags & (Averaged | Pattern)) switch
                {
                    Averaged | Pattern => r / 6 + pt * 0.25 / 3,
                    Averaged => r / 3,
                    Pattern => r / 2 + pt * 0.25,
                    _ => r,
                };
            }
            else
            {
                double x1, x2, w;
                do
                {
                    x1 = 2.0 * lfg.Next() / 4294967296f - 1.0;
                    x2 = 2.0 * lfg.Next() / 4294967296f - 1.0;
                    w = x1 * x1 + x2 * x2;
                } while (w >= 1.0);
                w = Math.Sqrt(-2.0 * Math.Log(w) / w);
                v = x1 * w * (strength / Math.Sqrt(3.0));
                if ((flags & Pattern) != 0) v = v / 2 + patt[j % 4] * strength * 0.35;
                v = Math.Clamp((float)v, -128f, 127f);
                if ((flags & Averaged) != 0) v /= 3.0;
            }
            p.Noise[i] = (sbyte)(int)v;
            if (Rand(6) == 0) j--;
        }
        for (int i = 0; i < p.Prev.Length; i++) p.Prev[i] = (int)(lfg.Next() & (MaxShift - 1));
    }

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        foreach (var q in _p)
        {
            if (q == null || (q.HaveShift && (q.Flags & Temporal) == 0)) continue;
            for (int i = 0; i < MaxRes; i++) q.Shift[i] = (int)(q.Lfg.Next() & (MaxShift - 1));
            q.HaveShift = true;
        }
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            if (_p[p] is not { } q) continue;
            int w = In.Desc.LineSize(p, In.Width), h = PlaneH(p);
            for (int y = 0; y < h; y++)
            {
                int ix = y & (MaxRes - 1), shift = q.Shift[ix];
                var row = f.Row(p, y, w);
                for (int x = 0; x < w; x += MaxRes)
                {
                    var r = row[x..Math.Min(w, x + MaxRes)];
                    if ((q.Flags & Averaged) != 0)
                    {
                        Average(r, q.Noise.AsSpan(q.Prev[3 * ix]), q.Noise.AsSpan(q.Prev[3 * ix + 1]), q.Noise.AsSpan(q.Prev[3 * ix + 2]));
                        q.Prev[3 * ix + shift % 3] = shift;
                    }
                    else AddNoise(r, q.Noise.AsSpan(shift, r.Length));
                }
            }
        }
        Send(0, f);
    }

    private static void AddNoise(Span<byte> d, ReadOnlySpan<sbyte> n)
    {
        int x = 0;
        var flip = Vector256.Create((byte)128);
        n = n[..d.Length];
        for (; x <= d.Length - 32; x += 32)
            (Vector256.AddSaturate((Vector256.Create((ReadOnlySpan<byte>)d.Slice(x, 32)) ^ flip).AsSByte(), Vector256.Create(n.Slice(x, 32))).AsByte() ^ flip).CopyTo(d[x..]);
        for (; x < d.Length; x++) d[x] = (byte)Math.Clamp(d[x] + n[x], 0, 255);
    }

    private static void Average(Span<byte> d, ReadOnlySpan<sbyte> a, ReadOnlySpan<sbyte> b, ReadOnlySpan<sbyte> c)
    {
        int x = 0;
        a = a[..d.Length];
        b = b[..d.Length];
        c = c[..d.Length];
        for (; x <= d.Length - 16; x += 16)
        {
            // the noise wraps at 8 bits, like in the SIMD code of the reference
            var s = Vector128.Create((ReadOnlySpan<byte>)d.Slice(x, 16)).AsSByte();
            var n = Vector128.Create(a.Slice(x, 16)) + Vector128.Create(b.Slice(x, 16)) + Vector128.Create(c.Slice(x, 16));
            var (sl, sh) = Vector128.Widen(s);
            var (nl, nh) = Vector128.Widen(n);
            (Vector128.NarrowWithSaturation((nl * sl) >> 7, (nh * sh) >> 7) + s).AsByte().CopyTo(d[x..]);
        }
        for (; x < d.Length; x++)
        {
            int s = (sbyte)d[x];
            d[x] = (byte)(s + (((a[x] + b[x] + c[x]) * s) >> 7));
        }
    }
}

public sealed class BitPlaneNoiseFilter : VideoFilter
{
    private string[] _keys = [];
    protected internal override void ConfigureInput(Link l) => _keys = [.. Enumerable.Range(0, l.Desc.NbComponents).Select(p => $"lavfi.bitplanenoise.{p}.{Options.I("bitplane")}")];

    protected override void OnFrame(int pad, Frame f)
    {
        var o = Options.B("filter") ? NewLike(f) : f;
        for (int p = 0; p < _keys.Length; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            long n = Depth <= 8 ? Plane<U8, byte>(f, o == f ? null : o, p, w, h) : Plane<U16, ushort>(f, o == f ? null : o, p, w, h);
            // the reference counts in a float
            float v = Math.Min(n, 1 << 24);
            v /= w * h;
            Meta(o, _keys[p], CFloat(1.0 - 2.0 * Math.Abs(v - 0.5)));
        }
        Send(0, o);
        if (o != f) Graph.Recycle(f);
    }

    private long Plane<T, TLane>(Frame f, Frame? o, int p, int w, int h) where T : struct, IPix where TLane : unmanaged, System.Numerics.INumber<TLane>
    {
        int bit = 1 << (Options.I("bitplane") - 1), factor = (1 << Depth) - 1, z = T.Size;
        long total = 0;
        var mask = RowOps.All<TLane>(bit);
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = f.Row(p, y, w * z), t = f.Row(p, h == 1 ? 0 : y < h - 1 ? y + 1 : y - 1, w * z);
            Span<byte> d = o == null ? default : o.Row(p, y, w * z);
            One(s, t, d, 0, Math.Min(1, w - 1));
            int x = 1;
            for (; (x + 1) * z + 32 <= w * z; x += 32 / z)
            {
                var v = RowOps.V<TLane>(s, x * z);
                var a = Vector256.Equals((v ^ RowOps.V<TLane>(s, (x - 1) * z)) & mask, Vector256<TLane>.Zero);
                var b = Vector256.Equals((v ^ RowOps.V<TLane>(s, (x + 1) * z)) & mask, Vector256<TLane>.Zero);
                var c = Vector256.Equals((v ^ RowOps.V<TLane>(t, x * z)) & mask, Vector256<TLane>.Zero);
                var m = (a & b) | (c & (a | b));
                total += System.Numerics.BitOperations.PopCount(m.AsByte().ExtractMostSignificantBits()) / z;
                if (o != null) (m & RowOps.All<TLane>(factor)).AsByte().CopyTo(d[(x * z)..]);
            }
            for (; x < w - 1; x++) total += Bit(s, d, x, T.Get(s, x - 1), T.Get(s, x + 1), T.Get(t, x));
            if (w > 1) One(s, t, d, w - 1, w - 2);

            void One(ReadOnlySpan<byte> s, ReadOnlySpan<byte> t, Span<byte> d, int x, int next) => total += Bit(s, d, x, T.Get(s, next), T.Get(t, next), T.Get(t, x));
        }
        return total;

        int Bit(ReadOnlySpan<byte> s, Span<byte> d, int x, int a, int b, int c)
        {
            int v = T.Get(s, x);
            int n = (((v ^ a) & bit) == 0 ? 1 : 0) + (((v ^ b) & bit) == 0 ? 1 : 0) + (((v ^ c) & bit) == 0 ? 1 : 0) > 1 ? 1 : 0;
            if (!d.IsEmpty) T.Put(d, x, factor * n);
            return n;
        }
    }
}
