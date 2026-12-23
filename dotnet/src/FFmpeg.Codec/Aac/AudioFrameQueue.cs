// Port of libavcodec/audio_frame_queue.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using FFmpeg.Util;

namespace FFmpeg.Codec.Aac;

/// <summary>Derives packet timestamps, durations and padding of an encoder with delay from its input frames.</summary>
internal sealed class AudioFrameQueue(Rational timeBase, int sampleRate, int initialPadding)
{
    private struct Entry
    {
        public long Pts;
        public int Duration;
    }

    private readonly Rational _sampleBase = new(1, sampleRate);
    private Entry[] _frames = new Entry[4];
    private int _count, _remainingDelay = initialPadding, _outputDelay = initialPadding;
    private bool _used;
    public int RemainingSamples { get; private set; } = initialPadding;
    public bool Empty => RemainingSamples == 0 || (!_used && _count == 0);

    public void Add(Frame f)
    {
        if (_count == _frames.Length) Array.Resize(ref _frames, _count * 2);
        ref Entry e = ref _frames[_count++];
        e.Duration = f.SampleCount + _remainingDelay;
        e.Pts = f.Pts == FFConst.NoPts ? FFConst.NoPts : MathUtil.RescaleQ(f.Pts, timeBase, _sampleBase) - _remainingDelay;
        _remainingDelay = 0;
        RemainingSamples += f.SampleCount;
        _used = true;
    }

    private long ToTimeBase(long samples) => samples == FFConst.NoPts ? samples : MathUtil.RescaleQ(samples, _sampleBase, timeBase);

    public void Remove(int samples, Packet pkt)
    {
        int frameSize = samples, removed = 0, i;
        long pts = _used ? _frames[0].Pts : FFConst.NoPts;
        pkt.Pts = ToTimeBase(pts);
        for (i = 0; samples != 0 && i < _count; i++)
        {
            ref Entry e = ref _frames[i];
            int n = Math.Min(e.Duration, samples);
            e.Duration -= n;
            samples -= n;
            removed += n;
            if (e.Pts != FFConst.NoPts) e.Pts += n;
        }
        RemainingSamples -= removed;
        if (i > 0 && _frames[i - 1].Duration != 0) i--;
        _count -= i;
        _frames.AsSpan(i, _count).CopyTo(_frames);
        if (samples != 0 && _frames[0].Pts != FFConst.NoPts) _frames[0].Pts += samples;

        int discard = frameSize - removed;
        pkt.Duration = ToTimeBase(removed);
        if (pkt.Pts != FFConst.NoPts && (Int128)timeBase.Num * sampleRate <= timeBase.Den)
            pkt.Duration = ToTimeBase(pts + removed) - pkt.Pts;
        if (_outputDelay <= 0 && discard <= 0) return;
        var side = new byte[10];
        if (_outputDelay != 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(side, Math.Min(_outputDelay, removed));
            _outputDelay = Math.Max(_outputDelay - removed, 0);
        }
        BinaryPrimitives.WriteInt32LittleEndian(side.AsSpan(4), discard);
        pkt.SetSideData(PacketSideDataType.SkipSamples, side);
    }
}
