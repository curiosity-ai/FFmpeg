// Port of libavfilter/vf_colorspace.c and colorspacedsp*.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

public sealed class ColorSpaceFilter : VideoFilter
{
    // by the "all" option: transfer characteristics, primaries, matrix
    private static readonly int[] s_trc = [2, 4, 5, 6, 6, 1, 6, 7, 14, 2], s_prm = [2, 4, 5, 6, 5, 1, 6, 7, 9, 2], s_csp = [2, 6, 5, 6, 5, 1, 6, 7, 9, 2];

    private readonly record struct Curve(double Alpha, double Beta, double Gamma, double Delta);

    private static Curve? Transfer(int trc) => trc switch
    {
        1 or 6 or 11 or 14 => new(1.099, 0.018, 0.45, 4.5),
        4 => new(1.0, 0.0, 1.0 / 2.2, 0.0),
        5 => new(1.0, 0.0, 1.0 / 2.8, 0.0),
        7 => new(1.1115, 0.0228, 0.45, 4.0),
        8 => new(1.0, 0.0, 1.0, 0.0),
        13 => new(1.055, 0.0031308, 1.0 / 2.4, 12.92),
        15 => new(1.0993, 0.0181, 0.45, 4.5),
        _ => null,
    };

    private int _all, _iall, _csp, _range, _irange;
    private bool _fsb;
    private (double, double, double) _outLuma;
    private (int Prm, int Trc, int Csp, ColorRange Range, int OutPrm, int OutTrc, ColorRange OutRange) _state;
    private bool _configured, _linearPass, _rgbPass, _fast, _copy;
    private readonly short[] _lin = new short[32768], _delin = new short[32768];
    private readonly int[] _lrgb = new int[9], _toRgb = new int[9], _toYuv = new int[9], _direct = new int[9];
    private int _offIn, _offOut;
    private readonly int[][] _rgb = new int[6][], _tmp = new int[3][], _err = new int[6][];

    protected internal override void Init()
    {
        (_all, _iall, _csp) = (Options.I("all"), Options.I("iall"), Options.I("space"));
        if (_csp == 2) _csp = s_csp[_all];
        (_range, _irange, _fsb) = (Options.I("range"), Options.I("irange"), Options.I("dither") == 1);
        _outLuma = DrawContext.LumaCoefficients(_csp) ?? throw Invalid(_csp == 2 ? "Please specify output colorspace" : $"Unsupported output colorspace {_csp}");
    }

    protected internal override void QueryFormats()
    {
        var (i, o) = (In.In, Out.Out);
        var f = ValueSet<int>.Of(FormatLists.Of(PixelFormat.Yuv420p, PixelFormat.Yuv422p, PixelFormat.Yuv444p, PixelFormat.Yuv420p10le, PixelFormat.Yuv422p10le, PixelFormat.Yuv444p10le,
            PixelFormat.Yuv420p12le, PixelFormat.Yuv422p12le, PixelFormat.Yuv444p12le, PixelFormat.Yuvj420p, PixelFormat.Yuvj422p, PixelFormat.Yuvj444p));
        (i.ColorSpaces, i.ColorRanges) = (ValueSet<int>.Of(FormatLists.AllColorSpaces), ValueSet<int>.Of(FormatLists.AllColorRanges));
        o.ColorSpaces = ValueSet<int>.Of(_csp);
        o.ColorRanges = _range != 0 ? ValueSet<int>.Of(_range) : i.ColorRanges;
        i.Formats = f;
        o.Formats = Options.I("format") is >= 0 and var user ? ValueSet<int>.Of(user) : f;
    }

    protected internal override void ConfigureOutput(Link o)
    {
        if ((In.Width | In.Height) % 2 != 0) throw SharpFFException.NotSupported("Invalid odd size");
        int n = In.Width + 8 + 7 & ~7;
        for (int i = 0; i < 6; i++) (_rgb[i], _err[i]) = (new int[n], new int[n]);
        for (int i = 0; i < 3; i++) _tmp[i] = new int[n];
    }

