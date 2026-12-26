// Port of libavcodec/aac/aacdec_dsp_template.c, aacdec_float_coupling.h and aacdec_float_prediction.h (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Aac;

internal sealed partial class AacDecoder
{
    private readonly float[] _buf = new float[1024], _temp = new float[128];
    private Mdct? _mdct1024, _mdct128, _mdct960, _mdct120, _mdct512, _mdct480, _mdctLtp;

    private static Mdct Imdct(ref Mdct? m, int n) => m ??= new(n, true, (float)(1.0 / n) / 32768f);

    /// <summary>Converts spectral data to samples, applying all supported tools as appropriate.</summary>
    private void SpectralToSamples(int samples)
    {
        ref var m4 = ref _oc.M4;
        bool ltp = m4.ObjectType == AudioObjectType.AacLtp;
        for (int type = 3; type >= 0; type--)
            for (int id = 0; id < AacCommon.MaxElementId; id++)
            {
                if (_che[type * AacCommon.MaxElementId + id] is not { } che) continue;
                var t = (ElementType)type;
                if (!che.Present)
                {
                    che.Ch0.Output.AsSpan(0, samples).Clear();
                    if (t == ElementType.Cpe) che.Ch1.Output.AsSpan(0, samples).Clear();
                    continue;
                }
                bool pair = t == ElementType.Cpe;
                if (type <= (int)ElementType.Cpe) ApplyChannelCoupling(che, t, id, CouplingPoint.BeforeTns);
                if (ltp && che.Ch0.Ics.PredictorPresent)
                {
                    if (che.Ch0.Ics.Ltp.Present) ApplyLtp(che.Ch0);
                    if (che.Ch1.Ics.Ltp.Present && pair) ApplyLtp(che.Ch1);
                }
                if (che.Ch0.Tns.Present) ApplyTns(che.Ch0.Coeffs, che.Ch0.Tns, che.Ch0.Ics, true);
                if (che.Ch1.Tns.Present) ApplyTns(che.Ch1.Coeffs, che.Ch1.Tns, che.Ch1.Ics, true);
                if (type <= (int)ElementType.Cpe) ApplyChannelCoupling(che, t, id, CouplingPoint.BetweenTnsAndImdct);
                if (t != ElementType.Cce || che.Coupling.Point == CouplingPoint.AfterImdct)
                {
                    ImdctAndWindow(che.Ch0);
                    if (ltp) UpdateLtp(che.Ch0);
                    if (pair)
                    {
                        ImdctAndWindow(che.Ch1);
                        if (ltp) UpdateLtp(che.Ch1);
                    }
                    if (m4.Sbr > 0) ApplySbr(che.Sbr, che, t, m4.FrameLengthShort);
                }
                if (type <= (int)ElementType.Cce) ApplyChannelCoupling(che, t, id, CouplingPoint.AfterImdct);
                che.Present = false;
            }
    }

    private void ImdctAndWindow(SingleChannelElement sce)
    {
        switch (_oc.M4.ObjectType)
        {
            case AudioObjectType.ErAacLd: ImdctLd(sce); break;
            case AudioObjectType.ErAacEld: ImdctEld(sce); break;
            case AudioObjectType.Usac when _oc.M4.FrameLengthShort:
                Imdct(sce, Imdct(ref _mdct768, 768), Imdct(ref _mdct96, 96), 768, AacCommon.Kbd768, AacCommon.Sine768, AacCommon.Kbd96, AacCommon.Sine96);
                break;
            default:
                if (_oc.M4.FrameLengthShort) Imdct(sce, Imdct(ref _mdct960, 960), Imdct(ref _mdct120, 120), 960, AacCommon.Kbd960, AacCommon.Sine960, AacCommon.Kbd120, AacCommon.Sine120);
                else Imdct(sce, Imdct(ref _mdct1024, 1024), Imdct(ref _mdct128, 128), 1024, AacCommon.Kbd1024, AacCommon.Sine1024, AacCommon.Kbd128, AacCommon.Sine128);
                break;
        }
    }

    // ---------------------------------------------------------------- stereo tools

