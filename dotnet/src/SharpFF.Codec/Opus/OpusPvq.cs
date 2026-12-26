// Port of the decoding half of libavcodec/opus/pvq.c and of ff_celt_quant_bands in celt.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using static SharpFF.Codec.Opus.OpusTables;

namespace SharpFF.Codec.Opus;

internal sealed partial class OpusCelt
{
    private readonly int[] _qcoeff = new int[256];
    private readonly float[] _hadamard = new float[256];

    /// <summary>ff_celt_quant_bands.</summary>
    private void DecodeBands(ref OpusRangeDecoder rc)
    {
        Span<float> norm1 = _norm.AsSpan(0, 800), norm2 = _norm.AsSpan(800, 800), scratch = _lowbandScratch;
        int totalBits = (_frameBits << 3) - _anticollapseNeeded, lowbandOffset = 0, first = FreqBands[_startBand];
        bool updateLowband = true;
        var b0 = _block[0];
        var last = _block[_channels - 1];
        for (int i = _startBand; i < _endBand; i++)
        {
            uint cm0 = (1u << _blocks) - 1, cm1 = cm0;
            int offset = FreqBands[i] << _size, size = FreqRange[i] << _size;
            Span<float> x = b0.Coeffs.AsSpan(offset, size), y = _channels == 2 ? last.Coeffs.AsSpan(offset, size) : default;
            int consumed = rc.TellFrac, effective = -1, b = 0;

            // How many bits to allocate to this band
            if (i != _startBand) _remaining -= consumed;
            _remaining2 = totalBits - consumed - 1;
            if (i <= _codedBands - 1)
            {
                int balance = _remaining / Math.Min(3, _codedBands - i);
                b = Math.Clamp(Math.Min(_remaining2 + 1, _pulses[i] + balance), 0, (1 << 14) - 1);
            }
            if ((FreqBands[i] - FreqRange[i] >= first || i == _startBand + 1) && (updateLowband || lowbandOffset == 0)) lowbandOffset = i;

            if (i == _startBand + 1)
            {
                // Special hybrid folding (RFC 8251 section 9): the second band never has to use the noise generator
                int count = (FreqRange[i] - FreqRange[i - 1]) << _size;
                norm1.Slice(offset - count, count).CopyTo(norm1[offset..]);
                if (_channels == 2) norm2.Slice(offset - count, count).CopyTo(norm2[offset..]);
            }

            // A conservative estimate of the collapse masks of the bands to fold from
            if (lowbandOffset != 0 && (_spread != SpreadAggressive || _blocks > 1 || _tfChange[i] < 0))
            {
                effective = Math.Max(first, FreqBands[lowbandOffset] - FreqRange[i]);
                int foldStart = lowbandOffset, foldEnd = lowbandOffset - 1;
                while (FreqBands[--foldStart] > effective) { }
                while (++foldEnd < i && FreqBands[foldEnd] < effective + FreqRange[i]) { }
                cm0 = cm1 = 0;
                for (int j = foldStart; j < foldEnd; j++)
                {
                    cm0 |= b0.CollapseMasks[j];
                    cm1 |= last.CollapseMasks[j];
                }
            }

            if (_dualStereo && i == _intensityStereo)
            {
                _dualStereo = false;
                for (int j = first << _size; j < offset; j++) norm1[j] = (norm1[j] + norm2[j]) / 2;
            }

            Span<float> low1 = effective != -1 ? norm1.Slice(effective << _size, size) : default;
            if (_dualStereo)
            {
                Span<float> low2 = effective != -1 ? norm2.Slice(effective << _size, size) : default;
                cm0 = DecodeBand(ref rc, i, x, default, b >> 1, _blocks, low1, _size, norm1.Slice(offset, size), 0, 1.0f, scratch, (int)cm0);
                cm1 = DecodeBand(ref rc, i, y, default, b >> 1, _blocks, low2, _size, norm2.Slice(offset, size), 0, 1.0f, scratch, (int)cm1);
            }
            else cm1 = cm0 = DecodeBand(ref rc, i, x, y, b, _blocks, low1, _size, norm1.Slice(offset, size), 0, 1.0f, scratch, (int)(cm0 | cm1));

            b0.CollapseMasks[i] = (byte)cm0;
            last.CollapseMasks[i] = (byte)cm1;
            _remaining += _pulses[i] + consumed;
            updateLowband = b > size << 3; // 1 bit/sample
        }
    }

