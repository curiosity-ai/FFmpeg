// Port of the WebM DASH manifest demuxer of libavformat/matroskadec.c (LGPL-2.1-or-later).
using System.Text;
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal sealed partial class MatroskaDemuxer
{
    private const string Dash = "webm_dash_manifest_";
    private const double Nano = 1000000000.0;

    /// <summary>The file only describes a representation: what a manifest needs goes to the stream metadata, there are no packets.</summary>
    internal bool Manifest;
    private bool _live;

    private readonly record struct Cue(long Start, long End, long From, long To)
    {
        public static readonly Cue None = new(-1, -1, -1, -1);
    }

    private long DashTime(int i)
    {
        long ts = Streams[0].PacketIndex[i].Timestamp;
        return FindTrack(Streams[0]) is { } t ? SatAdd(ts, t.CodecDelayTb) : ts;
    }

    private long DashNs(int i) => unchecked((long)((ulong)DashTime(i) * TimeScale));

    /// <summary>get_cue_desc.</summary>
    private Cue DescribeCue(long ts, long cues)
    {
        var index = Streams[0].PacketIndex;
        if (ts >= (long)(SegmentDuration * TimeScale)) return Cue.None;
        int i = 1, n = index.Count;
        while (i < n && !(DashNs(i - 1) <= ts && DashNs(i) > ts)) i++;
        i--;
        if (DashTime(i) > SegmentDuration) return Cue.None;
        bool last = i == n - 1;
        long from = index[i].Pos, to = last ? cues : index[i + 1].Pos;
        if (from < _segmentStart || to < _segmentStart) return Cue.None;
        long start = DashNs(i), end = last ? (long)(SegmentDuration * TimeScale) : DashNs(i + 1);
        return end < start || (ulong)end - (ulong)start > long.MaxValue ? Cue.None : new(start, end, from - _segmentStart, to - _segmentStart);
    }

    /// <summary>webm_clusters_start_with_keyframe.</summary>
    private bool ClustersStartWithKeyframe()
    {
        var index = Streams[0].PacketIndex;
        if (index.Count == 0) return false;
        uint id = _currentId;
        long pos = index[0].Pos, before = IO.Position;
        bool key = true;
        while (TrySeek(pos))
        {
            if (ReadNum(4, out ulong cluster, true) < 0 || cluster != 0xF43B675) break;
            int read = ReadLength(out ulong length);
            if (read < 0) break;
            ResetStatus(0, pos);
            _queue.Clear();
            if (ParseCluster() < 0 || _queue.Count == 0) break;
            pos = unchecked(pos + 4 + read + (long)length);
            if (!_queue[0].IsKey)
            {
                key = false;
                break;
            }
        }
        _queue.Clear();
        ResetStatus(id, before);
        return key;
    }

    /// <summary>buffer_size_after_time_downloaded: 1 when the buffer runs dry, -1 on error.</summary>
    private int Download(long time, double search, long bps, double min, ref double buffer, ref double toDownload, long cues)
    {
        double seconds = time / Nano, got = 0;
        long end = time + (long)(search * Nano);
        var c = DescribeCue(time, cues);
        if (c.Start == -1) return -1;
        toDownload = 0;
        if (time > c.Start)
        {
            long left = c.End - time;
            double part = (double)left / (c.End - c.Start), bytes = (c.To - c.From) * part, t = bytes * 8.0 / bps;
            got += left / Nano - t;
            toDownload += t;
            if (c.End >= end) Cut(c, ref toDownload);
            if (got + buffer <= min) return 1;
            c = DescribeCue(c.End, cues);
        }
        int result = 0;
        while (c.Start != -1)
        {
            long bytes = c.To - c.From, ns = c.End - c.Start;
            double t = bytes * 8.0 / bps;
            got += ns / Nano - t;
            toDownload += t;
            if (c.End >= end)
            {
                Cut(c, ref toDownload);
                if (got + buffer <= min) result = 1;
                break;
            }
            if (got + buffer <= min)
            {
                result = 1;
                break;
            }
            c = DescribeCue(c.End, cues);
        }
        buffer += got;
        return result;

        void Cut(Cue c, ref double toDownload)
        {
            double part = search / (c.End / Nano - seconds);
            got = part * got;
            toDownload = part * toDownload;
        }
    }

    /// <summary>webm_dash_manifest_compute_bandwidth.</summary>
    private long Bandwidth(long cues)
    {
        double bandwidth = 0;
        for (int i = 0; i < Streams[0].PacketIndex.Count; i++)
        {
            const long prebuffer = 1000000000;
            long time = DashNs(i), left = prebuffer;
            double bytes = 0;
            Cue begin = DescribeCue(time, cues), end = begin;
            if (time > long.MaxValue - prebuffer) return -1;
            long until = time + prebuffer;
            while (end.Start != -1 && end.End < until)
            {
                bytes += end.To - end.From;
                left -= end.End - end.Start;
                end = DescribeCue(end.End, cues);
            }
            double rate = 0;
            if (end.Start == -1)
            {
                if (SegmentDuration * TimeScale >= until) return -1;
            }
            else
            {
                if (end.End <= end.Start || (ulong)end.End - (ulong)end.Start > long.MaxValue) return -1;
                bytes += (end.To - end.From) * (left / Nano / ((end.End - end.Start) / Nano));
                do
                {
                    long size = end.To - begin.From;
                    if (size is <= 0 or > long.MaxValue / 8 || end.End <= begin.Start || (ulong)end.End - (ulong)begin.Start > long.MaxValue) return -1;
                    double seconds = (end.End - begin.Start) / Nano, bits = size * 8 / seconds, modified = bits * ((size - bytes) / size);
                    if (prebuffer / Nano < seconds)
                    {
                        long bps = (long)modified + 1;
                        double buffer = prebuffer / Nano, toDownload = 0;
                        int r = Download(until, SegmentDuration * TimeScale / Nano, bps, 0, ref buffer, ref toDownload, cues);
                        if (r < 0) return -1;
                        if (r == 0)
                        {
                            rate = bps;
                            break;
                        }
                    }
                    end = DescribeCue(end.End, cues);
                } while (end.Start != -1);
            }
            bandwidth = Math.Max(bandwidth, rate);
        }
        return (long)bandwidth;
    }

    private void SetDash(string key, string value) => Meta.Set(Streams[0].Metadata, Dash + key, value);

    /// <summary>webm_dash_manifest_cues.</summary>
    private void DashCues(long initRange)
    {
        long cues = SeekHeads.Find(static s => s.Id == MkvId.Cues) is { } head ? unchecked((long)head.Pos + _segmentStart) : throw new SharpFFException(ErrorCode.Failed, "Error parsing Cues"), end = -1, before = IO.Position;
        if (TrySeek(cues))
        {
            int read = ReadNum(4, out ulong id, true);
            if (read < 0) throw Error(read);
            if (id != (MkvId.Cues & 0xfffffff)) throw SharpFFException.InvalidData("no cues");
            if ((read = ReadLength(out ulong length)) < 0) throw Error(read);
            end = unchecked(IO.Position + (long)length - 1);
        }
        TrySeek(before);
        if (cues == -1 || end == -1) throw new SharpFFException(ErrorCode.Failed, "Error parsing Cues");
        ParseCues();
        var index = Streams[0].PacketIndex;
        if (index.Count == 0) throw SharpFFException.InvalidData("no cues");
        SetDash("cues_start", cues.ToString());
        SetDash("cues_end", end.ToString());
        if (cues <= initRange) SetDash("initialization_range", (cues - 1).ToString());
        long bandwidth = Bandwidth(cues);
        if (bandwidth < 0) throw new SharpFFException(ErrorCode.Failed, "the bandwidth cannot be computed");
        SetDash("bandwidth", bandwidth.ToString());
        SetDash("cluster_keyframe", ClustersStartWithKeyframe() ? "1" : "0");
        var s = new StringBuilder();
        for (int i = 0; i < index.Count; i++) s.Append(DashTime(i)).Append(',');
        SetDash("cue_timestamps", s.ToString(0, s.Length - 1));
    }

    /// <summary>webm_dash_manifest_read_header, after the header.</summary>
    private void DescribeManifest()
    {
        if (Tracks.Count == 0 || Streams.Count == 0) throw SharpFFException.InvalidData("No track found");
        long init = IO.Position - 5;
        if (!_live)
        {
            SetDash("duration", FormatUtil.G(SegmentDuration));
            SetDash("initialization_range", init.ToString());
        }
        SetDash("file_name", Url[(Url.LastIndexOf('/') + 1)..]);
        SetDash("track_number", unchecked((long)Tracks[0].Num).ToString());
        if (!_live) DashCues(init);
        if (Options.GetInt("bandwidth", 0) is > 0 and var b) SetDash("bandwidth", b.ToString());
    }
}
