// Port of libavcodec/dirac_dwt.c, libavcodec/dirac_dwt_template.c and libavcodec/x86/dirac_dwt.asm (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static SharpFF.Codec.Dirac.DiracSamples;

namespace SharpFF.Codec.Dirac;

/// <summary>
/// The inverse wavelet transform of one plane, done in place and in slices from top to bottom. With 16 bit coefficients the filters wrap
/// and saturate where the x86 versions do; damaged streams show the difference.
/// </summary>
internal sealed class DiracWavelet
{
    /// <summary>wavelet_idx of the bitstream.</summary>
    private const int Dd97 = 0, LeGall53 = 1, Dd137 = 2, Haar0 = 3, Haar1 = 4, Fidelity = 5, Daub97 = 6;

    /// <summary>Samples in front of a line in _temp.</summary>
    private const int Margin = 8;

    private byte[] _buffer = [], _temp = [];
    private int _origin, _width, _height, _stride, _type, _levels, _size;
    /// <summary>For every level the next line to do and the offsets of the lines that the filters still need.</summary>
    private readonly int[] _next = new int[DiracPlane.MaxLevels];
    private readonly int[][] _lines = [new int[8], new int[8], new int[8], new int[8], new int[8]];

    /// <summary>ff_spatial_idwt_init.</summary>
    public void Start(DiracPlane p, int type, int levels, int sampleSize)
    {
        (_buffer, _origin, _width, _height, _stride) = (p.Coefficients, p.Origin, p.CodedWidth, p.CodedHeight, p.CoefficientStride);
        (_type, _levels, _size) = (type, levels, sampleSize);
        if (_temp.Length < (_width + 4 * Margin) * sampleSize) _temp = new byte[(_width + 4 * Margin) * sampleSize];
        var (first, count) = type switch { Dd97 => (-5, 6), LeGall53 => (-1, 2), Dd137 => (-5, 8), Haar0 or Haar1 => (1, 0), Daub97 => (-3, 4), _ => (0, 0) };
        bool mirror = type is LeGall53 or Daub97;
        for (int level = 0; level < levels; level++)
        {
            int h = _height >> level;
            _next[level] = first;
            for (int i = 0; i < count; i++) _lines[level][i] = mirror ? Mirrored(first - 1 + i, h, level) : Clipped(first - 1 + i, h, level);
        }
    }

    /// <summary>avpriv_mirror.</summary>
    private int Mirrored(int y, int height, int level)
    {
        int last = height - 1;
        if (last == 0) y = 0;
        while ((uint)y > (uint)last) y = y < 0 ? -y : 2 * last - y;
        return _origin + y * (_stride << level);
    }

    /// <summary>The nearest line of the same parity.</summary>
    private int Clipped(int y, int height, int level) => _origin + Math.Clamp(y, y & 1, height - 2 + (y & 1)) * (_stride << level);

    /// <summary>ff_spatial_idwt_slice2: makes the lines before y final.</summary>
    public void Advance(int y)
    {
        if (_size == 2) Advance<short>(y);
        else Advance<int>(y);
    }

    private void Advance<E>(int y)
    {
        int support = _type switch { Dd97 or Dd137 => 7, LeGall53 => 3, Haar0 or Haar1 => 1, Daub97 => 5, _ => 0 };
        for (int level = _levels - 1; level >= 0; level--)
        {
            int w = _width >> level, h = _height >> level, end = Math.Min((y >> level) + support, h);
            for (; _next[level] <= end; _next[level] += 2)
            {
                if (_type == Fidelity)
                {
                    ComposeFidelity<E>(level, w, h);
                    _next[level] = h + 1;
                    break;
                }
                if (_type is Haar0 or Haar1) ComposeHaar<E>(level, w);
                else Compose<E>(level, w, h);
            }
        }
    }

