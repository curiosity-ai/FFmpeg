// Port of openh264 codec/encoder/core/src/ratectl.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
namespace SharpFF.Codec.OpenH264;

/// <summary>RC_MODES.</summary>
internal enum RateMode
{
    Off = -1, Quality = 0, Bitrate = 1, Buffer = 2, Timestamp = 3,
}

/// <summary>
/// Chooses the QP of pictures and groups of macroblocks (GOMs) from a linear model of bits, quantiser step and picture complexity.
/// The integer sizes and the order of roundings are those of the reference, as every QP depends on them.
/// </summary>
internal sealed class RateControl
{
    private const int VgopSize = 8, Weight = 2000, IdrRatio = 4, CheckWindow = 5000;
    private const int Percent = 100, VaryPercentage = 10;

    private static ReadOnlySpan<int> QStep =>
    [
        63, 71, 79, 89, 100, 112, 126, 141, 159, 178,
        200, 224, 252, 283, 317, 356, 400, 449, 504, 566,
        635, 713, 800, 898, 1008, 1131, 1270, 1425, 1600, 1796,
        2016, 2263, 2540, 2851, 3200, 3592, 4032, 4525, 5080, 5702,
        6400, 7184, 8063, 9051, 10159, 11404, 12800, 14368, 16127, 18102,
        20319, 22807,
    ];

    private readonly Settings _s;
    private readonly RateMode _mode;
    private readonly int _frameMbs, _gomMbs;
    private readonly int _skipQp;
    private readonly bool _severalSlices;

    /// <summary>QP of the picture.</summary>
    public int GlobalQp { get; private set; } = 26;
    public int AverageQp { get; private set; }

    /// <summary>What the analysis found: complexity of the picture and of each GOM.</summary>
    public long FrameComplexity;
    public readonly int[] GomSad;

    private int _initialQp, _minFrameQp, _maxFrameQp, _lastQp;
    private int _idrCount;
    private long _intraComplexity, _intraMean;
    private int _pictures;
    private long _linear, _mean;
    private int _minBits, _maxBits;
    private int _bitsPerFrame, _maxBitsPerFrame, _remaining, _lastAllocated, _target, _bitsPerMb;
    private int _remainingWeights, _gopIndex, _codedInVgop;
    private bool _exceeded, _gomQp;

    // Frame skipping.
    private bool _skip;
    private int _bufferSize;
    private long _fullness, _maxFullnessEven, _maxFullnessOdd;
    private bool _checkEven, _checkOdd;
    private int _predictedBits, _frameBits, _skippedInRow;
    private long _lastTime, _windowStart;
    private bool _windowStarted, _windowReset;
    private int _windowInterval, _windowIntervalShift;

    public RateControl(Settings settings)
    {
        _s = settings;
        _mode = settings.RateMode;
        int width = settings.MbWidth;
        _frameMbs = width * settings.MbHeight;
        int rows = width <= 30 ? 1 : 2;
        _skipQp = width <= 30 ? 24 : 31;
        _gomMbs = width * rows;
        GomSad = new int[(_frameMbs + _gomMbs - 1) / _gomMbs];
        if (settings.SliceMode == SliceMode.Size) _gomMbs = _frameMbs;
        _severalSlices = settings.SliceMode != SliceMode.Single;
    }

    public int GomMbs => _gomMbs;
    private bool PerGom => _mode is not (RateMode.Off or RateMode.Buffer);

    private static int Div(long x, long y) => (int)(y == 0 ? x : (y / 2 + x) / y);
    private static long Div64(long x, long y) => y == 0 ? x : (y / 2 + x) / y;
    /// <summary>The macro with a float divisor.</summary>
    private static int DivFloat(int x, float y) => (int)(y == 0 ? x / (y + 1) : (y / 2 + x) / y);

    private static int ToQp(int step) =>
        step <= QStep[0] ? 0 : (int)(0.5 + (6 * MathF.Log(step * 1.0f / Percent) / Math.Log(2.0) + 4.0));

