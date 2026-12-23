// Port of libavcodec/opus/silk.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Util;
using static FFmpeg.Codec.Opus.OpusTables;

namespace FFmpeg.Codec.Opus;

/// <summary>SilkContext: decodes the linear prediction layer.</summary>
internal sealed class OpusSilk(int outputChannels)
{
    private const int History = 322, LtpOrder = 5, MaxLag = 288 + LtpOrder / 2;

    private sealed class ChannelState
    {
        public bool Coded, PrevVoiced;
        public int LogGain, PrimaryLag;
        public readonly short[] Nlsf = new short[16];
        public readonly float[] Lpc = new float[16], Output = new float[2 * History], LpcHistory = new float[2 * History];

        /// <summary>silk_flush_frame.</summary>
        public void Flush()
        {
            if (!Coded) return;
            Output.AsSpan().Clear();
            LpcHistory.AsSpan().Clear();
            Lpc.AsSpan().Clear();
            Nlsf.AsSpan().Clear();
            LogGain = PrimaryLag = 0;
            PrevVoiced = Coded = false;
        }
    }

    private readonly ChannelState[] _ch = [new(), new()];
    private readonly float[] _residual = new float[MaxLag + History], _lpcLeadin = new float[16], _lpcBody = new float[16];
    private readonly int[] _excitation = new int[320];
    private bool _midOnly, _wide;
    private int _subframes, _subframeLength, _frameLength, _interpolation, _bandwidth, _prevCodedChannels;
    private float _weight0, _weight1, _prevWeight0, _prevWeight1;

    /// <summary>ff_silk_flush.</summary>
    public void Flush()
    {
        _ch[0].Flush();
        _ch[1].Flush();
        _prevWeight0 = _prevWeight1 = 0;
    }

    /// <summary>ff_silk_decode_superframe; returns the number of samples written per channel.</summary>
    public int Decode(ref OpusRangeDecoder rc, Span<float> out0, Span<float> out1, int bandwidth, int channels, int durationMs)
    {
        int frames = 1 + (durationMs > 20 ? 1 : 0) + (durationMs > 40 ? 1 : 0);
        _subframes = durationMs / frames / 5;
        _subframeLength = 20 * (bandwidth + 2);
        _frameLength = _subframeLength * _subframes;
        _bandwidth = bandwidth;
        _wide = bandwidth == 2;

        // the side channel starts from scratch when switching from mono to stereo
        if (channels > _prevCodedChannels) _ch[1].Flush();
        _prevCodedChannels = channels;

        Span<int> active = stackalloc int[2], redundancy = stackalloc int[2]; // bit masks of frames
        active.Clear();
        redundancy.Clear();
        for (int i = 0; i < channels; i++)
        {
            for (int j = 0; j < frames; j++) if (rc.ReadLog(1)) active[i] |= 1 << j;
            redundancy[i] = rc.ReadLog(1) ? 1 : 0;
        }
        for (int i = 0; i < channels; i++)
            if (redundancy[i] != 0 && durationMs > 20) redundancy[i] = rc.ReadCdf(durationMs == 40 ? LbrrFlags40 : LbrrFlags60);

        // the LBRR frames are parsed only
        for (int i = 0; i < frames; i++)
        {
            for (int j = 0; j < channels; j++)
                if ((redundancy[j] & 1 << i) != 0) DecodeFrame(ref rc, i, j, channels, 1, j != 0 || (redundancy[1] & 1 << i) != 0, true);
            _midOnly = false;
        }

        for (int i = 0; i < frames; i++)
        {
            for (int j = 0; j < channels && !_midOnly; j++)
                DecodeFrame(ref rc, i, j, channels, active[j] >> i & 1, channels > 1 && (active[1] >> i & 1) != 0, false);
            if (_midOnly) _ch[1].Flush();

            var l = out0.Slice(i * _frameLength, _frameLength);
            if (channels == 1 || outputChannels == 1)
            {
                var mid = _ch[0].Output.AsSpan(History - _frameLength - 2, _frameLength);
                mid.CopyTo(l);
                if (outputChannels == 2) mid.CopyTo(out1[(i * _frameLength)..]);
            }
            else UnmixMidSide(l, out1.Slice(i * _frameLength, _frameLength));
            _midOnly = false;
        }
        return frames * _frameLength;
    }

