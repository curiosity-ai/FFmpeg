// Port of the second pass of libvpx vp8/encoder/firstpass.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp8Const;
using static SharpFF.Codec.LibVpx.Vp8EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>Divides the bits among groups of pictures and pictures, by the statistics of the first pass. Floating point operations are in the order of C.</summary>
internal sealed partial class Vp8Encoder
{
    private const double MaxGfRatio = 48, MaxKfRatio = 14;

    /// <summary>struct twopass_rc.</summary>
    private struct TwoPassState
    {
        public Vp8FirstPassStats TotalStats, TotalLeftStats;
        public uint SectionIntraRating, NextIiRatio;
        public double SectionMaxQFactor, ModifiedErrorLeft, KfIntraErrMin, GfIntraErrMin, EstMaxQCorrection;
        public long BitsLeft, KfGroupBits, KfGroupErrorLeft, GfGroupBits;
        public int FramesToKey, MaxQMaxLimit, MaxQMinLimit, StaticSceneMaxGfInterval, KfBits, GfGroupErrorLeft, GfBits, AltExtraBits;
    }

    private TwoPassState _twoPass;
    /// <summary>The statistics without the last packet, and the next one to read.</summary>
    private Vp8FirstPassStats[] _stats = [];
    private int _nextStats;

    private static double Divisor(double x) => x < 0 ? x - .000001 : x + .000001;
    private static uint ToUInt(double v) => (uint)(long)v;

    private bool ReadStats(out Vp8FirstPassStats s)
    {
        if (_nextStats >= _stats.Length)
        {
            s = default;
            return false;
        }
        s = _stats[_nextStats++];
        return true;
    }

    /// <summary>calculate_modified_err.</summary>
    private double ModifiedError(in Vp8FirstPassStats s)
    {
        double average = _twoPass.TotalStats.SsimWeightedPredErr / _twoPass.TotalStats.Count;
        return average * Math.Pow(s.SsimWeightedPredErr / Divisor(average), _oxcf.TwoPassVbrBias / 100.0);
    }

    /// <summary>vp8_init_second_pass.</summary>
    private void InitSecondPass(byte[] stats)
    {
        _stats = new Vp8FirstPassStats[stats.Length / Vp8FirstPassStats.Size - 1];
        for (int i = 0; i < _stats.Length; i++) _stats[i] = Vp8FirstPassStats.Read(stats.AsSpan(i * Vp8FirstPassStats.Size));
        ref var t = ref _twoPass;
        var total = t.TotalLeftStats = t.TotalStats = Vp8FirstPassStats.Read(stats.AsSpan(_stats.Length * Vp8FirstPassStats.Size));
        double minRate = _oxcf.TargetBandwidth * (uint)_oxcf.TwoPassVbrMinSection / 100;
        NewFramerate(10000000.0 * total.Count / total.Duration);
        t.BitsLeft = (long)(total.Duration * _oxcf.TargetBandwidth / 10000000.0);
        t.BitsLeft -= (long)(total.Duration * minRate / 10000000.0);
        t.KfIntraErrMin = 300 * Mbs;
        t.GfIntraErrMin = 200 * Mbs;
        t.ModifiedErrorLeft = 0;
        foreach (ref var s in _stats.AsSpan()) t.ModifiedErrorLeft += ModifiedError(s);
    }

    /// <summary>frame_max_bits: the most a picture may have.</summary>
    private int MaxFrameBits()
    {
        double section = _oxcf.TwoPassVbrMaxSection / 100.0;
        int bits;
        if (_oxcf.RcMode == RateControlMode.Cbr)
        {
            double fullness = _bufferLevel / Divisor(_oxcf.OptimalBufferLevel);
            bits = (int)(_avPerFrameBandwidth * section);
            if (fullness < 1.0) bits = Math.Max((int)(bits * fullness), Math.Min(_avPerFrameBandwidth >> 2, bits >> 2));
        }
        else bits = ToInt(_twoPass.BitsLeft / (_twoPass.TotalStats.Count - _currentVideoFrame) * section);
        return Math.Max(bits, 0);
    }

    // --- estimates of the quantizer ---

    private static double BitCost(double prob) => prob > 0.000122 ? -Math.Log(prob) / Math.Log(2.0) : 13.0;

