// Port of the best_fit_ts option of libavformat/mov.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Aac;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

internal sealed partial class MovDemuxer
{
    /// <summary>MOVBestFit: the sample rate, and the start of each entry of the sample table in ticks and samples, then its end.</summary>
    private readonly record struct BestFit(int Samples, int Rate, int TimeScale, (long Ticks, long Samples)[] Points);

    /// <summary>mov_moov_has_mvex: also true when the scan cannot finish.</summary>
    private static bool HasMvex(IOReader pb, long size)
    {
        if (!pb.CanSeek) return true;
        long start = pb.Position;
        bool found = true;
        while (size >= 8)
        {
            long box = pb.ReadU32BE();
            int header = 8;
            if (pb.ReadU32LE() == Bytes.Tag("mvex")) break;
            if (box == 1)
            {
                if (size < 16) break;
                box = (long)pb.ReadU64BE();
                header = 16;
            }
            if (pb.Eof || box < header || box > size) break;
            size -= box;
            if (size == 0)
            {
                found = false;
                break;
            }
            pb.Skip(box - header);
        }
        pb.Seek(start);
        return found;
    }

    /// <summary>mov_fit_packet_samples: samples that each packet decodes to, 0 if unknown.</summary>
    private static int PacketSamples(MediaStream st, MovTrack sc)
    {
        var par = st.Par;
        if (par.CodecType != MediaType.Audio || par.SampleRate <= 0 || par.FrameSize <= 0) return 0;
        if (par.CodecId != CodecId.Aac) return par.FrameSize;
        if (!Mpeg4AudioConfig.TryParse(par.ExtraData, true, out var cfg)) return 0;
        // a clock at twice the core rate hints at implicit SBR, which the configuration cannot confirm
        return cfg.Sbr < 0 && sc.TimeScale == 2L * cfg.SampleRate ? 0 : par.FrameSize;
    }

    /// <summary>mov_fit_points: a duration within one tick of the packet length is that length, others are gaps. False if the table does not fit.</summary>
    private static bool FitPoints(MovTrack sc, in BestFit fit)
    {
        long minTicks = MathUtil.RescaleRnd(fit.Samples, fit.TimeScale, fit.Rate, Rounding.Up) - 1, maxTicks = MathUtil.RescaleRnd(fit.Samples, fit.TimeScale, fit.Rate, Rounding.Down) + 1;
        long gapTicks = 0, gapSamples = 0, previous = -1;
        var p = fit.Points;
        for (int i = 0; i < sc.SttsCount; i++)
        {
            long duration = sc.Stts![i].Duration, count = sc.Stts[i].Count, fitted = fit.Samples;
            if (count > int.MaxValue) return false;
            // at the sample rate a short final packet can carry an exact trim
            if (fit.TimeScale == fit.Rate && i + 1 == sc.SttsCount && count == 1 && duration < fit.Samples) fitted = duration;
            else if (count != 0 && (duration < minTicks || duration > maxTicks))
            {
                // a repeated duration that is not the packet length: the packets are not what the codec parameters say
                if (count > 1 || duration == previous) return false;
                gapTicks += duration;
                fitted = MathUtil.Rescale(gapTicks, fit.Rate, fit.TimeScale) - gapSamples;
                if (fitted > uint.MaxValue) return false;
                gapSamples += fitted;
            }
            if (count != 0) previous = duration;
            p[i + 1] = (SatAdd(p[i].Ticks, duration * count), SatAdd(p[i].Samples, fitted * count));
        }
        var end = p[sc.SttsCount];
        return end.Ticks != 0 && end.Ticks != long.MaxValue && end.Samples != long.MaxValue;
    }

    /// <summary>mov_fit_media_time: the fitted start of the packet that a time falls in, plus the offset into it.</summary>
    private static long FitMediaTime(MovTrack sc, in BestFit fit, long time)
    {
        var p = fit.Points;
        var end = p[sc.SttsCount];
        if (time >= end.Ticks)
        {
            long past = MathUtil.Rescale(time - end.Ticks, fit.Rate, fit.TimeScale);
            return past < 0 ? long.MaxValue : SatAdd(end.Samples, past);
        }
        int lo = 0, hi = sc.SttsCount;
        while (hi - lo > 1)
        {
            int mid = lo + (hi - lo) / 2;
            if (p[mid].Ticks <= time) lo = mid;
            else hi = mid;
        }
        long duration = sc.Stts![lo].Duration, fitted = (p[lo + 1].Samples - p[lo].Samples) / sc.Stts[lo].Count, packets = (time - p[lo].Ticks) / duration;
        return p[lo].Samples + packets * fitted + Math.Min(MathUtil.Rescale(time - p[lo].Ticks - packets * duration, fit.Rate, fit.TimeScale), fitted);
    }

    /// <summary>mov_fit_sample_table: moves the sample table of an audio track to a clock of one tick per sample.</summary>
    private void FitSampleTable(MediaStream st, MovTrack sc)
    {
        var fit = new BestFit(PacketSamples(st, sc), st.Par.SampleRate, sc.TimeScale, new (long, long)[sc.SttsCount + 1]);
        if (fit.Samples <= 0 || sc.SttsCount == 0 || sc.CttsCount != 0 || sc.Iamf is not null || sc.StsdCount != 1
            || st.NeedParsing is ParseMode.Full or ParseMode.FullRaw || sc.SttsCount == 1 && sc.Stts![0].Duration == 1 || !FitPoints(sc, fit)) return;

        for (int i = 0; i < sc.ElstCount; i++)
        {   // mov_fit_edit: the end is a media time like the start
            ref var edit = ref sc.Elst![i];
            long start = edit.Time;
            if (start < 0) continue;
            edit.Time = FitMediaTime(sc, fit, start);
            if (_timeScale <= 0 || edit.Duration <= 0) continue;
            long ticks = MathUtil.Rescale(edit.Duration, fit.TimeScale, _timeScale);
            edit.Duration = SatSub(FitMediaTime(sc, fit, ticks < 0 ? long.MaxValue : SatAdd(start, ticks)), edit.Time);
        }
        for (int i = 0; i < sc.SttsCount; i++)
        {
            var (count, duration) = sc.Stts![i];
            sc.Stts[i] = new(count, unchecked((uint)(count != 0 ? (fit.Points[i + 1].Samples - fit.Points[i].Samples) / count : MathUtil.Rescale(duration, fit.Rate, fit.TimeScale))));
        }
        var (endTicks, end) = fit.Points[sc.SttsCount];
        if (sc.DurationForFps == endTicks) sc.DurationForFps = end;
        st.Duration = sc.TrackEnd = end;
        sc.StoredTimeScale = sc.TimeScale;
        sc.TimeScale = fit.Rate;
    }
}