    /// <summary>silk_unmix_ms.</summary>
    private void UnmixMidSide(Span<float> l, Span<float> r)
    {
        int n = l.Length, start = History - n;
        ReadOnlySpan<float> m2 = _ch[0].Output.AsSpan(start - 2, n), m1 = _ch[0].Output.AsSpan(start - 1, n), m0 = _ch[0].Output.AsSpan(start, n), s1 = _ch[1].Output.AsSpan(start - 1, n);
        r = r[..n];
        float w0 = _weight0, w1 = _weight1, w0Prev = _prevWeight0, w1Prev = _prevWeight1;
        int n1 = StereoInterpLen[_bandwidth], i = 0;
        for (; i < n1 && i < n; i++)
        {
            float i0 = w0Prev + i * (w0 - w0Prev) / n1, i1 = w1Prev + i * (w1 - w1Prev) / n1, p0 = 0.25f * (m2[i] + 2 * m1[i] + m0[i]);
            l[i] = Math.Clamp((1 + i1) * m1[i] + s1[i] + i0 * p0, -1f, 1f);
            r[i] = Math.Clamp((1 - i1) * m1[i] - s1[i] - i0 * p0, -1f, 1f);
        }
        Vector256<float> one = Vector256<float>.One, vw0 = Vector256.Create(w0), vw1 = Vector256.Create(w1), quarter = Vector256.Create(0.25f);
        for (; i + 8 <= n; i += 8)
        {
            Vector256<float> m = Vector256.Create(m1.Slice(i, 8)), p0 = quarter * (Vector256.Create(m2.Slice(i, 8)) + m + m + Vector256.Create(m0.Slice(i, 8)));
            var d = Vector256.MultiplyAddEstimate(vw1, m, Vector256.MultiplyAddEstimate(vw0, p0, Vector256.Create(s1.Slice(i, 8))));
            Vector256.Min(Vector256.Max(m + d, -one), one).CopyTo(l.Slice(i, 8));
            Vector256.Min(Vector256.Max(m - d, -one), one).CopyTo(r.Slice(i, 8));
        }
        for (; i < n; i++)
        {
            float d = w1 * m1[i] + s1[i] + w0 * 0.25f * (m2[i] + 2 * m1[i] + m0[i]);
            l[i] = Math.Clamp(m1[i] + d, -1f, 1f);
            r[i] = Math.Clamp(m1[i] - d, -1f, 1f);
        }
        (_prevWeight0, _prevWeight1) = (w0, w1);
    }

    private struct Subframe
    {
        public float Gain;
        public int Lag, Filter;
    }

    [InlineArray(4)]
    private struct Subframes { private Subframe _e; }