    // ---------------------------------------------------------------- integer helpers

    private static int RoundMul16(int a, int b) => (a * b + 16384) >> 15;

    private static int Cos(int x)
    {
        x = (short)((x * x + 4096) >> 13);
        x = (short)(32767 - x + RoundMul16(x, -7651 + RoundMul16(x, 8277 + RoundMul16(-626, x))));
        return (short)(x + 1);
    }

    private static int Log2Tan(int isin, int icos)
    {
        int lc = BitOperations.Log2((uint)icos) + 1, ls = BitOperations.Log2((uint)isin) + 1;
        icos <<= 15 - lc;
        isin <<= 15 - ls;
        return (ls << 11) - (lc << 11) + RoundMul16(isin, RoundMul16(isin, -2597) + 7932) - RoundMul16(icos, RoundMul16(icos, -2597) + 7932);
    }

    private static int BitsToPulses(ReadOnlySpan<byte> cache, int bits)
    {
        int low = 0, high = cache[0];
        bits--;
        for (int i = 0; i < 6; i++)
        {
            int center = (low + high + 1) >> 1;
            if (cache[center] >= bits) high = center;
            else low = center;
        }
        return bits - (low == 0 ? -1 : cache[low]) <= cache[high] - bits ? low : high;
    }

    private static int PulsesToBits(ReadOnlySpan<byte> cache, int pulses) => pulses == 0 ? 0 : cache[pulses] + 1;

    private static int ComputeQn(int n, int b, int offset, int pulseCap, bool stereo)
    {
        int n2 = 2 * n - 1;
        if (stereo && n == 2) n2--;
        int qb = Math.Min(Math.Min(b - pulseCap - (4 << 3), (b + n2 * offset) / n2), 8 << 3);
        return qb < 1 << 3 >> 1 ? 1 : ((QnExp2[qb & 7] >> (14 - (qb >> 3))) + 1) >> 1 << 1;
    }

    // ---------------------------------------------------------------- vectors

    private static uint PvqValue(int n, int k) => PvqU[PvqURow[Math.Min(n, k)] + Math.Max(n, k)];

    /// <summary>celt_cwrsi: index to pulse vector; returns its squared norm.</summary>
    private static uint DecodePulses(int n, int k, uint i, Span<int> y)
    {
        ReadOnlySpan<uint> u = PvqU;
        ReadOnlySpan<int> rows = PvqURow;
        uint norm = 0, p;
        int s, k0, val, at = 0;
        for (; n > 2; n--)
        {
            if (k >= n)
            {
                // Lots of pulses
                var row = u[rows[n]..];
                p = row[k + 1];
                s = i >= p ? -1 : 0;
                i -= p & (uint)s;
                k0 = k;
                if (row[n] > i)
                {
                    k = n;
                    do p = u[rows[--k] + n]; while (p > i);
                }
                else for (p = row[k]; p > i; p = row[k]) k--;
            }
            else
            {
                // Lots of dimensions
                p = u[rows[k] + n];
                uint q = u[rows[k + 1] + n];
                if (p <= i && i < q)
                {
                    i -= p;
                    y[at++] = 0;
                    continue;
                }
                s = i >= q ? -1 : 0;
                i -= q & (uint)s;
                k0 = k;
                do p = u[rows[--k] + n]; while (p > i);
            }
            i -= p;
            val = (k0 - k + s) ^ s;
            norm += (uint)(val * val);
            y[at++] = val;
        }

        p = 2 * (uint)k + 1;
        s = i >= p ? -1 : 0;
        i -= p & (uint)s;
        k0 = k;
        k = (int)((i + 1) / 2);
        if (k != 0) i -= 2 * (uint)k - 1;
        val = (k0 - k + s) ^ s;
        norm += (uint)(val * val);
        y[at++] = val;

        s = -(int)i;
        val = (k + s) ^ s;
        norm += (uint)(val * val);
        y[at] = val;
        return norm;
    }

