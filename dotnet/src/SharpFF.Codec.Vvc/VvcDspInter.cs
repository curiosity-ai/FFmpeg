// Port of libavcodec/vvc/inter_template.c and h26x/h2656_inter_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.CPort;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.Vvc.Vvc;

namespace SharpFF.Codec.Vvc;

/// <summary>Inter prediction. Intermediate blocks have rows of <see cref="Vvc.MAX_PB_SIZE"/> samples.</summary>
internal sealed partial class VvcDsp<P>
{
    private const int BorderExt = 1, BdofStride = 16, BdofMin = 4, ProfSize = 4;
    private const int ScaledStride = 80 + 128 + 64;

    private readonly short[] _put = new short[2 * (MAX_PB_SIZE + 8) * MAX_PB_SIZE];
    private readonly short[] _hv = new short[2 * (MAX_PB_SIZE + 8) * MAX_PB_SIZE];
    private readonly short[] _gh0 = new short[2 * 256 + 32], _gv0 = new short[2 * 256 + 32], _gh1 = new short[2 * 256 + 32], _gv1 = new short[2 * 256 + 32];
    private int[]? _scaled;

    private static int InterShift { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Max(2, 14 - P.Depth); }
    private static int Shift1 { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Min(4, P.Depth - 8); }

    // ------------------------------------------------------------------ interpolation

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Fir(Pix<P> s, int x, int stride, HPtr<sbyte> f, int chroma) => chroma != 0
        ? f[0] * s[x - stride] + f[1] * s[x] + f[2] * s[x + stride] + f[3] * s[x + 2 * stride]
        : f[0] * s[x - 3 * stride] + f[1] * s[x - 2 * stride] + f[2] * s[x - stride] + f[3] * s[x] +
          f[4] * s[x + stride] + f[5] * s[x + 2 * stride] + f[6] * s[x + 3 * stride] + f[7] * s[x + 4 * stride];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Fir(Tmp<P> s, int x, int stride, HPtr<sbyte> f, int chroma) => chroma != 0
        ? f[0] * s[x - stride] + f[1] * s[x] + f[2] * s[x + stride] + f[3] * s[x + 2 * stride]
        : f[0] * s[x - 3 * stride] + f[1] * s[x - 2 * stride] + f[2] * s[x - stride] + f[3] * s[x] +
          f[4] * s[x + stride] + f[5] * s[x + 2 * stride] + f[6] * s[x + 3 * stride] + f[7] * s[x + 4 * stride];

    internal override void Put(int chroma, int idx, int my, int mx, HPtr<short> dst, HPtr<byte> src, int srcStride, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w) =>
        Interpolate(new Tmp<P>(dst), new Pix<P>(src), srcStride >> P.Size - 1, h, hf, vf, w, chroma, mx, my);

    private void Interpolate(Tmp<P> dst, Pix<P> src, int stride, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w, int chroma, int mx, int my)
    {
        if (Simd256)
        {
            InterpolateAvx2(dst.A, dst.O, src.A, src.O, stride << P.Size - 1, h, Filter(hf, chroma != 0), Filter(vf, chroma != 0), w, chroma != 0, mx, my);
            return;
        }
        if ((mx | my) == 0)
        {
            for (int y = 0; y < h; y++, src += stride, dst += MAX_PB_SIZE)
                for (int x = 0; x < w; x++) dst[x] = src[x] << InterShift;
        }
        else if (my == 0)
        {
            for (int y = 0; y < h; y++, src += stride, dst += MAX_PB_SIZE)
                for (int x = 0; x < w; x++) dst[x] = Fir(src, x, 1, hf, chroma) >> Shift1;
        }
        else if (mx == 0)
        {
            for (int y = 0; y < h; y++, src += stride, dst += MAX_PB_SIZE)
                for (int x = 0; x < w; x++) dst[x] = Fir(src, x, stride, vf, chroma) >> Shift1;
        }
        else
        {
            int before = chroma != 0 ? 1 : 3, extra = chroma != 0 ? 3 : 7;
            var tmp = new Tmp<P>(_hv);
            src -= before * stride;
            for (int y = 0; y < h + extra; y++, src += stride, tmp += MAX_PB_SIZE)
                for (int x = 0; x < w; x++) tmp[x] = Fir(src, x, 1, hf, chroma) >> Shift1;
            tmp = new Tmp<P>(_hv) + before * MAX_PB_SIZE;
            for (int y = 0; y < h; y++, tmp += MAX_PB_SIZE, dst += MAX_PB_SIZE)
                for (int x = 0; x < w; x++) dst[x] = Fir(tmp, x, MAX_PB_SIZE, vf, chroma) >> 6;
        }
    }

