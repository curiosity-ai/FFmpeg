// Port of the structures of libavformat/matroskadec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Matroska;

internal sealed class EbmlHeader
{
    public ulong Version, MaxSize, IdLength, DocTypeVersion;
    public string? DocType;
}

internal sealed class MkvEncoding
{
    public ulong Scope, Type, Algo, EncryptionAlgo;
    public byte[]? Settings, KeyId;
}

internal sealed class MkvColor
{
    public ulong Matrix, SitingHorz, SitingVert, Range, Transfer, Primaries, MaxCll, MaxFall;
    /// <summary>Red, green, blue and white x, y.</summary>
    public readonly double[] Chroma = new double[8];
    public double MaxLuminance, MinLuminance;
    public bool HasMinLuminance;
}

internal sealed class MkvVideo
{
    public double FrameRate, Yaw, Pitch, Roll;
    public ulong DisplayWidth, DisplayHeight, PixelWidth, PixelHeight, CroppedWidth, CroppedHeight, CropT, CropL, CropB, CropR,
        DisplayUnit, Interlaced, FieldOrder, StereoMode, AlphaMode, ProjectionType;
    public byte[]? ColorSpace, ProjectionPrivate;
    public MkvColor? Color;
}

internal sealed class MkvAudio
{
    public double SampleRate, OutSampleRate;
    public ulong BitDepth, Channels, BufTimecode;
    // real audio header (extracted from the codec private data)
    public int CodedFrameSize, SubPacketH, FrameSize, SubPacketSize, SubPacketCnt, PktCnt;
    public byte[]? Buf;
}

internal sealed class MkvPlane
{
    public ulong Uid, Type;
}

internal sealed class MkvBlockAddMapping
{
    public ulong Value, Type;
    public string? Name;
    public byte[]? ExtraData;
}

/// <summary>MatroskaSeekPoint: a cluster position (negative: none) and the time of the block a seek lands on.</summary>
internal record struct MkvSeekPoint(long Pos, long Ts)
{
    public static readonly MkvSeekPoint None = new(-1, 0);
}

internal sealed class MkvTrack
{
    public ulong Num, Uid, Type, DefaultDuration, FlagDefault, FlagForced, FlagComment, FlagHearingImpaired, FlagVisualImpaired, FlagTextDescriptions,
        FlagOriginal, SeekPreroll, CodecDelay, MaxBlockAdditionalId;
    public bool HasFlagOriginal;
    public string? Name, CodecId, Language;
    public byte[]? CodecPrivate;
    /// <summary>codec_priv.size; the C code shortens it without touching the buffer.</summary>
    public int PrivateSize;
    public double TimeScale;
    public readonly MkvVideo Video = new();
    public readonly MkvAudio Audio = new();
    public readonly List<MkvPlane> Planes = [];
    public readonly List<MkvEncoding> Encodings = [];
    public readonly List<MkvBlockAddMapping> Mappings = [];

    public MediaStream? Stream;
    public long CodecDelayTb, EndTimecode;
    public int PrimingFramesRead, SbrCoreRate;
    /// <summary>Block padding of each packet read while probing.</summary>
    public List<(long Ns, int Lace, int Laces)>? Padding;
    public bool MsCompat, NeedsDecoding, HasPalette;
    public byte[]? Palette;

    // best_fit_ts: timestamps in samples, rebuilt from the packet lengths
    public bool ExactAudio, GridVaries;
    public Rational TickTb;
    public int PacketSamples, GridStep;
    public long TsTolerance, NextPts, GridOrigin;

    public bool StartSearched, StartLocated, SeekSkip;
    public long StartPos, StartTs, SeekSkipTs;
    public MkvSeekPoint SeekLanding;

    public ReadOnlySpan<byte> Private => CodecPrivate.AsSpan(0, PrivateSize);
}

internal sealed class MkvAttachment
{
    public ulong Uid;
    public string? FileName, Description, Mime;
    public byte[]? Data;
    public MediaStream? Stream;
}

internal sealed class MkvChapter
{
    public ulong Start, End, Uid, FlagHidden;
    public string? Title;
    public Chapter? Chapter;
}

internal sealed class MkvEdition
{
    public ulong FlagHidden, FlagDefault, FlagOrdered;
    public readonly List<MkvChapter> Chapters = [];
}

internal sealed class MkvTag
{
    public string? Name, String, Lang;
    public ulong Default;
    public readonly List<MkvTag> Sub = [];
}

internal sealed class MkvTags
{
    public string? TargetType;
    public ulong TargetTypeValue, TrackUid, ChapterUid, AttachUid;
    public readonly List<MkvTag> Tags = [];
}

internal sealed class MkvSeekHead
{
    public ulong Id, Pos;
}

internal struct MkvCuePosition
{
    public int Cue;
    public ulong Track, Pos;
}

/// <summary>The cues as flat arrays; positions refer to their cue by number.</summary>
internal sealed class MkvCues
{
    public ulong[] Times = [];
    public MkvCuePosition[] Positions = [];
    public int Count, PositionCount;

    public void AddCue()
    {
        if (Count == Times.Length) Array.Resize(ref Times, Math.Max(64, Count * 2));
        Times[Count++] = 0;
    }

    public void AddPosition()
    {
        if (PositionCount == Positions.Length) Array.Resize(ref Positions, Math.Max(64, PositionCount * 2));
        Positions[PositionCount++] = new() { Cue = Count - 1 };
    }
}

internal sealed class MkvBlockMore
{
    public ulong Id;
    public byte[]? Data;
}

/// <summary>MatroskaCluster and the MatroskaBlock in it.</summary>
internal sealed class MkvCluster
{
    public readonly Packet Bin = new();
    public ulong Duration, NonSimple, Timecode;
    public long Reference, DiscardPadding, Pos;
    public uint ReferenceCount;
    public readonly List<MkvBlockMore> BlockMore = [];

    public void ResetBlock()
    {
        Bin.Unref();
        Duration = NonSimple = 0;
        Reference = DiscardPadding = 0;
        ReferenceCount = 0;
        BlockMore.Clear();
    }
}

/// <summary>MatroskaClusterProbe: a cluster as a seek reads it, without the demuxer.</summary>
internal struct MkvClusterProbe
{
    /// <summary>End is long.MaxValue until a cluster of unknown size is read through; Next is the child the next probe reads.</summary>
    public long Pos, End, Next;
    public ulong Time;
}