    /// <summary>silk_decode_frame.</summary>
    private void DecodeFrame(ref OpusRangeDecoder rc, int frameNum, int channel, int codedChannels, int active, bool active1, bool redundant)
    {
        var frame = _ch[channel];
        Subframes sf = default;
        if (codedChannels == 2 && channel == 0)
        {
            int n = rc.ReadCdf(StereoS1), w0 = StereoWeight(ref rc, n / 5), w1 = StereoWeight(ref rc, n % 5);
            _weight0 = (float)((w0 - w1) / 8192.0);
            _weight1 = (float)(w1 / 8192.0);
            _midOnly = !active1 && rc.ReadCdf(MidOnly) != 0;
        }

        int type = rc.ReadCdf(active != 0 ? FrameTypeActive : FrameTypeInactive), highOffset = type & 1, voiced = active != 0 ? type >> 1 : 0;

        for (int i = 0; i < _subframes; i++)
        {
            int logGain; // Q7
            if (i == 0 && (frameNum == 0 || !frame.Coded))
            {
                logGain = rc.ReadCdf(GainHighbits.Slice((active + voiced) * 9, 9)) << 3;
                logGain |= rc.ReadCdf(GainLowbits);
                if (frame.Coded) logGain = Math.Max(logGain, frame.LogGain - 16);
            }
            else
            {
                int delta = rc.ReadCdf(GainDelta);
                logGain = Math.Clamp(Math.Max((delta << 1) - 16, frame.LogGain + delta - 4), 0, 63);
            }
            frame.LogGain = logGain;
            // approximate 2**(x/128) with a Q7 input
            logGain = (logGain * 0x1D1C71 >> 16) + 2090;
            int ip = logGain >> 7, fp = logGain & 127;
            int lin = (1 << ip) + ((-174 * fp * (128 - fp) >> 16) + fp) * ((1 << ip) >> 7);
            sf[i].Gain = lin / 65536.0f;
        }

        int order = _wide ? 16 : 10;
        bool leadin = DecodeLpc(ref rc, frame, order, voiced);

        ReadOnlySpan<sbyte> taps = default;
        float ltpScale = 15565.0f / 16384.0f;
        if (voiced != 0)
        {
            taps = DecodePitch(ref rc, frame, frameNum, ref sf);
            if (frameNum == 0) ltpScale = LtpScaleFactor[rc.ReadCdf(LtpScaleIndex)] / 16384.0f;
        }
        DecodeExcitation(ref rc, _residual.AsSpan(MaxLag, 320), highOffset, active, voiced);
        if (outputChannels == channel || redundant) return;

        for (int i = 0; i < _subframes; i++)
        {
            var coeffs = i < 2 && leadin ? _lpcLeadin : _lpcBody;
            ref readonly var s = ref sf[i];
            if (voiced != 0) PredictPitch(frame, i, s, i > 0 ? sf[i - 1].Gain : 1, coeffs, order, taps.Slice(s.Filter * 5, 5), ltpScale);
            Synthesize(_residual.AsSpan(MaxLag + i * _subframeLength, _subframeLength), s.Gain, coeffs, frame, History + i * _subframeLength);
        }

        frame.PrevVoiced = voiced != 0;
        frame.LpcHistory.AsSpan(_frameLength, History).CopyTo(frame.LpcHistory);
        frame.Output.AsSpan(_frameLength, History).CopyTo(frame.Output);
        frame.Coded = true;
    }

    private static int StereoWeight(ref OpusRangeDecoder rc, int high)
    {
        int i = rc.ReadCdf(StereoS2) + 3 * high, s = rc.ReadCdf(StereoS3);
        return StereoWeights[i] + ((StereoWeights[i + 1] - StereoWeights[i]) * 6554 >> 16) * (s * 2 + 1);
    }

    /// <summary>Pitch lags and LTP filters of a voiced frame; returns the filter table.</summary>
    private ReadOnlySpan<sbyte> DecodePitch(scoped ref OpusRangeDecoder rc, ChannelState frame, int frameNum, scoped ref Subframes sf)
    {
        int lag = 0;
        bool absolute = frameNum == 0 || !frame.PrevVoiced, narrow = _bandwidth == 0;
        if (!absolute)
        {
            int delta = rc.ReadCdf(PitchDelta);
            if (delta != 0) lag = frame.PrimaryLag + delta - 9;
            else absolute = true;
        }
        if (absolute)
        {
            int high = rc.ReadCdf(PitchHighbits), low = rc.ReadCdf(_bandwidth switch { 0 => LcgSeed, 1 => PitchLowbitsMb, _ => GainLowbits });
            lag = PitchMinLag[_bandwidth] + high * PitchScale[_bandwidth] + low;
        }
        frame.PrimaryLag = lag;

        ReadOnlySpan<sbyte> offsets;
        if (_subframes == 2) offsets = narrow ? PitchOffsetNb10[(rc.ReadCdf(PitchContourNb10) * 2)..] : PitchOffsetMbWb10[(rc.ReadCdf(PitchContourMbWb10) * 2)..];
        else offsets = narrow ? PitchOffsetNb20[(rc.ReadCdf(PitchContourNb20) * 4)..] : PitchOffsetMbWb20[(rc.ReadCdf(PitchContourMbWb20) * 4)..];
        for (int i = 0; i < _subframes; i++) sf[i].Lag = Math.Clamp(lag + offsets[i], PitchMinLag[_bandwidth], PitchMaxLag[_bandwidth]);

        int filter = rc.ReadCdf(LtpFilter);
        var model = filter switch { 0 => LtpFilter0Sel, 1 => LtpFilter1Sel, _ => LtpFilter2Sel };
        for (int i = 0; i < _subframes; i++) sf[i].Filter = rc.ReadCdf(model);
        return filter switch { 0 => LtpFilter0Taps, 1 => LtpFilter1Taps, _ => LtpFilter2Taps };
    }

