// Port of libvpx vp8/encoder/ratectrl.c and the temporal layers of vp8/encoder/onyx_if.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using static SharpFF.Codec.LibVpx.Vp8Const;
using static SharpFF.Codec.LibVpx.Vp8EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>The rate control: sizes of pictures, and the quantizer for a size.</summary>
internal sealed partial class Vp8Encoder
{
    private const int NormBits = 9;
    private const double MinBpbFactor = 0.01, MaxBpbFactor = 50;

    private double _framerate, _refFramerate, _outputFramerate;
    private int _targetBandwidth, _perFrameBandwidth, _avPerFrameBandwidth, _minFrameBandwidth, _interFrameTarget;
    private int _worstQuality, _bestQuality, _activeWorstQuality, _activeBestQuality, _cqTargetQuality, _avgFrameQIndex;
    private bool _autoWorstQ, _bufferedMode, _dropFramesAllowed, _dropFrame, _forceMaxQp;
    private long _bufferLevel, _bitsOffTarget, _totalByteCount, _totalActualBits;
    private int _rollingTargetBits, _rollingActualBits, _longRollingTargetBits, _longRollingActualBits;
    private double _rateCorrection = 1, _keyRateCorrection = 1, _gfRateCorrection = 1;
    private int _niFrames, _niTotQi, _niAvQi, _lastQKey, _lastQInter;
    private int _kfOverspendBits, _kfBitrateAdjustment, _gfOverspendBits, _nonGfBitrateAdjustment, _lastBoost, _gfuBoost;
    private int _framesSinceGolden, _framesTillGfUpdateDue, _currentGfInterval, _baselineGfInterval, _maxGfInterval, _gfIntervalOnePassCbr;
    private bool _gfUpdateOnePassCbr, _gfNoBoostOnePassCbr;
    private int _keyFrameCount = 1;
    private readonly int[] _priorKeyFrameDistance = new int[5];
    private int _decimationFactor, _decimationCount, _framesSinceLastDropOvershoot, _lastPredErrMb;
    private long _firstTimeStampEver = 0x7FFFFFFF, _lastTimeStampSeen, _lastEndTimeStampSeen;

    private static double Round(double v) => Math.Round(v, MidpointRounding.AwayFromZero);
    private static int ToInt(double v) => (int)Math.Min(v, int.MaxValue);
    private static int Rescale(int v, int num, int den) => (int)Math.Min((long)v * num / den, int.MaxValue);

    /// <summary>vp8_new_framerate.</summary>
    private void NewFramerate(double framerate)
    {
        if (framerate < .1) framerate = 30;
        _framerate = _outputFramerate = framerate;
        _perFrameBandwidth = _avPerFrameBandwidth = ToInt(Round(_oxcf.TargetBandwidth / _outputFramerate));
        _minFrameBandwidth = (int)Math.Min((long)_avPerFrameBandwidth * _oxcf.TwoPassVbrMinSection / 100, int.MaxValue);
        _maxGfInterval = Math.Max((int)(_outputFramerate / 2.0) + 2, 12);
        int still = _keyFrameFrequency >> 1;
        if (_oxcf.PlayAlternate && _oxcf.LagInFrames != 0)
        {
            _maxGfInterval = Math.Min(_maxGfInterval, _oxcf.LagInFrames - 1);
            still = Math.Min(still, _oxcf.LagInFrames - 1);
        }
        _twoPass.StaticSceneMaxGfInterval = still;
        _maxGfInterval = Math.Min(_maxGfInterval, still);
    }

    // --- state to come back to when a picture is coded again ---

    private struct CodingContext
    {
        public int FramesSinceKey, FilterLevel, FramesTillGfUpdateDue, FramesSinceGolden, PercentIntra;
    }

    private CodingContext _coding;
    private readonly byte[] _codingMv = new byte[2 * Vp8Cost.MvProbs], _codingModes = new byte[7];
    private readonly int[] _codingMvCosts = new int[Vp8ModeCosts.MvSize];
    private readonly uint[] _codingYModes = new uint[5], _codingUvModes = new uint[4];

