// The packed and planar-RGB writers of libswscale/output.c. Vertical filtering produces integer component rows
// (Vertical.Sum) with the rounding constants of the matching C template; the writers below only do per-pixel work.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.SwScale;

internal sealed class PackedOutput
{
    private enum Kind { Lut, Full8, Rgb64, Rgb64Full, GbrpN, Gbrp16, Mono, Yuv422, Ya8, Ya16, Ayuv8, Vyu444, Ayuv64, V30, Xv36, Y21x, Y216 }

    private readonly FmtInfo _f;
    private readonly bool _be;
    private readonly byte[] _words = []; // float formats: the row as 16-bit samples
    private readonly Kind _kind;
    private readonly int _w, _cw;
    private readonly SwsDither _dither;
    private readonly bool _alpha;
    private readonly Yuv2Rgb? _c;
    private readonly int[] _y, _u, _v, _a;
    private readonly int[][] _err = new int[3][];
    private readonly int _ro, _go, _bo, _ao, _step; // byte offsets for 8-bit packed output, sample offsets for 16-bit

    /// <summary>True when no chroma lines are needed.</summary>
    public bool LumaOnly => _kind is Kind.Mono or Kind.Ya8 or Kind.Ya16;

    /// <summary>Uses the dither arrangement of yuv2rgb.c instead of the one of output.c.</summary>
    public bool Unscaled { get; init; }

    public PackedOutput(FmtInfo f, int w, bool fullChroma, SwsDither dither, bool needAlpha, Yuv2Rgb? coeffs)
    {
        _f = f;
        _w = w;
        _be = f.BE && !f.IsFloat;
        if (f.IsFloat) _words = new byte[2 * f.Desc.Comp.Length * (w + Vertical.Pad)];
        _dither = dither;
        _alpha = needAlpha;
        _c = coeffs;
        var fmt = f.Fmt;
        _kind = fmt switch
        {
            Monow or Monob => Kind.Mono,
            Yuyv422 or Yvyu422 or Uyvy422 => Kind.Yuv422,
            Ya8 => Kind.Ya8,
            Ya16le or Ya16be or Yaf32le or Yaf32be => Kind.Ya16,
            Ayuv or Vuya or Vuyx or Uyva => Kind.Ayuv8,
            Vyu444 => Kind.Vyu444,
            Ayuv64le or Ayuv64be or Xv48le or Xv48be => Kind.Ayuv64,
            Xv30le or V30xle => Kind.V30,
            Xv36le or Xv36be => Kind.Xv36,
            Y210le or Y212le => Kind.Y21x,
            Y216le => Kind.Y216,
            Rgb48le or Rgb48be or Bgr48le or Bgr48be or Rgba64le or Rgba64be or Bgra64le or Bgra64be
                or Rgbf32le or Rgbf32be or Rgbaf32le or Rgbaf32be => fullChroma ? Kind.Rgb64Full : Kind.Rgb64,
            _ when f.IsPlanarRgb => f.Depth >= 16 ? Kind.Gbrp16 : Kind.GbrpN,
            _ when f.IsPackedRgb => fullChroma ? Kind.Full8 : Kind.Lut,
            _ => throw SharpFFException.NotSupported($"{f.Desc.Name} as scaler output"),
        };
        _cw = _kind is Kind.Lut or Kind.Rgb64 or Kind.Yuv422 or Kind.Y21x or Kind.Y216 ? (w + 1) >> 1 : w;
        _y = new int[w + Vertical.Pad];
        _u = new int[w + Vertical.Pad];
        _v = new int[w + Vertical.Pad];
        _a = new int[w + Vertical.Pad];
        for (int i = 0; i < 3; i++) _err[i] = new int[w + 4];
        var c = f.Desc.Comp;
        if (c.Length >= 3)
        {
            int unit = _kind is Kind.Rgb64 or Kind.Rgb64Full or Kind.Ayuv64 or Kind.Xv36 or Kind.Y21x or Kind.Y216 ? 2 : 1;
            if (f.IsFloat) unit = 4;
            _step = c[0].Step / unit;
            (_ro, _go, _bo) = (c[0].Offset / unit, c[1].Offset / unit, c[2].Offset / unit);
            _ao = c.Length > 3 ? c[3].Offset / unit : -1;
            if (fmt is Xv36le or Xv36be or Xv48le or Xv48be or Vuyx) _ao = 3;
        }
    }

    public void ResetErrors()
    {
        foreach (var e in _err) Array.Clear(e);
    }