    protected override void OnFrame(int pad, Frame f)
    {
        var o = NewLike(f);
        o.ColorSpace = _csp;
        o.ColorRange = _range == 0 ? f.ColorRange : (ColorRange)_range;
        o.ColorPrimaries = Options.I("primaries") is not 2 and var p ? p : s_prm[_all];
        o.ColorTransfer = Options.I("trc") is not 2 and var t ? t : s_trc[_all] == 14 && Out.Desc.Comp[0].Depth >= 12 ? 15 : s_trc[_all];
        if (o.ColorPrimaries != f.ColorPrimaries || o.ColorTransfer != f.ColorTransfer) DropColorSideData(o);
        var state = (f.ColorPrimaries, f.ColorTransfer, f.ColorSpace, f.ColorRange, o.ColorPrimaries, o.ColorTransfer, o.ColorRange);
        if (!_configured || state != _state) Prepare(f, o);
        (_configured, _state) = (true, state);
        if (_copy) for (int i = 0; i < 3; i++) CopyPlane(o, i, f, i, PlaneW(i) * (Depth > 8 ? 2 : 1), PlaneH(i));
        else if (Depth > 8) Pick<U16>(f, o);
        else Pick<U8>(f, o);
        Graph.Recycle(f);
        Send(0, o);
    }

    private void Pick<TI>(Frame f, Frame o) where TI : struct, IPix
    {
        if (Out.Desc.Comp[0].Depth > 8) Convert<TI, U16>(f, o);
        else Convert<TI, U8>(f, o);
    }

    private static (int Off, int Y, int Uv) Range(ColorRange r, int depth) => r == ColorRange.Jpeg ? (0, (256 << depth - 8) - 1, (256 << depth - 8) - 1) : (16 << depth - 8, 219 << depth - 8, 224 << depth - 8);

    private void Prepare(Frame f, Frame o)
    {
        int prm = Options.I("iprimaries") is not 2 and var ip ? ip : _iall != 0 ? s_prm[_iall] : f.ColorPrimaries;
        int trc = Options.I("itrc") is not 2 and var it ? it : _iall != 0 ? s_trc[_iall] : f.ColorTransfer;
        int csp = Options.I("ispace") is not 2 and var ic ? ic : _iall != 0 ? s_csp[_iall] : f.ColorSpace;
        var range = _irange != 0 ? (ColorRange)_irange : f.ColorRange;
        var inP = Primaries.Of(prm) ?? throw Invalid($"Unsupported input primaries {prm}");
        var outP = Primaries.Of(o.ColorPrimaries) ?? throw Invalid(o.ColorPrimaries == 2 ? "Please specify output primaries" : $"Unsupported output primaries {o.ColorPrimaries}");
        bool fastMode = Options.B("fast");
        _linearPass = inP == outP;
        if (!_linearPass && !fastMode)
        {
            var toRgb = ColorScience.Invert(ColorScience.RgbToXyz(outP));
            var toXyz = ColorScience.RgbToXyz(inP);
            if ((inP.Wx, inP.Wy) != (outP.Wx, outP.Wy) && Options.I("wpadapt") != 2) toXyz = ColorScience.Mul(toXyz, WhitePoint(Options.I("wpadapt"), inP, outP));
            var m = ColorScience.Mul(toXyz, toRgb);
            for (int i = 0; i < 9; i++)
            {
                double c = Math.Round(16384.0 * m[i / 3, i % 3]);
                if (c is < short.MinValue or > short.MaxValue) throw Invalid("Primaries conversion out of range");
                _lrgb[i] = (int)c;
            }
        }
        var inT = Transfer(trc) ?? throw Invalid($"Unsupported input transfer characteristics {trc}");
        var outT = Transfer(o.ColorTransfer) ?? throw Invalid(o.ColorTransfer == 2 ? "Please specify output transfer characteristics" : $"Unsupported output transfer characteristics {o.ColorTransfer}");
        _rgbPass = fastMode || _linearPass && inT == outT;
        if (!_rgbPass) FillGamma(inT, outT);
        var luma = DrawContext.LumaCoefficients(csp) ?? throw Invalid($"Unsupported input colorspace {csp}");
        var (id, od) = (In.Desc, Out.Desc);
        int idepth = id.Comp[0].Depth, odepth = od.Comp[0].Depth;
        _fast = _rgbPass && (id.Log2ChromaW, id.Log2ChromaH) == (od.Log2ChromaW, od.Log2ChromaH);
        _copy = _fast && range == o.ColorRange && luma == _outLuma && idepth == odepth;
        if (_copy) return;
        (_offIn, int iy, int iuv) = Range(range, idepth);
        (_offOut, int oy, int ouv) = Range(o.ColorRange, odepth);
        var yuv2rgb = ColorScience.Invert(ColorScience.RgbToYuv(luma));
        var rgb2yuv = ColorScience.RgbToYuv(_outLuma);
        int bits = 1 << idepth - 1, obits = 1 << 29 - odepth;
        var direct = ColorScience.Mul(yuv2rgb, rgb2yuv);
        for (int n = 0; n < 3; n++)
            for (int m = 0; m < 3; m++)
            {
                int ir = m == 0 ? iy : iuv, or = n == 0 ? oy : ouv;
                _toRgb[n * 3 + m] = (short)Round(28672 * bits * yuv2rgb[n, m] / ir);
                _toYuv[n * 3 + m] = (short)Round(obits * or * rgb2yuv[n, m] / 28672);
                _direct[n * 3 + m] = (short)Round(16384 * direct[n, m] * or * (1 << idepth) / (ir * (1 << odepth)));
            }
        // C has one coefficient for both, which are different for YCgCo
        _toYuv[6] = _toYuv[5];
    }

