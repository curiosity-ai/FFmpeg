// Port of libavfilter/f_loop.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Filter;

/// <summary>AVAudioFifo: grows as needed.</summary>
internal sealed class ByteFifo(int planes, int unit)
{
    private readonly byte[][] _data = [.. Enumerable.Range(0, planes).Select(static _ => Array.Empty<byte>())];
    private int _head;
    public int Count { get; private set; }

    public void Write(Frame f, int n)
    {
        long end = _head + (long)Count + n;
        if (end * unit > Array.MaxLength) throw new SharpFFException(ErrorCode.Failed, "too many samples to keep");
        for (int p = 0; p < _data.Length; p++)
        {
            if (end * unit > _data[p].Length) Array.Resize(ref _data[p], (int)Math.Min(Array.MaxLength, Math.Max(8192L * unit, 2 * end * unit)));
            f.AudioData(p)[..(n * unit)].CopyTo(_data[p].AsSpan((_head + Count) * unit));
        }
        Count += n;
    }

    public void Drain(int n)
    {
        n = Math.Min(n, Count);
        Count -= n;
        _head = Count == 0 ? 0 : _head + n;
    }

    public int Peek(Frame f, int n, int offset)
    {
        n = Math.Min(n, Count - offset);
        for (int p = 0; p < _data.Length; p++) _data[p].AsSpan((_head + offset) * unit, n * unit).CopyTo(f.AudioData(p));
        return n;
    }
}

public sealed class LoopFilter : ActivateFilter
{
    private readonly List<Frame> _frames = [];
    private int _count, _current, _loop;
    private long _size, _start, _time, _timePts = FFConst.NoPts, _duration, _offset, _eofPts;
    private bool _eof;

    protected internal override void Init()
    {
        (_loop, _size, _start, _time) = (Options.I("loop"), Options.L("size"), Options.L("start"), Options.L("time"));
        if (_size == 0) Log.Warn($"[{Instance} @ 0x0] Number of frames to loop is not set!");
    }

    private void Free()
    {
        foreach (var f in _frames) Graph.Recycle(f);
        _frames.Clear();
    }

    private void Push()
    {
        var f = Clone(_frames[_current]);
        f.Pts = unchecked(f.Pts + _offset);
        Send(0, f);
        if (++_current < _count) return;
        _current = 0;
        _offset += _duration;
        if (_loop > 0) _loop--;
        if (_loop == 0) Free();
    }

    protected override bool Activate()
    {
        if (_time != long.MaxValue && MathUtil.RescaleQ(_time, Rational.TimeBaseQ, In.TimeBase) is var t && (_timePts == FFConst.NoPts || t < _timePts)) _timePts = t;
        if (!_eof && (_count < _size || _loop == 0 || _size == 0) && TakeFrame(0) is { } f)
        {
            if ((_start >= 0 && TakenFrames(0) >= _start || _timePts != FFConst.NoPts && f.Pts >= _timePts) && _size > 0 && _loop != 0)
            {
                _frames.Add(Clone(f));
                _count++;
                _duration += f.Duration != 0 ? f.Duration : MathUtil.RescaleQ(1, Out.FrameRate.Invert(), Out.TimeBase);
                _offset = _duration;
            }
            else f.Pts = unchecked(f.Pts + _offset - _duration);
            Send(0, f);
            return true;
        }
        if (!_eof && Ended(0, out _eofPts)) (_size, _eof) = (_count, true);
        if (_eof && (_loop == 0 || _size == 0))
        {
            SendEof(0, unchecked(_eofPts + _offset));
            Free();
            return false;
        }
        if (_loop == 0 || _size == 0 || _count != _size) return false;
        Push();
        Produced();
        return false;
    }

    public override void Dispose()
    {
        foreach (var f in _frames) f.Dispose();
        base.Dispose();
    }
}

public sealed class AudioLoopFilter : ActivateFilter
{
    private ByteFifo _fifo = null!, _left = null!;
    private int _loop;
    private long _size, _start, _time, _timePts = FFConst.NoPts, _pts, _count, _current, _ignored, _taken;
    private bool _eof;

    public AudioLoopFilter() => (InputTypes, OutputTypes) = ([MediaType.Audio], [MediaType.Audio]);

    protected internal override void Init()
    {
        (_loop, _size, _start, _time) = (Options.I("loop"), Options.L("size"), Options.L("start"), Options.L("time"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        bool planar = l.SampleFormat.IsPlanar;
        int unit = l.SampleFormat.BytesPerSample * (planar ? 1 : l.Layout.Channels), planes = planar ? l.Layout.Channels : 1;
        (_fifo, _left) = (new(planes, unit), new(planes, unit));
        if (_size == 0) Log.Warn($"[{Instance} @ 0x0] Number of samples to loop is not set!");
    }

    private long Ticks(long samples) => MathUtil.RescaleQ(samples, new(1, Out.SampleRate), Out.TimeBase);

    private void Emit(ByteFifo from, int n, int offset)
    {
        if (n <= 0 || offset >= from.Count) throw SharpFFException.InvalidArgument("aloop: the loop holds no samples");
        n = Math.Min(n, from.Count - offset);
        var f = NewAudio(Out, n);
        from.Peek(f, n, offset);
        f.Pts = _pts;
        _pts += Ticks(n);
        Send(0, f);
    }

    /// <summary>arequest_frame; true when a frame was sent.</summary>
    private bool Push()
    {
        if (_size == 0 || _count < _size || _loop == 0)
        {
            if (_loop != 0 || _left.Count == 0) return false;
            Emit(_left, _left.Count, 0);
            _left.Drain(_left.Count);
            return true;
        }
        long pos = _current;
        int n = (int)Math.Min(Math.Min(1024, _count - pos), _fifo.Count - pos);
        _current += n;
        if (_current >= _count)
        {
            _current = 0;
            if (_loop > 0) _loop--;
        }
        Emit(_fifo, n, (int)pos);
        return true;
    }

    protected override bool Activate()
    {
        if (_time != long.MaxValue && MathUtil.RescaleQ(_time, Rational.TimeBaseQ, In.TimeBase) is var t && (_timePts == FFConst.NoPts || t < _timePts)) _timePts = t;
        if (Push())
        {
            Produced();
            return false;
        }
        if (TakeFrame(0) is { } f)
        {
            Receive(f);
            return true;
        }
        if (!Ended(0, out long pts)) return false;
        if (!_eof)
        {
            (_size, _eof) = (_count, true);
            if (Push())
            {
                Produced();
                return false;
            }
        }
        SendEof(0, pts);
        return false;
    }

    private void Receive(Frame f)
    {
        int n = f.SampleCount;
        _taken += n;
        if ((_start >= 0 && _ignored + n > _start || _timePts != FFConst.NoPts && f.Pts >= _timePts) && _size > 0 && _loop != 0)
        {
            int written = (int)Math.Min(n, _size - _count), drain = 0;
            if (_start < 0) _start = _taken - written;
            _fifo.Write(f, written);
            if (_count == 0)
            {
                drain = (int)Math.Max(0, _start - _ignored);
                _fifo.Drain(drain);
                _pts = unchecked(f.Pts + Ticks(_start - _ignored));
            }
            _count += written - drain;
            if (_count == _size && n > written)
            {
                _left.Write(f, n);
                _left.Drain(written);
            }
            f.SampleCount = written;
            _pts += Ticks(written);
        }
        else
        {
            _ignored += n;
            f.Pts = _pts;
            _pts += Ticks(n);
        }
        Send(0, f);
    }
}
