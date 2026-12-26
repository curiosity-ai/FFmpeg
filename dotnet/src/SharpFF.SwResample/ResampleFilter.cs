// Port of the frame handling of libavfilter/af_aresample.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.SwResample;

/// <summary>The aresample filter: resamples frames with the same output frame sizes and timestamps as C. Output timestamps are in 1/OutRate.</summary>
/// <param name="pool">Empty frame objects to reuse; the consumer pushes them back.</param>
public sealed class ResampleFilter(Resampler swr, Stack<Frame> pool) : IDisposable
{
    private bool _moreData;

    public Resampler Resampler => swr;

    /// <summary>Converts one frame whose Pts is in <paramref name="timeBase"/> and queues the results. Ownership of the queued frames goes to the caller.</summary>
    public void Send(Frame input, Rational timeBase, Queue<Frame> output)
    {
        while (_moreData) if (!FetchFrame(false, output)) _moreData = false;
        int nOut = (int)(input.SampleCount * ((double)swr.OutRate / swr.InRate)) + 32;
        long delay = swr.GetDelay(swr.OutRate);
        if (delay > 0) nOut += (int)Math.Min(delay, Math.Max(4096, nOut));
        long pts = FFConst.NoPts;
        if (input.Pts != FFConst.NoPts)
            pts = RoundedDiv(swr.NextPts(MathUtil.Rescale(input.Pts, timeBase.Num * (long)swr.OutRate * swr.InRate, timeBase.Den)), swr.InRate);
        var f = NewFrame();
        swr.Convert(input, f, nOut);
        if (f.SampleCount == 0) { f.Unref(); pool.Push(f); return; }
        f.Pts = pts;
        f.Duration = f.SampleCount;
        _moreData = f.SampleCount == nOut;
        output.Enqueue(f);
    }

    public void SendEof(Queue<Frame> output)
    {
        while (_moreData) if (!FetchFrame(false, output)) _moreData = false;
        while (FetchFrame(true, output)) { }
    }

    /// <summary>flush_frame.</summary>
    private bool FetchFrame(bool final, Queue<Frame> output)
    {
        var f = NewFrame();
        long pts = RoundedDiv(swr.NextPts(long.MinValue), swr.InRate);
        if (final) swr.Convert(null, f, 4096);
        else swr.Drain(f, 4096);
        if (f.SampleCount == 0) { f.Unref(); pool.Push(f); return false; }
        f.Pts = pts;
        f.Duration = f.SampleCount;
        output.Enqueue(f);
        return true;
    }

    private Frame NewFrame() => pool.TryPop(out var f) ? f : new Frame();

    private static long RoundedDiv(long a, long b) => (a >= 0 ? a + (b >> 1) : a - (b >> 1)) / b;

    public void Dispose() => swr.Dispose();
}
