// Port of libavcodec/audio_frame_queue.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>AudioFrameQueue: timestamps of audio encoders with delay.</summary>
internal sealed class AudioFrameQueue(int sampleRate, Rational timeBase, int initialPadding)
{
    private readonly List<(long Pts, int Duration)> _frames = [];
    private long _stale = FFConst.NoPts;
    private int _remainingDelay = initialPadding, _outputDelay = initialPadding;

    public int RemainingSamples { get; private set; } = initialPadding;
    public int Count => _frames.Count;
    /// <summary>False until the first frame was added.</summary>
    public bool Used { get; private set; }

    private Rational SampleTb => new(1, sampleRate);
    private long ToTimeBase(long samples) => samples == FFConst.NoPts ? samples : MathUtil.RescaleQ(samples, SampleTb, timeBase);

    /// <summary>ff_af_queue_add.</summary>
    public void Add(Frame f)
    {
        int n = f.SampleCount;
        if (f.SideData is { } l)
            foreach (var s in l) // AV_FRAME_DATA_SKIP_SAMPLES
                if (s.Type == 9 && s.Data.Length >= 10 && BinaryPrimitives.ReadInt32LittleEndian(s.Data.AsSpan(4)) is > 0 and var d && d < n) n -= d;
        Add(f.Pts, n);
    }

    public void Add(long framePts, int n)
    {
        long pts = framePts == FFConst.NoPts ? framePts : MathUtil.RescaleQ(framePts, timeBase, SampleTb) - _remainingDelay;
        if (pts != FFConst.NoPts && _frames.Count > 0 && _frames[^1].Pts >= pts) Log.Warn("Queue input is backward in time");
        _frames.Add((pts, n + _remainingDelay));
        _remainingDelay = 0;
        RemainingSamples += n;
        Used = true;
    }

    /// <summary>ff_af_queue_remove: sets pts, duration and the skip side data of pkt.</summary>
    public void Remove(int samples, Packet pkt)
    {
        int frameSize = samples, removed = 0, i;
        long outPts = _frames.Count > 0 ? _frames[0].Pts : _stale;
        pkt.Pts = ToTimeBase(outPts);
        for (i = 0; samples > 0 && i < _frames.Count; i++)
        {
            var (pts, duration) = _frames[i];
            int n = Math.Min(duration, samples);
            samples -= n;
            removed += n;
            _frames[i] = (pts == FFConst.NoPts ? pts : pts + n, duration - n);
        }
        RemainingSamples -= removed;
        if (i > 0 && _frames[i - 1].Duration > 0) i--;
        // C looks at the first array element even when the queue is empty.
        if (i == _frames.Count && i > 0) _stale = _frames[0].Pts;
        _frames.RemoveRange(0, i);
        if (samples > 0 && _stale != FFConst.NoPts) _stale += samples;

        pkt.Duration = ToTimeBase(removed);
        if ((Int128)timeBase.Num * sampleRate <= timeBase.Den && pkt.Pts != FFConst.NoPts && outPts <= long.MaxValue - removed)
            pkt.Duration = ToTimeBase(outPts + removed) - pkt.Pts;
        int padding = frameSize - removed;
        if (_outputDelay <= 0 && padding <= 0) return;
        var side = new byte[10];
        if (_outputDelay > 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(side, Math.Min(_outputDelay, removed));
            _outputDelay -= Math.Min(_outputDelay, removed);
        }
        if (padding > 0) BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(4), padding);
        pkt.SetSideData(PacketSideDataType.SkipSamples, side);
    }
}
