// Special converters used when no scaling is needed: swscale_unscaled.c, rgb2rgb*.c.
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.SwScale;

/// <summary>Selects and runs the unscaled converters (ff_get_unscaled_swscale).</summary>
internal sealed class Unscaled
{
    private readonly FmtInfo _s, _d;
    private readonly int _w, _h, _chrHSub, _chrVSub, _srcChrHSub, _srcChrVSub;
    private readonly bool _srcRange;
    private readonly SwsDither _dither;
    private readonly Rgb2Yuv _rgb2yuv;
    private readonly PackedOutput? _yuv2rgb;
    private readonly short[]? _lineY, _lineU, _lineV;
    private readonly Action<Frame, Frame> _run;

    private Unscaled(FmtInfo s, FmtInfo d, int w, int h, SwsFlags flags, SwsDither dither, bool srcRange, int chrDstH, int chrDstV, int chrSrcH, int chrSrcV,
        Rgb2Yuv rgb2yuv, Yuv2Rgb? yuv2rgb, out bool found)
    {
        (_s, _d, _w, _h, _dither, _srcRange, _chrHSub, _chrVSub, _rgb2yuv) = (s, d, w, h, dither, srcRange, chrDstH, chrDstV, rgb2yuv);
        (_srcChrHSub, _srcChrVSub) = (chrSrcH, chrSrcV);
        var run = Select(flags);
        _run = run ?? PlanarCopy;
        found = run is not null;
        if (run == Yuv2RgbRun)
        {
            _coeffs = yuv2rgb;
            if (d.Fmt is Gbrp or Monob || IsRgb48(d.Fmt)) return;
            _yuv2rgb = new PackedOutput(d, w, false, SwsDither.Bayer, s.IsAlpha && d.IsAlpha, yuv2rgb) { Unscaled = true };
            _lineY = new short[w + 2 * Vertical.Pad];
            _lineU = new short[w + 2 * Vertical.Pad];
            _lineV = new short[w + 2 * Vertical.Pad];
        }
    }

    public static Unscaled? TryCreate(FmtInfo s, FmtInfo d, int w, int h, SwsFlags flags, SwsDither dither, bool srcRange,
        int chrDstH, int chrDstV, int chrSrcH, int chrSrcV, Rgb2Yuv rgb2yuv, Yuv2Rgb? yuv2rgb)
    {
        var u = new Unscaled(s, d, w, h, flags, dither, srcRange, chrDstH, chrDstV, chrSrcH, chrSrcV, rgb2yuv, yuv2rgb, out bool found);
        return found ? u : null;
    }

    public void Run(Frame src, Frame dst) => _run(src, dst);

    private static bool IsRgba32(PixelFormat f) => f is Argb or Rgba or Abgr or Bgra;
    private static bool IsByteRgb(PixelFormat f) => IsRgba32(f) || f is Rgb24 or Bgr24;
    private static bool IsRgb48(PixelFormat f) => f is Rgb48le or Rgb48be or Bgr48le or Bgr48be;
    private static bool IsRgba64(PixelFormat f) => f is Rgba64le or Rgba64be or Bgra64le or Bgra64be;
    private static bool IsX2(PixelFormat f) => f is X2rgb10le or X2bgr10le;
    private static bool IsAyuv(PixelFormat f) => f is Ayuv or Vuya or Vuyx or Uyva;

    private Action<Frame, Frame>? Select(SwsFlags flags)
    {
        PixelFormat s = _s.Fmt, d = _d.Fmt;
        FmtInfo si = _s, di = _d;
        Action<Frame, Frame>? r = null;
        bool needsDither = di.IsAnyRgb && di.Bpp < 24 && (di.Bpp < si.Bpp || !si.IsAnyRgb);
        if (si.IsBayer)
        {
            if (d is not (Rgb24 or Rgb48le or Yuv420p)) return Bswap16;
            var bayer = new Bayer(si, di, _w, _h, _rgb2yuv);
            return bayer.Run;
        }
        bool lq = (flags & (SwsFlags.FastBilinear | SwsFlags.Point)) != 0;

        if ((s is Yuv420p or Yuva420p) && (d is Nv12 or Nv21)) r = PlanarToSemi;
        if (s is Yuv444p or Yuva444p && (d is Nv24 or Nv42)) r = PlanarToSemi;
        if (d == Yuv420p && (s is Nv12 or Nv21)) r = SemiToPlanar;
        if (d == Yuv444p && (s is Nv24 or Nv42)) r = SemiToPlanar;
        if ((s is Yuv420p or Yuv422p or Yuva420p) && di.IsAnyRgb && (flags & SwsFlags.AccurateRnd) == 0 && (_dither is SwsDither.Bayer or SwsDither.Auto) &&
            (_h & 1) == 0 && HasYuv2Rgb(d)) r = Yuv2RgbRun;
        if ((s is Yuv420p10le or Yuva420p10le or Yuv420p12le or Yuv420p14le or Yuv420p16le or Yuva420p16le) && (d is P010le or P016le)) r = PlanarToP01x;
        if ((s is Yuv420p or Yuva420p) && (d is P010le or P016le)) r = PlanarToP01x;
        if (s == Yuv410p && (_h & 3) == 0 && (d is Yuv420p or Yuva420p) && (flags & SwsFlags.BitExact) == 0) r = Yvu9ToYv12;
        if (s == Bgr24 && (d is Yuv420p or Yuva420p) && (flags & SwsFlags.AccurateRnd) == 0 && (_w & 1) == 0) r = Bgr24ToYv12;
        if ((IsAyuv(s) && IsAyuv(d)) || (si.IsAnyRgb && di.IsAnyRgb && (!needsDither || lq)))
            r = RgbConv(flags) ?? r;
        if (si.IsPlanarRgb && di.IsPlanarRgb && !si.IsFloat && !di.IsFloat && si.Depth == di.Depth && !si.BE && !di.BE &&
            si.IsAlpha != di.IsAlpha && si.Depth != 9 && si.Desc.Comp[0].Shift == 0 && di.Desc.Comp[0].Shift == 0)
            r = PlanarRgbCopy;
        if ((s is Gbrp or Gbrap) && IsByteRgb(d)) r = PlanarToPacked8;
        bool srcP16 = si.IsPlanarRgb && !si.IsFloat && si.Depth > 8 && si.Desc.Comp[0].Shift == 0;
        bool dstP16 = di.IsPlanarRgb && !di.IsFloat && di.Depth > 8 && di.Desc.Comp[0].Shift == 0;
        if ((IsRgb48(s) || IsRgba64(s)) && dstP16) r = Packed16ToPlanar;
        if (IsX2(s) && di.IsPlanarRgb && !di.IsFloat && di.Depth >= 10) r = Packed16ToPlanar;
        if (srcP16 && (IsRgb48(d) || IsRgba64(d))) r = PlanarToPacked16;
        if (IsX2(d) && si.IsPlanarRgb && !si.IsFloat && si.Depth >= 10) r = PlanarToPacked16;
        if (si.Depth == 8 && si.IsPackedRgb && (d is Gbrp or Gbrap)) r = Packed8ToPlanar;
        if (FmtInfo.SwapEndian(s) == d && d != None && !si.IsFloat && Bswap16Listed(si)) r = Bswap16;
        if (FmtInfo.SwapEndian(s) == d && d != None && si.IsFloat && si.IsPlanarRgb && si.Depth == 32) r = PlanarCopy;
        if (si.UsePal && (d is Gbrp or Gbrap || IsByteRgb(d))) r = PalToRgb;
        if (s == Yuv422p && (d is Yuyv422 or Uyvy422)) r = PlanarTo422;
        if (s == Gray && d == Grayf32le) r = GrayToFloat;
        if (s == Grayf32le && d == Gray) r = FloatToGray;
        if (lq && (s is Yuv420p or Yuva420p) && (d is Yuyv422 or Uyvy422)) r = PlanarTo422;
        if ((s is Yuyv422 or Uyvy422) && (d is Yuv420p or Yuva420p)) r = Packed422To420;
        if ((s is Yuyv422 or Uyvy422) && d == Yuv422p) r = Packed422To422;
        if (d == Yuv420p && (s is Nv24 or Nv42)) r = Nv24To420;

        bool sg = si.IsGray && !si.IsAlpha, dg = di.IsGray && !di.IsAlpha;
        if (s == d || (s == Yuva420p && d == Yuv420p) || (s == Yuv420p && d == Yuva420p) ||
            (si.IsFloat == di.IsFloat && si.IsFloat16 == di.IsFloat16 && ((si.IsPlanarYuv && dg) || (di.IsPlanarYuv && sg) || (sg && dg) ||
                (si.IsPlanarYuv && di.IsPlanarYuv && _chrHSub == _srcChrHSub && _chrVSub == _srcChrVSub &&
                 si.IsSemiPlanar == di.IsSemiPlanar && si.IsSwappedChroma == di.IsSwappedChroma))))
            r = si.IsPacked ? PackedCopy : PlanarCopy;
        return r;
    }