    // ---------------------------------------------------------------- synthesis

    /// <summary>The voiced part of the synthesis: re-whitens the past output and adds the long term prediction to the residual.</summary>
    private void PredictPitch(ChannelState frame, int i, Subframe s, float previousGain, float[] coeffs, int order, ReadOnlySpan<sbyte> taps, float ltpScale)
    {
        int pos = i * _subframeLength, outEnd;
        float scale;
        if (i < 2 || _interpolation == 4) (outEnd, scale) = (-pos, ltpScale);
        else (outEnd, scale) = (-(i - 2) * _subframeLength, 1.0f);

        int start = -s.Lag - LtpOrder / 2;
        var res = _residual.AsSpan(0, MaxLag + pos + _subframeLength);
        int at = MaxLag + pos;
        if (start < outEnd) Whiten(frame.Output.AsSpan(History + pos + start - 16, outEnd - start + 16), res.Slice(at + start, outEnd - start), coeffs, order, scale / s.Gain);
        if (outEnd != 0) FloatDsp.MulScalar(res[(at + outEnd)..at], res[(at + outEnd)..at], previousGain / s.Gain);

        // LTP synthesis: the lag is at least 16, so 8 samples never depend on each other
        float t0 = taps[0] / 128.0f, t1 = taps[1] / 128.0f, t2 = taps[2] / 128.0f, t3 = taps[3] / 128.0f, t4 = taps[4] / 128.0f;
        Vector256<float> v0 = Vector256.Create(t0), v1 = Vector256.Create(t1), v2 = Vector256.Create(t2), v3 = Vector256.Create(t3), v4 = Vector256.Create(t4);
        int j = at;
        for (; j + 8 <= res.Length; j += 8)
        {
            ReadOnlySpan<float> p = res.Slice(j - s.Lag - 2, 12);
            var sum = Vector256.Create((ReadOnlySpan<float>)res.Slice(j, 8));
            sum = Vector256.MultiplyAddEstimate(v0, Vector256.Create(p.Slice(4, 8)), sum);
            sum = Vector256.MultiplyAddEstimate(v1, Vector256.Create(p.Slice(3, 8)), sum);
            sum = Vector256.MultiplyAddEstimate(v2, Vector256.Create(p.Slice(2, 8)), sum);
            sum = Vector256.MultiplyAddEstimate(v3, Vector256.Create(p.Slice(1, 8)), sum);
            sum = Vector256.MultiplyAddEstimate(v4, Vector256.Create(p[..8]), sum);
            sum.CopyTo(res.Slice(j, 8));
        }
        for (; j < res.Length; j++)
        {
            ReadOnlySpan<float> p = res.Slice(j - s.Lag - 2, 5);
            res[j] += t0 * p[4] + t1 * p[3] + t2 * p[2] + t3 * p[1] + t4 * p[0];
        }
    }

    /// <summary>dst = clip(src - prediction) * scale; src starts 16 samples before the first one of dst.</summary>
    private static void Whiten(ReadOnlySpan<float> src, Span<float> dst, float[] coeffs, int order, float scale)
    {
        ReadOnlySpan<float> c = coeffs.AsSpan(0, order);
        var one = Vector256<float>.One;
        int j = 0;
        for (; j + 8 <= dst.Length; j += 8)
        {
            var w = src.Slice(j, 24);
            var sum = Vector256.Create(w.Slice(16, 8));
            for (int k = 0; k < c.Length; k++) sum -= Vector256.Create(c[k]) * Vector256.Create(w.Slice(15 - k, 8));
            (Vector256.Min(Vector256.Max(sum, -one), one) * scale).CopyTo(dst.Slice(j, 8));
        }
        for (; j < dst.Length; j++)
        {
            var w = src.Slice(j, 17);
            float sum = w[16];
            for (int k = 0; k < c.Length; k++) sum -= c[k] * w[15 - k];
            dst[j] = Math.Clamp(sum, -1f, 1f) * scale;
        }
    }

