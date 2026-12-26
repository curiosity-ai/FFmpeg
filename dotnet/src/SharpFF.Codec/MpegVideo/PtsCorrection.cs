// Port of guess_correct_pts from libavcodec/decode.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.MpegVideo;

/// <summary>Derives best_effort_timestamp from the reordered pts and the dts of the packet that produced the frame.</summary>
public struct PtsCorrection()
{
    private long _faultyPts, _faultyDts, _lastPts = long.MinValue, _lastDts = long.MinValue;

    public long Guess(long reorderedPts, long dts)
    {
        if (dts != FFConst.NoPts)
        {
            if (dts <= _lastDts) _faultyDts++;
            _lastDts = dts;
        }
        else if (reorderedPts != FFConst.NoPts) _lastDts = reorderedPts;
        if (reorderedPts != FFConst.NoPts)
        {
            if (reorderedPts <= _lastPts) _faultyPts++;
            _lastPts = reorderedPts;
        }
        else if (dts != FFConst.NoPts) _lastPts = dts;
        return (_faultyPts <= _faultyDts || dts == FFConst.NoPts) && reorderedPts != FFConst.NoPts ? reorderedPts : dts;
    }
}
