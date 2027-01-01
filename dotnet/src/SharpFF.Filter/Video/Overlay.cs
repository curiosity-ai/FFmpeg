// Port of libavfilter/vf_overlay.c and x86/vf_overlay.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.Filter;

/// <summary>Draws the second input over the first.</summary>
public sealed class OverlayFilter : Filter
{
    private static readonly string[] s_vars = ["main_w", "W", "main_h", "H", "overlay_w", "w", "overlay_h", "h", "hsub", "vsub", "x", "y", "n", "t"];
    private static readonly PixelFormat[] s_alpha = [Yuva420p, Yuva422p, Yuva444p, Yuva420p10le, Yuva422p10le, Yuva444p10le, Argb, Abgr, Rgba, Bgra, Gbrap];
    private static readonly (PixelFormat[] Main, PixelFormat[] Over)[] s_formats =
    [
        ([Yuv420p, Yuvj420p, Yuva420p, Nv12, Nv21], [Yuva420p]), ([Yuv420p10le, Yuva420p10le], [Yuva420p10le]), ([Yuv422p, Yuvj422p, Yuva422p], [Yuva422p]), ([Yuv422p10le, Yuva422p10le], [Yuva422p10le]),
        ([Yuv444p, Yuvj444p, Yuva444p], [Yuva444p]), ([Yuv444p10le, Yuva444p10le], [Yuva444p10le]), ([Argb, Rgba, Abgr, Bgra, Rgb24, Bgr24], [Argb, Rgba, Abgr, Bgra]), ([Gbrp, Gbrap], [Gbrap]),
    ];
    private readonly double[] _v = new double[s_vars.Length];
    private Expr _xe = null!, _ye = null!;
    private int _format, _x, _y, _hsub, _vsub, _alphaMode;
    private bool _perFrame, _mainAlpha, _mainStraight, _straight;
    private FrameSync _sync = null!;

    public OverlayFilter() => InputTypes = [MediaType.Video, MediaType.Video];
    protected override bool InternalTimeline => true;
    protected override bool UsesFrameSync => true;

    protected internal override void Init()
    {
        _xe = Expr.Parse(Options.Str("x"), s_vars);
        _ye = Expr.Parse(Options.Str("y"), s_vars);
        _perFrame = Options.Int("eval", 0, 1, ("init", 0), ("frame", 1)) == 1;
        _format = Options.Int("format", 0, 8, ("yuv420", 0), ("yuv420p10", 1), ("yuv422", 2), ("yuv422p10", 3), ("yuv444", 4), ("yuv444p10", 5), ("rgb", 6), ("gbrp", 7), ("auto", 8));
        _alphaMode = Options.Int("alpha", 0, 2, ("auto", 0), ("unknown", 0), ("premultiplied", 1), ("straight", 2));
        _sync = new(this, 2, i => Inputs[i]!.Src.Request(), Blend, pts => SendEof(0, Rescale(pts, _sync.TimeBase, Out.TimeBase)));
    }

    protected internal override void QueryFormats()
    {
        if (_alphaMode != 0) Inputs[1]!.In.AlphaModes = ValueSet<int>.Of(_alphaMode);
        if (_format == 8) { SetFormats(FormatLists.Of(s_alpha)); return; }
        var main = ValueSet<int>.Of(FormatLists.Of(s_formats[_format].Main));
        Inputs[0]!.In.Formats = main;
        Out.Out.Formats = main;
        Inputs[1]!.In.Formats = ValueSet<int>.Of(FormatLists.Of(s_formats[_format].Over));
    }

    protected internal override void ConfigureInput(Link l)
    {
        if (l.DstPad == 0)
        {
            (_hsub, _vsub, _mainAlpha) = (l.Desc.Log2ChromaW, l.Desc.Log2ChromaH, Array.IndexOf(s_alpha, l.PixelFormat) >= 0);
            return;
        }
        _v[8] = 1 << l.Desc.Log2ChromaW;
        _v[9] = 1 << l.Desc.Log2ChromaH;
        SetSizes(In.Width, In.Height, l.Width, l.Height);
        _v[10] = _v[11] = _v[13] = double.NaN;
        if (!_perFrame) Eval();
    }

    protected internal override void ConfigureOutput(Link o)
    {
        (o.Width, o.Height, o.TimeBase) = (In.Width, In.Height, In.TimeBase);
        _sync.ConfigureDual(In, Inputs[1]!, Options);
    }

