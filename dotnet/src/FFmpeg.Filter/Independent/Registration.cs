// Independent implementation (LGPL-2.1-or-later): registration of the filters in this folder.
namespace FFmpeg.Filter;

public static partial class FilterRegistry
{
    static partial void RegisterIndependent()
    {
        RegisterIndependentRestoration();
    }

    static partial void RegisterIndependentRestoration();
}
