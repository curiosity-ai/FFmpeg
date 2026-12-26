// Input conversion of libswscale/input.c: turns source rows into 8-bit or 16-bit component lines.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.SwScale;

/// <summary>
/// Reads one source row at a time. 8-bit YUV sources produce <c>byte</c> lines (often directly the frame memory),
/// every other source produces <c>ushort</c> lines.
/// </summary>
internal sealed class InputReader
{
    private enum Kind { Component, Rgb, Pal, Mono, Uyyvyy }

    private readonly FmtInfo _f;
    private readonly Kind _kind;
    private readonly Rgb2Yuv _m;
    private readonly ushort[] _r, _g, _b;
    private readonly ushort[] _floats = []; // a packed float row as 16-bit samples
    private readonly uint[]? _palYuv;
    private readonly int _rgbDepth; // depth after scaling (8..14 or 16)
    private readonly int _shR, _shG, _shB;
    private readonly bool _half;
    public readonly bool Is8;

    public InputReader(FmtInfo f, Rgb2Yuv matrix, int srcW, bool is8, bool half)
    {
        _f = f;
        _m = matrix;
        _half = half;
        Is8 = is8;
        if (f.IsFloat) _floats = new ushort[f.Desc.Comp.Length * srcW + 64];
        if (f.IsMono) _kind = Kind.Mono;
        else if (f.Fmt is Pal8 or Rgb8 or Bgr8 or Rgb4_byte or Bgr4_byte) _kind = Kind.Pal;
        else if (f.Fmt == Uyyvyy411) _kind = Kind.Uyyvyy;
        else if (f.IsAnyRgb)
        {
            _kind = Kind.Rgb;
            _rgbDepth = f.IsFloat ? 16 : Math.Max(f.Depth, 8);
            _shR = Math.Max(8 - f.Desc.Comp[0].Depth, 0);
            _shG = Math.Max(8 - f.Desc.Comp[1].Depth, 0);
            _shB = Math.Max(8 - f.Desc.Comp[2].Depth, 0);
        }
        int n = _kind == Kind.Rgb ? srcW + 64 : 0;
        _r = new ushort[n];
        _g = new ushort[n];
        _b = new ushort[n];
        if (_kind == Kind.Pal) _palYuv = new uint[256];
    }

    /// <summary>ff_update_palette (the pal_yuv half).</summary>
    public void BeginFrame(Frame src)
    {
        if (_kind != Kind.Pal) return;
        var pal = _f.Fmt == Pal8 ? src.Data(1) : default;
        for (int i = 0; i < 256; i++)
        {
            Palette.Entry(_f.Fmt, pal, i, out int r, out int g, out int b, out int a);
            int y = MathUtil.ClipUInt8((_m.RY * r + _m.GY * g + _m.BY * b + (33 << 14)) >> 15);
            int u = MathUtil.ClipUInt8((_m.RU * r + _m.GU * g + _m.BU * b + (257 << 14)) >> 15);
            int v = MathUtil.ClipUInt8((_m.RV * r + _m.GV * g + _m.BV * b + (257 << 14)) >> 15);
            _palYuv![i] = (uint)(y | u << 8 | v << 16 | a << 24);
        }
    }

    private static ReadOnlySpan<byte> Row(Frame f, int plane, int y) => f.Row(plane, y);

    // ----- 8-bit lines -----

    /// <summary>Returns the luma line; may point into the frame.</summary>
    public ReadOnlySpan<byte> Luma8(Frame src, int y, int w, Span<byte> buf)
    {
        if (_kind == Kind.Uyyvyy)
        {
            var s = Row(src, 0, y);
            for (int i = 0; i < w; i++) buf[i] = s[3 * (i >> 1) + 1 + (i & 1)];
            return buf;
        }
        return Comp8(src, _f.Desc.Comp[0], y, w, buf);
    }

    public ReadOnlySpan<byte> Alpha8(Frame src, int y, int w, Span<byte> buf) => Comp8(src, _f.Desc.Comp[^1], y, w, buf);

