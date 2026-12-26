// Port of what libavformat/movenc.c offers to the segmenting muxers (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovMuxer
{
    /// <summary>MOVFragmentBounds: the samples of the fragments since the last reset.</summary>
    internal sealed class FragmentBounds
    {
        public long Start = long.MaxValue, End = long.MinValue;
        public void Reset() => (Start, End) = (long.MaxValue, long.MinValue);
    }

    /// <summary>The end of the initial moov.</summary>
    internal long MoovEnd { get; private set; }

    internal long SamplesOf(int stream) => _streamTracks[stream].SampleCount;

    /// <summary>ff_mov_set_audio_fragment_bounds.</summary>
    internal FragmentBounds TrackAudioBounds(int stream)
    {
        var b = new FragmentBounds();
        if (Has(MovFlags.FragCustom) && _streamTracks[stream].Par.CodecType == MediaType.Audio) _streamTracks[stream].Bounds = b;
        return b;
    }

    private long SampleCts(in SampleEntry e) => Has(MovFlags.NegativeCtsOffsets) ? e.Cts : (uint)e.Cts;

    /// <summary>The part of mov_finish_fragment that measures the fragment.</summary>
    private void MeasureFragment(Track t, FragmentBounds b)
    {
        long start = t.Cluster[0].Dts, end = SatAdd(t.StartDts, t.TrackDuration);
        if (t.Ctts)
        {
            (start, end) = (long.MaxValue, long.MinValue);
            for (int i = 0; i < t.Entry; i++)
            {
                long pts = SatAdd(t.Cluster[i].Dts, SampleCts(t.Cluster[i]));
                start = Math.Min(start, pts);
                end = Math.Max(end, SatAdd(pts, ClusterDuration(t, i)));
            }
        }
        if (end > start) (b.Start, b.End) = (Math.Min(b.Start, start), Math.Max(b.End, end));
    }

    private static long SatAdd(long a, long b)
    {
        long r = unchecked(a + b);
        return ((a ^ r) & (b ^ r)) < 0 ? a < 0 ? long.MinValue : long.MaxValue : r;
    }

    /// <summary>ff_mov_set_fragment_end_hint: this packet, which goes to the next fragment, tells how long the current one is.</summary>
    /// <param name="stream">The track of the packet.</param>
    /// <param name="p">Its next packet.</param>
    /// <param name="tb">The time base of the packet.</param>
    /// <param name="offset">What the packet writer will add to its timestamps (ff_get_muxer_ts_offset).</param>
    /// <param name="wantCut">Whether the caller uses the cut.</param>
    /// <param name="cut">The presentation time at which the next fragment starts; unchanged when it is not known.</param>
    internal void SetFragmentEnd(int stream, Packet p, Rational tb, long offset, bool wantCut, ref long cut)
    {
        const long none = FFConst.NoPts;
        if (!Has(MovFlags.Fragment) || p.Dts == none) return;
        var t = _streamTracks[stream];
        var st = Streams[stream];
        if (t.StartDts == none || t.Entry == 0 && !wantCut) return;
        long dts, pts;
        if (t.Eac3 is { Pkt: { Size: > 0 } next })
        {   // a buffered E-AC-3 syncframe already starts the next sample
            p = next;
            (dts, pts) = (p.Dts, p.Pts);
        }
        else
        {
            dts = MathUtil.RescaleQ(p.Dts, tb, st.TimeBase) + offset;
            pts = p.Pts == none ? none : MathUtil.RescaleQ(p.Pts, tb, st.TimeBase) + offset;
            if (t.DtsShift != none) dts += t.DtsShift;
        }
        long duration = -SatAdd(-dts, t.StartDts);
        if (duration < 0 || t.Entry != 0 && (dts <= t.Cluster[t.Entry - 1].Dts || dts - t.Cluster[t.Entry - 1].Dts > int.MaxValue)) return;
        bool continuous = !t.FragDiscont && (LocalSidx || _mode == Mode.Ism), keep = t.EndTrimmed && duration > t.TrackDuration;
        if (!keep && duration == t.TrackDuration)
        {
            long full = t.Entry == 0 ? dts : SatAdd(dts, SampleCts(t.Cluster[t.Entry - 1]));
            keep = t.Entry == 0 || !continuous || t.Par.CodecType != MediaType.Audio || t.EndPts >= full;
        }
        if (!keep && t.Entry == 0) return;
        long end = pts != none ? pts : dts;
        if (!keep && LocalSidx)
        {
            long start = Math.Max(SatAdd(t.Cluster[0].Dts, t.Cluster[0].Cts), 0);
            keep = end < start || (ulong)end - (ulong)start > uint.MaxValue;
        }
        if (keep)
        {   // if the indexed end is unchanged, it is also the next start
            cut = continuous ? t.EndPts : pts;
            return;
        }
        cut = pts;
        SetEnd(t, pts, dts, p.Flags);
        t.EndReliable = true;
    }

    /// <summary>The caller changes the flags after the options are parsed: no global sidx, no hybrid file.</summary>
    internal bool Segmented { get; set; }
}
