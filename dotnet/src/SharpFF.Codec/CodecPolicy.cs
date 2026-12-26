using System.Collections.Frozen;
using SharpFF.Util;

namespace SharpFF.Codec;

/// <summary>
/// Codecs that a program does not want to use, for example because of patents. Decoders and encoders of a blocked codec cannot be opened,
/// also not from inside other formats. Reading containers and copying packets does not need them and still works.
/// </summary>
public static class CodecPolicy
{
    /// <summary>A program can set this in its project file, as a RuntimeHostConfigurationOption with the value true.</summary>
    public const string SwitchName = "SharpFF.BlockPatentedCodecs";

    private static readonly Lock s_lock = new();
    private static volatile FrozenSet<CodecId> s_blocked =
        AppContext.TryGetSwitch(SwitchName, out bool on) && on ? PatentedCodecs().ToFrozenSet() : [];

    /// <summary>
    /// Codecs for which patent licences are known to be offered or claimed, as of December 2026. This is a cautious guide and no legal advice:
    /// it can miss codecs, and the patents on some of these may have ended or not hold in your country.
    /// </summary>
    public static IReadOnlyList<CodecId> Patented { get; } = Array.AsReadOnly(PatentedCodecs());

    private static CodecId[] PatentedCodecs() =>
        [CodecId.H264, CodecId.Hevc, CodecId.Vvc, CodecId.Evc, CodecId.Vp9, CodecId.Av1, CodecId.Aac, CodecId.Aac_latm, CodecId.Eac3, CodecId.Dts];

    /// <summary>The codecs that are blocked now.</summary>
    public static IReadOnlyCollection<CodecId> Blocked => s_blocked;

    public static bool IsBlocked(CodecId id) => s_blocked.Contains(id);

    /// <summary>Blocks more codecs, for the whole process. Decoders and encoders that are already open go on.</summary>
    public static void Block(params IEnumerable<CodecId> codecs)
    {
        lock (s_lock) s_blocked = s_blocked.Concat(codecs).ToFrozenSet();
    }

    /// <summary>Allows every codec again. For tests: whoever blocks codecs should mean it.</summary>
    internal static void Clear() => s_blocked = [];

    internal static void Demand(CodecId id)
    {
        if (s_blocked.Contains(id)) throw new SharpFFException(ErrorCode.CodecBlocked, $"The codec {CodecDescriptors.GetName(id)} is blocked in this program (CodecPolicy)");
    }
}
