// Port of libavformat/subfile.c and of the option string of url_alloc_for_protocol in libavformat/avio.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>"subfile,,start,N,end,N,,:URL": a part of a file.</summary>
internal sealed class SubfileStream : UrlStream
{
    private readonly Stream _s;
    private readonly long _start, _end;
    private long _pos;

    /// <summary>Takes the options out of the URL, which is "subfile:URL" afterwards; those of the command line count more.</summary>
    public static (long Start, long End) Parse(ref string url, UrlOptions? options)
    {
        long start = 0, end = 0;
        if (url.Length > 8 && url[7] == ',')
        {
            char sep = url[8];
            int p = 9, key;
            while ((key = Next(url, sep, p)) > p && Next(url, sep, key + 1) is >= 0 and var value)
            {
                string name = url[p..key], text = url[(key + 1)..value];
                try
                {
                    if (name == "start") start = UrlOptions.Number(name, text, 0, long.MaxValue);
                    else if (name == "end") end = UrlOptions.Number(name, text, 0, long.MaxValue);
                    else throw SharpFFException.InvalidArgument($"Key '{name}' not found.");
                }
                catch (SharpFFException e) { throw SharpFFException.InvalidArgument($"Error parsing options string {url[7..]}: {e.Message}"); }
                p = value + 1;
            }
            if (p != key) throw SharpFFException.InvalidArgument($"Error parsing options string {url[7..]}");
            url = "subfile" + url[(key + 1)..];
        }
        if (options is not null) (start, end) = (options.Number("start", start, 0, long.MaxValue), options.Number("end", end, 0, long.MaxValue));
        return (start, end);
    }

    private static int Next(string s, char c, int from) => from < s.Length ? s.IndexOf(c, from) : -1;

    public SubfileStream(Stream s, (long Start, long End) range)
    {
        (_s, _start, _end) = (s, range.Start, range.End == 0 ? long.MaxValue : range.End);
        if (_end <= _start)
        {
            s.Dispose();
            throw SharpFFException.InvalidArgument("end before start");
        }
        _pos = _start;
        if (UrlProtocols.Seek(_s, _pos)) return;
        s.Dispose();
        throw new SharpFFException(ErrorCode.NotImplemented, "Impossible to seek in file");
    }

    public override bool CanSeek => true;

    public override long Size
    {
        get
        {
            long end = _end != long.MaxValue ? _end : UrlProtocols.Size(_s);
            return end < 0 ? -1 : Math.Max(end - _start, 0);
        }
    }

    public override bool TrySeek(long pos)
    {
        long size = Size;
        if (size < 0) return false;
        _pos = _start + Math.Clamp(pos, 0, size);
        return UrlProtocols.Seek(_s, _pos);
    }

    public override int Read(Span<byte> buffer)
    {
        long rest = _end - _pos;
        if (rest <= 0) return 0;
        if (buffer.Length > rest) buffer = buffer[..(int)rest];
        int n = _s.Read(buffer);
        _pos += n;
        return n;
    }

    protected override void Dispose(bool disposing) { if (disposing) _s.Dispose(); }
}