    private static bool HasYuv2Rgb(PixelFormat d) => d is Rgb48le or Bgr48le or Rgb48be or Bgr48be or Argb or Rgba or Abgr or Bgra or Rgb24 or Bgr24 or
        Rgb565le or Bgr565le or Rgb555le or Bgr555le or Rgb444le or Bgr444le or Rgb8 or Bgr8 or Rgb4 or Bgr4 or Rgb4_byte or Bgr4_byte or
        Rgb565be or Bgr565be or Rgb555be or Bgr555be or Monob or Gbrp;

    private readonly Yuv2Rgb? _coeffs;

    private static bool Bswap16Listed(FmtInfo f)
    {
        var c = f.Desc.Comp[0];
        if (f.Fmt is X2rgb10le or X2rgb10be or X2bgr10le or X2bgr10be or V30xle or V30xbe or Xv30le or Xv30be) return false;
        if (f.IsPlanarYuv && (f.IsAlpha || f.IsSemiPlanar)) return false;
        if (f.Fmt is Y210le or Y210be or Y212le or Y212be or Y216le or Y216be) return false;
        return c.Depth <= 16;
    }

    private void GrayToFloat(Frame src, Frame dst)
    {
        for (int y = 0; y < _h; y++) FloatRows.Gray8ToSingle(src.Row(0, y, _w), dst.Row(0, y, 4 * _w), _w);
    }

    private void FloatToGray(Frame src, Frame dst)
    {
        for (int y = 0; y < _h; y++) FloatRows.SingleToGray8(src.Row(0, y, 4 * _w), dst.Row(0, y, _w), _w);
    }

    // ----- helpers -----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Span<byte> Row(Frame f, int p, int y) => f.Row(p, y);