    private void SetSizes(int mw, int mh, int ow, int oh)
    {
        _v[0] = _v[1] = mw;
        _v[2] = _v[3] = mh;
        _v[4] = _v[5] = ow;
        _v[6] = _v[7] = oh;
    }

    private static int Normalize(double d, int sub) => double.IsNaN(d) ? int.MaxValue : (d is >= 2147483648.0 or < -2147483648.0 ? int.MinValue : (int)d) & -(1 << sub);

    private void Eval()
    {
        _v[10] = _xe.Eval(_v);
        _v[11] = _ye.Eval(_v);
        _v[10] = _xe.Eval(_v);
        _x = Normalize(_v[10], _hsub);
        _y = Normalize(_v[11], _vsub);
    }

    protected override void OnFrame(int pad, Frame f) => _sync.Push(pad, f);
    protected override void OnEof(int pad, long pts) => _sync.PushEof(pad, pts);
    protected internal override bool Request() => !_sync.Finished && _sync.Request();

    private void Blend()
    {
        var m = _sync.Take(0)!;
        m.Pts = MathUtil.RescaleQ(_sync.Pts, _sync.TimeBase, Out.TimeBase);
        var o = Enabled ? _sync.Peek(1) : null;
        if (o is not null)
        {
            MakeWritable(m);
            if (_perFrame)
            {
                _v[12] = _sync[0].Consumed;
                _v[13] = m.Pts == FFConst.NoPts ? double.NaN : m.Pts * In.TimeBase.ToDouble();
                SetSizes(m.Width, m.Height, o.Width, o.Height);
                Eval();
            }
            if (_x < m.Width && (long)_x + o.Width >= 0 && _y < m.Height && (long)_y + o.Height >= 0) Draw(m, o);
        }
        Send(0, m);
    }

    private void Draw(Frame m, Frame o)
    {
        var d = In.Desc;
        // the assembly of the C code takes a premultiplied overlay for a straight one when the main input has no alpha (it looks at the wrong link)
        (_mainStraight, _straight) = (_mainAlpha && In.AlphaMode != 1, Inputs[1]!.AlphaMode != 1);
        if (d.Has(PixFmtFlags.Rgb) && !d.Has(PixFmtFlags.Planar)) { Packed(m, o); return; }
        bool rgb = d.Has(PixFmtFlags.Rgb), wide = d.Comp[0].Depth > 8;
        for (int i = 0; i < 3; i++)
        {
            var c = d.Comp[rgb ? (i + 1) % 3 : i];
            if (wide) Plane16(m, o, i, i == 0 ? 0 : _hsub, i == 0 ? 0 : _vsub, c.Plane);
            else Plane8(m, o, i, i == 0 ? 0 : _hsub, i == 0 ? 0 : _vsub, c.Plane, c.Offset, c.Step);
        }
        if (_mainAlpha) CompositeAlpha(m, o, wide);
    }

    private static int Div255(int x) => (x + 128) * 257 >> 16;
    private static int Unpremultiply(int x, int y) => ((x << 16) - (x << 9) + x) / (((x + y) << 8) - (x + y) - y * x);

    private void Packed(Frame m, Frame o)
    {
        Span<int> dm = stackalloc int[4], sm = stackalloc int[4];
        FilterUtil.RgbaMap(In.Desc, dm);
        FilterUtil.RgbaMap(Inputs[1]!.Desc, sm);
        var (dr, dg, db, da) = (dm[0], dm[1], dm[2], dm[3]);
        var (sr, sg, sb, sa) = (sm[0], sm[1], sm[2], sm[3]);
        int step = In.Desc.Comp[0].Step, j0 = Math.Max(-_x, 0), j1 = Math.Min(-_x + m.Width, o.Width);
        int i0 = Math.Max(-_y, 0), i1 = i0 + Math.Min(Math.Min(-_y + m.Height, Math.Min(o.Height, m.Height)), _y + o.Height);
        if (j1 <= j0) return;
        for (int i = i0; i < i1; i++)
        {
            var s = o.Row(0, i, o.Width * 4)[(j0 * 4)..(j1 * 4)];
            var d = m.Row(0, _y + i, m.Width * step)[((_x + j0) * step)..];
            for (; s.Length >= 4; s = s[4..], d = d[step..])
            {
                int alpha = s[sa];
                if (_mainStraight && alpha != 0 && alpha != 255) alpha = (byte)Unpremultiply(alpha, d[da]);
                if (alpha == 255) (d[dr], d[dg], d[db]) = (s[sr], s[sg], s[sb]);
                else if (alpha != 0 && !_straight)
                {
                    d[dr] = (byte)Math.Min(Div255(d[dr] * (255 - alpha)) + s[sr], 255);
                    d[dg] = (byte)Math.Min(Div255(d[dg] * (255 - alpha)) + s[sg], 255);
                    d[db] = (byte)Math.Min(Div255(d[db] * (255 - alpha)) + s[sb], 255);
                }
                else if (alpha != 0)
                {
                    d[dr] = (byte)Div255(d[dr] * (255 - alpha) + s[sr] * alpha);
                    d[dg] = (byte)Div255(d[dg] * (255 - alpha) + s[sg] * alpha);
                    d[db] = (byte)Div255(d[db] * (255 - alpha) + s[sb] * alpha);
                }
                if (_mainAlpha)
                {
                    if (alpha == 255) d[da] = s[sa];
                    else if (alpha != 0) d[da] += (byte)Div255((255 - d[da]) * s[sa]);
                }
                if (d.Length == step) break;
            }
        }
    }

