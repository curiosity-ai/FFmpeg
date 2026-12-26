// Port of libavcodec/aacpsy.c and psymodel.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;
using static SharpFF.Codec.Aac.EncMath;

namespace SharpFF.Codec.Aac;

/// <summary>The 3GPP TS 26.403 inspired psychoacoustic model with the LAME based window decision.</summary>
internal sealed class EncPsy
{
    private const float SnrMinus1dB = 7.9432821e-1f, SnrMinus25dB = 3.1622776e-3f;
    private const float C1 = 3.0f, C2 = 1.3219281f, C3 = 0.55935729f;
    private const int AhNone = 0, AhInactive = 1, AhActive = 2;
    private const int NumBlocks = 8, SubBlocks = 2, Subs = NumBlocks * SubBlocks, FirLen = 21, Hist = 32;
    private const int PeGap = 12, NovBack = 30, GapBack = 24, GrpMax = 4;
    private const int AthAdd = 4;

    private struct Band
    {
        public float Energy, Thr, ThrQuiet, NzLines, ActiveLines, Pe, PeConst, NormFac;
        public int AvoidHoles;
    }

    private sealed class Channel
    {
        public readonly Band[] Bands = new Band[128], RcPrev = new Band[128];
        /// <summary>The members of the previous frame's bands that are read: thr_quiet and thr.</summary>
        public readonly Band[] Prev = new Band[128];
        public int NextGrouping;
        public WindowSequence NextWindow;
        public float AttackThreshold;
        public readonly float[] PrevEnergySubshort = new float[Subs], NextWinLevel = new float[NumBlocks];
        public readonly float[] DifHist = new float[Hist], HpHist = new float[Hist], RawHist = new float[Hist];
        public float GapWall, GapWallHp;
        public int PrevAttack, FramesSinceShort;
        public bool NextAttack0Zero;
        public long RcFrameNum = -1;
    }

    private struct Coeffs
    {
        public float Ath, Barks, SpreadLow0, SpreadLow1, SpreadHi0, SpreadHi1, MinSnr;
    }

    private readonly EncConfig _cfg;
    private readonly bool _unboundedPe;
    private readonly int _chanBitrate, _frameBits, _bandwidth;
    private int _fillLevel;
    private float _peMin, _peMax, _pePrevious;
    private readonly Coeffs[][] _coef = [new Coeffs[64], new Coeffs[64]];
    private readonly Channel[] _ch;
    private long _rcFrameNum = -1;
    private int _rcFirstCh, _rcFillLevel;
    private float _rcPeMin, _rcPeMax, _rcPePrevious;
    private readonly float[] _hp = new float[1024];

    /// <summary>Scale factor band sizes for long and short windows.</summary>
    public readonly byte[][] BandSizes;
    /// <summary>FFPsyChannel.psy_bands per channel.</summary>
    public readonly PsyBand[][] Bands;
    public int ReservoirSize, ReservoirBits, ReservoirAlloc;
    /// <summary>Fraction of joint-tool candidate bands per pair (0 = unseeded) and the derived decoupling state.</summary>
    public readonly float[] PairJoint = new float[16];
    public readonly bool[] PairDecoupled = new bool[16];