    /// <summary>estimate_modemvcost.</summary>
    private long ModeMvCost(in Vp8FirstPassStats s)
    {
        double inter = s.PcntInter / s.Count, motion = s.PcntMotion / s.Count, intra = 1.0 - inter;
        double zeroCost = BitCost(inter - motion), motionCost = BitCost(motion), intraCost = BitCost(intra);
        int mvCost = (int)(s.NewMvCount / s.Count) * 8 << 9;
        return mvCost + (long)((((inter - motion) * zeroCost) + (motion * motionCost) + (intra * intraCost)) * Mbs) * 512;
    }

    /// <summary>calc_correction_factor.</summary>
    private static double CorrectionFactor(double errorPerMb, double divisor, double low, double high, int q)
    {
        double power = Math.Min(low + q * 0.01, high);
        double f = Math.Pow(errorPerMb / divisor, power);
        return f < 0.05 ? 0.05 : f > 5.0 ? 5.0 : f;
    }

    private double SpeedCorrection => CompressorSpeed is not (1 or 3) ? 1.0 : _oxcf.CpuUsed <= 5 ? 1.04 + _oxcf.CpuUsed * 0.04 : 1.25;

    private int BitsPerMb16(int bandwidth) => bandwidth < 1 << 20 ? 512 * bandwidth / Mbs : 512 * (bandwidth / Mbs);

    private static ReadOnlySpan<int> InterBitsPerMb => BitsPerMb.Slice(128, 128);

    /// <summary>estimate_max_q.</summary>
    private int EstimateMaxQ(in Vp8FirstPassStats s, int bandwidth, int overhead)
    {
        ref var t = ref _twoPass;
        double errorPerMb = s.CodedError / s.Count / Mbs, speed = SpeedCorrection;
        if (bandwidth <= 0) return t.MaxQMaxLimit;
        int target = BitsPerMb16(bandwidth), q;
        if (_rollingTargetBits > 0 && _activeWorstQuality < _worstQuality)
        {
            double ratio = _rollingActualBits / (double)_rollingTargetBits, c = t.EstMaxQCorrection;
            if (ratio < 0.95) c -= 0.005;
            else if (ratio > 1.05) c += 0.005;
            t.EstMaxQCorrection = c < 0.1 ? 0.1 : c > 10.0 ? 10.0 : c;
        }
        overhead = (int)(overhead / Mbs * Math.Pow(0.98, t.MaxQMinLimit));
        for (q = t.MaxQMinLimit; q < t.MaxQMaxLimit; q++)
        {
            double factor = CorrectionFactor(errorPerMb, 150.0, 0.40, 0.90, q);
            int bits = (int)(.5 + factor * speed * t.EstMaxQCorrection * t.SectionMaxQFactor * (InterBitsPerMb[q] + overhead));
            overhead = (int)(overhead * 0.98);
            if (bits <= target) break;
        }
        if (_oxcf.RcMode == RateControlMode.Cq) q = Math.Max(q, _cqTargetQuality);
        // once much is known, the quantizer may not move far from its average
        if (_niFrames > (int)t.TotalStats.Count >> 8 && _niFrames > 150)
        {
            t.MaxQMaxLimit = Math.Min(_niAvQi + 32, _worstQuality);
            t.MaxQMinLimit = Math.Max(_niAvQi - 32, _bestQuality);
        }
        return q;
    }

    /// <summary>estimate_cq.</summary>
    private int EstimateCq(in Vp8FirstPassStats s, int bandwidth, int overhead)
    {
        double errorPerMb = s.CodedError / s.Count / Mbs, speed = SpeedCorrection;
        int target = BitsPerMb16(bandwidth), q;
        overhead /= Mbs;
        double ratio = _twoPass.TotalStats.IntraError / Divisor(_twoPass.TotalStats.CodedError), clip = 1.0 - (ratio - 10.0) * 0.025;
        if (clip < 0.80) clip = 0.80;
        for (q = 0; q < MaxQ; q++)
        {
            double factor = CorrectionFactor(errorPerMb, 100.0, 0.40, 0.90, q);
            int bits = (int)(.5 + factor * speed * clip * (InterBitsPerMb[q] + overhead));
            overhead = (int)(overhead * 0.98);
            if (bits <= target) break;
        }
        q = Vp8EncTables.CqLevel[q];
        if (q >= _worstQuality) q = _worstQuality - 1;
        return Math.Max(q, _bestQuality);
    }