    /// <summary>Mid/side stereo decoding; reference: 4.6.8.1.3.</summary>
    private static void ApplyMidSide(ChannelElement cpe)
    {
        var ics = cpe.Ch0.Ics;
        Span<float> ch0 = cpe.Ch0.Coeffs, ch1 = cpe.Ch1.Coeffs;
        var offsets = ics.SwbOffset;
        int idx = 0;
        for (int g = 0; g < ics.GroupCount; g++)
        {
            for (int sfb = 0; sfb < cpe.MaxSfbStereo; sfb++, idx++)
            {
                if (!cpe.MsMask[idx] || cpe.Ch0.BandTypes[idx] >= BandType.Noise || cpe.Ch1.BandTypes[idx] >= BandType.Noise) continue;
                int start = offsets[sfb], size = offsets[sfb + 1] - start;
                for (int w = 0; w < ics.GroupLength[g]; w++) FloatDsp.Butterflies(ch0.Slice(w * 128 + start, size), ch1.Slice(w * 128 + start, size));
            }
            ch0 = ch0[(ics.GroupLength[g] * 128)..];
            ch1 = ch1[(ics.GroupLength[g] * 128)..];
        }
    }

    /// <summary>Intensity stereo decoding; reference: 4.6.8.2.3.</summary>
    private static void ApplyIntensity(ChannelElement cpe, bool msPresent)
    {
        var ics = cpe.Ch1.Ics;
        Span<float> ch0 = cpe.Ch0.Coeffs, ch1 = cpe.Ch1.Coeffs;
        var offsets = ics.SwbOffset;
        int idx = 0;
        for (int g = 0; g < ics.GroupCount; g++)
        {
            for (int sfb = 0; sfb < ics.MaxSfb; sfb++, idx++)
            {
                int type = cpe.Ch1.BandTypes[idx];
                if (type < BandType.Intensity2) continue;
                float scale = cpe.Ch1.Scalefactors[idx];
                if (type == BandType.Intensity2 ^ (msPresent && cpe.MsMask[idx])) scale = -scale;
                int start = offsets[sfb], size = offsets[sfb + 1] - start;
                for (int w = 0; w < ics.GroupLength[g]; w++) FloatDsp.MulScalar(ch1.Slice(w * 128 + start, size), ch0.Slice(w * 128 + start, size), scale);
            }
            ch0 = ch0[(ics.GroupLength[g] * 128)..];
            ch1 = ch1[(ics.GroupLength[g] * 128)..];
        }
    }

    // ---------------------------------------------------------------- coupling

    private void ApplyChannelCoupling(ChannelElement target, ElementType type, int id, CouplingPoint point)
    {
        for (int i = 0; i < AacCommon.MaxElementId; i++)
        {
            if (Che(ElementType.Cce, i) is not { } cce || cce.Coupling.Point != point) continue;
            var coup = cce.Coupling;
            int index = 0;
            for (int c = 0; c <= coup.CoupledCount; c++)
            {
                int select = coup.ChannelSelect[c];
                if (coup.Type[c] != type || coup.IdSelect[c] != id)
                {
                    index += select == 3 ? 2 : 1;
                    continue;
                }
                if (select != 1)
                {
                    Couple(target.Ch0, cce, index);
                    if (select != 0) index++;
                }
                if (select != 2) Couple(target.Ch1, cce, index++);
            }
        }

        void Couple(SingleChannelElement t, ChannelElement cce, int index)
        {
            if (point == CouplingPoint.AfterImdct)
            {
                int len = _oc.M4.Sbr == 1 ? 2048 : 1024;
                FloatDsp.MacScalar(t.Output.AsSpan(0, len), cce.Ch0.Output.AsSpan(0, len), cce.Coupling.Gain[index * 120]);
            }
            else ApplyDependentCoupling(t, cce, index);
        }
    }

    private void ApplyDependentCoupling(SingleChannelElement target, ChannelElement cce, int index)
    {
        if (_oc.M4.ObjectType == AudioObjectType.AacLtp)
        {
            Log.Error("Dependent coupling is not supported together with LTP");
            return;
        }
        var ics = cce.Ch0.Ics;
        Span<float> dst = target.Coeffs, src = cce.Ch0.Coeffs;
        int idx = 0;
        for (int g = 0; g < ics.GroupCount; g++)
        {
            for (int i = 0; i < ics.MaxSfb; i++, idx++)
            {
                if (cce.Ch0.BandTypes[idx] == BandType.Zero) continue;
                float gain = cce.Coupling.Gain[index * 120 + idx];
                int start = ics.SwbOffset[i], size = ics.SwbOffset[i + 1] - start;
                for (int w = 0; w < ics.GroupLength[g]; w++) FloatDsp.MacScalar(dst.Slice(w * 128 + start, size), src.Slice(w * 128 + start, size), gain);
            }
            dst = dst[(ics.GroupLength[g] * 128)..];
            src = src[(ics.GroupLength[g] * 128)..];
        }
    }