    /// <summary>Start of a picture that will be coded. Call it after the analysis.</summary>
    public void StartPicture(bool intra, SceneChange scene, long time)
    {
        switch (_mode)
        {
            case RateMode.Off:
                GlobalQp = 26;
                AverageQp = GlobalQp;
                return;
            case RateMode.Buffer:
                int minimum = _s.MinQp + (scene == SceneChange.Large ? 2 : scene == SceneChange.Medium ? 1 : 0);
                GlobalQp = Clip(GlobalQp - 1, minimum, _s.MaxQp);
                AverageQp = _minFrameQp = _maxFrameQp = GlobalQp;
                return;
        }
        _skippedInRow = 0;
        if (intra && _idrCount == 0) Reset();
        if (_gopIndex == VgopSize || intra) StartVgop();
        _gopIndex++;
        if (_mode == RateMode.Timestamp)
        {
            SetTargetFromBuffer(intra);
            _lastTime = time;
        }
        else
        {
            SetTarget(intra);
        }
        _gomQp = !_severalSlices && !(_mode == RateMode.Bitrate && intra);
        if (intra) SetIntraQp();
        else SetInterQp();
        _bitsPerMb = Div((long)_target * Percent, _frameMbs);
    }

    /// <summary>WELS_CLIP3: the lower limit wins.</summary>
    private static int Clip(int v, int min, int max) => v < min ? min : v > max ? max : v;

    private void Reset()
    {
        _intraComplexity = _intraMean = 0;
        _pictures = 0;
        _linear = _mean = 0;
        _fullness = _maxFullnessEven = _maxFullnessOdd = 0;
        _predictedBits = 0;
        _gopIndex = 0;
        _lastAllocated = _remaining = 0;
        GomSad.AsSpan().Clear();

        _bitsPerFrame = DivFloat(_s.Bitrate, _s.FrameRate);
        long bits = (long)_bitsPerFrame * Weight;
        _minBits = Div(bits * (Percent - ((Percent - VaryPercentage) >> 1)), Percent * Weight);
        _maxBits = Div(bits * 150, Percent * Weight);
        _bufferSize = Div((long)_s.Bitrate * 50, Percent);
        _maxBitsPerFrame = DivFloat(_s.MaxBitrate, _s.FrameRate);
        StartVgop();
    }

    /// <summary>Virtual GOP: eight pictures that share a budget.</summary>
    private void StartVgop()
    {
        _remaining -= (VgopSize - _gopIndex) * (_lastAllocated / VgopSize);
        if (_remaining < 0) _remaining += VgopSize * _bitsPerFrame;
        else _remaining = VgopSize * _bitsPerFrame;
        _lastAllocated = _remaining;
        _remainingWeights = VgopSize * Weight;
        _codedInVgop = 0;
        _gopIndex = 0;
    }

    private void SetTarget(bool intra)
    {
        _exceeded = false;
        if (intra)
        {
            _target = _bitsPerFrame * IdrRatio;
        }
        else
        {
            _target = _remainingWeights >= Weight ? Div((long)_remaining * Weight, _remainingWeights) : _remaining;
            if (_target <= 0 && _mode == RateMode.Bitrate && !_s.SkipFrames) _exceeded = true;
            _target = Clip(_target, _minBits, _maxBits);
        }
        _remainingWeights -= Weight;
    }

    private void SetTargetFromBuffer(bool intra)
    {
        int free = (int)(_bufferSize - _fullness);
        _exceeded = free <= 0;
        if (_exceeded)
        {
            _target = _minBits;
            return;
        }
        float rate = _s.FrameRate;
        int least = (int)(rate < 8 ? free * 1.0 / 4 : free * 2 / rate);
        double average = (double)_s.Bitrate / (double)rate;
        if (intra)
        {
            _target = Clip((int)(rate < IdrRatio + 1 ? average : average * IdrRatio), least, free * 3 / 4);
        }
        else
        {
            _target = Clip(Div(Weight * (int)average, Percent * 10 * 2), least, free / 2);
        }
    }

