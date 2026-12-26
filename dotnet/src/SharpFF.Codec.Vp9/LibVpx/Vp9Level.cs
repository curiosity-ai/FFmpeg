// Port of the VP9 levels of libvpx vp9/encoder/vp9_encoder.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using SharpFF.Util;

namespace SharpFF.Codec.LibVpx;

/// <summary>Vp9LevelSpec: the limits of a level, or what a stream has used so far.</summary>
internal sealed class Vp9LevelSpec
{
    public int Level, MaxColTiles, MaxRefBuffers;
    public ulong MaxSampleRate;
    public uint MaxPictureSize, MaxBreadth, MinAltRefDistance;
    public double AverageBitrate, MaxCpbSize, CompressionRatio;
}

/// <summary>Vp9LevelInfo and LevelConstraint: measures the level of the stream and stops when it leaves the wanted one.</summary>
internal sealed class Vp9Level
{
    /// <summary>LEVEL_AUTO: choose tiles and golden frame intervals that suit a level.</summary>
    public const int Auto = 1, Max = 255;
    private const int FrameWindow = 128, CpbWindow = 4;
    private const double SampleRateGrace = 0.015;

    public static readonly Vp9LevelSpec[] Specs =
    [
        Make(10, 829440, 36864, 512, 200, 400, 2, 1, 4, 8), Make(11, 2764800, 73728, 768, 800, 1000, 2, 1, 4, 8),
        Make(20, 4608000, 122880, 960, 1800, 1500, 2, 1, 4, 8), Make(21, 9216000, 245760, 1344, 3600, 2800, 2, 2, 4, 8),
        Make(30, 20736000, 552960, 2048, 7200, 6000, 2, 4, 4, 8), Make(31, 36864000, 983040, 2752, 12000, 10000, 2, 4, 4, 8),
        Make(40, 83558400, 2228224, 4160, 18000, 16000, 4, 4, 4, 8), Make(41, 160432128, 2228224, 4160, 30000, 18000, 4, 4, 5, 6),
        Make(50, 311951360, 8912896, 8384, 60000, 36000, 6, 8, 6, 4), Make(51, 588251136, 8912896, 8384, 120000, 46000, 8, 8, 10, 4),
        Make(52, 1176502272, 8912896, 8384, 180000, 90000, 8, 8, 10, 4), Make(60, 1176502272, 35651584, 16832, 180000, 90000, 8, 16, 10, 4),
        Make(61, 2353004544, 35651584, 16832, 240000, 180000, 8, 16, 10, 4), Make(62, 4706009088, 35651584, 16832, 480000, 360000, 8, 16, 10, 4),
    ];

    /// <summary>get_level_index: -1 for the special values.</summary>
    public static int IndexOf(int level) => Array.FindIndex(Specs, s => s.Level == level);

    private readonly (long Ts, uint LumaSamples, uint Size)[] _window = new (long, uint, uint)[FrameWindow];
    private int _start, _count, _refreshMap;
    private uint _framesSinceAltRef;
    private bool _seenAltRef, _failed;
    private ulong _uncompressed, _compressed;
    private double _timeEncoded;
    private readonly Vp9LevelSpec _used = new() { MinAltRefDistance = int.MaxValue };

    private int _index = -1, _maxFrameSize = int.MaxValue;
    private double _maxCpbSize = int.MaxValue;

    private static Vp9LevelSpec Make(int level, ulong rate, uint size, uint breadth, double bitrate, double cpb, double ratio, int tiles, uint distance, int buffers) => new()
    {
        Level = level, MaxSampleRate = rate, MaxPictureSize = size, MaxBreadth = breadth, AverageBitrate = bitrate, MaxCpbSize = cpb, CompressionRatio = ratio,
        MaxColTiles = tiles, MinAltRefDistance = distance, MaxRefBuffers = buffers,
    };

    /// <summary>set_level_constraint: limits the stream to a level, or not when the number is no level.</summary>
    public void SetTarget(int level)
    {
        _index = IndexOf(level);
        if (_index >= 0) _maxCpbSize = Specs[_index].MaxCpbSize * 1000.0;
    }

    /// <summary>init_level_constraint.</summary>
    public void ClearTarget()
    {
        _index = -1;
        _maxCpbSize = _maxFrameSize = int.MaxValue;
        _failed = false;
    }

    /// <summary>
    /// log_tile_cols_from_picsize_level. C starts at entry LEVEL_1 = 10 of its table, which is level 5.2, so the smallest answer is 8 columns.
    /// </summary>
    public static int Log2TileColumns(int width, int height)
    {
        uint size = (uint)(width * height), breadth = (uint)Math.Max(width, height);
        for (int i = 10; i < Specs.Length; i++)
            if (Specs[i].MaxPictureSize >= size && Specs[i].MaxBreadth >= breadth) return BitOperations.Log2((uint)Specs[i].MaxColTiles);
        return int.MaxValue;
    }

