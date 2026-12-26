// The blackframe and cropdetect filters. Independent implementation (LGPL-2.1-or-later), not derived from the GPL files of FFmpeg.
// Sources: doc/filters.texi, libavfilter/edge_common.c (LGPL) by way of EdgeCommon.cs, libavutil/motion_vector.h,
// J. Canny, "A Computational Approach to Edge Detection" (1986); the messages, the
// metadata and the rounding of the crop rectangle were measured with the ffmpeg program.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Reports frames in which most of the luma samples are dark.</summary>
internal sealed class BlackFrameFilter : VideoFilter
{
    private long _lastKey;

    protected override void OnFrame(int pad, Frame f)
    {
        int w = In.Width, h = In.Height, threshold = Options.I("threshold");
        long dark = 0;
        if (threshold > 0) for (int y = 0; y < h; y++) dark += CountUpTo(f.Row(0, y, w), (byte)(threshold - 1));
        if (f.IsKey) _lastKey = In.FrameCount;
        int percent = (int)(dark * 100 / ((long)w * h));
        if (percent >= Options.I("amount"))
        {
            Info($"frame:{In.FrameCount} pblack:{percent} pts:{(f.Pts == FFConst.NoPts ? -1 : f.Pts)} t:{CFloat(f.Pts == FFConst.NoPts ? -1 : f.Pts * In.TimeBase.ToDouble())} type:{TypeChar(f.PictureType)} last_keyframe:{_lastKey}");
            Meta(f, "lavfi.blackframe.pblack", percent);
        }
        Send(0, f);
    }

    private static int CountUpTo(ReadOnlySpan<byte> row, byte max)
    {
        int count = 0;
        var limit = Vector256.Create(max);
        for (; row.Length >= 32; row = row[32..])
        {
            var v = Vector256.Create(row[..32]);
            count += System.Numerics.BitOperations.PopCount(Vector256.LessThanOrEqual(v, limit).ExtractMostSignificantBits());
        }
        foreach (byte b in row) if (b <= max) count++;
        return count;
    }
}

/// <summary>Finds the part of the picture inside black borders.</summary>
internal sealed class CropDetectFilter : VideoFilter
{
    private int _x1, _y1, _x2, _y2, _seen, _round, _maxOutliers, _step, _threshold;
    private float _limit;

    // for mode=mvedges
    private const int MotionVectors = 8, VectorSize = 40;
    private bool _motion;
    private int _low, _high, _minMotion;
    private byte[] _edges = [];
    private ushort[] _gradients = [];
    private sbyte[] _directions = [];
    private const int History = 15;
    private readonly int[] _history = new int[4 * History];
    private int _measured;

    protected internal override void Init()
    {
        (_seen, _maxOutliers) = (-Options.I("skip"), Options.I("max_outliers"));
        int r = Options.I("round");
        _round = r <= 1 ? 16 : r % 2 != 0 ? 2 * r : r;
        _motion = Options.I("mode") != 0;
        (_low, _high, _minMotion) = ((int)(Options.F("low") * 255 + .5), (int)(Options.F("high") * 255 + .5), Options.I("mv_threshold"));
    }

    protected internal override void ConfigureInput(Link l)
    {
        _step = l.Desc.Comp[0].Step;
        OnOptionsChanged();
        Restart();
        if (!_motion) return;
        int n = l.Width * l.Height * (Depth > 8 ? 2 : 1);
        (_edges, _gradients, _directions) = (new byte[n], new ushort[n], new sbyte[n]);
    }

    protected override void OnOptionsChanged()
    {
        _limit = Options.F("limit");
        _threshold = Round(_limit < 1 ? _limit * ((1 << Depth) - 1) : _limit);
    }

    private void Restart() => (_x1, _y1, _x2, _y2) = (In.Width - 1, In.Height - 1, 0, 0);