    /// <summary>vp8_save_coding_context.</summary>
    private void SaveCodingContext()
    {
        _coding = new()
        {
            FramesSinceKey = FramesSinceKey, FilterLevel = FilterLevel, FramesTillGfUpdateDue = _framesTillGfUpdateDue, FramesSinceGolden = _framesSinceGolden, PercentIntra = ThisFramePercentIntra,
        };
        Fc.Mv.CopyTo(_codingMv, 0);
        Fc.YMode.CopyTo(_codingModes, 0);
        Fc.UvMode.CopyTo(_codingModes, 4);
        Costs.All.AsSpan(0, Vp8ModeCosts.MvSize).CopyTo(_codingMvCosts);
        X.YModeCount.CopyTo(_codingYModes, 0);
        X.UvModeCount.CopyTo(_codingUvModes, 0);
    }

    /// <summary>vp8_restore_coding_context.</summary>
    private void RestoreCodingContext()
    {
        (FramesSinceKey, FilterLevel, _framesTillGfUpdateDue) = (_coding.FramesSinceKey, _coding.FilterLevel, _coding.FramesTillGfUpdateDue);
        (_framesSinceGolden, ThisFramePercentIntra) = (_coding.FramesSinceGolden, _coding.PercentIntra);
        _codingMv.CopyTo(Fc.Mv, 0);
        _codingModes.AsSpan(0, 4).CopyTo(Fc.YMode);
        _codingModes.AsSpan(4).CopyTo(Fc.UvMode);
        _codingMvCosts.CopyTo(Costs.All, 0);
        _codingYModes.CopyTo(X.YModeCount, 0);
        _codingUvModes.CopyTo(X.UvModeCount, 0);
    }

    /// <summary>vp8_setup_key_frame.</summary>
    private void SetupKeyFrame()
    {
        DefaultCoefProbs.CopyTo(Fc.Coef);
        DefaultMvContext.CopyTo(Fc.Mv);
        for (int i = 0; i < 2; i++) Costs.BuildMv(i, Fc.Mv.AsSpan(i * Vp8Cost.MvProbs, Vp8Cost.MvProbs));
        _contextAltRef.CopyFrom(Fc);
        _contextGolden.CopyFrom(Fc);
        _contextLast.CopyFrom(Fc);
        FilterLevel = BaseQIndex * 3 / 8;
        _framesTillGfUpdateDue = _baselineGfInterval;
        RefreshGolden = RefreshAltRef = true;
    }

    // --- size of a picture ---

    /// <summary>calc_iframe_target_size.</summary>
    private void KeyFrameTarget()
    {
        ulong target;
        if (Pass == 2) target = (ulong)_perFrameBandwidth;
        else if (_currentVideoFrame == 0) target = Math.Min((ulong)_oxcf.StartingBufferLevel / 2, _oxcf.TargetBandwidth * 3 / 2);
        else
        {
            int q = (_frameFlags & FlagKey) != 0 ? _avgFrameQIndex : _niAvQi, boost = 32;
            if (_oxcf.NumberOfLayers == 1) boost = Math.Min(Math.Max(boost, (int)Round(2 * _outputFramerate - 16)), 2000);
            boost = boost * KfBoostQAdjustment[q] / 100;
            if (FramesSinceKey < _outputFramerate / 2) boost = (int)(boost * FramesSinceKey / (_outputFramerate / 2));
            target = Math.Min((ulong)(16 + Math.Max(boost, 16)) * (ulong)_perFrameBandwidth >> 4, int.MaxValue);
        }
        if (_oxcf.MaxIntraBitratePct != 0) target = Math.Min(target, Math.Min((ulong)_perFrameBandwidth * _oxcf.MaxIntraBitratePct / 100, int.MaxValue));
        _thisFrameTarget = (int)target;
        if (Pass != 2) _activeWorstQuality = _worstQuality;
    }

    /// <summary>How much of the recent pictures used the golden or the alternate picture, in percent.</summary>
    private int GfUsage()
    {
        var u = _recentRefFrameUsage;
        int total = u[0] + u[1] + u[2] + u[3], usage = total != 0 ? (u[2] + u[3]) * 100 / total : 0;
        return Math.Max(usage, 100 * _gfActiveCount / Mbs);
    }