    /// <summary>Writes one output row; alpha lines are only valid when the scaler needs alpha.</summary>
    public void Write(Frame dst, int y, VLines lum, VLines cu, VLines cv, VLines alp)
    {
        int mode = 0, uvalpha = 0; // 0 = X, 1 = packed1, 2 = packed2
        bool has12 = _kind is Kind.Lut or Kind.Full8 or Kind.Rgb64 or Kind.Rgb64Full or Kind.Mono or Kind.Yuv422 or Kind.Ya8 or Kind.Ya16 or Kind.Ayuv8 or Kind.Vyu444;
        if (has12)
        {
            var cc = cu.Coefs;
            bool blend = cu.Count == 2 && (ushort)cc[0] + (ushort)cc[1] == 4096;
            if (lum.Count == 1 && cu.Count == 1) mode = 1;
            else if (lum.Count == 1 && blend) (mode, uvalpha) = (1, cc[1]);
            else if (lum.Count == 2 && blend && (ushort)lum.Coefs[0] + (ushort)lum.Coefs[1] == 4096) mode = 2;
        }
        int w = _w, cw = _cw;
        const int Round = 1 << 18;
        var row = dst.Row(0, y);
        ReadOnlySpan<short> half = [2048, 2048];
        ReadOnlySpan<short> single = [4096];
        if (mode == 1 && (_kind is Kind.Yuv422 or Kind.Ayuv8 or Kind.Vyu444))
        {
            if (uvalpha >= 2048)
            {
                cu = new VLines(cu.S15, cu.S19, cu.Offs, half);
                cv = new VLines(cv.S15, cv.S19, cv.Offs, half);
            }
            else
            {
                cu = new VLines(cu.S15, cu.S19, cu.Offs[..1], single);
                cv = new VLines(cv.S15, cv.S19, cv.Offs[..1], single);
            }
        }
        switch (_kind)
        {
            case Kind.Lut:
            {
                int b = mode == 2 ? 0 : Round;
                Vertical.Sum(lum, _y, w + 1, b, 19);
                Vertical.Sum(cu, _u, cw, b, 19);
                Vertical.Sum(cv, _v, cw, b, 19);
                if (_alpha)
                {
                    if (mode == 1 && uvalpha == 0 && !Unscaled)
                    {
                        var s = alp.S15.Slice(alp.Offs[0], w);
                        for (int i = 0; i < s.Length; i++) _a[i] = MathUtil.ClipUInt8((s[i] * 255 + 16384) >> 15);
                    }
                    else
                    {
                        Vertical.Sum(alp, _a, w, b, 19);
                        for (int i = 0; i < w; i++) _a[i] = MathUtil.ClipUInt8(_a[i]);
                    }
                }
                WriteLut(row, y);
                break;
            }
            case Kind.Full8:
            {
                int b = mode == 2 || (mode == 1 && uvalpha != 0) ? 0 : 1 << 9;
                Vertical.Sum(lum, _y, w, mode == 2 ? 0 : 1 << 9, 10);
                Vertical.Sum(cu, _u, w, b - (128 << 19), 10);
                Vertical.Sum(cv, _v, w, b - (128 << 19), 10);
                if (_alpha) Vertical.Sum(alp, _a, w, Round, 19);
                WriteFull(row, y);
                break;
            }
            case Kind.Gbrp16 when _f.IsFloat:
                WriteGbrpFloat(dst, y, lum, cu, cv, alp);
                break;
            case Kind.Rgb64 or Kind.Rgb64Full or Kind.Gbrp16:
                Vertical.Sum(lum, _y, w, -0x40000000, 14, 0x10000);
                Vertical.Sum(cu, _u, cw, -(128 << 23), 14);
                Vertical.Sum(cv, _v, cw, -(128 << 23), 14);
                if (_alpha) Vertical.Sum(alp, _a, w, -0x40000000, 1, 0x20002000);
                if (_kind == Kind.Rgb64Full && mode == 1 && uvalpha != 0)
                {
                    // yuv2rgba64_full_1_c shifts unsigned sums here: negative chroma gets too large by 1 << 18
                    for (int i = 0; i < w; i++) (_u[i], _v[i]) = (_u[i] & 0x3FFFF, _v[i] & 0x3FFFF);
                }
                if (_kind == Kind.Gbrp16) WriteGbrp16(dst, y);
                else if (_f.IsFloat)
                {
                    WriteRgb64(_words);
                    FloatRows.ToSingle(_words, row, _step * w, _f.BE);
                }
                else WriteRgb64(row);
                break;
            case Kind.GbrpN:
                Vertical.Sum(lum, _y, w, 1 << 9, 10);
                Vertical.Sum(cu, _u, w, (1 << 9) - (128 << 19), 10);
                Vertical.Sum(cv, _v, w, (1 << 9) - (128 << 19), 10);
                if (_alpha) Vertical.Sum(alp, _a, w, 1 << (26 - _f.Depth), 0);
                WriteGbrpN(dst, y);
                break;
            case Kind.Mono:
                Vertical.Sum(lum, _y, w + 7, mode == 2 ? 0 : Round, 19);
                WriteMono(row, y, mode);
                break;
            case Kind.Yuv422:
            {
                int b = mode == 2 ? 0 : Round;
                Vertical.Sum(lum, _y, w + 1, b, 19);
                Vertical.Sum(cu, _u, cw, b, 19);
                Vertical.Sum(cv, _v, cw, b, 19);
                Write422(row);
                break;
            }
            case Kind.Ya8:
            {
                int b = mode == 2 ? 0 : Round;
                Vertical.Sum(lum, _y, w, b, 19);
                if (_alpha) Vertical.Sum(alp, _a, w, b, 19); else _a.AsSpan().Fill(255);
                for (int i = 0; i < w; i++)
                {
                    row[2 * i] = MathUtil.ClipUInt8(_y[i]);
                    row[2 * i + 1] = MathUtil.ClipUInt8(_a[i]);
                }
                break;
            }
            case Kind.Ya16:
                Vertical.Sum(lum, _y, w, -0x40000000, 15, 0x8000 + (mode == 0 ? 8 : 0));
                if (_alpha) Vertical.Sum(alp, _a, w, -0x40000000 + (mode == 0 ? 1 << 14 : 0), 15, 0x8000); else _a.AsSpan().Fill(65535);
                if (Avx2.IsSupported)
                {
                    WriteYa16(row);
                    break;
                }
                var ya = _f.IsFloat ? _words : row;
                for (int i = 0; i < w; i++)
                {
                    Put16(ya, 2 * i, MathUtil.ClipUInt16(_y[i]));
                    Put16(ya, 2 * i + 1, MathUtil.ClipUInt16(_a[i]));
                }
                if (_f.IsFloat) FloatRows.ToSingle(_words, row, 2 * w, _f.BE);
                break;
            case Kind.Ayuv8 or Kind.Vyu444:
            {
                int b = mode == 2 ? 0 : Round;
                Vertical.Sum(lum, _y, w, b, 19);
                Vertical.Sum(cu, _u, w, b, 19);
                Vertical.Sum(cv, _v, w, b, 19);
                if (_alpha) Vertical.Sum(alp, _a, w, b, 19); else _a.AsSpan().Fill(255);
                int yo = _ro, uo = _go, vo = _bo, ao = _kind == Kind.Vyu444 ? -1 : _ao, st = _step;
                for (int i = 0, p = 0; i < w; i++, p += st)
                {
                    row[p + yo] = MathUtil.ClipUInt8(_y[i]);
                    row[p + uo] = MathUtil.ClipUInt8(_u[i]);
                    row[p + vo] = MathUtil.ClipUInt8(_v[i]);
                    if (ao >= 0) row[p + ao] = MathUtil.ClipUInt8(_a[i]);
                }
                break;
            }
            case Kind.Ayuv64:
            {
                const int B = (1 << 14) - 0x40000000;
                Vertical.Sum(lum, _y, w, B, 15);
                Vertical.Sum(cu, _u, w, B, 15);
                Vertical.Sum(cv, _v, w, B, 15);
                if (_alpha) Vertical.Sum(alp, _a, w, B, 15); else _a.AsSpan().Fill(32767);
                for (int i = 0; i < w; i++)
                {
                    Put16(row, 4 * i + _ro, 0x8000 + MathUtil.ClipInt16(_y[i]));
                    Put16(row, 4 * i + _go, 0x8000 + MathUtil.ClipInt16(_u[i]));
                    Put16(row, 4 * i + _bo, 0x8000 + MathUtil.ClipInt16(_v[i]));
                    Put16(row, 4 * i + _ao, 0x8000 + MathUtil.ClipInt16(_a[i]));
                }
                break;
            }
            case Kind.Y216:
            {
                const int B = (1 << 14) - 0x40000000;
                Vertical.Sum(lum, _y, w + 1, B, 15);
                Vertical.Sum(cu, _u, cw, B, 15);
                Vertical.Sum(cv, _v, cw, B, 15);
                for (int i = 0; i < cw; i++)
                {
                    Put16(row, 4 * i, 0x8000 + MathUtil.ClipInt16(_y[2 * i]));
                    Put16(row, 4 * i + 1, 0x8000 + MathUtil.ClipInt16(_u[i]));
                    Put16(row, 4 * i + 2, 0x8000 + MathUtil.ClipInt16(_y[2 * i + 1]));
                    Put16(row, 4 * i + 3, 0x8000 + MathUtil.ClipInt16(_v[i]));
                }
                break;
            }
            case Kind.V30:
            {
                Vertical.Sum(lum, _y, w, 1 << 16, 17);
                Vertical.Sum(cu, _u, w, 1 << 16, 17);
                Vertical.Sum(cv, _v, w, 1 << 16, 17);
                int sh = _f.Fmt == V30xle ? 2 : 0;
                uint a = sh != 0 ? 3u : 3u << 30;
                for (int i = 0; i < w; i++)
                    BinaryPrimitives.WriteUInt32LittleEndian(row[(4 * i)..], (uint)Math.Clamp(_u[i], 0, 1023) << sh |
                        (uint)Math.Clamp(_y[i], 0, 1023) << (sh + 10) | (uint)Math.Clamp(_v[i], 0, 1023) << (sh + 20) | a);
                break;
            }
            case Kind.Xv36:
                Vertical.Sum(lum, _y, w, 1 << 14, 15);
                Vertical.Sum(cu, _u, w, 1 << 14, 15);
                Vertical.Sum(cv, _v, w, 1 << 14, 15);
                for (int i = 0; i < w; i++)
                {
                    Put16(row, 4 * i + 1, Math.Clamp(_y[i], 0, 4095) << 4);
                    Put16(row, 4 * i, Math.Clamp(_u[i], 0, 4095) << 4);
                    Put16(row, 4 * i + 2, Math.Clamp(_v[i], 0, 4095) << 4);
                    Put16(row, 4 * i + 3, 4095 << 4);
                }
                break;
            case Kind.Y21x:
            {
                int sh = 27 - _f.Depth, os = 16 - _f.Depth, max = (1 << _f.Depth) - 1;
                Vertical.Sum(lum, _y, w + 1, 1 << (sh - 1), sh);
                Vertical.Sum(cu, _u, cw, 1 << (sh - 1), sh);
                Vertical.Sum(cv, _v, cw, 1 << (sh - 1), sh);
                for (int i = 0; i < cw; i++)
                {
                    Put16(row, 4 * i, Math.Clamp(_y[2 * i], 0, max) << os);
                    Put16(row, 4 * i + 1, Math.Clamp(_u[i], 0, max) << os);
                    Put16(row, 4 * i + 2, Math.Clamp(_y[2 * i + 1], 0, max) << os);
                    Put16(row, 4 * i + 3, Math.Clamp(_v[i], 0, max) << os);
                }
                break;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Put16(Span<byte> d, int index, int v)
    {
        if (_be) BinaryPrimitives.WriteUInt16BigEndian(d[(2 * index)..], (ushort)v);
        else BinaryPrimitives.WriteUInt16LittleEndian(d[(2 * index)..], (ushort)v);
    }

    private void Write422(Span<byte> row)
    {
        int cw = _cw;
        int yo = _f.Desc.Comp[0].Offset, uo = _f.Desc.Comp[1].Offset, vo = _f.Desc.Comp[2].Offset, i = 0;
        ReadOnlySpan<int> ys = _y, us = _u, vs = _v;
        if (Avx2.IsSupported)
        {
            for (; i <= cw - 16; i += 16)
            {
                var y = PackBytes(ys.Slice(2 * i, 32));
                var u = PackBytes16(us.Slice(i, 16));
                var v = PackBytes16(vs.Slice(i, 16));
                var c = uo < vo ? Vector256.Create(Sse2.UnpackLow(u, v), Sse2.UnpackHigh(u, v)) : Vector256.Create(Sse2.UnpackLow(v, u), Sse2.UnpackHigh(v, u));
                var a = yo == 0 ? y : c;
                var b = yo == 0 ? c : y;
                var lo = Avx2.UnpackLow(a, b);
                var hi = Avx2.UnpackHigh(a, b);
                Avx2.Permute2x128(lo, hi, 0x20).CopyTo(row.Slice(4 * i));
                Avx2.Permute2x128(lo, hi, 0x31).CopyTo(row.Slice(4 * i + 32));
            }
        }
        for (; i < cw; i++)
        {
            row[4 * i + yo] = MathUtil.ClipUInt8(ys[2 * i]);
            row[4 * i + yo + 2] = MathUtil.ClipUInt8(ys[2 * i + 1]);
            row[4 * i + uo] = MathUtil.ClipUInt8(us[i]);
            row[4 * i + vo] = MathUtil.ClipUInt8(vs[i]);
        }
    }

    private static Vector256<byte> PackBytes(ReadOnlySpan<int> s)
    {
        var a = Avx2.PackSignedSaturate(Vector256.Create(s), Vector256.Create(s.Slice(8)));
        var b = Avx2.PackSignedSaturate(Vector256.Create(s.Slice(16)), Vector256.Create(s.Slice(24)));
        return Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(a, b).AsInt32(), Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7)).AsByte();
    }

    private static Vector128<byte> PackBytes16(ReadOnlySpan<int> s)
    {
        var a = Avx2.Permute4x64(Avx2.PackSignedSaturate(Vector256.Create(s), Vector256.Create(s.Slice(8))).AsInt64(), 0xD8).AsInt16();
        return Sse2.PackUnsignedSaturate(a.GetLower(), a.GetUpper());
    }

    private void WriteMono(Span<byte> row, int y, int mode)
    {
        int w = _w, d = 0, i = 0;
        uint acc = 0;
        byte inv = (byte)(_f.Fmt == Monow ? 0xff : 0);
        if (_dither == SwsDither.ErrorDiffusion)
        {
            var e = _err[0];
            int err = 0;
            for (; i < w; i += 2)
            {
                int y1 = _y[i], y2 = _y[i + 1];
                if (mode == 0) (y1, y2) = (MathUtil.ClipUInt8(y1), MathUtil.ClipUInt8(y2));
                y1 += (7 * err + e[i] + 5 * e[i + 1] + 3 * e[i + 2] + 8 - 256) >> 4;
                e[i] = err;
                acc = 2 * acc + (y1 >= 128 ? 1u : 0);
                y1 -= 220 * (int)(acc & 1);
                err = y2 + ((7 * y1 + e[i + 1] + 5 * e[i + 2] + 3 * e[i + 3] + 8 - 256) >> 4);
                e[i + 1] = y1;
                acc = 2 * acc + (err >= 128 ? 1u : 0);
                err -= 220 * (int)(acc & 1);
                if ((i & 7) == 6) row[d++] = (byte)(acc ^ inv);
            }
            e[i] = err;
            if ((i & 6) != 0) row[d] = (byte)((mode == 0 ? acc : acc << (8 - (i & 7))) ^ inv);
            return;
        }
        var dt = Tables.Dither8x8_220.Slice((y & 7) * 8, 8);
        if (mode == 0)
        {
            for (; i < w; i += 2)
            {
                acc = 2 * acc + (_y[i] + dt[i & 7] >= 234 ? 1u : 0);
                acc = 2 * acc + (_y[i + 1] + dt[(i + 1) & 7] >= 234 ? 1u : 0);
                if ((i & 7) == 6) row[d++] = (byte)(acc ^ inv);
            }
            if ((i & 6) != 0) row[d] = (byte)(acc ^ inv);
            return;
        }
        for (; i < w; i += 8)
        {
            acc = 0;
            for (int k = 0; k < 8; k++) acc = 2 * acc + (_y[i + k] + dt[k] >= 234 ? 1u : 0);
            row[d++] = (byte)(acc ^ inv);
        }
    }

    // ----- LUT writers (half horizontal chroma) -----

    /// <summary>True when <see cref="WriteBytes"/> can replace Write for unscaled 8-bit rows without alpha.</summary>
    public bool TakesBytes => _kind == Kind.Lut && !_alpha && (_w & 1) == 0;

    /// <summary>One row of 8-bit 4:2:x samples: the single 4096 tap of the vertical filter returns them unchanged.</summary>
    public void WriteBytes(Span<byte> row, int y, ReadOnlySpan<byte> luma, ReadOnlySpan<byte> cu, ReadOnlySpan<byte> cv)
    {
        Widen(luma, _y);
        Widen(cu, _u);
        Widen(cv, _v);
        WriteLut(row, y);

        static void Widen(ReadOnlySpan<byte> s, Span<int> d)
        {
            d = d[..s.Length];
            while (s.Length >= 32)
            {
                var (lo, hi) = Vector256.Widen(Vector256.Create(s));
                var (a, b) = Vector256.Widen(lo);
                a.AsInt32().CopyTo(d);
                b.AsInt32().CopyTo(d.Slice(8));
                (a, b) = Vector256.Widen(hi);
                a.AsInt32().CopyTo(d.Slice(16));
                b.AsInt32().CopyTo(d.Slice(24));
                s = s.Slice(32);
                d = d.Slice(32);
            }
            for (int i = 0; i < s.Length; i++) d[i] = s[i];
        }
    }

    private void WriteLut(Span<byte> row, int y)
    {
        var c = _c!;
        int w = _w, cw = _cw, bpp = _f.Bpp, i = 0;
        ReadOnlySpan<int> ys = _y, us = _u, vs = _v;
        if (Avx2.IsSupported && bpp is 24 or 32)
            i = Rgb8Kernel.Run(row, ys, us, vs, _alpha ? _a : default, c, w, _step, _ro, _go, _bo, _ao);
        else if (Avx2.IsSupported && bpp == 30 && !_be)
            i = Rgb8Kernel.Run30(row, ys, us, vs, c, w, _f.Fmt == X2rgb10le);
        ReadOnlySpan<uint> pr = c.R, pg = c.G, pb = c.B;
        ReadOnlySpan<int> offR = c.OffR, offGU = c.OffGU, offGV = c.OffGV, offB = c.OffB;
        ReadOnlySpan<byte> dr, dg, db;
        switch (bpp)
        {
            case 15: dr = Tables.Dither2x2_8.Slice((y & 1) * 8, 8); dg = dr; db = Tables.Dither2x2_8.Slice(((y & 1) ^ 1) * 8, 8); break;
            case 16: dr = Tables.Dither2x2_8.Slice((y & 1) * 8, 8); dg = Tables.Dither2x2_4.Slice((y & 1) * 8, 8); db = Tables.Dither2x2_8.Slice(((y & 1) ^ 1) * 8, 8); break;
            case 12: dr = Tables.Dither4x4_16.Slice((y & 3) * 8, 8); dg = dr; db = Tables.Dither4x4_16.Slice(((y & 3) ^ 3) * 8, 8); break;
            case 8: dr = dg = Tables.Dither8x8_32.Slice((y & 7) * 8, 8); db = Tables.Dither8x8_73.Slice((y & 7) * 8, 8); break;
            case 4: dr = db = Tables.Dither8x8_220.Slice((y & 7) * 8, 8); dg = Tables.Dither8x8_73.Slice((y & 7) * 8, 8); break;
            default: dr = dg = db = Zero8; break;
        }
        int alphaShift = _f.Fmt is Abgr or Argb ? 0 : 24;
        if (bpp is 24 or 30 or 32)
        {
            for (; i < cw; i++)
            {
                int u = Math.Clamp(us[i], -512, 767) + 512, v = Math.Clamp(vs[i], -512, 767) + 512;
                int or = offR[v], og = offGU[u] + offGV[v], ob = offB[u];
                for (int x = 2 * i; x < Math.Min(2 * i + 2, w); x++)
                {
                    int yy = ys[x];
                    uint r = pr[(yy + or) & Mask], g = pg[(yy + og) & Mask], b = pb[(yy + ob) & Mask];
                    if (bpp == 24)
                    {
                        row[3 * x + _ro] = (byte)r;
                        row[3 * x + _go] = (byte)g;
                        row[3 * x + _bo] = (byte)b;
                        continue;
                    }
                    uint px = r + g + b;
                    if (_alpha && bpp == 32) px += (uint)_a[x] << alphaShift;
                    if (_be) BinaryPrimitives.WriteUInt32BigEndian(row[(4 * x)..], px); else BinaryPrimitives.WriteUInt32LittleEndian(row[(4 * x)..], px);
                }
            }
            return;
        }

        // dithers of the 8 pixel phases, with the even/odd arrangement of each depth
        Span<int> pdr = stackalloc int[8];
        Span<int> pdg = stackalloc int[8];
        Span<int> pdb = stackalloc int[8];
        for (int k = 0; k < 8; k++)
        {
            int m = bpp <= 8 ? k : k & 1;
            pdr[k] = dr[m];
            pdb[k] = db[m];
            if (Unscaled && bpp == 12)
            {
                pdr[k] = pdg[k] = pdb[k] = dr[k];
                continue;
            }
            pdg[k] = bpp == 15 ? Tables.Dither2x2_8[(y & 1) * 8 + (m ^ 1)] : dg[bpp == 12 ? m ^ 1 : m];
        }
        pr = pr[..Yuv2Rgb.PlaneSize];
        pg = pg[..Yuv2Rgb.PlaneSize];
        pb = pb[..Yuv2Rgb.PlaneSize];
        bool pack4 = _f.Fmt is Rgb4 or Bgr4;
        if (Avx2.IsSupported && !pack4) i = Rgb8Kernel.RunLow(row, ys, us, vs, pdr, pdg, pdb, c, w, bpp, _f);
        us = us[..cw];
        vs = vs[..cw];
        for (; i < us.Length; i++)
        {
            int u = Math.Clamp(us[i], -512, 767) + 512, v = Math.Clamp(vs[i], -512, 767) + 512;
            int or = offR[v], og = offGU[u] + offGV[v], ob = offB[u], x = 2 * i, m = x & 6;
            int y0 = ys[x], y1 = ys[x + 1];
            uint p0 = pr[(y0 + pdr[m] + or) & Mask] + pg[(y0 + pdg[m] + og) & Mask] + pb[(y0 + pdb[m] + ob) & Mask];
            m++;
            uint p1 = pr[(y1 + pdr[m & 7] + or) & Mask] + pg[(y1 + pdg[m & 7] + og) & Mask] + pb[(y1 + pdb[m & 7] + ob) & Mask];
            if (bpp > 8)
            {
                Put16(row, x, (ushort)p0);
                if (x + 1 < w) Put16(row, x + 1, (ushort)p1);
            }
            else if (pack4) row[i] = (byte)(Unscaled && x + 1 == w ? p0 << 4 : p0 + (p1 << 4));
            else
            {
                row[x] = (byte)p0;
                if (x + 1 < w) row[x + 1] = (byte)p1;
            }
        }
        if (Unscaled && bpp <= 8 && (w & 6) == 6)
        {
            // yuv2rgb.c converts the last 7 pixels in blocks of 4, 2 and 1; the block of 2 starts again with the first dither column
            int x = (w & ~7) + 4, u = us[x >> 1] + 512, v = vs[x >> 1] + 512;
            int or = offR[v], og = offGU[u] + offGV[v], ob = offB[u];
            uint p0 = pr[(ys[x] + pdr[0] + or) & Mask] + pg[(ys[x] + pdg[0] + og) & Mask] + pb[(ys[x] + pdb[0] + ob) & Mask];
            uint p1 = pr[(ys[x + 1] + pdr[1] + or) & Mask] + pg[(ys[x + 1] + pdg[1] + og) & Mask] + pb[(ys[x + 1] + pdb[1] + ob) & Mask];
            if (pack4) row[x >> 1] = (byte)(p0 + (p1 << 4));
            else (row[x], row[x + 1]) = ((byte)p0, (byte)p1);
        }
    }

    private const int Mask = Yuv2Rgb.PlaneSize - 1;

    private static ReadOnlySpan<byte> Zero8 => [0, 0, 0, 0, 0, 0, 0, 0];

    // ----- full horizontal chroma, 8-bit and 10-bit packed -----

    private void WriteFull(Span<byte> row, int y)
    {
        var c = _c!;
        int w = _w, i = 0;
        ReadOnlySpan<int> ys = _y, us = _u, vs = _v;
        int yo = c.YOffset, yc = c.YCoeff, v2r = c.V2R, v2g = c.V2G, u2g = c.U2G, u2b = c.U2B;
        var fmt = _f.Fmt;
        const int Max30 = (1 << 30) - 1;
        if (fmt is Rgb8 or Bgr8 or Rgb4_byte or Bgr4_byte)
        {
            WriteFullLow(row, y);
            return;
        }
        bool ten = fmt is X2rgb10le or X2bgr10le;
        if (Avx2.IsSupported && !ten)
        {
            var vyo = Vector256.Create(yo);
            var vyc = Vector256.Create(yc);
            var rnd = Vector256.Create(1 << 21);
            var a = Vector128.Create((byte)255);
            // R, G, B bytes for 16 pixels, then interleave
            for (; i <= w - 16; i += 16)
            {
                Comp(ys.Slice(i, 8), us.Slice(i, 8), vs.Slice(i, 8), out var r0, out var g0, out var b0);
                Comp(ys.Slice(i + 8, 8), us.Slice(i + 8, 8), vs.Slice(i + 8, 8), out var r1, out var g1, out var b1);
                var r = Pack(r0, r1);
                var g = Pack(g0, g1);
                var b = Pack(b0, b1);
                if (_step == 4)
                {
                    if (_alpha) a = PackBytes16(_a.AsSpan(i, 16));
                    Rgb8Kernel.Store32(row.Slice(i * 4, 64), r, g, b, a, _ro, _go, _bo);
                }
                else if (row.Length >= i * 3 + 48)
                    Rgb8Kernel.Store24(row.Slice(i * 3), r, g, b, _ro == 0);
            }

            void Comp(ReadOnlySpan<int> yy, ReadOnlySpan<int> uu, ReadOnlySpan<int> vv, out Vector256<int> r, out Vector256<int> g, out Vector256<int> b)
            {
                var yv = (Vector256.Create(yy) - vyo) * vyc + rnd;
                var u = Vector256.Create(uu);
                var v = Vector256.Create(vv);
                r = (yv + v * Vector256.Create(v2r)) >> 22;
                g = (yv + v * Vector256.Create(v2g) + u * Vector256.Create(u2g)) >> 22;
                b = (yv + u * Vector256.Create(u2b)) >> 22;
            }
            static Vector128<byte> Pack(Vector256<int> a, Vector256<int> b)
            {
                var p = Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsInt16();
                return Sse2.PackUnsignedSaturate(p.GetLower(), p.GetUpper());
            }
        }
        else if (ten)
        {
            Vector256<int> vyo = Vector256.Create(yo), vyc = Vector256.Create(yc), rnd = Vector256.Create(1 << 21), max = Vector256.Create(Max30);
            for (; i <= w - 8; i += 8)
            {
                Vector256<int> yy = (Vector256.Create(ys.Slice(i, 8)) - vyo) * vyc + rnd, u = Vector256.Create(us.Slice(i, 8)), v = Vector256.Create(vs.Slice(i, 8));
                var r = Vector256.Min(Vector256.Max(yy + v * Vector256.Create(v2r), Vector256<int>.Zero), max) >> 20;
                var g = Vector256.Min(Vector256.Max(yy + v * Vector256.Create(v2g) + u * Vector256.Create(u2g), Vector256<int>.Zero), max) >> 20;
                var b = Vector256.Min(Vector256.Max(yy + u * Vector256.Create(u2b), Vector256<int>.Zero), max) >> 20;
                if (fmt == X2bgr10le) (r, b) = (b, r);
                (Vector256.Create(3 << 30) | r << 20 | g << 10 | b).AsByte().CopyTo(row.Slice(4 * i, 32));
            }
        }
        for (; i < w; i++)
        {
            int yy = (ys[i] - yo) * yc + (1 << 21), u = us[i], v = vs[i];
            int r = yy + v * v2r, g = yy + v * v2g + u * u2g, b = yy + u * u2b;
            r = Math.Clamp(r, 0, Max30);
            g = Math.Clamp(g, 0, Max30);
            b = Math.Clamp(b, 0, Max30);
            if (ten)
            {
                (r, g, b) = (r >> 20, g >> 20, b >> 20);
                BinaryPrimitives.WriteUInt32LittleEndian(row[(4 * i)..], fmt == X2rgb10le
                    ? (3u << 30) + (uint)((r << 20) + (g << 10) + b) : (3u << 30) + (uint)((b << 20) + (g << 10) + r));
                continue;
            }
            int p = i * _step;
            row[p + _ro] = (byte)(r >> 22);
            row[p + _go] = (byte)(g >> 22);
            row[p + _bo] = (byte)(b >> 22);
            if (_step == 4) row[p + 6 - _ro - _go - _bo] = _alpha ? MathUtil.ClipUInt8(_a[i]) : (byte)255;
        }
    }

    private void WriteFullLow(Span<byte> row, int y)
    {
        var c = _c!;
        var fmt = _f.Fmt;
        bool rgb8 = fmt is Rgb8 or Bgr8;
        const int Max30 = (1 << 30) - 1;
        int e0 = 0, e1 = 0, e2 = 0, i;
        int[] d0 = _err[0], d1 = _err[1], d2 = _err[2];
        for (i = 0; i < _w; i++)
        {
            int yy = (_y[i] - c.YOffset) * c.YCoeff + (1 << 21), u = _u[i], v = _v[i];
            int R = Math.Clamp(yy + v * c.V2R, 0, Max30), G = Math.Clamp(yy + v * c.V2G + u * c.U2G, 0, Max30), B = Math.Clamp(yy + u * c.U2B, 0, Max30);
            int r, g, b;
            switch (_dither)
            {
                case SwsDither.None:
                    if (rgb8) (r, g, b) = (Math.Clamp(R >> 27, 0, 7), Math.Clamp(G >> 27, 0, 7), Math.Clamp(B >> 28, 0, 3));
                    else (r, g, b) = (Math.Clamp(R >> 29, 0, 1), Math.Clamp(G >> 28, 0, 3), Math.Clamp(B >> 29, 0, 1));
                    break;
                case SwsDither.ADither or SwsDither.XDither:
                {
                    bool x = _dither == SwsDither.XDither;
                    int D(int uu) => x ? (((uu ^ (y * 237)) * 181) & 0x1ff) / 2 : ((uu + y * 236) * 119) & 0xff;
                    if (rgb8)
                    {
                        r = Math.Clamp(((R >> 19) + D(i) - 96) >> 8, 0, 7);
                        g = Math.Clamp(((G >> 19) + D(i + 17) - 96) >> 8, 0, 7);
                        b = Math.Clamp(((B >> 20) + D(i + 34) - 96) >> 8, 0, 3);
                    }
                    else
                    {
                        r = Math.Clamp(((R >> 21) + D(i) - 256) >> 8, 0, 1);
                        g = Math.Clamp(((G >> 19) + D(i + 17) - 256) >> 8, 0, 3);
                        b = Math.Clamp(((B >> 21) + D(i + 34) - 256) >> 8, 0, 1);
                    }
                    break;
                }
                default:
                    R >>= 22;
                    G >>= 22;
                    B >>= 22;
                    R += (7 * e0 + d0[i] + 5 * d0[i + 1] + 3 * d0[i + 2]) >> 4;
                    G += (7 * e1 + d1[i] + 5 * d1[i + 1] + 3 * d1[i + 2]) >> 4;
                    B += (7 * e2 + d2[i] + 5 * d2[i + 1] + 3 * d2[i + 2]) >> 4;
                    d0[i] = e0;
                    d1[i] = e1;
                    d2[i] = e2;
                    r = Math.Clamp(R >> (rgb8 ? 5 : 7), 0, rgb8 ? 7 : 1);
                    g = Math.Clamp(G >> (rgb8 ? 5 : 6), 0, rgb8 ? 7 : 3);
                    b = Math.Clamp(B >> (rgb8 ? 6 : 7), 0, rgb8 ? 3 : 1);
                    e0 = R - r * (rgb8 ? 36 : 255);
                    e1 = G - g * (rgb8 ? 36 : 85);
                    e2 = B - b * (rgb8 ? 85 : 255);
                    break;
            }
            row[i] = (byte)(fmt switch
            {
                Bgr4_byte => r + 2 * g + 8 * b,
                Rgb4_byte => b + 2 * g + 8 * r,
                Bgr8 => r + 8 * g + 64 * b,
                _ => b + 4 * g + 32 * r,
            });
        }
        d0[i] = e0;
        d1[i] = e1;
        d2[i] = e2;
    }

    // ----- 16-bit RGB -----

    private void WriteYa16(Span<byte> row)
    {
        int w = _w, i = 0;
        var f = Vector256.Create(FloatRows.ToFloat);
        for (; i <= w - 8; i += 8)
        {
            var (y, a) = (FloatRows.Clip16(Vector256.Create(_y.AsSpan(i, 8))), FloatRows.Clip16(Vector256.Create(_a.AsSpan(i, 8))));
            if (_f.IsFloat)
            {
                var (l, h) = (Avx2.UnpackLow(y, a), Avx2.UnpackHigh(y, a));
                FloatRows.Store(row.Slice(8 * i, 32), Avx2.Permute2x128(l, h, 0x20), f, _f.BE);
                FloatRows.Store(row.Slice(8 * i + 32, 32), Avx2.Permute2x128(l, h, 0x31), f, _f.BE);
                continue;
            }
            var v = (y | a << 16).AsByte();
            (_be ? Avx2.Shuffle(v, Pixels.Swap16Mask256) : v).CopyTo(row.Slice(4 * i));
        }
        for (; i < w; i++)
        {
            int y = MathUtil.ClipUInt16(_y[i]), a = MathUtil.ClipUInt16(_a[i]);
            if (_f.IsFloat)
            {
                FloatRows.Write(row, 2 * i, y * FloatRows.ToFloat, _f.BE);
                FloatRows.Write(row, 2 * i + 1, a * FloatRows.ToFloat, _f.BE);
                continue;
            }
            Put16(row, 2 * i, y);
            Put16(row, 2 * i + 1, a);
        }
    }

    private void WriteRgb64(Span<byte> row)
    {
        var c = _c!;
        int w = _w, i = 0, hs = _kind == Kind.Rgb64 ? 1 : 0;
        int yo = c.YOffset, yc = c.YCoeff;
        bool a4 = _step == 4;
        if (hs == 1)
        {
            // duplicate chroma in place, back to front
            for (int k = w - 1; k >= 0; k--) { _u[k] = _u[k >> 1]; _v[k] = _v[k >> 1]; }
        }
        if (Avx2.IsSupported)
        {
            // clip16((x >> 14) + (1 << 15)) == saturate16(x >> 14) ^ 0x8000
            var vyo = Vector256.Create(yo);
            var vyc = Vector256.Create(yc);
            var rnd = Vector256.Create((1 << 13) - (1 << 29));
            var flip = Vector256.Create((short)-32768);
            var alpha = Vector256.Create((short)-1);
            for (; i <= w - 8; i += 8)
            {
                var yv = (Vector256.Create(_y.AsSpan(i, 8)) - vyo) * vyc + rnd;
                var u = Vector256.Create(_u.AsSpan(i, 8));
                var v = Vector256.Create(_v.AsSpan(i, 8));
                var r = (yv + v * Vector256.Create(c.V2R)) >> 14;
                var g = (yv + v * Vector256.Create(c.V2G) + u * Vector256.Create(c.U2G)) >> 14;
                var b = (yv + u * Vector256.Create(c.U2B)) >> 14;
                if (_ro != 0) (r, b) = (b, r);
                var rb = Avx2.PackSignedSaturate(r, b) ^ flip; // r0-3 b0-3 | r4-7 b4-7
                Vector256<short> ga;
                if (a4 && _alpha)
                {
                    var a = Vector256.Clamp(Vector256.Create(_a.AsSpan(i, 8)), Vector256<int>.Zero, Vector256.Create((1 << 30) - 1)) >> 14;
                    ga = Vector256.ConditionalSelect(Vector256.Create(0L, -1L, 0L, -1L).AsInt16(), Avx2.PackUnsignedSaturate(a, a).AsInt16(), Avx2.PackSignedSaturate(g, g) ^ flip);
                }
                else ga = Vector256.ConditionalSelect(Vector256.Create(0L, -1L, 0L, -1L).AsInt16(), alpha, Avx2.PackSignedSaturate(g, g) ^ flip);
                var rg = Avx2.UnpackLow(rb, ga);
                var ba = Avx2.UnpackHigh(rb, ga);
                var lo = Avx2.UnpackLow(rg.AsInt32(), ba.AsInt32()).AsByte(); // px 0 1 | 4 5
                var hi = Avx2.UnpackHigh(rg.AsInt32(), ba.AsInt32()).AsByte(); // px 2 3 | 6 7
                if (_be)
                {
                    lo = Avx2.Shuffle(lo, Pixels.Swap16Mask256);
                    hi = Avx2.Shuffle(hi, Pixels.Swap16Mask256);
                }
                if (a4)
                {
                    Avx2.Permute2x128(lo, hi, 0x20).CopyTo(row.Slice(8 * i));
                    Avx2.Permute2x128(lo, hi, 0x31).CopyTo(row.Slice(8 * i + 32));
                    continue;
                }
                var drop = Vector256.Create((byte)0, 1, 2, 3, 4, 5, 8, 9, 10, 11, 12, 13, 0x80, 0x80, 0x80, 0x80, 0, 1, 2, 3, 4, 5, 8, 9, 10, 11, 12, 13, 0x80, 0x80, 0x80, 0x80);
                lo = Avx2.Shuffle(lo, drop);
                hi = Avx2.Shuffle(hi, drop);
                var d = row.Slice(6 * i, 48);
                lo.GetLower().CopyTo(d);
                hi.GetLower().CopyTo(d.Slice(12));
                lo.GetUpper().CopyTo(d.Slice(24));
                hi.GetUpper().GetLower().CopyTo(d.Slice(36));
                BinaryPrimitives.WriteInt32LittleEndian(d.Slice(44), hi.GetUpper().AsInt32().GetElement(2));
            }
        }
        for (; i < w; i++)
        {
            int yy = (_y[i] - yo) * yc + (1 << 13) - (1 << 29), u = _u[i], v = _v[i];
            int r = ((yy + v * c.V2R) >> 14) + (1 << 15), g = ((yy + v * c.V2G + u * c.U2G) >> 14) + (1 << 15), b = ((yy + u * c.U2B) >> 14) + (1 << 15);
            int p = i * _step;
            Put16(row, p + _ro, MathUtil.ClipUInt16(r));
            Put16(row, p + _go, MathUtil.ClipUInt16(g));
            Put16(row, p + _bo, MathUtil.ClipUInt16(b));
            if (a4) Put16(row, p + 3, _alpha ? Math.Clamp(_a[i], 0, (1 << 30) - 1) >> 14 : 0xffff);
        }
    }

    private void WriteGbrp16(Frame dst, int y)
    {
        WriteGbrp16(Row(dst, 0, y), Row(dst, 1, y), Row(dst, 2, y), _alpha ? Row(dst, 3, y) : default);

        static Span<byte> Row(Frame f, int p, int y) => f.Row(p, y);
    }

    /// <summary>Works on short pieces of the row, which keeps the vertical sums in the first level cache.</summary>
    private void WriteGbrpFloat(Frame dst, int y, in VLines lum, in VLines cu, in VLines cv, in VLines alp)
    {
        const int Piece = 512;
        for (int x = 0; x < _w; x += Piece)
        {
            int n = Math.Min(Piece, _w - x);
            Vertical.Sum(At(lum, x), _y, n, -0x40000000, 14, 0x10000);
            Vertical.Sum(At(cu, x), _u, n, -(128 << 23), 14);
            Vertical.Sum(At(cv, x), _v, n, -(128 << 23), 14);
            if (_alpha) Vertical.Sum(At(alp, x), _a, n, -0x40000000, 1, 0x20002000);
            WriteGbrpFloat(Row(dst, 0, y, x), Row(dst, 1, y, x), Row(dst, 2, y, x), _alpha ? Row(dst, 3, y, x) : default, n);
        }

        static VLines At(in VLines l, int x) => new(l.S15, l.S19[x..], l.Offs, l.Coefs);
        static Span<byte> Row(Frame f, int p, int y, int x) => f.Row(p, y)[(4 * x)..];
    }

    private void WriteGbrpFloat(Span<byte> pg, Span<byte> pb, Span<byte> pr, Span<byte> pa, int w)
    {
        var c = _c!;
        int i = 0;
        bool be = _f.BE;
        if (Avx512F.IsSupported && !be) i = WriteGbrpFloatWide(pg, pb, pr, w);
        if (Avx2.IsSupported)
        {
            // the sums are 64 bits wide in C: see WriteGbrp16
            var (vyo, vyc, rnd, f) = (Vector256.Create(c.YOffset), Vector256.Create(c.YCoeff), Vector256.Create((1 << 13) - (1 << 29)), Vector256.Create(FloatRows.ToFloat));
            var (v2r, v2g, u2g, u2b) = (Vector256.Create(c.V2R), Vector256.Create(c.V2G), Vector256.Create(c.U2G), Vector256.Create(c.U2B));
            int[] ya = _y, ua = _u, va = _v;
            for (; i <= w - 8; i += 8)
            {
                var yy = (Vector256.Create(ya.AsSpan(i, 8)) - vyo) * vyc + rnd;
                var (u, v) = (Vector256.Create(ua.AsSpan(i, 8)), Vector256.Create(va.AsSpan(i, 8)));
                var odd = yy & Vector256<int>.One;
                yy >>= 1;
                FloatRows.Store(pr.Slice(4 * i, 32), Clip(yy, odd, v * v2r), f, be);
                FloatRows.Store(pg.Slice(4 * i, 32), Clip(yy, odd, v * v2g + u * u2g), f, be);
                FloatRows.Store(pb.Slice(4 * i, 32), Clip(yy, odd, u * u2b), f, be);
            }
        }
        for (; i < w; i++)
        {
            int yy = (_y[i] - c.YOffset) * c.YCoeff + (1 << 13) - (1 << 29), u = _u[i], v = _v[i];
            FloatRows.Write(pr, i, MathUtil.ClipUInt16((int)((yy + (long)(v * c.V2R)) >> 14) + (1 << 15)) * FloatRows.ToFloat, be);
            FloatRows.Write(pg, i, MathUtil.ClipUInt16((int)((yy + (long)(v * c.V2G + u * c.U2G)) >> 14) + (1 << 15)) * FloatRows.ToFloat, be);
            FloatRows.Write(pb, i, MathUtil.ClipUInt16((int)((yy + (long)(u * c.U2B)) >> 14) + (1 << 15)) * FloatRows.ToFloat, be);
        }
        if (!_alpha) return;
        for (i = 0; i < w; i++) _a[i] >>= 14;
        FloatRows.ToSingle(_a, pa, w, 0, be);

        // 2 * half + odd + a >> 14 without overflow
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Clip(Vector256<int> half, Vector256<int> odd, Vector256<int> a) =>
            FloatRows.Clip16((half + (a >> 1) + (odd & a) >> 13) + Vector256.Create(1 << 15));
    }

    private int WriteGbrpFloatWide(Span<byte> pg, Span<byte> pb, Span<byte> pr, int w)
    {
        var c = _c!;
        var (vyo, vyc, rnd) = (Vector512.Create(c.YOffset), Vector512.Create(c.YCoeff), Vector512.Create((1 << 13) - (1 << 29)));
        var (v2r, v2g, u2g, u2b) = (Vector512.Create(c.V2R), Vector512.Create(c.V2G), Vector512.Create(c.U2G), Vector512.Create(c.U2B));
        ReadOnlySpan<int> ya = _y, ua = _u, va = _v;
        int i = 0;
        for (; i <= w - 16; i += 16)
        {
            var yy = (Vector512.Create(ya.Slice(i, 16)) - vyo) * vyc + rnd;
            var (u, v) = (Vector512.Create(ua.Slice(i, 16)), Vector512.Create(va.Slice(i, 16)));
            var odd = yy & Vector512<int>.One;
            yy >>= 1;
            Store(pr.Slice(4 * i, 64), yy, odd, v * v2r);
            Store(pg.Slice(4 * i, 64), yy, odd, v * v2g + u * u2g);
            Store(pb.Slice(4 * i, 64), yy, odd, u * u2b);
        }
        return i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(Span<byte> d, Vector512<int> half, Vector512<int> odd, Vector512<int> a)
        {
            var v = (half + (a >> 1) + (odd & a) >> 13) + Vector512.Create(1 << 15);
            (Vector512.ConvertToSingle(Vector512.Min(Vector512.Max(v, default), Vector512.Create(65535))) * Vector512.Create(FloatRows.ToFloat)).AsByte().CopyTo(d);
        }
    }

    private void WriteGbrp16(Span<byte> pg, Span<byte> pb, Span<byte> pr, Span<byte> pa)
    {
        var c = _c!;
        int w = _w;
        int i = 0;
        if (Avx2.IsSupported)
        {
            // the sums of C are 64 bits wide: values that saturate 32 bits saturate the result as well
            var (vyo, vyc, rnd) = (Vector256.Create(c.YOffset), Vector256.Create(c.YCoeff), Vector256.Create((1 << 13) - (1 << 29)));
            var (v2r, v2g, u2g, u2b) = (Vector256.Create(c.V2R), Vector256.Create(c.V2G), Vector256.Create(c.U2G), Vector256.Create(c.U2B));
            for (; i <= w - 16; i += 16)
            {
                var y0 = (Vector256.Create(_y.AsSpan(i, 8)) - vyo) * vyc + rnd;
                var y1 = (Vector256.Create(_y.AsSpan(i + 8, 8)) - vyo) * vyc + rnd;
                var (u0, u1) = (Vector256.Create(_u.AsSpan(i, 8)), Vector256.Create(_u.AsSpan(i + 8, 8)));
                var (v0, v1) = (Vector256.Create(_v.AsSpan(i, 8)), Vector256.Create(_v.AsSpan(i + 8, 8)));
                Pack(y0, v0 * v2r, y1, v1 * v2r).CopyTo(pr.Slice(2 * i));
                Pack(y0, v0 * v2g + u0 * u2g, y1, v1 * v2g + u1 * u2g).CopyTo(pg.Slice(2 * i));
                Pack(y0, u0 * u2b, y1, u1 * u2b).CopyTo(pb.Slice(2 * i));
            }
        }
        for (; i < w; i++)
        {
            int yy = (_y[i] - c.YOffset) * c.YCoeff + (1 << 13) - (1 << 29), u = _u[i], v = _v[i];
            Put16(pr, i, MathUtil.ClipUInt16((int)((yy + (long)(v * c.V2R)) >> 14) + (1 << 15)));
            Put16(pg, i, MathUtil.ClipUInt16((int)((yy + (long)(v * c.V2G + u * c.U2G)) >> 14) + (1 << 15)));
            Put16(pb, i, MathUtil.ClipUInt16((int)((yy + (long)(u * c.U2B)) >> 14) + (1 << 15)));
        }
        if (_alpha)
        {
            i = 0;
            if (Avx2.IsSupported)
                for (; i <= w - 16; i += 16)
                {
                    var p = Avx2.PackUnsignedSaturate(Vector256.Max(Vector256.Create(_a.AsSpan(i, 8)), Vector256<int>.Zero) >> 14, Vector256.Max(Vector256.Create(_a.AsSpan(i + 8, 8)), Vector256<int>.Zero) >> 14);
                    Order(p.AsInt64()).CopyTo(pa.Slice(2 * i));
                }
            for (; i < w; i++) Put16(pa, i, Math.Clamp(_a[i], 0, (1 << 30) - 1) >> 14);
        }

        Vector256<byte> Order(Vector256<long> v)
        {
            var b = Avx2.Permute4x64(v, 0xD8).AsByte();
            return _be ? Avx2.Shuffle(b, Pixels.Swap16Mask256) : b;
        }

        Vector256<byte> Pack(Vector256<int> y0, Vector256<int> a, Vector256<int> y1, Vector256<int> b) =>
            Order((Avx2.PackSignedSaturate(Vector256.AddSaturate(y0, a) >> 14, Vector256.AddSaturate(y1, b) >> 14) ^ Vector256.Create((short)-32768)).AsInt64());
    }

    private void WriteGbrpN(Frame dst, int y)
    {
        var c = _c!;
        int w = _w, i = 0, depth = _f.Depth, sh = 30 - depth, msb = _f.Desc.Comp[0].Shift;
        var pg = dst.Row(0, y);
        var pb = dst.Row(1, y);
        var pr = dst.Row(2, y);
        const int Max30 = (1 << 30) - 1;
        if (Avx2.IsSupported)
        {
            var vyo = Vector256.Create(c.YOffset);
            var vyc = Vector256.Create(c.YCoeff);
            var rnd = Vector256.Create(1 << (sh - 1));
            var max = Vector256.Create(Max30);
            for (; i <= w - 16; i += 16)
            {
                Vector256<int> r0 = default, r1 = default, g0 = default, g1 = default, b0 = default, b1 = default;
                for (int k = 0; k < 2; k++)
                {
                    var yv = (Vector256.Create(_y.AsSpan(i + 8 * k, 8)) - vyo) * vyc + rnd;
                    var u = Vector256.Create(_u.AsSpan(i + 8 * k, 8));
                    var v = Vector256.Create(_v.AsSpan(i + 8 * k, 8));
                    var r = Vector256.Clamp(yv + v * Vector256.Create(c.V2R), Vector256<int>.Zero, max) >> sh;
                    var g = Vector256.Clamp(yv + v * Vector256.Create(c.V2G) + u * Vector256.Create(c.U2G), Vector256<int>.Zero, max) >> sh;
                    var b = Vector256.Clamp(yv + u * Vector256.Create(c.U2B), Vector256<int>.Zero, max) >> sh;
                    if (k == 0) (r0, g0, b0) = (r, g, b); else (r1, g1, b1) = (r, g, b);
                }
                Store(pr, i, r0, r1);
                Store(pg, i, g0, g1);
                Store(pb, i, b0, b1);
            }
        }
        void Store(Span<byte> d, int x, Vector256<int> a, Vector256<int> b)
        {
            var v = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a, b).AsInt64(), 0xD8).AsUInt16();
            if (depth == 8) { Sse2.PackUnsignedSaturate(v.GetLower().AsInt16(), v.GetUpper().AsInt16()).CopyTo(d.Slice(x)); return; }
            v <<= msb;
            var q = v.AsByte();
            if (_be) q = Avx2.Shuffle(q, Pixels.Swap16Mask256);
            q.CopyTo(d.Slice(2 * x));
        }
        for (; i < w; i++)
        {
            int yy = (_y[i] - c.YOffset) * c.YCoeff + (1 << (sh - 1)), u = _u[i], v = _v[i];
            int r = Math.Clamp(yy + v * c.V2R, 0, Max30) >> sh, g = Math.Clamp(yy + v * c.V2G + u * c.U2G, 0, Max30) >> sh, b = Math.Clamp(yy + u * c.U2B, 0, Max30) >> sh;
            if (depth == 8) (pg[i], pb[i], pr[i]) = ((byte)g, (byte)b, (byte)r);
            else
            {
                Put16(pg, i, g << msb);
                Put16(pb, i, b << msb);
                Put16(pr, i, r << msb);
            }
        }
        if (_alpha)
        {
            var pa = dst.Row(3, y);
            i = 0;
            if (Avx2.IsSupported)
            {
                var max = Vector256.Create((1 << 27) - 1);
                for (; i <= w - 16; i += 16)
                    Store(pa, i, Vector256.Clamp(Vector256.Create(_a.AsSpan(i, 8)), Vector256<int>.Zero, max) >> (sh - 3), Vector256.Clamp(Vector256.Create(_a.AsSpan(i + 8, 8)), Vector256<int>.Zero, max) >> (sh - 3));
            }
            for (; i < w; i++)
            {
                int a = Math.Clamp(_a[i], 0, (1 << 27) - 1) >> (sh - 3);
                if (depth == 8) pa[i] = (byte)a; else Put16(pa, i, a << msb);
            }
        }
    }
}

