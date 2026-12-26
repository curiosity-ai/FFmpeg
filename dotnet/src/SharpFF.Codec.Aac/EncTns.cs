// Port of libavcodec/aacenc_tns.c and the used parts of lpc.c and lpc_functions.h (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using static SharpFF.Codec.Aac.EncMath;

namespace SharpFF.Codec.Aac;

/// <summary>Temporal noise shaping: filter search, filtering and side information.</summary>
internal sealed class EncTns(EncConfig cfg, int rateIndex)
{
    private const int MaxOrder = AacCommon.TnsMaxOrder, Lags = 8;
    private readonly EncConfig _cfg = cfg;
    private readonly float[] _spec = new float[1024], _filtered = new float[1024], _hist = new float[1024];
    /// <summary>Windowed samples after <see cref="Lags"/> zeros.</summary>
    private readonly double[] _windowed = new double[Lags + 2048];
    private readonly Dictionary<int, double[]> _hann = [];

    /// <summary>Four bit coefficients everywhere.</summary>
    public static void Encode(ref BitWriter pb, EncChannel sce)
    {
        var tns = sce.Tns;
        if (!tns.Present) return;
        int is8 = sce.Is8 ? 1 : 0;
        for (int w = 0; w < sce.NumWindows; w++)
        {
            pb.Write(2 - is8, (uint)tns.NFilt[w]);
            if (tns.NFilt[w] == 0) continue;
            pb.Write(1, 1);
            for (int filt = 0; filt < tns.NFilt[w]; filt++)
            {
                int f = w * 4 + filt, order = tns.Order[f];
                pb.Write(6 - 2 * is8, (uint)tns.Length[f]);
                pb.Write(5 - 2 * is8, (uint)order);
                if (order == 0) continue;
                pb.Write(1, (uint)tns.Direction[f]);
                Span<int> idx = tns.CoefIdx.AsSpan(f * MaxOrder, order);
                // compress_coeffs
                bool compress = true;
                foreach (int c in idx) compress &= c is < 4 or > 11;
                if (compress)
                    foreach (ref int c in idx)
                        if (c > 11) c -= 8;
                pb.WriteBit(compress);
                foreach (int c in idx) pb.Write(compress ? 3 : 4, (uint)c);
            }
        }
    }