    /// <summary>estimate_q.</summary>
    private int EstimateQ(double error, int bandwidth)
    {
        double errorPerMb = error / Mbs, speed = SpeedCorrection;
        int target = BitsPerMb16(bandwidth), q;
        for (q = 0; q < MaxQ; q++)
        {
            double factor = CorrectionFactor(errorPerMb, 150.0, 0.40, 0.90, q);
            if ((int)(.5 + factor * speed * _twoPass.EstMaxQCorrection * InterBitsPerMb[q] / 1.0) <= target) break;
        }
        return q;
    }

    // --- what the statistics tell ---

    /// <summary>get_prediction_decay_rate: how much of the quality of a picture its successors keep.</summary>
    private static double DecayRate(in Vp8FirstPassStats s)
    {
        double motion = s.PcntMotion, rate = s.PcntInter, decay = 1.0 - motion / 20.0;
        if (decay < rate) rate = decay;
        double r = Math.Abs(s.MvRAbs * motion), c = Math.Abs(s.MvCAbs * motion), distance = Math.Sqrt(r * r + c * c) / 250.0;
        distance = distance > 1.0 ? 0.0 : 1.0 - distance;
        return distance < rate ? distance : rate;
    }

    /// <summary>detect_transition_to_still.</summary>
    private bool BecomesStill(int interval, int stillInterval, double loopDecay, double decay)
    {
        if (interval <= MinGfInterval || loopDecay < 0.999 || decay >= 0.9) return false;
        int i = 0;
        while (i < stillInterval && _nextStats + i < _stats.Length && DecayRate(_stats[_nextStats + i]) >= 0.999) i++;
        return i == stillInterval;
    }

    /// <summary>detect_flash: a picture that resembles the one before the last more than the last one.</summary>
    private bool IsFlash(int offset)
    {
        int i = _nextStats + offset;
        if ((uint)i >= (uint)_stats.Length) return false;
        ref readonly var s = ref _stats[i];
        return s.PcntSecondRef > s.PcntInter && s.PcntSecondRef >= 0.5;
    }

    /// <summary>accumulate_frame_motion_stats.</summary>
    private struct MotionSums
    {
        public double FrameInOut, InOut, AbsInOut, Ratio;

        public void Add(in Vp8FirstPassStats s)
        {
            double motion = s.PcntMotion;
            FrameInOut = s.MvInOutCount * motion;
            InOut += s.MvInOutCount * motion;
            AbsInOut += Math.Abs(s.MvInOutCount * motion);
            if (motion <= 0.05) return;
            double r = Math.Abs(s.MvRAbs) / Divisor(Math.Abs(s.MvR)), c = Math.Abs(s.MvCAbs) / Divisor(Math.Abs(s.MvC));
            Ratio += r < s.MvRAbs ? r * motion : s.MvRAbs * motion;
            Ratio += c < s.MvCAbs ? c * motion : s.MvCAbs * motion;
        }

        public readonly bool TooMuch => Ratio > 100.0 || AbsInOut > 3.0 || InOut < -2.0;
    }

    /// <summary>calc_frame_boost.</summary>
    private double FrameBoost(in Vp8FirstPassStats s, double inOut)
    {
        double error = s.IntraError > _twoPass.GfIntraErrMin ? s.IntraError : _twoPass.GfIntraErrMin, boost = 1.5 * error / Divisor(s.CodedError);
        boost += inOut > 0.0 ? boost * (inOut * 2.0) : boost * (inOut / 2.0);
        return boost > MaxGfRatio ? MaxGfRatio : boost;
    }

    /// <summary>One direction of calc_arf_boost.</summary>
    private int ArfBoost(int first, int count, int step)
    {
        double score = 0, decay = 1.0;
        var motion = new MotionSums();
        for (int n = 0, i = first; n < count; n++, i += step)
        {
            if ((uint)(_nextStats + i) >= (uint)_stats.Length) break;
            ref readonly var s = ref _stats[_nextStats + i];
            motion.Add(s);
            double r = FrameBoost(s, motion.FrameInOut);
            bool flash = IsFlash(i) || IsFlash(i + 1);
            if (!flash)
            {
                decay *= DecayRate(s);
                decay = decay < 0.1 ? 0.1 : decay;
            }
            score += decay * r;
            if (!flash && motion.TooMuch) break;
        }
        return (int)(score * 100.0) >> 4;
    }