    public EncPsy(EncConfig cfg, int rateIndex)
    {
        _cfg = cfg;
        _unboundedPe = (cfg.QScale || cfg.Rc == 1) && cfg.Coder == AacCoder.Nmr;
        BandSizes = [AacEncTables.SwbSize1024[rateIndex], AacEncTables.SwbSize128[rateIndex]];
        Bands = new PsyBand[cfg.Channels][];
        _ch = new Channel[cfg.Channels];
        for (int i = 0; i < _ch.Length; i++) (_ch[i], Bands[i]) = (new(), new PsyBand[128]);

        int chanBitrate = (int)(cfg.BitRate / (cfg.QScale ? 2.0f : cfg.Channels));
        int bandwidth = _bandwidth = cfg.Bandwidth;
        float numBark = Bark(bandwidth);
        if (bandwidth <= 0) throw SharpFFException.InvalidArgument("invalid AAC cutoff");
        if (cfg.QScale) chanBitrate = (int)(chanBitrate / 120.0 * cfg.Quality);
        _chanBitrate = chanBitrate;
        _frameBits = Math.Min(2560, chanBitrate * 1024 / cfg.SampleRate);
        _peMin = 8.0f * 1024 * bandwidth / (cfg.SampleRate * 2.0f);
        _peMax = 12.0f * 1024 * bandwidth / (cfg.SampleRate * 2.0f);
        ReservoirSize = 6144 - _frameBits;
        ReservoirSize -= ReservoirSize % 8;
        _fillLevel = ReservoirSize;
        float minath = Ath((float)(3410 - 0.733 * AthAdd), AthAdd);
        for (int j = 0; j < 2; j++)
        {
            Span<Coeffs> coeffs = _coef[j];
            ReadOnlySpan<byte> sizes = BandSizes[j];
            float lineToFreq = cfg.SampleRate / (j != 0 ? 256.0f : 2048.0f);
            float avgChanBits = chanBitrate * (j != 0 ? 128.0f : 1024.0f) / cfg.SampleRate;
            float barkPe = 0.024f * (avgChanBits * 1.18f) / numBark;
            float enSpreadLow = j != 0 ? 2.0f : 3.0f;
            float enSpreadHi = j != 0 || chanBitrate <= 22.0f ? 1.5f : 2.0f;
            int i = 0;
            float prev = 0;
            for (int g = 0; g < sizes.Length; g++)
            {
                i += sizes[g];
                float bark = Bark((i - 1) * lineToFreq);
                coeffs[g].Barks = (float)((bark + prev) / 2.0);
                prev = bark;
            }
            for (int g = 0; g < sizes.Length - 1; g++)
            {
                float barkWidth = coeffs[g + 1].Barks - coeffs[0].Barks;
                coeffs[g].SpreadLow0 = (float)Exp10(-barkWidth * 3.0f);
                coeffs[g].SpreadHi0 = (float)Exp10(-barkWidth * 1.5f);
                coeffs[g].SpreadLow1 = (float)Exp10(-barkWidth * enSpreadLow);
                coeffs[g].SpreadHi1 = (float)Exp10(-barkWidth * enSpreadHi);
                float peMin = barkPe * barkWidth;
                float minsnr = (float)(Math.Pow(2, peMin / sizes[g]) - 1.5f);
                coeffs[g].MinSnr = Clip(1.0f / minsnr, SnrMinus25dB, SnrMinus1dB);
            }
            int start = 0;
            for (int g = 0; g < sizes.Length; g++)
            {
                float minscale = Ath(start * lineToFreq, AthAdd);
                for (i = 1; i < sizes[g]; i++) minscale = Min(minscale, Ath((start + i) * lineToFreq, AthAdd));
                coeffs[g].Ath = minscale - minath;
                start += sizes[g];
            }
        }
        foreach (var ch in _ch)
        {
            // every entry of the quality map is 4.2
            ch.AttackThreshold = cfg.QScale || _unboundedPe ? 4.2f : AttackThreshold((int)(cfg.BitRate / cfg.Channels / 1000));
            ch.PrevEnergySubshort.AsSpan().Fill(10);
            ch.HpHist.AsSpan().Fill(10);
            ch.RawHist.AsSpan().Fill(10);
            ch.DifHist.AsSpan().Fill(10);
        }
    }

    /// <summary>calc_bark</summary>
    private static float Bark(float f) => 13.3f * MathF.Atan(0.00076f * f) + 3.5f * MathF.Atan((f / 7500.0f) * (f / 7500.0f));

    private static float Ath(float f, float add)
    {
        f /= 1000.0f;
        return (float)(3.64 * Math.Pow(f, -0.8)
            - 6.8 * Math.Exp(-0.6 * (f - 3.4) * (f - 3.4))
            + 6.0 * Math.Exp(-0.15 * (f - 8.7) * (f - 8.7))
            + (0.6 + 0.04 * add) * 0.001 * f * f * f * f);
    }

    /// <summary>lame_calc_attack_threshold</summary>
    private static float AttackThreshold(int bitrate)
    {
        ReadOnlySpan<int> kbps = [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160];
        ReadOnlySpan<float> thr = [7.60f, 7.60f, 7.60f, 7.60f, 7.60f, 7.60f, 7.60f, 7.40f, 7.00f, 6.60f, 6.20f, 6.20f, 6.20f];
        int lower = 12, upper = 12;
        for (int i = 1; i < 13; i++)
            if (kbps[i] > bitrate)
            {
                (upper, lower) = (i, i - 1);
                break;
            }
        return kbps[upper] - bitrate > bitrate - kbps[lower] ? thr[lower] : thr[upper];
    }

