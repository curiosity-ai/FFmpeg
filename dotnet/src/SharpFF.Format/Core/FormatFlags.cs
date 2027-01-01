// Port of the "fflags" option of libavformat/options_table.h and avformat.h (LGPL-2.1-or-later).
using SharpFF.Codec;

namespace SharpFF.Format;

/// <summary>AVFMT_FLAG_*.</summary>
[Flags]
internal enum FormatFlags
{
    GenPts = 1, IgnoreIndex = 2, NonBlock = 4, IgnoreDts = 8, NoFillIn = 0x10, NoParse = 0x20, NoBuffer = 0x40, DiscardCorrupt = 0x100,
    FlushPackets = 0x200, BitExact = 0x400, SortDts = 0x10000, FastSeek = 0x80000, AutoBsf = 0x200000, LegacyId3CommKeys = 0x400000,
    Default = FlushPackets | AutoBsf,
}

internal static class FormatFlagsOption
{
    public static FormatFlags Get(CodecOptions o) => (FormatFlags)o.Flags("fflags", (int)FormatFlags.Default,
        ("flush_packets", 0x200), ("ignidx", 2), ("genpts", 1), ("nofillin", 0x10), ("noparse", 0x20), ("igndts", 8), ("discardcorrupt", 0x100),
        ("sortdts", 0x10000), ("fastseek", 0x80000), ("nobuffer", 0x40), ("bitexact", 0x400), ("autobsf", 0x200000), ("legacy_id3v2_comm_keys", 0x400000));
}