    /// <summary>
    /// LPC synthesis in the transposed form: the vector holds what the past output adds to the next 16 samples, which needs one multiply-add
    /// and one shift per sample. Coefficients beyond the order are zero.
    /// </summary>
    private static void Synthesize(ReadOnlySpan<float> res, float gain, float[] coeffs, ChannelState frame, int pos)
    {
        ReadOnlySpan<float> past = frame.LpcHistory.AsSpan(pos - 16, 16);
        Span<float> lpc = frame.LpcHistory.AsSpan(pos, res.Length), dst = frame.Output.AsSpan(pos, res.Length);
        Vector256<float> cl = Vector256.Create(coeffs, 0), ch = Vector256.Create(coeffs, 8);
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<float> c = Vector512.Create(cl, ch), s = Vector512<float>.Zero;
            foreach (float y in past) s = Vector512.MultiplyAddEstimate(Vector512.Create(y), c, Shift(s));
            for (int j = 0; j < res.Length; j++)
            {
                float y = res[j] * gain + s.ToScalar();
                s = Vector512.MultiplyAddEstimate(Vector512.Create(y), c, Shift(s));
                lpc[j] = y;
                dst[j] = Math.Clamp(y, -1f, 1f);
            }
            return;
        }
        Vector256<float> lo = Vector256<float>.Zero, hi = lo;
        foreach (float y in past) Step(ref lo, ref hi, cl, ch, y);
        for (int j = 0; j < res.Length; j++)
        {
            float y = res[j] * gain + lo.ToScalar();
            Step(ref lo, ref hi, cl, ch, y);
            lpc[j] = y;
            dst[j] = Math.Clamp(y, -1f, 1f);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> Shift(Vector512<float> s) =>
        Vector512.Shuffle(s, Vector512.Create(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16)); // index 16 = zero

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Step(ref Vector256<float> lo, ref Vector256<float> hi, Vector256<float> cl, Vector256<float> ch, float y)
    {
        var rotate = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 0);
        var last = Vector256.Create(0, 0, 0, 0, 0, 0, 0, -1).AsSingle();
        Vector256<float> v = Vector256.Create(y), h = Vector256.Shuffle(hi, rotate), l = Vector256.Shuffle(lo, rotate);
        lo = Vector256.MultiplyAddEstimate(v, cl, Vector256.ConditionalSelect(last, h, l));
        hi = Vector256.MultiplyAddEstimate(v, ch, Vector256.AndNot(h, last));
    }

    // ---------------------------------------------------------------- excitation

    private static int CountChildren(ref OpusRangeDecoder rc, int model, int total) =>
        total == 0 ? 0 : rc.ReadCdf(PulseLocation[(model * 168 + ((total + 4) * (total - 1) >> 1))..]);