    private static void Rotate(Span<float> x, int stride, float c, float s)
    {
        int len = x.Length;
        if (stride == 1)
        {
            // the value that both steps touch stays in a register
            float a = x[0];
            for (int i = 1; i < x.Length; i++)
            {
                float b = x[i];
                x[i - 1] = c * a - s * b;
                a = c * b + s * a;
            }
            x[len - 1] = a;
            if (len < 3) return;
            float hi = x[len - 2];
            for (int i = len - 3; i >= 0; i--)
            {
                float lo = x[i];
                x[i + 1] = c * hi + s * lo;
                hi = c * lo - s * hi;
            }
            x[0] = hi;
            return;
        }
        Span<float> x1 = x[..(len - stride)], x2 = x.Slice(stride, len - stride);
        int j = 0;
        if (stride >= 4)
        {
            Vector128<float> vc = Vector128.Create(c), vs = Vector128.Create(s);
            for (; j + 4 <= x1.Length; j += 4)
            {
                Vector128<float> a = Vector128.Create((ReadOnlySpan<float>)x1.Slice(j, 4)), b = Vector128.Create((ReadOnlySpan<float>)x2.Slice(j, 4));
                (vc * b + vs * a).CopyTo(x2.Slice(j, 4));
                (vc * a - vs * b).CopyTo(x1.Slice(j, 4));
            }
        }
        for (; j < x1.Length; j++)
        {
            float a = x1[j], b = x2[j];
            x2[j] = c * b + s * a;
            x1[j] = c * a - s * b;
        }
        j = len - 2 * stride - 1;
        if (stride >= 4)
        {
            Vector128<float> vc = Vector128.Create(c), vs = Vector128.Create(s);
            for (; j >= 3; j -= 4)
            {
                Vector128<float> a = Vector128.Create((ReadOnlySpan<float>)x1.Slice(j - 3, 4)), b = Vector128.Create((ReadOnlySpan<float>)x2.Slice(j - 3, 4));
                (vc * b + vs * a).CopyTo(x2.Slice(j - 3, 4));
                (vc * a - vs * b).CopyTo(x1.Slice(j - 3, 4));
            }
        }
        for (; j >= 0; j--)
        {
            float a = x1[j], b = x2[j];
            x2[j] = c * b + s * a;
            x1[j] = c * a - s * b;
        }
    }

    /// <summary>celt_exp_rotation, decoder direction.</summary>
    private static void ExpRotation(Span<float> x, int stride, int k, int spread)
    {
        int len = x.Length, stride2 = 0;
        if (2 * k >= len || spread == SpreadNone) return;
        float gain = (float)len / (len + (20 - 5 * spread) * k), theta = MathF.PI * gain * gain / 4;
        var (s, c) = MathF.SinCos(theta);
        if (len >= stride << 3)
        {
            // sqrt(len / stride) with rounding
            stride2 = 1;
            while ((stride2 * stride2 + stride2) * stride + (stride >> 2) < len) stride2++;
        }
        len /= stride;
        for (int i = 0; i < stride; i++)
        {
            var part = x.Slice(i * len, len);
            if (stride2 != 0) Rotate(part, stride2, s, c);
            Rotate(part, 1, c, s);
        }
    }

    private static uint CollapseMask(ReadOnlySpan<int> y, int blocks)
    {
        if (blocks <= 1) return 1;
        int n0 = y.Length / blocks;
        uint mask = 0;
        for (int i = 0; i < blocks; i++) if (y.Slice(i * n0, n0).ContainsAnyExcept(0)) mask |= 1u << i;
        return mask;
    }

    /// <summary>celt_alg_unquant.</summary>
    private uint Unquantize(ref OpusRangeDecoder rc, Span<float> x, int k, int blocks, float gain)
    {
        int n = x.Length;
        var y = _qcoeff.AsSpan(0, n);
        uint index = rc.ReadUint(PvqValue(n, k) + PvqValue(n, k + 1));
        gain /= MathF.Sqrt(DecodePulses(n, k, index, y));
        int i = 0;
        for (; i + 8 <= x.Length; i += 8) (Vector256.ConvertToSingle(Vector256.Create((ReadOnlySpan<int>)y.Slice(i, 8))) * gain).CopyTo(x.Slice(i, 8));
        for (; i < x.Length; i++) x[i] = gain * y[i];
        ExpRotation(x, blocks, k, _spread);
        return CollapseMask(y, blocks);
    }