    private bool Region(Frame m, Frame o, int hsub, int vsub, out int j0, out int j1, out int k0, out int k1)
    {
        int sw = MathUtil.CeilRShift(o.Width, hsub), sh = MathUtil.CeilRShift(o.Height, vsub), dw = MathUtil.CeilRShift(m.Width, hsub), dh = MathUtil.CeilRShift(m.Height, vsub), yp = _y >> vsub, xp = _x >> hsub;
        j0 = Math.Max(-yp, 0);
        j1 = j0 + Math.Min(Math.Min(-yp + dh, Math.Min(sh, dh)), yp + sh);
        k0 = Math.Max(-xp, 0);
        k1 = Math.Min(-xp + dw, sw);
        return j1 > j0 && k1 > k0;
    }

    /// <summary>Alpha (scaled down for chroma) of one pixel, with the exact averaging of the C code.</summary>
    private static int Average(int a0, int a1, int n0, int n1, bool h, bool v, bool hasRight, bool hasNext)
    {
        if (h && v && hasRight && hasNext) return (a0 + n0 + a1 + n1) >> 2;
        if (!h && !v) return a0;
        int ah = h && hasRight ? (a0 + a1) >> 1 : a0, av = v && hasNext ? (a0 + n0) >> 1 : a0;
        return (av + ah) >> 1;
    }

    private void Plane8(Frame m, Frame o, int plane, int hsub, int vsub, int dstPlane, int offset, int step)
    {
        if (!Region(m, o, hsub, vsub, out int j0, out int j1, out int k0, out int k1)) return;
        int sw = MathUtil.CeilRShift(o.Width, hsub), sh = MathUtil.CeilRShift(o.Height, vsub), dw = MathUtil.CeilRShift(m.Width, hsub), xp = _x >> hsub, yp = _y >> vsub, n = k1 - k0;
        bool h = hsub != 0, v = vsub != 0, rgb = In.Desc.Has(PixFmtFlags.Rgb);
        for (int j = j0; j < j1; j++)
        {
            bool next = j + 1 < sh;
            ReadOnlySpan<byte> s = o.Row(plane, j, sw).Slice(k0, n), a = o.Row(3, j << vsub, o.Width)[(k0 << hsub)..], a2 = v && next ? o.Row(3, (j << vsub) + 1, o.Width)[(k0 << hsub)..] : a;
            ReadOnlySpan<byte> da = default, da2 = default;
            if (_mainStraight)
            {
                da = m.Row(3, (yp + j) << vsub, m.Width)[((xp + k0) << hsub)..];
                da2 = v && next && ((yp + j) << vsub) + 1 < m.Height ? m.Row(3, ((yp + j) << vsub) + 1, m.Width)[((xp + k0) << hsub)..] : da;
            }
            var d = m.Row(dstPlane, yp + j, dw * step)[((xp + k0) * step + offset)..];
            int k = 0;
            if (step == 1 && !_mainAlpha && _straight && (!v || next)) k = Row(d, s, a, a2, n, sw - k0, h, v);
            else if (step == 1) k = Vectors<U8>(d, s, a, a2, da, da2, n, sw - k0, h, v, next, plane != 0 && !rgb);
            for (; k < n; k++)
            {
                bool right = k0 + k + 1 < sw;
                int x = k << hsub, x1 = h && right ? x + 1 : x, alpha = Average(a[x], a[x1], a2[x], a2[x1], h, v, right, next);
                if (_mainStraight && alpha is not (0 or 255))
                {
                    int y1 = x1 < da.Length ? x1 : x;
                    alpha = Unpremultiply(alpha, (byte)Average(da[x], da[y1], da2[x], da2[y1], h, v, right, next));
                }
                ref byte p = ref d[k * step];
                if (_straight) p = (byte)Div255(p * (255 - alpha) + s[k] * alpha);
                else if (plane != 0 && !rgb) p = (byte)(Math.Clamp(Div255((p - 128) * (255 - alpha)) + s[k] - 128, -128, 128) + 128);
                else p = (byte)Math.Clamp(Div255(p * (255 - alpha)) + s[k] - 16, 0, 255); // sic, also for RGB
            }
        }
    }

