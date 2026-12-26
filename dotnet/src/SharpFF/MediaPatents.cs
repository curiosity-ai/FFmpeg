using SharpFF.Codec;

namespace SharpFF;

/// <summary>
/// Keeps a program from using codecs, for example because of patents. Nothing is blocked unless you ask for it. A job that has to decode or encode
/// a blocked codec fails with <see cref="MediaError.CodecBlocked"/>; probing a file and copying its streams still works. The list is a
/// convenience and says nothing about the legal status of a codec.
/// </summary>
public static class MediaPatents
{
    /// <summary>Names of the codecs that <see cref="Block()"/> blocks. That a codec is or is not in it says nothing about its legal status.</summary>
    public static IReadOnlyList<string> Codecs { get; } = [.. CodecPolicy.Patented.Select(CodecDescriptors.GetName)];

    /// <summary>Names of the codecs that are blocked now.</summary>
    public static IReadOnlyList<string> Blocked => [.. CodecPolicy.Blocked.Select(CodecDescriptors.GetName).Order(StringComparer.Ordinal)];

    /// <summary>Blocks all <see cref="Codecs"/>, for the whole process.</summary>
    public static void Block() => CodecPolicy.Block(CodecPolicy.Patented);

    /// <summary>Blocks codecs by name, such as "hevc" or "mpeg4", for the whole process.</summary>
    /// <exception cref="ArgumentException">There is no codec with this name.</exception>
    public static void Block(params ReadOnlySpan<string> codecs)
    {
        var ids = new List<CodecId>();
        foreach (string n in codecs) ids.Add(CodecDescriptors.FromName(n)?.Id ?? throw new ArgumentException($"There is no codec '{n}'", nameof(codecs)));
        CodecPolicy.Block(ids);
    }
}