    private void SetIntraQp()
    {
        int pixels = _frameMbs * 256;
        double bpp = _s.FrameRate > 0.000001f ? (double)_s.Bitrate / (double)(_s.FrameRate * (_s.MbWidth * 16) * (_s.MbHeight * 16)) : 0.1;
        int size = pixels <= 28800 ? 0 : pixels <= 115200 ? 1 : pixels <= 460800 ? 2 : 3;
        ReadOnlySpan<double> limits = [0.25, 0.5, 0.75, 1.0, 0.1, 0.2, 0.3, 0.4, 0.03, 0.05, 0.09, 0.13, 0.01, 0.03, 0.06, 0.1];
        ReadOnlySpan<byte> initial = [34, 28, 26, 24, 22, 36, 30, 28, 26, 24, 36, 32, 30, 28, 26, 36, 34, 32, 30, 28];
        ReadOnlySpan<byte> highest = [40, 37, 36, 35, 34], lowest = [28, 25, 24, 23, 22];
        int i = 0;
        while (i < 4 && bpp > limits[size * 4 + i]) i++;
        int min = Clip(lowest[i], _s.MinQp, _s.MaxQp), max = Clip(highest[i], _s.MinQp, _s.MaxQp);

        if (_idrCount == 0)
        {
            _initialQp = initial[size * 5 + i];
        }
        else
        {
            _initialQp = ToQp(Div(_intraComplexity * Ratio(_intraMean), _target * Percent));
        }
        _initialQp = Clip(_initialQp, min, max);
        GlobalQp = _lastQp = _initialQp;
        _minFrameQp = Clip(GlobalQp - 3, min, max);
        _maxFrameQp = Clip(GlobalQp + 3, min, max);
    }

    /// <summary>Complexity relative to the pictures before, in percent.</summary>
    private long Ratio(long mean) => Math.Clamp(Div64(FrameComplexity * Percent, mean), 80, 120);

    private void SetInterQp()
    {
        int qp = _pictures == 0 ? _initialQp
            : _exceeded ? _lastQp + 3
            : ToQp(Div(_linear * Ratio(_mean), _target * Percent));
        _minFrameQp = Clip(_lastQp - 3, _s.MinQp, _s.MaxQp);
        _maxFrameQp = Clip(_lastQp + 5, _s.MinQp, _s.MaxQp);
        GlobalQp = _lastQp = Clip(qp, _minFrameQp, _maxFrameQp);
    }

    public void StartSlice(Slice slice)
    {
        slice.TotalQp = slice.TotalMbs = 0;
        slice.FrameBits = slice.GomBits = 0;
        slice.Gom = 0;
        slice.CalculatedQp = GlobalQp;
        if (PerGom) slice.TargetBits = Div((long)_bitsPerMb * slice.MbCount, Percent);
    }

    /// <summary>Sets the QP of a macroblock.</summary>
    public void StartMb(Slice slice, Mb mb, int bitPosition)
    {
        slice.BitPosition = bitPosition;
        int qp = GlobalQp;
        if (_gomQp && PerGom)
        {
            if (mb.Index % _gomMbs == 0)
            {
                if (mb.Index != slice.FirstMb)
                {
                    slice.Gom++;
                    UpdateGomQp(slice);
                }
                SetGomTarget(slice);
            }
            qp = slice.CalculatedQp;
        }
        mb.LumaQp = qp;
        mb.ChromaQp = Tables.ChromaQp[qp];
    }

    private void SetGomTarget(Slice slice)
    {
        int last = (slice.FirstMb + slice.MbCount - 1) / _gomMbs;
        int left = slice.TargetBits - slice.FrameBits;
        if (left <= 0)
        {
            slice.GomTargetBits = 0;
            return;
        }
        if (slice.Gom >= last)
        {
            slice.GomTargetBits = left;
            return;
        }
        int sum = 0;
        for (int i = slice.Gom + 1; i <= last; i++) sum += GomSad[i];
        slice.GomTargetBits = sum == 0 ? Div(left, last - slice.Gom) : Div((long)left * GomSad[slice.Gom + 1], sum);
    }

