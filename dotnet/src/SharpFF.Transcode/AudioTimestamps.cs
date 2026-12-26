// Port of audio_ts_process from fftools/ffmpeg_dec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>Turns decoded audio timestamps into gapless ones in units of samples.</summary>
internal sealed class AudioTimestamps
{
    private int _lastRate;
    private Rational _lastTb = new(1, 1);
    private long _lastPts = FFConst.NoPts, _lastDuration, _delta = FFConst.NoPts;

    /// <summary>End of the last frame in <see cref="TimeBase"/> units, or NoPts.</summary>
    public long End => _lastPts == FFConst.NoPts ? FFConst.NoPts : _lastPts + _lastDuration;
    public Rational TimeBase => _lastTb;

    /// <summary>Converts frame.Pts from <paramref name="tb"/> to 1/SampleRate.</summary>
    public void Process(Frame f, Rational tb)
    {
        var filterTb = new Rational(1, f.SampleRate);
        var t = UpdateRate(f.SampleRate, tb);
        long pred = _lastPts == FFConst.NoPts ? 0 : _lastPts + _lastDuration;
        if (f.Pts == FFConst.NoPts) (f.Pts, tb) = (pred, t);
        else if (_lastPts != FFConst.NoPts && f.Pts > MathUtil.RescaleQRnd(pred, t, tb, Rounding.Up)) _delta = FFConst.NoPts;
        f.Pts = MathUtil.RescaleDelta(tb, f.Pts, t, f.SampleCount, ref _delta, t);
        _lastPts = f.Pts;
        _lastDuration = MathUtil.RescaleQ(f.SampleCount, filterTb, t);
        f.Pts = MathUtil.RescaleQ(f.Pts, t, filterTb);
        f.Duration = f.SampleCount;
        f.TimeBase = filterTb;
    }

    private Rational UpdateRate(int rate, Rational frameTb)
    {
        if (rate == _lastRate) return _lastTb;
        int prev = _lastTb.Den;
        long gcd = MathUtil.Gcd(prev, rate);
        var t = new Rational(1, prev / gcd >= int.MaxValue / rate ? 28224000 : (int)(prev / gcd * rate));
        if (frameTb.Num == 1 && frameTb.Den > t.Den && frameTb.Den % t.Den == 0) t = frameTb;
        if (_lastPts != FFConst.NoPts) _lastPts = MathUtil.RescaleQ(_lastPts, _lastTb, t);
        _lastDuration = MathUtil.RescaleQ(_lastDuration, _lastTb, t);
        (_lastTb, _lastRate) = (t, rate);
        return t;
    }
}