    /// <summary>celt_stereo_merge.</summary>
    private static void StereoMerge(Span<float> x, Span<float> y, float mid)
    {
        y = y[..x.Length];
        float xp = mid * FloatDsp.ScalarProduct(x, y), side = FloatDsp.ScalarProduct(y, y);
        float e0 = mid * mid + side - 2 * xp, e1 = mid * mid + side + 2 * xp;
        if (e0 < 6e-4f || e1 < 6e-4f)
        {
            x.CopyTo(y);
            return;
        }
        float g0 = 1.0f / MathF.Sqrt(e0), g1 = 1.0f / MathF.Sqrt(e1);
        int i = 0;
        for (; i + 8 <= x.Length; i += 8)
        {
            Vector256<float> a = Vector256.Create((ReadOnlySpan<float>)x.Slice(i, 8)) * mid, b = Vector256.Create((ReadOnlySpan<float>)y.Slice(i, 8));
            ((a - b) * g0).CopyTo(x.Slice(i, 8));
            ((a + b) * g1).CopyTo(y.Slice(i, 8));
        }
        for (; i < x.Length; i++)
        {
            float a = mid * x[i], b = y[i];
            x[i] = g0 * (a - b);
            y[i] = g1 * (a + b);
        }
    }

    private void Interleave(Span<float> x, int n0, int stride, bool hadamard)
    {
        int n = n0 * stride;
        var tmp = _hadamard.AsSpan(0, n);
        var order = HadamardOrder.Slice(hadamard ? stride - 2 : 30, stride);
        for (int i = 0; i < order.Length; i++)
        {
            var src = x.Slice(order[i] * n0, n0);
            for (int j = 0, k = i; j < src.Length; j++, k += stride) tmp[k] = src[j];
        }
        tmp.CopyTo(x);
    }

    private void Deinterleave(Span<float> x, int n0, int stride, bool hadamard)
    {
        int n = n0 * stride;
        var tmp = _hadamard.AsSpan(0, n);
        var order = HadamardOrder.Slice(hadamard ? stride - 2 : 30, stride);
        for (int i = 0; i < order.Length; i++)
        {
            var dst = tmp.Slice(order[i] * n0, n0);
            for (int j = 0, k = i; j < dst.Length; j++, k += stride) dst[j] = x[k];
        }
        tmp.CopyTo(x);
    }

    private static void Haar(Span<float> x, int n0, int stride)
    {
        const float R = 0.70710678118654752440f;
        n0 >>= 1;
        x = x[..(2 * n0 * stride)];
        for (; x.Length > 0; x = x[(2 * stride)..])
        {
            Span<float> a = x[..stride], b = x.Slice(stride, stride);
            for (int i = 0; i < a.Length; i++)
            {
                float x0 = a[i], x1 = b[i];
                a[i] = (x0 + x1) * R;
                b[i] = (x0 - x1) * R;
            }
        }
    }

    // ---------------------------------------------------------------- bands

    /// <summary>
    /// quant_band_template for decoding. Empty spans stand for the null pointers of C; y is empty unless the band is stereo.
    /// Returns the collapse mask.
    /// </summary>
    private uint DecodeBand(ref OpusRangeDecoder rc, int band, Span<float> x, Span<float> y, int b, int blocks, Span<float> lowband, int duration,
        Span<float> lowbandOut, int level, float gain, Span<float> scratch, int fill)
    {
        int n = x.Length;
        bool stereo = !y.IsEmpty;
        if (n == 1)
        {
            x[0] = Sign(ref rc);
            if (stereo) y[0] = Sign(ref rc);
            if (!lowbandOut.IsEmpty) lowbandOut[0] = x[0];
            return 1;
        }

        int nb = n / blocks, b0 = blocks, nb0 = nb, timeDivide = 0, recombine = 0;
        bool longBlocks = b0 == 1;
        if (!stereo && level == 0)
        {
            int change = _tfChange[band];
            if (change > 0) recombine = change;
            // Recombine bands to increase the frequency resolution
            if (!lowband.IsEmpty && (recombine != 0 || (nb & 1) == 0 && change < 0 || b0 > 1))
            {
                lowband[..n].CopyTo(scratch);
                lowband = scratch[..n];
            }
            for (int k = 0; k < recombine; k++)
            {
                if (!lowband.IsEmpty) Haar(lowband, n >> k, 1 << k);
                fill = BitInterleave[fill & 0xf] | BitInterleave[fill >> 4 & 0xf] << 2;
            }
            blocks >>= recombine;
            nb <<= recombine;
            // Increase the time resolution
            while ((nb & 1) == 0 && change < 0)
            {
                if (!lowband.IsEmpty) Haar(lowband, nb, blocks);
                fill |= fill << blocks;
                blocks <<= 1;
                nb >>= 1;
                timeDivide++;
                change++;
            }
            b0 = blocks;
            nb0 = nb;
            // Time order instead of frequency order
            if (b0 > 1 && !lowband.IsEmpty) Deinterleave(lowband, nb >> recombine, b0 << recombine, longBlocks);
        }

        // If we need 1.5 more bits than we can produce, split the band in two
        var cache = CacheBits[CacheIndex[(duration + 1) * MaxBands + band]..];
        uint cm;
        if (stereo) cm = DecodeSplit(ref rc, band, x, y, true, b, b0, blocks, lowband, duration, lowbandOut, level, gain, scratch, fill);
        else if (duration >= 0 && b > cache[cache[0]] + 12 && n > 2)
        {
            int half = n >> 1;
            if (blocks == 1) fill = fill & 1 | fill << 1;
            cm = DecodeSplit(ref rc, band, x[..half], x.Slice(half, half), false, b, b0, (blocks + 1) >> 1, lowband, duration - 1, lowbandOut, level, gain, scratch, fill);
        }
        else cm = DecodeLeaf(ref rc, cache, x, b, blocks, lowband, gain, fill);
        if (stereo || level != 0) return cm;

        // Undo the reorganisation from time order to frequency order, then the time-frequency changes
        if (b0 > 1) Interleave(x, nb >> recombine, b0 << recombine, longBlocks);
        nb = nb0;
        blocks = b0;
        for (int k = 0; k < timeDivide; k++)
        {
            blocks >>= 1;
            nb <<= 1;
            cm |= cm >> blocks;
            Haar(x, nb, blocks);
        }
        for (int k = 0; k < recombine; k++)
        {
            cm = BitDeinterleave[(int)cm & 0xf];
            Haar(x, n >> k, 1 << k);
        }
        blocks <<= recombine;
        // Scale the output for later folding
        if (!lowbandOut.IsEmpty) FloatDsp.MulScalar(lowbandOut[..n], x, MathF.Sqrt(n));
        return cm & ((1u << blocks) - 1);
    }