    /// <summary>calc_bit_demand (5.6.1.2)</summary>
    private int BitDemand(float pe, int bits, int size, bool isShort)
    {
        float saveSlope = isShort ? -0.36363637f : -0.46666667f, saveAdd = isShort ? -0.75f : -0.84285712f;
        float spendSlope = isShort ? 0.81818181f : 0.66666669f, spendAdd = isShort ? -0.26111111f : -0.35f;
        float clipHigh = isShort ? 0.75f : 0.95f;
        _fillLevel = Math.Clamp(_fillLevel + _frameBits - bits, 0, size);
        float fill = Clip((float)_fillLevel / size, 0.2f, clipHigh);
        float clipped = Clip(pe, _peMin, _peMax);
        float save = (fill + saveAdd) * saveSlope, spend = (fill + spendAdd) * spendSlope;
        float factor = 1.0f - save + (spend - save) / (_peMax - _peMin) * (clipped - _peMin);
        factor = 1.0f + (factor - 1.0f) * 2.5f;
        _peMax = Max(pe, _peMax);
        float forgetful = (_peMin * 511 + Max(_peMin, pe * (pe / _peMax))) / 512;
        _peMin = Min(pe, forgetful);
        return (int)Min(_frameBits * factor, Math.Max(_frameBits + size - bits, _frameBits / 8));
    }

    private static float CalcPe(ref Band band)
    {
        band.Pe = 0;
        band.PeConst = 0;
        band.ActiveLines = 0;
        if (band.Energy > band.Thr)
        {
            float a = MathF.Log2(band.Energy);
            float pe = a - MathF.Log2(band.Thr);
            band.ActiveLines = band.NzLines;
            if (pe < C1)
            {
                pe = pe * C3 + C2;
                a = a * C3 + C2;
                band.ActiveLines *= C3;
            }
            band.Pe = pe * band.NzLines;
            band.PeConst = a * band.NzLines;
        }
        return band.Pe;
    }

    private static float CalcReduction(float a, float desiredPe, float pe, float activeLines)
    {
        if (activeLines == 0) return 0;
        float thrAvg = Exp2((a - pe) / (4.0f * activeLines));
        return Max(Exp2((a - desiredPe) / (4.0f * activeLines)) - thrAvg, 0.0f);
    }

    private static float ReducedThr(ref Band band, float minSnr, float reduction)
    {
        float thr = band.Thr;
        if (band.Energy > thr)
        {
            thr = MathF.Sqrt(thr);
            thr = MathF.Sqrt(thr) + reduction;
            thr *= thr;
            thr *= thr;
            if (thr > band.Energy * minSnr && band.AvoidHoles != AhNone)
            {
                thr = Max(band.Thr, band.Energy * minSnr);
                band.AvoidHoles = AhActive;
            }
        }
        return thr;
    }

    private static void InitialThresholds(int numWindows, ReadOnlySpan<byte> sizes, Band[] bands, ReadOnlySpan<float> coefs, int cutoff)
    {
        int start = 0;
        for (int w = 0; w < numWindows * 16; w += 16)
        {
            int wstart = 0;
            for (int g = 0; g < sizes.Length; g++)
            {
                ref Band band = ref bands[w + g];
                float form = 0, energy = 0;
                if (wstart < cutoff)
                    foreach (float c in coefs.Slice(start, sizes[g]))
                    {
                        energy += c * c;
                        form += MathF.Sqrt(MathF.Abs(c));
                    }
                float t = energy > 0 ? MathF.Sqrt(sizes[g] / energy) : 0;
                band.Energy = energy;
                band.Thr = energy * 0.001258925f;
                band.NzLines = form * MathF.Sqrt(t);
                start += sizes[g];
                wstart += sizes[g];
            }
        }
    }

    /// <summary>psy_3gpp_analyze for a group of channels.</summary>
    public void Analyze(long frameNum, int channel, EncElement el, int count, ReadOnlySpan<WindowInfo> wi)
    {
        if (frameNum != _rcFrameNum)
        {
            (_rcFrameNum, _rcFirstCh, _rcFillLevel) = (frameNum, channel, _fillLevel);
            (_rcPeMin, _rcPeMax, _rcPePrevious) = (_peMin, _peMax, _pePrevious);
        }
        else if (channel == _rcFirstCh)
        {
            _fillLevel = _rcFillLevel;
            (_peMin, _peMax, _pePrevious) = (_rcPeMin, _rcPeMax, _rcPePrevious);
        }
        for (int ch = 0; ch < count; ch++)
        {
            var pch = _ch[channel + ch];
            if (frameNum != pch.RcFrameNum)
            {
                pch.RcFrameNum = frameNum;
                pch.Prev.CopyTo(pch.RcPrev, 0);
            }
            else pch.RcPrev.CopyTo(pch.Prev, 0);
            AnalyzeChannel(channel + ch, el.Ch[ch].Coeffs, wi[ch]);
        }
    }

