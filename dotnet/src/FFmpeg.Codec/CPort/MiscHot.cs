// Port of libavcodec/alsdec.c, bonk.c, mlz.c, rka.c, qoadec.c, dstdec.c, aptx.h, aptx.c, s302m.c, s302menc.c, sbcdsp.c, ra144enc.c, celp_filters.c, libavutil/softfloat_ieee754.h: their inner loops (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FFmpeg.Codec.CPort;

/// <summary>Access to the 32-bit integers behind a C pointer.</summary>
internal static class Ints
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Span<byte> Ints32(this PS32 p, int from, int n) => p.A.AsSpan(p.O + 4 * from, 4 * n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int I(this Span<byte> s, int i) => BinaryPrimitives.ReadInt32LittleEndian(s.Slice(4 * i, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Set(this Span<byte> s, int i, int v) => BinaryPrimitives.WriteInt32LittleEndian(s.Slice(4 * i, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> V256(this Span<byte> s, int i) => Vector256.Create((ReadOnlySpan<byte>)s.Slice(4 * i, 32)).AsInt32();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> V128(this Span<byte> s, int i) => Vector128.Create((ReadOnlySpan<byte>)s.Slice(4 * i, 16)).AsInt32();
    /// <summary>The products of the lanes, added in pairs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<long> Dot(Vector256<int> a, Vector256<int> b) =>
        Avx2.Multiply(a, b) + Avx2.Multiply((a.AsInt64() >>> 32).AsInt32(), (b.AsInt64() >>> 32).AsInt32());
}

public partial class Als
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SoftFloat_IEEE754 av_normalize_sf_ieee754(SoftFloat_IEEE754 sf)
    {
        int n = Math.Max(40 - BitOperations.LeadingZeroCount(sf.mant), 0);
        sf.exp += n;
        sf.mant = sf.mant >> n & 0x7fffff;
        return sf;
    }

    /// <summary>Codes are stored least significant bit first.</summary>
    private static int input_code(GetBitContext gb, int len)
    {
        uint v = get_bits(gb, len), r = 0;
        for (int i = 0; i < len; i++, v >>= 1) r = r << 1 | v & 1;
        return (int)r;
    }

    /// <summary>Linear prediction of p up to end; coef points behind the reversed coefficients.</summary>
    private static void c2cs_als_lpc(PS32 p, PS32 end, PS32 coef, int order)
    {
        int n = (end.O - p.O) / 4;
        if (n <= 0) return;
        Span<byte> s = p.Ints32(-order, order + n), c = coef.Ints32(-order, order);
        // The newest samples are read one by one: a vector would have to wait for their stores
        int vec = Avx2.IsSupported ? Math.Max(order - 4, 0) & ~7 : 0;
        for (int i = 0; i < n; i++)
        {
            var w = s.Slice(4 * i, 4 * order + 4);
            long y = 1 << 19;
            if (vec > 0)
            {
                var sum = Vector256<long>.Zero;
                for (int j = 0; j < vec; j += 8) sum += Ints.Dot(c.V256(j), w.V256(j));
                y += Vector256.Sum(sum);
            }
            for (int j = vec; j < order; j++) y += (long)c.I(j) * w.I(j);
            w.Set(order, w.I(order) - (int)(y >> 20));
        }
    }
}

public partial class Bonk
{
    private static int predictor_calc_error(PS32 kp, PS32 sp, int order, int error)
    {
        Span<byte> k = kp.Ints32(0, order), state = sp.Ints32(0, order);
        int x = error - Down(k.I(order - 1) * state.I(order - 1));
        for (int i = order - 2; i >= 0; i--)
        {
            int kv = k.I(i), sv = state.I(i);
            x -= Down(kv * sv);
            state.Set(i + 1, sv + Down(kv * x));
        }
        x = Math.Clamp(x, -(SAMPLE_FACTOR << 16), SAMPLE_FACTOR << 16);
        state.Set(0, x);
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Down(int a) => (a >> LATTICE_SHIFT) + (int)((uint)a >> 31);
}

public partial class Rka
{
    /// <summary>The prediction from the samples src[0], src[-1], ...; those of the first 15 coefficients count twice.</summary>
    private static int c2cs_rka_predict(PS32 coeffs, PS32 src, uint size)
    {
        int len = (int)size, sum = 16, i = 0, n = Math.Min(len, 15);
        if (len == 0) return 0;
        Span<byte> c = coeffs.Ints32(0, len), s = src.Ints32(1 - len, len);
        for (; i < n; i++) sum += c.I(i) * s.I(len - 1 - i);
        sum *= 2;
        if (Vector256.IsHardwareAccelerated && len >= 23)
        {
            var acc = Vector256<int>.Zero;
            for (; i + 8 <= len; i += 8)
                acc += c.V256(i) * Vector256.Shuffle(s.V256(len - 8 - i), Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));
            sum += Vector256.Sum(acc);
        }
        for (; i < len; i++) sum += c.I(i) * s.I(len - 1 - i);
        return sum >> 6;
    }
}

public partial class Qoa
{
    private static void c2cs_qoa_slice(QOAChannel lms, PS16 samples, int start, int end, int step, ulong slice, int scalefactor)
    {
        PS32 h = lms.history, w = lms.weights;
        int h0 = h[0], h1 = h[1], h2 = h[2], h3 = h[3], w0 = w[0], w1 = w[1], w2 = w[2], w3 = w[3];
        ReadOnlySpan<short> tab = qoa_dequant_tab.Slice(scalefactor * 8, 8);
        for (int si = start; si < end; si += step, slice <<= 3)
        {
            int dequantized = tab[(int)(slice >> 57) & 7], delta = dequantized >> 4;
            int v = Math.Clamp((w0 * h0 + w1 * h1 + w2 * h2 + w3 * h3 >> 13) + dequantized, short.MinValue, short.MaxValue);
            samples[si] = (short)v;
            // -delta where the sample is negative
            w0 += (delta ^ h0 >> 31) - (h0 >> 31);
            w1 += (delta ^ h1 >> 31) - (h1 >> 31);
            w2 += (delta ^ h2 >> 31) - (h2 >> 31);
            w3 += (delta ^ h3 >> 31) - (h3 >> 31);
            (h0, h1, h2, h3) = (h1, h2, h3, v);
        }
        (h[0], h[1], h[2], h[3]) = (h0, h1, h2, h3);
        (w[0], w[1], w[2], w[3]) = (w0, w1, w2, w3);
    }
}

public partial class Dsd
{
    private int build_filter(PS16 table, Table fsets)
    {
        for (int i = 0; i < fsets.elements; i++)
        {
            int length = (int)fsets.length[i];
            for (int j = 0; j < 16; j++)
            {
                int total = Math.Clamp(length - j * 8, 0, 8), min = 0, abs = 0;
                var c = fsets.coeff + (i * 128 + j * 8);
                for (int l = 0; l < total; l++) { min -= c[l]; abs += Math.Abs(c[l]); }
                if (abs > short.MaxValue) return AVERROR_INVALIDDATA;
                PS16 t = table + (i * 16 + j) * 256;
                t[0] = (short)min;
                for (int l = 0; l < 8; l++)
                    for (int k = 0, add = l < total ? 2 * c[l] : 0; k < 1 << l; k++) t[(1 << l) + k] = (short)(t[k] + add);
            }
        }
        return 0;
    }

    /// <summary>The arithmetic coded samples of a frame.</summary>
    private void c2cs_dst_decode(DSTContext s, GetBitContext gb, ArithCoder ac, PU8 dsd, uint samples, int channels, PU32 felems, PU32 pelems, PU32 half)
    {
        uint a = ac.a, c = ac.c;
        Span<byte> dst = dsd.A.AsSpan(dsd.O, (int)(samples >> 3) * channels);
        Span<ulong> status = stackalloc ulong[2 * channels];
        for (int i = 0; i < status.Length; i++) status[i] = BinaryPrimitives.ReadUInt64LittleEndian(s.status.A.AsSpan(s.status.O + i * 8));
        for (uint i = 0; i < samples; i++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                int felem = (int)felems[ch];
                ReadOnlySpan<byte> f = s.filter.A.AsSpan(s.filter.O + felem * 8192, 8192);
                ulong lo = status[2 * ch], hi = status[2 * ch + 1];
                int sum = 0;
                for (int j = 0; j < 8; j++) 
                    sum += BinaryPrimitives.ReadInt16LittleEndian(f.Slice(j << 9 | ((int)(lo >> 8 * j) & 255) << 1, 2))
                        + BinaryPrimitives.ReadInt16LittleEndian(f.Slice(4096 | j << 9 | ((int)(hi >> 8 * j) & 255) << 1, 2));
                short predict = (short)sum;
                int prob = 128;
                if (half[ch] == 0 || i >= s.fsets.length[felem])
                {
                    int pelem = (int)pelems[ch];
                    prob = s.probs.coeff[pelem * 128 + (int)Math.Min((uint)Math.Abs((int)predict) >> 3, s.probs.length[pelem] - 1u)];
                }
                uint q = (a >> 8 | a >> 7 & 1) * (uint)prob, rest = a - q;
                int residual = 0;
                if (c < rest) { residual = 1; a = rest; }
                else { a = q; c -= rest; }
                if (a < 2048)
                {
                    int n = BitOperations.LeadingZeroCount(a | 1) - 20;
                    a <<= n;
                    c = c << n | get_bits(gb, n);
                }
                uint v = (uint)(predict >> 15 ^ residual) & 1;
                dst[(int)(i >> 3) * channels + ch] |= (byte)(v << (int)(7 - (i & 7)));
                status[2 * ch + 1] = hi << 1 | lo >> 63;
                status[2 * ch] = lo << 1 | v;
            }
        }
        (ac.a, ac.c) = (a, c);
    }
}

public partial class Aptx
{
    private int aptx_qmf_convolution(FilterSignal signal, PS32 coeffs, int shift)
    {
        Span<byte> s = signal.buffer.Ints32(signal.pos, 16), c = coeffs.Ints32(0, 16);
        long e = 0;
        if (Avx2.IsSupported) e = Vector256.Sum(Ints.Dot(s.V256(0), c.V256(0)) + Ints.Dot(s.V256(8), c.V256(8)));
        else
            for (int i = 0; i < 16; i++) e += (long)s.I(i) * c.I(i);
        return (int)rshift64_clip24(e, shift);
    }

    private void aptx_prediction_filtering(Prediction p, int difference, int order)
    {
        int sample = av_clip_intp2_c(difference + p.predicted_sample, 23);
        int predictor = av_clip_intp2_c((int)((long)p.s_weight[0] * p.previous_reconstructed_sample + (long)p.s_weight[1] * sample >> 22), 23);
        p.previous_reconstructed_sample = sample;
        // d[order - 1 - i] is the difference i samples ago
        PS32 newest = aptx_reconstructed_differences_update(p, difference, order);
        Span<byte> d = newest.Ints32(-order, order + 1), w = p.d_weight.Ints32(0, order);
        int srd0 = Math.Sign(difference) * (1 << 23), i = 0;
        long sum = 0;
        if (Sse41.IsSupported)
        {
            var acc = Vector128<long>.Zero;
            var s0 = Vector128.Create(srd0);
            for (; i + 4 <= order; i += 4)
            {
                var sign = Vector128.Shuffle(d.V128(order - i - 4), Vector128.Create(3, 2, 1, 0)) >> 31;
                var cur = Vector128.Shuffle(d.V128(order - i - 3), Vector128.Create(3, 2, 1, 0));
                var weight = w.V128(i);
                var v = weight - ((s0 ^ sign) - sign);
                // rshift32(v, 8), whose comparison gives -1
                weight -= (v + Vector128.Create(128) >> 8) + Vector128.Equals(v & Vector128.Create(511), Vector128.Create(128));
                weight.AsByte().CopyTo(w.Slice(4 * i, 16));
                acc += Sse41.Multiply(cur, weight) + Sse41.Multiply((cur.AsInt64() >>> 32).AsInt32(), (weight.AsInt64() >>> 32).AsInt32());
            }
            sum = Vector128.Sum(acc);
        }
        for (; i < order; i++)
        {
            int srd = d.I(order - i - 1) >> 31 | 1, weight = w.I(i);
            weight -= rshift32(weight - srd * srd0, 8);
            w.Set(i, weight);
            sum += (long)d.I(order - i) * weight;
        }
        p.predicted_difference = av_clip_intp2_c((int)(sum >> 22), 23);
        p.predicted_sample = av_clip_intp2_c(predictor + p.predicted_difference, 23);
    }
}

public partial class S302m
{
    /// <summary>Pairs of AES3 samples, least significant bit first, each followed by four flag bits.</summary>
    private static void c2cs_s302m(PU8 dst, PU8 src, int size, int bits, int pcmBits)
    {
        int block = (bits + 4) / 4, n = Math.Max(size, 0) / block;
        // The last block is read with bytes behind it: packets have padding
        ReadOnlySpan<byte> s = src.A.AsSpan(src.O, n * block + 8 - block);
        uint mask = (1u << bits) - 1 & (bits == 24 && pcmBits == 20 ? ~15u : ~0u);
        if (bits == 16 || bits == 20 && pcmBits == 16)
        {
            Span<byte> d = dst.A.AsSpan(dst.O, 4 * n);
            for (int i = 0; i < n; i++)
            {
                ulong v = Reverse(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i * block, 8))) >> (bits - 16);
                BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(4 * i, 4), (uint)v & 0xffff | (uint)(v >> bits + 4) << 16);
            }
        }
        else
        {
            Span<byte> d = dst.A.AsSpan(dst.O, 8 * n);
            for (int i = 0; i < n; i++)
            {
                ulong v = Reverse(BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i * block, 8)));
                BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(8 * i, 8), (ulong)(((uint)v & mask) << 32 - bits) | (ulong)(((uint)(v >> bits + 4) & mask) << 32 - bits) << 32);
            }
        }
    }

    /// <summary>Reverses the bits of each byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Reverse(ulong v)
    {
        v = v >> 1 & 0x5555555555555555 | (v & 0x5555555555555555) << 1;
        v = v >> 2 & 0x3333333333333333 | (v & 0x3333333333333333) << 2;
        return v >> 4 & 0x0f0f0f0f0f0f0f0f | (v & 0x0f0f0f0f0f0f0f0f) << 4;
    }
}