    private static ushort Rd(ReadOnlySpan<byte> s, int off, bool be) =>
        be ? BinaryPrimitives.ReadUInt16BigEndian(s[off..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[off..]);

    private static void Wr(Span<byte> d, int off, int v, bool be)
    {
        if (be) BinaryPrimitives.WriteUInt16BigEndian(d[off..], (ushort)v); else BinaryPrimitives.WriteUInt16LittleEndian(d[off..], (ushort)v);
    }

    private static void Fill8(Frame f, int plane, int w, int h, byte v)
    {
        for (int y = 0; y < h; y++) f.Row(plane, y, w).Fill(v);
    }

    /// <summary>fillPlane16.</summary>
    private void Fill16(Frame f, int plane, int w, int h, bool alpha, int bits)
    {
        int v = alpha ? 0xFFFF >> (16 - bits) : 1 << (bits - 1);
        for (int y = 0; y < h; y++)
        {
            var row = f.Row(plane, y, 2 * w);
            for (int i = 0; i < w; i++) Wr(row, 2 * i, v, _d.BE);
        }
    }

    private void Copy(Frame src, int sp, Frame dst, int dp, int bytes, int h)
    {
        for (int y = 0; y < h; y++) src.Row(sp, y, bytes).CopyTo(dst.Row(dp, y, bytes));
    }

    // ----- YUV layouts -----

    private void PlanarToSemi(Frame src, Frame dst)
    {
        Copy(src, 0, dst, 0, _w, _h);
        int cw = MathUtil.CeilRShift(_w, _chrHSub), ch = MathUtil.CeilRShift(_h, _chrVSub);
        int u = _d.Fmt is Nv12 or Nv24 ? 1 : 2;
        for (int y = 0; y < ch; y++) Pixels.Interleave(src.Row(u, y, cw), src.Row(3 - u, y, cw), dst.Row(1, y, 2 * cw), cw);
    }

    private void SemiToPlanar(Frame src, Frame dst)
    {
        Copy(src, 0, dst, 0, _w, _h);
        int cw = MathUtil.CeilRShift(_w, _chrHSub), ch = MathUtil.CeilRShift(_h, _chrVSub);
        int u = _s.Fmt is Nv12 or Nv24 ? 1 : 2;
        for (int y = 0; y < ch; y++) Pixels.Deinterleave(src.Row(1, y, 2 * cw), dst.Row(u, y, cw), dst.Row(3 - u, y, cw), cw);
    }

    private void Nv24To420(Frame src, Frame dst)
    {
        Copy(src, 0, dst, 0, _w, _h);
        int w = _w / 2, u = _s.Fmt == Nv24 ? 1 : 2;
        for (int y = 0; y < _h; y += 2)
        {
            var a = src.Row(1, y, 4 * w);
            var b = y + 1 == _h ? a : src.Row(1, y + 1, 4 * w);
            var d1 = dst.Row(u, y >> 1, w);
            var d2 = dst.Row(3 - u, y >> 1, w);
            for (int x = 0; x < w; x++)
            {
                d1[x] = (byte)((a[4 * x] + a[4 * x + 2] + b[4 * x] + b[4 * x + 2]) >> 2);
                d2[x] = (byte)((a[4 * x + 1] + a[4 * x + 3] + b[4 * x + 1] + b[4 * x + 3]) >> 2);
            }
        }
    }

    private void PlanarToP01x(Frame src, Frame dst)
    {
        bool s8 = _s.Depth == 8;
        int shift = 16 - _s.Depth, cw = _w / 2;
        if (_d.Fmt == P016le || s8) shift = 16 - _s.Depth;
        for (int y = 0; y < _h; y++) Shift(Row(src, 0, y), dst.Row(0, y, 2 * _w), _w, shift, s8);
        for (int y = 0; y < (_h + 1) >> 1; y++)
        {
            var d = dst.Row(1, y, 4 * cw);
            var u = Row(src, 1, y);
            var v = Row(src, 2, y);
            int i = 0;
            if (Avx2.IsSupported)
            {
                for (; i <= cw - 16; i += 16)
                {
                    Vector256<ushort> a, b;
                    if (s8)
                    {
                        a = Avx2.ConvertToVector256Int16(Vector128.Create(u.Slice(i, 16))).AsUInt16() << 8;
                        b = Avx2.ConvertToVector256Int16(Vector128.Create(v.Slice(i, 16))).AsUInt16() << 8;
                    }
                    else
                    {
                        a = Vector256.Create(u.Slice(2 * i, 32)).AsUInt16() << shift;
                        b = Vector256.Create(v.Slice(2 * i, 32)).AsUInt16() << shift;
                    }
                    a = Avx2.Permute4x64(a.AsInt64(), 0xD8).AsUInt16();
                    b = Avx2.Permute4x64(b.AsInt64(), 0xD8).AsUInt16();
                    Avx2.UnpackLow(a, b).AsByte().CopyTo(d.Slice(4 * i));
                    Avx2.UnpackHigh(a, b).AsByte().CopyTo(d.Slice(4 * i + 32));
                }
            }
            for (; i < cw; i++)
            {
                Wr(d, 4 * i, (s8 ? u[i] : Rd(u, 2 * i, false)) << shift, false);
                Wr(d, 4 * i + 2, (s8 ? v[i] : Rd(v, 2 * i, false)) << shift, false);
            }
        }

        static void Shift(ReadOnlySpan<byte> s, Span<byte> d, int w, int shift, bool s8)
        {
            int i = 0;
            for (; i <= w - 16; i += 16)
                ((s8 ? Vector256.WidenLower(Vector256.Create(Vector128.Create(s.Slice(i, 16)), Vector128<byte>.Zero)) : Vector256.Create(s.Slice(2 * i, 32)).AsUInt16()) << shift)
                    .AsByte().CopyTo(d.Slice(2 * i));
            for (; i < w; i++) Wr(d, 2 * i, (s8 ? s[i] : Rd(s, 2 * i, false)) << shift, false);
        }
    }

    private void Yvu9ToYv12(Frame src, Frame dst)
    {
        Copy(src, 0, dst, 0, _w, _h);
        int w = MathUtil.CeilRShift(_w, 2), h = _h >> 2;
        for (int p = 1; p < 3; p++)
        {
            var s = Row(src, p, 0);
            Edge(s, Row(dst, p, 0), w);
            for (int y = 1; y < h; y++)
            {
                s = Row(src, p, y - 1);
                var n = Row(src, p, y);
                var a = Row(dst, p, 2 * y - 1);
                var b = Row(dst, p, 2 * y);
                a[0] = (byte)((s[0] * 3 + n[0]) >> 2);
                b[0] = (byte)((s[0] + 3 * n[0]) >> 2);
                for (int x = 0; x < w - 1; x++)
                {
                    a[2 * x + 1] = (byte)((s[x] * 3 + n[x + 1]) >> 2);
                    b[2 * x + 2] = (byte)((s[x] + 3 * n[x + 1]) >> 2);
                    b[2 * x + 1] = (byte)((s[x + 1] + 3 * n[x]) >> 2);
                    a[2 * x + 2] = (byte)((s[x + 1] * 3 + n[x]) >> 2);
                }
                a[w * 2 - 1] = (byte)((s[w - 1] * 3 + n[w - 1]) >> 2);
                b[w * 2 - 1] = (byte)((s[w - 1] + 3 * n[w - 1]) >> 2);
            }
            Edge(Row(src, p, h - 1), Row(dst, p, 2 * h - 1), w);
        }
        if (dst.PlaneCount > 3) Fill8(dst, 3, _w, _h, 255);

        static void Edge(ReadOnlySpan<byte> s, Span<byte> d, int w)
        {
            d[0] = s[0];
            for (int x = 0; x < w - 1; x++)
            {
                d[2 * x + 1] = (byte)((3 * s[x] + s[x + 1]) >> 2);
                d[2 * x + 2] = (byte)((s[x] + 3 * s[x + 1]) >> 2);
            }
            d[2 * w - 1] = s[w - 1];
        }
    }

    private void Bgr24ToYv12(Frame src, Frame dst)
    {
        var m = _rgb2yuv;
        int cw = _w >> 1;
        for (int y = 0; y < _h; y += 2)
        {
            bool last = y + 1 == _h;
            var s1 = src.Row(0, y, 6 * cw);
            var s2 = last ? s1 : src.Row(0, y + 1, 6 * cw);
            var y1 = dst.Row(0, y, _w);
            var y2 = last ? y1 : dst.Row(0, y + 1, _w);
            var ud = dst.Row(1, y >> 1, cw);
            var vd = dst.Row(2, y >> 1, cw);
            for (int i = 0; i < cw; i++)
            {
                int k = 6 * i;
                y1[2 * i] = Y(m, s1, k);
                y1[2 * i + 1] = Y(m, s1, k + 3);
                y2[2 * i] = Y(m, s2, k);
                y2[2 * i + 1] = Y(m, s2, k + 3);
                int b = (s1[k] + s1[k + 3] + s2[k] + s2[k + 3]) >> 2, g = (s1[k + 1] + s1[k + 4] + s2[k + 1] + s2[k + 4]) >> 2, r = (s1[k + 2] + s1[k + 5] + s2[k + 2] + s2[k + 5]) >> 2;
                ud[i] = (byte)(((m.RU * r + m.GU * g + m.BU * b) >> 15) + 128);
                vd[i] = (byte)(((m.RV * r + m.GV * g + m.BV * b) >> 15) + 128);
            }
        }
        if (dst.PlaneCount > 3) Fill8(dst, 3, _w, _h, 255);

        static byte Y(Rgb2Yuv m, ReadOnlySpan<byte> s, int k) => (byte)(((m.RY * s[k + 2] + m.GY * s[k + 1] + m.BY * s[k]) >> 15) + 16);
    }

    private void PlanarTo422(Frame src, Frame dst)
    {
        int cw = (_w + 1) >> 1, vs = _s.Fmt == Yuv422p ? 0 : 1;
        bool yuyv = _d.Fmt == Yuyv422;
        Span<byte> tmp = stackalloc byte[4];
        for (int y = 0; y < _h; y++)
        {
            var ys = src.Row(0, y, _w);
            var u = src.Row(1, y >> vs, cw);
            var v = src.Row(2, y >> vs, cw);
            var d = Row(dst, 0, y);
            int i = 0;
            if (Avx2.IsSupported)
            {
                for (; i <= (_w >> 1) - 16 && d.Length >= 4 * i + 64; i += 16)
                {
                    var a = Avx2.Permute4x64(Vector256.Create(ys.Slice(2 * i, 32)).AsInt64(), 0xD8).AsByte();
                    var cu = Vector128.Create(u.Slice(i, 16));
                    var cv = Vector128.Create(v.Slice(i, 16));
                    var c = Avx2.Permute4x64(Vector256.Create(Sse2.UnpackLow(cu, cv), Sse2.UnpackHigh(cu, cv)).AsInt64(), 0xD8).AsByte();
                    (yuyv ? Avx2.UnpackLow(a, c) : Avx2.UnpackLow(c, a)).CopyTo(d.Slice(4 * i));
                    (yuyv ? Avx2.UnpackHigh(a, c) : Avx2.UnpackHigh(c, a)).CopyTo(d.Slice(4 * i + 32));
                }
            }
            for (; i < cw; i++)
            {
                byte y0 = ys[2 * i], y1 = 2 * i + 1 < _w ? ys[2 * i + 1] : y0;
                if (yuyv) (tmp[0], tmp[1], tmp[2], tmp[3]) = (y0, u[i], y1, v[i]);
                else (tmp[0], tmp[1], tmp[2], tmp[3]) = (u[i], y0, v[i], y1);
                tmp.CopyTo(d[(4 * i)..]);
            }
        }
    }

    private void Packed422Rows(Frame src, Frame dst, int y)
    {
        Pixels.Gather8(Row(src, 0, y), _s.Fmt == Yuyv422 ? 0 : 1, 2, dst.Row(0, y, _w), _w);
    }

    private void Packed422To420(Frame src, Frame dst)
    {
        int cw = (_w + 1) >> 1, uo = _s.Fmt == Yuyv422 ? 1 : 0;
        for (int y = 0; y < _h; y++) Packed422Rows(src, dst, y);
        for (int y = 0; y < _h >> 1; y++)
        {
            var a = src.Row(0, 2 * y, 4 * cw);
            var b = src.Row(0, 2 * y + 1, 4 * cw);
            var u = dst.Row(1, y, cw);
            var v = dst.Row(2, y, cw);
            for (int i = 0, k = uo; i < cw; i++, k += 4)
            {
                u[i] = (byte)((a[k] + b[k] + 1) >> 1);
                v[i] = (byte)((a[k + 2] + b[k + 2] + 1) >> 1);
            }
        }
        if (dst.PlaneCount > 3) Fill8(dst, 3, _w, _h, 255);
    }

    private void Packed422To422(Frame src, Frame dst)
    {
        int cw = (_w + 1) >> 1, uo = _s.Fmt == Yuyv422 ? 1 : 0;
        for (int y = 0; y < _h; y++)
        {
            Packed422Rows(src, dst, y);
            var a = src.Row(0, y, 4 * cw);
            Pixels.Gather8(a, uo, 4, dst.Row(1, y, cw), cw);
            Pixels.Gather8(a, uo + 2, 4, dst.Row(2, y, cw), cw);
        }
    }

    // ----- yuv2rgb.c -----

    private void Yuv2RgbRun(Frame src, Frame dst)
    {
        int cw = (_w + 1) >> 1, vs = _s.Fmt == Yuv422p ? 0 : 1;
        if (Avx2.IsSupported && _w >= 16 && (_d.Fmt is Rgb24 or Bgr24 or Bgra or Rgba or Rgb565le or Rgb555le or Gbrp))
        {
            for (int y = 0; y < _h; y++)
            {
                var ya = src.Row(0, y, _w);
                var u = src.Row(1, y >> vs, cw);
                var v = src.Row(2, y >> vs, cw);
                if (_d.Fmt == Gbrp) { FastYuv.PlanarRow(ya, u, v, dst.Row(0, y, _w), dst.Row(1, y, _w), dst.Row(2, y, _w), _coeffs!); continue; }
                FastYuv.Row(ya, u, v, _s.IsAlpha && _d.IsAlpha ? src.Row(3, y, _w) : default, dst.Row(0, y, _d.Desc.LineSize(0, _w)), _coeffs!, _d.Fmt, y);
            }
            return;
        }
        if (_d.Fmt == Monob)
        {
            for (int y = 0; y < _h; y += 2)
                MonoRows(src.Row(0, y, _w), src.Row(0, y + 1, _w), dst.Row(0, y, (_w + 7) >> 3), dst.Row(0, y + 1, (_w + 7) >> 3), y);
            return;
        }
        if (_yuv2rgb is null)
        {
            for (int y = 0; y < _h; y++)
            {
                var ya = src.Row(0, y, _w);
                var u = src.Row(1, y >> vs, cw);
                var v = src.Row(2, y >> vs, cw);
                if (_d.Fmt == Gbrp) LutPlanar(ya, u, v, dst.Row(0, y, _w), dst.Row(1, y, _w), dst.Row(2, y, _w));
                else Lut48(ya, u, v, dst.Row(0, y, _w * 6), _d.Desc.Comp[0].Offset == 0);
            }
            return;
        }
        var o = _yuv2rgb;
        if (o.TakesBytes)
        {
            for (int y = 0; y < _h; y++)
                o.WriteBytes(dst.Row(0, y), y, src.Row(0, y, _w), src.Row(1, y >> vs, cw), src.Row(2, y >> vs, cw));
            return;
        }
        ReadOnlySpan<int> zero = [0];
        ReadOnlySpan<short> one = [4096];
        for (int y = 0; y < _h; y++)
        {
            Load(src.Row(0, y, _w), _lineY!);
            if ((y & vs) == 0)
            {
                Load(src.Row(1, y >> vs, cw), _lineU!);
                Load(src.Row(2, y >> vs, cw), _lineV!);
            }
            VLines alpha = default;
            if (_s.IsAlpha && _d.IsAlpha)
            {
                _alphaLine ??= new short[_w + 2 * Vertical.Pad];
                Load(src.Row(3, y, _w), _alphaLine);
                alpha = new VLines(_alphaLine, default, zero, one);
            }
            o.Write(dst, y, new VLines(_lineY, default, zero, one), new VLines(_lineU, default, zero, one), new VLines(_lineV, default, zero, one), alpha);
        }

        static void Load(ReadOnlySpan<byte> s, Span<short> d)
        {
            int i = 0;
            for (; i <= s.Length - 32; i += 32)
            {
                var (lo, hi) = Vector256.Widen(Vector256.Create(s.Slice(i, 32)));
                (lo << 7).AsInt16().CopyTo(d.Slice(i));
                (hi << 7).AsInt16().CopyTo(d.Slice(i + 16));
            }
            for (; i < s.Length; i++) d[i] = (short)(s[i] << 7);
        }
    }

    private short[]? _alphaLine;

    private const int LutMask = Yuv2Rgb.PlaneSize - 1;

    /// <summary>PUTGBRP: planar output through the lookup tables.</summary>
    private void LutPlanar(ReadOnlySpan<byte> ys, ReadOnlySpan<byte> us, ReadOnlySpan<byte> vs, Span<byte> dg, Span<byte> db, Span<byte> dr)
    {
        var c = _coeffs!;
        for (int x = 0; x < ys.Length; x++)
        {
            int u = us[x >> 1] + Yuv2Rgb.Headroom, v = vs[x >> 1] + Yuv2Rgb.Headroom, y = ys[x];
            dr[x] = (byte)c.R[(y + c.OffR[v]) & LutMask];
            dg[x] = (byte)c.G[(y + c.OffGU[u] + c.OffGV[v]) & LutMask];
            db[x] = (byte)c.B[(y + c.OffB[u]) & LutMask];
        }
    }

    private int[]? _wide;
    private byte[]? _bytes;

    private static void Widen(ReadOnlySpan<byte> s, Span<int> d)
    {
        for (; s.Length >= 16; s = s[16..], d = d[16..])
        {
            var (lo, hi) = Vector256.Widen(Vector256.WidenLower(Vector128.Create(s).ToVector256()).AsInt16());
            lo.CopyTo(d);
            hi.CopyTo(d[8..]);
        }
        for (int i = 0; i < s.Length; i++) d[i] = s[i];
    }

    /// <summary>PUTRGB48/PUTBGR48: the 8-bit value is written to both bytes of each component.</summary>
    private void Lut48(ReadOnlySpan<byte> ys, ReadOnlySpan<byte> us, ReadOnlySpan<byte> vs, Span<byte> d, bool rgb)
    {
        var c = _coeffs!;
        ReadOnlySpan<uint> first = (rgb ? c.R : c.B).AsSpan(0, Yuv2Rgb.PlaneSize), green = c.G.AsSpan(0, Yuv2Rgb.PlaneSize),
            last = (rgb ? c.B : c.R).AsSpan(0, Yuv2Rgb.PlaneSize);
        int x = 0, done = 0;
        if (Avx2.IsSupported && ys.Length >= 32)
        {
            // 24-bit output with every byte doubled
            int n = ys.Length, cn = us.Length;
            _wide ??= new int[n + 2 * cn];
            var bytes = (_bytes ??= new byte[3 * n + 16]).AsSpan();
            Span<int> wy = _wide.AsSpan(0, n), wu = _wide.AsSpan(n, cn), wv = _wide.AsSpan(n + cn, cn);
            Widen(ys, wy);
            Widen(us, wu);
            Widen(vs, wv);
            done = Rgb8Kernel.Run(bytes, wy, wu, wv, default, c, n, 3, rgb ? 0 : 2, 1, rgb ? 2 : 0, -1);
            x = 2 * done;
            int k = 0;
            for (; k <= 6 * done - 32; k += 32)
            {
                var b = Avx2.Permute4x64(Vector256.Create((ReadOnlySpan<byte>)bytes.Slice(k, 32)).AsInt64(), 0xD8).AsByte();
                Avx2.UnpackLow(b, b).CopyTo(d.Slice(2 * k));
                Avx2.UnpackHigh(b, b).CopyTo(d.Slice(2 * k + 32));
            }
            for (; k < 6 * done; k++) d[2 * k] = d[2 * k + 1] = bytes[k];
        }
        for (int i = done; i < us.Length; i++)
        {
            int u = us[i] + Yuv2Rgb.Headroom, v = vs[i] + Yuv2Rgb.Headroom;
            int o0 = rgb ? c.OffR[v] : c.OffB[u], o1 = c.OffGU[u] + c.OffGV[v], o2 = rgb ? c.OffB[u] : c.OffR[v];
            for (int k = 0; k < 2 && x < ys.Length; k++, x++)
            {
                int y = ys[x];
                var p = d.Slice(x * 6, 6);
                p[0] = p[1] = (byte)first[(y + o0) & LutMask];
                p[2] = p[3] = (byte)green[(y + o1) & LutMask];
                p[4] = p[5] = (byte)last[(y + o2) & LutMask];
            }
        }
    }

    /// <summary>
    /// yuv2rgb_c_1_ordered_dither for a pair of rows. The incomplete last byte is filled like the C code does: its pixel pairs are taken in
    /// the unrolled order over both rows until width % 8 pairs are used, the rest is black.
    /// </summary>
    private void MonoRows(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> da, Span<byte> db, int y)
    {
        var c = _coeffs!;
        int off = c.OffGU[128 + Yuv2Rgb.Headroom] + c.OffGV[128 + Yuv2Rgb.Headroom];
        var t = c.G.AsSpan(off, 256 + 220);
        var dith = Tables.Dither8x8_220.Slice((y & 7) * 8, 16);
        int full = a.Length >> 3;
        for (int i = 0; i < full; i++)
        {
            var pa = a.Slice(i * 8, 8);
            var pb = b.Slice(i * 8, 8);
            uint oa = 0, ob = 0;
            for (int k = 0; k < 8; k++)
            {
                oa = oa * 2 + t[pa[k] + dith[k]];
                ob = ob * 2 + t[pb[k] + dith[k + 8]];
            }
            da[i] = (byte)oa;
            db[i] = (byte)ob;
        }
        int left = a.Length & 7;
        if (left == 0) return;
        uint ta = 0, tb = 0;
        ReadOnlySpan<byte> order = [0, 8, 9, 1, 2, 10, 11, 3]; // pair index, +8 for the second row
        for (int n = 0; n < Math.Min(left, 8); n++)
        {
            bool second = order[n] >= 8;
            var row = second ? b : a;
            for (int k = (order[n] & 7) * 2, e = k + 2; k < e; k++)
            {
                uint bit = t[row[Math.Min(full * 8 + k, row.Length - 1)] + dith[k + (second ? 8 : 0)]] << (7 - k);
                if (second) tb |= bit; else ta |= bit;
            }
        }
        da[full] = (byte)ta;
        db[full] = (byte)tb;
    }

    // ----- RGB to RGB -----

    private Action<Frame, Frame>? RgbConv(SwsFlags flags)
    {
        PixelFormat s = _s.Fmt, d = _d.Fmt;
        if (s == d) return null;
        if (IsRgba32(s) && IsRgba32(d)) return Shuffle32;
        if (IsRgb48(s) && IsRgb48(d)) return _s.BE != _d.BE && _s.Desc.Comp[0].Offset == _d.Desc.Comp[0].Offset ? null : Rgb48Conv;
        if ((IsRgb48(s) && IsRgba64(d)) || (IsRgba64(s) && IsRgb48(d))) return Rgb48Conv;
        if (IsX2(s) && (IsRgb48(d) || IsRgba64(d))) return X2To16;
        if (IsAyuv(s) && IsAyuv(d)) return s == Vuyx || (s == Vuya && d == Vuyx) ? null : Shuffle32;
        if (IsRgb48(s) || IsRgba64(s) || IsRgb48(d) || IsRgba64(d)) return null;
        static int Class(FmtInfo f) => (f.IsRgbInInt || f.IsBgrInInt) && f.Bpp is 12 or 15 or 16 or 24 or 32 ? f.Bpp : 0;
        int a = Class(_s), b = Class(_d);
        if (a == 0 || b == 0 || !(_s.IsRgbInInt || _s.IsBgrInInt) || !(_d.IsRgbInInt || _d.IsBgrInInt)) return null;
        bool same = _s.IsRgbInInt == _d.IsRgbInInt;
        bool ok = same
            ? (b, a) is (15, 12 or 16 or 24 or 32) or (16, 15 or 24 or 32) or (24, 15 or 16 or 32) or (32, 15 or 16 or 24)
            : (b, a) is (12, 12) or (15, 15 or 16 or 24 or 32) or (16, 15 or 16 or 24 or 32) or (24, 15 or 16 or 24 or 32) or (32, 15 or 16 or 24);
        if (!ok) return null;
        if ((flags & SwsFlags.BitExact) != 0 && (d is Bgra or Rgba) && !IsRgba32(s)) return null;
        return a >= 24 && b >= 24 ? Shuffle24 : RgbLow;
    }

    private void Shuffle32(Frame src, Frame dst)
    {
        // position of every destination byte in the source pixel
        Span<byte> m = stackalloc byte[4];
        var sc = _s.Desc.Comp;
        var dc = _d.Desc.Comp;
        m.Fill(0xff);
        for (int k = 0; k < 3; k++) m[dc[k].Offset] = (byte)sc[k].Offset;
        for (int k = 0; k < 4; k++) if (m[k] == 0xff) m[k] = (byte)(6 - sc[0].Offset - sc[1].Offset - sc[2].Offset);
        Span<byte> full = stackalloc byte[32];
        for (int k = 0; k < 32; k++) full[k] = (byte)(m[k & 3] + (k & 12));
        var mask = Vector256.Create<byte>(full);
        int bytes = 4 * _w;
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, bytes);
            var d = dst.Row(0, y, bytes);
            int i = 0;
            if (Avx2.IsSupported) for (; i <= bytes - 32; i += 32) Avx2.Shuffle(Vector256.Create(s.Slice(i, 32)), mask).CopyTo(d.Slice(i));
            for (; i < bytes; i += 4) (d[i], d[i + 1], d[i + 2], d[i + 3]) = (s[i + m[0]], s[i + m[1]], s[i + m[2]], s[i + m[3]]);
        }
    }

    /// <summary>24/32-bit to 24/32-bit with an optional channel swap; a new alpha byte is 255.</summary>
    private void Shuffle24(Frame src, Frame dst)
    {
        var sc = _s.Desc.Comp;
        var dc = _d.Desc.Comp;
        int ss = sc[0].Step, ds = dc[0].Step, w = _w;
        Span<byte> sh = stackalloc byte[16];
        Span<byte> or = stackalloc byte[16];
        sh.Fill(0x80);
        or.Clear();
        int n = 4; // pixels per vector
        int alpha = ds == 4 ? 6 - dc[0].Offset - dc[1].Offset - dc[2].Offset : -1;
        for (int p = 0; p < n; p++)
        {
            for (int k = 0; k < 3; k++) sh[p * ds + dc[k].Offset] = (byte)(p * ss + sc[k].Offset);
            if (alpha >= 0) or[p * ds + alpha] = 255;
        }
        var vs = Vector128.Create<byte>(sh);
        var vo = Vector128.Create<byte>(or);
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, w * ss);
            var d = dst.Row(0, y, w * ds);
            int i = 0;
            for (; i < w - 6; i += n)
                (Vector128.Shuffle(Vector128.Create(s.Slice(i * ss, 16)), vs) | vo).CopyTo(d.Slice(i * ds));
            for (; i < w; i++)
            {
                for (int k = 0; k < 3; k++) d[i * ds + dc[k].Offset] = s[i * ss + sc[k].Offset];
                if (alpha >= 0) d[i * ds + alpha] = 255;
            }
        }
    }

    /// <summary>Conversions with a 12/15/16-bit side.</summary>
    private void RgbLow(Frame src, Frame dst)
    {
        int a = _s.Bpp, b = _d.Bpp;
        var sc = _s.Desc.Comp;
        var dc = _d.Desc.Comp;
        bool srcHigh = _s.IsRgbInInt, dstHigh = _d.IsRgbInInt;
        for (int y = 0; y < _h; y++)
        {
            var s = Row(src, 0, y);
            var d = Row(dst, 0, y);
            for (int i = RgbLowVectors(s, d); i < _w; i++)
            {
                int r, g, b0; // 8-bit components (or raw fields for the 16-bit to 16-bit cases)
                if (a >= 24)
                {
                    int p = i * sc[0].Step;
                    (r, g, b0) = (s[p + sc[0].Offset], s[p + sc[1].Offset], s[p + sc[2].Offset]);
                    if (b == 15) (r, g, b0) = (r >> 3, g >> 3, b0 >> 3); else (r, g, b0) = (r >> 3, g >> 2, b0 >> 3);
                }
                else
                {
                    int v = Rd(s, 2 * i, _s.BE), hi, lo;
                    if (a == 12) (hi, g, lo) = (v >> 8 & 15, v >> 4 & 15, v & 15);
                    else if (a == 15) (hi, g, lo) = (v >> 10 & 31, v >> 5 & 31, v & 31);
                    else (hi, g, lo) = (v >> 11, v >> 5 & 63, v & 31);
                    (r, b0) = srcHigh ? (hi, lo) : (lo, hi);
                    if (b >= 24)
                    {
                        r = r << 3 | r >> 2;
                        b0 = b0 << 3 | b0 >> 2;
                        g = a == 15 ? g << 3 | g >> 2 : g << 2 | g >> 4;
                    }
                    else if (a == 12 && b == 15) (r, g, b0) = (r << 1 | r >> 3, g << 1 | g >> 3, b0 << 1 | b0 >> 3);
                    else if (a == 15 && b == 16) g <<= 1;
                    else if (a == 16 && b == 15) g >>= 1;
                }
                if (b >= 24)
                {
                    int p = i * dc[0].Step;
                    if (dc[0].Step == 4) d.Slice(p, 4).Fill(255);
                    d[p + dc[0].Offset] = (byte)r;
                    d[p + dc[1].Offset] = (byte)g;
                    d[p + dc[2].Offset] = (byte)b0;
                }
                else
                {
                    var (hi, lo) = dstHigh ? (r, b0) : (b0, r);
                    Wr(d, 2 * i, b == 12 ? hi << 8 | g << 4 | lo : b == 15 ? hi << 10 | g << 5 | lo : hi << 11 | g << 5 | lo, _d.BE);
                }
            }
        }
    }

    /// <summary>Eight pixels at a time of a row for <see cref="RgbLow"/>; returns the number of pixels done.</summary>
    private int RgbLowVectors(ReadOnlySpan<byte> s, Span<byte> d)
    {
        int a = _s.Bpp, b = _d.Bpp, ss = _s.Desc.Comp[0].Step, ds = _d.Desc.Comp[0].Step, i = 0;
        int needS = ss == 3 ? 28 : 8 * ss, needD = ds == 3 ? 28 : 8 * ds;
        // the positions of the fields in an integer of the pixel's bytes
        var (sr, sg, sb) = Shifts(_s, a);
        var (dr, dg, db) = Shifts(_d, b);
        int filler = ds == 4 ? ~(255 << dr | 255 << dg | 255 << db) : 0;
        // the fields as they are copied: 5 bits of red and blue, 5 or 6 of green
        int bits = a == 12 ? 4 : a >= 24 ? 8 : 5, greenBits = a == 16 ? 6 : bits;
        Vector256<int> field = Vector256.Create((1 << bits) - 1), greenField = Vector256.Create((1 << greenBits) - 1), fill = Vector256.Create(filler);
        for (; i <= _w - 8 && i * ss + needS <= s.Length && i * ds + needD <= d.Length; i += 8)
        {
            var v = LoadPixels(s[(i * ss)..], ss, _s.BE);
            Vector256<int> r = v >>> sr & field, g = v >>> sg & greenField, x = v >>> sb & field;
            if (a >= 24) (r, g, x) = (r >>> 3, g >>> (b == 15 ? 3 : 2), x >>> 3);
            else if (b >= 24) (r, g, x) = (r << 3 | r >>> 2, a == 15 ? g << 3 | g >>> 2 : g << 2 | g >>> 4, x << 3 | x >>> 2);
            else if (a == 12 && b == 15) (r, g, x) = (r << 1 | r >>> 3, g << 1 | g >>> 3, x << 1 | x >>> 3);
            else if (a == 15 && b == 16) g <<= 1;
            else if (a == 16 && b == 15) g >>>= 1;
            StorePixels(d[(i * ds)..], ds, _d.BE, r << dr | g << dg | x << db | fill);
        }
        return i;

        static (int R, int G, int B) Shifts(FmtInfo f, int bpp)
        {
            var c = f.Desc.Comp;
            if (bpp >= 24) return (8 * c[0].Offset, 8 * c[1].Offset, 8 * c[2].Offset);
            int low = bpp == 12 ? 4 : 5, high = bpp == 12 ? 8 : bpp - 5;
            return f.IsRgbInInt ? (high, low, 0) : (0, low, high);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> LoadPixels(ReadOnlySpan<byte> s, int step, bool be)
    {
        if (step == 4) return Vector256.Create(s[..32]).AsInt32();
        if (step == 3)
        {
            var pick = Vector128.Create((byte)0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255);
            return Vector256.Create(Vector128.Shuffle(Vector128.Create(s[..16]), pick), Vector128.Shuffle(Vector128.Create(s.Slice(12, 16)), pick)).AsInt32();
        }
        var v = Vector128.Create(s[..16]).AsUInt16();
        if (be) v = v << 8 | v >>> 8;
        return Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt32();
    }

    /// <summary>Four bytes after the pixels are overwritten when the step is 3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePixels(Span<byte> d, int step, bool be, Vector256<int> v)
    {
        if (step == 4) v.AsByte().CopyTo(d[..32]);
        else if (step == 3)
        {
            var pick = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 255, 255, 255, 255);
            Vector128.Shuffle(v.GetLower().AsByte(), pick).CopyTo(d[..16]);
            Vector128.Shuffle(v.GetUpper().AsByte(), pick).CopyTo(d.Slice(12, 16));
        }
        else
        {
            var n = Vector128.Narrow(v.GetLower().AsUInt32(), v.GetUpper().AsUInt32());
            if (be) n = n << 8 | n >>> 8;
            n.AsByte().CopyTo(d[..16]);
        }
    }

    private void Rgb48Conv(Frame src, Frame dst)
    {
        var sc = _s.Desc.Comp;
        var dc = _d.Desc.Comp;
        int ss = sc[0].Step, ds = dc[0].Step;
        bool swap = _s.BE != _d.BE;
        // two pixels at a time: where each byte comes from, and the bytes that are set
        Span<byte> from = stackalloc byte[16], set = stackalloc byte[16];
        from.Fill(255);
        for (int i = 0; i < 2; i++)
        {
            for (int k = 0; k < 6; k++) from[i * ds + dc[k >> 1].Offset + (k & 1)] = (byte)(i * ss + sc[k >> 1].Offset + (swap ? k & 1 ^ 1 : k & 1));
            if (ds == 8) set.Slice(8 * i + 6, 2).Fill(255);
        }
        Vector128<byte> pick = Vector128.Create<byte>(from), filler = Vector128.Create<byte>(set);
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, _w * ss);
            var d = dst.Row(0, y, _w * ds);
            int x = 0;
            // with three words per pixel four more bytes are written, which the next pixels replace
            for (; x <= _w - 2 && x * ss + 16 <= s.Length && x * ds + 16 <= d.Length; x += 2) (Vector128.Shuffle(Vector128.Create(s.Slice(x * ss, 16)), pick) | filler).CopyTo(d.Slice(x * ds, 16));
            for (int i = x; i < _w; i++)
            {
                for (int k = 0; k < 3; k++) Wr(d, i * ds + dc[k].Offset, Rd(s, i * ss + sc[k].Offset, false), swap);
                if (ds == 8) Wr(d, i * ds + 6, 0xffff, false);
            }
        }
    }

    private void X2To16(Frame src, Frame dst)
    {
        var sc = _s.Desc.Comp;
        var dc = _d.Desc.Comp;
        int ds = dc[0].Step, r0 = _s.Fmt == X2rgb10le ? 20 : 0;
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, _w * 4);
            var d = dst.Row(0, y, _w * ds);
            for (int i = 0; i < _w; i++)
            {
                uint p = BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * i)..]);
                int r = (int)(p >> r0) & 0x3ff, g = (int)(p >> 10) & 0x3ff, b = (int)(p >> (20 - r0)) & 0x3ff;
                Wr(d, i * ds + dc[0].Offset, r << 6 | r >> 4, _d.BE);
                Wr(d, i * ds + dc[1].Offset, g << 6 | g >> 4, _d.BE);
                Wr(d, i * ds + dc[2].Offset, b << 6 | b >> 4, _d.BE);
                if (ds == 8) Wr(d, i * ds + 6, 0xffff, false);
            }
        }
    }

    // ----- planar RGB -----

    private void PlanarRgbCopy(Frame src, Frame dst)
    {
        // the C code copies only src_w bytes per row for more than 8 bits; the rest of the row is indeterminate there
        int bytes = _s.Depth > 8 ? 2 * _w : _w;
        for (int p = 0; p < 3; p++) Copy(src, p, dst, p, bytes, _h);
        if (dst.PlaneCount <= 3) return;
        if (_d.Depth > 8) Fill16(dst, 3, _w, _h, true, _d.Depth); else Fill8(dst, 3, _w, _h, 255);
    }

    private void PlanarToPacked8(Frame src, Frame dst)
    {
        var dc = _d.Desc.Comp;
        int ds = dc[0].Step, ro = dc[0].Offset, go = dc[1].Offset, bo = dc[2].Offset, ao = 6 - ro - go - bo, w = _w;
        bool alpha = src.PlaneCount > 3 && ds == 4;
        for (int y = 0; y < _h; y++)
        {
            var g = src.Row(0, y, w);
            var b = src.Row(1, y, w);
            var r = src.Row(2, y, w);
            var a = alpha ? src.Row(3, y, w) : default;
            var d = dst.Row(0, y, w * ds);
            int i = 0;
            if (Ssse3.IsSupported)
            {
                var va = Vector128.Create((byte)255);
                for (; i <= w - 16; i += 16)
                {
                    var vr = Vector128.Create(r.Slice(i, 16));
                    var vg = Vector128.Create(g.Slice(i, 16));
                    var vb = Vector128.Create(b.Slice(i, 16));
                    if (ds == 3) { Rgb8Kernel.Store24(d.Slice(3 * i), vr, vg, vb, ro == 0); continue; }
                    if (alpha) va = Vector128.Create(a.Slice(i, 16));
                    Rgb8Kernel.Store32(d.Slice(4 * i, 64), vr, vg, vb, va, ro, go, bo);
                }
            }
            for (int p = i * ds; i < w; i++, p += ds)
            {
                (d[p + ro], d[p + go], d[p + bo]) = (r[i], g[i], b[i]);
                if (ds == 4) d[p + ao] = alpha ? a[i] : (byte)255;
            }
        }
    }

    private void Packed8ToPlanar(Frame src, Frame dst)
    {
        var sc = _s.Desc.Comp;
        int ss = sc[0].Step, w = _w, ao = ss == 4 ? 6 - sc[0].Offset - sc[1].Offset - sc[2].Offset : -1;
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, w * ss);
            Gather(s, sc[1].Offset, ss, dst.Row(0, y, w));
            Gather(s, sc[2].Offset, ss, dst.Row(1, y, w));
            Gather(s, sc[0].Offset, ss, dst.Row(2, y, w));
            if (dst.PlaneCount <= 3) continue;
            if (ao >= 0) Gather(s, ao, ss, dst.Row(3, y, w)); else dst.Row(3, y, w).Fill(255);
        }

        static void Gather(ReadOnlySpan<byte> s, int off, int step, Span<byte> d)
        {
            if (step == 4) { Pixels.Gather8(s, off, 4, d, d.Length); return; }
            int i = 0;
            if (Ssse3.IsSupported)
            {
                Span<byte> t = stackalloc byte[48];
                t.Fill(0x80);
                for (int k = 0; k < 16; k++) { int p = 3 * k + off; t[(p >> 4) * 16 + k] = (byte)(p & 15); }
                Vector128<byte> m0 = Vector128.Create<byte>(t[..16]), m1 = Vector128.Create<byte>(t.Slice(16, 16)), m2 = Vector128.Create<byte>(t.Slice(32, 16));
                for (; i <= d.Length - 16; i += 16)
                {
                    var x = s.Slice(3 * i, 48);
                    (Ssse3.Shuffle(Vector128.Create(x), m0) | Ssse3.Shuffle(Vector128.Create(x.Slice(16)), m1) | Ssse3.Shuffle(Vector128.Create(x.Slice(32)), m2)).CopyTo(d.Slice(i));
                }
            }
            for (; i < d.Length; i++) d[i] = s[3 * i + off];
        }
    }

    /// <summary>Rgb16ToPlanarRgb16Wrapper: 48/64-bit and 30-bit packed to 9..16-bit planar.</summary>
    private void Packed16ToPlanar(Frame src, Frame dst)
    {
        var sc = _s.Desc.Comp;
        int bpc = _d.Depth, ds = _d.Desc.Comp[0].Shift, ss = sc[0].Step, r0 = _s.Fmt == X2rgb10le ? 20 : 0;
        bool x2 = IsX2(_s.Fmt), alpha = dst.PlaneCount > 3, sbe = _s.BE, dbe = _d.BE;
        ReadOnlySpan<int> plane = [2, 0, 1, 3];
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, _w * ss);
            for (int k = 0; k < (alpha ? 4 : 3); k++)
            {
                var d = dst.Row(plane[k], y, 2 * _w);
                if (x2)
                {
                    if (k == 3) { for (int q = 0; q < _w; q++) Wr(d, 2 * q, ((1 << bpc) - 1) << ds, dbe); continue; }
                    int sh = k == 0 ? r0 : k == 1 ? 10 : 20 - r0;
                    int i = 0;
                    for (; i <= _w - 8; i += 8)
                    {
                        var v = Vector256.Create(s.Slice(4 * i, 32)).AsInt32() >>> sh & Vector256.Create(0x3ff);
                        StoreWords8(d, i, (v << bpc - 10 | v >>> 20 - bpc) << ds, dbe);
                    }
                    for (; i < _w; i++)
                    {
                        int v = (int)(BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * i)..]) >> sh) & 0x3ff;
                        Wr(d, 2 * i, (v << (bpc - 10) | v >> (20 - bpc)) << ds, dbe);
                    }
                    continue;
                }
                if (k == 3 && ss == 6) { for (int i = 0; i < _w; i++) Wr(d, 2 * i, 0xffff >> (16 - bpc), dbe); continue; }
                int off = k == 3 ? 6 : sc[k].Offset;
                int x = 0;
                if (ss == 6)
                    for (var o = s[off..]; x <= _w - 8 && 6 * x + 48 <= o.Length; x += 8) StoreWords8(d, x, Pixels.EveryThirdWord(o.Slice(6 * x, 48), sbe) >>> 16 - bpc, dbe);
                else
                    for (; x <= _w - 8; x += 8)
                    {
                        Vector256<ulong> low = Vector256.Create(0xffffUL), p = Vector256.Create(s.Slice(8 * x, 32)).AsUInt64() >>> 8 * off & low, q = Vector256.Create(s.Slice(8 * x + 32, 32)).AsUInt64() >>> 8 * off & low;
                        var v = Vector256.Narrow(p, q);
                        if (sbe) v = v << 8 & Vector256.Create(0xffffu) | v >>> 8;
                        StoreWords8(d, x, (v >>> 16 - bpc).AsInt32(), dbe);
                    }
                for (int i = x; i < _w; i++) Wr(d, 2 * i, Rd(s, i * ss + off, sbe) >> (16 - bpc), dbe);
            }
        }
    }

    /// <summary>planarRgb16ToRgb16Wrapper.</summary>
    private void PlanarToPacked16(Frame src, Frame dst)
    {
        var dc = _d.Desc.Comp;
        int bpp = _s.Depth, shift = _s.Desc.Comp[0].Shift, ds = dc[0].Step, r0 = _d.Fmt == X2rgb10le ? 20 : 0;
        bool sbe = _s.BE, dbe = _d.BE;
        int up = 16 - bpp, dn = (bpp - 8) * 2;
        for (int y = 0; y < _h; y++)
        {
            var g = src.Row(0, y, 2 * _w);
            var b = src.Row(1, y, 2 * _w);
            var r = src.Row(2, y, 2 * _w);
            var d = dst.Row(0, y, _w * ds);
            if (IsX2(_d.Fmt))
            {
                int sh = bpp + shift - 10, i = 0;
                Vector256<int> two = Vector256.Create(3 << 30);
                for (; i <= _w - 8; i += 8)
                {
                    Vector256<int> R = Words8(r, i, sbe) >>> sh, G = Words8(g, i, sbe) >>> sh, B = Words8(b, i, sbe) >>> sh;
                    (two + (R << r0) + (G << 10) + (B << 20 - r0)).AsByte().CopyTo(d.Slice(4 * i, 32));
                }
                for (; i < _w; i++)
                    BinaryPrimitives.WriteUInt32LittleEndian(d[(4 * i)..], (3u << 30) + ((uint)(Rd(r, 2 * i, sbe) >> sh) << r0) +
                        ((uint)(Rd(g, 2 * i, sbe) >> sh) << 10) + ((uint)(Rd(b, 2 * i, sbe) >> sh) << (20 - r0)));
                continue;
            }
            var a = ds == 8 && src.PlaneCount > 3 ? src.Row(3, y, 2 * _w) : default;
            int x = 0;
            bool first = dc[0].Offset == 0;
            for (; x <= _w - 8 && x * ds + (ds == 6 ? 52 : 64) <= d.Length; x += 8)
            {
                Vector256<int> R = Deepen(r), G = Deepen(g), B = Deepen(b), A = a.IsEmpty ? Vector256.Create(0xffff) : Deepen(a);
                Vector256<uint> low = (first ? R : B).AsUInt32() | (G << 16).AsUInt32(), high = (first ? B : R).AsUInt32() | (A << 16).AsUInt32();
                Vector256<ulong> p = Vector256.WidenLower(low) | Vector256.WidenLower(high) << 32, q = Vector256.WidenUpper(low) | Vector256.WidenUpper(high) << 32;
                if (dbe) (p, q) = (p << 8 & Vector256.Create(0xff00ff00ff00ff00) | p >>> 8 & Vector256.Create(0x00ff00ff00ff00ffUL), q << 8 & Vector256.Create(0xff00ff00ff00ff00) | q >>> 8 & Vector256.Create(0x00ff00ff00ff00ffUL));
                var o = d.Slice(x * ds, ds == 6 ? 52 : 64);
                if (ds == 8)
                {
                    p.AsByte().CopyTo(o);
                    q.AsByte().CopyTo(o[32..]);
                    continue;
                }
                // two pixels at a time; the next ones replace the last four bytes
                var pick = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 8, 9, 10, 11, 12, 13, 255, 255, 255, 255);
                Vector128.Shuffle(p.GetLower().AsByte(), pick).CopyTo(o);
                Vector128.Shuffle(p.GetUpper().AsByte(), pick).CopyTo(o[12..]);
                Vector128.Shuffle(q.GetLower().AsByte(), pick).CopyTo(o[24..]);
                Vector128.Shuffle(q.GetUpper().AsByte(), pick).CopyTo(o[36..]);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            Vector256<int> Deepen(ReadOnlySpan<byte> s)
            {
                var v = Words8(s, x, sbe);
                return (v << up | v >>> dn) & Vector256.Create(0xffff);
            }

            for (int i = x; i < _w; i++)
            {
                int R = Rd(r, 2 * i, sbe), G = Rd(g, 2 * i, sbe), B = Rd(b, 2 * i, sbe);
                Wr(d, i * ds + dc[0].Offset, R << up | R >> dn, dbe);
                Wr(d, i * ds + dc[1].Offset, G << up | G >> dn, dbe);
                Wr(d, i * ds + dc[2].Offset, B << up | B >> dn, dbe);
            }
            if (ds != 8) continue;
            for (int i = x; i < _w; i++)
            {
                int A = a.IsEmpty ? 0xffff : Rd(a, 2 * i, sbe);
                Wr(d, 8 * i + 6, a.IsEmpty ? A : A << up | A >> dn, dbe);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreWords8(Span<byte> d, int i, Vector256<int> v, bool be) => StoreWords8(d, i, Vector128.Narrow(v.GetLower().AsUInt32(), v.GetUpper().AsUInt32()), be);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreWords8(Span<byte> d, int i, Vector128<ushort> v, bool be) => (be ? v << 8 | v >>> 8 : v).AsByte().CopyTo(d.Slice(2 * i, 16));

    /// <summary>Eight words as integers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Words8(ReadOnlySpan<byte> s, int i, bool be)
    {
        var v = Vector128.Create(s.Slice(2 * i, 16)).AsUInt16();
        if (be) v = v << 8 | v >>> 8;
        return Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt32();
    }

    private void PalToRgb(Frame src, Frame dst)
    {
        Span<byte> t = stackalloc byte[1024]; // r, g, b, a per entry
        var pal = _s.Fmt == Pal8 ? src.Data(1) : default;
        for (int i = 0; i < 256; i++)
        {
            Palette.Entry(_s.Fmt, pal, i, out int r, out int g, out int b, out int a);
            (t[4 * i], t[4 * i + 1], t[4 * i + 2], t[4 * i + 3]) = ((byte)r, (byte)g, (byte)b, (byte)a);
        }
        if (_d.IsPlanar)
        {
            for (int y = 0; y < _h; y++)
            {
                var s = src.Row(0, y, _w);
                for (int p = 0; p < dst.PlaneCount; p++)
                {
                    int c = p switch { 0 => 1, 1 => 2, 2 => 0, _ => 3 };
                    var d = dst.Row(p, y, _w);
                    for (int i = 0; i < d.Length; i++) d[i] = t[4 * s[i] + c];
                }
            }
            return;
        }
        var dc = _d.Desc.Comp;
        int ds = dc[0].Step, ro = dc[0].Offset, go = dc[1].Offset, bo = dc[2].Offset, ao = 6 - ro - go - bo;
        Span<uint> packed = stackalloc uint[256];
        for (int i = 0; i < 256; i++)
        {
            packed[i] = (uint)t[4 * i] << 8 * ro | (uint)t[4 * i + 1] << 8 * go | (uint)t[4 * i + 2] << 8 * bo;
            if (ds == 4) packed[i] |= (uint)t[4 * i + 3] << 8 * ao;
        }
        for (int y = 0; y < _h; y++)
        {
            var s = src.Row(0, y, _w);
            var d = dst.Row(0, y, _w * ds);
            if (ds == 4) for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(d[(4 * i)..], packed[s[i]]);
            else
            {
                // four bytes at a time, of which the next pixel replaces the last one
                int i = 0;
                for (; i < s.Length - 1; i++) BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(3 * i, 4), packed[s[i]]);
                for (; i < s.Length; i++) (d[3 * i + ro], d[3 * i + go], d[3 * i + bo]) = (t[4 * s[i]], t[4 * s[i] + 1], t[4 * s[i] + 2]);
            }
        }
    }

    // ----- plain copies -----

    private void Bswap16(Frame src, Frame dst)
    {
        for (int p = 0; p < dst.PlaneCount; p++)
        {
            int bytes = _d.Desc.LineSize(p, _w), h = _d.Desc.PlaneHeight(p, _h);
            for (int y = 0; y < h; y++) Pixels.Swap16(src.Row(p, y, bytes), dst.Row(p, y, bytes), bytes);
        }
    }

    private void PackedCopy(Frame src, Frame dst)
    {
        Copy(src, 0, dst, 0, _s.Desc.LineSize(0, _w), _h);
        if (_s.Fmt == Pal8 && dst.PlaneCount > 1) src.Data(1)[..1024].CopyTo(dst.Data(1));
    }

    private void PlanarCopy(Frame src, Frame dst)
    {
        var sd = _s.Desc;
        var dd = _d.Desc;
        for (int p = 0; p < dst.PlaneCount; p++)
        {
            bool chroma = p is 1 or 2;
            int length = chroma ? MathUtil.CeilRShift(_w, _chrHSub) : _w, height = chroma ? MathUtil.CeilRShift(_h, _chrVSub) : _h;
            bool shiftOnly = chroma || (!_srcRange && p == 0);
            if (p == 1 && _d.IsSemiPlanar) length *= 2;
            if (p == 1 && dd.NbComponents < 3) continue;
            if (p >= src.PlaneCount || (p == 1 && sd.NbComponents < 3) || (p == 3 && sd.NbComponents <= 3))
            {
                if (_d.Is16 || _d.IsN) Fill16(dst, p, length, height, p == 3, dd.Comp[p].Depth);
                else Fill8(dst, p, length, height, p == 3 ? (byte)255 : (byte)128);
                continue;
            }
            if (_s.IsN || _d.IsN || _s.Is16 != _d.Is16)
            {
                int cs = Math.Min(p, sd.NbComponents - 1), cd = Math.Min(p, dd.NbComponents - 1);
                int sDepth = sd.Comp[cs].Depth, dDepth = dd.Comp[cd].Depth, sShift = sd.Comp[cs].Shift, dShift = dd.Comp[cd].Shift;
                for (int y = 0; y < height; y++)
                {
                    var s = Row(src, p, y);
                    var d = Row(dst, p, y);
                    if (sDepth == 8) Up8(s, d, length, dDepth, dShift, shiftOnly, _d.BE);
                    else if (dDepth != 8 && sDepth <= dDepth) Up16(s, d, length, sDepth, dDepth, sShift, dShift, shiftOnly, _s.BE, _d.BE);
                    else Down(s, d, length, sDepth, dDepth, sShift, dShift, shiftOnly, _s.BE, _d.BE, _dither == SwsDither.None, y);
                }
                continue;
            }
            int bytes = _s.Is16 ? 2 * length : _s.IsFloat ? sd.Comp[0].Step * length : length;
            if (_s.BE != _d.BE)
            {
                for (int y = 0; y < height; y++)
                    if (_s.IsFloat && sd.Comp[0].Depth == 32) Pixels.Swap32(src.Row(p, y, bytes), dst.Row(p, y, bytes), bytes);
                    else Pixels.Swap16(src.Row(p, y, bytes), dst.Row(p, y, bytes), bytes);
            }
            else Copy(src, p, dst, p, bytes, height);
        }
    }

    private static void Up8(ReadOnlySpan<byte> s, Span<byte> d, int n, int depth, int dShift, bool shiftOnly, bool be)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i <= n - 16; i += 16)
            {
                var v = Avx2.ConvertToVector256Int16(Vector128.Create(s.Slice(i, 16))).AsUInt16();
                var x = v << (depth - 8);
                if (!shiftOnly) x |= v >>> (16 - depth);
                var r = (x << dShift).AsByte();
                if (be) r = Avx2.Shuffle(r, Pixels.Swap16Mask256);
                r.CopyTo(d.Slice(2 * i));
            }
        }
        for (; i < n; i++)
        {
            int v = s[i] << (depth - 8);
            if (!shiftOnly) v |= s[i] >> (16 - depth);
            Wr(d, 2 * i, v << dShift, be);
        }
    }

    private static void Up16(ReadOnlySpan<byte> s, Span<byte> d, int n, int sDepth, int dDepth, int sShift, int dShift, bool shiftOnly, bool sbe, bool dbe)
    {
        int shift = dDepth - sDepth, i = 0;
        if (Avx2.IsSupported && 2 * sDepth >= dDepth)
        {
            var swap = Pixels.Swap16Mask256;
            for (; i <= n - 16; i += 16)
            {
                var b = Vector256.Create(s.Slice(2 * i, 32));
                if (sbe) b = Avx2.Shuffle(b, swap);
                var v = b.AsUInt16() >>> sShift;
                var x = v << shift;
                if (!shiftOnly && 2 * sDepth - dDepth < 16) x |= v >>> (2 * sDepth - dDepth);
                var r = (x << dShift).AsByte();
                if (dbe) r = Avx2.Shuffle(r, swap);
                r.CopyTo(d.Slice(2 * i));
            }
        }
        for (; i < n; i++)
        {
            int v = Rd(s, 2 * i, sbe) >> sShift, x = v << shift;
            if (!shiftOnly) x |= v >> (2 * sDepth - dDepth);
            Wr(d, 2 * i, x << dShift, dbe);
        }
    }

    /// <summary>DITHER_COPY, including the reduced shifts of its scalar tail.</summary>
    private static void Down(ReadOnlySpan<byte> s, Span<byte> d, int n, int sDepth, int dDepth, int sShift, int dShift, bool shiftOnly, bool sbe, bool dbe, bool none, int row)
    {
        int shift = sDepth - dDepth, main = n & ~7, i = 0;
        Span<byte> dith = stackalloc byte[8];
        if (none) dith.Fill((byte)Math.Min(1 << (shift - 1), 255)); else Tables.CopyDithers.Slice((shift - 1) * 64 + (row & 7) * 8, 8).CopyTo(dith);
        bool first = none || shiftOnly;
        if (Avx2.IsSupported)
        {
            var swap = Pixels.Swap16Mask256;
            var d8 = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(dith)).AsByte();
            var vd = Avx2.ConvertToVector256Int16(d8).AsUInt16();
            for (; i <= main - 16; i += 16)
            {
                var b = Vector256.Create(s.Slice(2 * i, 32));
                if (sbe) b = Avx2.Shuffle(b, swap);
                var v = b.AsUInt16() >>> sShift;
                Vector256<ushort> r;
                if (first)
                {
                    if (sDepth == 16)
                    {
                        // (v + d) >> shift without losing the carry: average style split
                        var sum = v + vd;
                        var carry = Vector256.LessThan(sum, v) & Vector256.Create((ushort)(1 << (16 - shift)));
                        r = (sum >>> shift) | carry;
                    }
                    else r = (v + vd) >>> shift;
                    r -= r >>> dDepth;
                }
                else r = (v - (v >>> dDepth) + vd) >>> shift;
                if (dDepth == 8)
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(r.AsInt16(), r.AsInt16()).AsInt64(), 0xD8).AsByte().GetLower().CopyTo(d.Slice(i));
                else
                {
                    var o = (r << dShift).AsByte();
                    if (dbe) o = Avx2.Shuffle(o, swap);
                    o.CopyTo(d.Slice(2 * i));
                }
            }
        }
        for (; i < n; i++)
        {
            bool tail = i >= main;
            int v = Rd(s, 2 * i, sbe), t;
            if (!tail) v >>= sShift;
            if (first)
            {
                t = (v + (none ? 1 << (shift - 1) : dith[i & 7])) >> shift;
                t = (t - (t >> dDepth)) << dShift;
            }
            else
            {
                t = (v - (v >> dDepth) + dith[i & 7]) >> shift;
                if (!tail) t <<= dShift;
            }
            if (dDepth == 8) d[i] = (byte)t; else Wr(d, 2 * i, t, dbe);
        }
    }
}