    private void AnalyzeChannel(int channel, ReadOnlySpan<float> coefs, in WindowInfo wi)
    {
        var pch = _ch[channel];
        bool isShort = wi.NumWindows == 8;
        int nw = wi.NumWindows * 16;
        Band[] bands = pch.Bands;
        ReadOnlySpan<byte> sizes = BandSizes[isShort ? 1 : 0];
        int numBands = sizes.Length;
        Coeffs[] coeffs = _coef[isShort ? 1 : 0];
        Span<float> spreadEn = stackalloc float[128];
        spreadEn.Clear();
        float a = 0, activeLines = 0, normFac = 0, reduction = float.NaN, deltaPe = 0;
        float pe = _chanBitrate > 32000 ? 0.0f : Max(50.0f, 100.0f - _chanBitrate * 100.0f / 32000.0f);
        Span<byte> s2l = stackalloc byte[16];
        s2l.Clear();
        bool startAfterLong = isShort && wi.PrevType == WindowSequence.LongStart;
        if (startAfterLong)
        {
            ReadOnlySpan<byte> ls = BandSizes[0], ss = BandSizes[1];
            int lacc = 0, sacc = 0, gl = 0;
            for (int gs = 0; gs < numBands && gs < 16; gs++)
            {
                int center8 = (sacc + ss[gs] / 2) * 8;
                while (gl < ls.Length - 1 && lacc + ls[gl] <= center8) lacc += ls[gl++];
                s2l[gs] = (byte)gl;
                sacc += ss[gs];
            }
        }
        float avoidHoleThr = isShort ? 0.63f : 0.5f;
        int cutoff = _bandwidth * 2048 / wi.NumWindows / _cfg.SampleRate;
        InitialThresholds(wi.NumWindows, sizes, bands, coefs, cutoff);

        for (int w = 0; w < nw; w += 16)
        {
            Span<Band> b = bands.AsSpan(w, 16 * (isShort ? 1 : 8));
            spreadEn[w] = b[0].Energy;
            for (int g = 1; g < numBands; g++)
            {
                b[g].Thr = Max(b[g].Thr, b[g - 1].Thr * coeffs[g].SpreadHi0);
                spreadEn[w + g] = Max(b[g].Energy, spreadEn[w + g - 1] * coeffs[g].SpreadHi1);
            }
            for (int g = numBands - 2; g >= 0; g--)
            {
                b[g].Thr = Max(b[g].Thr, b[g + 1].Thr * coeffs[g].SpreadLow0);
                spreadEn[w + g] = Max(spreadEn[w + g], spreadEn[w + g + 1] * coeffs[g].SpreadLow1);
            }
            for (int g = 0; g < numBands; g++)
            {
                ref Band band = ref b[g];
                band.ThrQuiet = band.Thr = Max(band.Thr, coeffs[g].Ath);
                if (!(wi.Type == WindowSequence.LongStop || (w == 0 && wi.PrevType == WindowSequence.LongStart)))
                    band.Thr = Max(0.01f * band.Thr, Min(band.Thr, 2.0f * pch.Prev[w + g].ThrQuiet));
                else if (w == 0 && startAfterLong)
                    band.Thr = Max(0.01f * band.Thr, Min(band.Thr, 2.0f * pch.Prev[s2l[Math.Min(g, 15)]].Thr / 8.0f));
                pe += CalcPe(ref band);
                a += band.PeConst;
                activeLines += band.ActiveLines;
                band.AvoidHoles = spreadEn[w + g] * avoidHoleThr > band.Energy || coeffs[g].MinSnr > 1.0f ? AhNone : AhInactive;
            }
        }

        float desiredBits, desiredPe;
        if (_unboundedPe || _cfg.QScale)
        {
            desiredPe = _unboundedPe ? pe * 120.0f / (2 * 2.5f * 120.0f) : pe * _cfg.Quality / (2 * 2.5f * 120.0f);
            desiredBits = Min(2560, desiredPe / 1.18f);
            desiredPe = desiredBits * 1.18f;
            if (!_unboundedPe && ReservoirBits > 0)
            {
                desiredBits = Min(2560, desiredPe / 1.18f);
                desiredPe = desiredBits * 1.18f;
            }
            _peMax = Max(pe, _peMax);
            _peMin = Min(pe, _peMin);
        }
        else
        {
            desiredBits = BitDemand(pe, ReservoirBits, ReservoirSize, isShort);
            desiredPe = desiredBits * 1.18f;
            if (ReservoirBits > 0) desiredPe *= Clip(_pePrevious / (ReservoirBits * 1.18f), 1.0f / 1.15f, 1.15f);
        }
        _pePrevious = desiredBits * 1.18f;
        ReservoirAlloc = (int)desiredBits;

        if (desiredPe < pe)
        {
            for (int w = 0; w < nw; w += 16)
            {
                reduction = CalcReduction(a, desiredPe, pe, activeLines);
                pe = a = activeLines = 0;
                for (int g = 0; g < numBands; g++)
                {
                    ref Band band = ref bands[w + g];
                    band.Thr = ReducedThr(ref band, coeffs[g].MinSnr, reduction);
                    pe += CalcPe(ref band);
                    a += band.PeConst;
                    activeLines += band.ActiveLines;
                }
            }
            for (int i = 0; i < 2; i++)
            {
                float peNoAh = 0;
                activeLines = a = 0;
                for (int w = 0; w < nw; w += 16)
                    for (int g = 0; g < numBands; g++)
                    {
                        ref readonly Band band = ref bands[w + g];
                        if (band.AvoidHoles == AhActive) continue;
                        peNoAh += band.Pe;
                        a += band.PeConst;
                        activeLines += band.ActiveLines;
                    }
                float desiredNoAh = Max(desiredPe - (pe - peNoAh), 0.0f);
                if (activeLines > 0) reduction = CalcReduction(a, desiredNoAh, peNoAh, activeLines);
                pe = 0;
                for (int w = 0; w < nw; w += 16)
                    for (int g = 0; g < numBands; g++)
                    {
                        ref Band band = ref bands[w + g];
                        if (activeLines > 0) band.Thr = ReducedThr(ref band, coeffs[g].MinSnr, reduction);
                        pe += CalcPe(ref band);
                        band.NormFac = band.Thr > 0 ? band.ActiveLines / band.Thr : 0;
                        normFac += band.NormFac;
                    }
                deltaPe = desiredPe - pe;
                if (MathF.Abs(deltaPe) > 0.05f * desiredPe) break;
            }
            if (pe < 1.15f * desiredPe)
            {
                normFac = normFac != 0 ? 1.0f / normFac : 0;
                for (int w = 0; w < nw; w += 16)
                    for (int g = 0; g < numBands; g++)
                    {
                        ref Band band = ref bands[w + g];
                        if (!(band.ActiveLines > 0.5f)) continue;
                        float deltaSfb = band.NormFac * normFac * deltaPe;
                        float thr = band.Thr;
                        thr *= Exp2(deltaSfb / band.ActiveLines);
                        if (thr > coeffs[g].MinSnr * band.Energy && band.AvoidHoles == AhInactive)
                            thr = Max(band.Thr, coeffs[g].MinSnr * band.Energy);
                        band.Thr = thr;
                    }
            }
            else
            {
                int g = numBands;
                while (pe > desiredPe && g-- != 0)
                    for (int w = 0; w < nw; w += 16)
                    {
                        ref Band band = ref bands[w + g];
                        if (band.AvoidHoles != AhNone && coeffs[g].MinSnr < SnrMinus1dB)
                        {
                            coeffs[g].MinSnr = SnrMinus1dB;
                            band.Thr = Max(band.Thr, band.Energy * SnrMinus1dB);
                            pe += band.ActiveLines * 1.5f - band.Pe;
                        }
                    }
            }
        }

        // signal-relative mask ceiling
        bool qmode = _unboundedPe || _cfg.QScale;
        float knee = qmode ? 0.0f : 8000.0f, lo = Exp10f(-(qmode ? 10.0f : 6.0f) / 10.0f);
        float l2f = _cfg.SampleRate / 2.0f / (wi.NumWindows == 1 ? 1024.0f : 128.0f);
        PsyBand[] psy = Bands[channel];
        for (int w = 0; w < nw; w += 16)
        {
            int start = 0;
            for (int g = 0; g < numBands; g++)
            {
                ref Band band = ref bands[w + g];
                if (start * l2f >= knee) band.Thr = Min(band.Thr, Max(coeffs[g].Ath, band.Energy * lo));
                start += sizes[g];
                ref PsyBand pb = ref psy[w + g];
                pb.Threshold = band.Thr;
                pb.Energy = band.Energy;
                pb.Spread = band.ActiveLines * 2.0f / sizes[g];
                pb.Bits = (int)(band.Pe / 1.18f);
            }
        }
        bands.CopyTo(pch.Prev, 0);
    }