    /// <summary>calc_gf_params.</summary>
    private void CalcGfParams()
    {
        int q = _lastQInter, usage = GfUsage();
        if (Pass != 2)
        {
            int boost = GfBoostQAdjustment[q];
            boost = boost * GfIntraUsageAdjustment[ThisFramePercentIntra < 15 ? ThisFramePercentIntra : 14] / 100;
            boost = boost * GfAdjustTable[usage] / 100;
            if (Sf.RecodeLoop == 0 && CompressorSpeed == 2) boost /= 2;
            if (boost > KfGfBoostQLimits[q] && Pass == 0) boost = KfGfBoostQLimits[q];
            else if (boost < 110) boost = 110;
            _lastBoost = boost;
        }
        _framesTillGfUpdateDue = _baselineGfInterval;
        if (Pass == 2) return;
        _framesTillGfUpdateDue += (_lastBoost > 750 ? 1 : 0) + (_lastBoost > 1000 ? 1 : 0) + (_lastBoost > 1250 ? 1 : 0) + (_lastBoost >= 1500 ? 1 : 0);
        _framesTillGfUpdateDue = Math.Min(Math.Max(_framesTillGfUpdateDue, GfIntervalTable[usage]), _maxGfInterval);
        _sourceAltRefPending = false;
    }

    /// <summary>calc_pframe_target_size.</summary>
    private void InterFrameTarget()
    {
        int savedBandwidth = _perFrameBandwidth;
        if (CurrentLayer > 0) _perFrameBandwidth = _layers[CurrentLayer].AvgFrameSizeForLayer;
        int minimum = Pass == 2 ? Math.Max(_minFrameBandwidth, _avPerFrameBandwidth >> 5) : Math.Max(_perFrameBandwidth / 4, 0);
        if (RefreshAltRef && _oxcf.NumberOfLayers == 1)
        {
            if (Pass == 2) _thisFrameTarget = _perFrameBandwidth = _twoPass.GfBits;
        }
        else if (Pass == 2) _thisFrameTarget = _perFrameBandwidth;
        else TargetOfOnePass(minimum);
        _thisFrameTarget = Math.Max(_thisFrameTarget, minimum);
        if (!RefreshAltRef) _interFrameTarget = _thisFrameTarget;
        if (Pass == 0) AdjustToBuffer();
        if (_dropFramesAllowed && _oxcf.RcMode == RateControlMode.Cbr && FrameType != KeyFrame && _bufferLevel < 0)
        {
            _dropFrame = true;
            CreditDroppedFrame();
        }
        if (_oxcf.ErrorResilient == 0 && _framesTillGfUpdateDue == 0 && !_dropFrame) DecideGolden();
        _perFrameBandwidth = savedBandwidth;
    }

    /// <summary>The bits a dropped picture would have taken go to the buffer.</summary>
    private void CreditDroppedFrame()
    {
        _bufferLevel = _bitsOffTarget = Math.Min(_bitsOffTarget + _avPerFrameBandwidth, _oxcf.MaximumBufferSize);
        for (int i = CurrentLayer + 1; i < _oxcf.NumberOfLayers; i++)
        {
            var l = _layers[i];
            l.BufferLevel = l.BitsOffTarget = Math.Min(l.BitsOffTarget + (int)(l.TargetBandwidth / l.Framerate), l.MaximumBufferSize);
        }
    }

    /// <summary>Ordinary pictures pay back what key and golden ones took more than their share.</summary>
    private void TargetOfOnePass(int minimum)
    {
        _thisFrameTarget = _perFrameBandwidth;
        if (_kfOverspendBits > 0)
        {
            int a = Math.Min(Math.Min(_kfBitrateAdjustment, _kfOverspendBits), _perFrameBandwidth - minimum);
            _kfOverspendBits -= a;
            _thisFrameTarget = Math.Max(_perFrameBandwidth - a, minimum);
        }
        if (_gfOverspendBits > 0 && _thisFrameTarget > minimum)
        {
            int a = Math.Min(Math.Min(_nonGfBitrateAdjustment, _gfOverspendBits), _thisFrameTarget - minimum);
            _gfOverspendBits -= a;
            _thisFrameTarget -= a;
        }
        if (_lastBoost <= 150 || _framesTillGfUpdateDue <= 0 || _currentGfInterval < MinGfInterval << 1) return;
        int adjustment = Math.Min(_thisFrameTarget * Math.Clamp((_lastBoost - 100) >> 5, 1, 10) / 100, _thisFrameTarget - minimum);
        if (_framesSinceGolden == _currentGfInterval >> 1) _thisFrameTarget += Math.Min((_currentGfInterval - 1) * adjustment, 10 * _thisFrameTarget / 100);
        else _thisFrameTarget -= adjustment;
    }