public partial class S302mEnc
{
    /// <summary>The inverse of the decoder's loop; returns the new framing index.</summary>
    private static int c2cs_s302m_pack(PU8 dst, PU8 src, int samples, int channels, int bits, int framing)
    {
        int block = (bits + 4) / 4, wide = bits == 16 ? 4 : 8, o = 0;
        Span<byte> d = dst.A.AsSpan(dst.O), last = stackalloc byte[8];
        ReadOnlySpan<byte> s = src.A.AsSpan(src.O, samples * (channels / 2) * wide);
        ulong start = bits == 24 ? 1UL << 27 : bits == 20 ? 1UL << 23 : 1UL << 19;
        for (int i = 0; i < samples; i++)
        {
            ulong flags = framing == 0 ? start : 0;
            for (int c = 0; c < channels; c += 2, s = s[wide..], o += block)
            {
                ulong v = wide == 4 ? BinaryPrimitives.ReadUInt16LittleEndian(s) | (ulong)BinaryPrimitives.ReadUInt16LittleEndian(s[2..]) << 20
                    : (ulong)BinaryPrimitives.ReadUInt32LittleEndian(s) >> 32 - bits | (ulong)(BinaryPrimitives.ReadUInt32LittleEndian(s[4..]) >> 32 - bits) << bits + 4;
                v = S302m.Reverse(v | flags);
                if (o + 8 <= d.Length) BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o, 8), v);
                else
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(last, v);
                    last[..block].CopyTo(d[o..]);
                }
            }
            if (++framing >= 192) framing = 0;
        }
        return framing;
    }
}

