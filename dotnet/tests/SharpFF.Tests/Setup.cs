using System.Runtime.CompilerServices;

namespace SharpFF.Tests;

internal static class Setup
{
    /// <summary>The tests compare HEVC and the GPL filters with C. The independent implementations are tested in a process with SHARPFF_NO_GPL=1.</summary>
    [ModuleInitializer]
    internal static void AddOptionalPackages()
    {
        SharpFF.Codec.HevcCodec.Register();
#if GPL_FILTERS
        Filter.GplFilters.Register();
#endif
    }
}