    private static int Row(Span<byte> d, ReadOnlySpan<byte> s, ReadOnlySpan<byte> a, ReadOnlySpan<byte> a2, int n, int left, bool h, bool v)
    {
        if (!Vector256.IsHardwareAccelerated) return 0;
        int k = 0;
        var (c255, c128, c257, low) = (Vector256.Create((ushort)255), Vector256.Create((ushort)128), Vector256.Create((ushort)257), Vector256.Create((ushort)0xFF));
        int limit = h ? Math.Min(n, left - 1) : n;
        for (; k <= limit - 16; k += 16)
        {
            Vector256<ushort> alpha;
            if (!h) alpha = Vector256.WidenLower(Vector128.Create(a.Slice(k, 16)).ToVector256());
            else
            {
                var x = Vector256.Create(a.Slice(2 * k, 32)).AsUInt16();
                var (e, w) = (x & low, x >>> 8);
                if (v)
                {
                    var y = Vector256.Create(a2.Slice(2 * k, 32)).AsUInt16();
                    alpha = (e + w + (y & low) + (y >>> 8)) >>> 2;
                }
                else alpha = (e + e + e + w) >>> 2;
            }
            var sv = Vector256.WidenLower(Vector128.Create(s.Slice(k, 16)).ToVector256());
            var dv = Vector256.WidenLower(Vector128.Create(d.Slice(k, 16)).ToVector256());
            var t = sv * alpha + dv * (c255 - alpha) + c128;
            var r = MulHigh(t, c257);
            Vector128.Narrow(r.GetLower(), r.GetUpper()).CopyTo(d[k..]);
        }
        return k;
    }

    /// <summary>
    /// The start of a row for all other combinations of alpha channels, with samples of 8 or 10 bits; returns the number of samples done.
    /// left is the number of overlay samples from the start on.
    /// </summary>
    private int Vectors<T>(Span<byte> d, ReadOnlySpan<byte> s, ReadOnlySpan<byte> a, ReadOnlySpan<byte> a2, ReadOnlySpan<byte> da, ReadOnlySpan<byte> da2, int n, int left, bool h, bool v, bool next, bool chroma) where T : struct, IPix
    {
        if (v && !h) return 0;
        bool four = v && next;
        int k = 0, top = T.Size == 1 ? 255 : 1023, limit = h ? Math.Min(n, Math.Min(left - 1, Math.Min(a.Length, a2.Length) / (2 * T.Size))) : n;
        if (_mainStraight && h) limit = Math.Min(limit, Math.Min(da.Length, da2.Length) / (2 * T.Size));
        Vector256<int> max = Vector256.Create(top), zero = Vector256<int>.Zero;
        for (; k <= limit - 8; k += 8)
        {
            Vector256<int> p = T.Load8(d, k), q = T.Load8(s, k), alpha = h ? Mean<T>(a, a2, k, four) : T.Load8(a, k);
            // more than 10 bits in a sample: the integers of C may overflow
            if (T.Size == 2 && Vector256.GreaterThanAny(p | q | alpha, max)) break;
            if (_mainStraight)
            {
                var below = (h ? Mean<T>(da, da2, k, four) : T.Load8(da, k)) & Vector256.Create(255);
                var clear = Vector256.Equals(alpha, zero) | Vector256.Equals(alpha, max);
                alpha = Vector256.ConditionalSelect(clear, alpha, Unpremultiply<T>(alpha, below));
            }
            var rest = max - alpha;
            Vector256<int> r;
            if (T.Size == 2)
            {
                r = Div1023(p * rest + q * alpha);
                if (!_straight) r = chroma ? Vector256.Min(Vector256.Max(r + q, zero), Vector256.Create(1024)) : Vector256.Min(Vector256.Max(r + q - Vector256.Create(64), zero), max);
            }
            else if (_straight) r = Div255(p * rest + q * alpha);
            else if (chroma) r = Vector256.Min(Vector256.Max(Div255((p - Vector256.Create(128)) * rest) + q, zero), Vector256.Create(256)) & max;
            else r = Vector256.Min(Vector256.Max(Div255(p * rest) + q - Vector256.Create(16), zero), max);
            T.Store8(d, k, r);
        }
        return k;
    }

