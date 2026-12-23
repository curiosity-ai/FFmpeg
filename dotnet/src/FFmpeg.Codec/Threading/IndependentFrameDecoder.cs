// Frame threading for codecs whose packets are decoded independently of each other; as pthread_frame.c does it (LGPL-2.1-or-later).
using FFmpeg.Util;

namespace FFmpeg.Codec.Threading;

/// <summary>One single threaded decoder instance per worker; packets are dealt out in turn and their frames returned in order.</summary>
internal sealed class IndependentFrameDecoder : Decoder
{
    private sealed class Worker(IndependentFrameDecoder owner, Decoder decoder) : FrameJob
    {
        public readonly Decoder Decoder = decoder;
        public readonly Packet Packet = new();
        protected internal override void Run() => Decoder.Send(Packet);
        protected internal override void Finish() => Packet.Unref();
        protected internal override void Collect() => owner.Take(Decoder);
    }

    private readonly Worker[] _workers;
    private int _next;

    public IndependentFrameDecoder(DecoderInfo info, CodecParameters par, CodecOptions options) : base(par, options)
    {
        var single = new CodecOptions();
        foreach (var (k, v) in options) single[k] = v;
        single["threads"] = "1";
        _workers = new Worker[options.Threads];
        for (int i = 0; i < _workers.Length; i++) _workers[i] = new(this, info.Create(par, single));
        Par.CopyFrom(_workers[0].Decoder.Par);
        UseFrameThreads(_workers.Length);
    }

    /// <summary>The instances have already dropped the frames of discarded packets.</summary>
    protected override bool ReordersFrames => true;

    protected override void Decode(Packet packet)
    {
        // as many packets are in flight as there are workers, so the next one in turn has ended and been collected
        var w = _workers[_next];
        _next = (_next + 1) % _workers.Length;
        w.Decoder.PacketTimeBase = PacketTimeBase;
        w.Packet.Ref(packet);
        SubmitJob(w);
    }

    private void Take(Decoder d)
    {
        Par.CopyFrom(d.Par);
        while (true)
        {
            var f = NewFrame();
            if (!d.TryReceive(f))
            {
                Recycle(f);
                return;
            }
            Output(f);
        }
    }

    protected override void ResetState()
    {
        foreach (var w in _workers) w.Decoder.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var w in _workers) w.Decoder.Dispose();
        base.Dispose(disposing);
    }
}
