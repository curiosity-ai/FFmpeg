// Port of the protocol selection and the access lists of libavformat/avio.c (LGPL-2.1-or-later).
using SharpFF.Codec;
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>protocol_whitelist and protocol_blacklist.</summary>
internal readonly record struct ProtocolLists(string? Allowed, string? Denied)
{
    /// <summary>ffurl_connect: throws when the protocol must not be used, else returns the lists for what it opens itself.</summary>
    public ProtocolLists Check(string name, string? byDefault)
    {
        if (Allowed is not null && !Has(Allowed, name)) throw SharpFFException.InvalidArgument($"Protocol '{name}' not on whitelist '{Allowed}'!");
        if (Denied is not null && Has(Denied, name)) throw SharpFFException.InvalidArgument($"Protocol '{name}' on blacklist '{Denied}'!");
        return this with { Allowed = Allowed ?? byDefault };
    }

    public ProtocolLists Or(ProtocolLists other) => new(Allowed ?? other.Allowed, Denied ?? other.Denied);

    /// <summary>The options of a container, which apply to everything it opens.</summary>
    public static ProtocolLists Of(CodecOptions? options) => new(options?.GetValueOrDefault("protocol_whitelist"), options?.GetValueOrDefault("protocol_blacklist"));

    internal static bool Has(string list, ReadOnlySpan<char> name)
    {
        foreach (var part in list.AsSpan().Split(','))
            if (list.AsSpan(part).SequenceEqual(name)) return true;
        return false;
    }
}

/// <summary>The option dictionary that goes from protocol to protocol: who knows an option takes it out.</summary>
internal sealed class UrlOptions(CodecOptions options)
{
    private readonly HashSet<string> _taken = [];

    /// <summary>What is left for the format.</summary>
    public CodecOptions Rest()
    {
        if (_taken.Count == 0 || _taken.All(static n => n is "protocol_whitelist" or "protocol_blacklist")) return options;
        var d = new CodecOptions();
        foreach (var (k, v) in options) if (k.StartsWith("protocol_", StringComparison.Ordinal) || !_taken.Contains(k)) d[k] = v;
        return d;
    }

    public string? Take(string name) => options.TryGetValue(name, out var v) && _taken.Add(name) ? v : null;

    public long Number(string name, long def, long min, long max) => Take(name) is { } s ? Number(name, s, min, max) : def;
    public static long Number(string name, string s, long min, long max) => new CodecOptions { [name] = s }.Long(name, 0, min, max);
    public bool Flag(string name, bool def) => Take(name) is { } s ? new CodecOptions { [name] = s }.Bool(name) : def;

    /// <summary>AV_OPT_TYPE_BINARY.</summary>
    public byte[] Binary(string name)
    {
        try { return Convert.FromHexString(Take(name) ?? ""); }
        catch (FormatException) { throw SharpFFException.InvalidArgument($"The option '{name}' needs an even number of hexadecimal digits"); }
    }
}

/// <summary>Opens URLs: file, pipe, fd, concat, concatf, subfile, crypto, data, cache, async, md5 and tee, also inside each other. Nothing here uses the network.</summary>
internal static class UrlProtocols
{
    private const string Network = ",amqp,dtls,ffrtmpcrypt,ffrtmphttp,ftp,gopher,gophers,http,httpproxy,https,icecast,ipfs,ipns,libsrt,libssh,mmsh,mmst,prompeg,rist,rtmp,rtmpe,rtmps,rtmpt,rtmpte,rtmpts,rtp,sctp,sftp,srt,srtp,tcp,tls,udp,udplite,unix,smb,zmq,";
    private const string Local = ",async,cache,concat,concatf,crypto,data,fd,file,md5,pipe,subfile,tee,";

    private static readonly System.Buffers.SearchValues<char> s_schemeChars =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+-.");

    /// <summary>url_find_protocol: the part before the colon, which need not be a protocol that exists; "file" without one.</summary>
    public static string Scheme(string url)
    {
        int n = url.AsSpan().IndexOfAnyExcept(s_schemeChars);
        if (n < 0) return "file";
        if (url[n] != ':' && (!url.StartsWith("subfile,", StringComparison.Ordinal) || url.IndexOf(':', n + 1) < 0) || IsDosPath(url)) return "file";
        var name = url.AsSpan(0, Math.Min(n, 126));
        return name.StartsWith("crypto+") ? "crypto" : name.ToString();
    }

    private static bool IsDosPath(string url) => OperatingSystem.IsWindows() && url.Length > 1 && url[1] == ':';

    /// <summary>avio_find_protocol_name: null for a scheme that is no protocol.</summary>
    public static string? Find(string url) => Scheme(url) is var s && (Local.Contains("," + s + ",") || Network.Contains("," + s + ",")) ? s : null;

    /// <summary>The protocols of a URL and of what it contains.</summary>
    public static IEnumerable<string> Nested(string url)
    {
        for (string name; (name = Scheme(url)) is not null; url = url[(url.IndexOf(':') + 1)..])
        {
            yield return name;
            if (name is not ("crypto" or "subfile" or "cache" or "async") || !url.Contains(':')) yield break;
        }
    }