    private void UpdateGomQp(Slice slice)
    {
        long left = slice.TargetBits - slice.FrameBits;
        long expected = left + slice.GomBits - slice.GomTargetBits;
        if (left <= 0 || expected <= 0)
        {
            slice.CalculatedQp += 2;
        }
        else
        {
            long ratio = 10000 * left / (expected + 1);
            // The reference has a step of -2 above 11900 as well, after a test that is always true there.
            if (ratio < 8409) slice.CalculatedQp += 2;
            else if (ratio < 9439) slice.CalculatedQp++;
            else if (ratio > 10600) slice.CalculatedQp--;
        }
        slice.CalculatedQp = Clip(slice.CalculatedQp, _minFrameQp, _maxFrameQp);
        slice.GomBits = 0;
    }

    public void EndMb(Slice slice, Mb mb, int bitPosition)
    {
        int bits = bitPosition - slice.BitPosition;
        slice.FrameBits += bits;
        slice.GomBits += bits;
        if (bits <= 0) return;
        slice.TotalQp += mb.LumaQp;
        slice.TotalMbs++;
    }

    /// <summary>End of a coded picture of <paramref name="bytes"/> bytes, start codes included.</summary>
    public void EndPicture(bool intra, List<Slice> slices, int sliceCount, int bytes)
    {
        if (PerGom)
        {
            AverageQp = GlobalQp;
            if (!intra)
            {
                int qp = 0, mbs = 0;
                for (int i = 0; i < sliceCount; i++)
                {
                    qp += slices[i].TotalQp;
                    mbs += slices[i].TotalMbs;
                }
                if (mbs > 0) AverageQp = Div(Percent * qp, mbs * Percent);
            }
            _frameBits = bytes << 3;
            _lastQp = AverageQp;
            if (intra) UpdateIntraModel();
            else UpdateInterModel();
            _remaining -= _frameBits;
            if (_mode == RateMode.Timestamp) _fullness += _frameBits;
            else if (_s.SkipFrames) UpdateBuffer();
            _codedInVgop++;
        }
        _predictedBits = _predictedBits != 0 ? (int)(0.5 * _frameBits + (1 - 0.5) * _predictedBits) : _frameBits;
    }

    private void UpdateIntraModel()
    {
        long complexity = QStep[AverageQp] * (long)_frameBits;
        if (_idrCount == 0)
        {
            _intraComplexity = complexity;
            _intraMean = FrameComplexity;
        }
        else
        {
            _intraComplexity = Div64(80 * _intraComplexity + 20 * complexity, Percent);
            _intraMean = Div64(80 * _intraMean + 20 * FrameComplexity, Percent);
        }
        if (_idrCount < 255) _idrCount++;
    }

    private void UpdateInterModel()
    {
        long linear = QStep[AverageQp] * (long)_frameBits;
        if (_pictures == 0)
        {
            _linear = linear;
            _mean = (int)FrameComplexity;
        }
        else
        {
            _linear = Div64(80 * _linear + 20 * linear, Percent);
            _mean = Div64(80 * _mean + 20 * FrameComplexity, Percent);
        }
        if (_pictures < 255) _pictures++;
    }

    private void UpdateBuffer()
    {
        _fullness += _frameBits - _bitsPerFrame;
        _maxFullnessEven += _frameBits - _maxBitsPerFrame;
        _maxFullnessOdd += _frameBits - _maxBitsPerFrame;
        long predicted = (long)Math.Max(0, VgopSize - 1 - _codedInVgop) * _minBits - _remaining;
        double increase = predicted * 100.0 / (_bitsPerFrame * VgopSize) - 5.0;
        if ((_fullness > _bufferSize && AverageQp > _skipQp) || increase > VaryPercentage) _skip = true;
    }

    /// <summary>The windows start again with the next picture.</summary>
    public void RestartWindow() => _windowStarted = false;

