using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace SharpFF.Codec;

/// <summary>
/// Some codecs are in packages of their own, which the package SharpFF brings. The registry adds those that are there when it is first used. A program
/// that leaves one out can still probe files with such streams and copy their packets. The names are literals so that trimming keeps the classes.
/// </summary>
internal static class CodecPackages
{
    internal static void Register()
    {
        Add(Type.GetType("SharpFF.Codec.H264Package, SharpFF.Codec.H264", false));
        Add(Type.GetType("SharpFF.Codec.VvcPackage, SharpFF.Codec.Vvc", false));
        Add(Type.GetType("SharpFF.Codec.Vp9Package, SharpFF.Codec.Vp9", false));
        Add(Type.GetType("SharpFF.Codec.AacPackage, SharpFF.Codec.Aac", false));
        Add(Type.GetType("SharpFF.Codec.Ac3Package, SharpFF.Codec.Ac3", false));
        Add(Type.GetType("SharpFF.Codec.DtsPackage, SharpFF.Codec.Dts", false));
    }

    private static void Add([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type? package) =>
        package?.GetMethod("Register", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);

    /// <summary>The package that has a codec, or null if it is in this one or not ported.</summary>
    internal static string? Of(CodecId id) => id switch
    {
        CodecId.H264 => "SharpFF.Codec.H264",
        CodecId.Hevc => "SharpFF.Codec.Hevc",
        CodecId.Vvc => "SharpFF.Codec.Vvc",
        CodecId.Vp9 => "SharpFF.Codec.Vp9",
        CodecId.Aac or CodecId.Aac_latm => "SharpFF.Codec.Aac",
        CodecId.Ac3 or CodecId.Eac3 => "SharpFF.Codec.Ac3",
        CodecId.Dts => "SharpFF.Codec.Dts",
        _ => null,
    };
}
