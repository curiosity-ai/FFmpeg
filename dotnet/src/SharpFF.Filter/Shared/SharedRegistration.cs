using SharpFF.Util;

namespace SharpFF.Filter;

public static partial class FilterRegistry
{
    /// <summary>The filters of the f_*.c files that exist for video and for audio.</summary>
    private static void RegisterShared()
    {
        Pair("metadata", static t => new MetadataFilter(t));
        Pair("sidedata", static t => new SideDataFilter(t));
        Pair("sendcmd", static t => new SendCommandFilter(t));
        Pair("perms", static t => new PermissionsFilter(t));
        Pair("realtime", static t => new RealtimeFilter(t));
        Pair("bench", static t => new BenchFilter(t));
        Pair("cue", static t => new CueFilter(t));
        Pair("latency", static t => new LatencyFilter(t));
        Pair("segment", static t => new SegmentFilter(t));
        Pair("interleave", static t => new InterleaveFilter(t));
        Pair("streamselect", static t => new StreamSelectFilter(t));
        Pair("drawgraph", static t => new DrawGraphFilter(t));
        Pair("graphmonitor", static t => new GraphMonitorFilter(t));
        Pair("movie", static t => new MovieSource(t));
        Add("loop", static () => new LoopFilter());
        Add("aloop", static () => new AudioLoopFilter());
        Add("ashowinfo", static () => new AudioShowInfoFilter());
    }

    private static void Pair(string name, Func<MediaType, Filter> create)
    {
        Add(name, () => create(MediaType.Video));
        Add("a" + name, () => create(MediaType.Audio));
    }
}