    private static ReadOnlySpan<float> Fir =>
    [
        (float)(-8.65163e-18 * 2), (float)(-0.00851586 * 2), (float)(-6.74764e-18 * 2), (float)(0.0209036 * 2), (float)(-3.36639e-17 * 2),
        (float)(-0.0438162 * 2), (float)(-1.54175e-17 * 2), (float)(0.0931738 * 2), (float)(-5.52212e-17 * 2), (float)(-0.313819 * 2)
    ];

    private static void HighPass(ReadOnlySpan<float> src, Span<float> dst)
    {
        src = src[..(1024 + FirLen)];
        dst = dst[..1024];
        var scale = Vector256.Create(32768.0f);
        Vector256<float> c0 = Vector256.Create(Fir[0]), c1 = Vector256.Create(Fir[1]), c2 = Vector256.Create(Fir[2]), c3 = Vector256.Create(Fir[3]);
        Vector256<float> c4 = Vector256.Create(Fir[4]), c5 = Vector256.Create(Fir[5]), c6 = Vector256.Create(Fir[6]), c7 = Vector256.Create(Fir[7]);
        Vector256<float> c8 = Vector256.Create(Fir[8]), c9 = Vector256.Create(Fir[9]);
        for (int i = 0; i < 1024; i += 8)
        {
            ReadOnlySpan<float> s = src.Slice(i, 29);
            var s1 = Vector256.Create(s.Slice(10, 8));
            s1 += c0 * (Vector256.Create(s) + Vector256.Create(s.Slice(21)));
            var s2 = Vector256<float>.Zero + c1 * (Vector256.Create(s.Slice(1)) + Vector256.Create(s.Slice(20)));
            s1 += c2 * (Vector256.Create(s.Slice(2)) + Vector256.Create(s.Slice(19)));
            s2 += c3 * (Vector256.Create(s.Slice(3)) + Vector256.Create(s.Slice(18)));
            s1 += c4 * (Vector256.Create(s.Slice(4)) + Vector256.Create(s.Slice(17)));
            s2 += c5 * (Vector256.Create(s.Slice(5)) + Vector256.Create(s.Slice(16)));
            s1 += c6 * (Vector256.Create(s.Slice(6)) + Vector256.Create(s.Slice(15)));
            s2 += c7 * (Vector256.Create(s.Slice(7)) + Vector256.Create(s.Slice(14)));
            s1 += c8 * (Vector256.Create(s.Slice(8)) + Vector256.Create(s.Slice(13)));
            s2 += c9 * (Vector256.Create(s.Slice(9)) + Vector256.Create(s.Slice(12)));
            ((s1 + s2) * scale).CopyTo(dst.Slice(i, 8));
        }
    }

