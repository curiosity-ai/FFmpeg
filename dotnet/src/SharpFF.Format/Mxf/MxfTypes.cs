// Port of the types of libavformat/mxfdec.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Mxf;

internal enum SetType
{
    None, MaterialPackage, SourcePackage, SourceClip, TimecodeComponent, PulldownComponent, Sequence, MultipleDescriptor, Descriptor, Track, CryptoContext,
    Preface, Identification, ContentStorage, SubDescriptor, IndexTableSegment, EssenceContainerData, EssenceGroup, TaggedValue, TapeDescriptor, AvcSubDescriptor,
    AudioChannelLabel, SoundfieldGroupLabel, GroupOfSoundfieldGroupsLabel, Ffv1SubDescriptor, Jpeg2000SubDescriptor, Count,
}

internal enum Wrapping { Unknown, Frame, Clip }

internal enum MxfOp { None, Op1a, Op1b, Op1c, Op2a, Op2b, Op2c, Op3a, Op3b, Op3c, OpAtom, OpSonyOpt }

internal struct Klv
{
    public UInt128 Key;
    public long Offset, Length, Next;
    public readonly long Data => Next - Length;
}

internal sealed class MxfPartition
{
    public bool Closed, Complete;
    public int Type, IndexSid, BodySid, KagSize;
    public long Previous, EssenceOffset, EssenceLength, PackOffset, BodyOffset;
    public Klv FirstEssence;

    /// <summary>partition_score.</summary>
    public ulong Score => (Type == 4 ? 5UL : Complete ? 4UL : Closed ? 3UL : 1UL) << 60 | (ulong)PackOffset >> 4;
}

internal class MetaSet
{
    public UInt128 Key, Uid;
    public ulong Score;
}

internal sealed class CryptoContext : MetaSet
{
    public UInt128 SourceContainer;
}

internal sealed class SourceClip : MetaSet
{
    public UInt128 PackageUl, PackageUid;
    public long Duration, Start;
    public int TrackId;
}

internal sealed class MxfSequence : MetaSet
{
    public UInt128 DataDefinition;
    public UInt128[] Components = [];
}

internal sealed class TimecodeComponent : MetaSet
{
    public bool Drop;
    public int Start;
    public Rational Rate = new(0, 0);
}

internal sealed class PulldownComponent : MetaSet
{
    public UInt128 Input;
}

internal sealed class EssenceGroup : MetaSet
{
    public UInt128[] Components = [];
}

internal sealed class TaggedValue : MetaSet
{
    public string? Name, Value;
}

internal sealed class MxfTrack : MetaSet
{
    public MxfSequence? Sequence;
    public UInt128 SequenceRef;
    public int Id, IndexSid, BodySid, EditUnitsPerPacket;
    public string? Name;
    public uint Number;
    public Rational EditRate = new(0, 0);
    public bool IntraOnly;
    public long SampleCount, Duration, Origin;
    public Wrapping Wrapping;
}

[Flags]
internal enum RangeItems { None, Black = 1, White = 2, Range = 4, MaxRef = 8, MinRef = 16 }

internal sealed class MxfDescriptor : MetaSet
{
    public UInt128 Container, EssenceCodec, Codec, Primaries, Trc, Space;
    public Rational SampleRate = new(0, 0), Aspect = new(0, 0);
    public int Width, Height, FrameLayout, FieldDominance, DisplayF2Offset, Channels, BitsPerSample, SignalStandard, LinkedTrack;
    public bool HasFieldDominance, HasDisplayF2Offset;
    public long Duration = FFConst.NoPts;
    public uint Depth, Black, White, Range, RgbDepth, MaxRef, MinRef, HorizSub, VertSub;
    public RangeItems RangeItems;
    public UInt128[] Files = [], Subs = [];
    public byte[]? ExtraData, Mastering, Light;
    public PixelFormat Format = PixelFormat.None;
    public readonly byte[] PixelLayout = new byte[16];
}

internal sealed class McaSubDescriptor : MetaSet
{
    public UInt128 LinkId, SoundfieldGroup, Label;
    public UInt128[] Groups = [];
    public int Channel;
    public string? Language;
}

internal sealed class Jpeg2000SubDescriptor : MetaSet
{
    public int Csiz, Rsiz = -1, Components, Depth;
    public UInt128 Layout;
}

internal sealed class Ffv1SubDescriptor : MetaSet
{
    public byte[]? ExtraData;
}

internal sealed class MxfPackage : MetaSet
{
    public UInt128 PackageUl, PackageUid, Descriptor;
    public UInt128[] Tracks = [], Comments = [];
    public string? Name;
}

internal sealed class EssenceContainerData : MetaSet
{
    public UInt128 PackageUl, PackageUid;
    public int IndexSid, BodySid;
}

internal sealed class IndexSegment : MetaSet
{
    public uint EditUnitBytes;
    public int IndexSid, BodySid, Count;
    public Rational EditRate = new(0, 0);
    public long Start, Duration, Offset;
    public sbyte[]? TemporalOffsets;
    public byte[] Flags = [];
    public long[] StreamOffsets = [];
}

internal sealed class IndexTable
{
    public int IndexSid, BodySid;
    public long FirstDts;
    public long[] Pts = [];
    public IndexSegment[] Segments = [];
    public IndexEntry[]? FakeIndex;
    public sbyte[] Offsets = [];
}
