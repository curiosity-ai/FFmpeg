// Port of libavformat/nut.c and nut.h (LGPL-2.1-or-later).
using SharpFF.Format.Core;
using SharpFF.Util;

namespace SharpFF.Format.Nut;

internal static class Nut
{
    public const ulong Main = 0x4E4D7A561F5F04AD, Stream = 0x4E5311405BF2F9DB, Sync = 0x4E4BE4ADEECA4569, Index = 0x4E58DD672F23E64E, Info = 0x4E49AB68B596BA78;

    // frame flags
    public const int Key = 1, CodedPts = 8, StreamId = 16, SizeMsb = 32, Checksum = 64, Reserved = 128, SmData = 256, HeaderIdx = 1024, MatchTime = 2048, Coded = 4096, Invalid = 8192;
    // syncpoint flags
    public const int Broadcast = 1, Pipe = 2;

    public static readonly (string Name, Disposition Flag)[] Dispositions =
    [
        ("default", Disposition.Default), ("dub", Disposition.Dub), ("original", Disposition.Original), ("comment", Disposition.Comment), ("lyrics", Disposition.Lyrics), ("karaoke", Disposition.Karaoke),
    ];

    public static readonly (string Native, string Generic)[] MetadataConv =
    [
        ("Author", "artist"), ("X-CreationTime", "date"), ("CreationTime", "date"), ("SourceFilename", "filename"), ("X-Language", "language"),
        ("X-Disposition", "disposition"), ("X-Replaces", "replaces"), ("X-Depends", "depends"), ("X-Uses", "uses"), ("X-UsesFont", "usesfont"),
    ];

    /// <summary>ff_metadata_conv_ctx.</summary>
    public static void Convert(Dictionary<string, string> global, List<MediaStream> streams, List<Chapter> chapters, bool toNative)
    {
        FormatUtil.Convert(global, MetadataConv, toNative);
        foreach (var s in streams) FormatUtil.Convert(s.Metadata, MetadataConv, toNative);
        foreach (var c in chapters) FormatUtil.Convert(c.Metadata, MetadataConv, toNative);
    }
}

internal struct FrameCode
{
    public ushort Flags, SizeMul, SizeLsb;
    public short PtsDelta;
    public int StreamId;
    public byte ReservedCount, HeaderIdx;
}

internal sealed class NutStream
{
    public int LastFlags, MsbPtsShift, MaxPtsDistance;
    public bool SkipUntilKeyFrame, HasTimeBase;
    public long LastPts;
    public int TimeBaseId;
    public Rational TimeBase;
    public long[] KeyframePts = [];

    /// <summary>ff_lsb2full.</summary>
    public long Lsb2Full(long lsb)
    {
        long mask = (1L << MsbPtsShift) - 1, delta = LastPts - mask / 2;
        return ((lsb - delta) & mask) + delta;
    }

    /// <summary>ff_nut_reset_ts.</summary>
    public static void Reset(NutStream[] streams, Rational tb, long val)
    {
        foreach (var s in streams)
            s.LastPts = MathUtil.RescaleRnd(val, tb.Num * (long)s.TimeBase.Den, tb.Den * (long)s.TimeBase.Num, Rounding.Down);
    }
}

/// <summary>The syncpoints in file order (a tree in C).</summary>
internal sealed class Syncpoints
{
    public struct Point { public long Pos, BackPtr, Ts; }

    private readonly List<Point> _p = [];
    public int Added;

    private int Find(long key, bool byTs)
    {
        int lo = 0, hi = _p.Count;
        while (lo < hi)
        {
            int m = (lo + hi) >> 1;
            if ((byTs ? _p[m].Ts : _p[m].Pos) < key) lo = m + 1; else hi = m;
        }
        return lo;
    }

    /// <summary>ff_nut_add_sp.</summary>
    public void Add(long pos, long backPtr, long ts)
    {
        Added++;
        int i = Find(pos, false);
        if (i < _p.Count && _p[i].Pos == pos) return;
        _p.Insert(i, new() { Pos = pos, BackPtr = backPtr, Ts = ts });
    }

    public int Count => _p.Count;
    public Point this[int i] => _p[i];

    /// <summary>av_tree_find: the match, and the points strictly before and after the key.</summary>
    public Point? Find(long key, bool byTs, ref Point before, ref Point after)
    {
        int i = Find(key, byTs);
        if (i > 0) before = _p[i - 1];
        bool hit = i < _p.Count && (byTs ? _p[i].Ts : _p[i].Pos) == key;
        int j = hit ? i + 1 : i;
        if (j < _p.Count) after = _p[j];
        return hit ? _p[i] : null;
    }
}
