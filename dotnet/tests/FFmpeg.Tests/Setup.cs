using System.Runtime.CompilerServices;

namespace FFmpeg.Tests;

internal static class Setup
{
    [ModuleInitializer]
    internal static void AddGplFilters() => Filter.GplFilters.Register();
}
