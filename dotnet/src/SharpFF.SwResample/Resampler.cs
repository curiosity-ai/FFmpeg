// Port of libswresample/swresample.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.SwResample;

/// <summary>SwrContext: converts sample format, channel layout and sample rate.</summary>
public sealed class Resampler : IDisposable
{
    public const int MaxChannels = 64;
    private const int MaxStep = 16384;

    private readonly ChannelLayout _inLayout, _outLayout;
    private readonly SampleFormat _inFormat, _outFormat;
    private readonly int _inRate, _outRate;
    private ResamplerOptions _options;
    private Engine _engine;
    private long _outPts, _firstPts = FFConst.NoPts;
    private int _dropOutput;
    private float _async, _minCompensation, _maxSoftCompensation;

    public ChannelLayout OutLayout => _outLayout;
    public SampleFormat OutFormat => _outFormat;
    public int InRate => _inRate;
    public int OutRate => _outRate;
    /// <summary>SwrContext.int_sample_fmt.</summary>
    public SampleFormat InternalFormat { get; private set; }

    public Resampler(ChannelLayout inLayout, SampleFormat inFmt, int inRate, ChannelLayout outLayout, SampleFormat outFmt, int outRate, ResamplerOptions? options = null)
    {
        (_inLayout, _inFormat, _inRate, _outLayout, _outFormat, _outRate) = (inLayout, inFmt, inRate, outLayout, outFmt, outRate);
        _options = options ?? new();
        (_async, _minCompensation, _maxSoftCompensation) = (_options.Async, _options.MinCompensation, _options.MaxSoftCompensation);
        _engine = Init();
    }

