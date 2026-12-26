namespace SharpFF.Format;

/// <summary>
/// The token that ends the reading and writing of a job (interrupt_callback). Every <see cref="IOReader"/> and <see cref="IOWriter"/> that
/// is made while it is set checks it whenever its buffer is filled or emptied, also those a demuxer or muxer opens itself.
/// </summary>
internal static class IOCancellation
{
    private static readonly AsyncLocal<CancellationToken> s_current = new();

    public static CancellationToken Current => s_current.Value;

    public static Scope Use(CancellationToken token)
    {
        var scope = new Scope(s_current.Value);
        s_current.Value = token;
        return scope;
    }

    public readonly struct Scope(CancellationToken before) : IDisposable
    {
        public void Dispose() => s_current.Value = before;
    }
}
