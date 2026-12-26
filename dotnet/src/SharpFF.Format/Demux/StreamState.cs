// Port of FFStream (libavformat/internal.h) and FFStreamInfo (libavformat/demux.h) (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format;

/// <summary>FFStreamInfo: only alive during avformat_find_stream_info.</summary>
internal sealed class ProbeInfo
{
    public const int MaxStdTimebases = 30 * 12 + 30 + 3 + 6;
    public long LastDts = FFConst.NoPts, DurationGcd, RfpsDurationSum, CodecInfoDuration, FpsDuration, CodecInfoDurationFields, LastDuration;
    public int DurationCount;
    /// <summary>[j * 2 + 0][i] = sum of errors, [j * 2 + 1][i] = sum of squared errors.</summary>
    public double[][]? DurationError;
    public bool FrameDelayEvidence, DecoderDrained;
    /// <summary>1 = found, 0 = not tried, negative codec id = missing.</summary>
    public int FoundDecoder;
    public long FpsFirstDts = FFConst.NoPts, FpsLastDts = FFConst.NoPts;
    public int FpsFirstDtsIdx, FpsLastDtsIdx;
}

/// <summary>FFStream.</summary>
internal sealed class StreamState
{
    public const int MaxReorderDelay = 16;

    public ParserContext? Parser;
    public bool NeedContextUpdate = true, ParserMissingLogged;
    /// <summary>avctx: codec level parameters, updated by parser and decoder. VideoDelay is has_b_frames.</summary>
    public CodecParameters Ctx = new();
    public bool CtxInited, ProbeInited;
    public Decoder? Decoder;
    public CodecParameters? DecoderBaseline;
    public CodecProps CodecProps;
    public ProbeInfo? Info;
    public int NbDecodedFrames, CodecInfoNbFrames;
    public bool ExtractInited, ExtractSupported;

    public long CurDts = Demuxer.RelativeTsBase, FirstDts = FFConst.NoPts, LastIpPts = FFConst.NoPts;
    public int LastIpDuration;
    public long LastDtsForOrderCheck = FFConst.NoPts;
    public byte DtsOrdered, DtsMisordered;
    public bool UpdateInitialDurationsDone;
    public readonly long[] PtsBuffer = NewPtsBuffer();
    public readonly long[] PtsReorderError = new long[MaxReorderDelay + 1];
    public readonly byte[] PtsReorderErrorCount = new byte[MaxReorderDelay + 1];

    public long PtsWrapReference = FFConst.NoPts;
    /// <summary>0 ignore, 1 add offset, -1 subtract offset.</summary>
    public int PtsWrapBehavior;

    public int SkipSamples;
    public long StartSkipSamples { get; set; }
    public long FirstDiscardSample { get; set; }
    public long LastDiscardSample { get; set; }
    public bool SeekDiscard, SeekPreroll, SeekToStart;
    public bool SkipToKeyframe;

    public readonly Packet ParsePkt = new();
    public bool ParseSkipFiltered;

    public int RequestProbe, ProbePackets = 2500;
    public byte[] ProbeData = [];
    public int ProbeSize;

    public Rational DisplayAspectRatio = new(0, 1);
    public readonly StreamIndex Index = new();

    private static long[] NewPtsBuffer()
    {
        var b = new long[MaxReorderDelay + 1];
        Array.Fill(b, FFConst.NoPts);
        return b;
    }

    public void CloseParser()
    {
        Parser?.Parser.Close();
        Parser = null;
    }
}