    /// <summary>The largest boost that the buffer allows for CBR.</summary>
    private double BufferBoost(bool narrow)
    {
        if (!_dropFramesAllowed) return _bufferLevel > 0 ? _bufferLevel * 2 / 3 * 16.0 / Divisor(_avPerFrameBandwidth) : 0.0;
        long drop = _oxcf.DropFramesWaterMark * (_oxcf.OptimalBufferLevel / 100);
        if (narrow) drop = (int)drop;
        return _bufferLevel > drop ? (_bufferLevel - drop) * 2 / 3 * 16.0 / Divisor(_avPerFrameBandwidth) : 0.0;
    }

    /// <summary>The average of the statistics of a section gives section_intra_rating and section_max_qfactor.</summary>
    private void RateSection(int count)
    {
        var s = new Vp8FirstPassStats { Duration = 1 };
        // past the end C adds the last picture again, and nothing when the section begins at the end
        for (int i = 0; i < count && _nextStats < _stats.Length; i++) s.Add(_stats[Math.Min(_nextStats + i, _stats.Length - 1)]);
        if (s.Count >= 1.0)
        {
            s.IntraError /= s.Count;
            s.CodedError /= s.Count;
        }
        double ratio = s.IntraError / Divisor(s.CodedError);
        _twoPass.SectionIntraRating = ToUInt(ratio);
        _twoPass.SectionMaxQFactor = 1.0 - (ratio - 10.0) * 0.025;
        if (_twoPass.SectionMaxQFactor < 0.80) _twoPass.SectionMaxQFactor = 0.80;
    }

    // --- golden groups ---