    /// <summary>The filters that need lines around the current pair. A line is in reach when its number is not negative and below the height.</summary>
    private void Compose<E>(int level, int w, int h)
    {
        int y = _next[level], n = w * _size;
        int[] keep = _lines[level];
        Span<byte> d = _buffer;
        switch (_type)
        {
            case Dd97:
                (int l6, int l7) = (Clipped(y + 5, h, level), Clipped(y + 6, h, level));
                if ((uint)(y + 5) < (uint)h) Vertical3<E>(d, keep[5], l6, l7, n, false);
                if ((uint)(y + 1) < (uint)h) Vertical5<E>(d, keep[0], keep[2], keep[3], keep[4], l6, n, false);
                Horizontal<E>(d, y, h, w, keep);
                Array.Copy(keep, 2, keep, 0, 4);
                (keep[4], keep[5]) = (l6, l7);
                break;
            case LeGall53:
                (int m2, int m3) = (Mirrored(y + 1, h, level), Mirrored(y + 2, h, level));
                if ((uint)(y + 1) < (uint)h) Vertical3<E>(d, keep[1], m2, m3, n, false);
                if ((uint)y < (uint)h) Vertical3<E>(d, keep[0], keep[1], m2, n, true);
                Horizontal<E>(d, y, h, w, keep);
                (keep[0], keep[1]) = (m2, m3);
                break;
            case Dd137:
                (int l8, int l9) = (Clipped(y + 7, h, level), Clipped(y + 8, h, level));
                if ((uint)(y + 5) < (uint)h) Vertical5<E>(d, keep[3], keep[5], keep[6], keep[7], l9, n, true);
                if ((uint)(y + 1) < (uint)h) Vertical5<E>(d, keep[0], keep[2], keep[3], keep[4], keep[6], n, false);
                Horizontal<E>(d, y, h, w, keep);
                Array.Copy(keep, 2, keep, 0, 6);
                (keep[6], keep[7]) = (l8, l9);
                break;
            default:
                (int m4, int m5) = (Mirrored(y + 3, h, level), Mirrored(y + 4, h, level));
                if ((uint)(y + 3) < (uint)h) VerticalDaub<E>(d, keep[3], m4, m5, n, -1817, 2048, 12);
                if ((uint)(y + 2) < (uint)h) VerticalDaub<E>(d, keep[2], keep[3], m4, n, -113, 64, 7);
                if ((uint)(y + 1) < (uint)h) VerticalDaub<E>(d, keep[1], keep[2], keep[3], n, 217, 2048, 12);
                if ((uint)y < (uint)h) VerticalDaub<E>(d, keep[0], keep[1], keep[2], n, 6497, 2048, 12);
                Horizontal<E>(d, y, h, w, keep);
                (keep[0], keep[1], keep[2], keep[3]) = (keep[2], keep[3], m4, m5);
                break;
        }
    }

    private void Horizontal<E>(Span<byte> d, int y, int h, int w, int[] lines)
    {
        if ((uint)(y - 1) < (uint)h) Horizontal<E>(d, lines[0], w);
        if ((uint)y < (uint)h) Horizontal<E>(d, lines[1], w);
    }

    private void Horizontal<E>(Span<byte> d, int offset, int w)
    {
        if (w < 2) return;
        var line = d.Slice(offset, w * _size);
        Span<byte> temp = _temp;
        int half = (w >> 1) * _size;
        switch (_type)
        {
            case Dd97: HorizontalDd97<E>(line, temp, half); break;
            case LeGall53: Horizontal53<E>(line, temp, half); break;
            case Dd137: HorizontalDd137<E>(line, temp, half, Get<E>(d, offset + 2 * half - 3 * _size)); break;
            case Haar0: HorizontalHaar<E>(line, temp, half, 0); break;
            case Haar1: HorizontalHaar<E>(line, temp, half, 1); break;
            case Fidelity: HorizontalFidelity<E>(line, temp, half); break;
            default: HorizontalDaub<E>(line, temp, half); break;
        }
    }

