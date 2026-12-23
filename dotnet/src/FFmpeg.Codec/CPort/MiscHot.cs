// Port of libavcodec/alsdec.c, bonk.c, mlz.c, rka.c, qoadec.c, dstdec.c, aptx.h, aptx.c, s302m.c, libavutil/softfloat_ieee754.h: their inner loops (LGPL-2.1-or-later).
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
    private static ulong Reverse(ulong v)
    {
        v = v >> 1 & 0x5555555555555555 | (v & 0x5555555555555555) << 1;
        v = v >> 2 & 0x3333333333333333 | (v & 0x3333333333333333) << 2;
        return v >> 4 & 0x0f0f0f0f0f0f0f0f | (v & 0x0f0f0f0f0f0f0f0f) << 4;
    }
}