    /// <summary>The largest magnitude, at least floor; the number of samples is a multiple of 8.</summary>
    public static float PeakAbs(ReadOnlySpan<float> s, float floor)
    {
        var m = Vector256.Create(floor);
        for (; s.Length >= 8; s = s[8..])
        {
            var v = Vector256.Abs(Vector256.Create(s));
            m = Vector256.ConditionalSelect(Vector256.GreaterThan(v, m), v, m);
        }
        float r = m[0];
        for (int i = 1; i < 8; i++) r = Max(r, m[i]);
        return r;
    }

    /// <summary>The detection half of the window decision (psy_lame_detect); returns uselongblock. la holds 1024 samples from index 11 back.</summary>
    private bool Detect(Channel pch, ReadOnlySpan<float> buf, int laPos, WindowSequence prevType, Span<int> attacks)
    {
        attacks.Clear();
        if (laPos < 0) return prevType != WindowSequence.EightShort;
        ReadOnlySpan<float> la = buf.Slice(laPos, 1024);
        const int All = (NumBlocks + 1) * SubBlocks;
        Span<float> intensity = stackalloc float[All], energySub = stackalloc float[All], energyShort = stackalloc float[NumBlocks + 1];
        energyShort.Clear();
        int attSum = 0;
        Span<float> hp = _hp;
        HighPass(buf.Slice(laPos + 128 / 4 - FirLen), hp);

        for (int i = 0; i < SubBlocks; i++)
        {
            energySub[i] = pch.PrevEnergySubshort[i + (NumBlocks - 1) * SubBlocks];
            intensity[i] = energySub[i] / pch.PrevEnergySubshort[i + (NumBlocks - 1) * SubBlocks - 2];
            energyShort[0] += energySub[i];
        }
        for (int i = 0; i < Subs; i++)
        {
            float p = PeakAbs(hp.Slice(i * 64, 64), 1.0f);
            pch.PrevEnergySubshort[i] = energySub[i + SubBlocks] = p;
            energyShort[1 + i / SubBlocks] += p;
            float e = energySub[i];
            if (p > e) p /= e;
            else if (e > p * 10.0f) p = e / (p * 10.0f);
            else p = 0;
            intensity[i + SubBlocks] = p;
        }
        energyShort[1..].CopyTo(pch.NextWinLevel);

        Span<float> env = stackalloc float[Hist + Subs], denv = stackalloc float[Hist + Subs], renv = stackalloc float[Hist + Subs];
        pch.DifHist.CopyTo(denv);
        for (int i = 0; i < Subs; i++)
        {
            ReadOnlySpan<float> l = la.Slice(i * 64, 64);
            float p = 0;
            for (int j = 1; j < l.Length; j++) p = Max(p, MathF.Abs(l[j] - l[j - 1]));
            denv[Hist + i] = Max(p * 32768.0f, 1.0f);
        }
        denv.Slice(Subs, Hist).CopyTo(pch.DifHist);
        pch.HpHist.CopyTo(env);
        energySub.Slice(SubBlocks, Subs).CopyTo(env[Hist..]);
        float framePeak = 1.0f;
        for (int i = SubBlocks; i < All; i++) framePeak = Max(framePeak, energySub[i]);
        for (int i = 0; i < All; i++)
        {
            if (attacks[i / SubBlocks] != 0) continue;
            float thr = pch.AttackThreshold;
            if (i >= SubBlocks && pch.FramesSinceShort >= PeGap && energySub[i - SubBlocks] < 0.4f * framePeak) thr *= 0.45f;
            if (!(intensity[i] > thr)) continue;
            if (i >= SubBlocks)
            {
                int pos = Hist + i - SubBlocks;
                float nearmax = 1.0f, deepmax = 1.0f, dmax = 1.0f, premin = 1e30f;
                for (int k = 3; k <= 8; k++) nearmax = Max(nearmax, env[pos - k]);
                for (int k = 3; k <= NovBack; k++) deepmax = Max(deepmax, env[pos - k]);
                if (energySub[i] < 1.25f * nearmax || (energySub[i] < 1.25f * deepmax && pch.FramesSinceShort >= PeGap)) continue;
                for (int k = 1; k <= NovBack; k++) dmax = Max(dmax, denv[pos - k]);
                for (int k = 1; k <= 4; k++) premin = Min(premin, env[pos - k]);
                if (denv[pos] < 4.0f * dmax && denv[pos] < 2000.0f && premin * 8.0f > energySub[i]) continue;
            }
            attacks[i / SubBlocks] = i % SubBlocks + 1;
        }

        for (int i = 1; i < NumBlocks + 1; i++)
        {
            float u = energyShort[i - 1], v = energyShort[i];
            if (Max(u, v) < 40000 && u < 2.3f * v && v < 2.3f * u)
            {
                if (i == 1 && attacks[0] < attacks[i]) attacks[0] = 0;
                attacks[i] = 0;
            }
            attSum += attacks[i];
        }

        // gap-onset detection on the broadband and on the high-passed envelope (env still holds the latter)
        pch.RawHist.CopyTo(renv);
        for (int i = 0; i < Subs; i++) renv[Hist + i] = Max(PeakAbs(la.Slice(i * 64, 64), 0.0f) * 32768.0f, 1.0f);
        for (int e = 0; e < 2; e++)
        {
            ReadOnlySpan<float> ev = e == 0 ? renv : env;
            float wall = e == 0 ? pch.GapWall : pch.GapWallHp;
            for (int i = 0; i < Subs; i++)
            {
                int b = (i + SubBlocks) / SubBlocks, pos = Hist + i, run = 0, k0 = 0;
                float cand = ev[pos], quiet = wall / 6.0f;
                for (int k = 3; k <= 8; k++)
                    if (ev[pos - k] < quiet)
                    {
                        k0 = k;
                        break;
                    }
                if (k0 != 0)
                    for (int k = k0; k <= GapBack && ev[pos - k] < quiet; k++) run++;
                if (e == 1 && run < 4)
                {
                    float dmax = 1.0f;
                    for (int k = 3; k <= GapBack; k++) dmax = Max(dmax, ev[pos - k]);
                    if (cand > 4.0f * dmax) run = 4;
                }
                if (attacks[b] == 0 && run >= 4 && cand > 0.4f * wall && cand > 4000.0f)
                {
                    attacks[b] = (i + SubBlocks) % SubBlocks + 1;
                    attSum += attacks[b];
                }
                wall = Max(wall * 0.996f, cand);
            }
            if (e == 0) pch.GapWall = wall; else pch.GapWallHp = wall;
        }
        renv.Slice(Subs, Hist).CopyTo(pch.RawHist);
        env.Slice(Subs, Hist).CopyTo(pch.HpHist);

        if (pch.NextAttack0Zero) attacks[0] = 0;
        pch.NextAttack0Zero = attacks[NumBlocks] == 0;
        if (attacks[0] <= pch.PrevAttack) attacks[0] = 0;
        attSum += attacks[0];
        if (pch.PrevAttack != SubBlocks && attSum == 0) return true;
        for (int i = 1; i < NumBlocks + 1; i++)
            if (attacks[i] != 0 && attacks[i - 1] != 0) attacks[i] = 0;
        return false;
    }

