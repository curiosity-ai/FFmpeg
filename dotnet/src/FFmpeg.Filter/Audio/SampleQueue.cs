// Port of the sample queue of libavfilter/avfilter.c: ff_inlink_consume_samples (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>Frames waiting on an audio input that are taken out in blocks of a given size.</summary>
internal sealed class SampleQueue(FilterGraph graph, Link link)
{
    private readonly Queue<Frame> _frames = new();
    private int _skipped;

    public int Count { get; private set; }
    /// <summary>Samples of the first frame.</summary>
    public int NextFrame => _frames.Peek().SampleCount - _skipped;

    public void Add(Frame f)
    {
        _frames.Enqueue(f);
        Count += f.SampleCount;
    }

    /// <summary>Takes <paramref name="n"/> samples, or what is left when <paramref name="eof"/> is set; null when there are not enough.</summary>
    public Frame? Take(int n, bool eof)
    {
        if (Count < n) n = eof ? Count : 0;
        if (n == 0) return null;
        Count -= n;
        var first = _frames.Peek();
        if (_skipped == 0 && first.SampleCount == n) return _frames.Dequeue();
        var r = graph.NewFrame();
        r.AllocAudio(link.SampleFormat, link.Layout, n, link.SampleRate);
        r.CopyProps(first);
        int unit = link.SampleFormat.BytesPerSample * (link.SampleFormat.IsPlanar ? 1 : link.Layout.Channels);
        for (int p = 0; p < n;)
        {
            var f = _frames.Peek();
            int k = Math.Min(n - p, f.SampleCount - _skipped);
            for (int c = 0; c < f.PlaneCount; c++) f.AudioData(c).Slice(_skipped * unit, k * unit).CopyTo(r.AudioData(c)[(p * unit)..]);
            p += k;
            _skipped += k;
            if (_skipped == f.SampleCount)
            {
                graph.Recycle(_frames.Dequeue());
                _skipped = 0;
            }
            else if (f.Pts != FFConst.NoPts) f.Pts += MathUtil.RescaleQ(k, new(1, link.SampleRate), link.TimeBase);
        }
        return r;
    }
}