    /// <summary>The part of calc_pframe_target_size that looks at the decoder's buffer.</summary>
    private void AdjustToBuffer()
    {
        long optimal = _oxcf.OptimalBufferLevel;
        bool cbr = _oxcf.RcMode == RateControlMode.Cbr;
        if (_bufferedMode)
        {
            int onePercent = (int)(1 + optimal / 100);
            if (_bufferLevel < optimal || _bitsOffTarget < optimal)
            {
                int low = 0;
                if (cbr && _bufferLevel < optimal) low = (int)((optimal - _bufferLevel) / onePercent);
                else if (_bitsOffTarget < 0) low = (int)(100 * -_bitsOffTarget / (_totalByteCount * 8));
                low = low > _oxcf.UnderShootPct ? _oxcf.UnderShootPct : Math.Max(low, 0);
                _thisFrameTarget -= (int)((long)_thisFrameTarget * low / 200);
                if (_autoWorstQ && _niFrames > 150)
                {
                    long critical = cbr ? Math.Min(_bufferLevel, _bitsOffTarget) : _bitsOffTarget;
                    if (critical >= optimal) _activeWorstQuality = _niAvQi;
                    else if (critical > optimal >> 2) _activeWorstQuality = _worstQuality - (int)((_worstQuality - _niAvQi) * (critical - (optimal >> 2)) / (optimal * 3 >> 2));
                    else _activeWorstQuality = _worstQuality;
                }
                else _activeWorstQuality = _worstQuality;
            }
            else
            {
                int high = 0;
                if (cbr && _bufferLevel > optimal) high = (int)((_bufferLevel - optimal) / onePercent);
                else if (_bitsOffTarget > optimal) high = _totalByteCount > 0 ? (int)(100 * _bitsOffTarget / (_totalByteCount * 8)) : _oxcf.OverShootPct;
                high = high > _oxcf.OverShootPct ? _oxcf.OverShootPct : Math.Max(high, 0);
                _thisFrameTarget = (int)Math.Min(_thisFrameTarget + (long)_thisFrameTarget * high / 200, int.MaxValue);
                _activeWorstQuality = _autoWorstQ && _niFrames > 150 ? _niAvQi : _worstQuality;
            }
            _activeBestQuality = _bestQuality;
            _activeWorstQuality = Math.Min(Math.Max(_activeWorstQuality, _activeBestQuality + 1), 127);
        }
        else _activeWorstQuality = _worstQuality;
        if (_oxcf.RcMode == RateControlMode.Cq && _activeWorstQuality < _cqTargetQuality) _activeWorstQuality = _cqTargetQuality;
    }

    /// <summary>Whether this is a golden picture, and its size.</summary>
    private void DecideGolden()
    {
        if (_gfUpdateOnePassCbr)
        {
            // gf_cbr_boost_pct, which only this mode has, cannot be set through the options
            _gfNoBoostOnePassCbr = true;
            _baselineGfInterval = _gfIntervalOnePassCbr;
            if (_zeroMvCount > Mbs >> 1)
            {
                RefreshGolden = true;
                _thisFrameTarget = (int)((uint)_thisFrameTarget * 100 / 100); // wraps for very large pictures, as in C
            }
            _framesTillGfUpdateDue = _currentGfInterval = _baselineGfInterval;
            return;
        }
        if (Pass == 2 || (Pass == 0 && (ThisFramePercentIntra < 15 || GfUsage() >= 5))) RefreshGolden = true;
        if (!RefreshGolden) return;
        CalcGfParams();
        if (SourceAltRefActive) _thisFrameTarget = 0;
        else if (Pass == 2) _thisFrameTarget = _perFrameBandwidth;
        else
        {
            int boost = _lastBoost, frames = _framesTillGfUpdateDue + 1, chunks = frames * 100 + (boost - 100), bits = unchecked(_interFrameTarget * frames);
            while (boost > 1000)
            {
                boost /= 2;
                chunks /= 2;
            }
            _thisFrameTarget = bits >> 7 > chunks ? boost * (bits / chunks) : boost * bits / chunks;
        }
        _currentGfInterval = _framesTillGfUpdateDue;
    }

