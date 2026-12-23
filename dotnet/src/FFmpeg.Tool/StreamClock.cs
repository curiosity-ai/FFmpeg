// Port of ist_dts_update (fftools/ffmpeg_demux.c), the timestamp part of of_streamcopy (ffmpeg_mux.c) and audio_ts_process
// (ffmpeg_dec.c) (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>Per input stream timestamp estimation of the ffmpeg CLI for packets and audio frames without timestamps.</summary>
internal sealed class StreamClock(MediaStream st)
{
    // packets, in AV_TIME_BASE units
    private bool _sawFirst;
    private long _dts, _nextDts = FFConst.NoPts;
    // decoded audio, in units of _frameTb
    private long _lastFramePts = FFConst.NoPts, _lastDuration, _rescaleLast = FFConst.NoPts;
    private int _sampleRate;
    private Rational _frameTb = new(1, 1);

    /// <summary>Call for every packet that is stream copied: fills in missing timestamps.</summary>
    public void FixCopiedPacket(Packet p)
    {
        var par = st.Par;
        if (!_sawFirst)
        {
            _dts = st.AvgFrameRate.Num != 0 ? -MathUtil.RescaleQ(par.VideoDelay, st.AvgFrameRate.Invert(), Rational.TimeBaseQ) : 0;
            if (p.Pts != FFConst.NoPts) _dts += MathUtil.RescaleQ(p.Pts, st.TimeBase, Rational.TimeBaseQ);
            _sawFirst = true;
        }
        if (_nextDts == FFConst.NoPts) _nextDts = _dts;
        if (p.Dts != FFConst.NoPts) _nextDts = MathUtil.RescaleQ(p.Dts, st.TimeBase, Rational.TimeBaseQ);
        _dts = _nextDts;
        if (par.CodecType == MediaType.Audio)
            _nextDts += par.SampleRate != 0 ? 1_000_000L * par.FrameSize / par.SampleRate : MathUtil.RescaleQ(p.Duration, st.TimeBase, Rational.TimeBaseQ);
        else if (par.CodecType == MediaType.Video)
            _nextDts += p.Duration != 0 ? MathUtil.RescaleQ(p.Duration, st.TimeBase, Rational.TimeBaseQ)
                : par.FrameRate.Num != 0 ? MathUtil.RescaleQ(1, par.FrameRate.Invert(), Rational.TimeBaseQ) : 0;

        if (p.Dts == FFConst.NoPts) p.Dts = MathUtil.RescaleQ(_dts, Rational.TimeBaseQ, st.TimeBase);
        else if (par.CodecType == MediaType.Audio) p.Pts = p.Dts;
        if (p.Pts == FFConst.NoPts && par.VideoDelay == 0) p.Pts = p.Dts; // compute_muxer_pkt_fields
    }

    /// <summary>audio_ts_process: converts the frame's timestamp to 1/sample rate, predicting missing ones.</summary>
    public void FixAudioFrame(Frame f)
    {
        var inTb = st.TimeBase;
        if (f.SampleRate != _sampleRate)
        {
            int prev = _frameTb.Den, gcd = (int)System.Numerics.BigInteger.GreatestCommonDivisor(prev, f.SampleRate);
            var tb = prev / gcd >= int.MaxValue / f.SampleRate ? new Rational(1, 28224000) : new Rational(1, prev / gcd * f.SampleRate);
            if (inTb.Num == 1 && inTb.Den > tb.Den && inTb.Den % tb.Den == 0) tb = inTb;
            if (_lastFramePts != FFConst.NoPts) _lastFramePts = MathUtil.RescaleQ(_lastFramePts, _frameTb, tb);
            _lastDuration = MathUtil.RescaleQ(_lastDuration, _frameTb, tb);
            (_frameTb, _sampleRate) = (tb, f.SampleRate);
        }
        long pred = _lastFramePts == FFConst.NoPts ? 0 : _lastFramePts + _lastDuration;
        if (f.Pts == FFConst.NoPts) (f.Pts, inTb) = (pred, _frameTb);
        else if (_lastFramePts != FFConst.NoPts && f.Pts > MathUtil.RescaleQRnd(pred, _frameTb, inTb, Rounding.Up)) _rescaleLast = FFConst.NoPts;
        var fs = new Rational(1, f.SampleRate);
        f.Pts = MathUtil.RescaleDelta(inTb, f.Pts, _frameTb, f.SampleCount, ref _rescaleLast, _frameTb);
        _lastFramePts = f.Pts;
        _lastDuration = MathUtil.RescaleQ(f.SampleCount, fs, _frameTb);
        f.Pts = MathUtil.RescaleQ(f.Pts, _frameTb, fs);
    }
}