    /// <summary>silk_decode_excitation.</summary>
    private void DecodeExcitation(ref OpusRangeDecoder reader, Span<float> dst, int highOffset, int active, int voiced)
    {
        var rc = reader;
        uint seed = (uint)rc.ReadCdf(LcgSeed);
        int blocks = ShellBlocks[_bandwidth * 2 + (_subframes >> 2)], rate = rc.ReadCdf(ExcRate.Slice(voiced * 10, 10));
        Span<byte> pulses = stackalloc byte[20], lsbs = stackalloc byte[20];
        lsbs.Clear();
        var model = PulseCount.Slice(rate * 19, 19);
        for (int i = 0; i < blocks; i++)
        {
            int n = rc.ReadCdf(model);
            if (n == 17)
            {
                while (n == 17 && ++lsbs[i] != 10) n = rc.ReadCdf(PulseCount.Slice(9 * 19, 19));
                if (lsbs[i] == 10) n = rc.ReadCdf(PulseCount.Slice(10 * 19, 19));
            }
            pulses[i] = (byte)n;
        }

        var exc = _excitation.AsSpan(0, blocks * 16);
        for (int i = 0; i < blocks; i++)
        {
            var e = exc.Slice(i * 16, 16);
            int n = pulses[i];
            if (n == 0)
            {
                e.Clear();
                continue;
            }
            int a0 = CountChildren(ref rc, 0, n);
            for (int a = 0; a < 2; a++)
            {
                int na = a == 0 ? a0 : n - a0, b0 = CountChildren(ref rc, 1, na);
                for (int b = 0; b < 2; b++)
                {
                    int nb = b == 0 ? b0 : na - b0, c0 = CountChildren(ref rc, 2, nb);
                    for (int c = 0; c < 2; c++)
                    {
                        int nc = c == 0 ? c0 : nb - c0, d0 = CountChildren(ref rc, 3, nc), at = a * 8 + b * 4 + c * 2;
                        e[at] = d0;
                        e[at + 1] = nc - d0;
                    }
                }
            }
        }
        for (int i = 0; i < blocks; i++)
        {
            if (lsbs[i] == 0) continue;
            foreach (ref int e in exc.Slice(i * 16, 16))
                for (int bit = 0; bit < lsbs[i]; bit++) e = e << 1 | rc.ReadCdf(ExcitationLsb);
        }
        for (int i = 0; i < blocks; i++)
        {
            if (pulses[i] == 0 && lsbs[i] == 0) continue;
            var sign = ExcitationSign.Slice((((active + voiced) * 2 + highOffset) * 7 + Math.Min((int)pulses[i], 6)) * 3, 3);
            foreach (ref int e in exc.Slice(i * 16, 16))
                if (e != 0 && rc.ReadCdf(sign) == 0) e = -e;
        }

        int offset = QuantOffset[voiced * 2 + highOffset];
        dst = dst[..exc.Length];
        for (int i = 0; i < exc.Length; i++)
        {
            int value = exc[i], e = (value * 256 | offset) - Math.Sign(value) * 20;
            // invert samples pseudorandomly
            seed = 196314165 * seed + 907633515;
            int flip = (int)seed >> 31;
            seed += (uint)value;
            dst[i] = ((e ^ flip) - flip) * (1 / 8388608.0f);
        }
        reader = rc;
    }

    // ---------------------------------------------------------------- LPC coefficients

    private static int RoundMul(long a, long b, int s) => (int)(((a * b >> (s - 1)) + 1) >> 1);

    /// <summary>silk_decode_lpc; true when the first two subframes have coefficients of their own.</summary>
    private bool DecodeLpc(ref OpusRangeDecoder rc, ChannelState frame, int order, int voiced)
    {
        bool wide = _wide;
        Span<int> index = stackalloc int[16];
        Span<short> res = stackalloc short[16], nlsf = stackalloc short[16];
        int i1 = rc.ReadCdf(LsfS1.Slice(((wide ? 2 : 0) + voiced) * 33, 33));
        var sel = (wide ? LsfS2ModelSelWb : LsfS2ModelSelNbMb).Slice(i1 * order, order);
        for (int i = 0; i < order; i++)
        {
            int v = rc.ReadCdf(LsfS2.Slice(sel[i] * 10, 10)) - 4;
            if (v == -4) v -= rc.ReadCdf(LsfS2Ext);
            else if (v == 4) v += rc.ReadCdf(LsfS2Ext);
            index[i] = v;
        }

        int step = wide ? 9830 : 11796;
        for (int i = order - 1; i >= 0; i--)
        {
            int v = index[i] * 1024 - Math.Sign(index[i]) * 102;
            res[i] = (short)(v * step >> 16);
            if (i + 1 >= order) continue;
            int weight = wide ? LsfPredWeightsWb[LsfWeightSelWb[i1 * 15 + i] * 15 + i] : LsfPredWeightsNbMb[LsfWeightSelNbMb[i1 * 9 + i] * 9 + i];
            res[i] = (short)(res[i] + (res[i + 1] * weight >> 8));
        }
        var codebook = (wide ? LsfCodebookWb : LsfCodebookNbMb).Slice(i1 * order, order);
        var weights = (wide ? LsfWeightWb : LsfWeightNbMb).Slice(i1 * order, order);
        for (int i = 0; i < order; i++) nlsf[i] = (short)Math.Clamp(codebook[i] * 128 + res[i] * 16384 / weights[i], 0, 32767);
        nlsf = nlsf[..order];
        StabilizeLsf(nlsf, wide ? LsfMinSpacingWb : LsfMinSpacingNbMb);

        bool leadin = false;
        _interpolation = 4;
        if (_subframes == 4)
        {
            int offset = rc.ReadCdf(LsfInterpolationOffset);
            if (offset != 4 && frame.Coded)
            {
                leadin = true;
                _interpolation = offset;
                if (offset != 0)
                {
                    Span<short> first = stackalloc short[16];
                    first = first[..order];
                    for (int i = 0; i < order; i++) first[i] = (short)(frame.Nlsf[i] + ((nlsf[i] - frame.Nlsf[i]) * offset >> 2));
                    LsfToLpc(first, _lpcLeadin);
                }
                else frame.Lpc.CopyTo(_lpcLeadin);
            }
        }
        LsfToLpc(nlsf, _lpcBody);
        nlsf.CopyTo(frame.Nlsf);
        _lpcBody.CopyTo(frame.Lpc);
        return leadin;
    }