/// <summary>Vector kernel for 24/32-bit output with shared chroma, bit-exact with the lookup tables.</summary>
internal static class Rgb8Kernel
{
    public static int Run(Span<byte> row, ReadOnlySpan<int> ys, ReadOnlySpan<int> us, ReadOnlySpan<int> vs, ReadOnlySpan<int> alpha,
        Yuv2Rgb c, int w, int step, int ro, int go, int bo, int ao)
    {
        int i = 0, x = 0;
        var cy = Vector256.Create((int)c.Cy);
        var yb = Vector256.Create((int)c.Yb + 0x8000);
        var incR = Vector256.Create((int)c.IncR);
        var incB = Vector256.Create((int)c.IncB);
        var incGU = Vector256.Create((int)c.IncGU);
        var incGV = Vector256.Create((int)c.IncGV);
        var kR = Vector256.Create(c.YOffs - (int)(c.IncR >> 9));
        var kB = Vector256.Create(c.YOffs - (int)(c.IncB >> 9));
        var kG = Vector256.Create(c.YOffs - (int)(c.IncGU >> 9) - (int)(c.IncGV >> 9));
        var v255 = Vector256.Create(255);
        var hi = Vector256.Create(2047);
        var a = Vector128.Create((byte)255);
        bool small = Slope16.Fits(c.Cy, c.Yb + 0x8000);
        var slope = new Slope16((int)c.Cy, (int)c.Yb + 0x8000);
        Vector256<short> top = Vector256.Create((short)2047), kRG = Avx2.PackSignedSaturate(kR, kG), kBB = Avx2.PackSignedSaturate(kB, kB);
        for (; x <= w - 16; x += 16, i += 8)
        {
            if (step == 3 && row.Length < x * 3 + 48) break;
            var u = Vector256.Clamp(Vector256.Create(us.Slice(i, 8)), Vector256<int>.Zero, v255);
            var v = Vector256.Clamp(Vector256.Create(vs.Slice(i, 8)), Vector256<int>.Zero, v255);
            var y0 = Vector256.Create(ys.Slice(x, 8));
            var y1 = Vector256.Create(ys.Slice(x + 8, 8));
            Vector128<byte> rb, gb, bb;
            if (small)
            {
                var y = Words(y0, y1);
                var rg = Avx2.PackSignedSaturate((v * incR) >> 16, ((u * incGU) >> 16) + ((v * incGV) >> 16)) + kRG;
                var ub = Avx2.PackSignedSaturate((u * incB) >> 16, Vector256<int>.Zero) + kBB;
                rb = Comp16(y, Avx2.UnpackLow(rg, rg));
                gb = Comp16(y, Avx2.UnpackHigh(rg, rg));
                bb = Comp16(y, Avx2.UnpackLow(ub, ub));
            }
            else
            {
                rb = Comp(((v * incR) >> 16) + kR, y0, y1);
                gb = Comp(((u * incGU) >> 16) + ((v * incGV) >> 16) + kG, y0, y1);
                bb = Comp(((u * incB) >> 16) + kB, y0, y1);
            }
            if (step == 4)
            {
                if (!alpha.IsEmpty)
                {
                    var p = Avx2.Permute4x64(Avx2.PackSignedSaturate(Vector256.Create(alpha.Slice(x, 8)), Vector256.Create(alpha.Slice(x + 8, 8))).AsInt64(), 0xD8).AsInt16();
                    a = Sse2.PackUnsignedSaturate(p.GetLower(), p.GetUpper());
                }
                Store32(row.Slice(x * 4, 64), rb, gb, bb, a, ro, go, bo);
            }
            else Store24(row.Slice(x * 3), rb, gb, bb, ro == 0);
        }
        return i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector128<byte> Comp16(Vector256<short> y, Vector256<short> off)
        {
            var p = slope.Eval(Vector256.Min(Vector256.Max(Avx2.AddSaturate(y, off), Vector256<short>.Zero), top));
            return Sse2.PackUnsignedSaturate(p.GetLower(), p.GetUpper());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector128<byte> Comp(Vector256<int> off, Vector256<int> y0, Vector256<int> y1)
        {
            var lo = Avx2.UnpackLow(off, off);
            var hh = Avx2.UnpackHigh(off, off);
            var o0 = Avx2.Permute2x128(lo, hh, 0x20);
            var o1 = Avx2.Permute2x128(lo, hh, 0x31);
            var p0 = (Vector256.Clamp(y0 + o0, Vector256<int>.Zero, hi) * cy + yb) >> 16;
            var p1 = (Vector256.Clamp(y1 + o1, Vector256<int>.Zero, hi) * cy + yb) >> 16;
            var p = Avx2.Permute4x64(Avx2.PackSignedSaturate(p0, p1).AsInt64(), 0xD8).AsInt16();
            return Sse2.PackUnsignedSaturate(p.GetLower(), p.GetUpper());
        }
    }

    /// <summary>Three fields of 10 bits; red is the high one for rgb.</summary>
    public static int Run30(Span<byte> row, ReadOnlySpan<int> ys, ReadOnlySpan<int> us, ReadOnlySpan<int> vs, Yuv2Rgb c, int w, bool rgb)
    {
        int i = 0;
        Vector256<int> cy = Vector256.Create((int)c.Cy), yb = Vector256.Create((int)c.Yb + 0x8000), byteMax = Vector256.Create(255), indexMax = Vector256.Create(2047), max = Vector256.Create(1023);
        Vector256<int> incR = Vector256.Create((int)c.IncR), incB = Vector256.Create((int)c.IncB), incGU = Vector256.Create((int)c.IncGU), incGV = Vector256.Create((int)c.IncGV);
        var kR = Vector256.Create(c.YOffs - (int)(c.IncR >> 9));
        var kB = Vector256.Create(c.YOffs - (int)(c.IncB >> 9));
        var kG = Vector256.Create(c.YOffs - (int)(c.IncGU >> 9) - (int)(c.IncGV >> 9));
        // the two bits that the table of red has in every entry
        var filler = Vector256.Create((int)(c.R[0] & 0xc0000000));
        for (int x = 0; x <= w - 16; x += 16, i += 8)
        {
            var u = Vector256.Clamp(Vector256.Create(us.Slice(i, 8)), Vector256<int>.Zero, byteMax);
            var v = Vector256.Clamp(Vector256.Create(vs.Slice(i, 8)), Vector256<int>.Zero, byteMax);
            Vector256<int> r = ((v * incR) >> 16) + kR, g = ((u * incGU) >> 16) + ((v * incGV) >> 16) + kG, b = ((u * incB) >> 16) + kB;
            if (!rgb) (r, b) = (b, r);
            Vector256<int> first = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3), second = Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7);
            var d = row.Slice(4 * x, 64);
            Pixels8(Vector256.Create(ys.Slice(x, 8)), first).AsByte().CopyTo(d);
            Pixels8(Vector256.Create(ys.Slice(x + 8, 8)), second).AsByte().CopyTo(d[32..]);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            Vector256<int> Pixels8(Vector256<int> y, Vector256<int> pick) =>
                filler | Comp(y + Avx2.PermuteVar8x32(r, pick)) << 20 | Comp(y + Avx2.PermuteVar8x32(g, pick)) << 10 | Comp(y + Avx2.PermuteVar8x32(b, pick));
        }
        return i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector256<int> Comp(Vector256<int> index) =>
            Vector256.Min(Vector256.Max((Vector256.Min(Vector256.Max(index, Vector256<int>.Zero), indexMax) * cy + yb) >> 14, Vector256<int>.Zero), max);
    }

    /// <summary>One component of the low-depth tables: ((clip8(luma(clamp(i + pre))) + add) * mul >> shr) &lt;&lt; shl.</summary>
    private readonly struct Low(int pre, int max, int add, int mul, int shr, int shl)
    {
        private readonly Vector256<int> _pre = Vector256.Create(pre), _max = Vector256.Create(max), _add = Vector256.Create(add), _mul = Vector256.Create(mul);
        private readonly Vector128<int> _shr = Vector128.CreateScalar(shr), _shl = Vector128.CreateScalar(shl);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<int> Eval(Vector256<int> idx, Vector256<int> cy, Vector256<int> yb)
        {
            var x = (Vector256.Clamp(idx + _pre, Vector256<int>.Zero, _max) * cy + yb) >> 16;
            x = Vector256.Clamp(x, Vector256<int>.Zero, Vector256.Create(255));
            // both factors fit in 15 bits
            return Avx2.ShiftLeftLogical(Avx2.ShiftRightLogical(Avx2.MultiplyAddAdjacent((x + _add).AsInt16(), _mul.AsInt16()).AsInt32(), _shr), _shl);
        }

        public Vector256<int> Pre => _pre;
        public Low16 Short(int offset) => new(pre + offset, max, add, mul << 16 - shr, 1 << shl);
    }

    /// <summary>Low for 16 values in 16 bits.</summary>
    private readonly struct Low16(int pre, int max, int add, int mul, int shl)
    {
        private readonly Vector256<short> _pre = Vector256.Create((short)pre), _max = Vector256.Create((short)max), _shl = Vector256.Create((short)shl);
        private readonly Vector256<ushort> _add = Vector256.Create((ushort)add), _mul = Vector256.Create((ushort)mul);

        /// <summary>y and c are the parts of the index.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<short> Eval(Vector256<short> y, Vector256<short> c, in Slope16 slope)
        {
            var x = Vector256.Min(Vector256.Max(Avx2.AddSaturate(y, Avx2.AddSaturate(c, _pre)), Vector256<short>.Zero), _max);
            x = Vector256.Min(Vector256.Max(slope.Eval(x), Vector256<short>.Zero), Vector256.Create((short)255));
            return Avx2.MultiplyHigh(x.AsUInt16() + _add, _mul).AsInt16() * _shl;
        }
    }

    /// <summary>(x * cy + yb) >> 16 for x from 0 to 2047, exact in 16 bits.</summary>
    private readonly struct Slope16(int cy, int yb)
    {
        private readonly Vector256<ushort> _cy = Vector256.Create((ushort)cy), _yb = Vector256.Create((ushort)yb);
        // one more, for the carry that is taken back
        private readonly Vector256<short> _cyHigh = Vector256.Create((short)-(cy >> 16)), _ybHigh = Vector256.Create((short)((yb >> 16) + 1));

        public static bool Fits(long cy, long yb) => cy is >= 0 and < 1 << 17 && yb is > -(1 << 30) and < 1 << 30;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector256<short> Eval(Vector256<short> x)
        {
            var low = x.AsUInt16() * _cy + _yb;
            // -1 without a carry
            var none = Vector256.Equals(Vector256.Max(low, _yb), low).AsInt16();
            return Avx2.MultiplyHigh(x.AsUInt16(), _cy).AsInt16() + (x & _cyHigh) + _ybHigh + none;
        }
    }

    /// <summary>8, 12, 15 and 16 bits per pixel, bit-exact with the lookup tables; returns the number of chroma samples done.</summary>
    public static int RunLow(Span<byte> row, ReadOnlySpan<int> ys, ReadOnlySpan<int> us, ReadOnlySpan<int> vs,
        ReadOnlySpan<int> dr, ReadOnlySpan<int> dg, ReadOnlySpan<int> db, Yuv2Rgb c, int w, int bpp, FmtInfo f)
    {
        const int P = Yuv2Rgb.PlaneSize - 1;
        bool rgb = f.IsRgbInInt;
        Low lr, lg, lb;
        switch (bpp)
        {
            case 4:
                lr = new(-110, P, 0, 1, 7, rgb ? 3 : 0);
                lg = new(-37, P - 110, 43, 772, 16, 1);
                lb = new(-110, P, 0, 1, 7, rgb ? 0 : 3);
                break;
            case 8:
                lr = new(-16, P - 38, 18, 1821, 16, rgb ? 5 : 0);
                lg = new(-16, P - 38, 18, 1821, 16, rgb ? 2 : 3);
                lb = new(-37, P - 38, 43, 772, 16, rgb ? 0 : 6);
                break;
            case 12:
                lr = new(0, P, 0, 1, 4, rgb ? 8 : 0);
                lg = new(0, P, 0, 1, 4, 4);
                lb = new(0, P, 0, 1, 4, rgb ? 0 : 8);
                break;
            default:
                lr = new(0, P, 0, 1, 3, rgb ? bpp - 5 : 0);
                lg = new(0, P, 0, 1, 18 - bpp, 5);
                lb = new(0, P, 0, 1, 3, rgb ? 0 : bpp - 5);
                break;
        }
        var vdr = Vector256.Create(dr);
        var vdg = Vector256.Create(dg);
        var vdb = Vector256.Create(db);
        var cy = Vector256.Create((int)c.Cy);
        var yb = Vector256.Create((int)c.Yb + 0x8000);
        var incR = Vector256.Create((int)c.IncR);
        var incB = Vector256.Create((int)c.IncB);
        var incGU = Vector256.Create((int)c.IncGU);
        var incGV = Vector256.Create((int)c.IncGV);
        var kR = Vector256.Create(c.YOffs - (int)(c.IncR >> 9));
        var kB = Vector256.Create(c.YOffs - (int)(c.IncB >> 9));
        var kG = Vector256.Create(c.YOffs - (int)(c.IncGU >> 9) - (int)(c.IncGV >> 9));
        var v255 = Vector256.Create(255);
        int i = 0;
        bool small = Slope16.Fits(c.Cy, c.Yb + 0x8000);
        var slope = new Slope16((int)c.Cy, (int)c.Yb + 0x8000);
        Low16 sr = lr.Short(c.YOffs - (int)(c.IncR >> 9)), sg = lg.Short(c.YOffs - (int)(c.IncGU >> 9) - (int)(c.IncGV >> 9)), sb = lb.Short(c.YOffs - (int)(c.IncB >> 9));
        var (sdr, sdg, sdb) = (Words(vdr, vdr), Words(vdg, vdg), Words(vdb, vdb));
        for (int x = 0; x <= w - 16; x += 16, i += 8)
        {
            var u = Vector256.Clamp(Vector256.Create(us.Slice(i, 8)), Vector256<int>.Zero, v255);
            var v = Vector256.Clamp(Vector256.Create(vs.Slice(i, 8)), Vector256<int>.Zero, v255);
            if (small)
            {
                var y = Words(Vector256.Create(ys.Slice(x, 8)), Vector256.Create(ys.Slice(x + 8, 8)));
                var rg = Avx2.PackSignedSaturate((v * incR) >> 16, ((u * incGU) >> 16) + ((v * incGV) >> 16));
                var bb = Avx2.PackSignedSaturate((u * incB) >> 16, Vector256<int>.Zero);
                var z = sr.Eval(y + sdr, Avx2.UnpackLow(rg, rg), slope) + sg.Eval(y + sdg, Avx2.UnpackHigh(rg, rg), slope) + sb.Eval(y + sdb, Avx2.UnpackLow(bb, bb), slope);
                if (bpp <= 8) Sse2.PackUnsignedSaturate(z.GetLower(), z.GetUpper()).CopyTo(row.Slice(x));
                else (f.BE ? Avx2.Shuffle(z.AsByte(), Pixels.Swap16Mask256) : z.AsByte()).CopyTo(row.Slice(2 * x));
                continue;
            }
            var r = ((v * incR) >> 16) + kR;
            var g = ((u * incGU) >> 16) + ((v * incGV) >> 16) + kG;
            var b = ((u * incB) >> 16) + kB;
            Vector256<int> p0 = default, p1 = default;
            for (int k = 0; k < 2; k++)
            {
                var ord = k == 0 ? Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3) : Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7);
                var y = Vector256.Create(ys.Slice(x + 8 * k, 8));
                var p = lr.Eval(y + vdr + Avx2.PermuteVar8x32(r, ord), cy, yb) + lg.Eval(y + vdg + Avx2.PermuteVar8x32(g, ord), cy, yb) +
                    lb.Eval(y + vdb + Avx2.PermuteVar8x32(b, ord), cy, yb);
                if (k == 0) p0 = p; else p1 = p;
            }
            var q = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p0, p1).AsInt64(), 0xD8);
            if (bpp <= 8) Sse2.PackUnsignedSaturate(q.GetLower().AsInt16(), q.GetUpper().AsInt16()).CopyTo(row.Slice(x));
            else (f.BE ? Avx2.Shuffle(q.AsByte(), Pixels.Swap16Mask256) : q.AsByte()).CopyTo(row.Slice(2 * x));
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Words(Vector256<int> a, Vector256<int> b) => Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsInt16();

    /// <summary>Stores 16 pixels of 32-bit RGB; the alpha byte takes the remaining position.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store32(Span<byte> d, Vector128<byte> r, Vector128<byte> g, Vector128<byte> b, Vector128<byte> a, int ro, int go, int bo)
    {
        Vector128<byte> c0, c1, c2, c3;
        if (ro == 0) (c0, c1, c2, c3) = (r, g, b, a);
        else if (bo == 0) (c0, c1, c2, c3) = (b, g, r, a);
        else if (ro == 1) (c0, c1, c2, c3) = (a, r, g, b);
        else (c0, c1, c2, c3) = (a, b, g, r);
        var l01 = Sse2.UnpackLow(c0, c1).AsUInt16();
        var h01 = Sse2.UnpackHigh(c0, c1).AsUInt16();
        var l23 = Sse2.UnpackLow(c2, c3).AsUInt16();
        var h23 = Sse2.UnpackHigh(c2, c3).AsUInt16();
        Sse2.UnpackLow(l01, l23).AsByte().CopyTo(d);
        Sse2.UnpackHigh(l01, l23).AsByte().CopyTo(d.Slice(16));
        Sse2.UnpackLow(h01, h23).AsByte().CopyTo(d.Slice(32));
        Sse2.UnpackHigh(h01, h23).AsByte().CopyTo(d.Slice(48));
    }

    /// <summary>Stores 16 pixels (48 bytes) of RGB24 (or BGR24 when <paramref name="rgb"/> is false).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store24(Span<byte> d, Vector128<byte> r, Vector128<byte> g, Vector128<byte> b, bool rgb)
    {
        var x = rgb ? r : b;
        var z = rgb ? b : r;
        const byte N = 0x80;
        d = d.Slice(0, 48);
        (Ssse3.Shuffle(x, Vector128.Create((byte)0, N, N, 1, N, N, 2, N, N, 3, N, N, 4, N, N, 5)) |
         Ssse3.Shuffle(g, Vector128.Create(N, 0, N, N, 1, N, N, 2, N, N, 3, N, N, 4, N, N)) |
         Ssse3.Shuffle(z, Vector128.Create(N, N, 0, N, N, 1, N, N, 2, N, N, 3, N, N, 4, N))).CopyTo(d);
        (Ssse3.Shuffle(x, Vector128.Create(N, N, 6, N, N, 7, N, N, 8, N, N, 9, N, N, 10, N)) |
         Ssse3.Shuffle(g, Vector128.Create((byte)5, N, N, 6, N, N, 7, N, N, 8, N, N, 9, N, N, 10)) |
         Ssse3.Shuffle(z, Vector128.Create(N, 5, N, N, 6, N, N, 7, N, N, 8, N, N, 9, N, N))).CopyTo(d.Slice(16));
        (Ssse3.Shuffle(x, Vector128.Create(N, 11, N, N, 12, N, N, 13, N, N, 14, N, N, 15, N, N)) |
         Ssse3.Shuffle(g, Vector128.Create(N, N, 11, N, N, 12, N, N, 13, N, N, 14, N, N, 15, N)) |
         Ssse3.Shuffle(z, Vector128.Create((byte)10, N, N, 11, N, N, 12, N, N, 13, N, N, 14, N, N, 15))).CopyTo(d.Slice(32));
    }
}