    /// <summary>The decision half: the block type state machine and the grouping (psy_lame_apply).</summary>
    private static WindowInfo Apply(Channel pch, bool useLong, ReadOnlySpan<int> attacks, WindowSequence prevType, bool haveLa)
    {
        WindowInfo wi = default;
        if (haveLa) pch.FramesSinceShort = useLong ? pch.FramesSinceShort + 1 : 0;
        // lame_apply_block_type
        var type = WindowSequence.OnlyLong;
        if (useLong)
        {
            if (pch.NextWindow == WindowSequence.EightShort) type = WindowSequence.LongStop;
        }
        else
        {
            type = WindowSequence.EightShort;
            if (pch.NextWindow == WindowSequence.OnlyLong) pch.NextWindow = WindowSequence.LongStart;
            if (pch.NextWindow == WindowSequence.LongStop) pch.NextWindow = WindowSequence.EightShort;
        }
        (wi.Type, wi.PrevType) = (pch.NextWindow, prevType);
        pch.NextWindow = type;

        if (wi.Type != WindowSequence.EightShort)
        {
            wi.NumWindows = 1;
            wi.Grouping[0] = 1;
            wi.Kbd = wi.Type != WindowSequence.LongStart;
        }
        else
        {
            wi.NumWindows = 8;
            for (int i = 0, last = 0; i < 8; i++)
            {
                if ((pch.NextGrouping >> i & 1) == 0) last = i;
                wi.Grouping[last]++;
            }
        }
        // energy-homogeneous grouping of the next frame
        int bits = 0, glen = 1;
        ReadOnlySpan<float> level = pch.NextWinLevel;
        for (int i = 1; i < NumBlocks; i++)
        {
            float a = level[i], b = level[i - 1];
            float hi = Max(a, b), lo = Max(Min(a, b), 1.0f);
            if (hi <= lo * 2.5f && glen < GrpMax)
            {
                bits |= 1 << i;
                glen++;
            }
            else glen = 1;
        }
        pch.NextGrouping = bits;
        pch.PrevAttack = attacks[NumBlocks - 1];
        return wi;
    }

