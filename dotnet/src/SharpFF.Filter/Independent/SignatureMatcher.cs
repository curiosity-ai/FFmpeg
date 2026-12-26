// signature: search for common parts of two videos. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Source: S. Paschalakis et al., "The MPEG-7 Video Signature Tools for Content Identification" (IEEE TCSVT 22(7), 2012), section VII: Jaccard distances
// of the bags of words, a Hough transform for frame rate ratio and offset, growing of the interval. The scale of th_d and th_dc (65536 is a distance of 1)
// was measured. What the paper leaves open is chosen here: the steps of the Hough space, the tolerance while growing, the test for blank frames.
using System.Numerics;

namespace SharpFF.Filter.Independent;

internal sealed class SignatureMatcher(int wordLimit, int bagLimit, int frameLimit, int shortest, double share)
{
    /// <summary>A common part: its first frames, how many frames of the first video match, and whether nothing is left over at either end.</summary>
    public readonly record struct Match(int A, int B, int Frames, bool Whole, double Distance);

    /// <summary>Frame rate ratios: steps of 1/30 from 1/4 to 4.</summary>
    private const int RatioSteps = 30, FirstRatio = RatioSteps / 4, Ratios = 4 * RatioSteps - FirstRatio + 1;
    /// <summary>Offsets between the starts of two segments, in frames of the second video.</summary>
    private const int MaxOffset = 4 * VideoSignature.SegmentLength, Offsets = 2 * MaxOffset + 1;
    /// <summary>So many of the strongest parameter sets are tried.</summary>
    private const int Tries = 3;
    /// <summary>Growing stops when so many frames in a row do not match.</summary>
    private const int MaxGap = 8;
    /// <summary>Frames with less than half a grey level of contrast (the confidence has eight steps for one) say nothing.</summary>
    private const int MinConfidence = 4;

    private readonly ushort[] _votes = new ushort[Ratios * Offsets];
    private readonly int[] _partner = new int[VideoSignature.SegmentLength], _distance = new int[VideoSignature.SegmentLength];

    public Match? Find(VideoSignature a, VideoSignature b, bool first)
    {
        Match? best = null;
        var bagsA = Bags(a);
        var bagsB = Bags(b);
        for (int i = 0; i < a.Segments; i++)
            for (int j = 0; j < b.Segments; j++)
            {
                if (!Similar(bagsA.AsSpan(i * 20, 20), bagsB.AsSpan(j * 20, 20))) continue;
                if (Refine(a, b, i, j) is not { } m) continue;
                if (first) return m;
                if (best is not { } o || m.Frames > o.Frames || m.Frames == o.Frames && m.Distance < o.Distance) best = m;
            }
        return best;
    }

    private static ulong[] Bags(VideoSignature v)
    {
        var bags = new ulong[v.Segments * 20];
        for (int i = 0; i < v.Segments; i++) v.Bag(i, bags.AsSpan(i * 20, 20));
        return bags;
    }

