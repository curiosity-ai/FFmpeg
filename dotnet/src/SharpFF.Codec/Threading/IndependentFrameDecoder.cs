// Frame threading for codecs whose packets are decoded independently of each other; as pthread_frame.c does it (LGPL-2.1-or-later).
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Threading;

/// <summary>Finds out which packets of a codec with state between packets can be decoded without the ones before.</summary>
internal interface IPacketAnalyzer
{
    /// <summary>
    /// True if a new decoder and one that has decoded any of the packets before this one give the same result for it. Called for every
    /// packet in order until the first false; from then on the packets are decoded one after the other.
    /// </summary>
    bool IsIndependent(Packet packet);
}

/// <summary>One single threaded decoder instance per worker; packets are dealt out in turn and their frames returned in order.</summary>
internal sealed class IndependentFrameDecoder : Decoder
{
    /// <summary>A decoder and how many of the packets given to it are done.</summary>
    private sealed class Instance(Decoder decoder)
    {
        public readonly Decoder Decoder = decoder;
        public readonly RowProgress Done = new();
        public int Given;
    }

    private sealed class Worker(IndependentFrameDecoder owner) : FrameJob
    {
        public readonly Packet Packet = new();
        public readonly CodecParameters Par = new();
        public Rational TimeBase;
        private readonly Queue<Frame> _frames = new();
        private readonly Stack<Frame> _free = new();
        private Instance _on = null!;
        private int _ticket;

        public void Start(Instance on)
        {
            _on = on;
            _ticket = on.Given++;
            owner.SubmitJob(this);
        }

        protected internal override void Run()
        {
            _on.Done.Await(_ticket - 1);
            var d = _on.Decoder;
            d.PacketTimeBase = TimeBase;
            try { d.Send(Packet); }
            finally
            {
                while (true)
                {
                    if (!_free.TryPop(out var f)) f = new();
                    if (!d.TryReceive(f))
                    {
                        _free.Push(f);
                        break;
                    }
                    _frames.Enqueue(f);
                }
                Par.CopyFrom(d.Par);
            }
        }

        protected internal override void Finish()
        {
            Packet.Unref();
            _on.Done.Report(_ticket);
        }

        protected internal override void Collect()
        {
            owner.Par.CopyFrom(Par);
            while (_frames.TryDequeue(out var f))
            {
                var o = owner.NewFrame();
                o.MoveFrom(f);
                _free.Push(f);
                if (owner._guess) o.BestEffortTimestamp = owner._pts.Guess(o.Pts, o.PktDts);
                owner.Output(o);
            }
        }
    }

    private readonly Worker[] _workers;
    private readonly Instance[] _decoders;
    private readonly IPacketAnalyzer? _analyzer;
    private readonly bool _guess;
    private PtsCorrection _pts = new();
    private bool _serial;
    private int _next, _serialOn;

    public IndependentFrameDecoder(DecoderInfo info, CodecParameters par, CodecOptions options) : base(par, options)
    {
        var single = new CodecOptions();
        foreach (var (k, v) in options) single[k] = v;
        single["threads"] = "1";
        _workers = new Worker[options.Threads];
        _decoders = new Instance[_workers.Length];
        for (int i = 0; i < _workers.Length; i++) (_workers[i], _decoders[i]) = (new(this), new(info.Create(par, single)));
        _analyzer = info.Analyzer?.Invoke(par);
        _guess = _decoders[0].Decoder is CPort.CDecoder;
        Par.CopyFrom(_decoders[0].Decoder.Par);
        UseFrameThreads(_workers.Length);
    }

    public override (int Width, int Height) CodedSize => _decoders[0].Decoder.CodedSize;

    protected override void Decode(Packet packet)
    {
        // as many packets are in flight as there are workers, so the next one in turn has ended and been collected
        var w = _workers[_next];
        if (!_serial && _analyzer is not null && !_analyzer.IsIndependent(packet))
            (_serial, _serialOn) = (true, (_next + _workers.Length - 1) % _workers.Length); // the decoder that got the packet before
        int on = _serial ? _serialOn : _next;
        _next = (_next + 1) % _workers.Length;
        w.TimeBase = PacketTimeBase;
        w.Packet.Ref(packet);
        w.Start(_decoders[on]);
    }

    protected override void ResetState()
    {
        foreach (var d in _decoders) d.Decoder.Flush();
        _pts = new();
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var d in _decoders) d.Decoder.Dispose();
        base.Dispose(disposing);
    }
}
