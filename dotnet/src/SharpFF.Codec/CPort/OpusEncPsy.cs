// Port of the band cost and the intensity stereo search of libavcodec/opus/enc_psy.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.CPort;

internal partial class OpusEnc
{
    /// <summary>All that the cost of coding a band depends on, apart from what is constant during the search of a frame.</summary>
    private readonly record struct BandState(uint Range, uint TotalBits, int Remaining, int Bits, bool Intensity, bool DualStereo);

    private const int CostsPerBand = 4;

    /// <summary>
    /// The search tries all bands with every start of intensity stereo, and between two of them most bands are coded in exactly the same
    /// way: their costs are remembered. The last <see cref="CostsPerBand"/> of each band.
    /// </summary>
    private readonly (BandState State, float Cost)[] _bandCosts = new (BandState, float)[21 * CostsPerBand];
    private readonly int[] _bandCostCount = new int[21];
    private readonly OpusRangeCoder _costCoder = new();
    private readonly PF32 _costBands = PF32.New(352), _costScratch = PF32.New(176), _costNorm = PF32.New(176);

    public void celt_search_for_intensity(OpusPsyContext s, CeltFrame f)
    {
        _bandCostCount.AsSpan().Clear();
        if (s.avctx.ch_layout.nb_channels < 2) return;
        int best = 20;
        float bestDist = float.MaxValue, dist = 0;
        for (int i = f.end_band; i >= 0; i--)
        {
            f.intensity_stereo = i;
            bands_dist(s, f, ref dist);
            if (bestDist > dist) (bestDist, best) = (dist, i);
        }
        f.intensity_stereo = best;
        s.avg_is_band = (s.avg_is_band + f.intensity_stereo) / 2f;
    }

    public int bands_dist(OpusPsyContext s, CeltFrame f, ref float total_dist)
    {
        int total = 0;
        var rc = _costCoder;
        ff_opus_rc_enc_init(rc);
        ff_celt_bitalloc(f, rc, 1);
        for (int band = 0; band < 21; band++) total = (int)(total + BandCost(f, rc, band, s.lambda));
        total_dist = total;
        return 0;
    }

    /// <summary>pvq_band_cost.</summary>
    private float BandCost(CeltFrame f, OpusRangeCoder rc, int band, float lambda)
    {
        uint before = opus_rc_tell_frac(rc);
        int b = 0, remaining = (int)((uint)((f.framebits << 3) - f.anticollapse_needed) - before - 1u);
        if (band <= f.coded_bands - 1)
        {
            int balance = f.remaining / Math.Min(3, f.coded_bands - band);
            b = Math.Clamp(Math.Min(remaining + 1, f.pulses[band] + balance), 0, (1 << 14) - 1);
        }
        bool dual = f.dual_stereo != 0;
        var state = new BandState(rc.range, rc.total_bits, remaining, b, !dual && band >= f.intensity_stereo, dual);
        var known = _bandCosts.AsSpan(band * CostsPerBand, CostsPerBand);
        int count = _bandCostCount[band];
        for (int i = Math.Min(count, CostsPerBand) - 1; i >= 0; i--)
            if (known[i].State == state) return known[i].Cost;

        uint seed = f.seed;
        f.remaining2 = remaining;
        // The coder only counts bits, what it has written is never read: only its state has to be restored
        var (range, value, totalBits, cur, ext, rem, waste) = (rc.range, rc.value, rc.total_bits, rc.rng_cur, rc.ext, rc.rem, rc.waste);
        var (position, bytes, cacheLen, cache) = (rc.rb.position, rc.rb.bytes, rc.rb.cachelen, rc.rb.cacheval);
        int offset = ff_celt_freq_bands[band] << f.size, size = ff_celt_freq_range[band] << f.size, fill = (1 << f.blocks) - 1;
        bool stereo = f.channels == 2;
        PF32 x = _costBands, y = stereo ? _costBands + 176 : default, x0 = f.block.V.coeffs + offset, y0 = f.block[1].coeffs + offset;
        x0.F32(size).CopyTo(x.F32(size));
        if (stereo) y0.F32(size).CopyTo(y.F32(size));
        if (dual)
        {
            pvq_encode_band(f.pvq, f, rc, band, x, default, size, b / 2, (uint)f.blocks, default, f.size, _costNorm, 0, 1f, _costScratch, fill);
            pvq_encode_band(f.pvq, f, rc, band, y, default, size, b / 2, (uint)f.blocks, default, f.size, _costNorm, 0, 1f, _costScratch, fill);
        }
        else pvq_encode_band(f.pvq, f, rc, band, x, y, size, b, (uint)f.blocks, default, f.size, _costNorm, 0, 1f, _costScratch, fill);
        float dist = MathF.Sqrt(c2cs_distance(x, x0, size)) + (stereo ? MathF.Sqrt(c2cs_distance(y, y0, size)) : 0);
        float cost = lambda * dist * ((opus_rc_tell_frac(rc) - before) / 8f);
        (rc.range, rc.value, rc.total_bits, rc.rng_cur, rc.ext, rc.rem, rc.waste) = (range, value, totalBits, cur, ext, rem, waste);
        (rc.rb.position, rc.rb.bytes, rc.rb.cachelen, rc.rb.cacheval) = (position, bytes, cacheLen, cache);
        // bands filled with noise are different each time
        if (f.seed != seed) return cost;
        known[count % CostsPerBand] = (state, cost);
        _bandCostCount[band] = count + 1;
        return cost;
    }
}