    private void ComposeHaar<E>(int level, int w)
    {
        int stride = _stride << level, odd = _origin + _next[level] * stride, even = odd - stride;
        VerticalHaar<E>(_buffer, even, odd, w * _size);
        Horizontal<E>(_buffer, even, w);
        Horizontal<E>(_buffer, odd, w);
    }

    /// <summary>spatial_compose_fidelity: not in slices.</summary>
    private void ComposeFidelity<E>(int level, int w, int h)
    {
        int n = w * _size;
        Span<byte> d = _buffer;
        for (int odd = 1; odd >= 0; odd--)
            for (int y = odd; y < h; y += 2)
            {
                var c = d.Slice(_origin + y * (_stride << level), n);
                var s0 = Line(d, y - 7); var s1 = Line(d, y - 5); var s2 = Line(d, y - 3); var s3 = Line(d, y - 1);
                var s4 = Line(d, y + 1); var s5 = Line(d, y + 3); var s6 = Line(d, y + 5); var s7 = Line(d, y + 7);
                for (int x = 0; x < n; x += _size)
                    Put<E>(c, x, Get<E>(c, x) + Tap8(odd != 0, Get<E>(s0, x) + Get<E>(s7, x), Get<E>(s1, x) + Get<E>(s6, x), Get<E>(s2, x) + Get<E>(s5, x), Get<E>(s3, x) + Get<E>(s4, x)));
            }
        for (int y = 0; y < h; y++) Horizontal<E>(d, _origin + y * (_stride << level), w);

        ReadOnlySpan<byte> Line(Span<byte> all, int y) => all.Slice(Clipped(y, h, level), n);
    }

    /// <summary>COMPOSE_FIDELITYiH0 and L0 without the centre.</summary>
    private static int Tap8(bool high, int a, int b, int c, int d) =>
        high ? -2 * a + 10 * b - 25 * c + 81 * d + 128 >> 8 : -(-8 * a + 21 * b - 46 * c + 161 * d + 128 >> 8);

    // The x86 filters do whole vectors of 8 samples with 16 bit intermediate values, the C code does the rest with 32 bits. The vector loops
    // here do 16 samples; in the scalar loops the first 8 of the rest must wrap, if there are 8.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Wrap<E>(int v, int x, int n) => typeof(E) == typeof(short) && x < (n & ~15) ? (short)v : v;

    /// <summary>b -= (a + c + 2) >> 2, or for the high band b += (a + c + 1) >> 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<E> Tap2<E>(Vector256<E> a, Vector256<E> b, Vector256<E> c, bool high) =>
        high ? b + (a + c + Vector256<E>.One >> 1) : b - (a + c + Vector256<E>.One + Vector256<E>.One >> 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Tap2<E>(int a, int b, int c, bool high, int x, int n) =>
        high ? b + (Wrap<E>(a + c + 1, x, n) >> 1) : b - (Wrap<E>(a + c + 2, x, n) >> 2);

    /// <summary>(9 * (b + d) - a - e + round) >> shift. 16 bit samples: the sums wrap, the result saturates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<E> Tap4<E>(Vector256<E> a, Vector256<E> b, Vector256<E> d, Vector256<E> e, int shift)
    {
        if (typeof(E) == typeof(int))
            return ((b + d).AsInt32() * 9 - (a + e).AsInt32() + Vector256.Create(1 << shift - 1) >> shift).As<int, E>();
        var o = (a + e).AsInt16() - Vector256.Create((short)(1 << shift - 1));
        var m = (b + d).AsInt16();
        if (Avx2.IsSupported)
        {
            var weights = Vector256.Create(-1 << 16 | 9).AsInt16();
            var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(m, o), weights) >> shift;
            var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(m, o), weights) >> shift;
            return Avx2.PackSignedSaturate(lo, hi).As<short, E>();
        }
        return Vector256.NarrowWithSaturation(Vector256.WidenLower(m) * 9 - Vector256.WidenLower(o) >> shift,
            Vector256.WidenUpper(m) * 9 - Vector256.WidenUpper(o) >> shift).As<short, E>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Tap4<E>(int a, int b, int d, int e, int shift, int x, int n) =>
        typeof(E) == typeof(short) && x < (n & ~15)
            ? Math.Clamp(9 * (short)(b + d) - (short)(a + e - (1 << shift - 1)) >> shift, short.MinValue, short.MaxValue)
            : 9 * b + 9 * d - a - e + (1 << shift - 1) >> shift;

