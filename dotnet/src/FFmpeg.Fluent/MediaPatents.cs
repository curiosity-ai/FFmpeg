using FFmpeg.Codec;

namespace FFmpeg.Fluent;

/// <summary>
/// Keeps a program from using codecs that may need a patent licence. Nothing is blocked unless you ask for it. A job that has to decode or encode
/// a blocked codec fails with <see cref="MediaError.CodecBlocked"/>; probing a file and copying its streams still works. This is a technical aid
/// and no legal advice: which patents matter to you depends on your product and country.
/// </summary>
public static class MediaPatents
{
    /// <summary>Names of the codecs that <see cref="Block()"/> blocks.</summary>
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