    public void Chroma8(Frame src, int y, int w, Span<byte> ub, Span<byte> vb, out ReadOnlySpan<byte> u, out ReadOnlySpan<byte> v)
    {
        var cu = _f.Desc.Comp[1];
        var cv = _f.Desc.Comp[2];
        if (cu.Step == 2 && cu.Plane == cv.Plane && Math.Min(cu.Offset, cv.Offset) == 0)
        {
            if (cu.Offset == 0) Pixels.Deinterleave(Row(src, cu.Plane, y), ub, vb, w);
            else Pixels.Deinterleave(Row(src, cu.Plane, y), vb, ub, w);
            u = ub;
            v = vb;
            return;
        }
        u = Comp8(src, cu, y, w, ub);
        v = Comp8(src, cv, y, w, vb);
    }

    private static ReadOnlySpan<byte> Comp8(Frame src, ComponentDescriptor c, int y, int w, Span<byte> buf)
    {
        var s = Row(src, c.Plane, y);
        if (c.Step == 1) return s;
        Pixels.Gather8(s, c.Offset, c.Step, buf, w);
        return buf;
    }

    // ----- 16-bit lines -----

    public void Luma16(Frame src, int y, int w, Span<ushort> dst)
    {
        switch (_kind)
        {
            case Kind.Mono:
            {
                var s = Row(src, 0, y);
                int inv = _f.Fmt == Monow ? 0xff : 0;
                for (int i = 0; i < w; i++) dst[i] = (ushort)((((s[i >> 3] ^ inv) >> (7 - (i & 7))) & 1) * 16383);
                break;
            }
            case Kind.Pal:
            {
                var s = Row(src, 0, y)[..w];
                var pal = _palYuv!;
                for (int i = 0; i < s.Length; i++) dst[i] = (ushort)((pal[s[i]] & 0xff) << 6);
                break;
            }
            case Kind.Rgb:
                if (FloatPlanes(src, y, w, dst, default)) break;
                LoadRgb(src, y, w, false);
                Matrix(w, _m.RY, _m.GY, _m.BY, 16, false, dst);
                break;
            default:
                Read16(src, _f.Desc.Comp[0], y, w, dst);
                break;
        }
    }

    public void Alpha16(Frame src, int y, int w, Span<ushort> dst)
    {
        if (_kind == Kind.Pal)
        {
            var s = Row(src, 0, y)[..w];
            var pal = _palYuv!;
            for (int i = 0; i < s.Length; i++) dst[i] = (ushort)(pal[s[i]] >> 24 << 6 | pal[s[i]] >> 26);
            return;
        }
        var c = _f.Desc.Comp[^1];
        Read16(src, c, y, w, dst);
        if (_kind != Kind.Rgb || _f.IsFloat) return;
        if (_f.Depth == 8)
        {
            if (_f.IsPlanar) for (int i = 0; i < w; i++) dst[i] = (ushort)(dst[i] << 6);
            else for (int i = 0; i < w; i++) dst[i] = (ushort)(dst[i] << 6 | dst[i] >> 2);
        }
        else if (_f.Depth < 14) for (int i = 0; i < w; i++) dst[i] = (ushort)(dst[i] << (14 - _f.Depth));
    }

    /// <summary>Reads a chroma line of width <paramref name="w"/> (already halved when the reader averages pairs).</summary>
    public void Chroma16(Frame src, int y, int w, Span<ushort> u, Span<ushort> v)
    {
        switch (_kind)
        {
            case Kind.Pal:
            {
                var s = Row(src, 0, y)[..w];
                var pal = _palYuv!;
                for (int i = 0; i < s.Length; i++)
                {
                    uint p = pal[s[i]];
                    u[i] = (ushort)((p >> 8 & 0xff) << 6);
                    v[i] = (ushort)((p >> 16 & 0xff) << 6);
                }
                break;
            }
            case Kind.Rgb:
                if (!_half && FloatPlanes(src, y, w, u, v)) break;
                LoadRgb(src, y, _half ? 2 * w : w, _half);
                Matrix(w, _m.RU, _m.GU, _m.BU, 128, _half && _rgbDepth < 16, u);
                Matrix(w, _m.RV, _m.GV, _m.BV, 128, _half && _rgbDepth < 16, v);
                break;
            default:
                Read16(src, _f.Desc.Comp[1], y, w, u);
                Read16(src, _f.Desc.Comp[2], y, w, v);
                break;
        }
    }