    /// <summary>silk_stabilize_lsf.</summary>
    private static void StabilizeLsf(Span<short> nlsf, ReadOnlySpan<ushort> spacing)
    {
        int order = nlsf.Length;
        for (int pass = 0; pass < 20; pass++)
        {
            int k = 0, min = 0;
            for (int i = 0; i <= order; i++)
            {
                int low = i != 0 ? nlsf[i - 1] : 0, high = i != order ? nlsf[i] : 32768, diff = high - low - spacing[i];
                if (diff < min) (min, k) = (diff, i);
            }
            if (min == 0) return;
            if (k == 0) nlsf[0] = (short)spacing[0];
            else if (k == order) nlsf[order - 1] = (short)(32768 - spacing[order]);
            else
            {
                int minCenter = 0, maxCenter = 32768;
                for (int i = 0; i < k; i++) minCenter += spacing[i];
                minCenter += spacing[k] >> 1;
                for (int i = order; i > k; i--) maxCenter -= spacing[i];
                maxCenter -= spacing[k] >> 1;
                int center = nlsf[k - 1] + nlsf[k];
                center = (center >> 1) + (center & 1);
                center = Math.Min(maxCenter, Math.Max(minCenter, center));
                nlsf[k - 1] = (short)(center - (spacing[k] >> 1));
                nlsf[k] = (short)(nlsf[k - 1] + spacing[k]);
            }
        }

        // the fall-back method: sort, then push apart in both directions
        for (int i = 1; i < order; i++)
        {
            short value = nlsf[i];
            int j = i - 1;
            for (; j >= 0 && nlsf[j] > value; j--) nlsf[j + 1] = nlsf[j];
            nlsf[j + 1] = value;
        }
        if (nlsf[0] < spacing[0]) nlsf[0] = (short)spacing[0];
        for (int i = 1; i < order; i++) nlsf[i] = (short)Math.Max((int)nlsf[i], Math.Min(nlsf[i - 1] + spacing[i], 32767));
        if (nlsf[order - 1] > 32768 - spacing[order]) nlsf[order - 1] = (short)(32768 - spacing[order]);
        for (int i = order - 2; i >= 0; i--)
            if (nlsf[i] > nlsf[i + 1] - spacing[i + 1]) nlsf[i] = (short)(nlsf[i + 1] - spacing[i + 1]);
    }

    private static int MulHigh(int a, int b) => (int)((long)a * b >> 32);

    /// <summary>silk_is_lpc_stable.</summary>
    private static bool IsStable(ReadOnlySpan<short> lpc)
    {
        int order = lpc.Length, dc = 0, total = 1 << 30; // Q30
        Span<int> a = stackalloc int[16], b = stackalloc int[16]; // Q24
        var row = a;
        for (int k = 0; k < order; k++)
        {
            dc += lpc[k];
            row[k] = lpc[k] * 4096;
        }
        if (dc >= 4096) return false;
        for (int k = order - 1; ; k--)
        {
            if (Math.Abs((long)row[k]) > 16773022) return false;
            int rc = -(row[k] * 128), div = (1 << 30) - MulHigh(rc, rc);
            total = MulHigh(total, div) << 2;
            if (k == 0) return total >= 107374;

            // approximate 1.0/div
            int bits = BitOperations.Log2((uint)div) + 1, gain = ((1 << 29) - 1) / (div >> (bits + 1 - 16));
            int error = (1 << 29) - (int)((long)(div << (15 + 16 - bits)) * gain >> 16);
            gain = (gain << 16) + (error * gain >> 13);

            var prev = row;
            row = (k & 1) != 0 ? b : a;
            for (int j = 0; j < k; j++)
            {
                int x = (int)Math.Clamp((long)prev[j] - RoundMul(prev[k - j - 1], rc, 31), int.MinValue, int.MaxValue);
                long tmp = (((long)x * gain >> (bits - 1)) + 1) >> 1;
                if (tmp != (int)tmp) return false; // RFC 8251 section 6
                row[j] = (int)tmp;
            }
        }
    }