    /// <summary>swr_init.</summary>
    private Engine Init()
    {
        var o = _options;
        if (_inFormat == SampleFormat.None || _outFormat == SampleFormat.None) throw SharpFFException.InvalidArgument("invalid sample format");
        if (_inRate <= 0 || _outRate <= 0) throw SharpFFException.InvalidArgument("invalid sample rate");
        if (_inLayout.Channels is <= 0 or > MaxChannels || _outLayout.Channels is <= 0 or > MaxChannels) throw SharpFFException.InvalidArgument("channel layout is invalid or unsupported");
        if (_outFormat == SampleFormat.Dsd && !(_inFormat == SampleFormat.Dsd && _inRate == _outRate && !o.ForceResample)) throw SharpFFException.InvalidArgument("Conversion to DSD is not supported");

        int used = o.ChannelMap?.Length ?? _inLayout.Channels;
        if (used is 0 or > MaxChannels) throw SharpFFException.InvalidArgument("invalid channel map");
        if (o.ChannelMap is { } map) foreach (int c in map) if (c >= _inLayout.Channels) throw SharpFFException.InvalidArgument($"Channel map selects channel {c} of {_inLayout.Channels} input channels");
        ChannelLayout inl = _inLayout, outl = _outLayout;
        if (o.UsedLayout is { } ul && ul.Channels != used) throw SharpFFException.InvalidArgument($"Used channel layout has {ul.Channels} channels, but {used} are used");
        // the layout of the used channels replaces that of the input only when that has another number of channels or is unknown
        if (inl.Channels != used || inl.Order == ChannelOrder.Unspecified) inl = o.UsedLayout is { Order: not ChannelOrder.Unspecified } u ? u : ChannelLayout.Default(used);
        if (outl.Order == ChannelOrder.Unspecified) outl = ChannelLayout.Default(outl.Channels);

        bool rematrix = outl != inl || o.RematrixVolume != 1.0 || o.Matrix is not null;
        if ((outl.Order == ChannelOrder.Unspecified || inl.Order == ChannelOrder.Unspecified) && used != outl.Channels && o.Matrix is null)
            throw SharpFFException.InvalidArgument($"Rematrix is needed between {inl} and {outl} but there is not enough information to do it");
        var matrix = rematrix ? new Rematrix(inl, outl, _outFormat, o) : null;
        bool mixing = matrix is { Mixing: true };
        if (mixing && _outFormat == SampleFormat.Dsd) throw SharpFFException.InvalidArgument("DSD channels can only be selected, not mixed");

        if (o.ResamplerEngine != 0) throw SharpFFException.InvalidArgument("Requested resampling engine is unavailable");
        bool resample = _outRate != _inRate || o.ForceResample;
        int ibps = _inFormat.BytesPerSample, obps = _outFormat.BytesPerSample;
        var fmt = o.InternalFormat;
        if (fmt == SampleFormat.None)
            fmt = _inFormat == SampleFormat.Dsd && _outFormat != SampleFormat.Dsd ? SampleFormat.FltP
                : ibps <= 2 && obps <= 2 && _outRate == _inRate || ibps + obps <= 3 || ibps <= 2 && !mixing && !resample ? SampleFormat.S16P
                : _inFormat.ToPacked() == SampleFormat.S32 && _outFormat.ToPacked() == SampleFormat.S32 && !mixing && !resample ? SampleFormat.S32P
                : ibps <= 4 ? SampleFormat.FltP : SampleFormat.DblP;
        if (fmt is not (SampleFormat.S16P or SampleFormat.S32P or SampleFormat.S64P or SampleFormat.FltP or SampleFormat.DblP))
            throw SharpFFException.InvalidArgument($"Requested sample format {fmt.Name} is not supported internally, s16p/s32p/s64p/fltp/dblp are supported");
        if (fmt == SampleFormat.S64P && resample) throw SharpFFException.InvalidArgument("Resampling only supported with internal s16p/s32p/fltp/dblp");
        if (o.Dither != DitherMethod.None && matrix is null) _ = new Rematrix(inl, outl, _outFormat, o); // C builds a matrix here only to fail on unsupported layouts

        if (o.FirstPts != FFConst.NoPts)
        {
            if (_async == 0 && _minCompensation >= float.MaxValue / 2) _async = 1;
            if (_firstPts == FFConst.NoPts) _firstPts = _outPts = o.FirstPts * _outRate;
        }
        else _firstPts = FFConst.NoPts;
        if (_async != 0)
        {
            if (_minCompensation >= float.MaxValue / 2) _minCompensation = 0.001f;
            if (_async > 1.0001) _maxSoftCompensation = (float)(_async / (double)_inRate);
        }

        InternalFormat = fmt;
        bool dither = o.Dither != DitherMethod.None && DitherApplies(_outFormat.ToPacked(), fmt, o);
        bool full = !resample && !dither && (_outFormat == SampleFormat.Dsd || matrix is null && o.ChannelMap is null) && (_inFormat != SampleFormat.Dsd || _outFormat is SampleFormat.Dsd or SampleFormat.Flt or SampleFormat.FltP);
        // a direct conversion runs on the input type, which holds every sample exactly
        if (full && _inFormat != SampleFormat.Dsd)
            fmt = _inFormat.ToPacked() switch { SampleFormat.U8 or SampleFormat.S16 => SampleFormat.S16P, SampleFormat.S32 => SampleFormat.S32P, SampleFormat.S64 => SampleFormat.S64P, SampleFormat.Flt => SampleFormat.FltP, _ => SampleFormat.DblP };
        var setup = new EngineSetup(inl, outl, _inFormat, _outFormat, fmt, _inLayout.Channels, used, _inRate, _outRate, matrix, resample, full, o);
        return fmt switch
        {
            SampleFormat.S16P => new Engine<short, Int16Ops>(setup),
            SampleFormat.S32P => new Engine<int, Int32Ops>(setup),
            SampleFormat.S64P => new Engine<long, Int64Ops>(setup),
            SampleFormat.FltP => new Engine<float, FloatOps>(setup),
            _ => new Engine<double, DoubleOps>(setup),
        };
    }

    private static bool DitherApplies(SampleFormat outFmt, SampleFormat inFmt, ResamplerOptions o) => Dither<short, Int16Ops>.Create(o, outFmt, inFmt, 1, 1) is not null;

    /// <summary>Converts a frame; null flushes the resampler. <paramref name="output"/> is allocated from the pool (SampleCount may be 0) and gets the
    /// properties of the input except for the timestamp, see <see cref="NextPts"/>.</summary>
    public void Convert(Frame? input, Frame output) => Convert(input, output, checked((int)_engine.GetOutSamples(input?.SampleCount ?? 0)));

    /// <summary>swr_convert with an output buffer of <paramref name="capacity"/> samples; what does not fit is kept for the next call.</summary>
    public void Convert(Frame? input, Frame output, int capacity) => Convert(input, false, output, capacity);

    /// <summary>swr_convert with in_count = 0 but without flushing: fetches output that did not fit before.</summary>
    public void Drain(Frame output, int capacity) => Convert(null, true, output, capacity);

