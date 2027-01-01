// Port of the demuxer structures of libavformat/isom.h (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Codec.Vorbis;
using SharpFF.Util;

namespace SharpFF.Format.Mov;

/// <summary>MOVAtom; Size excludes the size and type fields.</summary>
internal struct MovAtom(uint type, long size)
{
    public uint Type = type;
    public long Size = size;
}

/// <summary>MOVTimeToSample: per sample timing.</summary>
internal struct TimeToSample
{
    public uint Duration;
    public int Offset;
    /// <summary>Timing supplied for this coded sample.</summary>
    public bool Present;
    /// <summary>First sample of a trun.</summary>
    public bool RunStart;
}

internal record struct SttsEntry(uint Count, uint Duration);
internal record struct CttsEntry(uint Count, int Offset);
internal record struct SbgpEntry(uint Count, uint Index);

/// <summary>MOVStsc. Index is the first index entry of these chunks or fragment, int.MaxValue if none.</summary>
internal struct StscEntry { public int First, Count, Id, Index; }

internal struct EditEntry
{
    public long Duration, Time;
    /// <summary>Start on the track timeline, or long.MaxValue until mapped.</summary>
    public long PresentationStart;
    public float Rate;
}

/// <summary>MOVIndexRange: a run of coded index entries as presented by one edit.</summary>
internal struct IndexRange
{
    public long Start, End, MediaStart, MediaEnd, PresentationStart, DtsOffset;
    /// <summary>Earliest decode time when continuing a GOP across edits.</summary>
    public long FirstDts;
    /// <summary>Edit duration in movie ticks, or track ticks with best_fit_ts.</summary>
    public long Duration;
    /// <summary>The next forward audio edit may reuse the last packet on a pipe.</summary>
    public bool BufferPreroll;
}

/// <summary>MOVSampleCursor. Range is an index into IndexRanges.</summary>
internal record struct SampleCursor(int Range, int Index);

internal sealed class SampleDescription
{
    public byte[]? Palette;
    public VorbisPacketParser? Vorbis;
    public byte[] ExtraData = [];
    public int SampleRate, FrameSize;
}

internal sealed class TrackReference(uint name)
{
    public readonly uint Name = name;
    public readonly List<uint> Ids = [];
}

internal record struct TrackExtends(uint TrackId, uint StsdId, uint Duration, uint Size, uint Flags);

/// <summary>MOVFragmentStreamInfo.</summary>
internal struct FragStreamInfo()
{
    public int Id, IndexBase = -1, StsdId = -1, Samples;
    public EncryptionIndex? Encryption;
    public long SidxPts = FFConst.NoPts, FirstTfraPts = FFConst.NoPts, TfdtDts = FFConst.NoPts, NextTrunDts = FFConst.NoPts;
}

internal sealed class FragIndexItem
{
    public long MoofOffset, MoofEnd;
    public bool HeadersRead;
    public int Current;
    public FragStreamInfo[] Streams = [];
}

/// <summary>MOVStreamContext.</summary>
internal sealed class MovTrack
{
    public int Id, FfIndex, PseudoStreamId, DrefId, Width, Height, HSpacing, VSpacing, DtsShift, TimeScale;
    /// <summary>best_fit_ts: time scale the sample table was moved from, 0 if it was not.</summary>
    public int StoredTimeScale;
    public long[] ChunkOffsets = [];
    public int ChunkCount;
    public TimeToSample[] Tts = [];
    public int TtsCount;
    public SttsEntry[]? Stts;
    public int SttsCount;
    public byte[]? Sdtp;
    public CttsEntry[] Ctts = [];
    public int CttsCount;
    public StscEntry[] Stsc = [];
    /// <summary>StscCount excludes the StscFragmentCount fragment runs that follow the chunk runs.</summary>
    public int StscCount, StscFragmentCount, StscIndex;
    public uint[] Stps = [];
    public int StpsCount;
    public EditEntry[]? Elst;
    public int ElstCount;
    public bool ElstUpdated;
    /// <summary>Mapped sample count, -1 to rebuild, int.MaxValue if appends need no remapping.</summary>
    public int ElstSamples;
    public uint SampleSize, StszSampleSize, SampleCount;
    public uint[]? SampleSizes;
    public bool KeyframeAbsent;
    public int[]? Keyframes;
    public int KeyframeCount;
    public long TimeOffset, MinCorrectedPts;
    public int StblIndexEntries;
    public long StblEnd, MediaDuration, FirstFragOffset, EditReadEnd;
    public SampleCursor Current;
    public bool SeekPending, TfraUsesEditOffset;
    public long LastEditDts, LastShownDts;
    public int PacketSkip;
    public readonly Queue<Packet> EditPreroll = new();
    public long EditPrerollLast;
    public IndexRange[] Ranges = [];
    public int RangeCount;
    /// <summary>Terminating range for samples indexed after the edits, and the last edit when it also maps those; -1 for none.</summary>
    public int TailRange = -1, OpenEdit = -1;
    public uint BytesPerFrame, SamplesPerFrame;
    public short AudioCid;
    public readonly List<TrackReference> Tref = [];
    public long DataSize;
    public uint TmcdFlags;
    public byte TmcdFrames;
    public long TrackEnd;
    public SbgpEntry[]? RapGroup, SyncGroup;
    public int RapGroupCount, SyncGroupCount;
    public byte[]? SgpdSync;
    public int SampleOffsetsCount;
    public int[]? OpenKeySamples;
    public uint MinSampleDuration;
    public int FramesForFps;
    public long DurationForFps;
    public SampleDescription[]? Stsd;
    public int StsdCount, StsdVersion, StsdGamaTrc, StsdColrTrc;
    public SampleDescription? LastStsd;
    public byte[]? LastPalette;
    public long VorbisNextIndex;
    public int[]? DisplayMatrix;
    public byte[]? Mastering, ContentLight, Ambient, Spherical, Stereo3D;
    public uint Format;
    public long SidxEnd;
    public bool HasSidx;
    /// <summary>The bytes that C has allocated for the stts table.</summary>
    public long SttsAllocated;
    /// <summary>The track header was accepted (sc->pb is set).</summary>
    public bool Readable;
    /// <summary>The paths of the aliases in the dref atom, without the other entries.</summary>
    public List<string?>? DataPaths;

    /// <summary>MOVStreamContext.cenc: defaults for encrypted samples, the index of the sample table and the last fragment used.</summary>
    public EncryptionInfo? Encryption;
    public EncryptionIndex? EncryptionIndex;
    public bool IsProtected;
    public int IvSize, EncryptionFragment;
    /// <summary>MOVUncc and MOVCmpd: layout of uncompressed video.</summary>
    public UncvLayout? Uncv;
    public ushort[]? UncvTypes;
    /// <summary>heif_extents: the parts of the only sample.</summary>
    public List<(long Offset, long Length)>? Extents;
    /// <summary>The substreams of an IAMF track share this object; StreamIdOffset is added to their ids.</summary>
    public Iamf.IamfReader? Iamf;
    public int StreamIdOffset;
    public AesCtr? Ctr;
    public System.Security.Cryptography.Aes? Cbc;

    public TrackReference? FindRef(uint name) => Tref.Find(t => t.Name == name);
}