    private void LoadRgb(Frame src, int y, int w, bool half)
    {
        var c = _f.Desc.Comp;
        if (_f.IsFloat && !_f.IsPlanar) SplitFloat(src, y, w);
        else if (_f.Depth == 8 && !_f.IsPlanar && c[0].Step is 3 or 4)
            Pixels.Split8To16(Row(src, 0, y), c[0].Step, c[0].Offset, c[1].Offset, c[2].Offset, _r, _g, _b, w);
        else
        {
            if (!_f.IsPlanar && c[0].Step == 2 && c[0].Depth + c[1].Depth + c[2].Depth <= 16 && Avx2.IsSupported) { LoadFields(src, y, w, half); return; }
            Read16(src, c[0], y, w, _r);
            Read16(src, c[1], y, w, _g);
            Read16(src, c[2], y, w, _b);
        }
        if (_shR > 0) Shl(_r, w, _shR);
        if (_shG > 0) Shl(_g, w, _shG);
        if (_shB > 0) Shl(_b, w, _shB);
        if (half)
        {
            int round = _f.IsFloat ? 0 : 1; // the float readers truncate
            Halve(_r, w >> 1, _rgbDepth == 16, round);
            Halve(_g, w >> 1, _rgbDepth == 16, round);
            Halve(_b, w >> 1, _rgbDepth == 16, round);
        }
    }

    /// <summary>Loads one row of rgbf32, rgbaf32, rgbf16 or rgbaf16.</summary>
    private void SplitFloat(Frame src, int y, int w)
    {
        int n = _f.Desc.Comp.Length;
        FloatRows.ToUInt16(Row(src, 0, y), _floats, n * w, _f.IsFloat16, _f.BE);
        Span<ushort> r = _r.AsSpan(0, w), g = _g.AsSpan(0, w), b = _b.AsSpan(0, w);
        ReadOnlySpan<ushort> s = _floats.AsSpan(0, n * w);
        if (n == 4)
        {
            for (int i = 0; i < r.Length && s.Length >= 4; i++, s = s[4..]) (r[i], g[i], b[i]) = (s[0], s[1], s[2]);
            return;
        }
        for (int i = 0; i < r.Length && s.Length >= 3; i++, s = s[3..]) (r[i], g[i], b[i]) = (s[0], s[1], s[2]);
    }

    private static void Shl(Span<ushort> d, int w, int s)
    {
        d = d[..w];
        for (int i = 0; i < d.Length; i++) d[i] = (ushort)(d[i] << s);
    }

