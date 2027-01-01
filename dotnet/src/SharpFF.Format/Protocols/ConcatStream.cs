// Port of libavformat/concat.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>"concat:a|b|c" and "concatf:list": the files one after the other as one.</summary>
internal sealed class ConcatStream : UrlStream
{
    private readonly List<(Stream S, long Size)> _nodes = [];
    private int _current;
    private long _total;

    private ConcatStream() { }

    public static ConcatStream Open(string urls, ProtocolLists lists)
    {
        if (urls.Length == 0) throw new FileNotFoundException("concat: No such file or directory");
        var c = new ConcatStream();
        try
        {
            for (int p = 0; p < urls.Length;)
            {
                int end = urls.IndexOf('|', p) is >= 0 and var e ? e : urls.Length;
                c.Add(urls[p..end], lists);
                for (p = end; p < urls.Length && urls[p] == '|'; p++) { }
            }
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    public static ConcatStream OpenList(string url, ProtocolLists lists)
    {
        if (url.Length == 0) throw new FileNotFoundException("concatf: No such file or directory");
        using var m = new MemoryStream();
        using (var s = UrlProtocols.Open(url, false, lists)) s.CopyTo(m);
        string text = Utf8Text.Decode(m.GetBuffer().AsSpan(0, (int)m.Length));
        if (text.IndexOf('\0') is >= 0 and var zero) text = text[..zero];
        var c = new ConcatStream();
        try
        {
            for (int p = 0; text.AsSpan(p).IndexOfAnyExcept(" \n\t\r") >= 0;)
            {
                string node = OptionText.GetToken(text, ref p, "\r\n");
                if (p < text.Length) p++;
                c.Add(node, lists);
            }
            return c._nodes.Count > 0 ? c : throw SharpFFException.InvalidData($"{url}: the list is empty");
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    private void Add(string url, ProtocolLists lists)
    {
        var s = UrlProtocols.Open(url, false, lists);
        long size = UrlProtocols.Size(s);
        if (size < 0 || size > long.MaxValue - _total)
        {
            s.Dispose();
            throw size < 0 ? new SharpFFException(ErrorCode.NotImplemented, $"{url}: the size is not known") : SharpFFException.InvalidData("too large");
        }
        _nodes.Add((s, size));
        _total += size;
    }

    public override bool CanSeek => true;
    public override long Size => _total;

    public override bool TrySeek(long pos)
    {
        int i = 0;
        for (; i != _nodes.Count - 1 && pos >= _nodes[i].Size; i++) pos -= _nodes[i].Size;
        if (!UrlProtocols.Seek(_nodes[i].S, pos)) return false;
        _current = i;
        return true;
    }

    public override int Read(Span<byte> buffer)
    {
        int total = 0;
        while (!buffer.IsEmpty)
        {
            int n = _nodes[_current].S.Read(buffer);
            if (n == 0 && (_current + 1 == _nodes.Count || !UrlProtocols.Seek(_nodes[++_current].S, 0))) break;
            total += n;
            buffer = buffer[n..];
        }
        return total;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var n in _nodes) n.S.Dispose();
    }
}