    protected override void OnFrame(int pad, Frame f)
    {
        if (++_seen > 0)
        {
            int reset = Options.I("reset");
            if (reset > 0 && _seen > reset)
            {
                Restart();
                (_seen, _measured) = (1, 0);
            }
            if (_motion) FollowMotion(f);
            else Narrow(f, _threshold);
            Report(f);
        }
        Send(0, f);
    }

    /// <summary>Moves each side outwards to the first line that is not black, as long as it is outside the borders so far.</summary>
    private void Narrow(Frame f, int limit)
    {
        int w = In.Width, h = In.Height;
        _y1 = Scan(f, limit, true, 0, _y1, 1) ?? _y1;
        _y2 = Scan(f, limit, true, h - 1, Math.Max(_y2, _y1), -1) ?? _y2;
        _x1 = Scan(f, limit, false, 0, _x1, 1) ?? _x1;
        _x2 = Scan(f, limit, false, w - 1, Math.Max(_x2, _x1), -1) ?? _x2;
    }

    /// <summary>The rectangle around everything that moves, widened on each side until no edge of the picture touches it.</summary>
    private void FollowMotion(Frame f)
    {
        int w = In.Width, h = In.Height;
        (_x1, _y1, _x2, _y2) = (0, 0, w - 1, h - 1);
        if (EncodingParameterView.Find(f, MotionVectors) is not { } vectors)
        {
            Log.Write(LogLevel.Warning, $"[{Instance} @ 0x0] Cannot detect: no motion vectors available");
            return;
        }
        var (x1, y1, x2, y2) = (w, h, -1, -1);
        for (ReadOnlySpan<byte> d = vectors; d.Length >= VectorSize; d = d[VectorSize..])
        {
            int x = At(d, 10), y = At(d, 12), sx = At(d, 6), sy = At(d, 8), dx = x - sx, dy = y - sy;
            // vectors that point out of the picture say nothing about its content
            if ((uint)x >= (uint)w || (uint)y >= (uint)h || (uint)sx >= (uint)w || (uint)sy >= (uint)h) continue;
            if ((long)dx * dx + (long)dy * dy < (long)_minMotion * _minMotion) continue;
            (x1, y1, x2, y2) = (Math.Min(x1, x), Math.Min(y1, y), Math.Max(x2, x), Math.Max(y2, y));
        }
        if (x2 >= 0)
        {
            if (Depth > 8) FindEdges<U16>(f);
            else FindEdges<U8>(f);
            _y1 = Widen(y1, 0, -1, true, x1, x2);
            _y2 = Widen(y2, h - 1, 1, true, x1, x2);
            _x1 = Widen(x1, 0, -1, false, y1, y2);
            _x2 = Widen(x2, w - 1, 1, false, y1, y2);
        }
        (_x1, _x2, _y1, _y2) = (Median(0, _x1), Median(1, _x2), Median(2, _y1), Median(3, _y2));
        _measured++;

        static int At(ReadOnlySpan<byte> d, int i) => BinaryPrimitives.ReadInt16LittleEndian(d[i..]);
    }

    /// <summary>The median of the last results. As in C the new one takes the place of the oldest index of the sorted list, not of the oldest result.</summary>
    private int Median(int side, int value)
    {
        var list = _history.AsSpan(side * History, History);
        list[_measured % History] = value;
        list = list[..Math.Min(_measured + 1, History)];
        list.Sort();
        return list[list.Length / 2];
    }

    /// <summary>The first place outside where two lines in a row have no edge; the starting line counts as one.</summary>
    private int Widen(int from, int border, int step, bool rows, int a, int b)
    {
        bool clean = true;
        for (int i = from + step; (border - i) * step >= 0; i += step)
        {
            bool before = clean;
            clean = !HasEdge(i, rows, a, b);
            if (clean && before) return i;
        }
        return border;
    }