    /// <summary>psy_lame_window. The lookahead starts at laPos of samples, or there is none (negative laPos).</summary>
    public WindowInfo Window(ReadOnlySpan<float> samples, int laPos, int channel, WindowSequence prevType)
    {
        Span<int> attacks = stackalloc int[NumBlocks + 1];
        bool useLong = Detect(_ch[channel], samples, laPos, prevType, attacks);
        return Apply(_ch[channel], useLong, attacks, prevType, laPos >= 0);
    }

    /// <summary>psy_lame_window_pair</summary>
    public void WindowPair(ReadOnlySpan<float> samples0, ReadOnlySpan<float> samples1, int laPos, int channel, EncElement el, Span<WindowInfo> wi)
    {
        Channel p0 = _ch[channel], p1 = _ch[channel + 1];
        WindowSequence t0 = el.Ch[0].Window, t1 = el.Ch[1].Window;
        Span<int> att0 = stackalloc int[NumBlocks + 1], att1 = stackalloc int[NumBlocks + 1];
        bool u0 = Detect(p0, samples0, laPos, t0, att0), u1 = Detect(p1, samples1, laPos, t1, att1), la = laPos >= 0;
        if (PairDecoupled[channel >> 1 & 15])
        {
            wi[0] = Apply(p0, u0, att0, t0, la);
            wi[1] = Apply(p1, u1, att1, t1, la);
            return;
        }
        for (int i = 0; i < att0.Length; i++)
            if (att0[i] == 0) att0[i] = att1[i];
        for (int i = 0; i < NumBlocks; i++)
            p0.NextWinLevel[i] = p1.NextWinLevel[i] = Max(p0.NextWinLevel[i], p1.NextWinLevel[i]);
        wi[0] = Apply(p0, u0 && u1, att0, t0, la);
        wi[1] = Apply(p1, u0 && u1, att0, t1, la);
    }
}
