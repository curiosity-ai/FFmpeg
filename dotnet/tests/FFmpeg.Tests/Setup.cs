using System.Runtime.CompilerServices;

namespace FFmpeg.Tests;

internal static class Setup
{
    /// <summary>The tests compare the GPL filters with C. The independent implementations are tested in a process with FFNET_NO_GPL=1.</summary>
    [ModuleInitializer]
    internal static void AddGplFilters()
    {
#if GPL_FILTERS
        Filter.GplFilters.Register();
#endif
    }
}