    // ---------------------------------------------------------------- temporal noise shaping

    /// <summary>Decodes the filter coefficients and applies the filters; reference: 4.6.9.3.</summary>
    /// <param name="coeffs">Spectral coefficients.</param>
    /// <param name="decode">All-pole filter for decoding, all-zero filter when used in LTP.</param>
    private static void ApplyTns(float[] coeffs, TemporalNoiseShaping tns, IndividualChannelStream ics, bool decode)
    {
        int max = Math.Min(ics.TnsMaxBands, ics.MaxSfb);
        if (max == 0) return;
        Span<float> lpc = stackalloc float[AacCommon.TnsMaxOrder];
        for (int w = 0; w < ics.WindowCount; w++)
        {
            int bottom = ics.SwbCount;
            for (int f = w * 4; f < w * 4 + tns.FilterCount[w]; f++)
            {
                int top = bottom, order = tns.Order[f];
                bottom = Math.Max(0, top - tns.Length[f]);
                if (order == 0) continue;
                ReadOnlySpan<float> par = tns.Coef.AsSpan(f * AacCommon.TnsMaxOrder, order);
                for (int i = 0; i < order; i++)
                {
                    float r = -par[i];
                    lpc[i] = r;
                    for (int j = 0; j < (i + 1) >> 1; j++)
                    {
                        float a = lpc[j], b = lpc[i - 1 - j];
                        lpc[j] = a + r * b;
                        lpc[i - 1 - j] = b + r * a;
                    }
                }
                int start = ics.SwbOffset[Math.Min(bottom, max)], size = ics.SwbOffset[Math.Min(top, max)] - start;
                if (size <= 0) continue;
                var c = coeffs.AsSpan(w * 128 + start, size);
                if (decode) FilterAr(c, lpc[..order], tns.Backward[f]);
                else FilterMa(c, lpc[..order], tns.Backward[f]);
            }
        }
    }

    /// <summary>
    /// All-pole filter. The filters of a stream may be unstable, which amplifies every rounding difference: the products must be
    /// subtracted one by one in the order of the reference (nearest sample first), without fused operations.
    /// </summary>
    private static void FilterAr(Span<float> c, ReadOnlySpan<float> lpc, bool backward)
    {
        if (backward)
            for (int at = c.Length - 1; at >= 0; at--)
            {
                float y = c[at];
                var past = c[(at + 1)..];
                int n = Math.Min(past.Length, lpc.Length);
                past = past[..n];
                var l = lpc[..n];
                for (int i = 0; i < l.Length; i++) y -= past[i] * l[i];
                c[at] = y;
            }
        else
            for (int at = 0; at < c.Length; at++)
            {
                float y = c[at];
                var l = lpc[..Math.Min(at, lpc.Length)];
                var past = c.Slice(at - l.Length, l.Length);
                for (int i = 0, k = past.Length - 1; i < l.Length; i++, k--) y -= past[k] * l[i];
                c[at] = y;
            }
    }

    private static void FilterMa(Span<float> c, ReadOnlySpan<float> lpc, bool backward)
    {
        Span<float> tmp = stackalloc float[AacCommon.TnsMaxOrder + 1];
        int order = lpc.Length, at = backward ? c.Length - 1 : 0, step = backward ? -1 : 1;
        for (int m = 0; m < c.Length; m++, at += step)
        {
            tmp[0] = c[at];
            for (int i = 1; i <= Math.Min(m, order); i++) c[at] += tmp[i] * lpc[i - 1];
            for (int i = order; i > 0; i--) tmp[i] = tmp[i - 1];
        }
    }