    internal override void PutUni(int chroma, int idx, int my, int mx, HPtr<byte> _dst, int dstStride, HPtr<byte> _src, int srcStride, int h,
        HPtr<sbyte> hf, HPtr<sbyte> vf, int w)
    {
        if ((mx | my) == 0)
        {
            for (int y = 0; y < h; y++, _dst += dstStride, _src += srcStride) _src.Span(w << P.Size - 1).CopyTo(_dst.Span(w << P.Size - 1));
            return;
        }
        var tmp = new Tmp<P>(_put);
        Interpolate(tmp, new Pix<P>(_src), srcStride >> P.Size - 1, h, hf, vf, w, chroma, mx, my);
        Round(new Pix<P>(_dst), dstStride >> P.Size - 1, tmp, w, h);
    }

    internal override void PutUniW(int chroma, int idx, int my, int mx, HPtr<byte> _dst, int dstStride, HPtr<byte> _src, int srcStride, int h, int denom, int wx, int ox,
        HPtr<sbyte> hf, HPtr<sbyte> vf, int w)
    {
        var tmp = new Tmp<P>(_put);
        Interpolate(tmp, new Pix<P>(_src), srcStride >> P.Size - 1, h, hf, vf, w, chroma, mx, my);
        RoundWeighted(new Pix<P>(_dst), dstStride >> P.Size - 1, tmp, w, h, denom, wx, ox);
    }

    private static void Round(Pix<P> dst, int dstStride, Tmp<P> src, int w, int h)
    {
        int shift = InterShift, offset = 1 << (shift - 1);
        if (Simd256)
        {
            RoundAvx2(dst.A, dst.O, dstStride << P.Size - 1, src.A, src.O, w, h);
            return;
        }
        for (int y = 0; y < h; y++, src += MAX_PB_SIZE, dst += dstStride)
            for (int x = 0; x < w; x++) dst[x] = Clip((src[x] + offset) >> shift);
    }

    private static void RoundWeighted(Pix<P> dst, int dstStride, Tmp<P> src, int w, int h, int denom, int wx, int ox)
    {
        int shift = denom + InterShift, offset = 1 << (shift - 1);
        ox *= 1 << (P.Depth - 8);
        if (Simd256)
        {
            RoundWeightedAvx2(dst.A, dst.O, dstStride << P.Size - 1, src.A, src.O, w, h, wx, offset, shift, ox);
            return;
        }
        for (int y = 0; y < h; y++, src += MAX_PB_SIZE, dst += dstStride)
            for (int x = 0; x < w; x++) dst[x] = Clip(((src[x] * wx + offset) >> shift) + ox);
    }

    // ------------------------------------------------------------------ reference picture resampling