    /// <summary>vp8_pick_frame_size; false when the picture is dropped.</summary>
    private bool PickFrameSize()
    {
        if (FrameType == KeyFrame)
        {
            KeyFrameTarget();
            return true;
        }
        InterFrameTarget();
        bool drop = _dropFrame;
        _dropFrame = false;
        return !drop;
    }

    /// <summary>vp8_check_drop_buffer.</summary>
    private bool CheckDropBuffer()
    {
        if (!_dropFramesAllowed)
        {
            _decimationCount = 0;
            return false;
        }
        int mark = (int)(_oxcf.DropFramesWaterMark * _oxcf.OptimalBufferLevel / 100);
        ref int f = ref _decimationFactor;
        if (_bufferLevel > mark && f > 0) f--;
        if (_bufferLevel > mark * 2 / 3 && f > 0) f = 1;
        else if (_bufferLevel < mark / 8 && f is 2 or 3) f = 3;
        else if (_bufferLevel < mark / 4 && f is 1 or 2) f = 2;
        else if (_bufferLevel < mark * 2 / 3 && f is 0 or 1) f = 1;
        if (f <= 0)
        {
            _decimationCount = 0;
            return false;
        }
        _perFrameBandwidth = f == 1 ? _perFrameBandwidth * 3 / 2 : _perFrameBandwidth * 5 / 4;
        if (FrameType == KeyFrame || _decimationCount <= 0)
        {
            _decimationCount = f;
            return false;
        }
        _decimationCount--;
        _currentVideoFrame++;
        FramesSinceKey++;
        _extRefreshFrameFlagsPending = false;
        _temporalPatternCounter++;
        CreditDroppedFrame();
        return true;
    }

    // --- quantizer ---

    /// <summary>The correction of the size estimate that is for this kind of picture.</summary>
    private ref double RateCorrection
    {
        get
        {
            if (FrameType == KeyFrame) return ref _keyRateCorrection;
            if (_oxcf.NumberOfLayers == 1 && !_gfNoBoostOnePassCbr && (RefreshAltRef || RefreshGolden)) return ref _gfRateCorrection;
            return ref _rateCorrection;
        }
    }

    /// <summary>vp8_update_rate_correction_factors.</summary>
    private void UpdateRateCorrectionFactors(int damping)
    {
        int percent = 100;
        ref double factor = ref RateCorrection;
        int size = (int)((.5 + factor * BitsPerMb[128 * FrameType + BaseQIndex]) * Mbs / (1 << NormBits));
        double f = 0.99;
        for (int z = X.ZbinOverQuant; z > 0; z--)
        {
            size = (int)(f * size);
            f += 0.01 / 256.0;
            if (f >= 0.999) f = 0.999;
        }
        if (size > 0) percent = (int)(100 * (long)_projectedFrameSize / size);
        double limit = damping switch { 0 => 0.75, 1 => 0.375, _ => 0.25 };
        if (percent > 102)
        {
            percent = (int)(100.5 + (percent - 100) * limit);
            factor = Math.Min(factor * percent / 100, MaxBpbFactor);
        }
        else if (percent < 99)
        {
            percent = (int)(100.5 - (100 - percent) * limit);
            factor = Math.Max(factor * percent / 100, MinBpbFactor);
        }
    }

    private int BitsPerMbOf(int bits)
    {
        if (bits <= int.MaxValue >> NormBits) return (bits << NormBits) / Mbs;
        int perMb = bits / Mbs;
        return perMb > int.MaxValue >> NormBits ? int.MaxValue : perMb << NormBits;
    }