    /// <summary>vp9_get_level: the lowest level that allows what was used, 0 when none does.</summary>
    public int Current()
    {
        var u = _used;
        foreach (var s in Specs)
            if (!((double)u.MaxSampleRate > (double)s.MaxSampleRate * (1 + SampleRateGrace) || u.MaxPictureSize > s.MaxPictureSize || u.MaxBreadth > s.MaxBreadth
                || u.AverageBitrate > s.AverageBitrate || u.MaxCpbSize > s.MaxCpbSize || u.CompressionRatio < s.CompressionRatio || u.MaxColTiles > s.MaxColTiles
                || u.MinAltRefDistance < s.MinAltRefDistance || u.MaxRefBuffers > s.MaxRefBuffers)) return s.Level;
        return 0;
    }

    /// <summary>level_rc_framerate.</summary>
    public void LimitFrameBandwidth(ref Vp9RateState rc, bool intra, bool altRef)
    {
        if (_index < 0 || _failed) return;
        rc.MaxFrameBandwidth = Math.Min(rc.MaxFrameBandwidth, _maxFrameSize);
        rc.MaxFrameBandwidth = Math.Min(rc.MaxFrameBandwidth, (int)(_maxCpbSize * (intra ? 0.5 : altRef ? 0.4 : 0.2)));
    }

    /// <summary>update_level_info.</summary>
    public void Update(Vp9Common cm, int size, bool altRef, long timeStamp, long endTimeStamp, long firstTimeStamp, int refreshMask, int usedMask)
    {
        var u = _used;
        uint pictureSize = (uint)(cm.Width * cm.Height), breadth = (uint)Math.Max(cm.Width, cm.Height);
        _compressed += (ulong)size;
        if (cm.ShowFrame)
        {
            _uncompressed += pictureSize + 2 * (pictureSize >> (cm.SubX + cm.SubY));
            _timeEncoded = (endTimeStamp - firstTimeStamp) / 10000000.0;
        }
        if (altRef)
        {
            if (!_seenAltRef) _seenAltRef = true;
            else if (_framesSinceAltRef < u.MinAltRefDistance) u.MinAltRefDistance = _framesSinceAltRef;
            _framesSinceAltRef = 0;
        }
        else _framesSinceAltRef++;
        int slot;
        if (_count < FrameWindow - 1) slot = (_start + _count++) % FrameWindow;
        else
        {
            slot = _start;
            _start = (slot + 1) % FrameWindow;
        }
        _window[slot] = (timeStamp, pictureSize, (uint)size);
        if (cm.FrameType == Vp9Const.KeyFrame) _refreshMap = 0;
        else
        {
            _refreshMap |= refreshMask;
            if (!cm.IntraOnly) _refreshMap |= usedMask;
            u.MaxRefBuffers = Math.Max(u.MaxRefBuffers, BitOperations.PopCount((uint)_refreshMap & 255));
        }
        u.AverageBitrate = _compressed / 125.0 / _timeEncoded;
        ulong samples = 0;
        long end = 0;
        for (int i = 0; i < _count; i++)
        {
            var f = Newest(i);
            if (i == 0) end = f.Ts;
            if ((ulong)(end - f.Ts) >= 10000000) break;
            samples += f.LumaSamples;
        }
        u.MaxSampleRate = Math.Max(u.MaxSampleRate, samples);
        u.MaxCpbSize = Math.Max(u.MaxCpbSize, WindowSize(CpbWindow));
        u.MaxPictureSize = Math.Max(u.MaxPictureSize, pictureSize);
        u.MaxBreadth = Math.Max(u.MaxBreadth, breadth);
        u.CompressionRatio = (double)_uncompressed * cm.BitDepth / _compressed / 8.0;
        u.MaxColTiles = Math.Max(u.MaxColTiles, 1 << cm.Log2TileCols);
        if (_index < 0 || _failed) return;
        var s = Specs[_index];
        if (u.MaxPictureSize > s.MaxPictureSize) Fail("The picture size is too large.");
        if (u.MaxBreadth > s.MaxBreadth) Fail("The picture width/height is too large.");
        if ((double)u.MaxSampleRate > (double)s.MaxSampleRate * (1 + SampleRateGrace)) Fail("The luma sample rate is too large.");
        if (u.MaxColTiles > s.MaxColTiles) Fail("Too many column tiles are used.");
        if (u.MinAltRefDistance < s.MinAltRefDistance) Fail("The alt-ref distance is too small.");
        if (u.MaxRefBuffers > s.MaxRefBuffers) Fail("Too many reference buffers are used.");
        if (u.MaxCpbSize > s.MaxCpbSize) Fail("The CPB size is too large.");
        _maxFrameSize = (int)((s.MaxCpbSize - WindowSize(CpbWindow - 1)) * 1000.0);
        if (_count < CpbWindow - 1) _maxFrameSize >>= 1;
    }

    private (long Ts, uint LumaSamples, uint Size) Newest(int i) => _window[(_start + _count - 1 - i) % FrameWindow];

    private double WindowSize(int frames)
    {
        double size = 0;
        for (int i = 0; i < Math.Min(frames, _count); i++) size += Newest(i).Size;
        return size / 125.0;
    }

    private void Fail(string reason)
    {
        _failed = true;
        throw new SharpFFException(ErrorCode.Bug, $"Failed to encode to the target level {Specs[_index].Level}. {reason}");
    }
}