    /// <summary>vertical_compose53iL0 and vertical_compose_dirac53iH0. Offsets of three lines of n bytes.</summary>
    private static void Vertical3<E>(Span<byte> data, int l0, int l1, int l2, int n, bool high)
    {
        Span<byte> a = data.Slice(l0, n), b = data.Slice(l1, n), c = data.Slice(l2, n);
        int x = 0;
        if (high) for (; x <= n - 32; x += 32) Store(b, x, Tap2(Load<E>(a, x), Load<E>(b, x), Load<E>(c, x), true));
        else for (; x <= n - 32; x += 32) Store(b, x, Tap2(Load<E>(a, x), Load<E>(b, x), Load<E>(c, x), false));
        for (; x < n; x += SizeOf<E>()) Put<E>(b, x, Tap2<E>(Get<E>(a, x), Get<E>(b, x), Get<E>(c, x), high, x, n));
        if (IsTooShort<E>(n)) Vertical3<E>(data, l0 - 16, l1 - 16, l2 - 16, 16, high);
    }

    // They always do at least one vector: those for lines below 8 samples change the 8 before the lines instead, which can belong to others.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTooShort<E>(int n) => typeof(E) == typeof(short) && n < 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SizeOf<E>() => typeof(E) == typeof(short) ? 2 : 4;

    /// <summary>vertical_compose_dd97iH0 and vertical_compose_dd137iL0.</summary>
    private static void Vertical5<E>(Span<byte> data, int l0, int l1, int l2, int l3, int l4, int n, bool low)
    {
        Span<byte> a = data.Slice(l0, n), b = data.Slice(l1, n), c = data.Slice(l2, n), d = data.Slice(l3, n), e = data.Slice(l4, n);
        int x = 0;
        if (low) for (; x <= n - 32; x += 32) Store(c, x, Load<E>(c, x) - Tap4(Load<E>(a, x), Load<E>(b, x), Load<E>(d, x), Load<E>(e, x), 5));
        else for (; x <= n - 32; x += 32) Store(c, x, Load<E>(c, x) + Tap4(Load<E>(a, x), Load<E>(b, x), Load<E>(d, x), Load<E>(e, x), 4));
        for (; x < n; x += SizeOf<E>())
        {
            int v = Tap4<E>(Get<E>(a, x), Get<E>(b, x), Get<E>(d, x), Get<E>(e, x), low ? 5 : 4, x, n);
            Put<E>(c, x, Get<E>(c, x) + (low ? -v : v));
        }
        if (IsTooShort<E>(n)) Vertical5<E>(data, l0 - 16, l1 - 16, l2 - 16, l3 - 16, l4 - 16, 16, low);
    }

    /// <summary>vertical_compose_haar.</summary>
    private static void VerticalHaar<E>(Span<byte> data, int l0, int l1, int n)
    {
        Span<byte> a = data.Slice(l0, n), b = data.Slice(l1, n);
        int x = 0;
        for (; x <= n - 32; x += 32)
        {
            var h = Load<E>(b, x);
            var l = Load<E>(a, x) - (h + Vector256<E>.One >> 1);
            Store(a, x, l);
            Store(b, x, h + l);
        }
        for (; x < n; x += SizeOf<E>())
        {
            int h = Get<E>(b, x);
            Put<E>(a, x, Get<E>(a, x) - (Wrap<E>(h + 1, x, n) >> 1));
            Put<E>(b, x, h + Get<E>(a, x));
        }
        if (IsTooShort<E>(n)) VerticalHaar<E>(data, l0 - 16, l1 - 16, 16);
    }

