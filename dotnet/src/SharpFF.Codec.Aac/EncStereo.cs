// Port of the stereo decisions of the NMR coder in libavcodec/aacenc.c (LGPL-2.1-or-later).
using static SharpFF.Codec.Aac.EncMath;

namespace SharpFF.Codec.Aac;

/// <summary>Chooses left/right, mid/side or intensity coding per band from the psychoacoustic model alone, before quantisation.</summary>
internal sealed class EncStereo(EncSearchContext s, NmrState n)
{
    private const float ImageGate = 8000.0f, MsEquivalent = 0.5f, DecorrelatedLow = 0.20f, Sticky = 2.0f, Ema = 0.75f, PnsDecorrelated = 0.6f;
    private const float MsBalance = 0.25f, PercFreq = 8000.0f, PercCorr = 0.85f, PercGate = 50.0f;
    private const int IntensityLowLimit = 6100;

    /// <summary>nmr_apply_ms_band</summary>
    private void ApplyMidSide(EncElement cpe, int bi, int start, int len, int gl)
    {
        cpe.MsMask[bi] = true;
        for (int w2 = 0; w2 < gl; w2++)
        {
            ref PsyBand b0 = ref s.Psy.Bands[s.CurChannel][bi + w2 * 16];
            ref PsyBand b1 = ref s.Psy.Bands[s.CurChannel + 1][bi + w2 * 16];
            Span<float> l = cpe.Ch[0].Coeffs.AsSpan(start + w2 * 128, len), r = cpe.Ch[1].Coeffs.AsSpan(start + w2 * 128, l.Length);
            float em = 0, es = 0;
            for (int i = 0; i < l.Length; i++)
            {
                float m = (l[i] + r[i]) * 0.5f, side = m - r[i];
                r[i] = side;
                l[i] = m;
                em += m * m;
                es += side * side;
            }
            b0.Threshold = b1.Threshold = Min(b0.Threshold, b1.Threshold) * 0.5f;
            (b0.Energy, b1.Energy) = (em, es);
        }
    }

    /// <summary>nmr_apply_is_band</summary>
    private void ApplyIntensity(EncElement cpe, int bi, int start, int len, int gl, float scale, float sr, float p, float ener0, float ener1)
    {
        cpe.IsMask[bi] = true;
        cpe.Ch[0].IsEner[bi] = scale;
        cpe.Ch[1].IsEner[bi] = ener0 / ener1;
        cpe.Ch[1].BandType[bi] = (byte)(p > 0 ? BandType.Intensity : BandType.Intensity2);
        for (int w2 = 0; w2 < gl; w2++)
        {
            ref PsyBand b0 = ref s.Psy.Bands[s.CurChannel][bi + w2 * 16];
            ref PsyBand b1 = ref s.Psy.Bands[s.CurChannel + 1][bi + w2 * 16];
            Span<float> l = cpe.Ch[0].Coeffs.AsSpan(start + w2 * 128, len), r = cpe.Ch[1].Coeffs.AsSpan(start + w2 * 128, l.Length);
            float ec = 0;
            for (int i = 0; i < l.Length; i++)
            {
                l[i] = (l[i] + p * r[i]) * scale;
                ec += l[i] * l[i];
            }
            r.Clear();
            b0.Threshold = Min(b0.Threshold, b1.Threshold / Max(sr * sr, 1e-9f));
            (b0.Energy, b1.Energy) = (ec, 0);
        }
    }

    /// <summary>nmr_is_image_masked: the reconstruction error of the stereo image against the masks of the pair.</summary>
    private static bool ImageError(EncElement cpe, int start, int len, int gl, float ener0, float ener1, float dot, float thr0, float thr1,
        out float ratio, out float scale, out float sr, out float p)
    {
        p = dot >= 0.0f ? 1 : -1;
        float ener01 = ener0 + ener1 + 2 * p * dot;
        ratio = FltMax;
        scale = sr = 0;
        if (ener01 <= FltMin) return false;
        scale = MathF.Sqrt(ener0 / ener01);
        sr = MathF.Sqrt(ener1 / ener0);
        float img0 = 0, img1 = 0, psr = p * sr;
        for (int w2 = 0; w2 < gl; w2++)
        {
            ReadOnlySpan<float> l = cpe.Ch[0].Coeffs.AsSpan(start + w2 * 128, len), r = cpe.Ch[1].Coeffs.AsSpan(start + w2 * 128, l.Length);
            for (int i = 0; i < l.Length; i++)
            {
                float c = (l[i] + p * r[i]) * scale, dl = l[i] - c, dr = r[i] - psr * c;
                img0 += dl * dl;
                img1 += dr * dr;
            }
        }
        ratio = Max(img0 / Max(thr0 * gl, FltMin), img1 / Max(thr1 * gl, FltMin));
        return true;
    }