    /// <summary>define_gf_group: how long the next group is, whether it gets an alternate picture and how many bits.</summary>
    private void DefineGfGroup(Vp8FirstPassStats frame)
    {
        ref var t = ref _twoPass;
        var o = _oxcf;
        bool key = FrameType == KeyFrame, altRef = o.PlayAlternate && o.LagInFrames != 0, cbr = o.RcMode == RateControlMode.Cbr;
        int maxBits = MaxFrameBits(), start = _nextStats, i = 0;
        double score = 0, oldScore = 0, decay = 1.0, loopDecay = 1.0, modError = ModifiedError(frame), firstError = modError, groupError = key ? -firstError : 0.0;
        var motion = new MotionSums();
        Vp8FirstPassStats next = default;
        t.GfGroupBits = 0;
        while ((i < t.StaticSceneMaxGfInterval || t.FramesToKey - i < MinGfInterval) && i < t.FramesToKey)
        {
            i++;
            modError = ModifiedError(frame);
            groupError += modError;
            if (_nextStats >= _stats.Length) break;
            next = _stats[_nextStats++];
            bool flash = IsFlash(0);
            motion.Add(next);
            double r = FrameBoost(next, motion.FrameInOut);
            if (!flash)
            {
                loopDecay = DecayRate(next);
                decay *= loopDecay;
                decay = decay < 0.1 ? 0.1 : decay;
            }
            score += decay * r;
            if (BecomesStill(i, 5, loopDecay, decay))
            {
                altRef = false;
                score = oldScore;
                break;
            }
            if ((i >= _maxGfInterval && decay < 0.995) || (i > MinGfInterval && t.FramesToKey - i >= MinGfInterval && (score > 20.0 || next.PcntInter < 0.75) && !flash
                && (motion.TooMuch || score - oldScore < 2.0)))
            {
                score = oldScore;
                break;
            }
            frame = next;
            oldScore = score;
        }
        if (cbr) score = Math.Min(score, BufferBoost(false));
        // the pictures before the next key picture are not enough for a group
        if (t.FramesToKey - i < MinGfInterval)
            while (i < t.FramesToKey)
            {
                i++;
                if (_nextStats >= _stats.Length) break;
                frame = _stats[_nextStats++];
                if (i >= t.FramesToKey) continue;
                modError = ModifiedError(frame);
                groupError += modError;
            }
        _gfuBoost = (int)(score * 100.0) >> 4;
        int forward = ArfBoost(0, i - 1, 1), backward = ArfBoost(-1, i - 1, -1), altBoost = forward + backward;
        _sourceAltRefPending = false;
        if (altRef && i >= MinGfInterval && i <= t.FramesToKey - MinGfInterval && (next.PcntInter > 0.75 || next.PcntSecondRef > 0.5)
            && (motion.InOut / i > -0.2 || motion.InOut > -2.0) && backward > 100 && forward > 100)
        {
            _gfuBoost = altBoost;
            int groupBits = t.KfGroupBits > 0 && t.KfGroupErrorLeft > 0 ? (int)(t.KfGroupBits * (groupError / t.KfGroupErrorLeft)) : 0;
            // C uses the length of the group before for the limit
            int boost = Math.Clamp(altBoost * GfBoostQAdjustment[_lastQInter] / 100 + i * 50, 125, Math.Max((_baselineGfInterval + 1) * 200, 125)), chunks = i * 100 + boost;
            while (boost > 1000)
            {
                boost /= 2;
                chunks /= 2;
            }
            int arfBits = (int)(boost * (groupBits / (double)chunks));
            if (EstimateQ(modError, arfBits) < _worstQuality)
            {
                _sourceAltRefPending = true;
                int half = i >> 1, after = (int)(t.TotalStats.Count - frame.Frame - 1), most = o.ArnrMaxFrames - 1, back, ahead;
                switch (o.ArnrType)
                {
                    case 1: (back, ahead) = (Math.Min(most, half), 0); break;
                    case 2: (back, ahead) = (0, Math.Min(Math.Min(most, half), after)); break;
                    default:
                        ahead = Math.Min(Math.Min(most >> 1, after), half);
                        back = ahead < half ? ahead + (o.ArnrMaxFrames + 1 & 1) : ahead;
                        break;
                }
                _activeArnrFrames = back + 1 + ahead;
            }
        }
        _baselineGfInterval = i;
        if (t.FramesToKey >= (int)(t.TotalStats.Count - _currentVideoFrame)) t.KfGroupBits = Math.Max(t.BitsLeft, 0);
        t.GfGroupBits = t.KfGroupBits > 0 && t.KfGroupErrorLeft > 0 ? (long)(t.KfGroupBits * (groupError / t.KfGroupErrorLeft)) : 0;
        t.GfGroupBits = Math.Min(Math.Max(Math.Min(t.GfGroupBits, t.KfGroupBits), 0), (long)maxBits * _baselineGfInterval);
        _nextStats = start;
        for (i = 0; i <= (_sourceAltRefPending && !key ? 1 : 0); i++)
        {
            int bits = GroupPictureBits(_sourceAltRefPending && i == 0, altBoost, modError, groupError);
            if (cbr && t.GfBits > (int)(_bufferLevel >> 1)) t.GfBits = (int)(_bufferLevel >> 1);
            bits = Math.Max(bits, 0) + _minFrameBandwidth;
            if (i == 0) t.GfBits = bits;
            if (i == 1 || (!_sourceAltRefPending && !key)) _perFrameBandwidth = bits;
        }
        t.KfGroupErrorLeft -= (long)groupError;
        t.KfGroupBits = Math.Max(t.KfGroupBits - t.GfGroupBits, 0);
        t.GfGroupErrorLeft = (int)(!_sourceAltRefPending && !key ? groupError - firstError : groupError);
        t.GfGroupBits = Math.Max(t.GfGroupBits - (t.GfBits - _minFrameBandwidth), 0);
        t.AltExtraBits = 0;
        int extraBoost = _sourceAltRefPending ? backward : _gfuBoost;
        if (_baselineGfInterval >= 3 && extraBoost >= 150)
        {
            int percent = Math.Min((extraBoost - 100) / 50, 20);
            t.AltExtraBits = (int)(t.GfGroupBits * percent) / 100;
            t.GfGroupBits -= t.AltExtraBits;
            t.AltExtraBits /= _baselineGfInterval - 1 >> 1;
        }
        if (!key) RateSection(_baselineGfInterval);
    }

