// Port of libavformat/md5proto.c and libavformat/teeproto.c (LGPL-2.1-or-later).
using System.Security.Cryptography;
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>"md5:URL": writes only the checksum, to the URL or to the standard output.</summary>
internal sealed class Md5Stream(string url, ProtocolLists lists) : UrlStream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override void Write(ReadOnlySpan<byte> buffer) => _hash.AppendData(buffer);

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        var line = System.Text.Encoding.ASCII.GetBytes(Convert.ToHexStringLower(_hash.GetHashAndReset()) + "\n");
        _hash.Dispose();
        using var s = url.Length > 0 ? UrlProtocols.Open(url, true, lists) : Console.OpenStandardOutput();
        s.Write(line);
    }
}

/// <summary>"tee:[key=value]URL|URL": writes the same to all.</summary>
internal sealed class TeeStream : UrlStream
{
    private readonly List<Stream> _children = [];

    public TeeStream(string urls, ProtocolLists lists)
    {
        try
        {
            for (int p = 0; p < urls.Length;)
            {
                var options = OptionText.Slave(OptionText.GetToken(urls, ref p, "|"), out string url);
                _children.Add(UrlProtocols.Open(url, true, lists, new(options), out _));
                if (p < urls.Length) p++;
            }
        }
        catch
        {
            foreach (var c in _children) c.Dispose();
            throw;
        }
    }

    public override bool CanRead => false;
    public override bool CanWrite => true;

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Exception? failed = null;
        foreach (var c in _children)
            try { c.Write(buffer); }
            catch (IOException e) { failed = e; } // the others still get the data
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
    }

    public override void Flush() { foreach (var c in _children) c.Flush(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var c in _children) c.Dispose();
    }
}