    private static Vector256<int> Div255(Vector256<int> x) => (x + Vector256.Create(128)) * Vector256.Create(257) >> 16;

    /// <summary>Exact for products of two factors up to 1023.</summary>
    private static Vector256<int> Div1023(Vector256<int> x) => x + Vector256<int>.One + (x >> 10) >> 10;

    /// <summary>Alpha for eight chroma samples: the mean of four samples, or of the left one and the mean of two.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mean<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> a2, int k, bool four) where T : struct, IPix
    {
        var (l, r) = Pairs(a, k);
        if (!four) return l + (l + r >> 1) >> 1;
        var (l2, r2) = Pairs(a2, k);
        return l + r + l2 + r2 >> 2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static (Vector256<int>, Vector256<int>) Pairs(ReadOnlySpan<byte> a, int k)
        {
            if (T.Size == 2)
            {
                var w = Vector256.Create(a.Slice(4 * k, 32)).AsInt32();
                return (w & Vector256.Create(0xffff), w >>> 16);
            }
            var b = Vector128.Create(a.Slice(2 * k, 16)).AsUInt16();
            var v = Vector256.Create(Vector128.WidenLower(b), Vector128.WidenUpper(b)).AsInt32();
            return (v & Vector256.Create(255), v >>> 8);
        }
    }