public partial class Sbc
{
    private static void sbc_analyze_simd(PS16 input, PS32 output, PS16 consts, uint subbands)
    {
        int n = (int)subbands, step = 4 * n;
        ReadOnlySpan<byte> x = input.A.AsSpan(input.O, 5 * step), c = consts.A.AsSpan(consts.O, 5 * step + n / 2 * step);
        Span<byte> d = output.A.AsSpan(output.O, 4 * n);
        Vector128<int> lo = Vector128.Create(0x8000), hi = lo;
        for (int hop = 0; hop < 5 * step; hop += step)
        {
            lo += Madd(Vector128.Create(x.Slice(hop, 16)).AsInt16(), Vector128.Create(c.Slice(hop, 16)).AsInt16());
            if (n == 8) hi += Madd(Vector128.Create(x.Slice(hop + 16, 16)).AsInt16(), Vector128.Create(c.Slice(hop + 16, 16)).AsInt16());
        }
        // the cosine transform works on pairs of the scaled values
        var t = Vector128.Narrow(lo >> 16, hi >> 16).AsInt32();
        lo = hi = default;
        c = c[(5 * step)..];
        for (int i = 0; i < n / 2; i++, c = c[step..])
        {
            var pair = Vector128.Create(t[i]).AsInt16();
            lo += Madd(pair, Vector128.Create(c[..16]).AsInt16());
            if (n == 8) hi += Madd(pair, Vector128.Create(c.Slice(16, 16)).AsInt16());
        }
        lo.AsByte().CopyTo(d[..16]);
        if (n == 8) hi.AsByte().CopyTo(d.Slice(16, 16));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Madd(Vector128<short> a, Vector128<short> b)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyAddAdjacent(a, b);
        var ia = a.AsInt32(); var ib = b.AsInt32();
        return (ia << 16 >> 16) * (ib << 16 >> 16) + (ia >> 16) * (ib >> 16);
    }