    private float Sign(ref OpusRangeDecoder rc)
    {
        if (_remaining2 < 1 << 3) return 1;
        _remaining2 -= 1 << 3;
        return rc.ReadRaw(1) != 0 ? -1 : 1;
    }

    /// <summary>The band without a split.</summary>
    private uint DecodeLeaf(ref OpusRangeDecoder rc, ReadOnlySpan<byte> cache, Span<float> x, int b, int blocks, ReadOnlySpan<float> lowband, float gain, int fill)
    {
        int q = BitsToPulses(cache, b), bits = PulsesToBits(cache, q);
        _remaining2 -= bits;
        // Never bust the budget
        while (_remaining2 < 0 && q > 0)
        {
            _remaining2 += bits;
            bits = PulsesToBits(cache, --q);
            _remaining2 -= bits;
        }
        if (q != 0) return Unquantize(ref rc, x, q < 8 ? q : (8 + (q & 7)) << ((q >> 3) - 1), blocks, gain);

        uint mask = (1u << blocks) - 1;
        fill &= (int)mask;
        if (fill == 0)
        {
            x.Clear();
            return 0;
        }
        uint seed = _seed;
        if (lowband.IsEmpty)
            for (int i = 0; i < x.Length; i++)
            {
                seed = 1664525 * seed + 1013904223;
                x[i] = (int)seed >> 20;
            }
        else
        {
            // Folded spectrum, with noise about 48 dB below the "normal" folding level
            lowband = lowband[..x.Length];
            for (int i = 0; i < x.Length; i++)
            {
                seed = 1664525 * seed + 1013904223;
                x[i] = lowband[i] + (int)((seed >> 14 & 2) - 1) * (1.0f / 256);
            }
            mask = (uint)fill;
        }
        _seed = seed;
        Renormalize(x, gain);
        return mask;
    }