    private void Scale(Tmp<P> dst, HPtr<byte> _src, int srcStride, int srcHeight, int x0, int y0, int dx, int dy, int h, HPtr<sbyte> hf, HPtr<sbyte> vf, int w, int chroma)
    {
        int taps = chroma != 0 ? 4 : 8, extra = chroma != 0 ? 3 : 7, before = chroma != 0 ? 1 : 3;
        int shiftX = 6 - chroma, bits = 4 + chroma;
        int px = SCALED_INT(x0), py = SCALED_INT(y0);
        int rows = srcHeight + extra;
        if (Simd256)
        {
            ScaleAvx2(dst.A, dst.O, _src.A!, _src.O, srcStride, rows, x0, y0, dx, dy, h, hf, vf, w, chroma != 0);
            return;
        }
        srcStride >>= P.Size - 1;
        if (_scaled is null || _scaled.Length < rows * w) _scaled = new int[Math.Max(rows * w, 128 * 320)];
        int[] tmp = _scaled;
        for (int i = 0; i < w; i++)
        {
            int tx = x0 + dx * i, x = SCALED_INT(tx) - px;
            var filter = hf + ZeroExtend(tx >> shiftX, bits) * taps;
            var src = new Pix<P>(_src) - before * srcStride;
            for (int j = 0; j < rows; j++, src += srcStride) tmp[i * rows + j] = Fir(src, x, 1, filter, chroma) >> Shift1;
        }
        for (int i = 0; i < h; i++, dst += MAX_PB_SIZE)
        {
            int ty = y0 + dy * i, y = SCALED_INT(ty) - py;
            var filter = (vf + ZeroExtend(ty >> shiftX, bits) * taps).Span(taps);
            for (int j = 0; j < w; j++)
            {
                var s = tmp.AsSpan(j * rows + y, taps);
                int sum = 0;
                for (int k = 0; k < s.Length; k++) sum += s[k] * filter[k];
                dst[j] = sum >> 6;
            }
        }
    }

    internal override void PutScaled(int chroma, int idx, HPtr<short> dst, HPtr<byte> src, int srcStride, int srcHeight, int x, int y, int dx, int dy, int h,
        HPtr<sbyte> hf, HPtr<sbyte> vf, int w) => Scale(new Tmp<P>(dst), src, srcStride, srcHeight, x, y, dx, dy, h, hf, vf, w, chroma);

    internal override void PutUniScaled(int chroma, int idx, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int srcHeight, int x, int y, int dx, int dy, int h,
        HPtr<sbyte> hf, HPtr<sbyte> vf, int w)
    {
        Scale(new Tmp<P>(_put), src, srcStride, srcHeight, x, y, dx, dy, h, hf, vf, w, chroma);
        Round(new Pix<P>(dst), dstStride >> P.Size - 1, new Tmp<P>(_put), w, h);
    }

    internal override void PutUniWScaled(int chroma, int idx, HPtr<byte> dst, int dstStride, HPtr<byte> src, int srcStride, int srcHeight, int x, int y, int dx, int dy, int h,
        int denom, int wx, int ox, HPtr<sbyte> hf, HPtr<sbyte> vf, int w)
    {
        Scale(new Tmp<P>(_put), src, srcStride, srcHeight, x, y, dx, dy, h, hf, vf, w, chroma);
        RoundWeighted(new Pix<P>(dst), dstStride >> P.Size - 1, new Tmp<P>(_put), w, h, denom, wx, ox);
    }

    // ------------------------------------------------------------------ combining predictions

    internal override void Avg(HPtr<byte> _dst, int dstStride, HPtr<short> _src0, HPtr<short> _src1, int w, int h)
    {
        if (Simd256)
        {
            AvgAvx2(_dst.A!, _dst.O, dstStride, _src0.A!, _src0.O, _src1.A!, _src1.O, w, h);
            return;
        }
        Tmp<P> a = new(_src0), b = new(_src1);
        var dst = new Pix<P>(_dst);
        dstStride >>= P.Size - 1;
        int shift = Math.Max(3, 15 - P.Depth), offset = 1 << (shift - 1);
        for (int y = 0; y < h; y++, a += MAX_PB_SIZE, b += MAX_PB_SIZE, dst += dstStride)
            for (int x = 0; x < w; x++) dst[x] = Clip((a[x] + b[x] + offset) >> shift);
    }

    internal override void WAvg(HPtr<byte> _dst, int dstStride, HPtr<short> _src0, HPtr<short> _src1, int w, int h, int denom, int w0, int w1, int o)
    {
        Tmp<P> a = new(_src0), b = new(_src1);
        var dst = new Pix<P>(_dst);
        dstStride >>= P.Size - 1;
        int shift = denom + Math.Max(3, 15 - P.Depth), offset = (o * (1 << (P.Depth - 8)) + 1) * (1 << (shift - 1));
        if (Simd256)
        {
            WAvgAvx2(_dst.A!, _dst.O, dstStride << P.Size - 1, _src0.A!, _src0.O, _src1.A!, _src1.O, w, h, w0, w1, offset, shift);
            return;
        }
        for (int y = 0; y < h; y++, a += MAX_PB_SIZE, b += MAX_PB_SIZE, dst += dstStride)
            for (int x = 0; x < w; x++) dst[x] = Clip((a[x] * w0 + b[x] * w1 + offset) >> shift);
    }