    /// <summary>Keeps the windows over which the maximum bitrate is checked. Called for every input picture.</summary>
    public void UpdateWindow(long time)
    {
        if (_mode is not (RateMode.Quality or RateMode.Bitrate)) return;
        if (!_windowStarted)
        {
            _windowStarted = true;
            _windowStart = time;
            _fullness = _maxFullnessOdd = _maxFullnessEven = 0;
            _checkOdd = _checkEven = false;
        }
        _windowInterval = (int)(time - _windowStart);
        const int half = CheckWindow >> 1;
        if (_windowInterval >= half && !_windowReset)
        {
            _windowReset = true;
            _checkEven = _maxFullnessOdd > 0 && _maxFullnessOdd != _maxFullnessEven;
            _maxFullnessOdd = 0;
        }
        _windowIntervalShift = _windowInterval >= half ? _windowInterval - half : _windowInterval + half;
        if (_windowInterval >= CheckWindow || _windowInterval == 0)
        {
            _windowStart = time;
            _windowInterval = 0;
            _windowReset = false;
            _checkOdd = _maxFullnessEven > 0;
            _maxFullnessEven = 0;
        }
    }

    /// <summary>True when the picture should be dropped (if it is not an IDR picture).</summary>
    public bool ShouldSkip(long time)
    {
        if (_mode == RateMode.Timestamp) DrainBuffer(time);
        // The flag set by UpdateBuffer counts first; only without it is the maximum bitrate looked at.
        if (!_skip && _mode is RateMode.Quality or RateMode.Bitrate && _s.MaxBitrate != 0 && _s.SkipFrames) CheckMaximum();
        if (!_skip) return false;
        _lastTime = time;
        _skip = false;
        _skippedInRow++;
        return true;
    }

    private void CheckMaximum()
    {
        int targetSkips = (Div(_fullness, _bitsPerFrame) + 1) >> 1;
        int maxSkips = (Math.Max(Div(_maxFullnessEven, _maxBitsPerFrame), 0) + 1) >> 1;
        int available = Div((CheckWindow - _windowInterval) * (long)_s.MaxBitrate, 1000);
        int availableShift = Div((CheckWindow - _windowIntervalShift) * (long)_s.MaxBitrate, 1000);
        const int half = CheckWindow / 2;
        _skip = (_skippedInRow <= targetSkips && _fullness > _bufferSize)
            || (_skippedInRow <= maxSkips && _windowInterval > half && _maxFullnessEven + _predictedBits - available > 0)
            || (_windowInterval > half && _checkEven && _maxFullnessEven + _predictedBits - available + _maxBitsPerFrame > 0)
            || (_windowIntervalShift > half && _checkOdd && _maxFullnessOdd + _predictedBits - availableShift + _maxBitsPerFrame > 0);
    }

    private void DrainBuffer(long time)
    {
        int passed = _lastTime == 0 ? 0 : (int)(time - _lastTime);
        if (passed is < 0 or > 1000)
        {
            passed = (int)(1000.0 / _s.FrameRate);
            _lastTime = time - passed;
        }
        int sent = Math.Max((int)((double)_s.Bitrate * passed * 1.0E-3 + 0.5), 0);
        // 32 bit product in the reference.
        _bufferSize = Div(_s.Bitrate * 50, Percent);
        _fullness = Math.Max(-(_s.Bitrate / 4), _fullness - sent);
        if (!_s.SkipFrames) return;
        _skip = _fullness >= _bufferSize;
        if (_skip) _lastTime = time;
    }

    /// <summary>The picture was dropped.</summary>
    public void Skipped()
    {
        if (_mode is not (RateMode.Quality or RateMode.Bitrate)) return;
        _fullness = Math.Max(_fullness - _bitsPerFrame, 0);
        _maxFullnessEven -= _maxBitsPerFrame;
        _maxFullnessOdd -= _maxBitsPerFrame;
        _remaining += _bitsPerFrame;
    }
}