    /// <summary>The bits of the golden or alternate picture of a group.</summary>
    private int GroupPictureBits(bool alternate, int altBoost, double modError, double groupError)
    {
        ref var t = ref _twoPass;
        int boost, chunks, adjustment = GfBoostQAdjustment[_lastQInter];
        if (alternate)
        {
            boost = Limit(altBoost * adjustment / 100 + _baselineGfInterval * 50, (_baselineGfInterval + 1) * 200);
            chunks = (_baselineGfInterval + 1) * 100 + boost;
        }
        else
        {
            boost = Limit(_gfuBoost * adjustment / 100, _baselineGfInterval * 150);
            chunks = _baselineGfInterval * 100 + (boost - 100);
        }
        while (boost > 1000)
        {
            boost /= 2;
            chunks /= 2;
        }
        int bits = ToInt(boost * (t.GfGroupBits / (double)chunks));
        if (modError < groupError / _baselineGfInterval)
        {
            double group = t.KfGroupBits * (modError * _baselineGfInterval) / Divisor(t.KfGroupErrorLeft);
            return Math.Min(bits, (int)(boost * (group / chunks)));
        }
        return Math.Max(bits, ToInt(t.KfGroupBits * modError / Math.Max(t.KfGroupErrorLeft, 1)));
    }

    private static int Limit(int boost, int most) => boost > most ? most : Math.Max(boost, 125);

    /// <summary>assign_std_frame_bits.</summary>
    private void AssignFrameBits(in Vp8FirstPassStats s)
    {
        ref var t = ref _twoPass;
        int maxBits = MaxFrameBits();
        double error = ModifiedError(s), fraction = t.GfGroupErrorLeft > 0 ? error / t.GfGroupErrorLeft : 0.0;
        int size = ToInt(t.GfGroupBits * fraction);
        size = size < 0 ? 0 : (int)Math.Min(Math.Min(size, maxBits), t.GfGroupBits);
        t.GfGroupErrorLeft -= (int)error;
        t.GfGroupBits = Math.Max(t.GfGroupBits - size, 0);
        size += _minFrameBandwidth;
        if ((_framesSinceGolden & 1) != 0 && _framesTillGfUpdateDue > 0) size += t.AltExtraBits;
        _perFrameBandwidth = size;
    }

    /// <summary>vp8_second_pass.</summary>
    private void SecondPass()
    {
        ref var t = ref _twoPass;
        var o = _oxcf;
        int framesLeft = (int)(t.TotalStats.Count - _currentVideoFrame);
        if (!ReadStats(out var frame)) return;
        if (t.FramesToKey == 0)
        {
            FindNextKeyFrame(frame);
            if (o.ErrorResilient != 0)
            {
                t.GfGroupBits = t.KfGroupBits;
                t.GfGroupErrorLeft = (int)t.KfGroupErrorLeft;
                _baselineGfInterval = _framesTillGfUpdateDue = t.FramesToKey;
                _sourceAltRefPending = false;
            }
        }
        if (_framesTillGfUpdateDue == 0)
        {
            DefineGfGroup(frame);
            if (_sourceAltRefPending && FrameType != KeyFrame)
            {
                int keep = _perFrameBandwidth;
                AssignFrameBits(frame);
                _perFrameBandwidth = keep;
            }
        }
        else
        {
            if (o.ErrorResilient != 0) _framesTillGfUpdateDue = t.FramesToKey;
            if (o.ErrorResilient == 0 || FrameType != KeyFrame) AssignFrameBits(frame);
        }
        if (_nextStats < _stats.Length) t.NextIiRatio = ToUInt(_stats[_nextStats].IntraError / Divisor(_stats[_nextStats].CodedError));
        _targetBandwidth = Math.Max((int)(_perFrameBandwidth * _outputFramerate), 0);
        int overhead = (int)ModeMvCost(t.TotalLeftStats);
        if (_currentVideoFrame == 0)
        {
            t.EstMaxQCorrection = 1.0;
            int bandwidth = (int)Math.Min(t.BitsLeft / framesLeft, int.MaxValue);
            if (o.RcMode == RateControlMode.Cq) _cqTargetQuality = Math.Max(EstimateCq(t.TotalLeftStats, bandwidth, overhead), o.CqLevel);
            t.MaxQMaxLimit = _worstQuality;
            t.MaxQMinLimit = _bestQuality;
            int q = EstimateMaxQ(t.TotalLeftStats, bandwidth, overhead);
            t.MaxQMaxLimit = Math.Min(q + 32, _worstQuality);
            t.MaxQMinLimit = Math.Max(q - 32, _bestQuality);
            _activeWorstQuality = _niAvQi = q;
        }
        else if (_currentVideoFrame < (uint)t.TotalStats.Count * 255 >> 8 && _currentVideoFrame + (uint)_baselineGfInterval < (uint)t.TotalStats.Count)
        {
            // the last few pictures do not say much
            int q = EstimateMaxQ(t.TotalLeftStats, (int)Math.Min(t.BitsLeft / Math.Max(framesLeft, 1), int.MaxValue), overhead);
            _activeWorstQuality += Math.Sign(q - _activeWorstQuality);
            _activeWorstQuality = (_activeWorstQuality * 3 + q + 2) / 4;
        }
        t.FramesToKey--;
        t.TotalLeftStats.Add(frame, -1);
    }

