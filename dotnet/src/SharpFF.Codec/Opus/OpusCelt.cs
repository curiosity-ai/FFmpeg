// Port of libavcodec/opus/dec_celt.c, celt.c (decoding) and dsp.c (LGPL-2.1-or-later).
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;
using SharpFF.Util.Tx;
using static SharpFF.Codec.Opus.OpusTables;

namespace SharpFF.Codec.Opus;

/// <summary>CeltFrame: decodes the MDCT layer. The band shapes are in OpusPvq.cs.</summary>
internal sealed partial class OpusCelt
{
    private const int MaxBands = 21, Overlap = 120, BufferStart = 1024, MaxFrame = 960, MaxFineBits = 8, FineOffset = 21, Vectors = 11, AllocSteps = 6;
    private const int SpreadNone = 0, SpreadNormal = 2, SpreadAggressive = 3;
    private const float EnergySilence = -28.0f;

    [InlineArray(3)]
    private struct Gains { private float _e; }

    private sealed class Block
    {
        public readonly float[] Energy = new float[MaxBands], Prev0 = new float[MaxBands], Prev1 = new float[MaxBands];
        public readonly byte[] CollapseMasks = new byte[MaxBands];
        /// <summary>Output of the transform and past output for the postfilter.</summary>
        public readonly float[] Buffer = new float[2048];
        public readonly float[] Coeffs = new float[MaxFrame];
        public int PeriodNew, Period, PeriodOld;
        public Gains GainsNew, Gains, GainsOld;
        public float Emphasis;
    }

    private readonly Block[] _block = [new(), new()];
    private readonly Mdct[] _imdct = [new(120, true, -1f / 32768), new(240, true, -1f / 32768), new(480, true, -1f / 32768), new(960, true, -1f / 32768)];
    private readonly int _outputChannels;
    private readonly bool _applyPhaseInversion;
    private readonly float[] _norm = new float[2 * 8 * 100], _lowbandScratch = new float[8 * 22];
    private int _channels, _size, _startBand, _endBand, _codedBands, _blocks, _blockSize, _anticollapseNeeded, _intensityStereo, _spread, _frameBits, _remaining, _remaining2;
    private bool _transient, _dualStereo, _flushed;
    private uint _seed;
    private readonly int[] _caps = new int[MaxBands], _fineBits = new int[MaxBands], _pulses = new int[MaxBands], _tfChange = new int[MaxBands];
    private readonly bool[] _finePriority = new bool[MaxBands];

    public OpusCelt(int outputChannels, bool applyPhaseInversion)
    {
        (_outputChannels, _applyPhaseInversion) = (outputChannels, applyPhaseInversion);
        Flush();
    }