    /// <summary>nmr_decide_stereo</summary>
    public void Decide(EncElement cpe)
    {
        EncChannel sce0 = cpe.Ch[0], sce1 = cpe.Ch[1];
        int cur = s.CurChannel, bank = (cur >> 1 & 7) * 2 + (sce0.NumWindows == 8 ? 1 : 0), pair = cur >> 1 & 15, midSide = s.Cfg.MidSide;
        float mult = s.Cfg.SampleRate / (1024.0f / sce0.NumWindows) / 2.0f;
        Span<byte> mode = n.SMode.AsSpan(bank * 128, 128), modeBand = n.SModeBand.AsSpan((cur >> 1 & 7) * 128, 128);
        Span<float> semaS = n.SemaEs.AsSpan(bank * 128, 128), semaM = n.SemaEm.AsSpan(bank * 128, 128), semaI = n.SemaImg.AsSpan(bank * 128, 128);
        if (!n.SInit[bank])
        {
            mode.Clear();
            semaM.Clear();
            semaI.Fill(-1.0f);
            n.SInit[bank] = true;
        }
        float ramp = n.Press * Clip((n.LamFloor - 40.0f) / (120.0f - 40.0f), 0.0f, 1.0f);
        bool allowIs = s.Cfg.IntensityStereo != 0, decoupled = s.Psy.PairDecoupled[pair], any = false;
        int joint = 0, bands = 0;
        PsyBand[] psy0 = s.Psy.Bands[cur], psy1 = s.Psy.Bands[cur + 1];

        for (int w = 0; w < sce0.NumWindows; w += sce0.GroupLen[w])
        {
            int start = 0;
            for (int g = 0; g < sce0.NumSwb; start += sce0.SwbSizes[g++])
            {
                int len = sce0.SwbSizes[g], gl = sce0.GroupLen[w], bi = w * 16 + g, at = w * 128 + start;
                float ener0 = 0, ener1 = 0, dot = 0, side = 0, midE = 0, thr0 = FltMax, thr1 = FltMax;
                cpe.IsMask[bi] = cpe.MsMask[bi] = false;
                for (int w2 = 0; w2 < gl; w2++)
                {
                    ReadOnlySpan<float> l = sce0.Coeffs.AsSpan(at + w2 * 128, len), r = sce1.Coeffs.AsSpan(at + w2 * 128, l.Length);
                    float el = 0, er = 0, em = 0, es = 0, d = 0;
                    for (int i = 0; i < l.Length; i++)
                    {
                        float a = l[i], b = r[i], m = (a + b) * 0.5f, sv = m - b;
                        el += a * a;
                        er += b * b;
                        em += m * m;
                        es += sv * sv;
                        d += a * b;
                    }
                    ener0 += el;
                    ener1 += er;
                    dot += d;
                    side += es;
                    midE += em;
                    thr0 = Min(thr0, psy0[bi + w2 * 16].Threshold);
                    thr1 = Min(thr1, psy1[bi + w2 * 16].Threshold);
                }
                float smoothS = side, smoothM = midE;
                if (semaM[bi] > 0.0f)
                {
                    smoothS = Ema * semaS[bi] + (1.0f - Ema) * side;
                    smoothM = Ema * semaM[bi] + (1.0f - Ema) * midE;
                }
                if (sce0.CanPns[bi] && sce1.CanPns[bi] && smoothS > PnsDecorrelated * smoothM) continue;
                sce0.CanPns[bi] = sce1.CanPns[bi] = false;

                int prev = mode[bi];
                float equalGate = MsEquivalent * (prev == 1 ? 1.5f : 1.0f), imageGate = ImageGate * ramp * (prev == 2 ? Sticky : 1.0f);
                if (sce0.NumWindows != 8 && ener0 > FltMin && ener1 > FltMin)
                {
                    float corr = dot / MathF.Sqrt(ener0 * ener1);
                    if (start * mult > PercFreq && MathF.Abs(corr) > PercCorr * (prev == 2 ? 0.9f : 1.0f))
                        imageGate = Max(imageGate, PercGate * (prev == 2 ? Sticky : 1.0f));
                }
                (semaS[bi], semaM[bi]) = (smoothS, smoothM);
                bool balanced = Min(ener0, ener1) > MsBalance * Max(ener0, ener1);
                bool msWould = midSide != 0 && (midSide == 1 || (smoothS < equalGate * smoothM && balanced)), msOk = msWould && !decoupled;
                float ratio = 0, scale = 0, sr = 0, p = 1;
                bool above = start * mult > IntensityLowLimit;
                bool isOk = above && ener0 > FltMin && ener1 > FltMin
                    && ImageError(cpe, at, len, gl, ener0, ener1, dot, thr0, thr1, out ratio, out scale, out sr, out p);
                if (isOk)
                {
                    semaI[bi] = semaI[bi] < 0.0f ? ratio : Ema * semaI[bi] + (1.0f - Ema) * Min(ratio, 100.0f * ImageGate);
                    isOk = semaI[bi] >= 0.0f && semaI[bi] < imageGate;
                }
                if (msWould || isOk) joint++;
                bands++;
                bool useIs = isOk && allowIs, useMs = !useIs && (msOk || (isOk && midSide != 0));
                mode[bi] = modeBand[bi] = (byte)(useIs ? 2 : useMs ? 1 : 0);
                if (useIs)
                {
                    ApplyIntensity(cpe, bi, at, len, gl, scale, sr, p, ener0, ener1);
                    any = true;
                }
                else if (useMs) ApplyMidSide(cpe, bi, at, len, gl);
            }
        }
        cpe.IsMode = any;
        if (bands == 0) return;
        float share = (float)joint / bands;
        ref float pj = ref s.Psy.PairJoint[pair];
        pj = pj > 0.0f ? 0.95f * pj + 0.05f * share : share;
        s.Psy.PairDecoupled[pair] = pj < (decoupled ? 1.3f * DecorrelatedLow : DecorrelatedLow);
    }
}