    private static double[,] WhitePoint(int mode, Primaries src, Primaries dst)
    {
        double[,] ma = mode == 0
            ? new[,] { { 0.8951, 0.2664, -0.1614 }, { -0.7502, 1.7135, 0.0367 }, { 0.0389, -0.0685, 1.0296 } }
            : new[,] { { 0.40024, 0.70760, -0.08081 }, { -0.22630, 1.16532, 0.04570 }, { 0.00000, 0.00000, 0.91822 } };
        double zs = 1.0 - src.Wx - src.Wy, zd = 1.0 - dst.Wx - dst.Wy;
        var fac = new double[3, 3];
        for (int i = 0; i < 3; i++) fac[i, i] = (ma[i, 0] * dst.Wx + ma[i, 1] * dst.Wy + ma[i, 2] * zd) / (ma[i, 0] * src.Wx + ma[i, 1] * src.Wy + ma[i, 2] * zs);
        return ColorScience.Mul(ColorScience.Mul(ma, fac), ColorScience.Invert(ma));
    }

    private void FillGamma(Curve i, Curve o)
    {
        bool clip = Options.I("clipgamut") == 1;
        double iAlpha = 1.0 / i.Alpha, iGamma = 1.0 / i.Gamma, iDelta = 1.0 / i.Delta;
        for (int n = 0; n < 32768; n++)
        {
            double v = (n - 2048.0) / 28672.0;
            double d = v <= -o.Beta ? -o.Alpha * Math.Pow(-v, o.Gamma) + (o.Alpha - 1.0) : v < o.Beta ? o.Delta * v : o.Alpha * Math.Pow(v, o.Gamma) - (o.Alpha - 1.0);
            double l = v <= -i.Beta * i.Delta ? -Math.Pow((1.0 - i.Alpha - v) * iAlpha, iGamma) : v < i.Beta * i.Delta ? v * iDelta : Math.Pow((v + i.Alpha - 1.0) * iAlpha, iGamma);
            int dr = Round(d * 28672.0), lr = Round(l * 28672.0);
            _delin[n] = (short)(clip ? Math.Clamp(dr, 0, 28672) : Math.Clamp(dr, short.MinValue, short.MaxValue));
            _lin[n] = (short)(clip ? Math.Clamp(lr, 0, 28672) : Math.Clamp(lr, short.MinValue, short.MaxValue));
        }
    }