    private static void sbc_calc_scalefactors(PS32 samples, PU32 factors, int blocks, int channels, int subbands)
    {
        for (int ch = 0; ch < channels; ch++)
            for (int sb = 0; sb < subbands; sb += 4)
            {
                var x = Vector128<int>.Zero;
                Span<byte> s = samples.Ints32(ch * 8 + sb, blocks * 16 - 12);
                for (int b = 0; b < blocks; b++)
                {
                    var v = Vector128.Abs(s.V128(b * 16));
                    x |= v + Vector128.GreaterThan(v, Vector128<int>.Zero);
                }
                for (int i = 0; i < 4; i++) factors[ch * 8 + sb + i] = (uint)(16 - BitOperations.LeadingZeroCount((uint)x[i] | 0x8000));
            }
    }
}

public partial class CelpBase
{
    /// <summary>Four samples at a time as in C, every sample with the operations in the order of the C code (no FMA).</summary>
    public static void ff_celp_lp_synthesis_filterf(PF32 output, PF32 coefs, PF32 input, int length, int order)
    {
        ReadOnlySpan<byte> k = coefs.A.AsSpan(coefs.O, 4 * order), x = input.A.AsSpan(input.O, 4 * length);
        Span<byte> y = output.A.AsSpan(output.O - 4 * order, 4 * (order + length));
        int n = 0;
        if (length >= 4)
        {
            float a = F(k, 0), b = F(k, 1), c = F(k, 2);
            b -= F(k, 0) * F(k, 0);
            c -= F(k, 1) * F(k, 0);
            c -= F(k, 0) * b;
            Vector128<float> k0 = Vector128.Create(F(k, 0)), k1 = Vector128.Create(F(k, 1)), k2 = Vector128.Create(F(k, 2)), k3 = Vector128.Create(F(k, 3));
            // p1 holds the samples -4..-1, p2 the samples -8..-5
            Vector128<float> p1 = Load(y, order - 4), p2 = order >= 8 ? Load(y, order - 8) : default;
            for (; n <= length - 4; n += 4)
            {
                var v = Load(x, n);
                v -= k2 * Next1(p1, default);
                v -= k1 * Next2(p1, default);
                v -= k0 * Next3(p1, default);
                v -= k3 * p1;
                int i = 4;
                if (order >= 8)
                {
                    v -= Vector128.Create(F(k, 4)) * Next3(p2, p1);
                    v -= Vector128.Create(F(k, 5)) * Next2(p2, p1);
                    v -= Vector128.Create(F(k, 6)) * Next1(p2, p1);
                    v -= Vector128.Create(F(k, 7)) * p2;
                    i = 8;
                }
                for (; i < order; i++) v -= Vector128.Create(F(k, i)) * Load(y, order + n - i - 1);
                float out0 = v[0], out1 = v[1], out2 = v[2], out3 = v[3];
                out3 -= a * out2;
                out2 -= a * out1;
                out1 -= a * out0;
                // the values before the steps above
                out3 -= b * v[1];
                out2 -= b * out0;
                out3 -= c * out0;
                p2 = p1;
                p1 = Vector128.Create(out0, out1, out2, out3);
                p1.AsByte().CopyTo(y.Slice(4 * (order + n), 16));
            }
        }
        for (; n < length; n++)
        {
            float v = F(x, n);
            for (int i = 0; i < order; i++) v -= F(k, i) * F(y, order + n - 1 - i);
            BinaryPrimitives.WriteSingleLittleEndian(y.Slice(4 * (order + n), 4), v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float F(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4 * i, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Load(ReadOnlySpan<byte> s, int i) => Vector128.Create(s.Slice(4 * i, 16)).AsSingle();
    // The lanes n..3 of a, then the first n of b
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Next1(Vector128<float> a, Vector128<float> b) =>
        Ssse3.IsSupported ? Ssse3.AlignRight(b.AsByte(), a.AsByte(), 4).AsSingle() : Vector128.Create(a[1], a[2], a[3], b[0]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Next2(Vector128<float> a, Vector128<float> b) =>
        Ssse3.IsSupported ? Ssse3.AlignRight(b.AsByte(), a.AsByte(), 8).AsSingle() : Vector128.Create(a[2], a[3], b[0], b[1]);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Next3(Vector128<float> a, Vector128<float> b) =>
        Ssse3.IsSupported ? Ssse3.AlignRight(b.AsByte(), a.AsByte(), 12).AsSingle() : Vector128.Create(a[3], b[0], b[1], b[2]);
}

public partial class Ra144
{
    private static void orthogonalize(PF32 vp, PF32 up)
    {
        Span<byte> v = vp.A.AsSpan(vp.O, 160);
        ReadOnlySpan<byte> u = up.A.AsSpan(up.O, 160);
        float num = 0, den = 0;
        for (int i = 0; i < 40; i++)
        {
            float w = F(u, i);
            num += F(v, i) * w;
            den += w * w;
        }
        num /= den;
        for (int i = 0; i < 160; i += 16)
            (Vector128.Create((ReadOnlySpan<byte>)v.Slice(i, 16)).AsSingle() - Vector128.Create(num) * Vector128.Create(u.Slice(i, 16)).AsSingle()).AsByte().CopyTo(v.Slice(i, 16));
    }

    private static void get_match_score(PF32 work, PF32 coefs, PF32 vect, PF32 ortho1, PF32 ortho2, PF32 data, ref float score, ref float gain)
    {
        ff_celp_lp_synthesis_filterf(work, coefs, vect, 40, 10);
        if (!ortho1.IsNull) orthogonalize(work, ortho1);
        if (!ortho2.IsNull) orthogonalize(work, ortho2);
        ReadOnlySpan<byte> w = work.A.AsSpan(work.O, 160), d = data.A.AsSpan(data.O, 160);
        float c = 0, g = 0;
        for (int i = 0; i < 40; i++)
        {
            float x = F(w, i);
            g += x * x;
            c += F(d, i) * x;
        }
        if (c <= 0) { score = 0; return; }
        gain = c / g;
        score = gain * c;
    }
}