    private void Convert(Frame? input, bool notFlush, Frame output, int capacity)
    {
        if (input is not null && (input.SampleFormat != _inFormat || input.ChannelLayout.Channels != _inLayout.Channels)) throw SharpFFException.InvalidArgument("input frame does not match the resampler configuration");
        output.AllocAudio(_outFormat, _outLayout, capacity, _outRate);
        if (input is not null)
        {
            output.CopyProps(input);
            (output.SampleRate, output.Pts) = (_outRate, FFConst.NoPts);
        }
        output.SampleCount = capacity;
        output.SampleCount = Run(input, input?.SampleCount ?? 0, notFlush, output, capacity);
    }

    /// <summary>
    /// swr_convert with frames that are already allocated: inCount samples from the start of <paramref name="input"/>, up to outCount samples to the start
    /// of <paramref name="output"/>. No input flushes, except with <paramref name="silence"/>, which feeds inCount zero samples.
    /// </summary>
    public int ConvertRaw(Frame? input, int inCount, bool silence, Frame? output, int outCount) => Run(input, inCount, silence, output, outCount);

    /// <summary>swr_convert.</summary>
    private int Run(Frame? input, int inCount, bool silence, Frame? output, int outCount)
    {
        while (_dropOutput > 0)
        {
            int n = _engine.Convert(input, inCount, silence, null, Math.Min(_dropOutput, MaxStep));
            if (input is not null) (input, silence) = (null, true);
            inCount = 0;
            if (n <= 0) return 0;
            _dropOutput -= n;
            if (_dropOutput == 0 && output is null) return 0;
        }
        int ret = _engine.Convert(input, inCount, silence, output, outCount);
        if (ret > 0) _outPts += ret * (long)_inRate;
        return ret;
    }

    /// <summary>swr_get_delay.</summary>
    public long GetDelay(long timeBase) => _engine.GetDelay(timeBase);

    /// <summary>swr_get_out_samples: upper bound of the output for the next inSamples input samples.</summary>
    public int GetOutSamples(int inSamples) => checked((int)_engine.GetOutSamples(inSamples));

    /// <summary>swr_drop_output.</summary>
    public void DropOutput(int count)
    {
        _dropOutput += count;
        if (_dropOutput > 0) Run(null, 0, true, null, 0);
    }

    /// <summary>swr_inject_silence.</summary>
    public void InjectSilence(int count)
    {
        for (; count > 0; count -= MaxStep) Run(null, Math.Min(count, MaxStep), true, null, 0);
    }

    /// <summary>swr_set_compensation.</summary>
    public void SetCompensation(int sampleDelta, int distance)
    {
        if (distance < 0 || distance == 0 && sampleDelta != 0) throw SharpFFException.InvalidArgument("invalid compensation");
        if (_outRate == _inRate && !_options.ForceResample)
        {
            _options = _options with { ForceResample = true };
            _engine = Init();
        }
        _engine.SetCompensation(sampleDelta, distance);
    }

    /// <summary>swr_next_pts: timestamp in units of 1/(in_rate*out_rate) of the next output sample; long.MinValue returns the current one.</summary>
    public long NextPts(long pts)
    {
        if (pts == long.MinValue) return _outPts;
        if (_firstPts == FFConst.NoPts) _outPts = _firstPts = pts;
        long unit = _inRate * (long)_outRate;
        if (_minCompensation >= float.MaxValue) return _outPts = pts - GetDelay(unit);
        long delta = pts - GetDelay(unit) - _outPts + _dropOutput * (long)_inRate;
        double fdelta = delta / (double)unit;
        if (Math.Abs(fdelta) > _minCompensation)
        {
            if (_outPts == _firstPts || Math.Abs(fdelta) > _options.MinHardCompensation)
            {
                if (delta > 0) InjectSilence((int)(delta / _outRate));
                else DropOutput((int)(-delta / _inRate));
            }
            else if (_options.SoftCompensationDuration != 0 && _maxSoftCompensation != 0)
            {
                int duration = (int)(_outRate * _options.SoftCompensationDuration);
                double max = _maxSoftCompensation / (_maxSoftCompensation < 0 ? -_inRate : 1);
                SetCompensation((int)(Math.Clamp((float)fdelta, (float)-max, (float)max) * duration), duration);
            }
        }
        return _outPts;
    }

    public void Dispose() { }
}
