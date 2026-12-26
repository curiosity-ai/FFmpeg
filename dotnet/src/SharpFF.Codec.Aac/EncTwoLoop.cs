// Port of libavcodec/aaccoder_twoloop.h and search_for_quantizers_fast of aaccoder.c (LGPL-2.1-or-later).
using static SharpFF.Codec.Aac.EncMath;

namespace SharpFF.Codec.Aac;

/// <summary>The two-loop scalefactor search of ISO 13818-7 Appendix C, and its fast variant.</summary>
internal sealed class EncTwoLoop(EncSearchContext s)
{
    private readonly int[] _maxSf = new int[128], _minSf = new int[128], _nzs = new int[128];
    private readonly float[] _dists = new float[128], _qenergies = new float[128], _uplims = new float[128], _euplims = new float[128];
    private readonly float[] _energies = new float[128], _maxvals = new float[128], _spreadThr = new float[128];
    private EncChannel _sce = null!;

    private static int SfBits(int d) => AacTables.ScalefactorBits[Math.Clamp(d + ScaleDiffZero, 0, 2 * ScaleMaxDiff)];

    /// <summary>Distortion plus bits of a band group.</summary>
    private float BandCost(int w, int g, int start, int sf, int cb, out int bits, out float energy)
    {
        float dist = 0;
        bits = 0;
        energy = 0;
        int size = _sce.SwbSizes[g];
        for (int w2 = 0; w2 < _sce.GroupLen[w]; w2++)
        {
            dist += s.Quant.CostCached((w + w2) * 16 + g, _sce.Coeffs.AsSpan(start + w2 * 128, size), s.Scoefs.AsSpan(start + w2 * 128, size), sf, cb, out int b, out float e);
            bits += b;
            energy += e;
        }
        return dist;
    }

    private void FindMaxima()
    {
        for (int w = 0; w < _sce.NumWindows; w += _sce.GroupLen[w])
            for (int g = 0; g < _sce.NumSwb; g++)
                _maxvals[w * 16 + g] = EncQuant.MaxVal(_sce.GroupLen[w], _sce.SwbSizes[g], s.Scoefs.AsSpan(w * 128 + _sce.SwbOffset[g]));
    }

