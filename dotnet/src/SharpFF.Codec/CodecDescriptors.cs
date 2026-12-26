// Port of libavcodec/codec_desc.c lookups (LGPL-2.1-or-later). Data: CodecId.g.cs.
using System.Collections.Frozen;
using SharpFF.Util;

namespace SharpFF.Codec;

[Flags]
public enum CodecProps { IntraOnly = 1, Lossy = 2, Lossless = 4, Reorder = 8, Fields = 16, Enhancement = 32, BitmapSub = 1 << 16, TextSub = 1 << 17 }

public sealed record CodecDescriptor(CodecId Id, MediaType Type, string Name, string? LongName, CodecProps Props);

public static partial class CodecDescriptors
{
    private static readonly CodecDescriptor[] s_all = BuildTable();
    private static readonly FrozenDictionary<CodecId, CodecDescriptor> s_byId = s_all.ToFrozenDictionary(static d => d.Id);
    private static readonly FrozenDictionary<string, CodecDescriptor> s_byName = s_all.ToFrozenDictionary(static d => d.Name);

    public static CodecDescriptor? TryGet(CodecId id) => s_byId.GetValueOrDefault(id);
    public static CodecDescriptor? FromName(string name) => s_byName.GetValueOrDefault(name);
    /// <summary>avcodec_get_name.</summary>
    public static string GetName(CodecId id) => id == CodecId.None ? "none" : TryGet(id)?.Name ?? "unknown_codec";
}