    public static bool IsFile(string url) => Scheme(url) == "file";

    /// <summary>The name of a file without "file:".</summary>
    public static string Path(string url) => url.StartsWith("file:", StringComparison.Ordinal) ? url[5..] : url;

    public static Stream Open(string url, bool write, ProtocolLists lists, UrlOptions? options, out ProtocolLists inside)
    {
        string name = Scheme(url);
        if (name == "shared") throw SharpFFException.InvalidArgument($"{url}: the protocol 'shared', a cache that several processes use, is not implemented");
        if (Find(url) is null) throw new SharpFFException(ErrorCode.ProtocolNotFound, $"{url}: Protocol not found");
        if (write ? name is "concat" or "concatf" or "subfile" or "data" or "cache" or "async" : name is "md5" or "tee")
            throw new SharpFFException(ErrorCode.IO, $"Impossible to open the '{name}' protocol for {(write ? "writing" : "reading")}");
        if (options is not null)
        {
            lists = new(options.Take("protocol_whitelist") ?? lists.Allowed, options.Take("protocol_blacklist") ?? lists.Denied);
            options.Number("rw_timeout", 0, 0, long.MaxValue); // only for protocols that wait
        }
        // url_alloc_for_protocol and the options come before the lists are checked
        FileUrlOptions file = name is "file" or "pipe" or "fd" ? new(name, options) : default;
        var range = name == "subfile" ? SubfileStream.Parse(ref url, options) : default;
        inside = lists.Check(name, name switch
        {
            "file" => "file,crypto,data",
            "pipe" or "fd" => "crypto,data",
            "subfile" => "file",
            "concat" => "concat,file,subfile",
            "concatf" => "concatf,concat,file,subfile",
            "tee" => "crypto,file,http,https,httpproxy,rtmp,tcp,tls",
            _ => null,
        });
        string rest = url[Math.Min(name.Length + 1, url.Length)..];
        return name switch
        {
            "file" => FileUrl.OpenFile(Path(url), write, file),
            "pipe" => FileUrl.OpenPipe(rest, write, file),
            "fd" => FileUrl.OpenDescriptor(rest, write, file),
            "concat" => ConcatStream.Open(rest, inside),
            "concatf" => ConcatStream.OpenList(rest, inside),
            "subfile" => new SubfileStream(Open(rest, false, inside, options, out _), range),
            "crypto" when write => new CryptoWriter(rest, inside, options),
            "crypto" => new CryptoReader(rest, inside, options),
            "data" => new DataStream(rest),
            "cache" => new CacheStream(rest, inside, options),
            "async" => new AsyncStream(Open(rest, false, inside, options, out _)),
            "md5" => new Md5Stream(rest, inside),
            "tee" => new TeeStream(rest, inside),
            _ => throw new SharpFFException(ErrorCode.ProtocolNotFound, $"{url}: the protocol '{name}' needs the network, only local protocols are supported"),
        };
    }

    public static Stream Open(string url, bool write, ProtocolLists lists = default) => Open(url, write, lists, null, out _);

    /// <summary>avio_check for reading.</summary>
    public static bool Exists(string url, ProtocolLists lists = default)
    {
        if (IsFile(url)) return File.Exists(Path(url));
        if (Scheme(url) is "fd" or "pipe") return false;
        try { Open(url, false, lists).Dispose(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SharpFFException) { return false; }
        return true;
    }

    /// <summary>Writes a whole file; <paramref name="viaTemporary"/>, which needs a real file, puts it in place only when it is complete.</summary>
    public static void WriteAll(string url, byte[] data, bool viaTemporary)
    {
        viaTemporary &= IsFile(url);
        using (var s = Open(viaTemporary ? url + ".tmp" : url, true)) s.Write(data);
        if (viaTemporary) File.Move(Path(url) + ".tmp", Path(url), true);
    }

    /// <summary>ffurl_size: -1 when the protocol does not tell it.</summary>
    public static long Size(Stream s) => s switch
    {
        UrlStream u => u.Size,
        FileStream f => f.CanSeek ? f.Length : 0, // a FIFO
        _ => -1,
    };

    /// <summary>ffurl_seek, which also works where the protocol says that it should not be used.</summary>
    public static bool Seek(Stream s, long pos)
    {
        if (s is UrlStream u) return u.TrySeek(pos);
        if (!s.CanSeek) return false;
        s.Position = pos;
        return true;
    }
}

/// <summary>A protocol as a stream. Read and Write take what there is, like url_read and url_write.</summary>
internal abstract class UrlStream : Stream
{
    /// <summary>AVSEEK_SIZE; -1 for an error.</summary>
    public virtual long Size => -1;
    /// <summary>url_seek with SEEK_SET.</summary>
    public virtual bool TrySeek(long pos) => false;

    /// <summary>What avio_size tells: -1 is possible although the stream can seek.</summary>
    public sealed override long Length => Size;
    public override long Position
    {
        get => 0;
        set { if (!TrySeek(value)) throw new SharpFFException(ErrorCode.IO, $"Cannot seek to {value}"); }
    }
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
}