    /// <summary>vp8_regulate_q: the quantizer for a size. At the end of the scale the dead zone grows as well.</summary>
    private int RegulateQ(int targetBits)
    {
        int q = _activeWorstQuality;
        if (_forceMaxQp)
        {
            _activeWorstQuality = _worstQuality;
            return _worstQuality;
        }
        X.ZbinOverQuant = 0;
        double factor = RateCorrection;
        int target = BitsPerMbOf(targetBits), lastError = int.MaxValue, bits = 0, i = _activeBestQuality;
        do
        {
            bits = (int)(.5 + factor * BitsPerMb[128 * FrameType + i]);
            if (bits <= target)
            {
                q = target - bits <= lastError ? i : i - 1;
                break;
            }
            lastError = bits - target;
        }
        while (++i <= _activeWorstQuality);
        if (q >= MaxQ)
        {
            int max = FrameType == KeyFrame ? 0
                : _oxcf.NumberOfLayers == 1 && !_gfNoBoostOnePassCbr && (RefreshAltRef || (RefreshGolden && !SourceAltRefActive)) ? 16 : ZbinOqMax;
            double f = 0.99;
            while (X.ZbinOverQuant < max)
            {
                X.ZbinOverQuant++;
                bits = (int)(f * bits);
                f += 0.01 / 256.0;
                if (f >= 0.999) f = 0.999;
                if (bits <= target) break;
            }
        }
        if (FrameType != KeyFrame && Pass == 0 && _oxcf.RcMode == RateControlMode.Cbr && _oxcf.ScreenContentMode != 0 && _lastQInter - q > 12) q = _lastQInter - 12;
        return q;
    }

    /// <summary>estimate_keyframe_frequency.</summary>
    private int EstimateKeyFrequency()
    {
        int frequency;
        var d = _priorKeyFrameDistance;
        if (_keyFrameCount == 1)
        {
            int limit = Math.Max(_oxcf.KeyFreq, 1);
            frequency = 1 + (int)_outputFramerate * 2;
            if (_oxcf.AutoKey && frequency > limit) frequency = limit;
            d[4] = frequency;
        }
        else
        {
            frequency = 0;
            for (int i = 0; i < 5; i++)
            {
                d[i] = i < 4 ? d[i + 1] : Math.Max(FramesSinceKey, 1);
                frequency += (i + 1) * d[i];
            }
            frequency /= 15;
        }
        return Math.Max(frequency, 1);
    }

    /// <summary>vp8_adjust_key_frame_context.</summary>
    private void AdjustKeyFrameContext()
    {
        if (Pass != 2 && _projectedFrameSize > _perFrameBandwidth)
        {
            int over = _projectedFrameSize - _perFrameBandwidth;
            if (_oxcf.NumberOfLayers > 1) _kfOverspendBits += over;
            else
            {
                _kfOverspendBits += over * 7 / 8;
                _gfOverspendBits += over / 8;
            }
            _kfBitrateAdjustment = _kfOverspendBits / EstimateKeyFrequency();
        }
        FramesSinceKey = 0;
        _keyFrameCount++;
    }

    /// <summary>vp8_compute_frame_size_bounds.</summary>
    private void ComputeFrameSizeBounds(out int under, out int over)
    {
        long optimal = _oxcf.OptimalBufferLevel;
        var (high, low) = FrameType == KeyFrame || _oxcf.NumberOfLayers > 1 || RefreshAltRef || RefreshGolden ? (9, 7) : _oxcf.RcMode switch
        {
            RateControlMode.Cbr => _bufferLevel >= (optimal + _oxcf.MaximumBufferSize) >> 1 ? (12, 6) : _bufferLevel <= optimal >> 1 ? (10, 4) : (11, 5),
            RateControlMode.Cq => (11, 2),
            _ => (11, 5),
        };
        over = (int)Math.Min((long)_thisFrameTarget * high / 8 + 200, int.MaxValue);
        under = (int)Math.Clamp((long)_thisFrameTarget * low / 8 - 200, 0, int.MaxValue);
    }

