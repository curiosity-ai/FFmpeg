// Port of libavformat/data_uri.c and of the decoder of libavutil/base64.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Format.Protocols;

/// <summary>"data:content/type[;base64],payload".</summary>
internal sealed class DataStream : UrlStream
{
    private readonly byte[] _data;
    private readonly int _size;
    private int _pos;

    public DataStream(string url)
    {
        int comma = url.IndexOf(',');
        if (comma < 0) throw SharpFFException.InvalidArgument("No ',' delimiter in URI");
        bool base64 = false;
        for (int opt = 0; opt < comma;)
        {
            int next = url.IndexOf(';', opt, comma - opt) is >= 0 and var n ? n : comma;
            if (opt == 0)
            {
                if (url.IndexOf('/', 0, next) < 0) throw SharpFFException.InvalidArgument($"Invalid content-type '{url[..next]}'");
            }
            else if ("base64".StartsWith(url[opt..next], StringComparison.OrdinalIgnoreCase)) base64 = true; // C compares only as far as the option goes
            opt = next + 1;
        }
        _data = Utf8Text.Encode(url[(comma + 1)..]);
        _size = base64 ? DecodeBase64(_data) : _data.Length;
    }

    /// <summary>av_base64_decode in place, into the size that data_open allocates.</summary>
    private static int DecodeBase64(byte[] d)
    {
        int max = 3 * (d.Length / 4) + 1, n = 0, count = 0;
        uint v = 0;
        foreach (byte b in d)
        {
            int bits = b switch
            {
                >= (byte)'A' and <= (byte)'Z' => b - 'A', >= (byte)'a' and <= (byte)'z' => b - 'a' + 26, >= (byte)'0' and <= (byte)'9' => b - '0' + 52,
                (byte)'+' => 62, (byte)'/' => 63, (byte)'=' => -2, _ => -1,
            };
            if (bits == -1) throw SharpFFException.InvalidData("Invalid base64 in URI");
            if (bits < 0) break;
            v = v << 6 | (uint)bits;
            if (++count % 4 == 1) continue;
            if (n < max) d[n++] = (byte)(v >> (count % 4) switch { 2 => 4, 3 => 2, _ => 0 });
        }
        return n;
    }

    public override bool CanSeek => true;

    /// <summary>C cannot seek here, but the buffer of the reader holds all that a URL usually has.</summary>
    public override bool TrySeek(long pos)
    {
        _pos = (int)Math.Min(pos, _size);
        return true;
    }

    public override int Read(Span<byte> buffer)
    {
        int n = Math.Min(buffer.Length, _size - _pos);
        _data.AsSpan(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }
}