    /// <summary>tns_max_nonpns</summary>
    private static int MaxNonPns(EncChannel sce, int mmm)
    {
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < mmm; g++)
                if (sce.BandType[w * 16 + g] == BandType.Noise)
                {
                    mmm = g;
                    break;
                }
        return mmm;
    }

    /// <summary>compute_lpc_coefs without normalisation: reflection coefficients to direct form.</summary>
    private static void ToDirect(ReadOnlySpan<float> refl, Span<float> lpc)
    {
        for (int i = 0; i < refl.Length; i++)
        {
            float r = -refl[i];
            lpc[i] = r;
            for (int j = 0; j < (i + 1) >> 1; j++)
            {
                float f = lpc[j], b = lpc[i - 1 - j];
                lpc[j] = f + r * b;
                lpc[i - 1 - j] = b + r * f;
            }
        }
    }

    /// <summary>dst[m] += sum(lpc[i-1] * src[m-i]), in either direction; tap by tap, which adds in the order of the scalar loop.</summary>
    private static void Filter(Span<float> dst, ReadOnlySpan<float> src, ReadOnlySpan<float> lpc, bool backwards)
    {
        for (int i = 1; i <= lpc.Length && i < dst.Length; i++)
        {
            int n = dst.Length - i;
            Span<float> d = backwards ? dst[..n] : dst[i..];
            ReadOnlySpan<float> s = backwards ? src[i..] : src[..n];
            s = s[..d.Length];
            float c = lpc[i - 1];
            var vc = Vector256.Create(c);
            int k = 0;
            for (; k + 8 <= d.Length; k += 8)
                (Vector256.Create((ReadOnlySpan<float>)d.Slice(k, 8)) + vc * Vector256.Create(s.Slice(k, 8))).CopyTo(d.Slice(k, 8));
            for (; k < d.Length; k++) d[k] += c * s[k];
        }
    }

    /// <summary>ff_aac_apply_tns</summary>
    public void Apply(EncChannel sce)
    {
        var tns = sce.Tns;
        if (!tns.Present) return; // no filter has an order
        int mmm = MaxNonPns(sce, Math.Min(sce.TnsMaxBands, sce.MaxSfb));
        Span<float> lpc = stackalloc float[MaxOrder];
        sce.Coeffs.CopyTo(_hist, 0);
        for (int w = 0; w < sce.NumWindows; w++)
        {
            int bottom = sce.NumSwb;
            for (int filt = 0; filt < tns.NFilt[w]; filt++)
            {
                int f = w * 4 + filt, top = bottom, order = tns.Order[f];
                bottom = Math.Max(0, top - tns.Length[f]);
                if (order == 0) continue;
                ToDirect(tns.Coef.AsSpan(f * MaxOrder, order), lpc);
                int start = sce.SwbOffset[Math.Min(bottom, mmm)], size = sce.SwbOffset[Math.Min(top, mmm)] - start;
                if (size <= 0) continue;
                start += w * 128;
                Filter(sce.Coeffs.AsSpan(start, size), _hist.AsSpan(start, size), lpc[..order], tns.Direction[f] != 0);
            }
        }
    }

    /// <summary>quantize_coefs</summary>
    private static void QuantizeCoefs(ReadOnlySpan<double> coef, Span<int> idx, Span<float> lpc)
    {
        float[] map = AacTables.TnsMap[1];
        for (int i = 0; i < coef.Length; i++)
        {
            idx[i] = NearestIndex((float)coef[i], map);
            lpc[i] = map[idx[i]];
        }
    }

    private double[] Hann(int len)
    {
        if (_hann.TryGetValue(len, out var w)) return w;
        w = new double[len];
        for (int i = 0; i <= len / 2; i++) w[i] = w[len - 1 - i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (len - 1));
        return _hann[len] = w;
    }

    /// <summary>ff_lpc_calc_ref_coefs_f: reflection coefficients and the prediction gain.</summary>
    private float RefCoefs(ReadOnlySpan<float> samples, int order, Span<double> refl, bool window)
    {
        Span<double> win = _windowed.AsSpan(Lags, samples.Length);
        if (window)
        {
            ReadOnlySpan<double> w = Hann(samples.Length);
            for (int i = 0; i < win.Length; i++) win[i] = w[i] * samples[i];
        }
        else
            for (int i = 0; i < win.Length; i++) win[i] = samples[i];

        // lpc_compute_autocorr_c, all lags at once
        Span<double> autoc = stackalloc double[Lags];
        ReadOnlySpan<double> data = _windowed.AsSpan(0, Lags + samples.Length);
        Vector256<double> s0 = Vector256<double>.One, s1 = Vector256<double>.One;
        for (int i = Lags; i < data.Length; i++)
        {
            var x = Vector256.Create(data[i]);
            s0 += x * Vector256.Create(data.Slice(i - 3, 4));
            s1 += x * Vector256.Create(data.Slice(i - 7, 4));
        }
        for (int i = 0; i < 4; i++) (autoc[i], autoc[4 + i]) = (s0[3 - i], s1[3 - i]);

        // compute_ref_coefs
        Span<double> gen0 = stackalloc double[Lags], gen1 = stackalloc double[Lags];
        for (int i = 0; i < order; i++) gen0[i] = gen1[i] = autoc[i + 1];
        double err = autoc[0], signal = err, avg = 0;
        for (int i = 0; i < order; i++)
        {
            if (i > 0)
                for (int j = 0; j < order - i; j++)
                {
                    double next = gen1[j + 1];
                    gen1[j] = next + refl[i - 1] * gen0[j];
                    gen0[j] = next * refl[i - 1] + gen0[j];
                }
            refl[i] = -gen1[0] / (err != 0 ? err : 1);
            err += gen1[0] * refl[i];
            avg = (avg + err) / 2.0f;
        }
        return avg != 0 ? (float)(signal / avg) : float.NaN;
    }

    /// <summary>The spectrum of the bands weighted by the masking thresholds, with a floor relative to the largest.</summary>
    private static void Weight(EncChannel sce, ReadOnlySpan<PsyBand> bands, int w, int lo, int hi, Span<float> dst)
    {
        ReadOnlySpan<ushort> offset = sce.SwbOffset;
        Span<float> rms = stackalloc float[64];
        float maxrms = 0;
        for (int g = lo; g < hi; g++)
        {
            rms[g] = MathF.Sqrt(Max(bands[w * 16 + g].Threshold, 0.0f) / Math.Max(offset[g + 1] - offset[g], 1));
            maxrms = Max(maxrms, rms[g]);
        }
        float floor = Max(maxrms * 0.01f, 1e-9f);
        ReadOnlySpan<float> src = sce.Coeffs.AsSpan(w * 128);
        for (int g = lo; g < hi; g++)
        {
            float wgt = 1.0f / Max(rms[g], floor);
            Span<float> d = dst[(offset[g] - offset[lo])..(offset[g + 1] - offset[lo])];
            ReadOnlySpan<float> s = src.Slice(offset[g], d.Length);
            for (int k = 0; k < d.Length; k++) d[k] = s[k] * wgt;
        }
    }

    /// <summary>The energies before and after the quantised filter.</summary>
    private (float Orig, float Filtered) Measure(ReadOnlySpan<float> src, ReadOnlySpan<float> lpc, bool backwards)
    {
        Span<float> tmp = _filtered.AsSpan(0, src.Length);
        src.CopyTo(tmp);
        Filter(tmp, src, lpc, backwards);
        float orig = 0, filt = 0;
        for (int m = 0; m < tmp.Length; m++)
        {
            orig += src[m] * src[m];
            filt += tmp[m] * tmp[m];
        }
        return (orig, filt);
    }

    /// <summary>ff_aac_search_for_tns</summary>
    public void Search(EncChannel sce, ReadOnlySpan<PsyBand> bands, NmrState? nmr, int channel)
    {
        var tns = sce.Tns;
        int mmm = MaxNonPns(sce, Math.Min(sce.TnsMaxBands, sce.MaxSfb)), numSwb = sce.NumSwb;
        int sfbStart = Math.Min((int)(sce.Is8 ? AacEncTables.TnsMinSfbShort : AacEncTables.TnsMinSfbLong)[rateIndex], mmm), sfbEnd = Math.Min(numSwb, mmm);
        int sfbLen = sfbEnd - sfbStart;
        if (sfbLen <= 0 || sce.SwbOffset[sfbEnd] - sce.SwbOffset[sfbStart] <= 0)
        {
            tns.Present = false;
            return;
        }
        if (sce.Is8)
        {
            SearchShort(sce, bands, nmr, channel);
            return;
        }
        const int NFilt = 2, Order = 6;
        ReadOnlySpan<float> early = sce.RetBuf.AsSpan(0, 1024), late = sce.RetBuf.AsSpan(1024, 1024);
        float eEarly = 0, eLate = 0;
        for (int i = 0; i < early.Length; i++)
        {
            eEarly += early[i] * early[i];
            eLate += late[i] * late[i];
        }
        bool dir = sce.Window == WindowSequence.LongStop || (sce.Window != WindowSequence.LongStart && eEarly > eLate), any = false;
        Span<double> coefs = stackalloc double[Order];
        Span<float> lpc = stackalloc float[Order];
        int top = numSwb;
        for (int filt = 0; filt < NFilt; filt++)
        {
            int len = filt == NFilt - 1 ? sfbLen - filt * (sfbLen / NFilt) : sfbLen / NFilt;
            int bottom = Math.Max(0, top - len), lo = Math.Min(bottom, mmm), hi = Math.Min(top, mmm);
            int clen = sce.SwbOffset[hi] - sce.SwbOffset[lo];
            tns.Length[filt] = len;
            tns.Order[filt] = 0;
            top = bottom;
            if (clen <= 2 * Order) continue;
            Span<float> spec = _spec.AsSpan(0, clen);
            Weight(sce, bands, 0, lo, hi, spec);
            float gain = RefCoefs(spec, Order, coefs, true);
            if (!float.IsFinite(gain) || gain < 1.4f || gain > 6.0f) continue;
            for (int i = 0; i < Order; i++) coefs[i] = -coefs[i];
            Span<float> q = tns.Coef.AsSpan(filt * MaxOrder, Order);
            QuantizeCoefs(coefs, tns.CoefIdx.AsSpan(filt * MaxOrder, Order), q);
            ToDirect(q, lpc);
            var (orig, filtered) = Measure(spec, lpc, dir);
            if (orig < 1.4f * Max(filtered, 1e-9f)) continue;
            tns.Order[filt] = Order;
            tns.Direction[filt] = dir ? 1 : 0;
            any = true;
        }
        tns.NFilt[0] = any ? NFilt : 0;
        tns.Present = any;
    }

    /// <summary>search_for_tns_short_pooled: one filter per window group, accepted for all of its windows or none.</summary>
    private void SearchShort(EncChannel sce, ReadOnlySpan<PsyBand> bands, NmrState? nmr, int channel)
    {
        const int Order = 7;
        var tns = sce.Tns;
        int mmm = MaxNonPns(sce, Math.Min(sce.TnsMaxBands, sce.MaxSfb != 0 ? sce.MaxSfb : sce.NumSwb));
        int sfbStart = Math.Min((int)AacEncTables.TnsMinSfbShort[rateIndex], mmm), sfbEnd = Math.Min(sce.NumSwb, mmm);
        tns.Clear();
        if (sfbEnd - sfbStart <= 0) return;
        int clen = sce.SwbOffset[sfbEnd] - sce.SwbOffset[sfbStart], count = 0;
        if (clen <= 2 * Order) return;
        Span<double> coefs = stackalloc double[Order];
        Span<float> lpc = stackalloc float[Order];
        for (int wh = 0; wh < sce.NumWindows; wh += sce.GroupLen[wh])
        {
            int gl = sce.GroupLen[wh], f = wh * 4;
            Span<float> pooled = _spec.AsSpan(0, clen * gl);
            for (int w2 = 0; w2 < gl; w2++) Weight(sce, bands, wh + w2, sfbStart, sfbEnd, pooled.Slice(w2 * clen, clen));
            float gain = RefCoefs(pooled, Order, coefs, false);
            if (!float.IsFinite(gain) || gain < 1.4f || gain > 6.0f) continue;
            for (int i = 0; i < Order; i++) coefs[i] = -coefs[i];
            Span<float> q = tns.Coef.AsSpan(f * MaxOrder, Order);
            Span<int> idx = tns.CoefIdx.AsSpan(f * MaxOrder, Order);
            QuantizeCoefs(coefs, idx, q);
            ToDirect(q, lpc);
            float gmin = FltMax;
            for (int w2 = 0; w2 < gl; w2++)
            {
                var (orig, filtered) = Measure(pooled.Slice(w2 * clen, clen), lpc, false);
                gmin = Min(gmin, orig / Max(filtered, 1e-9f));
            }
            bool inRun = nmr is not null && nmr.PrevWasShort, prevOn = nmr is not null && nmr.Tns8Prev[channel & 15];
            if (gmin < 3.2f * (!inRun ? 1.0f : prevOn ? 0.5f : 1.8f)) continue;
            for (int w = wh; w < wh + gl; w++)
            {
                tns.NFilt[w] = 1;
                tns.Length[w * 4] = sfbEnd - sfbStart;
                tns.Order[w * 4] = Order;
                tns.Direction[w * 4] = 0;
                if (w != wh)
                {
                    idx.CopyTo(tns.CoefIdx.AsSpan(w * 4 * MaxOrder));
                    q.CopyTo(tns.Coef.AsSpan(w * 4 * MaxOrder));
                }
                count++;
            }
        }
        tns.Present = count != 0;
        if (nmr is not null) nmr.Tns8Prev[channel & 15] = count != 0;
    }
}