    /// <summary>vp8_drop_encodedframe_overshoot: a scene change that came out far too large is dropped, and the next picture is coded with the worst quality.</summary>
    private bool DropForOvershoot(int q)
    {
        if (FrameType != KeyFrame && (_oxcf.ScreenContentMode == 2 || (_dropFramesAllowed && _rateCorrection < 8.0f * MinBpbFactor && _framesSinceLastDropOvershoot > (int)_framerate)))
        {
            int rate = 2 * (_avPerFrameBandwidth >> 3), error = (int)(X.PredictionError / Mbs);
            if (_dropFramesAllowed && error > 200 << 8) rate >>= 3;
            if (q < 3 * _worstQuality >> 2 && _projectedFrameSize > rate && error > 200 << 4 && error > 2 * _lastPredErrMb)
            {
                _forceMaxQp = true;
                _bufferLevel = _bitsOffTarget = _oxcf.OptimalBufferLevel;
                double factor = (double)BitsPerMbOf(_avPerFrameBandwidth) / BitsPerMb[128 + _worstQuality];
                if (factor > _rateCorrection) _rateCorrection = Math.Min(2.0 * _rateCorrection, factor);
                _rateCorrection = Math.Min(_rateCorrection, MaxBpbFactor);
                _currentVideoFrame++;
                FramesSinceKey++;
                _temporalPatternCounter++;
                _framesSinceLastDropOvershoot = 0;
                if (_oxcf.NumberOfLayers > 1)
                    foreach (var l in _layers.AsSpan(0, _oxcf.NumberOfLayers)) (l.ForceMaxQp, l.FramesSinceLastDropOvershoot, l.RateCorrectionFactor) = (true, 0, _rateCorrection);
                return true;
            }
        }
        _forceMaxQp = false;
        _framesSinceLastDropOvershoot++;
        return false;
    }

    // --- temporal layers ---

    /// <summary>vp8_init_temporal_layer_context.</summary>
    private void InitLayer(Vp8EncoderConfig oxcf, int layer, double previousFramerate)
    {
        var l = _layers[layer];
        var o = _oxcf;
        l.Framerate = _outputFramerate / o.RateDecimator[layer];
        l.TargetBandwidth = (uint)o.TargetBitrate[layer] > int.MaxValue / 1000 ? int.MaxValue : o.TargetBitrate[layer] * 1000;
        (l.StartingBufferLevelMs, l.OptimalBufferLevelMs, l.MaximumBufferSizeMs) = (oxcf.StartingBufferLevel, oxcf.OptimalBufferLevel, oxcf.MaximumBufferSize);
        l.StartingBufferLevel = Rescale((int)oxcf.StartingBufferLevel, l.TargetBandwidth, 1000);
        l.OptimalBufferLevel = oxcf.OptimalBufferLevel == 0 ? l.TargetBandwidth / 8 : Rescale((int)oxcf.OptimalBufferLevel, l.TargetBandwidth, 1000);
        l.MaximumBufferSize = oxcf.MaximumBufferSize == 0 ? l.TargetBandwidth / 8 : Rescale((int)oxcf.MaximumBufferSize, l.TargetBandwidth, 1000);
        if (layer > 0) l.AvgFrameSizeForLayer = (int)Round((uint)((o.TargetBitrate[layer] - o.TargetBitrate[layer - 1]) * 1000) / (l.Framerate - previousFramerate));
        (l.ActiveWorstQuality, l.ActiveBestQuality, l.AvgFrameQIndex) = (o.WorstAllowedQ, o.BestAllowedQ, o.WorstAllowedQ);
        l.BufferLevel = l.BitsOffTarget = l.StartingBufferLevel;
        l.RateCorrectionFactor = l.KeyFrameRateCorrectionFactor = l.GfRateCorrectionFactor = 1;
    }

    /// <summary>vp8_update_layer_contexts.</summary>
    private void UpdateLayerContexts()
    {
        var o = _oxcf;
        if (o.NumberOfLayers <= 1) return;
        double previous = 0;
        for (int i = 0; i < o.NumberOfLayers; i++)
        {
            var l = _layers[i];
            l.Framerate = _refFramerate / o.RateDecimator[i];
            l.TargetBandwidth = (uint)o.TargetBitrate[i] > int.MaxValue / 1000 ? int.MaxValue : o.TargetBitrate[i] * 1000;
            l.StartingBufferLevel = Rescale((int)o.StartingBufferLevelMs, l.TargetBandwidth, 1000);
            l.OptimalBufferLevel = o.OptimalBufferLevel == 0 ? l.TargetBandwidth / 8 : Rescale((int)o.OptimalBufferLevelMs, l.TargetBandwidth, 1000);
            l.MaximumBufferSize = o.MaximumBufferSize == 0 ? l.TargetBandwidth / 8 : Rescale((int)o.MaximumBufferSizeMs, l.TargetBandwidth, 1000);
            if (i > 0) l.AvgFrameSizeForLayer = (int)Round((uint)((o.TargetBitrate[i] - o.TargetBitrate[i - 1]) * 1000) / (l.Framerate - previous));
            previous = l.Framerate;
        }
    }