    /// <summary>A band in two halves (mid and side, or two parts of the spectrum) with an angle between them. b0 is the number of blocks before the split.</summary>
    private uint DecodeSplit(ref OpusRangeDecoder rc, int band, Span<float> x, Span<float> y, bool stereo, int b, int b0, int blocks, Span<float> lowband, int duration,
        Span<float> lowbandOut, int level, float gain, Span<float> scratch, int fill)
    {
        int n = x.Length, theta = 0;
        bool invert = false;
        // The resolution of the split parameter theta
        int pulseCap = LogFreqRange[band] + duration * 8, offset = (pulseCap >> 1) - (stereo && n == 2 ? 16 : 4);
        int qn = stereo && band >= _intensityStereo ? 1 : ComputeQn(n, b, offset, pulseCap, stereo), tell = rc.TellFrac;
        if (qn != 1)
        {
            // Uniform pdf for the time split, a step for stereo, and a triangular one for the rest
            if (stereo && n > 2) theta = rc.ReadStep(qn / 2);
            else if (stereo || b0 > 1) theta = (int)rc.ReadUint((uint)qn + 1);
            else theta = rc.ReadTriangular(qn);
            theta = theta * 16384 / qn;
        }
        else if (stereo) invert = b > 2 << 3 && _remaining2 > 2 << 3 && rc.ReadLog(2) && _applyPhaseInversion;
        int qalloc = rc.TellFrac - tell, imid, iside, delta, origFill = fill, mask = (1 << blocks) - 1;
        b -= qalloc;
        if (theta == 0)
        {
            (imid, iside, delta) = (32767, 0, -16384);
            fill &= mask;
        }
        else if (theta == 16384)
        {
            (imid, iside, delta) = (0, 32767, 16384);
            fill &= mask << blocks;
        }
        else
        {
            imid = Cos(theta);
            iside = Cos(16384 - theta);
            // The mid vs side allocation that minimizes the squared error
            delta = RoundMul16((n - 1) << 7, Log2Tan(iside, imid));
        }
        float mid = imid / 32768.0f, side = iside / 32768.0f;

        uint cm;
        if (n == 2 && stereo)
        {
            // Mid and side are orthogonal: one bit is enough for the side
            int sbits = theta != 0 && theta != 16384 ? 1 << 3 : 0;
            _remaining2 -= qalloc + sbits;
            bool swap = theta > 8192;
            Span<float> x2 = swap ? y : x, y2 = swap ? x : y;
            float sign = sbits != 0 && rc.ReadRaw(1) != 0 ? -1 : 1;
            // the original fill because the side is folded, and theta = 16384 clears its low bits
            cm = DecodeBand(ref rc, band, x2, default, b - sbits, blocks, lowband, duration, lowbandOut, level, gain, scratch, origFill);
            y2[0] = -sign * x2[1];
            y2[1] = sign * x2[0];
            for (int i = 0; i < 2; i++)
            {
                float m = x[i] * mid, s = y[i] * side;
                x[i] = m - s;
                y[i] = m + s;
            }
        }
        else
        {
            // Give more bits to low-energy MDCTs than they would otherwise deserve
            if (b0 > 1 && !stereo && (theta & 0x3fff) != 0)
            {
                if (theta > 8192) delta -= delta >> (4 - duration);
                else delta = Math.Min(0, delta + (n << 3 >> (5 - duration)));
            }
            int mbits = (b - delta) / 2;
            mbits = mbits < 0 ? 0 : Math.Min(mbits, b); // av_clip, b can be negative
            int sbits = b - mbits, shift = stereo ? 0 : b0 >> 1;
            _remaining2 -= qalloc;
            var lowband2 = !lowband.IsEmpty && !stereo ? lowband[n..] : default;
            var out1 = stereo ? lowbandOut : default;
            int nextLevel = stereo ? 0 : level + 1, rebalance = _remaining2;
            float midGain = stereo ? 1.0f : gain * mid; // the normalized mid is needed for folding later
            if (mbits >= sbits)
            {
                cm = DecodeBand(ref rc, band, x, default, mbits, blocks, lowband, duration, out1, nextLevel, midGain, scratch, fill);
                rebalance = mbits - (rebalance - _remaining2);
                if (rebalance > 3 << 3 && theta != 0) sbits += rebalance - (3 << 3);
                cm |= DecodeBand(ref rc, band, y, default, sbits, blocks, lowband2, duration, default, nextLevel, gain * side, default, fill >> blocks) << shift;
            }
            else
            {
                cm = DecodeBand(ref rc, band, y, default, sbits, blocks, lowband2, duration, default, nextLevel, gain * side, default, fill >> blocks) << shift;
                rebalance = sbits - (rebalance - _remaining2);
                if (rebalance > 3 << 3 && theta != 16384) mbits += rebalance - (3 << 3);
                cm |= DecodeBand(ref rc, band, x, default, mbits, blocks, lowband, duration, out1, nextLevel, midGain, scratch, fill);
            }
        }
        if (!stereo) return cm;
        if (n > 2) StereoMerge(x, y, mid);
        if (invert) FloatDsp.MulScalar(y, y, -1);
        return cm;
    }
}