    internal override void PutCiip(HPtr<byte> _dst, int dstStride, int w, int h, HPtr<byte> _inter, int interStride, int intraWeight)
    {
        Pix<P> dst = new(_dst), inter = new(_inter);
        int interWeight = 4 - intraWeight;
        if (Simd256)
        {
            Vector256<short> intraW = Vector256.Create((short)intraWeight), interW = Vector256.Create((short)interWeight), two = Vector256.Create((short)2);
            for (int y = 0, d = dst.O, i = inter.O; y < h; y++, d += dstStride, i += interStride)
                for (int x = 0; x < w; x += 16)
                    StoreClipped(dst.A, d + x * P.Size, (Load(dst.A, d + x * P.Size) * intraW + Load(inter.A, i + x * P.Size) * interW + two) >> 2, w - x);
            return;
        }
        for (int y = 0; y < h; y++, dst += dstStride >> P.Size - 1, inter += interStride >> P.Size - 1)
            for (int x = 0; x < w; x++) dst[x] = (dst[x] * intraWeight + inter[x] * interWeight + 2) >> 2;
    }

    internal override void PutGpm(HPtr<byte> _dst, int dstStride, int w, int h, HPtr<short> _src0, HPtr<short> _src1, HPtr<byte> weights, int stepX, int stepY)
    {
        if (Simd256)
        {
            GpmAvx2(_dst.A!, _dst.O, dstStride, w, h, _src0.A!, _src0.O, _src1.A!, _src1.O, weights, stepX, stepY);
            return;
        }
        Tmp<P> a = new(_src0), b = new(_src1);
        var dst = new Pix<P>(_dst);
        dstStride >>= P.Size - 1;
        int shift = Math.Max(5, 17 - P.Depth), offset = 1 << (shift - 1);
        for (int y = 0; y < h; y++, a += MAX_PB_SIZE, b += MAX_PB_SIZE, dst += dstStride, weights += stepY)
            for (int x = 0; x < w; x++)
            {
                int k = weights[x * stepX];
                dst[x] = Clip((a[x] * k + b[x] * (8 - k) + offset) >> shift);
            }
    }

    // ------------------------------------------------------------------ 8.5.6.3.3 integer samples, BDOF and PROF

    private static void BdofFetchSamples(HPtr<short> _dst, HPtr<byte> _src, int srcStride, int xFrac, int yFrac, int w, int h)
    {
        srcStride >>= P.Size - 1;
        var src = new Pix<P>(_src) + ((xFrac >> 3) - 1) + ((yFrac >> 3) - 1) * srcStride;
        var dst = new Tmp<P>(_dst) - 1 - MAX_PB_SIZE;
        int bw = w + 2 * BorderExt;
        for (int i = 0; i < bw; i++) dst[i] = src[i] << InterShift;
        for (int i = 0; i < h; i++)
        {
            dst += MAX_PB_SIZE;
            src += srcStride;
            dst[0] = src[0] << InterShift;
            dst[1 + w] = src[1 + w] << InterShift;
        }
        dst += MAX_PB_SIZE;
        src += srcStride;
        for (int i = 0; i < bw; i++) dst[i] = src[i] << InterShift;
    }

    internal override void ProfFetch(HPtr<short> dst, HPtr<byte> src, int srcStride, HPtr<sbyte> hf, HPtr<sbyte> vf, int xFrac, int yFrac)
    {
        if (Simd256)
        {
            ProfFetchAvx2(dst.A!, dst.O, src.A!, src.O, srcStride, hf, vf, xFrac, yFrac);
            return;
        }
        Put(0, 1, yFrac, xFrac, dst, src, srcStride, ProfSize, hf, vf, ProfSize);
        BdofFetchSamples(dst, src, srcStride, xFrac, yFrac, ProfSize, ProfSize);
    }

