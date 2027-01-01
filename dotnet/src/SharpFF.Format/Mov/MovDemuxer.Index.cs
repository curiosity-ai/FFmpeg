// Port of the sample index construction of libavformat/mov.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    private static bool HasNextStsc(int i, int count) => i < count - 1;

    private static void BuildOpenGopKeyPoints(MediaStream st, MovTrack sc)
    {
        if (st.Par.CodecId != CodecId.Hevc || sc.SyncGroupCount == 0) return;
        const int craNut = 21;
        int cra = Array.IndexOf(sc.SgpdSync ?? [], (byte)craNut) + 1;
        if (cra == 0) return;
        var groups = sc.SyncGroup.AsSpan(0, sc.SyncGroupCount);
        long total = 0;
        foreach (var g in groups) if (g.Index == cra) total += g.Count;
        // only samples of the track can be sought to: the list is bounded by the sample count
        if (total > int.MaxValue) return;
        var keys = new int[Math.Min(total, sc.SampleCount)];
        int k = 0;
        long id = 0;
        foreach (var g in groups)
        {
            if (g.Index == cra)
                for (uint j = 0; j < g.Count && k < keys.Length; j++) keys[k++] = (int)Math.Min(id + j, int.MaxValue);
            if ((id += g.Count) > int.MaxValue) return;
        }
        sc.OpenKeySamples = keys;
        sc.MinSampleDuration = uint.MaxValue;
        for (int i = 0; i < sc.SttsCount; i++) sc.MinSampleDuration = Math.Min(sc.MinSampleDuration, sc.Stts![i].Duration);
    }

    /// <summary>mov_merge_tts_data: expand CTTS and, for packet based tables, STTS over the same coded samples.</summary>
    private bool MergeTts(MovTrack sc, bool useStts)
    {
        if (sc.CttsCount == 0 && sc.Stts is null) return true;
        if (sc.SampleCount == 0 || sc.SampleCount >= uint.MaxValue / 12) return false;
        if (!useStts || sc.Stts is null) sc.SttsCount = 0;
        int offsets = 0, durations = 0, total = (int)Math.Min(sc.SampleCount, int.MaxValue);
        // samples of a constant size cannot outnumber the bytes of the file
        if (sc.StszSampleSize > 0 && IO.Length >= 0) total = (int)Math.Min(total, IO.Length / sc.StszSampleSize + (1 << 20));
        if (sc.CttsCount != 0 || sc.SttsCount != 0)
        {
            // the expansion is bounded by what the runs describe
            long need = 0, need2 = 0;
            for (int i = 0; i < sc.CttsCount; i++) need += sc.Ctts[i].Count;
            for (int i = 0; i < sc.SttsCount; i++) need2 += sc.Stts![i].Count;
            if (sc.Tts.Length < total) sc.Tts = new TimeToSample[Math.Min(total, Math.Max(need, need2))];
        }
        for (int i = 0; i < sc.CttsCount && offsets < total; i++)
        {
            var e = sc.Ctts[i];
            int n = (int)Math.Min(e.Count, total - offsets);
            foreach (ref var t in sc.Tts.AsSpan(offsets, n)) t.Offset = e.Offset;
            offsets += n;
        }
        for (int i = 0; i < sc.SttsCount && durations < total; i++)
        {
            var e = sc.Stts![i];
            int n = (int)Math.Min(e.Count, total - durations);
            foreach (ref var t in sc.Tts.AsSpan(durations, n)) (t.Duration, t.Present) = (e.Duration, true);
            durations += n;
        }
        sc.SampleOffsetsCount = offsets;
        sc.TtsCount = Math.Max(offsets, durations);
        sc.Ctts = [];
        sc.Stts = null;
        return true;
    }

    private void BuildIndex(MediaStream st, MovTrack sc)
    {
        var par = st.Par;
        var index = st.PacketIndex;
        BuildOpenGopKeyPoints(st, sc);
        foreach (ref var e in sc.Stsc.AsSpan(0, sc.StscCount)) e.Index = int.MaxValue;
        if (sc.ElstCount > 0)
        {
            var edits = sc.Elst!;
            int first = edits[0].Time == -1 ? 1 : 0;
            long empty = first != 0 ? edits[0].Duration : 0, start = first < sc.ElstCount ? Math.Max(edits[first].Time, 0) : 0;
            // a media edit replaces priming from the sample description
            if (sc.SampleCount != 0 && par.CodecType == MediaType.Audio)
                for (int i = first; i < sc.ElstCount; i++)
                    if (edits[i].Time >= 0) par.InitialPadding = 0;
            if ((empty != 0 || start != 0) && _timeScale > 0)
            {
                if (empty != 0) empty = MathUtil.Rescale(empty, sc.TimeScale, _timeScale);
                sc.TimeOffset = unchecked(start - empty);
                sc.MinCorrectedPts = start;
            }
        }
        // a packet based sample table can store a whole coded block at one tick
        bool blockTable = sc.AudioCid == -2 && sc.SamplesPerFrame > 1 && sc.StszSampleSize == sc.BytesPerFrame && sc.StszSampleSize != 0;
        bool chunked = par.CodecType == MediaType.Audio && !blockTable && sc.SttsCount == 1 && sc.Stts is not null && sc.Stts[0].Duration == 1;
        if (!(chunked ? IndexChunks(st, sc, index) : IndexSamples(st, sc, index))) return;

        if (st.StartTime == FFConst.NoPts && par.CodecType == MediaType.Video && index.Count > 0)
        {
            st.StartTime = SatAdd(index[0].Timestamp, sc.DtsShift);
            if (sc.Tts.Length > 0) st.StartTime = SatAdd(st.StartTime, sc.Tts[0].Offset);
        }
        EstimateVideoDelay(st, sc);
    }

    private bool IndexSamples(MediaStream st, MovTrack sc, StreamIndex index)
    {
        var par = st.Par;
        uint sample = 0;
        int stsc = 0, stss = 0, stps = 0, distance = 0, rapIndex = 0;
        uint rapSample = 0;
        bool rap = sc.RapGroupCount > 0;
        int keyOff = sc.KeyframeCount > 0 && sc.Keyframes![0] > 0 || sc.StpsCount > 0 && sc.Stps[0] > 0 ? 1 : 0;
        long dts = -(long)sc.DtsShift;
        ulong streamSize = 0;
        if (sc.SampleCount == 0 || index.Count > 0 || sc.TtsCount != 0) return false;
        // a constant size can announce more samples than the file has room for
        index.Reserve((int)Math.Min(sc.SampleCount, IO.Length >= 0 ? Math.Min(int.MaxValue / 64, IO.Length + 1) : 1 << 20));
        if (!MergeTts(sc, true)) return false;

        for (int i = 0; i < sc.ChunkCount; i++)
        {
            long next = i + 1 < sc.ChunkCount ? sc.ChunkOffsets[i + 1] : long.MaxValue, offset = sc.ChunkOffsets[i];
            while (HasNextStsc(stsc, sc.StscCount) && i + 1 == sc.Stsc[stsc + 1].First) stsc++;
            ref var run = ref sc.Stsc[stsc];
            if (run.Index == int.MaxValue) run.Index = index.Count;
            if (next > offset && sc.SampleSize > 0 && sc.SampleSize < sc.StszSampleSize && run.Count * (long)sc.StszSampleSize > next - offset)
            {
                Log.Warn($"STSZ sample size {sc.StszSampleSize} invalid (too large), ignoring");
                sc.StszSampleSize = sc.SampleSize;
            }
            if (sc.StszSampleSize > 0 && sc.StszSampleSize < sc.SampleSize)
            {
                Log.Warn($"STSZ sample size {sc.StszSampleSize} invalid (too small), ignoring");
                sc.StszSampleSize = sc.SampleSize;
            }
            bool selected = sc.PseudoStreamId == -1 || run.Id - 1 == sc.PseudoStreamId;
            for (int j = 0; j < run.Count; j++)
            {
                if (sample >= sc.SampleCount)
                {
                    Log.Error("wrong sample count");
                    return false;
                }
                bool key = false;
                if (!sc.KeyframeAbsent && (sc.KeyframeCount == 0 || sample + keyOff == (uint)sc.Keyframes![stss]))
                {
                    key = true;
                    if (stss + 1 < sc.KeyframeCount) stss++;
                }
                else if (sc.StpsCount > 0 && sample + keyOff == sc.Stps[stps])
                {
                    key = true;
                    if (stps + 1 < sc.StpsCount) stps++;
                }
                if (rap && rapIndex < sc.RapGroupCount)
                {
                    if (sc.RapGroup![rapIndex].Index > 0) key = true;
                    if (++rapSample == sc.RapGroup[rapIndex].Count)
                    {
                        rapSample = 0;
                        rapIndex++;
                    }
                }
                if (sc.KeyframeAbsent && sc.StpsCount == 0 && !rap && (par.CodecType == MediaType.Audio || i == 0 && j == 0)) key = true;
                if (key) distance = 0;
                if (sc.StszSampleSize == 0 && sc.SampleSizes is null) return false;
                uint size = sc.StszSampleSize > 0 ? sc.StszSampleSize : sc.SampleSizes![sample];
                if (offset > long.MaxValue - size)
                {
                    Log.Error($"Current offset {offset} or sample size {size} is too large");
                    return false;
                }
                if (selected)
                {
                    if (size > 0x3FFFFFFF)
                    {
                        Log.Error($"Sample size {size} is too large");
                        return false;
                    }
                    // past the end of the file nothing can be read: do not let a table of few bytes describe an endless one
                    if (index.Count >= 1 << 20 && IO.Length >= 0 && offset > IO.Length) return false;
                    index.Extend(1)[0] = new IndexEntry { Pos = offset, Timestamp = dts, Size = (int)size << 2 >> 2, MinDistance = distance, Flags = key ? IndexFlags.Keyframe : 0 };
                    if (par.CodecType == MediaType.Video && index.Count < 100) RfpsAddFrame(st, dts);
                }
                offset += size;
                streamSize += size;
                uint duration = sc.TtsCount > 0 ? sc.Tts[Math.Min(sample, sc.TtsCount - 1)].Duration : 0;
                if (dts > long.MaxValue - duration) return false;
                dts += duration;
                sc.StblEnd = dts;
                distance++;
                sample++;
            }
        }
        if (st.Duration > 0) par.BitRate = unchecked((long)(streamSize * 8 * (ulong)sc.TimeScale / (ulong)st.Duration));
        return true;
    }

    private bool IndexChunks(MediaStream st, MovTrack sc, StreamIndex index)
    {
        if (sc.ChunkCount == 0 || sc.TtsCount != 0) return false;
        uint total = 0, spf = sc.SamplesPerFrame;
        for (int i = 0; i < sc.StscCount; i++)
        {
            uint n = (uint)sc.Stsc[i].Count, count;
            if (i != sc.StscCount - 1 && spf != 0 && n % spf != 0)
            {
                Log.Error("error unaligned chunk");
                return false;
            }
            if (spf >= 160) count = n / spf; // gsm
            else if (spf > 1)
            {
                uint samples = 1024 / spf * spf;
                count = unchecked(n + samples - 1) / samples;
            }
            else count = unchecked(n + 1023) / 1024;
            uint chunks = (uint)(HasNextStsc(i, sc.StscCount) ? sc.Stsc[i + 1].First - sc.Stsc[i].First : sc.ChunkCount - (sc.Stsc[i].First - 1));
            total = unchecked(total + chunks * count);
        }
        if (total >= uint.MaxValue / 24) throw SharpFFException.InvalidData("sample table too large");
        int stsc = 0;
        long dts = 0;
        for (int i = 0; i < sc.ChunkCount; i++)
        {
            long offset = sc.ChunkOffsets[i];
            if (HasNextStsc(stsc, sc.StscCount) && i + 1 == sc.Stsc[stsc + 1].First) stsc++;
            ref var run = ref sc.Stsc[stsc];
            if (run.Index == int.MaxValue) run.Index = index.Count;
            for (uint left = (uint)run.Count; left > 0;)
            {
                uint size, samples;
                if (spf > 1 && sc.BytesPerFrame == 0) return false;
                if (spf >= 160) (samples, size) = (spf, sc.BytesPerFrame);
                else if (spf > 1)
                {
                    samples = Math.Min(1024 / spf * spf, left);
                    size = unchecked(samples / spf * sc.BytesPerFrame);
                }
                else
                {
                    samples = Math.Min(1024, left);
                    size = unchecked(samples * sc.SampleSize);
                }
                if (index.Count >= total)
                {
                    Log.Error($"wrong chunk count {total}");
                    return false;
                }
                if (size > 0x3FFFFFFF)
                {
                    Log.Error($"Sample size {size} is too large");
                    return false;
                }
                index.Extend(1)[0] = new IndexEntry { Pos = offset, Timestamp = dts, Size = (int)size << 2 >> 2, Flags = IndexFlags.Keyframe };
                offset += size;
                if (dts > long.MaxValue - samples) return false;
                dts += samples;
                left = unchecked(left - samples);
            }
        }
        return MergeTts(sc, false);
    }

    private static void EstimateVideoDelay(MediaStream st, MovTrack sc)
    {
        const int n = 17;
        if (st.Par.VideoDelay > 0 || sc.CttsCount == 0 || st.Par.CodecId != CodecId.H264) return;
        Span<long> buf = stackalloc long[n];
        buf.Fill(long.MinValue);
        int start = 0, delay = 0;
        var index = st.PacketIndex.Span;
        for (int k = 0; k < index.Length && k < sc.TtsCount; k++)
        {
            int j = start;
            if (++start == n) start = 0;
            buf[j] = index[k].Timestamp + sc.Tts[k].Offset;
            int swaps = 0;
            while (j != start)
            {
                int r = j == 0 ? n - 1 : j - 1;
                if (buf[j] >= buf[r]) break;
                (buf[j], buf[r]) = (buf[r], buf[j]);
                swaps++;
                j = r;
            }
            delay = Math.Max(delay, swaps);
        }
        st.Par.VideoDelay = delay;
    }

    /// <summary>mov_update_sample_durations: set durations from adjacent presentation timestamps.</summary>
    private static void UpdateSampleDurations(MediaStream st, MovTrack sc)
    {
        int count = st.PacketIndex.Count;
        if (st.Par.CodecType != MediaType.Video || sc.CttsCount == 0 || sc.SttsCount < 2 || count < 2 || sc.TtsCount != count) return;
        var pts = new long[count];
        var order = new int[count];
        for (int i = 0; i < count; i++)
        {
            if (!sc.Tts[i].Present) return;
            (order[i], pts[i]) = (i, SamplePts(sc, st, i));
        }
        Array.Sort(pts, order);
        for (int i = 1; i < count; i++) if (unchecked((ulong)(pts[i] - pts[i - 1])) > uint.MaxValue) return;
        for (int first = 0, i = 1; i < count; i++)
        {
            long d = pts[i] - pts[first];
            if (d != 0) for (; first < i; first++) sc.Tts[order[first]].Duration = unchecked((uint)d);
        }
    }
}