    // --- key pictures ---

    /// <summary>test_candidate_kf. When it is one, the position in the statistics stays where the test ended.</summary>
    private bool IsKeyCandidate(in Vp8FirstPassStats last, in Vp8FirstPassStats current, Vp8FirstPassStats next)
    {
        if (current.PcntSecondRef >= 0.10 || next.PcntSecondRef >= 0.10) return false;
        if (!(current.PcntInter < 0.05 || (current.PcntInter - current.PcntNeutral < .25 && current.IntraError / Divisor(current.CodedError) < 2.5
            && (Math.Abs(last.CodedError - current.CodedError) / Divisor(current.CodedError) > .40 || Math.Abs(last.IntraError - current.IntraError) / Divisor(current.IntraError) > .40
                || next.IntraError / Divisor(next.CodedError) > 3.5)))) return false;
        int start = _nextStats, i;
        double score = 0, oldScore = 0, decay = 1.0;
        for (i = 0; i < 16; i++)
        {
            double ratio = 1.40 * next.IntraError / Divisor(next.CodedError);
            if (ratio > MaxKfRatio) ratio = MaxKfRatio;
            decay *= next.PcntInter > 0.85 ? next.PcntInter : (0.85 + next.PcntInter) / 2.0;
            score += decay * ratio;
            if (next.PcntInter < 0.05 || ratio < 1.5 || (next.PcntInter - next.PcntNeutral < 0.20 && ratio < 3.0) || score - oldScore < 0.5 || next.IntraError < 200) break;
            oldScore = score;
            if (_nextStats >= _stats.Length) break;
            next = _stats[_nextStats++];
        }
        if (score > 5.0 && i > 3) return true;
        _nextStats = start;
        return false;
    }

