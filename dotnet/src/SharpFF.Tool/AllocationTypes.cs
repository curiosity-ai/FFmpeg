using System.Diagnostics.Tracing;

namespace SharpFF.Tool;

/// <summary>BENCH_ALLOC=1: which types `bench` allocates, sampled by the runtime about every 100 KB.</summary>
internal sealed class AllocationTypes : EventListener
{
    private readonly Dictionary<string, long> _bytes = [];

    public static AllocationTypes? Start() => Environment.GetEnvironmentVariable("BENCH_ALLOC") == "1" ? new() : null;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)1);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventName?.StartsWith("GCAllocationTick") != true || e.Payload is not { } p || e.PayloadNames is not { } names) return;
        string type = p[names.IndexOf("TypeName")]?.ToString() ?? "?";
        long size = Convert.ToInt64(p[names.IndexOf("AllocationAmount64")]);
        lock (_bytes) _bytes[type] = _bytes.GetValueOrDefault(type) + size;
    }

    public void Print()
    {
        lock (_bytes)
            foreach (var (type, bytes) in _bytes.OrderByDescending(static x => x.Value).Take(12)) Console.Error.WriteLine($"alloc {bytes >> 10} KB {type}");
    }
}
