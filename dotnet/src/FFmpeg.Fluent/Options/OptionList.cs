namespace FFmpeg.Fluent;

/// <summary>What all sets of options have in common.</summary>
/// <typeparam name="TSelf">The type that the methods return.</typeparam>
public abstract class OptionSet<TSelf> where TSelf : OptionSet<TSelf>
{
    internal readonly List<string> Arguments = [];

    private protected OptionSet() { }

    /// <summary>What the name of an option ends with, such as ":v:0".</summary>
    private protected virtual string Suffix => "";

    private protected TSelf Set(string name, object? value = null)
    {
        Arguments.Add($"-{name}");
        if (value is not null) Arguments.Add(Text.Of(value));
        return (TSelf)this;
    }

    /// <summary>Any option of FFmpeg that takes a value, without the leading "-".</summary>
    /// <param name="name">Such as "movflags".</param>
    /// <param name="value">Strings, numbers and times are written as FFmpeg expects them.</param>
    public TSelf Option(string name, object value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        return Set(name.TrimStart('-') + Suffix, value);
    }

    /// <summary>Any option of FFmpeg without a value, without the leading "-".</summary>
    /// <param name="name">Such as "bitexact".</param>
    public TSelf Flag(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return Set(name.TrimStart('-') + Suffix);
    }
}