    /// <summary>ff_celt_flush.</summary>
    public void Flush()
    {
        if (_flushed) return;
        foreach (var b in _block)
        {
            b.Prev0.AsSpan().Fill(EnergySilence);
            b.Prev1.AsSpan().Fill(EnergySilence);
            b.Energy.AsSpan().Clear();
            b.Buffer.AsSpan().Clear();
            b.Gains = b.GainsOld = b.GainsNew = default;
            b.Emphasis = 0;
        }
        _seed = 0;
        _flushed = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint Random() => _seed = 1664525 * _seed + 1013904223;

    /// <summary>celt_renormalize_vector.</summary>
    private static void Renormalize(Span<float> x, float gain) => FloatDsp.MulScalar(x, x, gain / MathF.Sqrt(1e-15f + TensorPrimitives.SumOfSquares(x)));

    // ---------------------------------------------------------------- energies

    private void DecodeCoarseEnergy(ref OpusRangeDecoder rc)
    {
        float prev0 = 0, prev1 = 0, alpha = AlphaCoef[_size], beta = BetaCoef[_size];
        int intra = 0;
        if (rc.Tell + 3 <= _frameBits && rc.ReadLog(3))
        {
            alpha = 0;
            beta = 1.0f - 4915.0f / 32768.0f;
            intra = 1;
        }
        var model = CoarseEnergyDist.Slice((_size * 2 + intra) * 42, 42);
        for (int i = 0; i < MaxBands; i++)
            for (int j = 0; j < _channels; j++)
            {
                ref float energy = ref _block[j].Energy[i];
                if (i < _startBand || i >= _endBand)
                {
                    energy = 0;
                    continue;
                }
                int available = _frameBits - rc.Tell;
                float value;
                if (available >= 15)
                {
                    int k = Math.Min(i, 20) << 1;
                    value = rc.ReadLaplace((uint)model[k] << 7, model[k + 1] << 6);
                }
                else if (available >= 2)
                {
                    int x = rc.ReadCdf(Tapset);
                    value = (x >> 1) ^ -(x & 1);
                }
                else value = available >= 1 && !rc.ReadLog(1) ? 0 : -1;

                ref float prev = ref j == 0 ? ref prev0 : ref prev1;
                energy = Math.Max(-9.0f, energy) * alpha + prev + value;
                prev += beta * value;
            }
    }

    private void DecodeFineEnergy(ref OpusRangeDecoder rc)
    {
        for (int i = _startBand; i < _endBand; i++)
        {
            int bits = _fineBits[i];
            if (bits == 0) continue;
            for (int j = 0; j < _channels; j++) _block[j].Energy[i] += (rc.ReadRaw(bits) + 0.5f) * (1 << (14 - bits)) / 16384.0f - 0.5f;
        }
    }

    private void DecodeFinalEnergy(ref OpusRangeDecoder rc)
    {
        int left = _frameBits - rc.Tell;
        for (int priority = 0; priority < 2; priority++)
            for (int i = _startBand; i < _endBand && left >= _channels; i++)
            {
                if (_finePriority[i] != (priority != 0) || _fineBits[i] >= MaxFineBits) continue;
                for (int j = 0; j < _channels; j++, left--) _block[j].Energy[i] += (rc.ReadRaw(1) - 0.5f) * (1 << (14 - _fineBits[i] - 1)) / 16384.0f;
            }
    }

    private void DecodeTfChanges(ref OpusRangeDecoder rc)
    {
        int diff = 0, changed = 0, bits = _transient ? 2 : 4, consumed = rc.Tell, selectBit = _size != 0 && consumed + bits + 1 <= _frameBits ? 1 : 0;
        for (int i = _startBand; i < _endBand; i++)
        {
            if (consumed + bits + selectBit <= _frameBits)
            {
                diff ^= rc.ReadLog(bits) ? 1 : 0;
                consumed = rc.Tell;
                changed |= diff;
            }
            _tfChange[i] = diff;
            bits = _transient ? 4 : 5;
        }
        var table = TfSelect.Slice((_size * 2 + (_transient ? 1 : 0)) * 4, 4);
        int select = selectBit != 0 && table[changed] != table[2 + changed] && rc.ReadLog(1) ? 2 : 0;
        for (int i = _startBand; i < _endBand; i++) _tfChange[i] = table[select + _tfChange[i]];
    }

    private void Denormalize(Block block)
    {
        for (int i = _startBand; i < _endBand; i++)
        {
            var d = block.Coeffs.AsSpan(FreqBands[i] << _size, FreqRange[i] << _size);
            FloatDsp.MulScalar(d, d, MathF.Pow(2, Math.Min(block.Energy[i] + MeanEnergy[i], 32.0f)));
        }
    }

    private void Anticollapse(Block block)
    {
        for (int i = _startBand; i < _endBand; i++)
        {
            int range = FreqRange[i], blocks = 1 << _size, depth = (1 + _pulses[i]) / (range << _size);
            bool renormalize = false;
            float thresh = MathF.Pow(2, -1.0f - 0.125f * depth), sqrt1 = 1.0f / MathF.Sqrt(range << _size);
            float prev0 = block.Prev0[i], prev1 = block.Prev1[i];
            if (_channels == 1)
            {
                prev0 = Math.Max(prev0, _block[1].Prev0[i]);
                prev1 = Math.Max(prev1, _block[1].Prev1[i]);
            }
            float diff = Math.Max(0, block.Energy[i] - Math.Min(prev0, prev1)), r = MathF.Pow(2, 1 - diff);
            if (_size == 3) r *= MathF.Sqrt(2);
            r = Math.Min(thresh, r) * sqrt1;
            var x = block.Coeffs.AsSpan(FreqBands[i] << _size, range << _size);
            for (int k = 0; k < blocks; k++)
            {
                if ((block.CollapseMasks[i] & 1 << k) != 0) continue;
                for (int j = k; j < x.Length; j += blocks) x[j] = (Random() & 0x8000) != 0 ? r : -r;
                renormalize = true;
            }
            if (renormalize) Renormalize(x, 1.0f);
        }
    }

    // ---------------------------------------------------------------- postfilter and de-emphasis

    private int ParsePostfilter(ref OpusRangeDecoder rc, int consumed)
    {
        _block[0].GainsNew = _block[1].GainsNew = default;
        if (_startBand != 0 || consumed + 16 > _frameBits) return consumed;
        if (rc.ReadLog(1))
        {
            int octave = (int)rc.ReadUint(6), period = (16 << octave) + (int)rc.ReadRaw(4 + octave) - 1;
            float gain = 0.09375f * (rc.ReadRaw(3) + 1);
            int tapset = rc.Tell + 2 <= _frameBits ? rc.ReadCdf(Tapset) : 0;
            foreach (var b in _block)
            {
                b.PeriodNew = Math.Max(period, 15);
                for (int k = 0; k < 3; k++) b.GainsNew[k] = gain * PostfilterTaps[tapset * 3 + k];
            }
        }
        return rc.Tell;
    }

    /// <summary>
    /// celt_postfilter_apply_transition: cross-fades between two filters, in the operation order and precision (double) of C. The periods
    /// are at least 15 when the gains are not zero, so 8 samples are independent.
    /// </summary>
    private static void PostfilterTransition(Block block, int at)
    {
        if (block.Gains[0] == 0 && block.GainsOld[0] == 0) return;
        Vector256<double> g00 = Vector256.Create((double)block.GainsOld[0]), g01 = Vector256.Create((double)block.GainsOld[1]), g02 = Vector256.Create((double)block.GainsOld[2]);
        Vector128<float> g10 = Vector128.Create(block.Gains[0]), g11 = Vector128.Create(block.Gains[1]), g12 = Vector128.Create(block.Gains[2]);
        var data = block.Buffer.AsSpan(at, Overlap);
        ReadOnlySpan<float> old = block.Buffer.AsSpan(at - block.PeriodOld - 2, Overlap + 4), cur = block.Buffer.AsSpan(at - block.Period - 2, Overlap + 4);
        for (int i = 0; i < Overlap; i += 4)
        {
            var w = Vector128.Create(Window2.Slice(i, 4));
            var v = Vector256<double>.One - Wide(w);
            ReadOnlySpan<float> o = old.Slice(i, 8), c = cur.Slice(i, 8);
            var sum = v * g00 * Wide(Vector128.Create(o.Slice(2, 4)));
            sum += v * g01 * Wide(Vector128.Create(o.Slice(1, 4)) + Vector128.Create(o.Slice(3, 4)));
            sum += v * g02 * Wide(Vector128.Create(o[..4]) + Vector128.Create(o.Slice(4, 4)));
            sum += Wide(w * g10 * Vector128.Create(c.Slice(2, 4)));
            sum += Wide(w * g11 * (Vector128.Create(c.Slice(3, 4)) + Vector128.Create(c.Slice(1, 4))));
            sum += Wide(w * g12 * (Vector128.Create(c.Slice(4, 4)) + Vector128.Create(c[..4])));
            sum += Wide(Vector128.Create((ReadOnlySpan<float>)data.Slice(i, 4)));
            Vector128.Narrow(sum.GetLower(), sum.GetUpper()).CopyTo(data.Slice(i, 4));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<double> Wide(Vector128<float> f)
        {
            var (lo, hi) = Vector128.Widen(f);
            return Vector256.Create(lo, hi);
        }
    }

    /// <summary>opus_postfilter in the operation order of x86/opusdsp.asm, which uses FMA; the length is a multiple of 8.</summary>
    private static void PostfilterRun(Block block, int at, int len)
    {
        Vector256<float> g0 = Vector256.Create(block.Gains[0]), g1 = Vector256.Create(block.Gains[1]), g2 = Vector256.Create(block.Gains[2]);
        var data = block.Buffer.AsSpan(at, len);
        ReadOnlySpan<float> past = block.Buffer.AsSpan(at - block.Period - 2, len + 4);
        for (int i = 0; i + 8 <= data.Length; i += 8)
        {
            var p = past.Slice(i, 12);
            var sum = Vector256.MultiplyAddEstimate(Vector256.Create(p.Slice(4, 8)), g2, Vector256.Create(p[..8]) * g2);
            sum = Vector256.MultiplyAddEstimate(Vector256.Create(p.Slice(3, 8)) + Vector256.Create(p.Slice(1, 8)), g1, sum);
            (Vector256.MultiplyAddEstimate(Vector256.Create(p.Slice(2, 8)), g0, Vector256.Create((ReadOnlySpan<float>)data.Slice(i, 8))) + sum).CopyTo(data.Slice(i, 8));
        }
    }

    private static void Shift(Block b) => (b.PeriodOld, b.GainsOld) = (b.Period, b.Gains);

    private void Postfilter(Block b)
    {
        int len = _blockSize * _blocks, filter = len - 2 * Overlap;
        PostfilterTransition(b, BufferStart);
        Shift(b);
        (b.Period, b.Gains) = (b.PeriodNew, b.GainsNew);
        if (len > Overlap)
        {
            PostfilterTransition(b, BufferStart + Overlap);
            if (b.Gains[0] > 1.192092896e-07f && filter > 0) PostfilterRun(b, BufferStart + 2 * Overlap, filter);
            Shift(b);
        }
        b.Buffer.AsSpan(len, BufferStart + Overlap / 2).CopyTo(b.Buffer);
    }

    /// <summary>opus_deemphasis: y[i] = x[i] + c * y[i - 1], 4 samples at a time in the operation order of x86/opusdsp.asm (with FMA).</summary>
    private static float Deemphasis(Span<float> dst, ReadOnlySpan<float> src, float state)
    {
        var c = Vector128.Create(DeemphWeights[..4]);
        float c1 = c[0], c2 = c[1], c3 = c[2];
        Vector128<float> w1 = Vector128.Create(0, c1, c1, c1), w2 = Vector128.Create(0, 0, c2, c2), w3 = Vector128.Create(0, 0, 0, c3), s = Vector128.Create(state);
        for (int i = 0; i + 4 <= dst.Length; i += 4)
        {
            var x = Vector128.Create(src.Slice(i, 4));
            var y = Vector128.MultiplyAddEstimate(w1, Vector128.Shuffle(x, Vector128.Create(0, 0, 1, 2)), x);
            y = Vector128.MultiplyAddEstimate(w2, Vector128.Shuffle(x, Vector128.Create(0, 0, 0, 1)), y);
            y = Vector128.MultiplyAddEstimate(w3, Vector128.Shuffle(x, Vector128.Create(0, 0, 0, 0)), y);
            y = Vector128.MultiplyAddEstimate(s, c, y);
            y.CopyTo(dst.Slice(i, 4));
            s = Vector128.Shuffle(y, Vector128.Create(3, 3, 3, 3));
        }
        return s.ToScalar();
    }

    // ---------------------------------------------------------------- frames

    /// <summary>ff_celt_decode_frame. The raw bits of rc must be set up; out1 is unused with one output channel.</summary>
    public void Decode(ref OpusRangeDecoder rc, Span<float> out0, Span<float> out1, int channels, int frameSize, int startBand, int endBand)
    {
        (_channels, _startBand, _endBand, _frameBits, _flushed) = (channels, startBand, endBand, rc.RawBytes * 8, false);
        _size = System.Numerics.BitOperations.Log2((uint)frameSize / 120);
        for (int i = 0; i < channels; i++)
        {
            _block[i].Coeffs.AsSpan().Clear();
            _block[i].CollapseMasks.AsSpan().Clear();
        }

        int consumed = rc.Tell;
        bool silence = consumed >= _frameBits || consumed == 1 && rc.ReadLog(15);
        if (silence)
        {
            consumed = _frameBits;
            rc.TotalBits += (uint)(_frameBits - rc.Tell);
        }
        consumed = ParsePostfilter(ref rc, consumed);
        _transient = _size != 0 && consumed + 3 <= _frameBits && rc.ReadLog(3);
        _blocks = _transient ? 1 << _size : 1;
        _blockSize = frameSize / _blocks;
        var b0 = _block[0];
        var b1 = _block[1];
        if (channels == 1) TensorPrimitives.Max(b0.Energy, b1.Energy, b0.Energy);

        DecodeCoarseEnergy(ref rc);
        DecodeTfChanges(ref rc);
        AllocateBits(ref rc);
        DecodeFineEnergy(ref rc);
        DecodeBands(ref rc);
        bool anticollapse = _anticollapseNeeded != 0 && rc.ReadRaw(1) != 0;
        DecodeFinalEnergy(ref rc);

        for (int i = 0; i < channels; i++)
        {
            if (anticollapse) Anticollapse(_block[i]);
            Denormalize(_block[i]);
        }

        // stereo -> mono downmix
        bool downmix = _outputChannels < channels;
        if (downmix) TensorPrimitives.Add(b0.Coeffs.AsSpan(0, frameSize), b1.Coeffs.AsSpan(0, frameSize), b0.Coeffs);
        else if (_outputChannels > channels) b0.Coeffs.AsSpan(0, frameSize).CopyTo(b1.Coeffs);
        if (silence)
            foreach (var b in _block)
            {
                b.Energy.AsSpan().Fill(EnergySilence);
                b.Coeffs.AsSpan().Clear();
            }

        var window = WindowPadded.Slice(8, Overlap);
        var imdct = _imdct[_transient ? 0 : _size];
        for (int i = 0; i < _outputChannels; i++)
        {
            var b = _block[i];
            for (int j = 0; j < _blocks; j++)
            {
                var d = b.Buffer.AsSpan(BufferStart + j * _blockSize);
                imdct.Transform(b.Coeffs.AsSpan(j), d.Slice(Overlap / 2, _blockSize), _blocks);
                FloatDsp.MulWindow(d, d, d[(Overlap / 2)..], window, Overlap / 2);
            }
            if (downmix)
            {
                var d = b.Buffer.AsSpan(BufferStart, frameSize);
                FloatDsp.MulScalar(d, d, 0.5f);
            }
            Postfilter(b);
            float e = Deemphasis((i == 0 ? out0 : out1)[..frameSize], b.Buffer.AsSpan(BufferStart - frameSize, frameSize), b.Emphasis);
            b.Emphasis = float.IsNormal(e) ? e : 0;
        }

        if (channels == 1) b0.Energy.CopyTo(b1.Energy);
        foreach (var b in _block)
        {
            if (!_transient)
            {
                b.Prev0.CopyTo(b.Prev1);
                b.Energy.CopyTo(b.Prev0);
            }
            else TensorPrimitives.Min(b.Prev0, b.Energy, b.Prev0);
            b.Prev0.AsSpan(0, startBand).Fill(EnergySilence);
            b.Energy.AsSpan(0, startBand).Clear();
            b.Prev0.AsSpan(endBand).Fill(EnergySilence);
            b.Energy.AsSpan(endBand).Clear();
        }
        _seed = rc.Range;
    }

    private int Norm(int bits) => bits << (_channels - 1) << _size >> 2;

    /// <summary>ff_celt_bitalloc.</summary>
    private void AllocateBits(ref OpusRangeDecoder rc)
    {
        int start = _startBand, end = _endBand, channels = _channels, size = _size, minimum = channels << 3;
        int skipStart = start, skipBit = 0, intensityBit = 0, dualBit = 0, dynalloc = 6, extra = 0;
        Span<int> boost = stackalloc int[MaxBands], trimOffset = stackalloc int[MaxBands], threshold = stackalloc int[MaxBands], bits1 = stackalloc int[MaxBands], bits2 = stackalloc int[MaxBands];
        boost.Clear();
        _spread = rc.Tell + 4 <= _frameBits ? rc.ReadCdf(Spread) : SpreadNormal;

        var statics = StaticCaps.Slice((size * 2 + channels - 1) * MaxBands, MaxBands);
        for (int i = 0; i < MaxBands; i++) _caps[i] = Norm((statics[i] + 64) * FreqRange[i]);

        // Band boosts
        int left = _frameBits << 3; // in 1/8 bits
        for (int i = start; i < end; i++)
        {
            int quanta = FreqRange[i] << (channels - 1) << size, d = dynalloc;
            quanta = Math.Min(quanta << 3, Math.Max(6 << 3, quanta));
            while (rc.TellFrac + (d << 3) < left && boost[i] < _caps[i])
            {
                if (!rc.ReadLog(d)) break;
                boost[i] += quanta;
                left -= quanta;
                d = 1;
            }
            if (boost[i] != 0) dynalloc = Math.Max(dynalloc - 1, 2);
        }

        int allocTrim = rc.TellFrac + (6 << 3) <= left ? rc.ReadCdf(AllocTrim) : 5;

        // Reservations: anti-collapse, band skipping, intensity and dual stereo
        left = (_frameBits << 3) - rc.TellFrac - 1;
        _anticollapseNeeded = _transient && size >= 2 && left >= (size + 2) << 3 ? 1 << 3 : 0;
        left -= _anticollapseNeeded;
        if (left >= 1 << 3) skipBit = 1 << 3;
        left -= skipBit;
        if (channels == 2)
        {
            intensityBit = Log2Frac[end - start];
            if (intensityBit <= left)
            {
                left -= intensityBit;
                if (left >= 1 << 3) left -= dualBit = 1 << 3;
            }
            else intensityBit = 0;
        }

        for (int i = start; i < end; i++)
        {
            int range = FreqRange[i], duration = size + 3;
            threshold[i] = Math.Max(3 * range << duration >> 4, minimum);
            trimOffset[i] = (allocTrim - 5 - size) * (range * (end - i - 1) << (duration + channels - 1)) >> 6;
            if (range << size == 1) trimOffset[i] -= minimum;
        }

        int low = 1, high = Vectors - 1;
        while (low <= high)
        {
            int center = (low + high) >> 1, sum = 0;
            bool done = false;
            for (int i = end - 1; i >= start; i--)
            {
                int bits = Norm(FreqRange[i] * StaticAlloc[center * MaxBands + i]);
                if (bits != 0) bits = Math.Max(bits + trimOffset[i], 0);
                bits += boost[i];
                if (bits >= threshold[i] || done)
                {
                    done = true;
                    sum += Math.Min(bits, _caps[i]);
                }
                else if (bits >= minimum) sum += minimum;
            }
            if (sum > left) high = center - 1;
            else low = center + 1;
        }
        high = low--;

        for (int i = start; i < end; i++)
        {
            int a = Norm(FreqRange[i] * StaticAlloc[low * MaxBands + i]), b = high >= Vectors ? _caps[i] : Norm(FreqRange[i] * StaticAlloc[high * MaxBands + i]);
            if (a != 0) a = Math.Max(a + trimOffset[i], 0);
            if (b != 0) b = Math.Max(b + trimOffset[i], 0);
            if (low != 0) a += boost[i];
            b += boost[i];
            if (boost[i] != 0) skipStart = i;
            bits1[i] = a;
            bits2[i] = Math.Max(b - a, 0);
        }

        low = 0;
        high = 1 << AllocSteps;
        for (int k = 0; k < AllocSteps; k++)
        {
            int center = (low + high) >> 1, sum = 0;
            bool done = false;
            for (int j = end - 1; j >= start; j--)
            {
                int bits = bits1[j] + (center * bits2[j] >> AllocSteps);
                if (bits >= threshold[j] || done)
                {
                    done = true;
                    sum += Math.Min(bits, _caps[j]);
                }
                else if (bits >= minimum) sum += minimum;
            }
            if (sum > left) high = center;
            else low = center;
        }

        int total = 0;
        bool above = false;
        for (int i = end - 1; i >= start; i--)
        {
            int bits = bits1[i] + (low * bits2[i] >> AllocSteps);
            if (bits >= threshold[i] || above) above = true;
            else bits = bits >= minimum ? minimum : 0;
            total += _pulses[i] = Math.Min(bits, _caps[i]);
        }

        // Band skipping
        int first = FreqBands[start], coded = end, remaining, perBin;
        for (; ; coded--)
        {
            int j = coded - 1;
            if (j == skipStart)
            {
                left += skipBit;
                break;
            }
            remaining = left - total;
            perBin = remaining / (FreqBands[j + 1] - first);
            remaining -= perBin * (FreqBands[j + 1] - first);
            int allocation = _pulses[j] + perBin * FreqRange[j] + Math.Max(remaining - (FreqBands[j] - first), 0);
            if (allocation >= Math.Max(threshold[j], (channels + 1) << 3))
            {
                if (rc.ReadLog(1)) break; // do not skip
                total += 1 << 3;
                allocation -= 1 << 3;
            }
            total -= _pulses[j];
            if (intensityBit != 0)
            {
                total -= intensityBit;
                intensityBit = Log2Frac[j - start];
                total += intensityBit;
            }
            total += _pulses[j] = allocation >= minimum ? minimum : 0;
        }
        _codedBands = coded;

        _intensityStereo = intensityBit != 0 ? start + (int)rc.ReadUint((uint)(coded + 1 - start)) : 0;
        _dualStereo = false;
        if (_intensityStereo <= start) left += dualBit;
        else if (dualBit != 0) _dualStereo = rc.ReadLog(1);

        // The remaining bits go to the lower bands
        remaining = left - total;
        perBin = remaining / (FreqBands[coded] - first);
        remaining -= perBin * (FreqBands[coded] - first);
        int band = start;
        for (; band < coded; band++)
        {
            int bits = Math.Min(remaining, FreqRange[band]);
            _pulses[band] += bits + perBin * FreqRange[band];
            remaining -= bits;
        }

        for (band = start; band < coded; band++)
        {
            int n = FreqRange[band] << size, prevExtra = extra, p = _pulses[band] + extra, fine;
            bool priority;
            if (n > 1)
            {
                extra = Math.Max(p - _caps[band], 0);
                p -= extra;
                // intensity stereo makes use of an extra degree of freedom
                int dof = n * channels + (channels == 2 && n > 2 && !_dualStereo && band < _intensityStereo ? 1 : 0);
                int temp = dof * (LogFreqRange[band] + (size << 3)), offset = (temp >> 1) - dof * FineOffset;
                if (n == 2) offset += dof << 1;
                if (p + offset < 2 * (dof << 3)) offset += temp >> 2;
                else if (p + offset < 3 * (dof << 3)) offset += temp >> 3;
                int max = Math.Max(Math.Min(p >> 3 >> (channels - 1), MaxFineBits), 0);
                fine = Math.Clamp((p + offset + (dof << 2)) / (dof << 3), 0, max);
                priority = fine * (dof << 3) >= p + offset;
                p -= fine << (channels - 1) << 3;
            }
            else
            {
                extra = Math.Max(p - minimum, 0);
                p -= extra;
                fine = 0;
                priority = true;
            }
            if (extra > 0)
            {
                int add = Math.Min(extra >> (channels + 2), MaxFineBits - fine);
                fine += add;
                add <<= channels + 2;
                priority = add >= extra - prevExtra;
                extra -= add;
            }
            (_pulses[band], _fineBits[band], _finePriority[band]) = (p, fine, priority);
        }
        _remaining = extra;
        for (; band < end; band++)
        {
            _fineBits[band] = _pulses[band] >> (channels - 1) >> 3;
            _pulses[band] = 0;
            _finePriority[band] = _fineBits[band] < 1;
        }
    }
}