    /// <summary>save_layer_context.</summary>
    private void SaveLayerContext()
    {
        var l = _layers[CurrentLayer];
        l.TargetBandwidth = _targetBandwidth;
        (l.StartingBufferLevel, l.OptimalBufferLevel, l.MaximumBufferSize) = (_oxcf.StartingBufferLevel, _oxcf.OptimalBufferLevel, _oxcf.MaximumBufferSize);
        (l.StartingBufferLevelMs, l.OptimalBufferLevelMs, l.MaximumBufferSizeMs) = (_oxcf.StartingBufferLevelMs, _oxcf.OptimalBufferLevelMs, _oxcf.MaximumBufferSizeMs);
        (l.BufferLevel, l.BitsOffTarget, l.TotalActualBits) = (_bufferLevel, _bitsOffTarget, _totalActualBits);
        (l.ActiveWorstQuality, l.ActiveBestQuality) = (_activeWorstQuality, _activeBestQuality);
        (l.NiAvQi, l.NiTotQi, l.NiFrames, l.AvgFrameQIndex) = (_niAvQi, _niTotQi, _niFrames, _avgFrameQIndex);
        (l.RateCorrectionFactor, l.KeyFrameRateCorrectionFactor, l.GfRateCorrectionFactor) = (_rateCorrection, _keyRateCorrection, _gfRateCorrection);
        (l.ZbinOverQuant, l.InterFrameTarget, l.TotalByteCount, l.FilterLevel) = (X.ZbinOverQuant, _interFrameTarget, _totalByteCount, FilterLevel);
        (l.FramesSinceLastDropOvershoot, l.ForceMaxQp, l.LastFramePercentIntra) = (_framesSinceLastDropOvershoot, _forceMaxQp, _lastFramePercentIntra);
        (l.LastQKey, l.LastQInter) = (_lastQKey, _lastQInter);
        X.RefFrameUsage.CopyTo(l.RefFrameUsage, 0);
    }

    /// <summary>vp8_restore_layer_context.</summary>
    private void RestoreLayerContext(int layer)
    {
        var l = _layers[layer];
        CurrentLayer = layer;
        _targetBandwidth = l.TargetBandwidth;
        _oxcf.TargetBandwidth = (uint)l.TargetBandwidth;
        (_oxcf.StartingBufferLevel, _oxcf.OptimalBufferLevel, _oxcf.MaximumBufferSize) = (l.StartingBufferLevel, l.OptimalBufferLevel, l.MaximumBufferSize);
        (_oxcf.StartingBufferLevelMs, _oxcf.OptimalBufferLevelMs, _oxcf.MaximumBufferSizeMs) = (l.StartingBufferLevelMs, l.OptimalBufferLevelMs, l.MaximumBufferSizeMs);
        (_bufferLevel, _bitsOffTarget, _totalActualBits) = (l.BufferLevel, l.BitsOffTarget, l.TotalActualBits);
        (_activeWorstQuality, _activeBestQuality) = (l.ActiveWorstQuality, l.ActiveBestQuality);
        (_niAvQi, _niTotQi, _niFrames, _avgFrameQIndex) = (l.NiAvQi, l.NiTotQi, l.NiFrames, l.AvgFrameQIndex);
        (_rateCorrection, _keyRateCorrection, _gfRateCorrection) = (l.RateCorrectionFactor, l.KeyFrameRateCorrectionFactor, l.GfRateCorrectionFactor);
        (X.ZbinOverQuant, _interFrameTarget, _totalByteCount, FilterLevel) = (l.ZbinOverQuant, l.InterFrameTarget, l.TotalByteCount, l.FilterLevel);
        (_framesSinceLastDropOvershoot, _forceMaxQp, _lastFramePercentIntra) = (l.FramesSinceLastDropOvershoot, l.ForceMaxQp, l.LastFramePercentIntra);
        (_lastQKey, _lastQInter) = (l.LastQKey, l.LastQInter);
        l.RefFrameUsage.CopyTo(X.RefFrameUsage, 0);
    }
}