    /// <summary>Quantises all bands at their scalefactors; returns the number of bits.</summary>
    private int Measure(bool pnsCost)
    {
        var sce = _sce;
        int prev = -1, total = 0;
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < sce.NumSwb; g++)
            {
                int bi = w * 16 + g, sf = sce.SfIdx[bi];
                if (sce.Zeroes[bi] || sf >= 218)
                {
                    if (pnsCost && sce.CanPns[bi]) total += g == 0 || !sce.Zeroes[bi - 1] || !sce.CanPns[bi - 1] ? 9 : 5;
                    continue;
                }
                float dist = BandCost(w, g, w * 128 + sce.SwbOffset[g], sf, FindMinBook(_maxvals[bi], sf), out int bits, out _qenergies[bi]);
                _dists[bi] = dist - bits;
                if (prev != -1) bits += SfBits(sf - prev);
                total += bits;
                prev = sf;
            }
        return total;
    }

    /// <summary>find_form_factor: how tonal the band is.</summary>
    private static float FormFactor(int groupLen, int size, float thresh, ReadOnlySpan<float> x, float nzslope)
    {
        float invSize = 1.0f / size, invSize1 = 1.0f / (size - 1), form = 0, weight = 0;
        for (int w2 = 0; w2 < groupLen; w2++)
        {
            float e = 0, e2 = 0, var = 0, max = 0, nzl = 0;
            ReadOnlySpan<float> b = x.Slice(w2 * 128, size);
            foreach (float c in b)
            {
                float v = MathF.Abs(c);
                max = Max(max, v);
                e += v;
                v *= v;
                e2 += v;
                if (v >= thresh) nzl += 1.0f;
                else if (nzslope == 2.0f) nzl += v / thresh * (v / thresh);
                else nzl += FastPow(v / thresh, nzslope);
            }
            if (e2 > thresh)
            {
                e *= invSize;
                foreach (float c in b)
                {
                    float d = MathF.Abs(c) - e;
                    var += d * d;
                }
                var = MathF.Sqrt(var * invSize1);
                e2 *= invSize;
                float frm = e / Min(e + 4 * var, max);
                form += e2 * MathF.Sqrt(frm) / Max(0.5f, nzl);
                weight += e2;
            }
        }
        return weight > 0 ? form / weight : 1.0f;
    }

    /// <summary>search_for_quantizers_twoloop</summary>
    public void Search(EncChannel sce, float lambda)
    {
        _sce = sce;
        var cfg = s.Cfg;
        int nw = sce.NumWindows, numSwb = sce.NumSwb;
        int destbits = (int)(cfg.BitRate * 1024.0 / cfg.SampleRate / (cfg.QScale ? 2.0f : cfg.Channels) * (lambda / 120.0f)), toomany, toofew;
        Span<PsyBand> psy = s.Psy.Bands[s.CurChannel];
        float minSpreadThr = -1, maxSpreadThr = -1, rdlambda = Clip(2.0f * 120.0f / lambda, 0.0625f, 16.0f), sfoffs = 0;
        int its = 0, maxits = 30;
        bool allz = false;
        float zeroscale = lambda > 120.0f ? Clip(MathF.Pow(120.0f / lambda, 0.25f), 0.0625f, 1.0f) : 1.0f;
        if (s.Psy.ReservoirAlloc >= 0) destbits = (int)(s.Psy.ReservoirAlloc * (lambda / cfg.Quality));
        if (cfg.QScale)
        {
            if (cfg.MidSide != 0 && s.IsPair) destbits *= 2;
            toomany = 5800;
            toofew = destbits / 16;
            sfoffs = nw - 1;
            maxits *= 2;
        }
        else
        {
            toomany = destbits + destbits / 8;
            toofew = destbits - destbits / 8;
        }
        rdlambda = MathF.Sqrt(rdlambda);
        int wlen = 1024 / nw, cutoff = cfg.Bandwidth * 2 * wlen / cfg.SampleRate, pnsStart = EncTools.NoiseLowLimit * 2 * wlen / cfg.SampleRate;
        destbits = Math.Min(destbits, 5800);
        toomany = Math.Min(toomany, 5800);
        toofew = Math.Min(toofew, 5800);
        _dists.AsSpan().Clear();
        _qenergies.AsSpan().Clear();

        for (int w = 0; w < nw; w += sce.GroupLen[w])
        {
            int start = 0;
            for (int g = 0; g < numSwb; start += sce.SwbSizes[g++])
            {
                int nz = 0, bi = w * 16 + g;
                float uplim = 0, energy = 0, spread = 0;
                for (int w2 = 0; w2 < sce.GroupLen[w]; w2++)
                {
                    ref readonly PsyBand b = ref psy[bi + w2 * 16];
                    if (start >= cutoff || b.Energy <= b.Threshold * zeroscale || b.Threshold == 0.0f) sce.Zeroes[bi + w2 * 16] = true;
                    else nz = 1;
                }
                if (nz != 0)
                {
                    nz = 0;
                    for (int w2 = 0; w2 < sce.GroupLen[w]; w2++)
                    {
                        ref readonly PsyBand b = ref psy[bi + w2 * 16];
                        if (b.Energy <= b.Threshold * zeroscale || b.Threshold == 0.0f) continue;
                        uplim += b.Threshold;
                        energy += b.Energy;
                        spread += b.Spread;
                        nz++;
                    }
                }
                _uplims[bi] = uplim;
                _energies[bi] = energy;
                _nzs[bi] = nz;
                sce.Zeroes[bi] = nz == 0;
                allz |= nz != 0;
                if (nz != 0 && sce.CanPns[bi])
                {
                    float r = _spreadThr[bi] = energy * nz / (uplim * spread);
                    (minSpreadThr, maxSpreadThr) = minSpreadThr < 0 ? (r, r) : (Min(minSpreadThr, r), Max(maxSpreadThr, r));
                }
            }
        }

        int minscaler = 65535;
        for (int w = 0; w < nw; w += sce.GroupLen[w])
            for (int g = 0; g < numSwb; g++)
            {
                int bi = w * 16 + g;
                if (sce.Zeroes[bi])
                {
                    sce.SfIdx[bi] = ScaleOnePos;
                    continue;
                }
                sce.SfIdx[bi] = Math.Clamp((int)(ScaleOnePos + 1.75 * MathF.Log2(Max(0.00125f, _uplims[bi]) / sce.SwbSizes[g]) + sfoffs), 60, ScaleMaxPos);
                minscaler = Math.Min(minscaler, sce.SfIdx[bi]);
            }
        minscaler = Math.Clamp(minscaler, ScaleOnePos - ScaleDiv512, ScaleMaxPos - ScaleDiv512);
        for (int w = 0; w < nw; w += sce.GroupLen[w])
            for (int bi = w * 16; bi < w * 16 + numSwb; bi++)
                if (!sce.Zeroes[bi]) sce.SfIdx[bi] = Math.Clamp(sce.SfIdx[bi], minscaler, minscaler + ScaleMaxDiff - 1);
        if (!allz) return;
        EncQuant.AbsPow34(s.Scoefs, sce.Coeffs);
        s.Quant.ResetCache();
        FindMaxima();
        _minSf.AsSpan().Clear();
        for (int w = 0; w < nw; w += sce.GroupLen[w])
            for (int g = 0; g < numSwb; g++)
                if (_maxvals[w * 16 + g] > 0)
                {
                    int sf = CoefToMinSf(_maxvals[w * 16 + g]);
                    for (int w2 = 0; w2 < sce.GroupLen[w]; w2++) _minSf[(w + w2) * 16 + g] = sf;
                }
        ScaleLimits(rdlambda, cutoff);
        _maxSf.AsSpan().Fill(ScaleMaxPos);

        bool fflag;
        do
        {
            fflag = Iterate(its, maxits, destbits, toomany, toofew, minSpreadThr, maxSpreadThr, pnsStart);
            its++;
        }
        while (fflag && its < maxits);

        Span<byte> next = stackalloc byte[128];
        sce.InitNextBand(next);
        int prev = -1;
        for (int w = 0; w < nw; w += sce.GroupLen[w])
            for (int bi = w * 16; bi < w * 16 + numSwb; bi++)
            {
                if (sce.Zeroes[bi]) sce.BandType[bi] = 0;
                else
                {
                    sce.BandType[bi] = (byte)FindMinBook(_maxvals[bi], sce.SfIdx[bi]);
                    if (sce.BandType[bi] == 0)
                    {
                        if (sce.CanRemoveBand(next, prev, bi)) sce.Zeroes[bi] = true;
                        else sce.BandType[bi] = 1;
                    }
                }
                if (sce.Zeroes[bi]) continue;
                if (prev == -1 && sce.Zeroes[0]) sce.SfIdx[0] = sce.SfIdx[bi];
                prev = sce.SfIdx[bi];
            }
    }

    /// <summary>Relaxes the distortion limits of noisy bands and tightens those of tonal ones.</summary>
    private void ScaleLimits(float rdlambda, int cutoff)
    {
        var sce = _sce;
        _uplims.CopyTo(_euplims, 0);
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
        {
            float factor = sce.NumWindows > 1 ? 8.0f / sce.GroupLen[w] : 1.0f;
            for (int g = 0; g < sce.NumSwb; g++)
            {
                if (_nzs[g] <= 0) continue; // the index without the window is that of the C code, as is swb_sizes[w] below
                int bi = w * 16 + g, start = w * 128 + sce.SwbOffset[g], gl = sce.GroupLen[w], size = sce.SwbSizes[g], div = _nzs[g] * sce.SwbSizes[w];
                float cleanup = Clip(start / (cutoff * 0.75f), 1.0f, 2.0f);
                cleanup *= cleanup;
                ReadOnlySpan<float> x = sce.Coeffs.AsSpan(start);
                float r = Limit(FormFactor(gl, size, _uplims[bi] / div, x, 1.5f * cleanup) * factor);
                _uplims[bi] *= Clip(rdlambda * r, 0.03125f, 1.0f) * gl;
                r = Limit(FormFactor(gl, size, _uplims[bi] / div, x, 2.0f) * factor);
                _euplims[bi] *= Clip(rdlambda * r * gl, 0.5f, 1.0f);
            }
        }
    }

    private float Limit(float r)
    {
        if (!s.Cfg.QScale) r = MathF.Sqrt(r);
        return Max(0.015625f, Min(1.0f, r));
    }

    /// <summary>One round of the outer loop; returns whether anything changed.</summary>
    private bool Iterate(int its, int maxits, int destbits, int toomany, int toofew, float minSpreadThr, float maxSpreadThr, int pnsStart)
    {
        var sce = _sce;
        int nw = sce.NumWindows, numSwb = sce.NumSwb, qstep = its != 0 ? 1 : 32, tbits;
        Span<int> sfs = sce.SfIdx;
        bool recompute;
        do
        {
            bool changed = false;
            tbits = Measure(true);
            recompute = false;
            if (tbits > toomany)
            {
                recompute = true;
                for (int i = 0; i < 128; i++)
                    if (sfs[i] < ScaleMaxPos - ScaleDiv512)
                    {
                        int sf = Math.Min(tbits > 5800 ? ScaleMaxPos : _maxSf[i], sfs[i] + qstep);
                        changed |= sf != sfs[i];
                        sfs[i] = sf;
                    }
            }
            else if (tbits < toofew)
            {
                recompute = true;
                for (int i = 0; i < 128; i++)
                    if (sfs[i] > ScaleOnePos)
                    {
                        int sf = Math.Max(Math.Max(_minSf[i], ScaleOnePos), sfs[i] - qstep);
                        changed |= sf != sfs[i];
                        sfs[i] = sf;
                    }
            }
            qstep >>= 1;
            if (qstep == 0 && tbits > toomany && sfs[0] < 217 && changed) qstep = 1;
        }
        while (qstep != 0);

        bool overdist = true, fflag = tbits < toofew;
        for (int i = 0; i < 2 && (overdist || recompute); i++)
        {
            if (recompute) tbits = Measure(true);
            if (i == 0 && s.Cfg.Pns && its > maxits / 2 && tbits > toofew)
            {
                float factor = 1.0f + (maxits - its) * 16.0f / maxits;
                overdist = recompute = false;
                for (int w = 0; w < nw; w += sce.GroupLen[w])
                    for (int bi = w * 16; bi < w * 16 + numSwb; bi++)
                        overdist |= !sce.Zeroes[bi] && sfs[bi] > ScaleOnePos && _dists[bi] > _uplims[bi] * factor;
                if (overdist && ZeroForNoise(its, maxits, tbits, toomany, toofew, minSpreadThr, maxSpreadThr, pnsStart, factor)) recompute = fflag = true;
            }
        }
        return Improve(its, maxits, tbits, destbits, toofew) | Reclamp(fflag) | fflag;
    }

    /// <summary>Trades over-distorted noisy bands for zeroes that noise substitution can fill.</summary>
    private bool ZeroForNoise(int its, int maxits, int tbits, int toomany, int toofew, float minThr, float maxThr, int pnsStart, float factor)
    {
        var sce = _sce;
        int nw = sce.NumWindows, zeroable = 0, zeroed = 0;
        float minspread = maxThr, maxspread = minThr;
        for (int w = 0; w < nw; w += sce.GroupLen[w])
            for (int g = 0; g < sce.NumSwb; g++)
            {
                int bi = w * 16 + g;
                if (sce.SwbOffset[g] < pnsStart || sce.Zeroes[bi] || !sce.CanPns[bi]) continue;
                minspread = Min(minspread, _spreadThr[bi]);
                maxspread = Max(maxspread, _spreadThr[bi]);
                zeroable++;
            }
        float zspread = (maxspread - minspread) * 0.0125f + minspread;
        zspread = Min(Min(minThr * 8.0f, zspread), ((toomany - tbits) * minThr + (tbits - toofew) * maxThr) / (toomany - toofew + 1));
        int maxzeroed = Math.Min(zeroable, Math.Max(1, (zeroable * its + maxits - 1) / (2 * maxits)));
        for (int loop = 0; loop < 2; loop++)
        {
            float over = loop != 0 ? 1.0f : factor;
            int minSf = loop != 0 ? ScaleOnePos - ScaleDiv512 : ScaleOnePos;
            for (int g = sce.NumSwb - 1; g > 0 && zeroed < maxzeroed; g--)
            {
                if (sce.SwbOffset[g] < pnsStart) continue;
                for (int w = 0; w < nw; w += sce.GroupLen[w])
                {
                    int bi = w * 16 + g;
                    if (sce.Zeroes[bi] || !sce.CanPns[bi] || !(_spreadThr[bi] <= zspread) || sce.SfIdx[bi] <= minSf) continue;
                    if (!(_dists[bi] > over * _uplims[bi]))
                    {
                        int cb = FindMinBook(_maxvals[bi], sce.SfIdx[bi]);
                        if (cb > 1 || (cb == 1 && !(_dists[bi] > Min(_uplims[bi], _euplims[bi])))) continue;
                    }
                    sce.Zeroes[bi] = true;
                    sce.BandType[bi] = 0;
                    zeroed++;
                }
            }
        }
        return zeroed != 0;
    }

    private bool OnTarget(int bi, float limit) => _dists[bi] < limit && MathF.Abs(_qenergies[bi] - _energies[bi]) < _euplims[bi];

    /// <summary>Amplifies the distorted bands and saves bits in those with room to spare.</summary>
    private bool Improve(int its, int maxits, int tbits, int destbits, int toofew)
    {
        var sce = _sce;
        Span<int> sfs = sce.SfIdx;
        int prev = -1, depth = its > maxits / 2 ? its > maxits * 2 / 3 ? 1 : 3 : 10;
        bool fflag = false;
        float uplmax = its / (maxits * 0.25f) + 1.0f;
        uplmax *= tbits > destbits ? Min(2.0f, tbits / (float)Math.Max(1, destbits)) : 1.0f;
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int g = 0; g < sce.NumSwb; g++)
            {
                int bi = w * 16 + g, prevsc = sfs[bi], start = w * 128 + sce.SwbOffset[g];
                if (sce.Zeroes[bi]) continue;
                if (prev < 0) prev = sfs[0];
                int lo = Math.Max(0, prev - ScaleMaxDiff), hi = Math.Min(ScaleMaxPos - ScaleDiv512, prev + ScaleMaxDiff);
                float maxval = _maxvals[bi];
                if ((FindMinBook(maxval, sfs[bi]) == 0 || _dists[bi] > _uplims[bi]) && sfs[bi] > Math.Max(lo, _minSf[bi]))
                {
                    for (int i = 0; i < depth + 2 && sfs[bi] > lo; i++)
                    {
                        int mb = FindMinBook(maxval, sfs[bi] - 1), cb = FindMinBook(maxval, sfs[bi]);
                        if (cb == 0) _maxSf[bi] = Math.Min(sfs[bi] - 1, _maxSf[bi]);
                        else if (i >= depth && _dists[bi] < _euplims[bi]) break;
                        if (g == 0 && sce.NumWindows > 1 && _dists[bi] >= _euplims[bi]) _maxSf[bi] = Math.Min(sfs[bi], _maxSf[bi]);
                        float dist = BandCost(w, g, start, sfs[bi] - 1, cb, out int bits, out _qenergies[bi]);
                        sfs[bi]--;
                        _dists[bi] = dist - bits;
                        if (mb != 0 && (sfs[bi] < lo || OnTarget(bi, Min(uplmax * _uplims[bi], _euplims[bi])))) break;
                    }
                }
                else if (tbits > toofew && sfs[bi] < Math.Min(hi, _maxSf[bi]) && OnTarget(bi, Min(_euplims[bi], _uplims[bi])))
                {
                    for (int i = 0; i < depth && sfs[bi] < hi; i++)
                    {
                        int cb = FindMinBook(maxval, sfs[bi] + 1);
                        if (cb <= 0)
                        {
                            _maxSf[bi] = Math.Min(sfs[bi], _maxSf[bi]);
                            break;
                        }
                        float dist = BandCost(w, g, start, sfs[bi] + 1, cb, out int bits, out float energy);
                        dist -= bits;
                        if (!(dist < Min(_euplims[bi], _uplims[bi]))) break;
                        sfs[bi]++;
                        _dists[bi] = dist;
                        _qenergies[bi] = energy;
                    }
                }
                prev = sfs[bi] = Math.Clamp(sfs[bi], lo, hi);
                fflag |= sfs[bi] != prevsc;
                sce.BandType[bi] = (byte)FindMinBook(maxval, sfs[bi]);
            }
        return fflag;
    }

    private bool Reclamp(bool fflag)
    {
        var sce = _sce;
        int prev = -1;
        for (int w = 0; w < sce.NumWindows; w += sce.GroupLen[w])
            for (int bi = w * 16; bi < w * 16 + sce.NumSwb; bi++)
            {
                if (sce.Zeroes[bi]) continue;
                int sf = sce.SfIdx[bi];
                if (prev < 0) prev = sf;
                prev = sce.SfIdx[bi] = Math.Clamp(sf, prev - ScaleMaxDiff, prev + ScaleMaxDiff);
                sce.BandType[bi] = (byte)FindMinBook(_maxvals[bi], prev);
                fflag |= sf != prev;
            }
        return fflag;
    }

    /// <summary>search_for_quantizers_fast</summary>
    public void SearchFast(EncChannel sce, float lambda)
    {
        _sce = sce;
        int nw = sce.NumWindows, numSwb = sce.NumSwb, its = 0;
        int destbits = Math.Min((int)(s.Cfg.BitRate * 1024.0 / s.Cfg.SampleRate / s.Cfg.Channels * (lambda / 120.0f)), 5800);
        Span<PsyBand> psy = s.Psy.Bands[s.CurChannel];
        Span<int> sfs = sce.SfIdx;
        bool allz = false, fflag;
        float minthr = float.PositiveInfinity;
        _dists.AsSpan().Clear();
        _uplims.AsSpan().Clear();
        for (int w = 0; w < nw; w += sce.GroupLen[w])
            for (int bi = w * 16; bi < w * 16 + numSwb; bi++)
            {
                bool nz = false;
                float uplim = 0;
                for (int w2 = 0; w2 < sce.GroupLen[w]; w2++)
                {
                    ref readonly PsyBand b = ref psy[bi + w2 * 16];
                    uplim += b.Threshold;
                    if (b.Energy <= b.Threshold || b.Threshold == 0.0f) sce.Zeroes[bi + w2 * 16] = true;
                    else nz = true;
                }
                _uplims[bi] = uplim * 512;
                sce.BandType[bi] = 0;
                sce.Zeroes[bi] = !nz;
                if (nz) minthr = Min(minthr, uplim);
                allz |= nz;
            }
        for (int w = 0; w < nw; w += sce.GroupLen[w])
            for (int bi = w * 16; bi < w * 16 + numSwb; bi++)
                sfs[bi] = sce.Zeroes[bi] ? ScaleOnePos : (int)(ScaleOnePos + Min(MathF.Log2(_uplims[bi] / minthr) * 4, 59));
        if (!allz) return;
        EncQuant.AbsPow34(s.Scoefs, sce.Coeffs);
        s.Quant.ResetCache();
        FindMaxima();
        do
        {
            int minscaler = sfs[0], qstep = its != 0 ? 1 : 32;
            do
            {
                for (int w = 0; w < nw; w += sce.GroupLen[w])
                    for (int bi = w * 16; bi < w * 16 + numSwb; bi++)
                        if (!sce.Zeroes[bi] && sfs[bi] < 218) minscaler = Math.Min(minscaler, sfs[bi]);
                int tbits = Measure(false);
                if (tbits > destbits)
                {
                    foreach (ref int sf in sfs)
                        if (sf < 218 - qstep) sf += qstep;
                }
                else
                    foreach (ref int sf in sfs)
                        if (sf > 60 - qstep) sf -= qstep;
                qstep >>= 1;
                if (qstep == 0 && tbits > destbits * 1.02 && sfs[0] < 217) qstep = 1;
            }
            while (qstep != 0);
            fflag = false;
            minscaler = Math.Clamp(minscaler, 60, 255 - ScaleMaxDiff);
            for (int w = 0; w < nw; w += sce.GroupLen[w])
                for (int bi = w * 16; bi < w * 16 + numSwb; bi++)
                {
                    int prevsc = sfs[bi];
                    if (_dists[bi] > _uplims[bi] && sfs[bi] > 60) sfs[bi] -= FindMinBook(_maxvals[bi], sfs[bi] - 1) != 0 ? 1 : 2;
                    sfs[bi] = Math.Min(Math.Clamp(sfs[bi], minscaler, minscaler + ScaleMaxDiff), 219);
                    fflag |= sfs[bi] != prevsc;
                    sce.BandType[bi] = (byte)FindMinBook(_maxvals[bi], sfs[bi]);
                }
            its++;
        }
        while (fflag && its < 10);
    }
}