    /// <summary>silk_lsp2poly.</summary>
    private static void LspToPoly(ReadOnlySpan<int> lsp, Span<int> pol, int half)
    {
        pol[0] = 65536; // 1.0 in Q16
        pol[1] = -lsp[0];
        for (int i = 1; i < half; i++)
        {
            int v = lsp[2 * i];
            pol[i + 1] = pol[i - 1] * 2 - RoundMul(v, pol[i], 16);
            for (int j = i; j > 1; j--) pol[j] += pol[j - 2] - RoundMul(v, pol[j - 1], 16);
            pol[1] -= v;
        }
    }

    /// <summary>silk_lsf2lpc.</summary>
    private static void LsfToLpc(ReadOnlySpan<short> nlsf, float[] dst)
    {
        int order = nlsf.Length, half = order >> 1;
        Span<int> lsp = stackalloc int[16], p = stackalloc int[9], q = stackalloc int[9], lpc32 = stackalloc int[16]; // Q17, Q16, Q16, Q17
        Span<short> lpc = stackalloc short[16]; // Q12
        lpc = lpc[..order];
        lpc32 = lpc32[..order];
        var ordering = order == 10 ? LsfOrderingNbMb : LsfOrderingWb;
        for (int k = 0; k < order; k++)
        {
            int index = nlsf[k] >> 8, offset = nlsf[k] & 255;
            lsp[ordering[k]] = (Cosine[index] * 256 + (Cosine[index + 1] - Cosine[index]) * offset + 4) >> 3;
        }
        LspToPoly(lsp, p, half);
        LspToPoly(lsp[1..], q, half);
        for (int k = 0; k < half; k++)
        {
            int pt = p[k + 1] + p[k], qt = q[k + 1] - q[k];
            lpc32[k] = -qt - pt;
            lpc32[order - k - 1] = qt - pt;
        }

        // limit the range of the coefficients to 16 bits
        int pass = 0;
        for (; pass < 10; pass++)
        {
            uint max = 0;
            // C reads lpc32[k], the largest one so far, instead of lpc32[j]
            int k = 0;
            for (int j = 0; j < order; j++)
            {
                uint x = (uint)Math.Abs((long)lpc32[k]);
                if (x > max) (max, k) = (x, j);
            }
            max = (max + 16) >> 5; // Q12
            if (max <= 32767) break;
            max = Math.Min(max, 163838);
            Expand(lpc32, 65470 - ((max - 32767) << 14) / (max * (uint)(k + 1) >> 2));
        }
        if (pass == 10)
            for (int k = 0; k < order; k++)
            {
                lpc[k] = (short)Math.Clamp((lpc32[k] + 16) >> 5, short.MinValue, short.MaxValue);
                lpc32[k] = lpc[k] << 5;
            }
        else for (int k = 0; k < order; k++) lpc[k] = (short)((lpc32[k] + 16) >> 5);

        for (int i = 1; i <= 16 && !IsStable(lpc); i++)
        {
            Expand(lpc32, 65536 - (1u << i));
            for (int k = 0; k < order; k++) lpc[k] = (short)((lpc32[k] + 16) >> 5);
        }
        for (int i = 0; i < order; i++) dst[i] = lpc[i] / 4096.0f;
        dst.AsSpan(order).Clear();
    }

    /// <summary>Bandwidth expansion by a factor in Q16.</summary>
    private static void Expand(Span<int> lpc32, uint factor)
    {
        uint chirp = factor;
        foreach (ref int v in lpc32)
        {
            v = RoundMul(v, chirp, 16);
            chirp = (factor * chirp + 32768) >> 16;
        }
    }
}
