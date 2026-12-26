// Port of libavcodec/aaccoder.c, aaccoder_trellis.h and aacenc_is.c (LGPL-2.1-or-later).
using static SharpFF.Codec.Aac.EncMath;

namespace SharpFF.Codec.Aac;

/// <summary>The coding tool decisions shared by the coders: sectioning, noise substitution, mid/side and intensity stereo.</summary>
internal sealed class EncTools(EncSearchContext s)
{
    public const int NoiseLowLimit = 4000;
    private const float SpreadThreshold = 0.9f, LambdaReplace = 1.948f;
    private const int CbCount = 15, IntensityLowLimit = 6100;

    private struct Node
    {
        public float Cost;
        public int Prev, Run;
    }

    private readonly Node[] _path = new Node[121 * CbCount];
    private readonly float[] _buf = new float[6 * 128];
    private int _random = 0x1f2e3d4c;

    /// <summary>set_special_band_scalefactors</summary>
    public static void SetSpecialScalefactors(EncChannel sce)
    {
        int prevNoise = -255, prevIntensity = 0, bands = 0;
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int i = w * 16; i < w * 16 + sce.NumSwb; i++)
            {
                if (sce.Zeroes[i]) continue;
                if (sce.BandType[i] is BandType.Intensity or BandType.Intensity2)
                {
                    sce.SfIdx[i] = (int)Clip(MathF.Round(MathF.Log2(sce.IsEner[i]) * 2, MidpointRounding.AwayFromZero), -155, 100);
                    bands++;
                }
                else if (sce.BandType[i] == BandType.Noise)
                {
                    sce.SfIdx[i] = (int)Clip(3 + MathF.Ceiling(MathF.Log2(sce.PnsEner[i]) * 2), -100, 155);
                    if (prevNoise == -255) prevNoise = sce.SfIdx[i];
                    bands++;
                }
            }
        if (bands == 0) return;
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int i = w * 16; i < w * 16 + sce.NumSwb; i++)
            {
                if (sce.Zeroes[i]) continue;
                if (sce.BandType[i] is BandType.Intensity or BandType.Intensity2)
                    sce.SfIdx[i] = prevIntensity = Math.Clamp(sce.SfIdx[i], prevIntensity - ScaleMaxDiff, prevIntensity + ScaleMaxDiff);
                else if (sce.BandType[i] == BandType.Noise)
                    sce.SfIdx[i] = prevNoise = Math.Clamp(sce.SfIdx[i], prevNoise - ScaleMaxDiff, prevNoise + ScaleMaxDiff);
            }
    }

    /// <summary>codebook_trellis_rate; the scratch spectrum must hold |x|^(3/4) of the channel.</summary>
    public void EncodeSections(ref BitWriter pb, EncChannel sce, int win)
    {
        int maxSfb = sce.MaxSfb, runBits = sce.NumWindows == 1 ? 5 : 3, runEsc = (1 << runBits) - 1, start = win * 128, groupLen = sce.GroupLen[win];
        ReadOnlySpan<byte> valueBits = sce.NumWindows == 8 ? AacEncTables.RunValueBitsShort : AacEncTables.RunValueBitsLong;
        ReadOnlySpan<byte> outMap = AacEncTables.CbOutMap;
        float nextMin = float.PositiveInfinity;
        int nextCb = 0;
        Span<Node> all = _path;
        for (int cb = 0; cb < CbCount; cb++) all[cb] = new Node { Cost = runBits + 4, Prev = -1 };
        for (int swb = 0; swb < maxSfb; swb++)
        {
            int size = sce.SwbSizes[swb], bi = win * 16 + swb;
            Span<Node> cur = all.Slice(swb * CbCount, CbCount), next = all.Slice((swb + 1) * CbCount, CbCount);
            if (sce.Zeroes[bi])
            {
                float stay = cur[0].Cost, get = nextMin + runBits + 4;
                if (valueBits[cur[0].Run] != valueBits[cur[0].Run + 1]) stay += runBits;
                next[1..].Fill(new Node { Cost = 61450, Prev = -1 });
                next[0] = get < stay ? new Node { Prev = nextCb, Cost = get, Run = 1 } : new Node { Prev = 0, Cost = stay, Run = cur[0].Run + 1 };
                nextMin = next[0].Cost;
                nextCb = 0;
            }
            else
            {
                float min = nextMin;
                int minCb = nextCb, startCb = AacEncTables.CbInMap[sce.BandType[bi]];
                nextMin = float.PositiveInfinity;
                nextCb = 0;
                next.Fill(new Node { Cost = 61450, Prev = -1 });
                for (int cb = startCb; cb < CbCount; cb++)
                {
                    float bits = 0;
                    if (cb >= 12 && sce.BandType[bi] != outMap[cb]) continue;
                    for (int w = 0; w < groupLen; w++)
                        bits += s.Quant.Bits(sce.Coeffs.AsSpan(start + w * 128, size), s.Scoefs.AsSpan(start + w * 128, size), sce.SfIdx[bi], outMap[cb]);
                    float stay = cur[cb].Cost + bits, get = min + bits + runBits + 4;
                    if (valueBits[cur[cb].Run] != valueBits[cur[cb].Run + 1]) stay += runBits;
                    next[cb] = get < stay ? new Node { Prev = minCb, Cost = get, Run = 1 } : new Node { Prev = cb, Cost = stay, Run = cur[cb].Run + 1 };
                    if (next[cb].Cost < nextMin) (nextMin, nextCb) = (next[cb].Cost, cb);
                }
            }
            start += size;
        }

        Span<int> stackRun = stackalloc int[120], stackCb = stackalloc int[120];
        int len = 0, idx = 0;
        for (int cb = 1; cb < CbCount; cb++)
            if (all[maxSfb * CbCount + cb].Cost < all[maxSfb * CbCount + idx].Cost) idx = cb;
        for (int pos = maxSfb; pos > 0; len++)
        {
            int run = all[pos * CbCount + idx].Run;
            (stackRun[len], stackCb[len]) = (run, idx);
            pos -= run;
            idx = all[(pos + 1) * CbCount + idx].Prev;
        }
        int band = win * 16;
        while (len-- > 0)
        {
            int cb = outMap[stackCb[len]], count = stackRun[len];
            pb.Write(4, (uint)cb);
            sce.Zeroes.AsSpan(band, count).Fill(cb == 0);
            sce.BandType.AsSpan(band, count).Fill((byte)cb);
            band += count;
            for (; count >= runEsc; count -= runEsc) pb.Write(runBits, (uint)runEsc);
            pb.Write(runBits, (uint)count);
        }
    }

    private struct BandStat
    {
        public float Energy, Threshold, Spread, Min, Max;
    }

    private BandStat Stat(EncChannel sce, int w, int g)
    {
        var r = new BandStat { Spread = 2.0f, Min = -1.0f };
        PsyBand[] bands = s.Psy.Bands[s.CurChannel];
        for (int w2 = 0; w2 < sce.GroupLen[w]; w2++)
        {
            ref readonly PsyBand b = ref bands[(w + w2) * 16 + g];
            r.Energy += b.Energy;
            r.Spread = Min(r.Spread, b.Spread);
            r.Threshold += b.Threshold;
            (r.Min, r.Max) = w2 == 0 ? (b.Energy, b.Energy) : (Min(r.Min, b.Energy), Max(r.Max, b.Energy));
        }
        return r;
    }

    /// <summary>mark_pns: finds the bands that may be replaced by noise.</summary>
    public void MarkPns(EncChannel sce)
    {
        int wlen = 1024 / sce.NumWindows, cutoff = s.Cfg.Bandwidth * 2 * wlen / s.Cfg.SampleRate;
        float mult = s.Cfg.SampleRate * 0.5f / wlen, spreadThr = Min(0.75f, SpreadThreshold * Max(0.5f, s.Lambda / 100.0f)), transient = Min(0.7f, s.Lambda / 140.0f);
        sce.BandType.CopyTo(sce.BandAlt, 0);
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < sce.NumSwb; g++)
            {
                int start = sce.SwbOffset[g], bi = w * 16 + g;
                float freq = start * mult, boost = Max(0.88f * freq / NoiseLowLimit, 1.0f);
                if (freq < NoiseLowLimit || start >= cutoff)
                {
                    sce.CanPns[bi] = false;
                    continue;
                }
                var b = Stat(sce, w, g);
                sce.PnsEner[bi] = b.Energy;
                if (b.Energy < 2.0f * b.Threshold && b.Energy > b.Threshold * 0.25f) sce.CanPns[bi] = b.Spread >= spreadThr && b.Min >= 0.2f * b.Max;
                else sce.CanPns[bi] = !(b.Energy < b.Threshold * MathF.Sqrt(1.5f / boost) || b.Spread < spreadThr || b.Min < transient * b.Max);
            }
    }

    /// <summary>search_for_pns</summary>
    public void SearchPns(EncChannel sce)
    {
        int wlen = 1024 / sce.NumWindows, cutoff = s.Cfg.Bandwidth * 2 * wlen / s.Cfg.SampleRate;
        float lambda = s.Lambda, mult = s.Cfg.SampleRate * 0.5f / wlen, thrMult = LambdaReplace * (100.0f / lambda);
        float spreadThr = Min(0.75f, SpreadThreshold * Max(0.5f, lambda / 100.0f)), bias = Clip(4.0f * 120 / lambda, 0.25f, 4.0f), transient = Min(0.7f, lambda / 140.0f);
        int prev = -1000, prevSf = -1;
        Span<byte> nextBand = stackalloc byte[128];
        PsyBand[] psy = s.Psy.Bands[s.CurChannel];
        sce.BandType.CopyTo(sce.BandAlt, 0);
        sce.InitNextBand(nextBand);
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < sce.NumSwb; g++)
            {
                int start = sce.SwbOffset[g], bi = w * 16 + g, size = sce.SwbSizes[g];
                float freq = start * mult, boost = Max(0.88f * freq / NoiseLowLimit, 1.0f);
                if (freq < NoiseLowLimit || start >= cutoff)
                {
                    if (!sce.Zeroes[bi]) prevSf = sce.SfIdx[bi];
                    continue;
                }
                var b = Stat(sce, w, g);
                float distThresh = Clip(2.5f * NoiseLowLimit / freq, 0.5f, 2.5f) * bias;
                bool zero = sce.Zeroes[bi], noCb = sce.BandAlt[bi] == 0;
                if ((!zero && !sce.CanRemoveBand(nextBand, prevSf, bi))
                    || ((zero || noCb) && b.Energy < b.Threshold * MathF.Sqrt(1.0f / boost)) || b.Spread < spreadThr
                    || (!zero && !noCb && b.Energy > b.Threshold * thrMult * boost) || b.Min < transient * b.Max)
                {
                    sce.PnsEner[bi] = b.Energy;
                    if (!zero) prevSf = sce.SfIdx[bi];
                    continue;
                }
                float target = b.Energy * Min(1.0f, b.Spread * b.Spread);
                int sfi = (int)Clip(MathF.Round(MathF.Log2(target) * 2, MidpointRounding.AwayFromZero), -100, 155);
                float amp = -Pow2Sf[sfi + PowSf2Zero];
                if (prev != -1000 && sfi - prev + ScaleDiffZero is < 0 or > 2 * ScaleMaxDiff)
                {
                    if (!zero) prevSf = sce.SfIdx[bi];
                    continue;
                }
                float dist1 = 0, dist2 = 0, energy = 0;
                Span<float> noise = _buf.AsSpan(0, size), noise34 = _buf.AsSpan(128, size), nor34 = _buf.AsSpan(256, size);
                for (int w2 = 0; w2 < sce.GroupLen[w]; w2++)
                {
                    ref readonly PsyBand band = ref psy[(w + w2) * 16 + g];
                    ReadOnlySpan<float> coefs = sce.Coeffs.AsSpan((w + w2) * 128 + start, size);
                    float sum = 0;
                    for (int i = 0; i < noise.Length; i++)
                    {
                        _random = LcgRandom(_random);
                        noise[i] = _random;
                        sum += noise[i] * noise[i];
                    }
                    float scale = amp / MathF.Sqrt(sum);
                    sum = 0;
                    for (int i = 0; i < noise.Length; i++)
                    {
                        noise[i] *= scale;
                        sum += noise[i] * noise[i];
                    }
                    energy += sum;
                    EncQuant.AbsPow34(nor34, coefs);
                    EncQuant.AbsPow34(noise34, noise);
                    int bi2 = (w + w2) * 16 + g;
                    dist1 += s.Quant.Cost(coefs, nor34, sce.SfIdx[bi2], sce.BandAlt[bi2], lambda / band.Threshold, out _);
                    dist2 += band.Energy / (band.Spread * band.Spread) * lambda * distThresh / band.Threshold;
                }
                dist2 += g != 0 && sce.BandType[bi - 1] == BandType.Noise ? 5 : 9;
                float ratio = target / energy;
                sce.PnsEner[bi] = ratio * target;
                if (zero || noCb || (ratio > 0.85f && ratio < 1.25f && dist2 < dist1))
                {
                    sce.BandType[bi] = BandType.Noise;
                    sce.Zeroes[bi] = false;
                    prev = sfi;
                }
                else if (!zero) prevSf = sce.SfIdx[bi];
            }
    }

    private static void MidSide(ReadOnlySpan<float> l, ReadOnlySpan<float> r, Span<float> m, Span<float> sd)
    {
        for (int i = 0; i < m.Length; i++)
        {
            m[i] = (l[i] + r[i]) * 0.5f;
            sd[i] = m[i] - r[i];
        }
    }

    /// <summary>search_for_ms</summary>
    public void SearchMidSide(EncElement cpe)
    {
        if (!cpe.CommonWindow) return;
        EncChannel sce0 = cpe.Ch[0], sce1 = cpe.Ch[1];
        float lambda = s.Lambda, sideLambda = Min(1.0f, lambda / 120.0f);
        Span<byte> next0 = stackalloc byte[128], next1 = stackalloc byte[128];
        PsyBand[] psy0 = s.Psy.Bands[s.CurChannel], psy1 = s.Psy.Bands[s.CurChannel + 1];
        sce0.InitNextBand(next0);
        sce1.InitNextBand(next1);
        int prevMid = sce0.SfIdx[0], prevSide = sce1.SfIdx[0];
        for (int w = 0; w < sce0.NumWindows; w += sce0.GroupLen[w])
        {
            int start = 0;
            for (int g = 0; g < sce0.NumSwb; start += sce0.SwbSizes[g++])
            {
                int bi = w * 16 + g, size = sce0.SwbSizes[g], gl = sce0.GroupLen[w];
                float bmax = BvalToBmax(g * 17.0f / sce0.NumSwb) / 0.0045f;
                if (!cpe.IsMask[bi]) cpe.MsMask[bi] = false;
                if (!sce0.Zeroes[bi] && !sce1.Zeroes[bi] && !cpe.IsMask[bi])
                {
                    Span<float> m = _buf.AsSpan(0, size), sd = _buf.AsSpan(128, size), l34 = _buf.AsSpan(256, size), r34 = _buf.AsSpan(384, size);
                    Span<float> m34 = _buf.AsSpan(512, size), s34 = _buf.AsSpan(640, size);
                    float mmax = 0, smax = 0;
                    for (int w2 = 0; w2 < gl; w2++)
                    {
                        int at = start + (w + w2) * 128;
                        MidSide(sce0.Coeffs.AsSpan(at, size), sce1.Coeffs.AsSpan(at, size), m, sd);
                        EncQuant.AbsPow34(m34, m);
                        EncQuant.AbsPow34(s34, sd);
                        for (int i = 0; i < m34.Length; i++)
                        {
                            mmax = Max(mmax, m34[i]);
                            smax = Max(smax, s34[i]);
                        }
                    }
                    bool noise0 = sce0.BandType[bi] == BandType.Noise, noise1 = sce1.BandType[bi] == BandType.Noise;
                    for (int boost = 0; boost < 4; boost++)
                    {
                        float dist1 = 0, dist2 = 0;
                        int bits0 = 0, bits1 = 0, min = Math.Min(sce0.SfIdx[bi], sce1.SfIdx[bi]);
                        int mid = Math.Clamp(min, 0, ScaleMaxPos - ScaleDiv512), sid = Math.Clamp(min - boost * 3, 0, ScaleMaxPos - ScaleDiv512);
                        if (!noise0 && !noise1 && (!sce0.CanReplace(next0, prevMid, mid, bi) || !sce1.CanReplace(next1, prevSide, sid, bi))) continue;
                        int midCb = Math.Max(1, FindMinBook(mmax, mid)), sidCb = Math.Max(1, FindMinBook(smax, sid));
                        for (int w2 = 0; w2 < gl; w2++)
                        {
                            int at = start + (w + w2) * 128;
                            float thr0 = psy0[(w + w2) * 16 + g].Threshold, thr1 = psy1[(w + w2) * 16 + g].Threshold, minThr = Min(thr0, thr1);
                            ReadOnlySpan<float> l = sce0.Coeffs.AsSpan(at, size), r = sce1.Coeffs.AsSpan(at, size);
                            MidSide(l, r, m, sd);
                            EncQuant.AbsPow34(l34, l);
                            EncQuant.AbsPow34(r34, r);
                            EncQuant.AbsPow34(m34, m);
                            EncQuant.AbsPow34(s34, sd);
                            dist1 += s.Quant.Cost(l, l34, sce0.SfIdx[bi], sce0.BandType[bi], lambda / (thr0 + FltMin), out int b1);
                            dist1 += s.Quant.Cost(r, r34, sce1.SfIdx[bi], sce1.BandType[bi], lambda / (thr1 + FltMin), out int b2);
                            dist2 += s.Quant.Cost(m, m34, mid, midCb, lambda / (minThr + FltMin), out int b3);
                            dist2 += s.Quant.Cost(sd, s34, sid, sidCb, sideLambda / (minThr * bmax + FltMin), out int b4);
                            bits0 += b1 + b2;
                            bits1 += b3 + b4;
                            dist1 -= b1 + b2;
                            dist2 -= b3 + b4;
                        }
                        cpe.MsMask[bi] = dist2 <= dist1 && bits1 < bits0;
                        if (cpe.MsMask[bi])
                        {
                            if (!noise0 && !noise1)
                            {
                                (sce0.SfIdx[bi], sce1.SfIdx[bi]) = (mid, sid);
                                (sce0.BandType[bi], sce1.BandType[bi]) = ((byte)midCb, (byte)sidCb);
                            }
                            else if (noise0 != noise1) cpe.MsMask[bi] = false;
                            break;
                        }
                        if (bits1 > bits0) break;
                    }
                }
                if (!sce0.Zeroes[bi] && sce0.BandType[bi] < BandType.Reserved) prevMid = sce0.SfIdx[bi];
                if (!sce1.Zeroes[bi] && !cpe.IsMask[bi] && sce1.BandType[bi] < BandType.Reserved) prevSide = sce1.SfIdx[bi];
            }
        }
    }

    /// <summary>aac_is_encoding_err: the cost difference of intensity coding and the energy it is based on; +infinity if it must not be used.</summary>
    private float IntensityError(EncElement cpe, int start, int w, int g, float ener0, float ener1, float ener01, int phase)
    {
        if (ener01 <= 0 || ener0 <= 0 || !float.IsFinite(ener0 / ener01)) return float.PositiveInfinity;
        EncChannel sce0 = cpe.Ch[0], sce1 = cpe.Ch[1];
        int size = sce0.SwbSizes[g], bi = w * 16 + g;
        Span<float> l34 = _buf.AsSpan(0, size), r34 = _buf.AsSpan(128, size), c = _buf.AsSpan(256, size), c34 = _buf.AsSpan(384, size);
        float dist1 = 0, dist2 = 0, e34 = phase * PosPow34(ener1 / ener0), ph = phase;
        double scale = Math.Sqrt(ener0 / ener01);
        for (int w2 = 0; w2 < sce0.GroupLen[w]; w2++)
        {
            float thr0 = s.Psy.Bands[s.CurChannel][bi + w2 * 16].Threshold, thr1 = s.Psy.Bands[s.CurChannel + 1][bi + w2 * 16].Threshold, minThr = Min(thr0, thr1);
            int sf = Math.Max(1, sce0.SfIdx[bi] - 4), at = start + (w + w2) * 128;
            ReadOnlySpan<float> l = sce0.Coeffs.AsSpan(at, size), r = sce1.Coeffs.AsSpan(at, size);
            for (int i = 0; i < c.Length; i++) c[i] = (float)((l[i] + ph * r[i]) * scale);
            EncQuant.AbsPow34(l34, l);
            EncQuant.AbsPow34(r34, r);
            EncQuant.AbsPow34(c34, c);
            int cb = FindMinBook(EncQuant.MaxVal(1, size, c34), sf);
            dist1 += s.Quant.Cost(l, l34, sce0.SfIdx[bi], sce0.BandType[bi], s.Lambda / thr0, out _);
            dist1 += s.Quant.Cost(r, r34, sce1.SfIdx[bi], sce1.BandType[bi], s.Lambda / thr1, out _);
            dist2 += s.Quant.Cost(c, c34, sf, cb, s.Lambda / minThr, out _);
            float err = 0;
            for (int i = 0; i < c34.Length; i++)
            {
                err += (l34[i] - c34[i]) * (l34[i] - c34[i]);
                err += (r34[i] - c34[i] * e34) * (r34[i] - c34[i] * e34);
            }
            err *= s.Lambda / minThr;
            dist2 += err;
        }
        return dist2 <= dist1 ? dist2 - dist1 : float.PositiveInfinity;
    }

    /// <summary>ff_aac_search_for_is</summary>
    public void SearchIntensity(EncElement cpe)
    {
        if (!cpe.CommonWindow) return;
        EncChannel sce0 = cpe.Ch[0], sce1 = cpe.Ch[1];
        int count = 0, prevSf = -1, prevType = -1;
        bool prevIs = false;
        float mult = s.Cfg.SampleRate / (1024.0f / sce0.NumWindows) / 2.0f;
        Span<byte> next = stackalloc byte[128];
        sce1.InitNextBand(next);
        for (int w = 0; w < sce0.NumWindows; w += sce0.GroupLen[w])
        {
            int start = 0;
            for (int g = 0; g < sce0.NumSwb; start += sce0.SwbSizes[g++])
            {
                int bi = w * 16 + g;
                if (start * mult > IntensityLowLimit * (s.Lambda / 170.0f) && sce0.BandType[bi] != BandType.Noise && !sce0.Zeroes[bi]
                    && sce1.BandType[bi] != BandType.Noise && !sce1.Zeroes[bi] && sce1.CanRemoveBand(next, prevSf, bi))
                {
                    float ener0 = 0, ener1 = 0, sum = 0, diff = 0;
                    for (int w2 = 0; w2 < sce0.GroupLen[w]; w2++)
                    {
                        ReadOnlySpan<float> l = sce0.Coeffs.AsSpan(start + (w + w2) * 128, sce0.SwbSizes[g]), r = sce1.Coeffs.AsSpan(start + (w + w2) * 128, l.Length);
                        for (int i = 0; i < l.Length; i++)
                        {
                            float a = l[i], b = r[i];
                            ener0 += a * a;
                            ener1 += b * b;
                            sum += (a + b) * (a + b);
                            diff += (a - b) * (a - b);
                        }
                    }
                    float errNeg = IntensityError(cpe, start, w, g, ener0, ener1, diff, -1), errPos = IntensityError(cpe, start, w, g, ener0, ener1, sum, 1);
                    // phase -1 wins only if it was accepted and has the smaller error
                    bool neg = !float.IsPositiveInfinity(errNeg) && errNeg < errPos, pass = neg || !float.IsPositiveInfinity(errPos);
                    if (pass)
                    {
                        cpe.IsMask[bi] = true;
                        cpe.MsMask[bi] = false;
                        sce0.IsEner[bi] = (float)Math.Sqrt(ener0 / (neg ? diff : sum));
                        sce1.IsEner[bi] = ener0 / ener1;
                        sce1.BandType[bi] = (byte)(neg ? BandType.Intensity2 : BandType.Intensity);
                        if (prevIs && prevType != sce1.BandType[bi])
                        {
                            cpe.MsMask[bi] = true;
                            sce1.BandType[bi] = (byte)(neg ? BandType.Intensity : BandType.Intensity2);
                        }
                        prevType = sce1.BandType[bi];
                        count++;
                    }
                }
                if (!sce1.Zeroes[bi] && sce1.BandType[bi] < BandType.Reserved) prevSf = sce1.SfIdx[bi];
                prevIs = cpe.IsMask[bi];
            }
        }
        cpe.IsMode = count != 0;
    }

    /// <summary>apply_intensity_stereo</summary>
    public static void ApplyIntensity(EncElement cpe)
    {
        if (!cpe.CommonWindow) return;
        EncChannel sce0 = cpe.Ch[0], sce1 = cpe.Ch[1];
        for (int w = 0; w < sce0.NumWindows; w += sce0.GroupLen[w])
            for (int g = 0; g < sce0.NumSwb; g++)
            {
                int bi = w * 16 + g;
                if (!cpe.IsMask[bi]) continue;
                float p = -1 + 2 * (sce1.BandType[bi] - 14), scale = sce0.IsEner[bi];
                if (cpe.MsMask[bi]) p = -p;
                for (int w2 = 0; w2 < sce0.GroupLen[w]; w2++)
                {
                    Span<float> l = sce0.Coeffs.AsSpan((w + w2) * 128 + sce0.SwbOffset[g], sce0.SwbSizes[g]), r = sce1.Coeffs.AsSpan((w + w2) * 128 + sce0.SwbOffset[g], l.Length);
                    for (int i = 0; i < l.Length; i++) l[i] = (l[i] + p * r[i]) * scale;
                    r.Clear();
                }
            }
    }

    /// <summary>apply_mid_side_stereo</summary>
    public static void ApplyMidSide(EncElement cpe)
    {
        if (!cpe.CommonWindow) return;
        EncChannel sce0 = cpe.Ch[0], sce1 = cpe.Ch[1];
        for (int w = 0; w < sce0.NumWindows; w += sce0.GroupLen[w])
            for (int g = 0; g < sce0.NumSwb; g++)
            {
                int bi = w * 16 + g;
                if (!cpe.MsMask[bi] || cpe.IsMask[bi] || sce0.BandType[bi] >= BandType.Noise || sce1.BandType[bi] >= BandType.Noise) continue;
                for (int w2 = 0; w2 < sce0.GroupLen[w]; w2++)
                {
                    Span<float> l = sce0.Coeffs.AsSpan((w + w2) * 128 + sce0.SwbOffset[g], sce0.SwbSizes[g]), r = sce1.Coeffs.AsSpan((w + w2) * 128 + sce0.SwbOffset[g], l.Length);
                    for (int i = 0; i < l.Length; i++)
                    {
                        float m = (l[i] + r[i]) * 0.5f;
                        r[i] = m - r[i];
                        l[i] = m;
                    }
                }
            }
    }
}