    /// <summary>All components of pixels of 12 to 16 bits at once, and the sums of two pixels if half is set. The buffers are padded by 64 samples, the rows are not.</summary>
    private void LoadFields(Frame src, int y, int w, bool half)
    {
        var s = Row(src, 0, y);
        bool be = _f.BE;
        var c = _f.Desc.Comp;
        var (ar, ag, ab) = (At(c[0]), At(c[1]), At(c[2]));
        Vector256<ushort> mr = Vector256.Create((ushort)((1 << c[0].Depth) - 1)), mg = Vector256.Create((ushort)((1 << c[1].Depth) - 1)), mb = Vector256.Create((ushort)((1 << c[2].Depth) - 1));
        Span<ushort> r = _r, g = _g, b = _b;
        int i = 0, shr = _shR, shg = _shG, shb = _shB;
        for (; i <= w - 32; i += 32)
        {
            var v0 = Vector256.Create(s.Slice(2 * i, 32));
            var v1 = Vector256.Create(s.Slice(2 * i + 32, 32));
            if (be) (v0, v1) = (Avx2.Shuffle(v0, Pixels.Swap16Mask256), Avx2.Shuffle(v1, Pixels.Swap16Mask256));
            Store(v0.AsUInt16(), v1.AsUInt16(), ar, mr, shr, half, r, i);
            Store(v0.AsUInt16(), v1.AsUInt16(), ag, mg, shg, half, g, i);
            Store(v0.AsUInt16(), v1.AsUInt16(), ab, mb, shb, half, b, i);
        }
        for (; i < w; i++)
        {
            int v = be ? BinaryPrimitives.ReadUInt16BigEndian(s[(2 * i)..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]);
            Put(r, (v >> ar & mr[0]) << shr);
            Put(g, (v >> ag & mg[0]) << shg);
            Put(b, (v >> ab & mb[0]) << shb);
        }

        void Put(Span<ushort> d, int v)
        {
            if (!half) d[i] = (ushort)v;
            else if ((i & 1) == 0) d[i >> 1] = (ushort)v;
            else d[i >> 1] += (ushort)v;
        }

        // the lowest bit of a component in the word; components of one byte have the offset of that byte
        int At(ComponentDescriptor d)
        {
            if (d.Shift + d.Depth > 8) return d.Shift;
            int at = d.Offset + (be ? 1 : 0);
            return 8 * (be ? 1 - at : at) + d.Shift;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(Vector256<ushort> v0, Vector256<ushort> v1, int at, Vector256<ushort> mask, int shift, bool half, Span<ushort> d, int i)
        {
            v0 = (v0 >>> at & mask) << shift;
            v1 = (v1 >>> at & mask) << shift;
            if (!half)
            {
                v0.CopyTo(d.Slice(i, 16));
                v1.CopyTo(d.Slice(i + 16, 16));
                return;
            }
            Avx2.Permute4x64(Avx2.HorizontalAdd(v0.AsInt16(), v1.AsInt16()).AsInt64(), 0xD8).AsUInt16().CopyTo(d.Slice(i / 2, 16));
        }
    }

    private static void Halve(ushort[] d, int n, bool average, int round)
    {
        int i = 0;
        if (average)
        {
            if (Avx2.IsSupported)
            {
                var low = Vector256.Create(0xffff);
                var rnd = Vector256.Create(round);
                for (; i < n; i += 16)
                {
                    var a = Vector256.Create(d.AsSpan(2 * i, 16)).AsInt32();
                    var b = Vector256.Create(d.AsSpan(2 * i + 16, 16)).AsInt32();
                    a = ((a & low) + (a >>> 16) + rnd) >>> 1;
                    b = ((b & low) + (b >>> 16) + rnd) >>> 1;
                    Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a, b).AsInt64(), 0xD8).AsUInt16().CopyTo(d.AsSpan(i));
                }
                return;
            }
            for (; i < n; i++) d[i] = (ushort)((d[2 * i] + d[2 * i + 1] + round) >> 1);
            return;
        }
        if (Avx2.IsSupported)
        {
            // the buffers are padded by 64 samples
            var one = Vector256.Create((short)1);
            for (; i < n; i += 16)
            {
                var a = Avx2.MultiplyAddAdjacent(Vector256.Create(d.AsSpan(2 * i, 16)).AsInt16(), one);
                var b = Avx2.MultiplyAddAdjacent(Vector256.Create(d.AsSpan(2 * i + 16, 16)).AsInt16(), one);
                Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a, b).AsInt64(), 0xD8).AsUInt16().CopyTo(d.AsSpan(i));
            }
            return;
        }
        for (; i < n; i++) d[i] = (ushort)(d[2 * i] + d[2 * i + 1]);
    }

    /// <summary>Applies one matrix row; <paramref name="bias8"/> is 16 for luma and 128 for chroma.</summary>
    private void Matrix(int w, int cr, int cg, int cb, int bias8, bool sums, Span<ushort> dst)
    {
        int n = _rgbDepth, sh, rnd;
        if (n == 16) (rnd, sh) = ((bias8 << 23) + (1 << 14), 15);
        else (rnd, sh) = ((bias8 << (15 + n - 8)) + (1 << n), n + 1);
        if (sums) { rnd <<= 1; sh++; }
        ReadOnlySpan<ushort> r = _r, g = _g, b = _b;
        int i = 0;
        if (Avx2.IsSupported && n <= 14)
        {
            var rg = Vector256.Create((ushort)cr | cg << 16).AsInt16();
            var bo = Vector256.Create((ushort)cb).AsInt32().AsInt16() & Vector256.Create(0xffff).AsInt16();
            var vr = Vector256.Create(rnd);
            for (; i <= w - 16; i += 16)
            {
                var a = Vector256.Create(r.Slice(i, 16)).AsInt16();
                var c = Vector256.Create(g.Slice(i, 16)).AsInt16();
                var e = Vector256.Create(b.Slice(i, 16)).AsInt16();
                var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a, c), rg) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(e, Vector256<short>.Zero), bo) + vr;
                var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a, c), rg) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(e, Vector256<short>.Zero), bo) + vr;
                Avx2.PackSignedSaturate(Shift.A(lo, sh), Shift.A(hi, sh)).AsUInt16().CopyTo(dst.Slice(i));
            }
        }
        else if (Avx2.IsSupported)
        {
            // 16-bit samples: unsigned 32-bit wrap-around arithmetic, always below 65536 after the shift
            if (IsWord(cr) && IsWord(cg) && IsWord(cb)) i = MatrixWords(w, cr, cg, cb, rnd, sh, dst);
            var vr = Vector256.Create(rnd);
            var mr = Vector256.Create(cr);
            var mg = Vector256.Create(cg);
            var mb = Vector256.Create(cb);
            var low = Vector256.Create(0xffff);
            for (; i <= w - 16; i += 16)
            {
                var (r0, r1) = Vector256.Widen(Vector256.Create(r.Slice(i, 16)));
                var (g0, g1) = Vector256.Widen(Vector256.Create(g.Slice(i, 16)));
                var (b0, b1) = Vector256.Widen(Vector256.Create(b.Slice(i, 16)));
                var x = Shift.A(r0.AsInt32() * mr + g0.AsInt32() * mg + b0.AsInt32() * mb + vr, sh) & low;
                var z = Shift.A(r1.AsInt32() * mr + g1.AsInt32() * mg + b1.AsInt32() * mb + vr, sh) & low;
                Avx2.Permute4x64(Avx2.PackUnsignedSaturate(x, z).AsInt64(), 0xD8).AsUInt16().CopyTo(dst.Slice(i));
            }
        }
        for (; i < w; i++) dst[i] = (ushort)((cr * r[i] + cg * g[i] + cb * b[i] + rnd) >> sh);
    }

    private static bool IsWord(int v) => v is > short.MinValue and <= short.MaxValue;

    /// <summary>Luma (one output) or chroma (two) of a row of gbrpf32le without the way over 16-bit samples: the results of LoadRgb and <see cref="Matrix"/>.</summary>
    private bool FloatPlanes(Frame src, int y, int w, Span<ushort> d0, Span<ushort> d1)
    {
        if (!Avx2.IsSupported || w < 16 || !_f.IsFloat || _f.IsFloat16 || !_f.IsPlanar || _f.BE) return false;
        bool chroma = !d1.IsEmpty;
        var (r0, g0, b0) = chroma ? (_m.RU, _m.GU, _m.BU) : (_m.RY, _m.GY, _m.BY);
        var (r1, g1, b1) = (_m.RV, _m.GV, _m.BV);
        if (!IsWord(r0) || !IsWord(g0) || !IsWord(b0) || !IsWord(r1) || !IsWord(g1) || !IsWord(b1)) return false;
        var c = _f.Desc.Comp;
        ReadOnlySpan<byte> r = Row(src, c[0].Plane, y)[..(4 * w)], g = Row(src, c[1].Plane, y)[..(4 * w)], b = Row(src, c[2].Plane, y)[..(4 * w)];
        int bias = ((chroma ? 128 : 16) << 23) + (1 << 14);
        // samples minus 32768 fit in the signed words of pmaddwd
        var (rg0, bo0, rnd0) = (Vector256.Create((ushort)r0 | g0 << 16), Vector256.Create((int)(ushort)b0), Vector256.Create(bias + 32768 * (r0 + g0 + b0)));
        var (rg1, bo1, rnd1) = (Vector256.Create((ushort)r1 | g1 << 16), Vector256.Create((int)(ushort)b1), Vector256.Create(bias + 32768 * (r1 + g1 + b1)));
        d0 = d0[..w];
        if (chroma) d1 = d1[..w];
        for (int i = 0; ; i = Math.Min(i + 16, w - 16))
        {
            FloatRows.Words(r, g, b, i, out var x0, out var z0);
            FloatRows.Words(r, g, b, i + 8, out var x1, out var z1);
            Pack(Line(x0, z0, rg0, bo0, rnd0), Line(x1, z1, rg0, bo0, rnd0)).CopyTo(d0.Slice(i, 16));
            if (chroma) Pack(Line(x0, z0, rg1, bo1, rnd1), Line(x1, z1, rg1, bo1, rnd1)).CopyTo(d1.Slice(i, 16));
            if (i == w - 16) return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Line(Vector256<short> rg, Vector256<short> b, Vector256<int> crg, Vector256<int> cb, Vector256<int> rnd) =>
            (Avx2.MultiplyAddAdjacent(rg, crg.AsInt16()) + Avx2.MultiplyAddAdjacent(b, cb.AsInt16()) + rnd) << 1 >>> 16;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<ushort> Pack(Vector256<int> a, Vector256<int> b) => Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a, b).AsInt64(), 0xD8).AsUInt16();
    }

    /// <summary>Whole vectors of <see cref="Matrix"/> for 16-bit samples: made signed by subtracting 32768, so that pmaddwd can multiply them.</summary>
    private int MatrixWords(int w, int cr, int cg, int cb, int rnd, int sh, Span<ushort> dst)
    {
        ReadOnlySpan<ushort> r = _r, g = _g, b = _b;
        int i = 0, rg = (ushort)cr | cg << 16, bo = (ushort)cb;
        rnd += 32768 * (cr + cg + cb);
        if (Avx512BW.IsSupported)
        {
            var (crg, cbo, vr, flip, low) = (Vector512.Create(rg).AsInt16(), Vector512.Create(bo).AsInt16(), Vector512.Create(rnd), Vector512.Create((ushort)0x8000), Vector512.Create(0xffff));
            for (; i <= w - 32; i += 32)
            {
                var x = (Vector512.Create(r.Slice(i, 32)) ^ flip).AsInt16();
                var y = (Vector512.Create(g.Slice(i, 32)) ^ flip).AsInt16();
                var z = (Vector512.Create(b.Slice(i, 32)) ^ flip).AsInt16();
                var lo = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(x, y), crg) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(z, default), cbo) + vr;
                var hi = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(x, y), crg) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(z, default), cbo) + vr;
                Avx512BW.PackUnsignedSaturate(lo >> sh & low, hi >> sh & low).CopyTo(dst.Slice(i, 32));
            }
        }
        var (rg2, bo2, vr2, flip2, low2) = (Vector256.Create(rg).AsInt16(), Vector256.Create(bo).AsInt16(), Vector256.Create(rnd), Vector256.Create((ushort)0x8000), Vector256.Create(0xffff));
        for (; i <= w - 16; i += 16)
        {
            var x = (Vector256.Create(r.Slice(i, 16)) ^ flip2).AsInt16();
            var y = (Vector256.Create(g.Slice(i, 16)) ^ flip2).AsInt16();
            var z = (Vector256.Create(b.Slice(i, 16)) ^ flip2).AsInt16();
            var lo = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(x, y), rg2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(z, default), bo2) + vr2;
            var hi = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(x, y), rg2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(z, default), bo2) + vr2;
            Avx2.PackUnsignedSaturate(Shift.A(lo, sh) & low2, Shift.A(hi, sh) & low2).CopyTo(dst.Slice(i, 16));
        }
        return i;
    }

    /// <summary>av_read_image_line for one component, without the depth mask on byte-aligned 16-bit data.</summary>
    private void Read16(Frame src, ComponentDescriptor c, int y, int w, Span<ushort> dst)
    {
        var s = Row(src, c.Plane, y);
        bool be = _f.BE;
        int i = 0;
        if (_f.IsFloat)
        {
            int size = _f.IsFloat16 ? 2 : 4, n = c.Step / size, k = c.Offset / size;
            if (n == 1) { FloatRows.ToUInt16(s, dst, w, size == 2, be); return; }
            FloatRows.ToUInt16(s, _floats, n * w, size == 2, be);
            ReadOnlySpan<ushort> f = _floats.AsSpan(0, n * w);
            for (; i < w; i++, k += n) dst[i] = f[k];
            return;
        }
        if (c.Shift + c.Depth <= 8)
        {
            int off = c.Offset + (be ? 1 : 0), mask = (1 << c.Depth) - 1;
            if (c.Step == 1 && c.Shift == 0 && c.Depth == 8)
            {
                Pixels.Widen(s, dst, w);
                return;
            }
            if (c.Step == 2)
            {
                // the fields of pixels with 12, 15 or 16 bits
                var field = Vector256.Create((ushort)mask);
                for (; i <= w - 16; i += 16) (Vector256.Create(s.Slice(2 * i, 32)).AsUInt16() >>> 8 * off + c.Shift & field).CopyTo(dst.Slice(i));
            }
            for (int p = off + i * c.Step; i < w; i++, p += c.Step) dst[i] = (ushort)(s[p] >> c.Shift & mask);
            return;
        }
        if (c.Step == 2 && c.Offset == 0)
        {
            // planar 9..16 bit and 5-6-5 style green
            if (Avx2.IsSupported)
            {
                var swap = Pixels.Swap16Mask256;
                var sh = Vector128.CreateScalar((ushort)c.Shift);
                var m = Vector256.Create((ushort)((1 << c.Depth) - 1));
                bool masked = _kind == Kind.Rgb && !_f.IsPlanar;
                for (; i <= w - 16; i += 16)
                {
                    var v = Vector256.Create(s.Slice(2 * i, 32));
                    if (be) v = Avx2.Shuffle(v, swap);
                    var x = Avx2.ShiftRightLogical(v.AsUInt16(), sh);
                    if (masked) x &= m;
                    x.CopyTo(dst.Slice(i));
                }
            }
        }
        if (Avx2.IsSupported && c.Step == 8 && c.Shift == 0 && c.Depth == 16)
        {
            var pick = c.Offset == 0 ? 0 : 8 * c.Offset;
            for (; i <= w - 16 && s.Length >= 8 * i + 128; i += 16)
            {
                var a0 = Word(s.Slice(8 * i, 32), pick);
                var a1 = Word(s.Slice(8 * i + 32, 32), pick);
                var a2 = Word(s.Slice(8 * i + 64, 32), pick);
                var a3 = Word(s.Slice(8 * i + 96, 32), pick);
                // qwords 0 1 | 2 3 per source -> packed dwords -> words
                var x = Avx2.PackUnsignedSaturate(a0.AsInt32(), a1.AsInt32()); // a0q0 a0q1 a1q0 a1q1 with zero words between
                var z = Avx2.PackUnsignedSaturate(a2.AsInt32(), a3.AsInt32());
                var q = Avx2.PackUnsignedSaturate(x.AsInt32(), z.AsInt32()).AsInt32();
                var v = Avx2.PermuteVar8x32(q, Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7)).AsByte();
                if (be) v = Avx2.Shuffle(v, Pixels.Swap16Mask256);
                v.AsUInt16().CopyTo(dst.Slice(i));
            }
            static Vector256<ulong> Word(ReadOnlySpan<byte> p, int shift) =>
                Avx2.ShiftRightLogical(Vector256.Create(p).AsUInt64(), Vector128.CreateScalar((ulong)shift)) & Vector256.Create(0xffffUL);
        }
        // packed RGB fields need the mask; everything else is used as stored, like the C readers
        int fieldMask = c.Shift != 0 && c.Shift + c.Depth < 16 || c.Step == 4 && c.Depth == 10 || (_kind == Kind.Rgb && !_f.IsPlanar) ? (1 << c.Depth) - 1 : 0xffff;
        if (Avx2.IsSupported && c.Step == 4 && c.Offset <= 2)
        {
            // interleaved chroma and pixels of two words
            Vector256<uint> low = Vector256.Create(0xffffu);
            var m = Vector256.Create((ushort)fieldMask);
            Vector128<uint> pick = Vector128.CreateScalar(8u * (uint)c.Offset);
            var shift = Vector128.CreateScalar((ushort)c.Shift);
            for (; i <= w - 16 && s.Length >= 4 * i + 64; i += 16)
            {
                var r = s.Slice(4 * i, 64);
                var a = Avx2.ShiftRightLogical(Vector256.Create(r).AsUInt32(), pick) & low;
                var b = Avx2.ShiftRightLogical(Vector256.Create(r[32..]).AsUInt32(), pick) & low;
                var v = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(a.AsInt32(), b.AsInt32()).AsUInt64(), 0xD8).AsByte();
                if (be) v = Avx2.Shuffle(v, Pixels.Swap16Mask256);
                (Avx2.ShiftRightLogical(v.AsUInt16(), shift) & m).CopyTo(dst.Slice(i));
            }
        }
        if (c.Step == 6 && c.Shift == 0 && c.Depth == 16)
        {
            var o = s[c.Offset..];
            for (; i <= w - 8 && 6 * i + 48 <= o.Length; i += 8) Pixels.EveryThirdWord(o.Slice(6 * i, 48), be).CopyTo(dst.Slice(i));
        }
        for (int p = c.Offset + i * c.Step; i < w; i++, p += c.Step)
        {
            int v = be ? BinaryPrimitives.ReadUInt16BigEndian(s[p..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[p..]);
            dst[i] = (ushort)(v >> c.Shift & fieldMask);
        }
    }
}

/// <summary>Palette expansion shared by the scaler input and the pal-to-RGB converters.</summary>
internal static class Palette
{
    public static void Entry(PixelFormat f, ReadOnlySpan<byte> pal, int i, out int r, out int g, out int b, out int a)
    {
        a = 0xff;
        switch (f)
        {
            case Pal8:
                uint p = BinaryPrimitives.ReadUInt32LittleEndian(pal[(4 * i)..]);
                a = (int)(p >> 24);
                r = (int)(p >> 16 & 0xff);
                g = (int)(p >> 8 & 0xff);
                b = (int)(p & 0xff);
                break;
            case Rgb8: r = (i >> 5) * 36; g = (i >> 2 & 7) * 36; b = (i & 3) * 85; break;
            case Bgr8: b = (i >> 6) * 85; g = (i >> 3 & 7) * 36; r = (i & 7) * 36; break;
            case Rgb4_byte: r = (i >> 3) * 255; g = (i >> 1 & 3) * 85; b = (i & 1) * 255; break;
            case Bgr4_byte: b = (i >> 3) * 255; g = (i >> 1 & 3) * 85; r = (i & 1) * 255; break;
            default: r = g = b = i; break;
        }
    }
}