    /// <summary>Stage 1: more than half of the five Jaccard distances and their sum are below the limits.</summary>
    private bool Similar(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
    {
        int near = 0;
        long sum = 0;
        for (int k = 0; k < VideoSignature.Words; k++)
        {
            int common = 0, all = 0;
            for (int i = k * 4; i < k * 4 + 4; i++)
            {
                common += BitOperations.PopCount(a[i] & b[i]);
                all += BitOperations.PopCount(a[i] | b[i]);
            }
            int d = 65536 - 65536 * common / all;
            if (d < wordLimit) near++;
            sum += d;
        }
        return near > VideoSignature.Words / 2 && sum < bagLimit;
    }

    private static int Distance(VideoSignature a, int i, VideoSignature b, int j)
    {
        ReadOnlySpan<ulong> x = a.Bits(i), y = b.Bits(j);
        int d = 0;
        for (int k = 0; k < x.Length && k < y.Length; k++) d += BitOperations.PopCount(x[k] ^ y[k]);
        return d;
    }

    /// <summary>Stage 2: each frame of the first segment votes, together with each later one, for the line through them and their best partners.</summary>
    private Match? Refine(VideoSignature a, VideoSignature b, int segmentA, int segmentB)
    {
        int sa = segmentA * VideoSignature.SegmentStep, sb = segmentB * VideoSignature.SegmentStep;
        int na = a.SegmentEnd(segmentA) - sa + 1, nb = b.SegmentEnd(segmentB) - sb + 1, strong = 0;
        for (int i = 0; i < na; i++)
        {
            (_partner[i], _distance[i]) = (-1, frameLimit);
            for (int j = 0; j < nb; j++)
                if (Distance(a, sa + i, b, sb + j) is var d && d < _distance[i]) (_partner[i], _distance[i]) = (j, d);
            if (_partner[i] >= 0) strong++;
        }
        if (strong == 0) return null;
        Match? best = null;
        if (strong == 1)
        {
            for (int i = 0; i < na; i++) if (_partner[i] >= 0) best = Grow(a, b, sa + i, sb + _partner[i], 1);
            return best;
        }

        _votes.AsSpan().Clear();
        for (int i = 0; i < na; i++)
        {
            if (_partner[i] < 0) continue;
            for (int k = i + 1; k < na; k++)
            {
                int run = k - i, rise = _partner[k] - _partner[i];
                if (_partner[k] < 0 || rise <= 0) continue;
                int r = (rise * RatioSteps + run / 2) / run - FirstRatio;
                if ((uint)r < Ratios) _votes[r * Offsets + Offset(i, r)]++;
            }
        }
        for (int t = 0; t < Tries; t++)
        {
            int top = 0;
            for (int i = 1; i < _votes.Length; i++) if (_votes[i] > _votes[top]) top = i;
            if (_votes[top] == 0) break;
            int r = top / Offsets, offset = top % Offsets;
            // the closest pair of frames that voted for this line
            int from = -1;
            for (int i = 0; i < na; i++) if (_partner[i] >= 0 && Math.Abs(Offset(i, r) - offset) <= 1 && (from < 0 || _distance[i] < _distance[from])) from = i;
            if (from >= 0 && Grow(a, b, sa + from, sb + _partner[from], (double)(r + FirstRatio) / RatioSteps) is { } m && (best is not { } o || m.Frames > o.Frames)) best = m;
            // votes next to the peak stand for the same line
            for (int y = Math.Max(r - 2, 0); y <= Math.Min(r + 2, Ratios - 1); y++)
                for (int x = Math.Max(offset - 3, 0); x <= Math.Min(offset + 3, Offsets - 1); x++) _votes[y * Offsets + x] = 0;
        }
        return best;
    }

    private int Offset(int i, int ratio) => _partner[i] - (i * (ratio + FirstRatio) + RatioSteps / 2) / RatioSteps + MaxOffset;

    /// <summary>
    /// Stage 3: follows the line from one pair of frames in both directions. A frame may also match a neighbour of its partner, and the line goes on from
    /// there, which makes up for the rounding of the ratio.
    /// </summary>
    private Match? Grow(VideoSignature a, VideoSignature b, int i, int j, double ratio)
    {
        int good = 1, clear = a.Confidence[i] >= MinConfidence ? 1 : 0;
        long distance = Distance(a, i, b, j);
        var (firstA, firstB) = Follow(a, b, i, j, ratio, -1, ref good, ref clear, ref distance);
        var (lastA, lastB) = Follow(a, b, i, j, ratio, 1, ref good, ref clear, ref distance);
        int length = lastA - firstA + 1;
        if (length < shortest || good < share * length || clear * 2 < good) return null;
        bool whole = (firstA == 0 || firstB == 0) && (lastA == a.Count - 1 || lastB == b.Count - 1);
        return new(firstA, firstB, good, whole, (double)distance / good);
    }

    private (int A, int B) Follow(VideoSignature a, VideoSignature b, int i, int j, double ratio, int step, ref int good, ref int clear, ref long distance)
    {
        var end = (i, j);
        double at = j;
        // how many frames may have the same partner
        int uses = 1, most = (int)Math.Ceiling(1 / ratio);
        for (int gap = 0; gap < MaxGap;)
        {
            i += step;
            at += step * ratio;
            int near = (int)Math.Round(at);
            if ((uint)i >= a.Count || near < -1 || near > b.Count) break;
            int best = frameLimit, partner = -1;
            for (int k = 0; k < 3; k++)
            {
                int c = near + (k == 0 ? 0 : k == 1 ? step : -step);
                if ((uint)c >= b.Count || (c - end.j) * step < (uses < most ? 0 : 1)) continue;
                if (Distance(a, i, b, c) is var d && d < best) (best, partner) = (d, c);
            }
            if (partner < 0)
            {
                gap++;
                continue;
            }
            gap = 0;
            if (partner != near) at = partner;
            uses = partner == end.j ? uses + 1 : 1;
            end = (i, partner);
            good++;
            distance += best;
            if (a.Confidence[i] >= MinConfidence) clear++;
        }
        return end;
    }
}