    /// <summary>vertical_compose_daub97i*: b += (weight * (a + c) + round) >> shift, or b -= .. for negative weights.</summary>
    private static void VerticalDaub<E>(Span<byte> data, int l0, int l1, int l2, int n, int weight, int round, int shift)
    {
        Span<byte> a = data.Slice(l0, n), b = data.Slice(l1, n), c = data.Slice(l2, n);
        int step = 8 * SizeOf<E>(), x = 0;
        for (; x <= n - step; x += step) StoreWide<E>(b, x, Daub(LoadWide<E>(a, x), LoadWide<E>(b, x), LoadWide<E>(c, x), weight, round, shift));
        for (; x < n; x += SizeOf<E>()) Put<E>(b, x, Daub(Get<E>(a, x), Get<E>(b, x), Get<E>(c, x), weight, round, shift));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Daub(Vector256<int> a, Vector256<int> b, Vector256<int> c, int weight, int round, int shift)
    {
        var v = (a + c) * Math.Abs(weight) + Vector256.Create(round) >> shift;
        return weight < 0 ? b - v : b + v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Daub(int a, int b, int c, int weight, int round, int shift)
    {
        int v = Math.Abs(weight) * (a + c) + round >> shift;
        return weight < 0 ? b - v : b + v;
    }

    // Horizontal filters: b is the line, with n bytes of the low and then n bytes of the high band. The result overwrites the high band from
    // its start, but position 2x never passes n + x, so everything is read in time.

    /// <summary>horizontal_compose_dd97i.</summary>
    private static void HorizontalDd97<E>(Span<byte> b, Span<byte> temp, int n)
    {
        int size = SizeOf<E>(), x = size;
        Span<byte> h = b[n..], t = temp.Slice((Margin - 1) * size, n + 3 * size), l = t[size..];
        var one = Vector256<E>.One;
        // The x86 version does all of the low band.
        Put<E>(l, 0, Tap2<E>(Get<E>(h, 0), Get<E>(b, 0), Get<E>(h, 0), false, 0, 16));
        for (; x <= n - 32; x += 32) Store(l, x, Tap2(Load<E>(h, x - size), Load<E>(b, x), Load<E>(h, x), false));
        for (; x < n; x += size) Put<E>(l, x, Tap2<E>(Get<E>(h, x - size), Get<E>(b, x), Get<E>(h, x), false, 0, 16));
        ExtendEdges<E>(t, n);
        for (x = 0; x <= n - 32; x += 32)
        {
            var m = Load<E>(l, x);
            var o = Tap4(Load<E>(t, x), m, Load<E>(l, x + size), Load<E>(l, x + 2 * size), 4) + Load<E>(h, x);
            Zip(b, 2 * x, m + one >> 1, o + one >> 1);
        }
        for (; x < n; x += size)
        {
            int o = Get<E>(h, x) + Tap4<E>(Get<E>(t, x), Get<E>(l, x), Get<E>(l, x + size), Get<E>(l, x + 2 * size), 4, x, n) + 1;
            Put<E>(b, 2 * x, Wrap<E>(Get<E>(l, x) + 1, x, n) >> 1);
            Put<E>(b, 2 * x + size, Wrap<E>(o, x, n) >> 1);
        }
    }

    /// <summary>One sample in front of the low band and two behind it. t starts with the first of them.</summary>
    private static void ExtendEdges<E>(Span<byte> t, int n)
    {
        int size = SizeOf<E>(), last = Get<E>(t, n);
        Put<E>(t, 0, Get<E>(t, size));
        Put<E>(t, n + size, last);
        Put<E>(t, n + 2 * size, last);
    }

    // There are no x86 versions of the following ones: the C code has 32 bit intermediate values.

    /// <summary>horizontal_compose_dirac53i.</summary>
    private static void Horizontal53<E>(Span<byte> b, Span<byte> temp, int n)
    {
        int size = SizeOf<E>(), step = 8 * size, x = size;
        Span<byte> h = b[n..], l = temp[..(n + size)];
        var one = Vector256<int>.One;
        Put<E>(l, 0, Tap2<int>(Get<E>(h, 0), Get<E>(b, 0), Get<E>(h, 0), false, 0, 0));
        for (; x <= n - step; x += step) StoreWide<E>(l, x, Tap2(LoadWide<E>(h, x - size), LoadWide<E>(b, x), LoadWide<E>(h, x), false));
        for (; x < n; x += size) Put<E>(l, x, Tap2<int>(Get<E>(h, x - size), Get<E>(b, x), Get<E>(h, x), false, 0, 0));
        Put<E>(l, n, Get<E>(l, n - size));
        for (x = 0; x <= n - step; x += step)
        {
            var m = LoadWide<E>(l, x);
            var o = Tap2(m, LoadWide<E>(h, x), LoadWide<E>(l, x + size), true);
            if (typeof(E) == typeof(short)) o = o << 16 >> 16; // stored before it is halved
            ZipWide<E>(b, 2 * x, m + one >> 1, o + one >> 1);
        }
        for (; x < n; x += size)
        {
            int m = Get<E>(l, x), o = Tap2<int>(m, Get<E>(h, x), Get<E>(l, x + size), true, 0, 0);
            if (typeof(E) == typeof(short)) o = (short)o;
            Put<E>(b, 2 * x, m + 1 >> 1);
            Put<E>(b, 2 * x + size, o + 1 >> 1);
        }
    }

    /// <summary>horizontal_compose_dd137i. The third sample from the end can come before the line if this has only two.</summary>
    private static void HorizontalDd137<E>(Span<byte> b, Span<byte> temp, int n, int thirdLast)
    {
        int size = SizeOf<E>(), step = 8 * size, last = n - size, x = 0;
        Span<byte> h = b[n..], t = temp.Slice((Margin - 1) * size, n + 3 * size), l = t[size..];
        var one = Vector256<int>.One;
        for (; x < last; x += size)
        {
            if (x == 2 * size)
                for (; x <= last - step; x += step)
                    StoreWide<E>(l, x, LoadWide<E>(b, x) - Tap4(LoadWide<E>(h, x - 2 * size), LoadWide<E>(h, x - size), LoadWide<E>(h, x), LoadWide<E>(h, x + size), 5));
            if (x < last) Put<E>(l, x, Get<E>(b, x) - Tap4<int>(Get<E>(h, Math.Max(x - 2 * size, 0)), Get<E>(h, Math.Max(x - size, 0)), Get<E>(h, x), Get<E>(h, x + size), 5, 0, 0));
        }
        Put<E>(l, last, Get<E>(b, last) - Tap4<int>(thirdLast, Get<E>(b, 2 * n - 2 * size), Get<E>(h, last), Get<E>(h, last), 5, 0, 0));
        ExtendEdges<E>(t, n);
        for (x = 0; x <= n - step; x += step)
        {
            var m = LoadWide<E>(l, x);
            var o = LoadWide<E>(h, x) + Tap4(LoadWide<E>(t, x), m, LoadWide<E>(l, x + size), LoadWide<E>(l, x + 2 * size), 4);
            ZipWide<E>(b, 2 * x, m + one >> 1, o + one >> 1);
        }
        for (; x < n; x += size)
        {
            int m = Get<E>(l, x), o = Get<E>(h, x) + Tap4<int>(Get<E>(t, x), m, Get<E>(l, x + size), Get<E>(l, x + 2 * size), 4, 0, 0);
            Put<E>(b, 2 * x, m + 1 >> 1);
            Put<E>(b, 2 * x + size, o + 1 >> 1);
        }
    }

    /// <summary>horizontal_compose_haar0i and haar1i. These have x86 versions.</summary>
    private static void HorizontalHaar<E>(Span<byte> b, Span<byte> temp, int n, int shift)
    {
        int size = SizeOf<E>(), x = 0;
        Span<byte> h = b[n..], l = temp[..n];
        var one = Vector256<E>.One;
        var add = shift == 0 ? default : one;
        for (; x <= n - 32; x += 32) Store(l, x, Load<E>(b, x) - (Load<E>(h, x) + one >> 1));
        for (; x < n; x += size) Put<E>(l, x, Get<E>(b, x) - ((typeof(E) == typeof(short) ? (short)(Get<E>(h, x) + 1) : Get<E>(h, x) + 1) >> 1));
        for (x = 0; x <= n - 32; x += 32)
        {
            var m = Load<E>(l, x);
            Zip(b, 2 * x, m + add >> shift, Load<E>(h, x) + m + add >> shift);
        }
        for (; x < n; x += size)
        {
            int m = Get<E>(l, x), o = Get<E>(h, x) + m;
            Put<E>(b, 2 * x, Wrap<E>(m + shift, x, n) >> shift);
            Put<E>(b, 2 * x + size, Wrap<E>(o + shift, x, n) >> shift);
        }
    }

    /// <summary>horizontal_compose_fidelityi. No known encoder uses it.</summary>
    private static void HorizontalFidelity<E>(Span<byte> b, Span<byte> temp, int n)
    {
        int size = SizeOf<E>();
        Span<byte> low = b[..n], high = b[n..], h = temp[..n], l = temp.Slice(n, n);
        for (int x = 0; x < n; x += size) Put<E>(h, x, Get<E>(high, x) + Sum(low, x - 3 * size, true));
        for (int x = 0; x < n; x += size) Put<E>(l, x, Get<E>(low, x) + Sum(h, x - 4 * size, false));
        for (int x = 0; x < n; x += size)
        {
            Put<E>(b, 2 * x, Get<E>(l, x));
            Put<E>(b, 2 * x + size, Get<E>(h, x));
        }

        int Sum(ReadOnlySpan<byte> s, int first, bool isHigh) => Tap8(isHigh, At(s, first) + At(s, first + 7 * size),
            At(s, first + size) + At(s, first + 6 * size), At(s, first + 2 * size) + At(s, first + 5 * size), At(s, first + 3 * size) + At(s, first + 4 * size));
        int At(ReadOnlySpan<byte> s, int x) => Get<E>(s, Math.Clamp(x, 0, n - size));
    }

    /// <summary>horizontal_compose_daub97i.</summary>
    private static void HorizontalDaub<E>(Span<byte> b, Span<byte> temp, int n)
    {
        int size = SizeOf<E>();
        Span<byte> h = b[n..], l = temp[..n], m = temp.Slice(n, n);
        for (int x = 0; x < n; x += size) Put<E>(l, x, Daub(Get<E>(h, Math.Max(x - size, 0)), Get<E>(b, x), Get<E>(h, x), -1817, 2048, 12));
        for (int x = 0; x < n; x += size) Put<E>(m, x, Daub(Get<E>(l, x), Get<E>(h, x), Get<E>(l, Math.Min(x + size, n - size)), -113, 64, 7));
        int even = Daub(Get<E>(m, 0), Get<E>(l, 0), Get<E>(m, 0), 217, 2048, 12);
        for (int x = 0; x < n - size; x += size)
        {
            int next = Daub(Get<E>(m, x), Get<E>(l, x + size), Get<E>(m, x + size), 217, 2048, 12);
            Put<E>(b, 2 * x, even >> 1);
            Put<E>(b, 2 * x + size, Daub(even, Get<E>(m, x), next, 6497, 2048, 12) >> 1);
            even = next;
        }
        Put<E>(b, 2 * (n - size), even >> 1);
        // C shifts the last sample as unsigned, which always sets the sign of an int.
        Put<E>(b, 2 * n - size, ~(int)(~(uint)Daub(even, Get<E>(m, n - size), even, 6497, 2048, 12) >> 1));
    }
}