    // ---------------------------------------------------------------- prediction (Main) and long term prediction

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Round16(float v) => BitConverter.UInt32BitsToSingle(BitConverter.SingleToUInt32Bits(v) + 0x8000u & 0xFFFF0000u);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Even16(float v)
    {
        uint i = BitConverter.SingleToUInt32Bits(v);
        return BitConverter.UInt32BitsToSingle(i + 0x7FFFu + (i & 0x00010000u >> 16) & 0xFFFF0000u);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Trunc16(float v) => BitConverter.UInt32BitsToSingle(BitConverter.SingleToUInt32Bits(v) & 0xFFFF0000u);

    private static void Predict(ref PredictorState s, ref float coef, bool enable)
    {
        const float A = 0.953125f, Alpha = 0.90625f;
        float r0 = s.R0, r1 = s.R1;
        float k1 = s.Var0 > 1 ? s.Cor0 * Even16(A / s.Var0) : 0, k2 = s.Var1 > 1 ? s.Cor1 * Even16(A / s.Var1) : 0;
        float pv = Round16(k1 * r0 + k2 * r1);
        if (enable) coef += pv;
        float e0 = coef, e1 = e0 - k1 * r0;
        s.Cor1 = Trunc16(Alpha * s.Cor1 + r1 * e1);
        s.Var1 = Trunc16(Alpha * s.Var1 + 0.5f * (r1 * r1 + e1 * e1));
        s.Cor0 = Trunc16(Alpha * s.Cor0 + r0 * e0);
        s.Var0 = Trunc16(Alpha * s.Var0 + 0.5f * (r0 * r0 + e0 * e0));
        s.R1 = Trunc16(A * (r0 - k1 * e0));
        s.R0 = Trunc16(A * e0);
    }

    /// <summary>AAC-Main style frequency domain prediction.</summary>
    private void ApplyPrediction(SingleChannelElement sce)
    {
        var ics = sce.Ics;
        PredictorState initial = new() { Var0 = 1, Var1 = 1 };
        var states = sce.Predictors ??= new PredictorState[AacCommon.MaxPredictors];
        if (!ics.PredictorInitialized)
        {
            states.AsSpan().Fill(initial);
            ics.PredictorInitialized = true;
        }
        if (ics.Sequence == WindowSequence.EightShort)
        {
            states.AsSpan().Fill(initial);
            return;
        }
        for (int sfb = 0; sfb < AacTables.PredSfbMax[_oc.M4.SamplingIndex]; sfb++)
        {
            bool enable = ics.PredictorPresent && ics.PredictionUsed[sfb];
            for (int k = ics.SwbOffset[sfb]; k < ics.SwbOffset[sfb + 1]; k++) Predict(ref states[k], ref sce.Coeffs[k], enable);
        }
        if (ics.PredictorResetGroup != 0)
            for (int i = ics.PredictorResetGroup - 1; i < states.Length; i += 30) states[i] = initial;
    }

    private void ApplyLtp(SingleChannelElement sce)
    {
        var ics = sce.Ics;
        if (ics.Sequence == WindowSequence.EightShort) return;
        var ltp = ics.Ltp;
        var state = sce.LtpState ??= new float[3072];
        var time = sce.Output.AsSpan(0, 2048);
        int samples = ltp.Lag < 1024 ? ltp.Lag + 1024 : 2048;
        FloatDsp.MulScalar(time[..samples], state.AsSpan(2048 - ltp.Lag, samples), ltp.Coef);
        time[samples..].Clear();

        float[] longWindow = ics.Kbd ? AacCommon.Kbd1024 : AacCommon.Sine1024, shortWindow = ics.Kbd ? AacCommon.Kbd128 : AacCommon.Sine128;
        if (ics.Sequence != WindowSequence.LongStop) FloatDsp.Mul(time[..1024], time[..1024], ics.PreviousKbd ? AacCommon.Kbd1024 : AacCommon.Sine1024);
        else
        {
            time[..448].Clear();
            FloatDsp.Mul(time.Slice(448, 128), time.Slice(448, 128), ics.PreviousKbd ? AacCommon.Kbd128 : AacCommon.Sine128);
        }
        if (ics.Sequence != WindowSequence.LongStart) FloatDsp.MulReverse(time[1024..], time[1024..], longWindow);
        else
        {
            FloatDsp.MulReverse(time.Slice(1024 + 448, 128), time.Slice(1024 + 448, 128), shortWindow);
            time.Slice(1024 + 576, 448).Clear();
        }
        (_mdctLtp ??= new(1024, false, -32786f * 2 + 36)).Transform(time, _buf);

        if (sce.Tns.Present) ApplyTns(_buf, sce.Tns, ics, false);
        for (int sfb = 0; sfb < Math.Min(ics.MaxSfb, AacCommon.MaxLtpLongSfb); sfb++)
            if (ltp.Used[sfb])
                for (int i = ics.SwbOffset[sfb]; i < ics.SwbOffset[sfb + 1]; i++) sce.Coeffs[i] += _buf[i];
    }

    /// <summary>Updates the LTP buffer for the next frame.</summary>
    private void UpdateLtp(SingleChannelElement sce)
    {
        var ics = sce.Ics;
        var next = sce.Coeffs.AsSpan();
        ReadOnlySpan<float> window;
        if (ics.Sequence is WindowSequence.EightShort or WindowSequence.LongStart)
        {
            window = ics.Kbd ? AacCommon.Kbd128 : AacCommon.Sine128;
            if (ics.Sequence == WindowSequence.EightShort) sce.Saved.AsSpan(0, 512).CopyTo(next);
            else _buf.AsSpan(512, 448).CopyTo(next);
            next.Slice(576, 448).Clear();
            FloatDsp.MulReverse(next.Slice(448, 64), _buf.AsSpan(960, 64), window[64..]);
            for (int i = 0; i < 64; i++) next[i + 512] = _buf[1023 - i] * window[63 - i];
        }
        else
        {
            window = ics.Kbd ? AacCommon.Kbd1024 : AacCommon.Sine1024;
            FloatDsp.MulReverse(next[..512], _buf.AsSpan(512, 512), window[512..]);
            for (int i = 0; i < 512; i++) next[i + 512] = _buf[1023 - i] * window[511 - i];
        }
        var state = sce.LtpState ??= new float[3072];
        state.AsSpan(1024, 1024).CopyTo(state);
        sce.Output.AsSpan(0, 1024).CopyTo(state.AsSpan(1024));
        next.CopyTo(state.AsSpan(2048));
    }

    // ---------------------------------------------------------------- filterbank

    /// <summary>imdct_and_windowing (n = 1024) and imdct_and_windowing_960.</summary>
    private void Imdct(SingleChannelElement sce, Mdct longMdct, Mdct shortMdct, int n, float[] kbdLong, float[] sineLong, float[] kbdShort, float[] sineShort)
    {
        var ics = sce.Ics;
        Span<float> buf = _buf.AsSpan(0, n), temp = _temp, output = sce.Output, saved = sce.Saved;
        ReadOnlySpan<float> window = ics.Kbd ? kbdShort : sineShort, previousShort = ics.PreviousKbd ? kbdShort : sineShort;
        int half = n / 2, s = n / 8, s2 = s / 2, flat = half - s2;
        bool eight = ics.Sequence == WindowSequence.EightShort;
        if (eight)
            for (int i = 0; i < 8; i++) shortMdct.Transform(sce.Coeffs.AsSpan(i * 128, s), buf.Slice(i * s, s));
        else longMdct.Transform(sce.Coeffs.AsSpan(0, n), buf);

        // All meaningless short to long and long to short transitions are considered to be short to short transitions. This leaves
        // just two cases (long to long and short to short) with a little special sauce for EIGHT_SHORT_SEQUENCE.
        if (ics.PreviousSequence is WindowSequence.OnlyLong or WindowSequence.LongStop && ics.Sequence is WindowSequence.OnlyLong or WindowSequence.LongStart)
            FloatDsp.MulWindow(output, saved, buf, ics.PreviousKbd ? kbdLong : sineLong, half);
        else
        {
            saved[..flat].CopyTo(output);
            if (eight)
            {
                FloatDsp.MulWindow(output[flat..], saved[flat..], buf, previousShort, s2);
                for (int i = 1; i < 4; i++) FloatDsp.MulWindow(output[(flat + i * s)..], buf[((i - 1) * s + s2)..], buf[(i * s)..], window, s2);
                FloatDsp.MulWindow(temp, buf[(3 * s + s2)..], buf[(4 * s)..], window, s2);
                temp[..s2].CopyTo(output[(flat + 4 * s)..]);
            }
            else
            {
                FloatDsp.MulWindow(output[flat..], saved[flat..], buf, previousShort, s2);
                buf.Slice(s2, flat).CopyTo(output[(flat + s)..]);
            }
        }

        // buffer update
        if (eight)
        {
            temp.Slice(s2, s2).CopyTo(saved);
            for (int i = 0; i < 3; i++) FloatDsp.MulWindow(saved[(s2 + i * s)..], buf[((4 + i) * s + s2)..], buf[((5 + i) * s)..], window, s2);
            buf.Slice(7 * s + s2, s2).CopyTo(saved[flat..]);
        }
        else buf[half..].CopyTo(saved);
    }

    private void ImdctLd(SingleChannelElement sce)
    {
        Span<float> buf = _buf.AsSpan(0, 512), output = sce.Output, saved = sce.Saved;
        Imdct(ref _mdct512, 512).Transform(sce.Coeffs.AsSpan(0, 512), buf);
        if (sce.Ics.PreviousKbd)
        {
            // AAC LD uses a low overlap sine window instead of a KBD window
            saved[..192].CopyTo(output);
            FloatDsp.MulWindow(output[192..], saved[192..], buf, AacCommon.Sine128, 64);
            buf.Slice(64, 192).CopyTo(output[320..]);
        }
        else FloatDsp.MulWindow(output, saved, buf, AacCommon.Sine512, 256);
        buf[256..].CopyTo(saved);
    }

    private void ImdctEld(SingleChannelElement sce)
    {
        int n = _oc.M4.FrameLengthShort ? 480 : 512, n2 = n >> 1, n4 = n >> 2;
        Span<float> input = sce.Coeffs.AsSpan(0, n), buf = _buf.AsSpan(0, n), output = sce.Output.AsSpan(0, n), saved = sce.Saved.AsSpan(0, 3 * n);
        ReadOnlySpan<float> window = n == 480 ? AacTables.EldWindow480 : AacTables.EldWindow512;
        // Inverse transform, mapped to the conventional IMDCT by Chivukula, R.K.; Reznik, Y.A.; Devarajan, V., "Efficient
        // algorithms for MPEG-4 AAC-ELD, AAC-LD and AAC-LC filterbanks", ICALIP 2008.
        for (int i = 0; i < n2; i += 2)
        {
            (input[i], input[n - 1 - i]) = (-input[n - 1 - i], input[i]);
            (input[i + 1], input[n - 2 - i]) = (input[n - 2 - i], -input[i + 1]);
        }
        (n == 480 ? Imdct(ref _mdct480, 480) : Imdct(ref _mdct512, 512)).Transform(input, buf);
        for (int i = 0; i < n; i += 2) buf[i] = -buf[i];

        // The specification says to use samples [0..511] but the reference decoder uses samples [128..639].
        for (int i = n4; i < n2; i++)
            output[i - n4] = buf[n2 - 1 - i] * window[i - n4] + saved[i + n2] * window[i + n - n4] -
                             saved[n + n2 - 1 - i] * window[i + 2 * n - n4] - saved[2 * n + n2 + i] * window[i + 3 * n - n4];
        for (int i = 0; i < n2; i++)
            output[n4 + i] = buf[i] * window[i + n2 - n4] - saved[n - 1 - i] * window[i + n2 + n - n4] -
                             saved[n + i] * window[i + n2 + 2 * n - n4] + saved[2 * n + n - 1 - i] * window[i + n2 + 3 * n - n4];
        for (int i = 0; i < n4; i++)
            output[n2 + n4 + i] = buf[i + n2] * window[i + n - n4] - saved[n2 - 1 - i] * window[i + 2 * n - n4] - saved[n + n2 + i] * window[i + 3 * n - n4];
        saved[..(2 * n)].CopyTo(saved[n..]);
        buf.CopyTo(saved);
    }

    /// <summary>Renders the overlap of a silent core unit without advancing the real core filterbank; _buf holds zeros.</summary>
    private void WindowOverlap(SingleChannelElement sce, bool short960)
    {
        bool kbd = sce.Ics.Kbd;
        int half = short960 ? 480 : 512, offset = 0;
        Span<float> output = sce.Output, saved = sce.Saved;
        ReadOnlySpan<float> window;
        if (sce.Ics.Sequence is WindowSequence.EightShort or WindowSequence.LongStart)
        {
            offset = half - half / 8;
            half /= 8;
            window = short960 ? kbd ? AacCommon.Kbd120 : AacCommon.Sine120 : kbd ? AacCommon.Kbd128 : AacCommon.Sine128;
        }
        else window = short960 ? kbd ? AacCommon.Kbd960 : AacCommon.Sine960 : kbd ? AacCommon.Kbd1024 : AacCommon.Sine1024;
        FloatDsp.MulWindow(output[offset..], saved[offset..], _buf, window, half);
        if (offset == 0) return;
        saved[..offset].CopyTo(output);
        output.Slice(offset + 2 * half, offset).Clear();
    }
}
