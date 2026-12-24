// Port of libavcodec/alsdec.c, bonk.c, mlz.c, rka.c, qoadec.c, dstdec.c, dolby_e.c, aptx.h, aptx.c, s302m.c, s302menc.c, sbcdsp.c, ra144enc.c, celp_filters.c, twinvqdec.c, libavutil/softfloat_ieee754.h: their inner loops (LGPL-2.1-or-later).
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

    /// <summary>The 16 sum tables of a filter; the constant length needs no bounds checks.</summary>
    [InlineArray(4096)]
    private struct Sums { private short _0; }

    /// <summary>What a channel needs for every sample.</summary>
    private struct Way
    {
        /// <summary>The last 128 samples.</summary>
        public ulong Lo, Hi;
        /// <summary>The number of samples without a probability table, the filter, the offset of the probabilities and the last of them.</summary>
        public int Plain, Filter, Probs, Last;
    }

    private Sums[] _sums = [];

    /// <summary>The arithmetic coded samples of a frame.</summary>
    private void c2cs_dst_decode(DSTContext s, GetBitContext gb, ArithCoder ac, PU8 dsd, uint samples, int channels, PU32 felems, PU32 pelems, PU32 half)
    {
        uint a = ac.a, c = ac.c;
        Span<byte> dst = dsd.A.AsSpan(dsd.O, (int)(samples >> 3) * channels);
        Span<Way> ways = stackalloc Way[channels];
        for (int ch = 0; ch < channels; ch++)
        {
            int felem = (int)felems[ch], pelem = (int)pelems[ch];
            ways[ch] = new()
            {
                Lo = BinaryPrimitives.ReadUInt64LittleEndian(s.status.A.AsSpan(s.status.O + 16 * ch)), Hi = BinaryPrimitives.ReadUInt64LittleEndian(s.status.A.AsSpan(s.status.O + 16 * ch + 8)),
                Plain = half[ch] == 0 ? 0 : (int)Math.Min(s.fsets.length[felem], int.MaxValue), Filter = felem,
                Probs = s.probs.coeff.O + pelem * 512, Last = (int)Math.Min(s.probs.length[pelem] - 1u, int.MaxValue),
            };
            if (felem >= _sums.Length) Array.Resize(ref _sums, felem + 1);
            Span<short> sums = _sums[felem];
            var table = s.filter.A.AsSpan(s.filter.O + felem * 8192, 8192);
            for (int k = 0; k < sums.Length; k++) sums[k] = BinaryPrimitives.ReadInt16LittleEndian(table.Slice(2 * k, 2));
        }
        Sums[] filters = _sums;
        byte[] probs = s.probs.coeff.A;
        ulong bits = 0; // the next bits, from the top
        int left = 0, used = 0;
        for (int i = 0; i < (int)samples; i += 8)
        {
            for (int bit = i; bit < i + 8; bit++)
            {
                foreach (ref var way in ways)
                {
                    ulong lo = way.Lo, hi = way.Hi;
                    int predict = (short)Predict(filters[way.Filter], lo, hi), prob = 128;
                    if (bit >= way.Plain) prob = BinaryPrimitives.ReadInt32LittleEndian(probs.AsSpan(way.Probs + 4 * Math.Min(Math.Abs(predict) >> 3, way.Last), 4));
                    uint q = (a >> 8 | a >> 7 & 1) * (uint)prob, rest = a - q;
                    // all ones when the residual is 1
                    uint one = (uint)((int)((long)c - rest >> 32));
                    a = one & rest | ~one & q;
                    c -= rest & ~one;
                    if (a < 2048)
                    {
                        int n = BitOperations.LeadingZeroCount(a | 1) - 20;
                        if (left < n)
                        {
                            skip_bits(gb, used);
                            used = 0;
                            bits = Cache(gb);
                            left = 56;
                        }
                        a <<= n;
                        c = c << n | (uint)(bits >> 1 >> 63 - n);
                        bits <<= n;
                        left -= n;
                        used += n;
                    }
                    way.Hi = hi << 1 | lo >> 63;
                    way.Lo = lo << 1 | (uint)(predict >> 31) & 1 ^ one & 1;
                }
            }
            for (int ch = 0; ch < ways.Length; ch++) dst[(i >> 3) * channels + ch] = (byte)ways[ch].Lo;
        }
        skip_bits(gb, used);
        (ac.a, ac.c) = (a, c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Predict(in Sums f, ulong lo, ulong hi) =>
        At(f, 0, lo) + At(f, 1, lo >> 8) + At(f, 2, lo >> 16) + At(f, 3, lo >> 24) + At(f, 4, lo >> 32) + At(f, 5, lo >> 40) + At(f, 6, lo >> 48) + At(f, 7, lo >> 56)
            + At(f, 8, hi) + At(f, 9, hi >> 8) + At(f, 10, hi >> 16) + At(f, 11, hi >> 24) + At(f, 12, hi >> 32) + At(f, 13, hi >> 40) + At(f, 14, hi >> 48) + At(f, 15, hi >> 56);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int At(in Sums f, int table, ulong status) => ((ReadOnlySpan<short>)f)[(table << 8 | (byte)status) & 4095];
}

public partial class DolbyE
{
    /// <summary>The bits of a channel, kept in registers.</summary>
    private ref struct Bits(GetBitContext gb)
    {
        private readonly ReadOnlySpan<byte> _s = gb.buffer.A.AsSpan(gb.buffer.O);
        public int Index = gb.index;
        private readonly int _max = gb.size_in_bits_plus8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Signed(int n)
        {
            int p = Index >> 3;
            uint v = (uint)(p + 4) <= (uint)_s.Length ? BinaryPrimitives.ReadUInt32BigEndian(_s.Slice(p, 4)) : 0;
            v <<= Index & 7;
            Index = Math.Min(_max, Index + n);
            return (int)v >> 32 - n;
        }
    }

    private int parse_mantissas(DBEContext s, DBEChannel c)
    {
        var bits = new Bits(s.gb);
        int limit = s.gb.size_in_bits;
        Span<byte> bap = c.bap.Ints32(0, 304), idx = c.idx.Ints32(0, 304), exponents = c.exponents.Ints32(0, 304);
        Span<byte> all = c.mantissas.A.AsSpan(c.mantissas.O, 4096);
        Span<int> values = stackalloc int[100];
        for (int i = 0; i < c.nb_groups; i++)
        {
            var g = c.groups[i];
            int at = g.mnt_ofs, j = 0;
            for (; j < g.nb_exponent; j++)
            {
                int e = g.exp_ofs + j, way = bap.I(e) * 4 + idx.I(e), size1 = mantissa_size1[way], count = g.nb_mantissa[j];
                Span<byte> mnt = all.Slice(4 * at, 4 * count);
                at += count;
                if (size1 == 0) { mnt.Clear(); continue; }
                float exp = exponent_tab[exponents.I(e)], scale = mantissa_tab1[size1 * 4 + (way & 3)] * exp;
                if ((way & 3) == 0)
                {
                    if (i == c.nb_groups - 1 && count * size1 > limit - bits.Index && limit >= bits.Index && at - count >= 800 /* MIN_MANTISSAS */)
                    {
                        at -= count;
                        break;
                    }
                    for (int k = 0; k < mnt.Length; k += 4) BinaryPrimitives.WriteSingleLittleEndian(mnt.Slice(k, 4), bits.Signed(size1) * scale);
                    continue;
                }
                Span<int> v = values[..count];
                int escape = -(1 << size1 - 1);
                for (int k = 0; k < v.Length; k++) v[k] = bits.Signed(size1);
                for (int k = 0; k < v.Length; k++)
                {
                    float r = v[k] * scale;
                    if (v[k] == escape)
                    {
                        int size2 = mantissa_size2[way], value = bits.Signed(size2);
                        float a = mantissa_tab2[size2 * 4 + (way & 3)], b = mantissa_tab3[size2 * 4 + (way & 3)];
                        r = value < 0 ? ((value + 1) * a - b) * exp : (value * a + b) * exp;
                    }
                    BinaryPrimitives.WriteSingleLittleEndian(mnt.Slice(4 * k, 4), r);
                }
            }
            for (; j < g.nb_exponent + c.bw_code; j++)
            {
                all.Slice(4 * at, 4 * g.nb_mantissa[j]).Clear();
                at += g.nb_mantissa[j];
            }
        }
        s.gb.index = bits.Index;
        return 0;
    }

    private readonly PF32 _buffer = PF32.New(2048), _result = PF32.New(1152);

    private void transform(DBEDecodeContext s1, DBEChannel c, PF32 history, PF32 output)
    {
        PF32 result = _result;
        Span<byte> r = result.A.AsSpan(result.O, 4608), o = output.A.AsSpan(output.O, 3584), h = history.A.AsSpan(history.O, 1024);
        r.Clear();
        for (int i = 0; i < c.nb_groups; i++)
        {
            var g = c.groups[i];
            imdct_calc(s1, g, _buffer, c.mantissas + g.mnt_ofs);
            PF32 dst = result + g.dst_ofs;
            s1.fdsp.vector_fmul_add(dst, _buffer + g.src_ofs, window + g.win_ofs, dst, g.win_len);
        }
        for (int i = 0; i < 256; i += 8) Store8(output, i, Load8(history, i) + Load8(result, i));
        r[1024..3584].CopyTo(o[1024..]);
        r[3584..].CopyTo(h);
    }

    private static void bit_allocate(int nb_exponent, int nb_code, int fr_code, PS32 expp, PS32 bapp, int fg_spc, int fg_ofs, int msk_mod, int snr_ofs)
    {
        if (nb_exponent <= 0) return;
        Span<int> psd = stackalloc int[50], msk = stackalloc int[50];
        psd = psd[..nb_exponent];
        msk = msk[..nb_exponent];
        ReadOnlySpan<byte> exp = expp.Ints32(0, nb_exponent), log = log_add_tab;
        int dc_code = dc_code_tab[fr_code - 1], ht_code = ht_code_tab[fr_code - 1], fast_gain = fast_gain_tab[fg_ofs];
        int slow_decay = slow_decay_tab[dc_code * 2 + msk_mod], misc_decay = misc_decay_tab[nb_code * 4 + dc_code * 2 + msk_mod];
        ReadOnlySpan<byte> slow_gain = Shorts(slow_gain_tab, nb_code * 100 + msk_mod * 50, nb_exponent), fast_decay = Shorts(fast_decay_tab, nb_code * 200 + dc_code * 100 + msk_mod * 50, nb_exponent);
        ReadOnlySpan<byte> fast_gain_adj = Shorts(fast_gain_adj_tab, nb_code * 124 + dc_code * 62 + band_ofs_tab[nb_code * 4 + fg_spc], nb_exponent), hearing = Shorts(hearing_thresh_tab, nb_code * 150 + ht_code * 50, nb_exponent);
        int fast = 0, slow = 0;
        for (int i = 0; i < psd.Length; i++)
        {
            int p = (48 - BinaryPrimitives.ReadInt32LittleEndian(exp.Slice(4 * i, 4))) * 64;
            psd[i] = p;
            fast = LogAdd(log, fast - S(fast_decay, i), p - fast_gain + S(fast_gain_adj, i));
            slow = LogAdd(log, slow - slow_decay, p - S(slow_gain, i));
            msk[i] = Math.Max(fast, slow);
        }
        fast = 0;
        for (int i = nb_exponent - 1; i > band_low_tab[nb_code]; i--)
        {
            fast = LogAdd(log, fast - misc_decay, psd[i] - fast_gain);
            msk[i] = Math.Max(msk[i], fast);
        }
        for (int i = 0; i < msk.Length; i++) msk[i] = Math.Max(msk[i], S(hearing, i));
        if (nb_code == 0) LowComp(msk, log);
        for (int i = 0; i < psd.Length; i++) bapp[i] = bap_tab[Math.Clamp(16 * (snr_ofs - 64) + psd[i] - msk[i] >> 5, 0, 63)];
    }

    private static ReadOnlySpan<byte> Shorts(PU16 p, int from, int n) => p.A.AsSpan(p.O + 2 * from, 2 * n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int S(ReadOnlySpan<byte> s, int i) => BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(2 * i, 2));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LogAdd(ReadOnlySpan<byte> log, int a, int b) => Math.Max(a, b) + log[Math.Min(Math.Abs(a - b) >> 1, 211)];

    /// <summary>calc_lowcomp</summary>
    private static void LowComp(Span<int> msk, ReadOnlySpan<byte> log)
    {
        Span<int> lwc = stackalloc int[17];
        lwc.Clear();
        for (int i = 0; i < 11; i++)
        {
            int max_j = 0, max_v = int.MinValue, thr = 0;
            for (int j = Math.Max(i - 3, 0), k = 0; j <= i + 3; j++, k++)
            {
                int v = msk[j] + lwc_gain_tab[i * 7 + k];
                if (v > max_v) (max_j, max_v) = (j, v);
                thr = LogAdd(log, thr, v);
            }
            if (msk[i] >= thr) continue;
            for (int j = Math.Max(max_j - 3, 0), k = Math.Max(3 - max_j, 0); j <= max_j + 3; j++, k++) lwc[j] += lwc_adj_tab[k];
        }
        for (int i = 0; i < 16; i++) msk[i] = Math.Max(msk[i] + Math.Max(lwc[i], -512), 0);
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

    /// <summary>Several vectors at once, one per lane: the filtered one (behind its history) and the excitation.</summary>
    private readonly Vector256<float>[] _lanes = new Vector256<float>[50], _excitation = new Vector256<float>[40];

    /// <summary>get_match_score of 8 vectors, with the operations and the order of the C code in every lane.</summary>
    private void Match(PF32 work, PF32 coefs, PF32 ortho1, PF32 ortho2, PF32 data, out Vector256<float> score, out Vector256<float> gain)
    {
        Span<Vector256<float>> y = _lanes.AsSpan(0, 50), x = _excitation.AsSpan(0, 40);
        Span<Vector256<float>> k = stackalloc Vector256<float>[10];
        for (int i = 0; i < 10; i++) (y[i], k[i]) = (Vector256.Create(work[i - 10]), Vector256.Create(coefs[i]));
        float f0 = coefs[0], fb = coefs[1], fc = coefs[2];
        fb -= f0 * f0;
        fc -= coefs[1] * f0;
        fc -= f0 * fb;
        Vector256<float> k0 = k[0], k1 = k[1], k2 = k[2], k3 = k[3], b = Vector256.Create(fb), c = Vector256.Create(fc);
        for (int n = 0; n < 40; n += 4)
        {
            var h = y.Slice(n, 14);
            Vector256<float> o0 = x[n], o1 = x[n + 1], o2 = x[n + 2], o3 = x[n + 3];
            o0 -= k2 * h[7]; o1 -= k2 * h[8]; o2 -= k2 * h[9];
            o0 -= k1 * h[8]; o1 -= k1 * h[9];
            o0 -= k0 * h[9];
            o0 -= k3 * h[6]; o1 -= k3 * h[7]; o2 -= k3 * h[8]; o3 -= k3 * h[9];
            for (int i = 4; i < k.Length; i++)
            {
                var v = k[i];
                o0 -= v * h[9 - i]; o1 -= v * h[10 - i]; o2 -= v * h[11 - i]; o3 -= v * h[12 - i];
            }
            Vector256<float> t1 = o1;
            o3 -= k0 * o2; o2 -= k0 * o1; o1 -= k0 * o0;
            o3 -= b * t1; o2 -= b * o0;
            o3 -= c * o0;
            (h[10], h[11], h[12], h[13]) = (o0, o1, o2, o3);
        }
        y = y[10..];
        if (!ortho1.IsNull) Orthogonalize(y, ortho1);
        if (!ortho2.IsNull) Orthogonalize(y, ortho2);
        ReadOnlySpan<byte> d = data.A.AsSpan(data.O, 160);
        Vector256<float> cross = default, energy = default;
        for (int i = 0; i < y.Length; i++)
        {
            energy += y[i] * y[i];
            cross += Vector256.Create(F(d, i)) * y[i];
        }
        gain = cross / energy;
        score = Vector256.ConditionalSelect(Vector256.LessThanOrEqual(cross, default), default, gain * cross);
    }

    private static void Orthogonalize(Span<Vector256<float>> v, PF32 up)
    {
        ReadOnlySpan<byte> u = up.A.AsSpan(up.O, 160);
        float den = 0;
        Vector256<float> num = default;
        for (int i = 0; i < v.Length; i++)
        {
            float w = F(u, i);
            num += v[i] * w;
            den += w * w;
        }
        num /= Vector256.Create(den);
        for (int i = 0; i < v.Length; i++) v[i] -= num * F(u, i);
    }

    private void find_best_vect(PF32 work, PF32 coefs, PS8 cb, PF32 ortho1, PF32 ortho2, PF32 data, ref int idx, ref float gain)
    {
        float best = 0;
        (idx, gain) = (0, 0);
        ReadOnlySpan<byte> table = cb.A.AsSpan(cb.O, 128 * 40);
        for (int i = 0; i < 128; i += 8)
        {
            var v = table.Slice(i * 40, 320);
            for (int j = 0; j < 40; j++)
                _excitation[j] = Vector256.ConvertToSingle(Vector256.Create((int)(sbyte)v[j], (sbyte)v[40 + j], (sbyte)v[80 + j], (sbyte)v[120 + j], (sbyte)v[160 + j], (sbyte)v[200 + j], (sbyte)v[240 + j], (sbyte)v[280 + j]));
            Match(work, coefs, ortho1, ortho2, data, out var score, out var gains);
            for (int l = 0; l < 8; l++) if (score[l] > best) (best, idx, gain) = (score[l], i + l, gains[l]);
        }
    }

    private int adaptive_cb_search(PS16 adapt_cb, PF32 work, PF32 coefs, PF32 data)
    {
        const int first = 20, count = 146 - first + 1;
        float best = 0, bestGain = 0;
        int vect = 0;
        ReadOnlySpan<byte> cb = adapt_cb.A.AsSpan(adapt_cb.O, 292);
        Span<float> lanes = stackalloc float[8];
        for (int i = 0; i < count; i += 8)
        {
            int n = Math.Min(8, count - i);
            for (int j = 0; j < 40; j++)
            {
                for (int l = 0; l < n; l++)
                {
                    int lag = first + i + l; // at most two periods fit
                    lanes[l] = BinaryPrimitives.ReadInt16LittleEndian(cb.Slice(2 * (146 - lag + (j < lag ? j : j - lag)), 2));
                }
                _excitation[j] = Vector256.Create<float>(lanes);
            }
            Match(work, coefs, default, default, data, out var score, out var gains);
            for (int l = 0; l < n; l++) if (score[l] > best) (best, vect, bestGain) = (score[l], first + i + l, gains[l]);
        }
        if (best == 0) return 0;
        // The contribution of the best vector is removed from the data
        PF32 exc = _exc;
        create_adapt_vect(exc, adapt_cb, vect);
        ff_celp_lp_synthesis_filterf(work, coefs, exc, 40, 10);
        for (int i = 0; i < 40; i++) data[i] -= bestGain * work[i];
        return vect - 19;
    }
    private readonly PF32 _exc = PF32.New(40);
}

public partial class TwinVq
{
    /// <summary>For 8 frequencies at once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> eval_lpc_spectrum(PF32 lsp, Vector256<float> cos, int order)
    {
        ReadOnlySpan<byte> l = lsp.A.AsSpan(lsp.O, 4 * order);
        Vector256<float> p = Vector256.Create(0.5f), q = p, w = Vector256.Create(2f) * cos;
        for (; l.Length >= 8; l = l[8..])
        {
            q *= Vector256.Create(F(l, 0)) - w;
            p *= Vector256.Create(F(l, 1)) - w;
        }
        p *= p * (Vector256.Create(2f) - w);
        q *= q * (Vector256.Create(2f) + w);
        // 0.5 / in double precision, then rounded, gives the same float: both operands are floats
        return Vector256.Create(0.5f) / (p + q);
    }

    private static float eval_lpc_spectrum(PF32 lsp, float cos, int order)
    {
        ReadOnlySpan<byte> l = lsp.A.AsSpan(lsp.O, 4 * order);
        float p = 0.5f, q = 0.5f, w = 2f * cos;
        for (; l.Length >= 8; l = l[8..])
        {
            q *= F(l, 0) - w;
            p *= F(l, 1) - w;
        }
        p *= p * (2f - w);
        q *= q * (2f + w);
        return 0.5f / (p + q);
    }

    private static void eval_lpcenv(TwinVQContext tctx, PF32 cos_vals, PF32 lpc)
    {
        var mtab = tctx.mtab;
        int n = mtab.size / mtab.fmode[TWINVQ_FT_SHORT].sub, i = 0;
        PF32 cos = tctx.cos_tabs.V;
        var reverse = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        for (; i + 8 <= n / 2; i += 8)
        {
            var c = Load8(cos, i);
            Store8(lpc, i, eval_lpc_spectrum(cos_vals, c, mtab.n_lsp));
            Store8(lpc, n - i - 8, Vector256.Shuffle(eval_lpc_spectrum(cos_vals, -c, mtab.n_lsp), reverse));
        }
        for (; i < n / 2; i++)
        {
            lpc[i] = eval_lpc_spectrum(cos_vals, cos[i], mtab.n_lsp);
            lpc[n - i - 1] = eval_lpc_spectrum(cos_vals, -cos[i], mtab.n_lsp);
        }
    }

    private void eval_lpcenv_or_interp(TwinVQContext tctx, int ftype, PF32 output, PF32 lsp, int size, int step, int part)
    {
        int order = tctx.mtab.n_lsp;
        PF32 cos = tctx.cos_tabs[ftype];
        for (int i = 0; i < size; i += 8 * step)
        {
            int n = Math.Min(8, (size - i + step - 1) / step);
            var c = Vector256<float>.Zero;
            for (int l = 0; l < n; l++) c = c.WithElement(l, get_cos(i + l * step, part, cos, size));
            var r = eval_lpc_spectrum(lsp, c, order);
            for (int l = 0; l < n; l++) output[i + l * step] = r[l];
        }
        for (int i = step; i <= size - 2 * step; i += step)
        {
            float before = output[i - step], here = output[i], after = output[i + step];
            if (after + before > 1.95 * here || after >= before) interpolate(output + (i - step + 1), here, before, step - 1);
            else
            {
                float middle = output[i - step / 2] = eval_lpc_spectrum(lsp, get_cos(i - step / 2, part, cos, size), order);
                interpolate(output + (i - step + 1), middle, before, step / 2 - 1);
                interpolate(output + (i - step / 2 + 1), here, middle, step / 2 - 1);
            }
        }
        interpolate(output + (size - 2 * step + 1), output[size - step], output[size - 2 * step], step - 1);
    }

    private static void interpolate(PF32 output, float v1, float v2, int size)
    {
        if (size <= 0) return;
        float step = (v1 - v2) / (size + 1);
        for (Span<byte> o = output.A.AsSpan(output.O, 4 * size); o.Length >= 4; o = o[4..]) BinaryPrimitives.WriteSingleLittleEndian(o, v2 += step);
    }

    private static void twinvq_memset_float(PF32 buf, float val, int size)
    {
        int i = 0;
        for (var v = Vector256.Create(val); i + 8 <= size; i += 8) Store8(buf, i, v);
        for (; i < size; i++) buf[i] = val;
    }

    private static void dequant(TwinVQContext tctx, PU8 cb_bits, PF32 output, int ftype, PS16 cb0, PS16 cb1, int cb_len)
    {
        ReadOnlySpan<byte> permut = tctx.permut.A.AsSpan(tctx.permut.O + ftype * 8192, 8192);
        Span<byte> o = output.A.AsSpan(output.O);
        int blocks = tctx.n_div[ftype];
        for (int i = 0; i < blocks; i++)
        {
            int length = tctx.length[ftype * 2 + (i >= tctx.length_change[ftype] ? 1 : 0)], second = i >= tctx.bits_main_spec_change[ftype] ? 1 : 0;
            int tmp0 = cb_bits[2 * i], tmp1 = cb_bits[2 * i + 1], sign0 = 0, sign1 = 0;
            if (tctx.bits_main_spec[ftype * 2 + second] == 7) (sign0, tmp0) = (-(tmp0 >> 6 & 1), tmp0 & 63);
            if (tctx.bits_main_spec[8 + ftype * 2 + second] == 7) (sign1, tmp1) = (-(tmp1 >> 6 & 1), tmp1 & 63);
            ReadOnlySpan<byte> tab0 = cb0.A.AsSpan(cb0.O + 2 * tmp0 * cb_len, 2 * length), tab1 = cb1.A.AsSpan(cb1.O + 2 * tmp1 * cb_len, 2 * length), p = permut[..(2 * length)];
            permut = permut[(2 * length)..];
            for (int j = 0; j < p.Length; j += 2)
            {
                int a = BinaryPrimitives.ReadInt16LittleEndian(tab0.Slice(j, 2)), b = BinaryPrimitives.ReadInt16LittleEndian(tab1.Slice(j, 2));
                BinaryPrimitives.WriteSingleLittleEndian(o.Slice(4 * BinaryPrimitives.ReadInt16LittleEndian(p.Slice(j, 2)), 4), (a ^ sign0) - sign0 + ((b ^ sign1) - sign1));
            }
        }
    }
}