    private static void Gradient(Tmp<P> gh, Tmp<P> gv, int gStride, Tmp<P> src, int w, int h)
    {
        for (int y = 0; y < h; y++, gh += gStride, gv += gStride, src += MAX_PB_SIZE)
            for (int x = 0; x < w; x++)
            {
                gh[x] = (src[x + 1] >> 6) - (src[x - 1] >> 6);
                gv[x] = (src[x + MAX_PB_SIZE] >> 6) - (src[x - MAX_PB_SIZE] >> 6);
            }
    }

    /// <summary>Prediction refinement with optical flow: the refined 4x4 block in <paramref name="res"/>.</summary>
    private void Prof(Span<int> res, Tmp<P> src, HPtr<short> diffX, HPtr<short> diffY)
    {
        int limit = 1 << Math.Max(13, P.Depth + 1);
        Tmp<P> gh = new(_gh0), gv = new(_gv0);
        Gradient(gh, gv, ProfSize, src, ProfSize, ProfSize);
        for (int y = 0, o = 0; y < ProfSize; y++, src += MAX_PB_SIZE)
            for (int x = 0; x < ProfSize; x++, o++)
                res[o] = src[x] + Math.Clamp(gh[o] * diffX[o] + gv[o] * diffY[o], -limit, limit - 1);
    }

    internal override void ApplyProf(HPtr<short> _dst, HPtr<short> src, HPtr<short> diffX, HPtr<short> diffY)
    {
        if (Simd256)
        {
            Prof4x4(src.A!, src.O, diffX, diffY, out var r01, out var r23);
            Vector128<short> v0 = Narrow8(r01), v2 = Narrow8(r23);
            Store(_dst.A!, _dst.O, v0);
            Store(_dst.A!, _dst.O + S, Vector128.Shuffle(v0.AsInt64(), Vector128.Create(1L, 1)).AsInt16());
            Store(_dst.A!, _dst.O + 2 * S, v2);
            Store(_dst.A!, _dst.O + 3 * S, Vector128.Shuffle(v2.AsInt64(), Vector128.Create(1L, 1)).AsInt16());
            return;
        }
        InlineArray16<int> rBuf = default;
        Span<int> r = rBuf;
        Prof(r, new Tmp<P>(src), diffX, diffY);
        var dst = new Tmp<P>(_dst);
        for (int i = 0; i < 16; i++) dst[(i >> 2) * MAX_PB_SIZE + (i & 3)] = r[i];
    }

    internal override void ApplyProfUni(HPtr<byte> _dst, int dstStride, HPtr<short> src, HPtr<short> diffX, HPtr<short> diffY)
    {
        if (Simd256)
        {
            Prof4x4(src.A!, src.O, diffX, diffY, out var r01, out var r23);
            var add = Vector256.Create(1 << (13 - P.Depth));
            Store4x4(_dst.A!, _dst.O, dstStride, (r01 + add) >> (14 - P.Depth), (r23 + add) >> (14 - P.Depth));
            return;
        }
        InlineArray16<int> rBuf = default;
        Span<int> r = rBuf;
        Prof(r, new Tmp<P>(src), diffX, diffY);
        var dst = new Pix<P>(_dst);
        int shift = InterShift, offset = 1 << (shift - 1);
        dstStride >>= P.Size - 1;
        for (int i = 0; i < 16; i++) dst[(i >> 2) * dstStride + (i & 3)] = Clip((r[i] + offset) >> shift);
    }

    internal override void ApplyProfUniW(HPtr<byte> _dst, int dstStride, HPtr<short> src, HPtr<short> diffX, HPtr<short> diffY, int denom, int wx, int ox)
    {
        if (Simd256)
        {
            int sh = denom + 14 - P.Depth;
            Vector256<int> w = Vector256.Create(wx), add = Vector256.Create(1 << (sh - 1)), o = Vector256.Create(ox << (P.Depth - 8));
            Prof4x4(src.A!, src.O, diffX, diffY, out var r01, out var r23);
            Store4x4(_dst.A!, _dst.O, dstStride, ((r01 * w + add) >> sh) + o, ((r23 * w + add) >> sh) + o);
            return;
        }
        InlineArray16<int> rBuf = default;
        Span<int> r = rBuf;
        Prof(r, new Tmp<P>(src), diffX, diffY);
        var dst = new Pix<P>(_dst);
        int shift = denom + InterShift, offset = 1 << (shift - 1);
        ox *= 1 << (P.Depth - 8);
        dstStride >>= P.Size - 1;
        for (int i = 0; i < 16; i++) dst[(i >> 2) * dstStride + (i & 3)] = Clip(((r[i] * wx + offset) >> shift) + ox);
    }

