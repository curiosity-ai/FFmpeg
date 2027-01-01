// Port of mux_fixup_ts (fftools/ffmpeg_mux.c) (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Pcm;
using SharpFF.Format;
using SharpFF.Format.Mux;
using SharpFF.Util;

namespace SharpFF.Transcode;

/// <summary>Makes timestamps monotonic before the packets go to the muxer.</summary>
internal sealed class MuxQueue : IDisposable
{
    private readonly Muxer _mux;
    private readonly PacketWriter _writer;
    private readonly State[] _st;

    private sealed class State(MediaStream stream, bool copied)
    {
        public readonly MediaStream Stream = stream;
        /// <summary>Stream copied audio: rescaled without accumulating the error of a coarse input time base.</summary>
        public readonly bool CopiedAudio = copied && stream.Par.CodecType == MediaType.Audio && stream.Par.SampleRate > 0;
        public long LastMuxDts = FFConst.NoPts, RescaleLast = FFConst.NoPts;
    }

    /// <param name="mux">Its header is written.</param>
    /// <param name="copied">Whether the output stream is a stream copy.</param>
    /// <param name="shift">-output_ts_offset in microseconds.</param>
    public MuxQueue(Muxer mux, Func<MediaStream, bool> copied, long shift = 0)
    {
        (_mux, _writer) = (mux, new(mux, shift));
        _st = [.. mux.Streams.Select(s => new State(s, copied(s)))];
    }

    /// <summary>Takes the content of the packet; its StreamIndex is the output stream.</summary>
    public void Write(Packet p)
    {
        FixTimestamps(_st[p.StreamIndex], p);
        _writer.WriteInterleaved(p);
    }

    public void Flush() => _writer.Flush();
    public void Dispose() => _writer.Dispose();

    /// <summary>mux_fixup_ts.</summary>
    private void FixTimestamps(State s, Packet p)
    {
        var st = s.Stream;
        if (p.TimeBase.Num == 0) p.TimeBase = st.TimeBase;
        if (s.CopiedAudio && p.Dts != FFConst.NoPts)
        {
            int duration = AudioUtil.FrameDuration(st.Par, p.Size);
            if (duration == 0) duration = st.Par.FrameSize;
            p.Dts = p.Pts = MathUtil.RescaleDelta(p.TimeBase, p.Dts, new(1, st.Par.SampleRate), duration, ref s.RescaleLast, st.TimeBase);
            p.Duration = MathUtil.RescaleQ(p.Duration, p.TimeBase, st.TimeBase);
        }
        else if (p.TimeBase != st.TimeBase) p.RescaleTs(p.TimeBase, st.TimeBase);
        p.TimeBase = st.TimeBase;
        ref long last = ref s.LastMuxDts;
        if (_mux.NoTimestamps)
        {
            last = p.Dts;
            return;
        }
        if (p.Dts != FFConst.NoPts && p.Pts != FFConst.NoPts && p.Dts > p.Pts)
        {
            Log.Warn($"Invalid DTS: {p.Dts} PTS: {p.Pts}, replacing by guess");
            long lo = p.Pts - 1, hi = p.Dts - 1;
            p.Pts = p.Dts = (last > hi ? hi : last < lo ? lo : last) + 1;
        }
        if (st.Par.CodecType is MediaType.Audio or MediaType.Video or MediaType.Subtitle && p.Dts != FFConst.NoPts && last != FFConst.NoPts)
        {
            long max = last + (_mux.TsNonStrict ? 0 : 1);
            if (p.Dts < max)
            {
                if (max - p.Dts > 2 || st.Par.CodecType == MediaType.Video) Log.Warn($"Non-monotonic DTS; previous: {last}, current: {p.Dts}; changing to {max}");
                if (p.Pts >= p.Dts) p.Pts = Math.Max(p.Pts, max);
                p.Dts = max;
            }
        }
        last = p.Dts;
    }
}