    private void Convert<TI, TO>(Frame f, Frame o) where TI : struct, IPix where TO : struct, IPix
    {
        int w = f.Width, idepth = Depth, odepth = Out.Desc.Comp[0].Depth;
        var (ish, isv, osh, osv) = (In.Desc.Log2ChromaW, In.Desc.Log2ChromaH, Out.Desc.Log2ChromaW, Out.Desc.Log2ChromaH);
        int icw = w >> ish, ocw = w >> osh;
        if (_fast && Avx2.IsSupported && icw >= 16 && (w & 1) == 0)
        {
            for (int y = 0; y < f.Height; y++)
            {
                int cy = y >> isv;
                if (cy << isv == y) DirectChroma<TI, TO>(f.Row(1, cy, icw * TI.Size), f.Row(2, cy, icw * TI.Size), o.Row(1, cy, icw * TO.Size), o.Row(2, cy, icw * TO.Size), idepth, odepth);
                DirectLuma<TI, TO>(f.Row(0, y, w * TI.Size), o.Row(0, y, w * TO.Size), 14 + idepth - odepth, (1 << odepth) - 1, ish != 0);
            }
            return;
        }
        if (!_fast && _fsb) foreach (int[] e in _err) e.AsSpan().Fill(1 << 28 - odepth);
        for (int y = 0; y < f.Height; y += 2)
        {
            for (int i = 0; i < 2; i++)
            {
                int cy = y + i >> isv;
                if (i == 0 || isv == 0)
                {
                    Pix.Load<TI>(f.Row(1, cy, icw * TI.Size), _tmp[1].AsSpan(0, icw));
                    Pix.Load<TI>(f.Row(2, cy, icw * TI.Size), _tmp[2].AsSpan(0, icw));
                    ChromaTerms(_tmp[1].AsSpan(0, w + 7 & ~7), _tmp[2].AsSpan(0, w + 7 & ~7), icw, idepth, odepth, ish != 0);
                    if (_fast)
                    {
                        Pix.Store<TO>(_rgb[4].AsSpan(0, icw), o.Row(1, cy, icw * TO.Size));
                        Pix.Store<TO>(_rgb[5].AsSpan(0, icw), o.Row(2, cy, icw * TO.Size));
                    }
                }
                Pix.Load<TI>(f.Row(0, y + i, w * TI.Size), _tmp[0].AsSpan(0, w));
                if (_fast)
                {
                    Luma(_tmp[0].AsSpan(0, w + 7 & ~7), 14 + idepth - odepth, (1 << odepth) - 1);
                    Pix.Store<TO>(_tmp[0].AsSpan(0, w), o.Row(0, y + i, w * TO.Size));
                }
                else ToRgb(_tmp[0].AsSpan(0, w + 7 & ~7), i * 3, idepth - 1);
            }
            if (_fast) continue;
            if (!_rgbPass) for (int i = 0; i < 6; i += 3) Transfer(i, w);
            if (_fsb) { Dither<TO>(o, y, w, osh, osv, odepth); continue; }
            for (int i = 0; i < 2; i++)
            {
                ToYuv(_rgb[i * 3], _rgb[i * 3 + 1], _rgb[i * 3 + 2], _tmp[0].AsSpan(0, w + 7 & ~7), 0, _offOut, odepth);
                Pix.Store<TO>(_tmp[0].AsSpan(0, w), o.Row(0, y + i, w * TO.Size));
            }
            for (int i = 0; i < 2 >> osv; i++)
            {
                Average(i * 3, w, osh != 0, osv != 0);
                for (int p = 1; p < 3; p++)
                {
                    ToYuv(_rgb[i * 3], _rgb[i * 3 + 1], _rgb[i * 3 + 2], _tmp[0].AsSpan(0, ocw + 7 & ~7), p * 3, 128 << odepth - 8, odepth);
                    Pix.Store<TO>(_tmp[0].AsSpan(0, ocw), o.Row(p, (y >> osv) + i, ocw * TO.Size));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Load16<T>(ReadOnlySpan<byte> s, int x) where T : struct, IPix =>
        T.Size == 1 ? Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(x, 16))) : Vector256.Create(s.Slice(2 * x, 32)).AsInt16();

    /// <summary>Shifts, clips and stores 16 sums, which are in the order of the unpack instructions.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store16<T>(Span<byte> d, int x, Vector256<int> lo, Vector256<int> hi, Vector128<int> sh, Vector256<short> max) where T : struct, IPix
    {
        var v = Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(lo, sh), Avx2.ShiftRightArithmetic(hi, sh));
        if (T.Size == 1) Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).CopyTo(d.Slice(x, 16));
        else Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), max).AsByte().CopyTo(d.Slice(2 * x, 32));
    }

    /// <summary>A row of the fast mode with at least 16 samples; the last vectors overlap. What u and v add to Y goes to _term[0].</summary>
    private void DirectChroma<TI, TO>(ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, Span<byte> du, Span<byte> dv, int idepth, int odepth) where TI : struct, IPix where TO : struct, IPix
    {
        int sh = 14 + idepth - odepth, rnd = 1 << sh - 1, n = u.Length / TI.Size;
        var (ky, ku, kv) = (Pair(_direct[1], _direct[2]), Pair(_direct[4], _direct[5]), Pair(_direct[7], _direct[8]));
        var (yo, co, off) = (Vector256.Create(rnd + (_offOut << sh)), Vector256.Create(rnd + (128 << odepth - 8 + sh)), Vector256.Create((short)(128 << idepth - 8)));
        var (max, count) = (Vector256.Create((short)((1 << odepth) - 1)), Vector128.CreateScalar(sh));
        Span<int> a = _term[0].AsSpan(0, n);
        for (int x = 0; ; x = Math.Min(x + 16, n - 16))
        {
            Vector256<short> p = Load16<TI>(u, x) - off, q = Load16<TI>(v, x) - off, lo = Avx2.UnpackLow(p, q), hi = Avx2.UnpackHigh(p, q);
            Vector256<int> l = Avx2.MultiplyAddAdjacent(lo, ky) + yo, h = Avx2.MultiplyAddAdjacent(hi, ky) + yo;
            Avx2.Permute2x128(l, h, 0x20).CopyTo(a.Slice(x, 8));
            Avx2.Permute2x128(l, h, 0x31).CopyTo(a.Slice(x + 8, 8));
            Store16<TO>(du, x, Avx2.MultiplyAddAdjacent(lo, ku) + co, Avx2.MultiplyAddAdjacent(hi, ku) + co, count, max);
            Store16<TO>(dv, x, Avx2.MultiplyAddAdjacent(lo, kv) + co, Avx2.MultiplyAddAdjacent(hi, kv) + co, count, max);
            if (x == n - 16) return;
        }

        static Vector256<short> Pair(int a, int b) => Vector256.Create(a & 0xffff | b << 16).AsInt16();
    }

    private void DirectLuma<TI, TO>(ReadOnlySpan<byte> s, Span<byte> d, int sh, int limit, bool half) where TI : struct, IPix where TO : struct, IPix
    {
        int n = s.Length / TI.Size;
        var (k, off, max, count) = (Vector256.Create((short)_direct[0]), Vector256.Create((short)_offIn), Vector256.Create((short)limit), Vector128.CreateScalar(sh));
        ReadOnlySpan<int> a = _term[0].AsSpan(0, half ? n / 2 : n);
        for (int x = 0; ; x = Math.Min(x + 16, n - 16))
        {
            var y = Load16<TI>(s, x) - off;
            Vector256<short> pl = Avx2.MultiplyLow(y, k), ph = Avx2.MultiplyHigh(y, k);
            Vector256<int> lo = Avx2.UnpackLow(pl, ph).AsInt32(), hi = Avx2.UnpackHigh(pl, ph).AsInt32();
            if (half)
            {
                var t = Vector256.Create(a.Slice(x / 2, 8));
                lo += Avx2.UnpackLow(t, t);
                hi += Avx2.UnpackHigh(t, t);
            }
            else
            {
                Vector256<int> t = Vector256.Create(a.Slice(x, 8)), u = Vector256.Create(a.Slice(x + 8, 8));
                lo += Avx2.Permute2x128(t, u, 0x20);
                hi += Avx2.Permute2x128(t, u, 0x31);
            }
            Store16<TO>(d, x, lo, hi, count, max);
            if (x == n - 16) return;
        }
    }

    // Vectors over whole rows: the buffers are padded to multiples of eight.

    private static Vector256<int> At(ReadOnlySpan<int> s, int x) => Vector256.Create(s.Slice(x, 8));
    private static Vector256<int> Clip16(Vector256<int> v) => Vector256.Min(Vector256.Max(v, Vector256.Create((int)short.MinValue)), Vector256.Create((int)short.MaxValue));

    /// <summary>What u and v add to each of R, G and B (or to Y), at luma resolution in _rgb[3..], and in fast mode the new u and v in _rgb[4], _rgb[5].</summary>
    private void ChromaTerms(Span<int> u, Span<int> v, int n, int idepth, int odepth, bool twice)
    {
        var off = Vector256.Create(128 << idepth - 8);
        Span<int> a = _term[0].AsSpan(0, u.Length), b = _term[1].AsSpan(0, u.Length), c = _term[2].AsSpan(0, u.Length);
        if (_fast)
        {
            int sh = 14 + idepth - odepth, rnd = 1 << sh - 1;
            var (yu, yv, uu, uv, vu, vv) = (Pix.Factor(_direct[1]), Pix.Factor(_direct[2]), Pix.Factor(_direct[4]), Pix.Factor(_direct[5]), Pix.Factor(_direct[7]), Pix.Factor(_direct[8]));
            var (yo, co, max) = (Vector256.Create(rnd + (_offOut << sh)), Vector256.Create(rnd + (128 << odepth - 8 + sh)), Vector256.Create((1 << odepth) - 1));
            Span<int> du = _rgb[4], dv = _rgb[5];
            for (int x = 0; x < n; x += 8)
            {
                var (p, q) = (At(u, x) - off, At(v, x) - off);
                (Pix.Mul(p, yu) + Pix.Mul(q, yv) + yo).CopyTo(a[x..]);
                Vector256.Min(Vector256.Max(Pix.Mul(p, uu) + Pix.Mul(q, uv) + co >> sh, Vector256<int>.Zero), max).CopyTo(du[x..]);
                Vector256.Min(Vector256.Max(Pix.Mul(p, vu) + Pix.Mul(q, vv) + co >> sh, Vector256<int>.Zero), max).CopyTo(dv[x..]);
            }
            if (twice) Double(a, n);
            return;
        }
        var rv = Pix.Factor(_toRgb[2]);
        var (gu, gv, bu) = (Pix.Factor(_toRgb[4]), Pix.Factor(_toRgb[5]), Pix.Factor(_toRgb[7]));
        var r = Vector256.Create(1 << idepth - 2);
        for (int x = 0; x < n; x += 8)
        {
            var (p, q) = (At(u, x) - off, At(v, x) - off);
            (Pix.Mul(q, rv) + r).CopyTo(a[x..]);
            (Pix.Mul(p, gu) + Pix.Mul(q, gv) + r).CopyTo(b[x..]);
            (Pix.Mul(p, bu) + r).CopyTo(c[x..]);
        }
        if (!twice) return;
        Double(a, n);
        Double(b, n);
        Double(c, n);
    }

    private readonly int[][] _term = new int[3][];

    protected internal override void ConfigureInput(Link l)
    {
        for (int i = 0; i < 3; i++) _term[i] = new int[l.Width + 15 & ~7];
    }

    /// <summary>Repeats each of n values, in place.</summary>
    private static void Double(Span<int> s, int n)
    {
        var (lo, hi) = (Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3), Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7));
        for (int x = (n - 1) & ~7; x >= 0; x -= 8)
        {
            var v = At(s, x);
            if (2 * x + 16 <= s.Length) Vector256.Shuffle(v, hi).CopyTo(s[(2 * x + 8)..]);
            Vector256.Shuffle(v, lo).CopyTo(s[(2 * x)..]);
        }
    }

    private void Luma(Span<int> y, int sh, int max)
    {
        var (cy, off, zero, m) = (Pix.Factor(_direct[0]), Vector256.Create(_offIn), Vector256<int>.Zero, Vector256.Create(max));
        ReadOnlySpan<int> a = _term[0];
        for (int x = 0; x < y.Length; x += 8) Vector256.Min(Vector256.Max(Pix.Mul(At(y, x) - off, cy) + At(a, x) >> sh, zero), m).CopyTo(y[x..]);
    }

    private void ToRgb(Span<int> y, int at, int sh)
    {
        var (cy, off) = (Pix.Factor(_toRgb[0]), Vector256.Create(_offIn));
        ReadOnlySpan<int> a = _term[0].AsSpan(0, y.Length), b = _term[1].AsSpan(0, y.Length), c = _term[2].AsSpan(0, y.Length);
        Span<int> r = _rgb[at].AsSpan(0, y.Length), g = _rgb[at + 1].AsSpan(0, y.Length), bl = _rgb[at + 2].AsSpan(0, y.Length);
        for (int x = 0; x < y.Length; x += 8)
        {
            var v = Pix.Mul(At(y, x) - off, cy);
            Clip16(v + At(a, x) >> sh).CopyTo(r[x..]);
            Clip16(v + At(b, x) >> sh).CopyTo(g[x..]);
            Clip16(v + At(c, x) >> sh).CopyTo(bl[x..]);
        }
    }

    private static void Apply(Span<int> s, ReadOnlySpan<short> lut)
    {
        lut = lut[..32768];
        for (int x = 0; x < s.Length; x++) s[x] = lut[Math.Clamp(2048 + s[x], 0, 32767)];
    }

    private void Transfer(int at, int w)
    {
        for (int i = 0; i < 3; i++) Apply(_rgb[at + i].AsSpan(0, w), _lin);
        if (!_linearPass)
        {
            Span<int> r = _rgb[at], g = _rgb[at + 1], b = _rgb[at + 2];
            int[] m = _lrgb;
            var (m0, m1, m2, m3, m4, m5, m6, m7, m8) = (Pix.Factor(m[0]), Pix.Factor(m[1]), Pix.Factor(m[2]), Pix.Factor(m[3]), Pix.Factor(m[4]), Pix.Factor(m[5]), Pix.Factor(m[6]), Pix.Factor(m[7]), Pix.Factor(m[8]));
            var rnd = Vector256.Create(8192);
            for (int x = 0; x < w; x += 8)
            {
                var (p, q, s) = (At(r, x), At(g, x), At(b, x));
                Clip16(Pix.Mul(p, m0) + Pix.Mul(q, m1) + Pix.Mul(s, m2) + rnd >> 14).CopyTo(r[x..]);
                Clip16(Pix.Mul(p, m3) + Pix.Mul(q, m4) + Pix.Mul(s, m5) + rnd >> 14).CopyTo(g[x..]);
                Clip16(Pix.Mul(p, m6) + Pix.Mul(q, m7) + Pix.Mul(s, m8) + rnd >> 14).CopyTo(b[x..]);
            }
        }
        for (int i = 0; i < 3; i++) Apply(_rgb[at + i].AsSpan(0, w), _delin);
    }

    private void ToYuv(ReadOnlySpan<int> r, ReadOnlySpan<int> g, ReadOnlySpan<int> b, Span<int> d, int row, int offset, int depth)
    {
        int sh = 29 - depth;
        var (cr, cg, cb) = (Pix.Factor(_toYuv[row]), Pix.Factor(_toYuv[row + 1]), Pix.Factor(_toYuv[row + 2]));
        var (rnd, off, zero, max) = (Vector256.Create(1 << sh - 1), Vector256.Create(offset), Vector256<int>.Zero, Vector256.Create((1 << depth) - 1));
        for (int x = 0; x < d.Length; x += 8)
            Vector256.Min(Vector256.Max((Pix.Mul(At(r, x), cr) + Pix.Mul(At(g, x), cg) + Pix.Mul(At(b, x), cb) + rnd >> sh) + off, zero), max).CopyTo(d[x..]);
    }

    /// <summary>Averages the pixels that share a chroma sample, in place.</summary>
    private void Average(int at, int w, bool horizontal, bool vertical)
    {
        if (!horizontal) return;
        for (int i = 0; i < 3; i++)
        {
            Span<int> a = _rgb[at + i], b = _rgb[3 + i];
            var rnd = Vector256.Create(vertical ? 2 : 1);
            for (int x = 0; x < w; x += 16)
            {
                var p = At(a, x);
                var q = x + 16 <= a.Length ? At(a, x + 8) : p;
                if (vertical)
                {
                    p += At(b, x);
                    if (x + 16 <= a.Length) q += At(b, x + 8);
                }
                var s = Avx2.IsSupported ? Avx2.Permute4x64(Avx2.HorizontalAdd(p, q).AsInt64(), 0b11011000).AsInt32()
                    : Vector256.Create(Vector256.Shuffle(p, Vector256.Create(0, 2, 4, 6, 0, 2, 4, 6)).GetLower() + Vector256.Shuffle(p, Vector256.Create(1, 3, 5, 7, 1, 3, 5, 7)).GetLower(),
                        Vector256.Shuffle(q, Vector256.Create(0, 2, 4, 6, 0, 2, 4, 6)).GetLower() + Vector256.Shuffle(q, Vector256.Create(1, 3, 5, 7, 1, 3, 5, 7)).GetLower());
                (s + rnd >> (vertical ? 2 : 1)).CopyTo(a[(x >> 1)..]);
            }
        }
    }

    /// <summary>rgb2yuv_fsb: Floyd-Steinberg dither, two rows.</summary>
    private void Dither<TO>(Frame o, int y, int w, int sh, int sv, int depth) where TO : struct, IPix
    {
        for (int i = 0; i < 2 >> sv; i++)
        {
            // luma goes through the pixels of a chroma sample before the next one, so two rows advance together
            Span<byte> y0 = o.Row(0, sv != 0 ? y : y + i, w * TO.Size), y1 = sv != 0 ? o.Row(0, y + 1, w * TO.Size) : default;
            int cy = (y >> sv) + i;
            Span<byte> du = o.Row(1, cy, (w >> sh) * TO.Size), dv = o.Row(2, cy, (w >> sh) * TO.Size);
            int first = sv != 0 ? 0 : i, max = (1 << depth) - 1, shift = 29 - depth;
            if (sv == 0) DitherRow<TO>(first, 0, w >> sh << sh, 0, _offOut, shift, max, y0);
            else
                for (int x = 0; x < w >> sh; x++)
                {
                    DitherRow<TO>(0, x << sh, 1 << sh, 0, _offOut, shift, max, y0);
                    DitherRow<TO>(1, x << sh, 1 << sh, 0, _offOut, shift, max, y1);
                }
            Average(first * 3, w, sh != 0, sv != 0);
            DitherRow<TO>(first, 0, w >> sh, 3, 128 << depth - 8, shift, max, du, cy & 1);
            DitherRow<TO>(first, 0, w >> sh, 6, 128 << depth - 8, shift, max, dv, cy & 1);
        }
    }

    /// <summary>Samples from start of plane m / 3, from the colours of a row; the errors have one element in front of the row.</summary>
    private void DitherRow<TO>(int row, int start, int count, int m, int offset, int sh, int max, Span<byte> d, int parity = -1) where TO : struct, IPix
    {
        if (parity < 0) parity = row;
        int e = m / 3 * 2, c0 = _toYuv[m], c1 = _toYuv[m + 1], c2 = _toYuv[m + 2], rnd = 1 << sh - 1, mask = (1 << sh) - 1;
        ReadOnlySpan<int> r = _rgb[row * 3].AsSpan(start, count), g = _rgb[row * 3 + 1].AsSpan(start, count), b = _rgb[row * 3 + 2].AsSpan(start, count);
        Span<int> a = _err[e + parity].AsSpan(start, count + 2), n = _err[e + (parity ^ 1)].AsSpan(start, count + 2);
        for (int x = 0; x < r.Length; x++)
        {
            int v = r[x] * c0 + g[x] * c1 + b[x] * c2 + a[x + 1], diff = (v & mask) - rnd;
            a[x + 2] += diff * 7 + 8 >> 4;
            n[x] += diff * 3 + 8 >> 4;
            n[x + 1] += diff * 5 + 8 >> 4;
            n[x + 2] += diff + 8 >> 4;
            a[x + 1] = rnd;
            TO.Put(d, start + x, Math.Clamp(offset + (v >> sh), 0, max));
        }
    }
}