    private static void DeriveBdof(Tmp<P> s0, Tmp<P> s1, bool padLeft, bool padTop, bool padRight, bool padBottom, Tmp<P> gh0, Tmp<P> gh1, Tmp<P> gv0, Tmp<P> gv1,
        out int vx, out int vy)
    {
        const int Limit = 15;
        int sgx2 = 0, sgy2 = 0, sgxgy = 0, sgxdi = 0, sgydi = 0;
        for (int y = -1; y < BdofMin + 1; y++)
        {
            int dy = y + (padTop && y < 0 ? 1 : 0) - (padBottom && y == BdofMin ? 1 : 0);
            Tmp<P> a = s0 + dy * MAX_PB_SIZE, b = s1 + dy * MAX_PB_SIZE;
            for (int x = -1; x < BdofMin + 1; x++)
            {
                int dx = x + (padLeft && x < 0 ? 1 : 0) - (padRight && x == BdofMin ? 1 : 0);
                int diff = (a[dx] >> 4) - (b[dx] >> 4);
                int idx = BdofStride * dy + dx;
                int th = (gh0[idx] + gh1[idx]) >> 1, tv = (gv0[idx] + gv1[idx]) >> 1;
                int sh = Math.Sign(th), sv = Math.Sign(tv);
                sgx2 += Math.Abs(th);
                sgy2 += Math.Abs(tv);
                sgxgy += sv * th;
                sgxdi -= sh * diff;
                sgydi -= sv * diff;
            }
        }
        vx = sgx2 > 0 ? Math.Clamp((sgxdi * 4) >> Log2(sgx2), -Limit, Limit) : 0;
        vy = sgy2 > 0 ? Math.Clamp((sgydi * 4 - ((vx * sgxgy) >> 1)) >> Log2(sgy2), -Limit, Limit) : 0;
    }

    internal override void ApplyBdof(HPtr<byte> _dst, int dstStride, HPtr<short> _src0, HPtr<short> _src1, int w, int h, HPtr<byte> int0, int stride0, HPtr<byte> int1, int stride1)
    {
        if (Simd256)
        {
            BdofAvx2(_dst.A!, _dst.O, dstStride, _src0.A!, _src0.O, _src1.A!, _src1.O, int0.A!, int0.O, stride0, int1.A!, int1.O, stride1, w, h);
            return;
        }
        BdofFetchSamples(_src0, int0, stride0, 0, 0, w, h);
        BdofFetchSamples(_src1, int1, stride1, 0, 0, w, h);
        Tmp<P> src0 = new(_src0), src1 = new(_src1), gh0 = new(_gh0), gv0 = new(_gv0), gh1 = new(_gh1), gv1 = new(_gv1);
        var dst = new Pix<P>(_dst);
        dstStride >>= P.Size - 1;
        Gradient(gh0, gv0, BdofStride, src0, w, h);
        Gradient(gh1, gv1, BdofStride, src1, w, h);
        int shift = Math.Max(3, 15 - P.Depth), offset = 1 << (shift - 1);
        for (int y = 0; y < h; y += BdofMin, dst += BdofMin * dstStride)
            for (int x = 0; x < w; x += BdofMin)
            {
                Tmp<P> s0 = src0 + (y * MAX_PB_SIZE + x), s1 = src1 + (y * MAX_PB_SIZE + x);
                int idx = BdofStride * y + x;
                Tmp<P> h0 = gh0 + idx, h1 = gh1 + idx, v0 = gv0 + idx, v1 = gv1 + idx;
                DeriveBdof(s0, s1, x == 0, y == 0, x + BdofMin == w, y + BdofMin == h, h0, h1, v0, v1, out int vx, out int vy);
                var d = dst + x;
                for (int i = 0; i < BdofMin; i++, d += dstStride, s0 += MAX_PB_SIZE, s1 += MAX_PB_SIZE, h0 += BdofStride, h1 += BdofStride, v0 += BdofStride, v1 += BdofStride)
                    for (int j = 0; j < BdofMin; j++)
                        d[j] = Clip((s0[j] + offset + s1[j] + vx * (h0[j] - h1[j]) + vy * (v0[j] - v1[j])) >> shift);
            }
    }

