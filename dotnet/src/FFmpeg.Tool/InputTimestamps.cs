// Port of the packet timestamp processing of fftools/ffmpeg_demux.c and of_streamcopy (fftools/ffmpeg_mux.c), as with -copyts (LGPL-2.1-or-later).
using FFmpeg.Codec;
using FFmpeg.Format;
using FFmpeg.Util;

namespace FFmpeg.Tool;

/// <summary>State shared by the streams of an input file.</summary>
internal sealed class InputClock(Demuxer demux)
{
    public readonly long StartTime = demux.StartTime;
    public readonly bool Discontinuous = (demux.Flags & DemuxerFlags.TsDiscont) != 0;
    /// <summary>ts_offset_discont.</summary>
    public long Offset;
}

/// <summary>DemuxStream: corrects timestamp wraps and estimates missing decoding times.</summary>
internal sealed class InputTimestamps(InputClock clock, MediaStream st)
{
    private static readonly Rational s_us = new(1, 1_000_000);
    private bool _wrapDone, _sawFirst, _copyStarted;
    private long _dts, _nextDts = FFConst.NoPts;

    /// <summary>ts_fixup.</summary>
    public void Process(Packet p)
    {
        var tb = p.TimeBase = st.TimeBase;
        int bits = st.PtsWrapBits;
        if (!_wrapDone && clock.StartTime != FFConst.NoPts && bits < 63)
        {
            long limit = MathUtil.RescaleQ(clock.StartTime, s_us, tb) + (1L << (bits - 1));
            _wrapDone = true;
            if (p.Dts != FFConst.NoPts && p.Dts > limit) { p.Dts -= 1L << bits; _wrapDone = false; }
            if (p.Pts != FFConst.NoPts && p.Pts > limit) { p.Pts -= 1L << bits; _wrapDone = false; }
        }
        if (clock.Offset != 0) Shift(p, MathUtil.RescaleQ(clock.Offset, s_us, tb));
        var type = st.Par.CodecType;
        if (type is MediaType.Video or MediaType.Audio && p.Dts != FFConst.NoPts && clock.Discontinuous && _nextDts != FFConst.NoPts && bits < 60)
        {   // ts_discontinuity_detect: with -copyts only wrapped timestamps are corrected
            long dts = MathUtil.RescaleQ(p.Dts, tb, s_us), wrapped = MathUtil.RescaleQ(p.Dts + (1L << bits), tb, s_us), delta = dts - _nextDts;
            if (Math.Abs(wrapped - _nextDts) < Math.Abs(delta) / 10 && (Math.Abs(delta) > 10_000_000 || dts + 100_000 < _dts))
            {
                clock.Offset -= delta;
                Shift(p, -MathUtil.RescaleQ(delta, s_us, tb));
            }
        }
        UpdateDts(p, type);
    }

    private static void Shift(Packet p, long offset)
    {
        if (p.Dts != FFConst.NoPts) p.Dts += offset;
        if (p.Pts != FFConst.NoPts) p.Pts += offset;
    }

    /// <summary>ist_dts_update.</summary>
    private void UpdateDts(Packet p, MediaType type)
    {
        var par = st.Par;
        if (!_sawFirst)
        {
            _sawFirst = true;
            _dts = st.AvgFrameRate.Num != 0 ? (long)(-par.VideoDelay * 1000000 / ((double)st.AvgFrameRate.Num / st.AvgFrameRate.Den)) : 0;
            if (p.Pts != FFConst.NoPts) _dts += MathUtil.RescaleQ(p.Pts, p.TimeBase, s_us);
        }
        if (_nextDts == FFConst.NoPts) _nextDts = _dts;
        if (p.Dts != FFConst.NoPts) _nextDts = MathUtil.RescaleQ(p.Dts, p.TimeBase, s_us);
        _dts = _nextDts;
        if (type == MediaType.Audio)
            _nextDts += par.SampleRate != 0 ? 1_000_000L * par.FrameSize / par.SampleRate : MathUtil.RescaleQ(p.Duration, p.TimeBase, s_us);
        else if (type == MediaType.Video)
        {
            if (p.Duration != 0) _nextDts += MathUtil.RescaleQ(p.Duration, p.TimeBase, s_us);
            else if (par.FrameRate.Num != 0) _nextDts += MathUtil.RescaleQ(1, par.FrameRate.Invert(), s_us);
        }
    }

    /// <summary>of_streamcopy: false for the packets before the first keyframe.</summary>
    public bool StreamCopy(Packet p, bool copyInitialNonKeyFrames)
    {
        if (!_copyStarted && !p.IsKey && !copyInitialNonKeyFrames) return false;
        _copyStarted = true;
        if (p.Dts == FFConst.NoPts) p.Dts = MathUtil.RescaleQ(_dts, s_us, p.TimeBase);
        else if (st.Par.CodecType == MediaType.Audio) p.Pts = p.Dts;
        return true;
    }
}
