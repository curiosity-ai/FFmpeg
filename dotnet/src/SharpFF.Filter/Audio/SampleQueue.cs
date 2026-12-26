// Port of the sample queue of libavfilter/avfilter.c: ff_inlink_consume_samples (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>Frames waiting on an audio input that are taken out in blocks of a given size.</summary>
internal sealed class SampleQueue(FilterGraph graph, Link link) : IDisposable
{
    private readonly List<Frame> _frames = [];
    private int _skipped;

    public int Count { get; private set; }
    /// <summary>Samples of the first frame.</summary>
    public int NextFrame => _frames[0].SampleCount - _skipped;
    public int Frames => _frames.Count;
    /// <summary>Frame number <paramref name="i"/>; the first one may have been used in part.</summary>
    public Frame Peek(int i) => _frames[i];

    public void Add(Frame f)
    {
        _frames.Add(f);
        Count += f.SampleCount;
    }

    private Frame Dequeue()
    {
        var f = _frames[0];
        _frames.RemoveAt(0);
        return f;
    }

    /// <summary>ff_inlink_consume_frame.</summary>
    public Frame? TakeFrame()
    {
        if (_frames.Count == 0) return null;
        if (_skipped > 0) return Take(NextFrame, false);
        var f = Dequeue();
        Count -= f.SampleCount;
        return f;
    }

    /// <summary>Takes <paramref name="n"/> samples, or what is left when <paramref name="eof"/> is set; null when there are not enough.</summary>
    public Frame? Take(int n, bool eof) => Take(n, n, eof);

    /// <summary>Takes whole frames up to <paramref name="max"/> samples, or exactly max when those are fewer than <paramref name="min"/>.</summary>
    public Frame? Take(int min, int max, bool eof)
    {
        if (_frames.Count == 0) return null;
        if (Count < min)
        {
            if (!eof) return null;
            min = Count;
        }
        var first = _frames[0];
        if (_skipped == 0 && first.SampleCount >= min && first.SampleCount <= max)
        {
            Count -= first.SampleCount;
            return Dequeue();
        }
        int n = 0;
        for (int i = 0; i < _frames.Count; i++)
        {
            int k = _frames[i].SampleCount - (i == 0 ? _skipped : 0);
            if (n + (long)k > max)
            {
                if (n < min) n = max;
                break;
            }
            n += k;
        }
        Count -= n;
        var r = graph.NewFrame();
        r.AllocAudio(link.SampleFormat, link.Layout, n, link.SampleRate);
        r.CopyProps(first);
        int unit = link.SampleFormat.BytesPerSample * (link.SampleFormat.IsPlanar ? 1 : link.Layout.Channels);
        for (int p = 0; p < n;)
        {
            var f = _frames[0];
            int k = Math.Min(n - p, f.SampleCount - _skipped);
            for (int c = 0; c < f.PlaneCount; c++) f.AudioData(c).Slice(_skipped * unit, k * unit).CopyTo(r.AudioData(c)[(p * unit)..]);
            p += k;
            _skipped += k;
            if (_skipped == f.SampleCount)
            {
                graph.Recycle(Dequeue());
                _skipped = 0;
            }
            else if (f.Pts != FFConst.NoPts) f.Pts += MathUtil.RescaleQ(k, new(1, link.SampleRate), link.TimeBase);
        }
        return r;
    }

    public void Dispose()
    {
        foreach (var f in _frames) f.Dispose();
        _frames.Clear();
    }
}