    // ------------------------------------------------------------------ 8.5.3.2.2 decoder side motion vector refinement

    internal override void Dmvr(int my, int mx, HPtr<short> dst, HPtr<byte> _src, int srcStride, int h, long fx, long fy, int w)
    {
        if (Simd256 && P.Depth <= 10)
        {
            ReadOnlySpan<sbyte> f = VvcInterLumaDmvrFilters;
            int ix = (int)fx * 2, iy = (int)fy * 2;
            if (Simd512 && w <= 32) Dmvr512(dst.A!, dst.O, _src.A!, _src.O, srcStride, h, mx, my, f[ix], f[ix + 1], f[iy], f[iy + 1]);
            else DmvrAvx2(dst.A!, dst.O, _src.A!, _src.O, srcStride, w, h, mx, my, f[ix], f[ix + 1], f[iy], f[iy + 1]);
            return;
        }
        srcStride >>= P.Size - 1;
        var src = new Pix<P>(_src);
        int shift = P.Depth - 6, offset = 1 << (shift - 1);
        if ((mx | my) == 0)
        {
            for (int y = 0; y < h; y++, src += srcStride, dst += MAX_PB_SIZE)
                for (int x = 0; x < w; x++)
                    dst[x] = (short)(P.Depth > 10 ? (src[x] + (1 << (P.Depth - 11 & 31))) >> (P.Depth - 10) : src[x] << (10 - P.Depth));
            return;
        }
        int x0 = VvcInterLumaDmvrFilters[(int)fx * 2], x1 = VvcInterLumaDmvrFilters[(int)fx * 2 + 1];
        int y0 = VvcInterLumaDmvrFilters[(int)fy * 2], y1 = VvcInterLumaDmvrFilters[(int)fy * 2 + 1];
        if (my == 0 || mx == 0)
        {
            int step = my == 0 ? 1 : srcStride, f0 = my == 0 ? x0 : y0, f1 = my == 0 ? x1 : y1;
            for (int y = 0; y < h; y++, src += srcStride, dst += MAX_PB_SIZE)
                for (int x = 0; x < w; x++) dst[x] = (short)((f0 * src[x] + f1 * src[x + step] + offset) >> shift);
            return;
        }
        HPtr<short> t0 = _hv, t1 = t0 + MAX_PB_SIZE;
        for (int x = 0; x < w; x++) t0[x] = (short)((x0 * src[x] + x1 * src[x + 1] + offset) >> shift);
        for (int y = 0; y < h; y++, dst += MAX_PB_SIZE)
        {
            src += srcStride;
            for (int x = 0; x < w; x++)
            {
                t1[x] = (short)((x0 * src[x] + x1 * src[x + 1] + offset) >> shift);
                dst[x] = (short)((y0 * t0[x] + y1 * t1[x] + 8) >> 4);
            }
            (t0, t1) = (t1, t0);
        }
    }

    internal override int Sad(HPtr<short> src0, HPtr<short> src1, int dx, int dy, int w, int h)
    {
        int sad = 0;
        dx -= 2;
        dy -= 2;
        src0 += (2 + dy) * MAX_PB_SIZE + 2 + dx;
        src1 += (2 - dy) * MAX_PB_SIZE + 2 - dx;
        if (Simd256) return SadAvx2(src0.A!, src0.O, src1.A!, src1.O, w, h);
        for (int y = 0; y < h; y += 2, src0 += 2 * MAX_PB_SIZE, src1 += 2 * MAX_PB_SIZE)
        {
            ReadOnlySpan<short> a = src0.Span(w), b = src1.Span(w)[..a.Length];
            for (int x = 0; x < a.Length; x++) sad += Math.Abs(a[x] - b[x]);
        }
        return sad;
    }
}