    // b itself does not count, as measured
    private bool HasEdge(int line, bool row, int a, int b)
    {
        int w = In.Width;
        if (row) return _edges.AsSpan(line * w + a, b - a).ContainsAnyExcept((byte)0);
        for (int y = a; y < b; y++) if (_edges[y * w + line] != 0) return true;
        return false;
    }

    /// <summary>Canny's edge detector on the first plane.</summary>
    private void FindEdges<T>(Frame f) where T : struct, IPix
    {
        int w = In.Width, h = In.Height;
        Edges.Blur<T>(w, h, _edges, f, 0, _step / T.Size);
        Edges.Sobel<T>(w, h, _gradients, _directions, _edges);
        Array.Clear(_edges);
        Edges.NonMaximumSuppression(w, h, _edges, _directions, _gradients);
        Edges.DoubleThreshold(_low, _high, w, h, _edges, w, _edges);
    }

    /// <summary>The position after the last black line when more lines than allowed are not black.</summary>
    private int? Scan(Frame f, int limit, bool rows, int from, int to, int step)
    {
        int candidate = from, bright = 0;
        for (int i = from; i != to && (to - i) * step > 0; i += step)
            if (Mean(f, i, rows) <= limit) candidate = i + step;
            else if (++bright > _maxOutliers) return candidate;
        return null;
    }

    private int Mean(Frame f, int at, bool row)
    {
        int w = In.Width, h = In.Height, size = Depth > 8 ? 2 : 1, step = size == 2 ? 1 : _step;
        long sum = 0;
        if (row)
        {
            ReadOnlySpan<byte> r = f.Row(0, at, w * step * size);
            if (size == 2) for (int x = 0; x < w; x++) sum += U16.Get(r, x);
            else
            {
                for (; r.Length >= 32; r = r[32..]) sum += Vector256.Sum(Bytes32(Vector256.Create(r[..32])));
                foreach (byte b in r) sum += b;
            }
            return (int)(sum / (w * step));
        }
        ReadOnlySpan<byte> s = f.Data(0);
        int stride = f.Stride(0);
        s = s[(at * step * size)..];
        for (int y = 0; y < h; y++)
        {
            int o = y * stride;
            if (size == 2) sum += BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(o, 2));
            else for (int c = 0; c < step; c++) sum += s[o + c];
        }
        return (int)(sum / (h * step));

        static Vector256<ushort> Bytes32(Vector256<byte> v)
        {
            var (a, b) = Vector256.Widen(v);
            return a + b;
        }
    }

    private void Report(Frame f)
    {
        // even start, size a multiple of 'round', the rest split between both sides
        int x = _x1 + 1 & ~1, y = _y1 + 1 & ~1, w = _x2 - x + 1, h = _y2 - y + 1;
        int less = w % _round;
        (w, x) = (w - less, x + (less / 2 + 1 & ~1));
        less = h % _round;
        (h, y) = (h - less, y + (less / 2 + 1 & ~1));
        string limit = CFloat(_limit);
        Meta(f, "lavfi.cropdetect.x1", _x1);
        Meta(f, "lavfi.cropdetect.x2", _x2);
        Meta(f, "lavfi.cropdetect.y1", _y1);
        Meta(f, "lavfi.cropdetect.y2", _y2);
        Meta(f, "lavfi.cropdetect.w", w);
        Meta(f, "lavfi.cropdetect.h", h);
        Meta(f, "lavfi.cropdetect.x", x);
        Meta(f, "lavfi.cropdetect.y", y);
        Meta(f, "lavfi.cropdetect.limit", limit);
        if (WantInfo) Info($"x1:{_x1} x2:{_x2} y1:{_y1} y2:{_y2} w:{w} h:{h} x:{x} y:{y} pts:{PtsNumber(f.Pts)} t:{CFloat(f.Pts == FFConst.NoPts ? -1 : f.Pts * In.TimeBase.ToDouble())} limit:{limit} crop={w}:{h}:{x}:{y}");

        static long PtsNumber(long pts) => pts == FFConst.NoPts ? -1 : pts;
    }
}
