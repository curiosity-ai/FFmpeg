namespace FFmpeg.Fluent.Filters;

/// <summary>One filter with its options and what it reads.</summary>
internal sealed record FilterCall(string Name, (string? Key, string Value)[] Options, FilterNode[] Inputs, int Outputs, bool Verbatim = false)
{
    public string Text => Options.Length == 0 ? Name
        : Name + "=" + string.Join(':', Options.Select(static o => o.Key is null ? Fluent.Text.FilterValue(o.Value) : o.Key + "=" + Fluent.Text.FilterValue(o.Value)));
}

/// <summary>
/// The pictures or the sound at one point of a filter graph. Nodes do not change: every filter returns a new one. A node that is used
/// more than once is split.
/// </summary>
public abstract class FilterNode
{
    /// <summary>The label of an input of the graph, when no filter makes this node.</summary>
    internal string? Source { get; }
    internal FilterCall? Call { get; }
    /// <summary>Which output of the filter.</summary>
    internal int PadIndex { get; }
    internal abstract bool IsVideo { get; }

    private protected FilterNode(string source) => Source = source;
    private protected FilterNode(FilterCall call, int pad) => (Call, PadIndex) = (call, pad);

    internal static FilterCall MakeCall(string name, FilterNode[] inputs, int outputs, ReadOnlySpan<(string Key, object? Value)> options)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var list = new List<(string?, string)>(options.Length);
        foreach (var (key, value) in options) if (value is not null) list.Add((key, Fluent.Text.Of(value)));
        return new(name, [.. list], inputs, outputs);
    }

    private protected FilterCall Timed(string expression)
    {
        if (Call is not { Verbatim: false } c) throw new InvalidOperationException("There is no filter in front of When or Between.");
        return c with { Options = [.. c.Options, ("enable", expression)] };
    }

    private protected static string BetweenText(TimeSpan start, TimeSpan end) => $"between(t,{Fluent.Text.Of(start)},{Fluent.Text.Of(end)})";
}

/// <summary>Writes a graph in the syntax of FFmpeg.</summary>
internal sealed class GraphText
{
    private readonly Dictionary<(object, int), int> _uses = [];
    private readonly HashSet<FilterCall> _seen = new(ReferenceEqualityComparer.Instance);
    /// <summary>Filters that were written, with their chain.</summary>
    private readonly Dictionary<FilterCall, int> _chain = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(object, int), Queue<string>> _labels = [];
    private readonly List<System.Text.StringBuilder> _chains = [];
    private int _next;

    /// <summary>Text for -vf or -af; null when there is no filter.</summary>
    public static string? Simple(FilterNode end)
    {
        ArgumentNullException.ThrowIfNull(end);
        if (end.Call is null) return null;
        return new GraphText().Write([(end, null)]);
    }

    /// <summary>Text for -filter_complex.</summary>
    public static string Complex(IReadOnlyList<(FilterNode Node, string? Name)> outputs) => new GraphText().Write(outputs);

    // Records compare filters by value; two equal filters are still two filters.
    private static (object, int) Key(FilterNode n) => (n.Call is { } c ? new Identity(c) : n.Source!, n.PadIndex);
    private readonly struct Identity(FilterCall c) : IEquatable<Identity>
    {
        private readonly FilterCall _c = c;
        public bool Equals(Identity o) => ReferenceEquals(_c, o._c);
        public override bool Equals(object? o) => o is Identity i && Equals(i);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_c);
    }

    private string Write(IReadOnlyList<(FilterNode Node, string? Name)> outputs)
    {
        foreach (var (n, _) in outputs) Count(n);
        foreach (var (n, name) in outputs)
        {
            if (n.Call is null || _uses[Key(n)] > 1) StartChain(Take(n)).Append(n.IsVideo ? "null" : "anull");
            else Extend(n);
            if (name is not null) _chains[^1].Append('[').Append(name).Append(']');
            else if (outputs.Count > 1) throw new InvalidOperationException("Every output of a graph with several outputs needs a name.");
        }
        return string.Join(';', _chains);
    }

    private void Count(FilterNode n)
    {
        _uses[Key(n)] = _uses.GetValueOrDefault(Key(n)) + 1;
        if (n.Call is not { } c || !_seen.Add(c)) return;
        foreach (var i in c.Inputs) Count(i);
    }

    private System.Text.StringBuilder StartChain(params ReadOnlySpan<string> labels)
    {
        var b = new System.Text.StringBuilder();
        foreach (var l in labels) b.Append('[').Append(l).Append(']');
        _chains.Add(b);
        return b;
    }

    /// <summary>Writes what makes a node that is used once, so that the last chain ends with it and has no label yet.</summary>
    private void Extend(FilterNode n)
    {
        var c = n.Call!;
        if (c.Outputs > 1) { StartChain(Take(n)).Append(n.IsVideo ? "null" : "anull"); return; }
        Emit(c);
    }

    private void Emit(FilterCall c)
    {
        System.Text.StringBuilder b;
        if (c.Inputs is [{ Call: { Outputs: 1 } } only] && _uses[Key(only)] == 1)
        {
            Extend(only);
            b = _chains[^1].Append(',');
        }
        else if (c.Inputs is [{ Source: "in" } first] && _uses[Key(first)] == 1) b = StartChain();
        else b = StartChain([.. c.Inputs.Select(Take)]);
        b.Append(c.Text);
        _chain[c] = _chains.Count - 1;
    }

    /// <summary>The label of one use of a node.</summary>
    private string Take(FilterNode n)
    {
        var key = Key(n);
        if (_labels.TryGetValue(key, out var q)) return q.Dequeue();
        int uses = _uses[key];
        if (n.Call is not { } c)
        {
            if (uses == 1) return n.Source!;
            return Split(StartChain(n.Source!), n, key, uses);
        }
        if (!_chain.ContainsKey(c))
        {
            Emit(c);
            var b = _chains[^1];
            if (c.Outputs == 1)
            {
                if (uses > 1) return Split(b.Append(','), n, key, uses);
                string l = NewLabel();
                b.Append('[').Append(l).Append(']');
                return l;
            }
            // Every output of the filter gets a label at once.
            var pads = new string[c.Outputs];
            for (int i = 0; i < pads.Length; i++) b.Append('[').Append(pads[i] = NewLabel()).Append(']');
            for (int i = 0; i < pads.Length; i++)
            {
                var k = (key.Item1, i);
                bool video = c.Name is not "concat" ? n.IsVideo : i == 0 && c.Options.Contains(("v", "1"));
                int u = _uses.GetValueOrDefault(k);
                if (u == 0) StartChain(pads[i]).Append(video ? "nullsink" : "anullsink");
                else if (u == 1) _labels[k] = new([pads[i]]);
                else _labels[k] = new(SplitLabels(StartChain(pads[i]), video, u));
            }
            return _labels[key].Dequeue();
        }
        throw new InvalidOperationException("The graph uses an output twice.");
    }

    private string Split(System.Text.StringBuilder b, FilterNode n, (object, int) key, int uses)
    {
        var q = _labels[key] = new(SplitLabels(b, n.IsVideo, uses));
        return q.Dequeue();
    }

    private string[] SplitLabels(System.Text.StringBuilder b, bool video, int uses)
    {
        b.Append(video ? "split" : "asplit").Append('=').Append(Text.Of(uses));
        var l = new string[uses];
        for (int i = 0; i < uses; i++) b.Append('[').Append(l[i] = NewLabel()).Append(']');
        return l;
    }

    private string NewLabel() => "n" + Text.Of(_next++);
}
