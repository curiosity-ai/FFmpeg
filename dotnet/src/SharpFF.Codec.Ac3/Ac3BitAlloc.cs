// Port of libavcodec/ac3.c and the bit allocation of ac3dsp.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.Ac3;

/// <summary>AC3BitAllocParameters.</summary>
internal struct Ac3BitAllocParameters
{
    public int SrCode, SrShift, SlowGain, SlowDecay, FastDecay, DbPerBit, Floor, CplFastLeak, CplSlowLeak;
}

internal enum DbaMode { Reuse, New, None, Reserved }

internal static class Ac3BitAlloc
{
    public const int CriticalBands = 50;

    private static int LowComp1(int a, int b0, int b1, int c) => b0 + 256 == b1 ? c : b0 > b1 ? Math.Max(a - 64, 0) : a;

    private static int LowComp(int a, int b0, int b1, int bin) => bin < 7 ? LowComp1(a, b0, b1, 384) : bin < 20 ? LowComp1(a, b0, b1, 320) : Math.Max(a - 128, 0);

    /// <summary>ff_ac3_bit_alloc_calc_psd.</summary>
    public static void CalcPsd(ReadOnlySpan<byte> exp, int start, int end, Span<short> psd, Span<short> bandPsd)
    {
        exp = exp[..end];
        psd = psd[..end];
        for (int i = start; i < psd.Length; i++) psd[i] = (short)(3072 - (exp[i] << 7));
        int bin = Math.Max(start, Math.Min(end, 28));
        if (bin > start) psd[start..bin].CopyTo(bandPsd[start..]); // the first 28 bands have one coefficient each
        if (bin >= end) return;
        int band = Ac3Tables.BinToBand[bin];
        var logAdd = Ac3Tables.LogAdd;
        var bandStart = Ac3Tables.BandStart;
        do
        {
            int v = psd[bin++], bandEnd = Math.Min(bandStart[band + 1], end);
            for (; bin < bandEnd; bin++)
            {
                int p = psd[bin], max = Math.Max(v, p);
                v = max + logAdd[Math.Min(max - ((v + p + 1) >> 1), 255)];
            }
            bandPsd[band++] = (short)v;
        } while (end > bandStart[band]);
    }

    /// <summary>ff_ac3_bit_alloc_calc_mask; false on invalid parameters.</summary>
    public static bool CalcMask(in Ac3BitAllocParameters s, ReadOnlySpan<short> bandPsd, int start, int end, int fastGain, bool lfe,
        DbaMode dbaMode, int dbaSegments, ReadOnlySpan<byte> dbaOffsets, ReadOnlySpan<byte> dbaLengths, ReadOnlySpan<byte> dbaValues, Span<short> mask)
    {
        if (end <= 0) return false;
        Span<short> excite = stackalloc short[CriticalBands];
        bandPsd = bandPsd[..CriticalBands];
        mask = mask[..CriticalBands];
        int bandStart = Ac3Tables.BinToBand[start], bandEnd = Ac3Tables.BinToBand[end - 1] + 1, begin, fastLeak = 0, slowLeak = 0;
        if (bandStart == 0)
        {
            int low = LowComp1(0, bandPsd[0], bandPsd[1], 384);
            excite[0] = (short)(bandPsd[0] - fastGain - low);
            low = LowComp1(low, bandPsd[1], bandPsd[2], 384);
            excite[1] = (short)(bandPsd[1] - fastGain - low);
            begin = 7;
            for (int band = 2; band < 7; band++)
            {
                bool last = lfe && band == 6;
                if (!last) low = LowComp1(low, bandPsd[band], bandPsd[band + 1], 384);
                fastLeak = bandPsd[band] - fastGain;
                slowLeak = bandPsd[band] - s.SlowGain;
                excite[band] = (short)(fastLeak - low);
                if (!last && bandPsd[band] <= bandPsd[band + 1]) { begin = band + 1; break; }
            }
            int end1 = Math.Min(bandEnd, 22);
            for (int band = begin; band < end1; band++)
            {
                if (!(lfe && band == 6)) low = LowComp(low, bandPsd[band], bandPsd[band + 1], band);
                fastLeak = Math.Max(fastLeak - s.FastDecay, bandPsd[band] - fastGain);
                slowLeak = Math.Max(slowLeak - s.SlowDecay, bandPsd[band] - s.SlowGain);
                excite[band] = (short)Math.Max(fastLeak - low, slowLeak);
            }
            begin = 22;
        }
        else
        {   // coupling channel
            begin = bandStart;
            fastLeak = (s.CplFastLeak << 8) + 768;
            slowLeak = (s.CplSlowLeak << 8) + 768;
        }
        for (int band = begin; band < bandEnd; band++)
        {
            fastLeak = Math.Max(fastLeak - s.FastDecay, bandPsd[band] - fastGain);
            slowLeak = Math.Max(slowLeak - s.SlowDecay, bandPsd[band] - s.SlowGain);
            excite[band] = (short)Math.Max(fastLeak, slowLeak);
        }

        var threshold = Ac3Tables.HearingThreshold;
        for (int band = bandStart; band < bandEnd; band++)
        {
            int tmp = s.DbPerBit - bandPsd[band];
            if (tmp > 0) excite[band] += (short)(tmp >> 2);
            mask[band] = (short)Math.Max(threshold[(band >> s.SrShift) * 3 + s.SrCode], (int)excite[band]);
        }

        if (dbaMode is DbaMode.Reuse or DbaMode.New)
        {
            if (dbaSegments > 8) return false;
            int band = bandStart;
            for (int seg = 0; seg < dbaSegments; seg++)
            {
                band += dbaOffsets[seg];
                if (band >= CriticalBands || dbaLengths[seg] > CriticalBands - band) return false;
                int delta = (dbaValues[seg] >= 4 ? dbaValues[seg] - 3 : dbaValues[seg] - 4) * 128;
                for (int i = 0; i < dbaLengths[seg]; i++) mask[band++] += (short)delta;
            }
        }
        return true;
    }

    /// <summary>ac3_bit_alloc_calc_bap_c; bap must have 256 entries.</summary>
    public static void CalcBap(ReadOnlySpan<short> mask, ReadOnlySpan<short> psd, int start, int end, int snrOffset, int floor, ReadOnlySpan<byte> table, Span<byte> bap)
    {
        if (snrOffset == -960) { bap[..256].Clear(); return; }
        if (start >= end) return;
        table = table[..64];
        psd = psd[..end];
        bap = bap[..end];
        int bin = start, band = Ac3Tables.BinToBand[bin];
        var bandStart = Ac3Tables.BandStart;
        while (bin < end)
        {
            int m = (Math.Max(mask[band] - snrOffset - floor, 0) & 0x1FE0) + floor, bandEnd = Math.Min(bandStart[++band], end);
            for (; bin < bandEnd; bin++) bap[bin] = table[Math.Clamp((psd[bin] - m) >> 5, 0, 63)];
        }
    }
}