    /// <summary>x * 65025 / (255 * (x + y) - x * y), exact: the dividend has 24 bits for 8 bit samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Unpremultiply<T>(Vector256<int> x, Vector256<int> y) where T : struct, IPix
    {
        Vector256<int> dividend = x * Vector256.Create(65025), divisor = (x + y) * Vector256.Create(255) - x * y;
        // not used where alpha is 0
        divisor = Vector256.Max(divisor, Vector256<int>.One);
        if (T.Size == 1) return Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(dividend) / Vector256.ConvertToSingle(divisor));
        return Vector256.Create(Divide(dividend.GetLower(), divisor.GetLower()), Divide(dividend.GetUpper(), divisor.GetUpper()));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Divide(Vector128<int> a, Vector128<int> b)
        {
            if (Avx.IsSupported) return Avx.ConvertToVector128Int32WithTruncation(Avx.ConvertToVector256Double(a) / Avx.ConvertToVector256Double(b));
            for (int i = 0; i < 4; i++) a = a.WithElement(i, a.GetElement(i) / b.GetElement(i));
            return a;
        }
    }

    /// <summary>The alpha channel of the output. The formula also gives the right results for alpha 0 and for opaque samples.</summary>
    private static int Composite<T>(Span<byte> d, ReadOnlySpan<byte> s, int n) where T : struct, IPix
    {
        int k = 0;
        var max = Vector256.Create(T.Size == 1 ? 255 : 1023);
        for (; k <= n - 8; k += 8)
        {
            Vector256<int> a = T.Load8(d, k), b = T.Load8(s, k), product = (max - a) * b;
            if (T.Size == 2 && Vector256.GreaterThanAny(a | b, max)) break;
            T.Store8(d, k, a + (T.Size == 1 ? Div255(product) : Div1023(product)));
        }
        return k;
    }

    private static Vector256<ushort> MulHigh(Vector256<ushort> a, Vector256<ushort> b) =>
        Avx2.IsSupported ? Avx2.MultiplyHigh(a, b)
        : Vector256.Narrow(Vector256.WidenLower(a) * Vector256.WidenLower(b) >>> 16, Vector256.WidenUpper(a) * Vector256.WidenUpper(b) >>> 16);

    private static int Word(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]);

    private void Plane16(Frame m, Frame o, int plane, int hsub, int vsub, int dstPlane)
    {
        if (!Region(m, o, hsub, vsub, out int j0, out int j1, out int k0, out int k1)) return;
        int sw = MathUtil.CeilRShift(o.Width, hsub), sh = MathUtil.CeilRShift(o.Height, vsub), dw = MathUtil.CeilRShift(m.Width, hsub), xp = _x >> hsub, yp = _y >> vsub, n = k1 - k0;
        bool h = hsub != 0, v = vsub != 0;
        for (int j = j0; j < j1; j++)
        {
            bool next = j + 1 < sh;
            ReadOnlySpan<byte> s = o.Row(plane, j, sw * 2)[(2 * k0)..], a = o.Row(3, j << vsub, o.Width * 2)[(2 * k0 << hsub)..], a2 = v && next ? o.Row(3, (j << vsub) + 1, o.Width * 2)[(2 * k0 << hsub)..] : a;
            ReadOnlySpan<byte> da = default, da2 = default;
            if (_mainStraight)
            {
                da = m.Row(3, (yp + j) << vsub, m.Width * 2)[(2 * (xp + k0) << hsub)..];
                da2 = v && next && ((yp + j) << vsub) + 1 < m.Height ? m.Row(3, ((yp + j) << vsub) + 1, m.Width * 2)[(2 * (xp + k0) << hsub)..] : da;
            }
            var d = m.Row(dstPlane, yp + j, dw * 2)[(2 * (xp + k0))..];
            for (int k = Vectors<U16>(d, s, a, a2, da, da2, n, sw - k0, h, v, next, plane != 0); k < n; k++)
            {
                bool right = k0 + k + 1 < sw;
                int x = k << hsub, x1 = h && right ? x + 1 : x, alpha = Average(Word(a, x), Word(a, x1), Word(a2, x), Word(a2, x1), h, v, right, next);
                if (_mainStraight && alpha is not (0 or 1023))
                {
                    int y1 = 2 * x1 < da.Length ? x1 : x;
                    alpha = Unpremultiply(alpha, (byte)Average(Word(da, x), Word(da, y1), Word(da2, x), Word(da2, y1), h, v, right, next)); // sic: 8 bits
                }
                int p = (Word(d, k) * (1023 - alpha) + Word(s, k) * alpha) / 1023;
                if (!_straight) p = plane != 0 ? Math.Clamp(p + Word(s, k) - 512, -512, 512) + 512 : Math.Clamp(p + Word(s, k) - 64, 0, 1023);
                BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * k)..], (ushort)p);
            }
        }
    }

    private void CompositeAlpha(Frame m, Frame o, bool wide)
    {
        if (!Region(m, o, 0, 0, out int i0, out int i1, out int j0, out int j1)) return;
        for (int i = i0; i < i1; i++)
            if (!wide)
            {
                var s = o.Row(3, i, o.Width)[j0..j1];
                var d = m.Row(3, _y + i, m.Width).Slice(_x + j0, s.Length);
                for (int j = Composite<U8>(d, s, s.Length); j < s.Length; j++)
                {
                    int alpha = s[j];
                    if (_mainStraight && alpha is not (0 or 255)) alpha = (byte)Unpremultiply(alpha, d[j]);
                    if (alpha == 255) d[j] = s[j];
                    else if (alpha > 0) d[j] += (byte)Div255((255 - d[j]) * s[j]);
                }
            }
            else
            {
                var s = o.Row(3, i, o.Width * 2)[(2 * j0)..(2 * j1)];
                var d = m.Row(3, _y + i, m.Width * 2).Slice(2 * (_x + j0), s.Length);
                for (int j = Composite<U16>(d, s, s.Length / 2); j < s.Length / 2; j++)
                {
                    int sa = Word(s, j), da = Word(d, j), alpha = sa;
                    if (_mainStraight && alpha is not (0 or 1023)) alpha = (ushort)Unpremultiply(alpha, (byte)da); // sic: 8 bits
                    if (alpha == 1023) da = sa;
                    else if (alpha > 0) da += (1023 - da) * sa / 1023;
                    BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * j)..], (ushort)da);
                }
            }
    }

    public override void Dispose() => _sync?.Dispose();

    protected override bool OnCommand(string cmd, string arg)
    {
        if (cmd == "x") _xe = Expr.Parse(arg, s_vars);
        else if (cmd == "y") _ye = Expr.Parse(arg, s_vars);
        else return false;
        if (!_perFrame) Eval();
        return true;
    }
}