    /// <summary>find_next_key_frame: how long this group is, and how many bits it and its key picture get.</summary>
    private void FindNextKeyFrame(Vp8FirstPassStats frame)
    {
        ref var t = ref _twoPass;
        var o = _oxcf;
        var first = frame;
        int start = _nextStats, i = 0;
        FrameType = KeyFrame;
        _thisKeyFrameForced = _nextKeyFrameForced;
        SourceAltRefActive = false;
        _framesTillGfUpdateDue = 0;
        t.FramesToKey = 1;
        t.KfGroupBits = t.KfGroupErrorLeft = 0;
        double keyError = ModifiedError(frame), groupError = 0, decay, score = 0, oldScore = 0;
        Span<double> recent = [1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0];
        for (; _nextStats < _stats.Length; i++)
        {
            groupError += ModifiedError(frame);
            var last = frame;
            frame = _stats[_nextStats++];
            if (o.AutoKey && _nextStats < _stats.Length)
            {
                var next = _stats[_nextStats];
                if (i >= MinGfInterval && IsKeyCandidate(last, frame, next)) break;
                double loopDecay = recent[i % 8] = DecayRate(next);
                decay = 1.0;
                foreach (double d in recent) decay *= d;
                if (BecomesStill(i, _keyFrameFrequency - i, loopDecay, decay)) break;
                if (++t.FramesToKey >= 2 * _keyFrameFrequency) break;
            }
            else t.FramesToKey++;
        }
        _nextKeyFrameForced = o.AutoKey && t.FramesToKey > _keyFrameFrequency;
        if (_nextKeyFrameForced)
        {
            // too long: two groups of half of it
            int position = _nextStats;
            t.FramesToKey /= 2;
            _nextStats = start;
            var s = first;
            groupError = 0;
            for (i = 0; i < t.FramesToKey; i++)
            {
                groupError += ModifiedError(s);
                if (_nextStats < _stats.Length) s = _stats[_nextStats++];
            }
            _nextStats = position;
        }
        if (_nextStats >= _stats.Length) groupError += ModifiedError(frame);
        bool cbr = o.RcMode == RateControlMode.Cbr;
        if (t.BitsLeft > 0 && t.ModifiedErrorLeft > 0.0)
        {
            t.KfGroupBits = Math.Min((long)(t.BitsLeft * (groupError / t.ModifiedErrorLeft)), (long)MaxFrameBits() * t.FramesToKey);
            if (cbr && _bufferLevel >= o.OptimalBufferLevel)
            {
                long high = o.OptimalBufferLevel + o.MaximumBufferSize >> 1, average = (long)_avPerFrameBandwidth * t.FramesToKey;
                if (_bufferLevel >= high) t.KfGroupBits = Math.Max(t.KfGroupBits, average + (_bufferLevel - high));
                else if (t.KfGroupBits < average) t.KfGroupBits += (long)((double)(average - t.KfGroupBits) * (_bufferLevel - o.OptimalBufferLevel) / (high - o.OptimalBufferLevel));
            }
        }
        else t.KfGroupBits = 0;
        _nextStats = start;
        decay = 1.0;
        for (i = 0; i < t.FramesToKey && _nextStats + i < _stats.Length; i++)
        {
            ref readonly var s = ref _stats[_nextStats + i];
            double r = 1.5 * (s.IntraError > t.KfIntraErrMin ? s.IntraError : t.KfIntraErrMin) / Divisor(s.CodedError);
            if (r > MaxKfRatio) r = MaxKfRatio;
            decay *= DecayRate(s);
            decay = decay < 0.1 ? 0.1 : decay;
            score += decay * r;
            if (i > MinGfInterval && score - oldScore < 1.0) break;
            oldScore = score;
        }
        RateSection(t.FramesToKey);
        if (cbr) score = Math.Min(score, BufferBoost(true));
        AssignKeyBits((int)score, decay, keyError, groupError);
        t.KfGroupErrorLeft = (int)(groupError - keyError);
        t.ModifiedErrorLeft -= groupError;
    }

    private void AssignKeyBits(int boost, double decay, double keyError, double groupError)
    {
        ref var t = ref _twoPass;
        const int reference = 320 * 240;
        int size = Source!.YWidth * Source.YHeight;
        if (boost < 48) boost = Math.Min(boost + (t.FramesToKey + 1 >> 1), 48);
        if (size > reference) boost += 2 * size / reference;
        else if (size < reference) boost -= 4 * reference / size;
        boost = Math.Max((int)(boost * 100.0) >> 4, 250);
        int chunks = (t.FramesToKey - 1) * (decay >= 0.99 ? 10 : 100) + boost;
        while (boost > 1000)
        {
            boost /= 2;
            chunks /= 2;
        }
        t.KfGroupBits = Math.Max(t.KfGroupBits, 0);
        t.KfBits = (int)(boost * (t.KfGroupBits / (double)chunks));
        if (_oxcf.RcMode == RateControlMode.Cbr) t.KfBits = Math.Min(t.KfBits, (int)(3 * _bufferLevel >> 2));
        if (keyError < groupError / t.FramesToKey)
        {
            double group = t.BitsLeft * (keyError * t.FramesToKey) / Divisor(t.ModifiedErrorLeft);
            t.KfBits = Math.Min(t.KfBits, (int)(boost * (group / chunks)));
        }
        else t.KfBits = Math.Max(t.KfBits, (int)(t.BitsLeft * (keyError / Divisor(t.ModifiedErrorLeft))));
        t.KfGroupBits -= t.KfBits;
        t.KfBits += _minFrameBandwidth;
        _perFrameBandwidth = t.KfBits;
        _targetBandwidth = (int)(t.KfBits * _outputFramerate);
    }
}
